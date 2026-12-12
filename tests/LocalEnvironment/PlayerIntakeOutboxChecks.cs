using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Dapper;
using Npgsql;
using SengokuDispatcher.Library.Handlers;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Services.Events;

namespace LocalEnvironment;

static class PlayerIntakeOutboxChecks
{
    // Two synthetic 2XKO brackets on the online-only parent from CatalogIntakeChecks.
    private const int Parent = 1_950_000_200;
    private const int First = 1_950_002_001;
    private const int Second = First + 1;
    private const int Game = 64423;

    public static async Task Run(string connection)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection);
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1")
            || settings.Database?.StartsWith("sengoku_local", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Player outbox tests require a disposable local database.");
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        if (await db.ExecuteScalarAsync<bool>("""
            SELECT to_regclass('sengoku_local_control.snapshot_metadata') IS NOT NULL
                OR EXISTS(SELECT FROM public.player_intake_outbox)
                OR EXISTS(SELECT FROM public.tournament_links WHERE id IN (@first,@second))
            """, new { first = First, second = Second }))
            throw new InvalidOperationException("Player outbox tests require an empty synthetic queue and unused IDs.");

        var writer = new EventIntakeService(connection);
        var store = new PlayerIntakeOutbox(connection);
        await using var sender = new Sender();
        var ct = CancellationToken.None;
        int[] children = [First, Second];
        var jobs = new { children };
        int assertions = 0;
        void Check(bool ok, string name)
        {
            assertions++;
            if (!ok) throw new InvalidOperationException("Player outbox: " + name);
        }
        TournamentData Child(int id) => new()
        {
            Id = id, EventId = Parent, GameId = Game, UrlSlug = "tournament/synthetic/event/" + id,
            StartTimeUtc = DateTime.UtcNow.AddDays(2), LastUpdated = DateTime.UtcNow
        };
        Task<IEnumerable<(int Child, string Outcome, Guid? Id)>> Reconcile(bool apply, int[] links) =>
            db.QueryAsync<(int, string, Guid?)>("SELECT * FROM public.player_intake_reconcile(@parent,@game,@links,@apply)",
                new { parent = Parent, game = Game, links, apply });
        Task Reset() => db.ExecuteAsync("DELETE FROM public.player_intake_outbox WHERE tournament_link=ANY(@children)", jobs);
        try
        {
            await writer.InsertNewTournamentData(0, [Child(First), Child(Second)]);
            // Simulate a successful legacy catalog commit with no outbox.
            await Reset();
            var preview = (await Reconcile(false, children)).ToArray();
            Check(preview.Length == 2 && preview.All(x => x.Outcome == "MissingReceipt" && x.Id == null)
                && !await store.PublishNext(sender, ct), "preview does not enqueue or send");
            await db.ExecuteAsync("""
                INSERT INTO public.standings(entrant_id,player_id,tournament_link,placement,entrants_num,gained_points,last_updated)
                VALUES (@first,900601,@first,1,16,90,now())
                """, new { first = First });
            Check((await Reconcile(true, [First])).Single().Outcome == "StandingsExist" &&
                !await store.PublishNext(sender, ct), "existing standings require review even without a receipt");
            await db.ExecuteAsync("DELETE FROM public.standings WHERE entrant_id=@first AND tournament_link=@first", new { first = First });
            foreach (int[] invalid in new int[][] { [], [First, First], [First, Parent + 1], [First, Second + 99] })
            {
                try { await Reconcile(true, invalid); throw new Exception("Invalid reconciliation accepted."); }
                catch (PostgresException ex) when (ex.SqlState == "22023") { }
                Check(!await store.PublishNext(sender, ct), "wrong-game, missing or duplicate targets roll back as a unit");
            }

            var queued = (await Reconcile(true, children)).ToArray();
            Check(queued.Length == 2 && queued.All(x => x.Outcome == "Queued" && x.Id.HasValue),
                "legacy recovery enqueues two specific brackets");
            var replay = (await Reconcile(true, children)).ToArray();
            Check(replay.All(x => x.Outcome == "Pending") && replay.Select(x => x.Id).SequenceEqual(queued.Select(x => x.Id)),
                "repeated recovery preserves both pending messages");

            // Simulate one broker acknowledgement, then an ambiguous timeout and a new process.
            Check(await store.PublishNext(sender, ct), "first publish acknowledged");
            sender.OnSend = _ => throw new TimeoutException("synthetic-only detail");
            try { await store.PublishNext(sender, ct); throw new Exception("Missing ambiguous send failure."); }
            catch (TimeoutException) { }
            Check(sender.Sends.Count == 2 && !await store.PublishNext(sender, ct), "timeout schedules a delay");
            var pending = await db.QuerySingleAsync<(Guid Id, int Child)>("""
                SELECT id,tournament_link FROM public.player_intake_outbox
                WHERE sent_at IS NULL AND last_error='PublishTransient' AND attempts=1 AND publish_token IS NULL
                """);
            Check(sender.Sends[1].MessageId == PlayerIntakeOutbox.MessagePrefix + pending.Id.ToString("N")
                && sender.Sends[0].MessageId != sender.Sends[1].MessageId, "one receipt key per bracket");
            using (var json = JsonDocument.Parse(sender.Sends[1].Body))
            {
                var command = json.RootElement.GetProperty("Command");
                Check(command.GetProperty("TournamentLink").GetInt32() == pending.Child &&
                    command.GetProperty("Topic").GetInt32() == (int)CommandRegistry.IntakePlayersByTournament,
                    "existing topic and real child ID survive serialization");
            }
            await db.ExecuteAsync("UPDATE public.player_intake_outbox SET available_at=now() WHERE id=@id", new { pending.Id });
            sender.OnSend = null;
            var replicas = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
                new PlayerIntakeOutbox(connection).PublishNext(sender, ct)));
            Check(replicas.Count(x => x) == 1 && sender.Sends.Count == 3 &&
                sender.Sends[2].MessageId == sender.Sends[1].MessageId, "only failed work replays, with the same identity");
            Check((await Reconcile(true, children)).All(x => x.Outcome == "Published"),
                "an absent worker receipt does not replay an acknowledged send");

            var token = Guid.NewGuid();
            Check(await store.TryStart(pending.Id, pending.Child, token, ct) == PlayerIntakeClaim.Acquired
                && await store.Renew(pending.Id, token, ct)
                && !await store.Renew(pending.Id, Guid.NewGuid(), ct)
                && !await store.Complete(pending.Id, Guid.NewGuid(), ct), "only the active worker can renew or complete");
            await writer.InsertNewTournamentData(0, [Child(pending.Child)]);
            await writer.InsertNewTournamentData(0, [Child(pending.Child)]);
            Check(await store.Complete(pending.Id, token, ct) && await store.PublishNext(sender, ct)
                && sender.Sends[^1].MessageId != sender.Sends[2].MessageId && !await store.PublishNext(sender, ct),
                "captures arriving during processing produce exactly one later refresh");
            Check(await store.TryStart(pending.Id, pending.Child, Guid.NewGuid(), ct) == PlayerIntakeClaim.Completed,
                "late redelivery of the old receipt cannot process the newer job");

            await Reset();
            var single = (await Reconcile(true, [First])).Single().Id!.Value;
            await db.ExecuteAsync("""
                UPDATE public.player_intake_outbox SET publish_token=gen_random_uuid(),attempts=1,
                    available_at=now()-interval '1 second' WHERE id=@single
                """, new { single });
            // The consumer can win the race against publisher acknowledgement.
            sender.OnSend = async _ =>
            {
                var owner = Guid.NewGuid();
                Check(await store.TryStart(single, First, owner, ct) == PlayerIntakeClaim.Acquired &&
                    await store.Complete(single, owner, ct), "consumer receipt during publisher request");
            };
            Check(await store.PublishNext(sender, ct) && (await Reconcile(true, [First])).Single().Outcome == "Completed"
                && !await store.PublishNext(sender, ct), "expired lease recovers and stale acknowledgement cannot reset completion");
            var last = (await Reconcile(true, [Second])).Single().Id!.Value;
            await db.ExecuteAsync("UPDATE public.player_intake_outbox SET attempts=7 WHERE id=@last", new { last });
            sender.OnSend = _ => throw new TimeoutException();
            try { await store.PublishNext(sender, ct); throw new Exception("Missing last send failure."); }
            catch (TimeoutException) { }
            Check((await Reconcile(true, [Second])).Single().Outcome == "Blocked"
                && !await store.PublishNext(sender, ct), "exhaustion leaves reviewable work without a retry storm");
            await writer.InsertNewTournamentData(0, [Child(Second)]);
            var observed = await db.QuerySingleAsync<DateTime>("""
                SELECT blocked_at FROM public.player_intake_outbox
                WHERE id=@last AND refresh_requested AND last_error='PublishExhausted'
                """, new { last });
            Task<bool> Resume(DateTime stamp) => db.ExecuteScalarAsync<bool>(
                "SELECT public.player_intake_resume(@last,@child,@stamp)", new { last, child = Second, stamp });
            Check(!await Resume(observed.AddSeconds(-1)) && await Resume(observed) && !await Resume(observed),
                "only the reviewed blocked state can resume, once");
            sender.OnSend = null;
            Check(await store.PublishNext(sender, ct) && sender.Sends[^1].MessageId == sender.Sends[^2].MessageId,
                "resuming deferred work reuses the reviewed receipt");
            var worker = Guid.NewGuid();
            Check(await store.TryStart(last, Second, worker, ct) == PlayerIntakeClaim.Acquired &&
                !await Resume(observed), "recovery cannot steal work from an active processor");
            await db.ExecuteAsync("UPDATE public.player_intake_outbox SET processing_until=now()-interval '1 second' WHERE id=@last", new { last });
            Check(!await store.PublishNext(sender, ct) && !await store.Complete(last, worker, ct)
                && (await Reconcile(false, [Second])).Single().Outcome == "Blocked",
                "expired processing is fenced for review instead of automatic duplicate execution");

            // A permanent broker rejection is distinct from a transient timeout.
            await Reset();
            await Reconcile(true, [First]);
            sender.OnSend = _ => throw new UnauthorizedAccessException("synthetic rejection");
            try { await store.PublishNext(sender, ct); throw new Exception("Missing publish rejection."); }
            catch (UnauthorizedAccessException) { }
            Check(await db.ExecuteScalarAsync<bool>("""
                SELECT last_error='PublishRejected' AND blocked_at IS NOT NULL AND attempts=1
                FROM public.player_intake_outbox WHERE tournament_link=@first
                """, new { first = First }) && !await store.PublishNext(sender, ct),
                "terminal broker rejection is retained for review on the first attempt");
            Console.WriteLine($"PASS player outbox recovery, publication, receipt races, fencing and retries ({assertions} assertions)");
        }
        finally
        {
            await Reset();
            await db.ExecuteAsync("DELETE FROM public.standings WHERE entrant_id=@first AND tournament_link=@first", new { first = First });
            await db.ExecuteAsync("DELETE FROM public.tournament_links WHERE id=ANY(@children) AND event_link=@parent",
                new { children, parent = Parent });
        }
    }

    private sealed class Sender : ServiceBusSender
    {
        public List<ServiceBusMessage> Sends { get; } = [];
        public Func<ServiceBusMessage, Task>? OnSend { get; set; }
        public override Task SendMessagesAsync(IEnumerable<ServiceBusMessage> messages, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = messages.Single();
            lock (Sends) Sends.Add(message);
            return OnSend?.Invoke(message) ?? Task.CompletedTask;
        }
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
