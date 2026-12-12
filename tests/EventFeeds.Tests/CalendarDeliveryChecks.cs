using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using SengokuDispatcher.Library.Models.Feeds;
using SengokuDispatcher.Library.Services.Feeds;
using SengokuProvider.Library.Models.Feeds;
using SengokuProvider.Library.Services.Events;
using System.Text.Json;

internal static class CalendarDeliveryChecks
{
    internal static async Task Run(string connection)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        var store = new EventFeedStore(connection, new EphemeralDataProtectionProvider());
        var query = new EventQueryService(connection, null!, null!, null!, null!);
        var filter = new EventFeedFilter { GameIds = [1], RegionIds = ["southeast"], MaxEvents = 5 };
        var major = new MajorCalendarEdition {
            Name = "Annual championship", GameIds = [1], StartsAt = DateTimeOffset.UtcNow.AddMonths(4),
            RegistrationOpensAt = DateTimeOffset.UtcNow.AddDays(-1), City = "Savannah", State = "GA", Country = "US"
        };
        try { await store.SaveMajor(2, null, major, default); throw new Exception("Calendar allowed non-admin edit"); }
        catch (UnauthorizedAccessException) { }
        var id = await store.SaveMajor(1, null, major, default);
        var entry = (await store.MajorCalendar(default)).Single(e => e.Id == id);
        Check(entry.StartggId == null && entry.GameIds.SequenceEqual([1]), "calendar before bracket publication");
        Check((await query.GetUpcomingFeedEvents(filter, DateTime.UtcNow)).Events.Any(e => e.EditionId == -id), "regional major visible months ahead");
        Check(!(await query.GetUpcomingFeedEvents(filter with { City = "Atlanta" }, DateTime.UtcNow)).Events.Any(e => e.EditionId == -id), "major still respects city filter");
        var feed = (await store.Save(1, null, new SaveEventFeedRequest {
            Name = "Calendar check", Filter = filter, Enabled = true, Schedule = new() { Mode = "OnInsert" }
        }, default))!;
        var sub = (await store.Subscribe(2, feed.Id, "Discord", default))!;
        const string webhook = "https://discord.com/api/webhooks/123456789012345678/abcdefghijklmnopqrstuvwxyz0123456789";
        await store.ConnectDiscord(2, sub.Id, sub.Version, webhook, "guild", "channel", default);
        Check(await store.PrepareNext(query, default), "reconnect snapshot prepared");
        var outlet = new Outlet();
        Check(await store.DispatchNext(outlet, default) && outlet.Digests.Single().Events.Count(e => e.Name == major.Name) == 1, "one unlinked major sent");
        await store.SaveMajor(1, id, entry with { StartggId = 601 }, default);
        await db.ExecuteAsync("""
            INSERT INTO events(id,link_id,event_name,address_id,start_time,online_tournament,country_code,addr_state,registration_open)
            VALUES(601,601,'Linked major',0,timezone('UTC',now())+interval '4 months',false,'US','GA',true),
                  (602,602,'Distant local',0,timezone('UTC',now())+interval '1 month',false,'US','GA',true);
            INSERT INTO tournament_links(id,event_link,game_id,url_slug)
            VALUES(611,601,1,'tournament/annual/event/a'),(612,601,1,'tournament/annual/event/b'),(613,602,1,'tournament/local');
            SELECT event_feed_accept_change(edition_id,occurred_at) FROM comms_change_outbox;
            """);
        var preview = await query.GetUpcomingFeedEvents(filter,DateTime.UtcNow);
        Check(preview.Events.Count(e => e.EditionId == -id) == 1 && preview.Events.All(e => e.EditionId != 602), "two brackets form one edition and local respects horizon");
        while (await store.PrepareNext(query, default)) { }
        Check(!await store.DispatchNext(outlet, default), "no repeat after linking and replay");
        await db.ExecuteAsync("""
            UPDATE events SET start_time=timezone('UTC',now())+interval '14 days'-interval '1 minute' WHERE link_id=602;
            UPDATE event_feed_subscriptions SET boundary_checked_at=now()-interval '2 minutes' WHERE id=@id;
            """,new { id = sub.Id });
        await store.DiscoverNewTournaments(default);
        Check(await store.PrepareNext(query,default), "window transition wakes a local without a broker message");
        await db.ExecuteAsync("""
            UPDATE event_feed_deliveries SET completed_at=now()-interval '4 hours 37 minutes'
            WHERE subscription_id=@id AND status='Sent'
            """, new { id=sub.Id });
        var dispatches = await Task.WhenAll(store.DispatchNext(outlet, default), store.DispatchNext(outlet, default));
        Check(dispatches.All(sent => !sent) && outlet.Digests.Count == 1, "concurrent workers respect the subscription cooldown");
        Check(await db.ExecuteScalarAsync<bool>("""
            SELECT attempts=0 AND sending_at IS NULL AND next_attempt_at=(
                SELECT max(completed_at)+interval '5 hours' FROM event_feed_deliveries WHERE subscription_id=@id AND status='Sent')
            FROM event_feed_deliveries WHERE subscription_id=@id AND status='Pending'
            """, new { id=sub.Id }), "deferred for the remaining 23 minutes without consuming an attempt");

        var other = (await store.Subscribe(1, feed.Id, "Discord", default))!;
        await store.ConnectDiscord(1, other.Id, other.Version, webhook, "guild", "channel", default);
        Check(await store.PrepareNext(query,default) && await store.DispatchNext(outlet,default),
            "another subscription in the same channel can send its first digest immediately");
        await store.Unsubscribe(1,other.Id,default);

        await db.ExecuteAsync("""
            UPDATE event_feed_deliveries SET completed_at=completed_at-interval '23 minutes' WHERE subscription_id=@id AND status='Sent';
            UPDATE event_feed_deliveries SET next_attempt_at=next_attempt_at-interval '23 minutes' WHERE subscription_id=@id AND status='Pending';
            """, new { id=sub.Id });
        Check(await store.DispatchNext(outlet,default) && outlet.Digests.Last().Events.Single().Name == "Distant local",
            "deferred digest is sent once five hours have elapsed");
        await db.ExecuteAsync("SELECT event_feed_accept_change(602,now()-interval '8 days')");
        Check(!await store.PrepareNext(query,default), "expired change never creates a notification");
        sub = (await store.GetSubscription(2,sub.Id,default))!;
        await store.ConnectDiscord(2, sub.Id, sub.Version, webhook, "guild", "channel", default);
        Check(await store.PrepareNext(query,default) && !await store.DispatchNext(outlet,default), "reconnect excludes previously sent editions");
        await db.ExecuteAsync("""
            INSERT INTO event_feed_edition_work VALUES(@id,602,now()-interval '8 days');
            """, new { id=sub.Id });
        await store.DiscoverNewTournaments(default);
        Check(!await store.PrepareNext(query,default), "maintenance purges expired queued work");
        foreach (var cadence in new[] { new FeedSchedule {Mode="Daily", UtcTime="16:00"}, new FeedSchedule {Mode="Interval",IntervalHours=168} })
        {
            feed = (await store.Save(1,feed.Id,new SaveEventFeedRequest {
                Name=feed.Name, Filter=filter, Enabled=true, Schedule=cadence, ExpectedVersion=feed.Version
            }, default))!;
            await db.ExecuteAsync("UPDATE event_feed_subscriptions SET next_run_at=now()-interval '1 second' WHERE id=@id", new { id=sub.Id });
            Check(await store.PrepareNext(query,default), "scheduled digest can be prepared without an insert");
            if (cadence.Mode=="Interval")
            {
                await db.ExecuteAsync("UPDATE event_feed_deliveries SET expires_at=now()-interval '1 second' WHERE subscription_id=@id AND status='Pending'",new { id=sub.Id });
                Check(!await store.DispatchNext(outlet, default), "expired retry cannot reach Discord");
            }
            else
            {
                Check(!await store.DispatchNext(outlet,default), "daily digest respects the previous confirmed send");
                await db.ExecuteAsync("""
                    UPDATE event_feed_deliveries SET completed_at=completed_at-interval '5 hours' WHERE subscription_id=@id AND status='Sent';
                    UPDATE event_feed_deliveries SET next_attempt_at=next_attempt_at-interval '5 hours' WHERE subscription_id=@id AND status='Pending';
                    """, new { id=sub.Id });
                Check(await store.DispatchNext(outlet,default) && outlet.Digests.Last().Events.Any(e=>e.Name=="Linked major"), "daily snapshot includes major");
            }
        }
        await store.Delete(1,feed.Id,default);
        Console.WriteLine("PASS calendar authorization, pre-bracket matching, reconnect, edition deduplication, rolling horizon, five-hour delivery throttling and expiry");
        await CheckConfiguredCooldowns(store,query,db,webhook);
        await CheckOnInsertCooldownWindow(store, query, db, webhook);
    }

    private static async Task CheckConfiguredCooldowns(EventFeedStore store, EventQueryService query, NpgsqlConnection db, string webhook)
    {
        var eventId=8000;
        foreach(var mode in new[]{"OnInsert","Interval","Daily"})
        foreach(var hours in new[]{0,2,8})
        {
            var city="CooldownTown"+eventId;
            async Task InsertEvent()
            {
                await db.ExecuteAsync("""
                    INSERT INTO events(id,link_id,event_name,start_time,online_tournament,country_code,addr_state,city,registration_open)
                    VALUES(@id,@id,@name,timezone('UTC',now())+interval '3 days',false,'US','GA',@city,true);
                    INSERT INTO tournament_links(id,event_link,game_id,url_slug) VALUES(@id,@id,1,'tournament/cooldown-check');
                    SELECT event_feed_accept_change(@id,clock_timestamp());
                    """,new {id=eventId,name="Cooldown event "+eventId,city});
                eventId++;
            }
            await InsertEvent();
            var request=new SaveEventFeedRequest {
                Name=$"Cooldown {mode} {hours}",Enabled=true,CooldownHours=hours,
                Filter=new(){GameIds=[1],RegionIds=["southeast"],City=city},
                Schedule=mode switch {"Interval"=>new(){Mode=mode,IntervalHours=1},"Daily"=>new(){Mode=mode,UtcTime="16:00"},_=>new(){Mode=mode}}
            };
            var feed=(await store.Save(1,null,request,default))!;
            var sub=(await store.Subscribe(2,feed.Id,"Discord",default))!;
            Check(sub.CooldownHours==hours,"subscription reflects its feed's custom cooldown");
            await store.ConnectDiscord(2,sub.Id,sub.Version,webhook,"guild","channel",default);
            var outlet=new Outlet();
            await db.ExecuteAsync("UPDATE event_feed_subscriptions SET next_run_at=clock_timestamp()-interval '1 second' WHERE id=@id",new{sub.Id});
            Check(await store.PrepareNext(query,default) && await store.DispatchNext(outlet,default),$"{mode}/{hours}: first digest sends immediately");
            await InsertEvent();
            await db.ExecuteAsync("""
                UPDATE event_feed_subscriptions SET next_run_at=clock_timestamp()-interval '1 second' WHERE id=@id;
                UPDATE event_feed_deliveries SET completed_at=clock_timestamp()-(@elapsed * interval '1 hour') WHERE subscription_id=@id AND status='Sent';
                """,new{sub.Id,elapsed=hours==0 ? 0 : hours-0.5});
            Check(await store.PrepareNext(query,default),$"{mode}/{hours}: next digest prepared");
            if(hours==0)
            {
                Check(await store.DispatchNext(outlet,default) && outlet.Digests.Count==2,$"{mode}: zero disables the extra delay");
            }
            else
            {
                var results=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.DispatchNext(outlet,default)));
                Check(results.All(sent=>!sent) && outlet.Digests.Count==1,$"{mode}/{hours}: concurrent dispatch respects configured hours");
                Check(await db.ExecuteScalarAsync<bool>("""
                    SELECT attempts=0 AND sending_at IS NULL AND payload IS NOT NULL AND destination_protected IS NOT NULL
                        AND next_attempt_at=(SELECT max(completed_at)+make_interval(hours=>@hours)
                            FROM event_feed_deliveries WHERE subscription_id=@id AND status='Sent')
                    FROM event_feed_deliveries WHERE subscription_id=@id AND status='Pending'
                    """,new{sub.Id,hours}),$"{mode}/{hours}: exact remaining delay preserves attempt and snapshot");
                if (mode != "OnInsert") await InsertEvent();
                await db.ExecuteAsync("""
                    UPDATE event_feed_deliveries SET completed_at=completed_at-interval '30 minutes' WHERE subscription_id=@id AND status='Sent';
                    UPDATE event_feed_deliveries SET next_attempt_at=next_attempt_at-interval '30 minutes' WHERE subscription_id=@id AND status='Pending';
                    """,new{sub.Id});
                Check(await store.DispatchNext(outlet,default) && outlet.Digests.Count==2,$"{mode}/{hours}: digest sends once configured hours elapse");
                if (mode != "OnInsert")
                    Check(outlet.Digests.Last().Events.Count == 2 && outlet.Digests.Last().Events.All(e => e.Name != $"Cooldown event {eventId-1}"),
                        $"{mode}/{hours}: later arrivals do not change scheduled snapshots");
            }
            if(mode=="Interval" && hours==8)
            {
                // A longer admin setting must apply to the very next deliverable, including after reconnect.
                feed=(await store.Save(1,feed.Id,request with {ExpectedVersion=feed.Version,CooldownHours=12},default))!;
                sub=(await store.GetSubscription(2,sub.Id,default))!;
                await store.ConnectDiscord(2,sub.Id,sub.Version,webhook,"guild","channel",default);
                await db.ExecuteAsync("""
                    UPDATE event_feed_subscriptions SET next_run_at=clock_timestamp()-interval '1 second' WHERE id=@id;
                    UPDATE event_feed_deliveries SET completed_at=clock_timestamp()-interval '9 hours' WHERE subscription_id=@id AND status='Sent';
                    """,new{sub.Id});
                Check(await store.PrepareNext(query,default) && !await store.DispatchNext(outlet,default),"raised cooldown uses existing send history after reconnect");
                feed=(await store.Save(1,feed.Id,request with {ExpectedVersion=feed.Version,CooldownHours=1},default))!;
                await db.ExecuteAsync("UPDATE event_feed_subscriptions SET next_run_at=clock_timestamp()-interval '1 second' WHERE id=@id",new{sub.Id});
                Check(await store.PrepareNext(query,default) && await store.DispatchNext(outlet,default),"lowered cooldown applies to replacement digest after admin edit");
            }
            await store.Delete(1,feed.Id,default);
        }
        Console.WriteLine("PASS configurable cooldowns (0, 2, 8 hours) across all schedules, concurrent workers, edits and reconnect history");
    }

    private static async Task CheckOnInsertCooldownWindow(EventFeedStore store, EventQueryService query, NpgsqlConnection db, string webhook)
    {
        const string city = "DigestWindowTown";
        async Task AddEdition(int id, int hours, string location = city)
        {
            await db.ExecuteAsync("""
                INSERT INTO events(id,link_id,event_name,start_time,online_tournament,country_code,addr_state,city,registration_open)
                VALUES(@id,@id,@name,timezone('UTC',now())+make_interval(hours=>@hours),false,'US','GA',@location,true);
                INSERT INTO tournament_links(id,event_link,game_id,url_slug) VALUES(@id+100000,@id,1,@slug);
                SELECT event_feed_accept_change(@id,clock_timestamp());
                """, new { id, hours, location, name = $"Edition {id}", slug = $"tournament/window-{id}/event/singles" });
        }

        await AddEdition(9100, 6);
        var feed = (await store.Save(1, null, new SaveEventFeedRequest
        {
            Name = "Three-day insert window", Enabled = true, CooldownHours = 72,
            Filter = new() { GameIds = [1], RegionIds = ["southeast"], City = city, MaxEvents = 3 },
            Schedule = new() { Mode = "OnInsert" }
        }, default))!;
        var sub = (await store.Subscribe(2, feed.Id, "Discord", default))!;
        await store.ConnectDiscord(2, sub.Id, sub.Version, webhook, "guild", "channel", default);
        var outlet = new Outlet();
        Check(await store.PrepareNext(query, default) && await store.DispatchNext(outlet, default)
            && outlet.Digests.Single().Events.Single().Name == "Edition 9100", "initial insert digest establishes confirmed history");

        // Move only the delivery clocks. All fixture tournaments remain upcoming.
        Task ElapseCooldown() => db.ExecuteAsync("""
            UPDATE event_feed_deliveries SET completed_at=completed_at-interval '72 hours'
                WHERE subscription_id=@id AND status='Sent';
            UPDATE event_feed_deliveries SET next_attempt_at=clock_timestamp()-interval '1 second'
                WHERE subscription_id=@id AND status='Pending';
            """, new { sub.Id });

        for (var id = 9101; id <= 9104; id++) await AddEdition(id, 4, "Elsewhere");
        await AddEdition(9110, 48);
        Check(await store.PrepareNext(query, default), "one pass reaches the qualifying parent after more than MaxEvents nonmatches");
        var pending = await db.QuerySingleOrDefaultAsync<Guid>("""
            SELECT id FROM event_feed_deliveries WHERE subscription_id=@id AND status='Pending'
                AND jsonb_array_length(payload->'Events')=1 AND payload->'Events'->0->>'Name'='Edition 9110'
            """, new { sub.Id });
        Check(pending != Guid.Empty, "MaxEvents applies to eligible parents rather than raw work rows on initial preparation");
        Check(!await store.DispatchNext(outlet, default), "72-hour cooldown holds the initial one-parent snapshot");
        // The previous Dispatcher consumed the original work when it reserved a pending message.
        await db.ExecuteAsync("DELETE FROM event_feed_edition_work WHERE subscription_id=@id", new { sub.Id });
        await db.ExecuteAsync("SELECT event_feed_accept_change(9100,clock_timestamp())");
        for (var id = 9120; id <= 9123; id++) await AddEdition(id, 4, "Elsewhere");
        await AddEdition(9130, 96);
        await AddEdition(9131, 24);
        await AddEdition(9132, 72);
        Check(!await store.DispatchNext(outlet, default) && outlet.Digests.Count == 1 && await db.ExecuteScalarAsync<bool>("""
            SELECT attempts=0 AND sending_at IS NULL AND status='Pending' AND next_attempt_at=(
                SELECT max(completed_at)+interval '72 hours' FROM event_feed_deliveries WHERE subscription_id=@id AND status='Sent')
            FROM event_feed_deliveries WHERE id=@pending AND subscription_id=@id
            """, new { sub.Id, pending }), "new arrivals preserve the held job, its due time and zero attempts");

        await ElapseCooldown();
        outlet.Result = new("Retry", RetryAfterSeconds: 90);
        var workers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.DispatchNext(outlet, default)));
        Check(workers.Count(sent => sent) == 1 && outlet.Digests.Count == 2, "one concurrent worker claims the held job without another preparation");
        var refreshed = outlet.Digests.Last();
        Check(refreshed.Events.Select(e => e.Name).SequenceEqual(["Edition 9131", "Edition 9110", "Edition 9132"]) && refreshed.HasMore,
            "first attempt combines eligible arrivals and the reserved parent in start order, excluding previously sent editions");
        Check((await db.QueryAsync<int>("SELECT edition_id FROM event_feed_edition_history WHERE delivery_id=@pending ORDER BY edition_id",
            new { pending })).SequenceEqual([9110, 9131, 9132]), "reservations cover exactly the refreshed digest");

        await AddEdition(9133, 12);
        Check(!await store.DispatchNext(outlet, default), "new arrivals cannot shorten the Discord retry delay");
        await db.ExecuteAsync("""
            UPDATE event_feed_deliveries SET next_attempt_at=clock_timestamp()-interval '1 second'
            WHERE id=@pending AND attempts=1 AND status='Pending'
            """, new { pending });
        outlet.Result = new("Sent", "mock");
        Check(await store.DispatchNext(outlet, default) && outlet.Digests.Count == 3
            && JsonSerializer.Serialize(outlet.Digests.Last()) == JsonSerializer.Serialize(refreshed)
            && await db.ExecuteScalarAsync<bool>("SELECT attempts=2 AND status='Sent' FROM event_feed_deliveries WHERE id=@pending", new { pending }),
            "a retry sends the frozen first-attempt content on the same delivery despite newer eligible work");

        Check(await store.PrepareNext(query, default) && !await store.DispatchNext(outlet, default),
            "overflow and the new candidate wait for the next cooldown");
        Check(await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM event_feed_edition_history h JOIN event_feed_deliveries d ON d.id=h.delivery_id
            WHERE d.subscription_id=@id AND d.status='Pending' AND h.edition_id IN (9130,9133)
            """, new { sub.Id }) == 2, "both the overflow and the new candidate have reservations");
        await db.ExecuteAsync("UPDATE events SET registration_open=false WHERE link_id=9133");
        await ElapseCooldown();
        Check(await store.DispatchNext(outlet, default) && outlet.Digests.Last().Events.Single().Name == "Edition 9130",
            "refresh drops a closed registration and carries the outstanding parent forward exactly once");
        Check((await db.QueryAsync<int>("SELECT edition_id FROM event_feed_edition_history WHERE subscription_id=@id ORDER BY edition_id",
            new { sub.Id })).SequenceEqual([9100, 9110, 9130, 9131, 9132]), "closed registration releases its reservation without losing sent history");

        var sent = outlet.Digests.Count;
        await AddEdition(9140, 48);
        Check(await store.PrepareNext(query, default) && !await store.DispatchNext(outlet, default), "one new match waits for cooldown");
        await db.ExecuteAsync("UPDATE events SET registration_open=false WHERE link_id=9140");
        await ElapseCooldown();
        Check(!await store.DispatchNext(outlet, default) && outlet.Digests.Count == sent && await db.ExecuteScalarAsync<bool>("""
            SELECT status='Skipped' AND attempts=0 AND outcome='NoMatches' AND payload IS NULL AND destination_protected IS NULL
            FROM event_feed_deliveries WHERE subscription_id=@id ORDER BY scheduled_for DESC LIMIT 1
            """, new { sub.Id }), "a wholly stale digest retires without a send, attempt or retained secret");

        await AddEdition(9150, 72);
        await AddEdition(9151, 96);
        Check(await store.PrepareNext(query, default), "old and fresh work share an initial snapshot");
        await db.ExecuteAsync("""
            UPDATE event_feed_edition_work SET created_at=now()-interval '8 days' WHERE subscription_id=@id AND edition_id=9150;
            UPDATE event_feed_deliveries SET expires_at=now()-interval '1 second' WHERE subscription_id=@id AND status='Pending';
            """, new { sub.Id });
        await store.DiscoverNewTournaments(default);
        Check(await store.PrepareNext(query, default) && await store.DispatchNext(outlet, default)
            && outlet.Digests.Last().Events.Single().Name == "Edition 9151",
            "expiry of an unattempted digest preserves its younger candidate without replaying the old one");
        await store.Delete(1, feed.Id, default);
        Console.WriteLine("PASS 72-hour OnInsert digest refresh, concurrent claims, frozen retries, overflow and registration closure");
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    private sealed class Outlet : IEventFeedOutlet
    {
        public string Provider => "Discord";
        public List<EventDigest> Digests { get; } = [];
        public DeliveryResult Result { get; set; } = new("Sent", "mock");
        public Task<DeliveryResult> Send(string destination, EventDigest digest, CancellationToken ct)
        {
            lock (Digests) Digests.Add(digest);
            return Task.FromResult(Result);
        }
    }
}
