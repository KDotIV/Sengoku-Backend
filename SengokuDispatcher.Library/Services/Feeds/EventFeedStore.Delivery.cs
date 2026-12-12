using SengokuDispatcher.Library.Models.Feeds;
using Dapper;
using Npgsql;
using Microsoft.AspNetCore.DataProtection;
using SengokuProvider.Library.Services.Events;
using SengokuProvider.Library.Models.Feeds;
using System.Data;
using System.Text.Json;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Services.Feeds;

public sealed partial class EventFeedStore
{
    public Task<int> DiscoverNewTournaments(CancellationToken ct) => Database(conn => conn.ExecuteScalarAsync<int>(
        new CommandDefinition("SELECT event_feed_edition_maintenance()", cancellationToken: ct)), ct);

    public Task<bool> PrepareNext(IEventFeedQueryService events, CancellationToken ct) => Database(async conn =>
    {
        // Hold the feed lock until its snapshot and next scheduled time are committed together.
        await using var tx = await conn.BeginTransactionAsync(ct);
        CommandDefinition Cmd(string sql, object? values = null) => new(sql, values, tx, cancellationToken: ct);

        var feed = await conn.QueryFirstOrDefaultAsync<FeedRow>(Cmd($"SELECT {Columns} FROM event_feed_next_edition_due()"));
        if (feed == null) return false;

        var filter = JsonSerializer.Deserialize<EventFeedFilter>(feed.Filters)!;
        var work = feed.ScheduleMode == "OnInsert" ? await LoadWork(tx, feed.Id, ct) : [];
        if (feed.ScheduleMode == "OnInsert" && work.Length == 0) return false;
        bool reconnect = work.Any(w => w.EditionId == 0);
        if (reconnect) work = work.Where(w => w.EditionId == 0).ToArray();
        var processed = work.Select(w => w.EditionId).ToArray();
        int[] announced = [];
        string? payload = null;
        var status = "Skipped";
        var outcome = "NoMatches";
        try
        {
            // Scheduled digests drain a previous oversized snapshot before starting a new one.
            // Completed deliveries retain only the non-secret overflow cursor, never the message or destination.
            int[] deferred = [];
            if (feed.ScheduleMode != "OnInsert")
            {
                var previous = await conn.QueryFirstOrDefaultAsync<string?>(Cmd("""
                    SELECT CASE WHEN status='Sent' AND (payload->>'SubscriptionVersion')::integer=@version
                        THEN (payload->'DeferredEditionIds')::text END FROM event_feed_deliveries
                    WHERE subscription_id=@id ORDER BY scheduled_for DESC LIMIT 1
                    """, new { id = feed.Id, version = feed.Version }));
                if (previous != null) deferred = JsonSerializer.Deserialize<int[]>(previous) ?? [];
            }
            var preview = feed.ScheduleMode == "OnInsert"
                ? await events.GetEditionFeedEvents(filter, DateTime.UtcNow, reconnect ? null : processed, feed.Id, ct)
                : deferred.Length > 0
                    ? await events.GetEditionFeedEvents(filter, DateTime.UtcNow, deferred, Guid.Empty, ct)
                    : await events.GetUpcomingFeedEvents(filter, DateTime.UtcNow, ct);
            var digest = BuildDigest(feed, filter, preview, deferred, out announced);
            if (digest is not null)
            {
                payload = JsonSerializer.Serialize(digest);
                status = "Pending";
                outcome = "Queued";
            }
        }
        // An administrator can retire a selected catalogue entry. Pause this feed without blocking other owners.
        catch (ArgumentException) { status = "Failed"; outcome = "InvalidFiltersOrEventData"; OperationLog.Current?.Reject(outcome); }
        OperationLog.Data(("FeedId", feed.Id), ("Outcome", outcome));
        var deliveryId = Guid.NewGuid();
        await conn.ExecuteAsync(Cmd("SELECT event_feed_enqueue_v2(@deliveryId,@id,@scheduled,@status,CAST(@payload AS jsonb),@outcome,CAST(@insertedIds AS integer[]))",
            new { deliveryId, id = feed.Id, scheduled = feed.NextRunAtUtc, status, payload, outcome, insertedIds = Array.Empty<int>() }));
        if (status == "Pending")
        {
            var expires = Expiration(work, announced);
            var updated = await conn.ExecuteAsync(Cmd("UPDATE event_feed_deliveries SET expires_at=@expires WHERE id=@deliveryId", new { expires, deliveryId }));
            if (updated != 1) throw new InvalidOperationException("Delivery snapshot was not reserved.");
            if (work.Length > 0)
                await ReserveEditions(tx, feed.Id, deliveryId, announced, ct);
        }
        // Keep the original change times through cooldown. If the oldest reservation
        // expires before dispatch, maintenance can still prepare the younger changes.
        if (processed.Length > 0 && status != "Pending")
            await conn.ExecuteAsync(Cmd("DELETE FROM event_feed_edition_work WHERE subscription_id=@id AND edition_id=ANY(@processed)", new { id = feed.Id, processed }));
        await tx.CommitAsync(ct);
        OperationLog.Event("Database.Committed", ("Committed", true));
        return true;
    }, ct);

    private sealed record EditionWork(int EditionId, int ParentId, DateTime CreatedAt);

    // MaxEvents applies to matching parents, not to the first changes that reached the queue.
    // The subscription lock serializes new work. Only consume the IDs read for this snapshot.
    private static async Task<EditionWork[]> LoadWork(NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        (await tx.Connection!.QueryAsync<EditionWork>(new CommandDefinition("""
            SELECT w.edition_id AS EditionId, COALESCE(e.edition_id,w.edition_id) AS ParentId, w.created_at AS CreatedAt
            FROM event_feed_edition_work w
            LEFT JOIN event_feed_editions e ON e.edition_id<0 AND e.link_id=w.edition_id
            WHERE w.subscription_id=@id AND w.created_at>now()-interval '7 days'
            FOR UPDATE OF w
            """, new { id }, tx, cancellationToken: ct))).ToArray();

    private static DateTime Expiration(EditionWork[] work, int[] announced)
    {
        if (work.Length == 0) return DateTime.UtcNow.AddDays(7);
        // A stale unrelated change must not shorten the lifetime of a new matching digest.
        var included = work.Where(w => w.EditionId == 0 || announced.Contains(w.ParentId));
        return included.Select(w => w.CreatedAt).DefaultIfEmpty(work.Min(w => w.CreatedAt)).Min().AddDays(7);
    }

    private static Task ReserveEditions(NpgsqlTransaction tx, Guid id, Guid deliveryId, int[] announced, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(new CommandDefinition("""
            INSERT INTO event_feed_edition_history(subscription_id,edition_id,delivery_id)
            SELECT @id,edition,@deliveryId FROM unnest(@announced) edition
            """, new { id, deliveryId, announced }, tx, cancellationToken: ct));

    private static EventDigest? BuildDigest(FeedRow feed, EventFeedFilter filter, EventFeedPreview preview,
        int[] deferred, out int[] announced)
    {
        announced = [];
        if (preview.Events.Count == 0) return null;
        var digest = new EventDigest(feed.Name, preview.Events.Select(e => new DigestEvent(e.Name, e.UrlSlug, e.StartTimeUtc,
            e.IsOnline ? "Online" : string.Join(", ", new[] { e.City, e.State }.Where(s => !string.IsNullOrWhiteSpace(s))), e.Entrants,
            e.Brackets.Select(b => new DigestBracket(b.GameId, b.GameName, b.TournamentId, b.UrlSlug, b.StartTimeUtc, b.Entrants)).ToArray(), e.EndTimeUtc)).ToArray(),
            preview.HasMore, GameOrder: filter.GameIds, SubscriptionVersion: feed.Version);
        var take = DiscordTimelineTemplate.FittingEventCount(digest);
        announced = preview.Events.Take(take).Select(e => e.EditionId).Distinct().ToArray();
        var remaining = preview.Events.Skip(take).Select(e => e.EditionId).ToArray();
        // A changed MaxEvents must not discard the tail of an existing scheduled cursor.
        if (deferred.Length > 0 && preview.HasMore)
            remaining = remaining.Concat(deferred.Except(preview.Events.Select(e => e.EditionId))).Distinct().ToArray();
        digest = digest with { Events = digest.Events.Take(take).ToArray(), HasMore = preview.HasMore || remaining.Length > 0,
            DeferredEditionIds = remaining };
        _ = DiscordEventFeedOutlet.Payload(digest);
        return digest;
    }

    private static async Task<bool> RefreshFirstAttempt(NpgsqlTransaction tx, DispatchRow job, CancellationToken ct)
    {
        var conn = tx.Connection!;
        var subscriptionId = job.FeedId;
        var key = new { subscriptionId, deliveryId = job.Id };
        CommandDefinition Cmd(string sql, object? args = null) => new(sql, args ?? key, tx, cancellationToken: ct);
        var feed = await conn.QuerySingleOrDefaultAsync<FeedRow>(Cmd($"""
            SELECT {Columns} FROM event_feed_delivery_targets
            WHERE id=@subscriptionId AND schedule_mode='OnInsert'
            """));
        if (feed is null) return true;

        // Only this unattempted delivery's reservations can be reconsidered. Restore them
        // with their original expiry so a displaced parent survives a full message.
        await conn.ExecuteAsync(Cmd("""
            WITH released AS (
                DELETE FROM event_feed_edition_history
                WHERE subscription_id=@subscriptionId AND delivery_id=@deliveryId
                RETURNING edition_id
            )
            INSERT INTO event_feed_edition_work(subscription_id,edition_id,created_at)
            SELECT @subscriptionId,r.edition_id,d.expires_at-interval '7 days'
            FROM released r JOIN event_feed_deliveries d ON d.id=@deliveryId
            ON CONFLICT DO NOTHING
            """));
        var work = await LoadWork(tx, subscriptionId, ct);
        var processed = work.Select(w => w.EditionId).ToArray();
        var filter = JsonSerializer.Deserialize<EventFeedFilter>(feed.Filters)!;
        var preview = await EventQueryService.GetDeliveryEvents(tx, filter, DateTime.UtcNow,
            processed.Contains(0) ? null : processed, subscriptionId, ct);
        var digest = BuildDigest(feed, filter, preview, [], out var announced);
        if (digest?.HasMore != true)
            await conn.ExecuteAsync(Cmd("""
                DELETE FROM event_feed_edition_work WHERE subscription_id=@subscriptionId AND edition_id=ANY(@processed)
                """, new { subscriptionId, processed }));

        if (digest is null)
        {
            await conn.ExecuteAsync(Cmd("""
                UPDATE event_feed_deliveries SET status='Skipped',outcome='NoMatches',completed_at=clock_timestamp(),
                    payload=NULL,destination_protected=NULL,attempts=0,sending_at=NULL
                WHERE id=@deliveryId AND subscription_id=@subscriptionId AND status='Sending' AND attempts=1
                """));
            return false;
        }

        job.Payload = JsonSerializer.Serialize(digest);
        var updated = await conn.ExecuteAsync(Cmd("""
            UPDATE event_feed_deliveries SET payload=CAST(@payload AS jsonb),expires_at=@expires
            WHERE id=@deliveryId AND subscription_id=@subscriptionId AND status='Sending' AND attempts=1
            """, new { subscriptionId, deliveryId = job.Id, payload = job.Payload, expires = Expiration(work, announced) }));
        if (updated != 1) throw new InvalidOperationException("The delivery claim changed during refresh.");
        await ReserveEditions(tx, subscriptionId, job.Id, announced, ct);
        return true;
    }

    private Task<DispatchRow?> ClaimNext(CancellationToken ct) => Database<DispatchRow?>(async conn =>
    {
        // Retry only a PostgreSQL serialization abort, before any network delivery.
        for (var attempt = 1; ; attempt++)
        {
            try { return await ClaimAvailable(conn, ct); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), ct);
            }
        }
    }, ct);

    private static async Task<DispatchRow?> ClaimAvailable(NpgsqlConnection conn, CancellationToken ct)
    {
        while (true)
        {
            // The parent matcher and bracket expansion must see the same catalog.
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            // The existing claim locks the subscription and handles expiry. Undo the entire claim
            // before deferring so attempts, sending_at and the encrypted snapshot stay intact.
            await tx.SaveAsync("before_claim", ct);
            var job = await conn.QueryFirstOrDefaultAsync<DispatchRow>(new CommandDefinition(
                "SELECT * FROM event_feed_claim_current()", transaction: tx, cancellationToken: ct));
            if (job != null)
            {
                var due = await conn.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
                    SELECT max(d.completed_at) + make_interval(hours => f.cooldown_hours)
                    FROM event_feed_deliveries d
                    JOIN event_feed_subscriptions s ON s.id=d.subscription_id
                    JOIN event_feeds f ON f.id=s.feed_id
                    WHERE d.subscription_id=@subscriptionId AND d.status='Sent' AND f.cooldown_hours>0
                      AND d.completed_at > clock_timestamp() - make_interval(hours => f.cooldown_hours)
                    GROUP BY f.cooldown_hours
                    """, new { subscriptionId = job.FeedId }, tx, cancellationToken: ct));
                if (due.HasValue)
                {
                    await tx.RollbackAsync("before_claim", ct);
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE event_feed_deliveries SET next_attempt_at=greatest(next_attempt_at,@due)
                        WHERE id=@id AND status='Pending'
                        """, new { job.Id, due }, tx, cancellationToken: ct));
                    await tx.CommitAsync(ct);
                    continue; // Another subscription can be ready in the same worker cycle.
                }
                // The database increments attempts when claiming. Never change a retry or
                // reopen an ambiguous delivery. Commit the refreshed payload before HTTP.
                if (job.Attempts == 1)
                {
                    await tx.SaveAsync("before_refresh", ct);
                    try
                    {
                        if (!await RefreshFirstAttempt(tx, job, ct))
                        {
                            await tx.CommitAsync(ct);
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or JsonException or PostgresException { SqlState: "P4000" })
                    {
                        await tx.RollbackAsync("before_refresh", ct);
                        await conn.ExecuteAsync(new CommandDefinition(
                            "SELECT event_feed_complete(@id,'Rejected',NULL,1)", new { job.Id }, tx, cancellationToken: ct));
                        await tx.CommitAsync(ct);
                        OperationLog.Current?.Reject("InvalidFiltersOrEventData");
                        continue;
                    }
                }
            }
            await tx.CommitAsync(ct);
            return job;
        }
    }

    public async Task<bool> DispatchNext(IEventFeedOutlet outlet, CancellationToken ct)
    {
        var job = await ClaimNext(ct);
        if (job == null) return false;
        OperationLog.Data(("MessageId", job.Id));
        DeliveryResult result;
        try
        {
            var destination = _protector.Unprotect(job.DestinationProtected);
            var digest = JsonSerializer.Deserialize<EventDigest>(job.Payload)!;
            result = await outlet.Send(destination, digest, ct);
        }
        catch (System.Security.Cryptography.CryptographicException) { result = new("SecretUnavailable"); }
        catch (ArgumentException) { result = new("Rejected"); }
        catch (JsonException) { result = new("Rejected"); }
        catch (Exception) { result = new("Unknown"); }
        OperationLog.Data(("Outcome", result.Status));
        if (result.Status == "Retry") OperationLog.Current?.Pending();
        else if (result.Status != "Sent") OperationLog.Current?.Reject("DeliveryNotConfirmed");

        // Finalize ambiguous cancellation even when shutdown cancelled the caller token.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var sent = result.Status == "Sent" ? JsonSerializer.Deserialize<EventDigest>(job.Payload) : null;
        var remainder = sent?.DeferredEditionIds;
        await Database(async conn =>
        {
            await using var tx = await conn.BeginTransactionAsync(cleanup.Token);
            var completed = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT event_feed_complete(@id,@outcome,@messageId,@delay)",
                new { id = job.Id, outcome = result.Status, messageId = result.MessageId, delay = Math.Max(1, result.RetryAfterSeconds) }, tx, cancellationToken: cleanup.Token));
            // Completion clears the sensitive snapshot. Save the ID-only cursor atomically with
            // its acknowledgement so Daily/Interval overflow survives worker restarts and long cadences.
            if (completed && remainder is { Length: > 0 })
                await conn.ExecuteAsync(new CommandDefinition("UPDATE event_feed_deliveries SET payload=CAST(@cursor AS jsonb) WHERE id=@id AND status='Sent'",
                    new { id = job.Id, cursor = JsonSerializer.Serialize(new { DeferredEditionIds = remainder, sent!.SubscriptionVersion }) }, tx, cancellationToken: cleanup.Token));
            await tx.CommitAsync(cleanup.Token);
            return completed;
        }, cleanup.Token);
        return true;
    }

    public Task<int> RecoverInterrupted(CancellationToken ct) => Database(conn => conn.ExecuteScalarAsync<int>(
        new CommandDefinition("SELECT event_feed_recover()", cancellationToken: ct)), ct);
}
