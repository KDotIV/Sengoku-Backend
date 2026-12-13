using Dapper;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuDispatcher.Library.Services.Players;
using SengokuProvider.Library.Models.Players;

namespace LocalEnvironment;

static class PlayerWriteChecks
{
    private const int Parent = 1_950_000_200; // Synthetic online parent from CatalogIntakeChecks.
    private const int First = 1_950_004_001;
    private const int Second = First + 1;
    private const int Ace = First + 10;
    private const int Rival = Ace + 1;
    private const int Entrant = First + 20;
    private const int Occupied = First + 30;

    public static async Task Run(string connection)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection);
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1")
            || settings.Database?.StartsWith("sengoku_local", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Player write checks require a disposable local database.");

        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        var keys = new { children = new[] { First, Second }, people = new[] { Ace, Rival, Rival + 1, Occupied },
            entrants = new[] { Entrant, Entrant + 1, Entrant + 2, Entrant + 3, Entrant + 4 }, occupied = Occupied, parent = Parent };
        if (await db.ExecuteScalarAsync<bool>("""
            SELECT to_regclass('sengoku_local_control.snapshot_metadata') IS NOT NULL
                OR EXISTS(SELECT FROM tournament_links WHERE id = ANY(@children))
                OR EXISTS(SELECT FROM players WHERE id = @occupied OR startgg_link = ANY(@people))
                OR EXISTS(SELECT FROM standings WHERE entrant_id = ANY(@entrants))
            """, keys))
            throw new InvalidOperationException("Player write tests require unused synthetic identities.");

        var application = "player-write-" + Guid.NewGuid().ToString("N");
        settings.ApplicationName = application;
        settings.Timeout = 5;
        var sender = new RepairQueue();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ServiceBusSettings:eventreceivedqueue"] = "event-repair";
        var writer = new PlayerIntakeService(settings.ConnectionString, config, sender);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var assertions = 0;
        void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Player write check failed: " + detail);
            assertions++;
        }
        Task<string> Snapshot() => db.ExecuteScalarAsync<string>("""
            SELECT jsonb_build_object(
                'players', (SELECT jsonb_agg(to_jsonb(p) ORDER BY id) FROM players p WHERE startgg_link = ANY(@people)),
                'standings', (SELECT jsonb_agg(to_jsonb(s) ORDER BY entrant_id) FROM standings s WHERE entrant_id = ANY(@entrants))
            )::text
            """, keys)!;
        async Task Rejected(Func<Task<int>> action, string message, string? reason = null)
        {
            var before = await Snapshot();
            var sink = new RejectionSink();
            var logger = new OperationLogger(sink, new OperationDataPolicy());
            try { await logger.RunAsync("PlayerWriteChecks.Save", action, forceNew: true); }
            catch (InvalidOperationException ex) when (ex.GetType() == typeof(InvalidOperationException)
                && ex.Message == message && ex.InnerException is null)
            {
                if (reason != null)
                    Check(sink.Rejections is [var stage] && stage.Data.Count == 1 && stage.Data["ReasonCode"] == reason,
                        $"only the safe reason {reason} is emitted once");
                Check(await Snapshot() == before, $"rejection preserves players and standings for {reason ?? message}");
                return;
            }
            throw new InvalidOperationException("Player write check expected rejection: " + message);
        }
        static PlayerData Player(int link, DateTime at, string name, int owner = 0) => new()
        {
            Id = Occupied, PlayerLinkID = link, PlayerName = name, UserLink = owner, LastUpdate = at
        };
        static PlayerStandingResult Result(int entrant, int link, int child, DateTime at, int points = 40) => new()
        {
            LastUpdated = at, EntrantsNum = 12,
            StandingDetails = new() { TournamentId = child, EventId = Parent, Placement = 2, LeaguePoints = points },
            TournamentLinks = new() { EntrantId = entrant, PlayerId = link, StandingId = entrant }
        };
        try
        {
            await db.ExecuteAsync("""
                INSERT INTO players(id,player_name,startgg_link,user_link) VALUES(@occupied,'Unrelated',@occupied,123);
                INSERT INTO tournament_links(id,event_link,game_id,url_slug,last_updated)
                SELECT child,@parent,64423,'tournament/synthetic/event/' || child,now() FROM unnest(@children) AS child
                """, keys);
            var earlier = await writer.GetCaptureTimeAsync(ct);
            var later = earlier.AddSeconds(1);
            Check(earlier.Kind == DateTimeKind.Utc, "the database clock is UTC");
            Check(await writer.SaveCaptureAsync([], [], ct) == 0, "valid empty capture");

            // Force two independent connections into the write phase at once. Their
            // brackets are distinct but they allocate the same players in reverse order.
            await using (var gate = await db.BeginTransactionAsync(ct))
            {
                await db.ExecuteAsync("SELECT id FROM tournament_links WHERE id = ANY(@children) FOR UPDATE", keys, gate);
                var left = writer.SaveCaptureAsync([Player(Ace, earlier, "Older", 42), Player(Rival, earlier, "Rival")],
                    [Result(Entrant, Ace, First, earlier), Result(Entrant + 1, Rival, First, earlier)], ct);
                var right = writer.SaveCaptureAsync([Player(Rival, later, "Rival"), Player(Ace, later, "Newer", 42)],
                    [Result(Entrant + 3, Rival, Second, later), Result(Entrant + 2, Ace, Second, later)], ct);
                await using var observer = new NpgsqlConnection(connection);
                await observer.OpenAsync(ct);
                while (await observer.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT count(*) FROM pg_stat_activity WHERE application_name = @application AND wait_event_type = 'Lock'
                    """, new { application }, cancellationToken: ct)) != 2)
                {
                    if (left.IsCompleted) await left;
                    if (right.IsCompleted) await right;
                    if (left.IsCompleted || right.IsCompleted)
                        throw new InvalidOperationException("One capture bypassed the tournament lock.");
                    await Task.Delay(20, ct);
                }
                await gate.RollbackAsync(ct);
                var counts = await Task.WhenAll(left, right);
                Check(counts.SequenceEqual([2, 2]), "overlapping player allocations settle both brackets");
            }

            Check(await db.ExecuteScalarAsync<bool>("""
                SELECT (SELECT count(*) FROM players WHERE startgg_link = ANY(@people)) = 3
                    AND EXISTS(SELECT FROM players WHERE id = @occupied AND player_name = 'Unrelated' AND user_link = 123)
                    AND EXISTS(SELECT FROM players WHERE startgg_link = @ace AND player_name = 'Newer' AND user_link = 42)
                    AND EXISTS(SELECT FROM players WHERE startgg_link = @rival AND user_link IS NULL)
                    AND (SELECT count(*) FROM standings s JOIN players p ON p.id = s.player_id WHERE entrant_id = ANY(@entrants)
                        AND p.startgg_link = CASE WHEN entrant_id % 2 = @parity THEN @ace ELSE @rival END) = 4
                """, new { keys.people, keys.occupied, keys.entrants, ace = Ace, rival = Rival, parity = Entrant % 2 }),
                "ID collisions preserve unrelated players and every standing references the canonical ID");

            var winner = Result(Entrant, Ace, First, later, 90);
            Check(await writer.SaveCaptureAsync([Player(Ace, later, "Newer")], [winner, winner], ct) == 1,
                "one result for duplicate entrants");
            Check(await writer.IntakePlayerStandingData([winner], ct) == 0, "identical replay is a no-op");
            Check(await writer.IntakePlayerStandingData([Result(Entrant, Ace, First, earlier, 1)], ct) == 0,
                "older historical captures cannot overwrite current standings");
            var newer = later.AddSeconds(1);
            var newest = newer.AddSeconds(1);
            await Task.WhenAll(
                writer.IntakePlayerStandingData([Result(Entrant, Ace, First, newest, 95)], ct),
                writer.SaveCaptureAsync([Player(Ace, newer, "Newer", 42)], [Result(Entrant, Ace, First, newer, 80)], ct));
            Check(await db.ExecuteScalarAsync<int>("SELECT gained_points FROM standings WHERE entrant_id = @entrant",
                new { entrant = Entrant }) == 95, "simultaneous historical and bracket updates keep the latest observation");
            newer = newest.AddSeconds(1);
            Check(await writer.InsertNewPlayerData([Player(Ace, newer, "Unverified")]) == 0,
                "a missing user cannot rewrite an established profile");
            await Rejected(() => writer.SaveCaptureAsync([Player(Ace, newer, "Wrong", 88)], [winner], ct),
                "Start.gg player already belongs to another user.", "PlayerUserConflict");
            const string ownership = "Entrant already belongs to another player or tournament.";
            await Rejected(() => writer.SaveCaptureAsync([Player(Rival + 1, newer, "Rollback")],
                [Result(Entrant, Rival + 1, First, newer)], ct), ownership, "EntrantPlayerConflict");
            await Rejected(() => writer.IntakePlayerStandingData([Result(Entrant, Ace, Second, newer)], ct),
                ownership, "EntrantTournamentConflict");
            await Rejected(() => writer.IntakePlayerStandingData([winner, Result(Entrant, Ace, First, later, 10)], ct),
                "A capture contains conflicting results for one entrant.");
            await Rejected(() => writer.SaveCaptureAsync([], [Result(Entrant, Rival + 1, First, newer)], ct),
                "Standing references an unknown Start.gg player.", "UnknownPlayer");
            var wrongParent = Result(Entrant, Ace, First, newer, 4);
            wrongParent.StandingDetails.EventId++;
            await Rejected(() => writer.IntakePlayerStandingData([wrongParent], ct),
                "Standing references a tournament owned by a different parent.", "TournamentParentConflict");

            // Force collisions on one synthetic profile and a skipped write on one new entrant.
            await db.ExecuteAsync("""
                CREATE FUNCTION player_write_collision() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    NEW.id := 1950004031;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER player_write_collision BEFORE INSERT ON public.players
                    FOR EACH ROW WHEN (NEW.startgg_link = 1950004013) EXECUTE FUNCTION player_write_collision();
                CREATE FUNCTION player_write_skip() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RETURN NULL;
                END $$;
                CREATE TRIGGER player_write_skip BEFORE INSERT ON public.standings
                    FOR EACH ROW WHEN (NEW.entrant_id = 1950004025) EXECUTE FUNCTION player_write_skip();
                """);
            try
            {
                await Rejected(() => writer.SaveCaptureAsync([Player(Rival + 1, newer, "Collision")],
                    [Result(Entrant, Rival + 1, First, newer)], ct), "Unable to allocate a unique local player ID.", "AllocationExhausted");
                await Rejected(() => writer.SaveCaptureAsync([Player(Ace, newer, "Rollback", 42)],
                    [Result(Entrant + 4, Ace, First, newer)], ct), ownership, "EntrantMissing");
            }
            finally
            {
                await db.ExecuteAsync("""
                    DROP TRIGGER player_write_skip ON public.standings;
                    DROP FUNCTION player_write_skip();
                    DROP TRIGGER player_write_collision ON public.players;
                    DROP FUNCTION player_write_collision();
                    """);
            }

            const string missingTournament = "Player standings reference a missing tournament. No changes were saved.";
            await Rejected(() => writer.SaveCaptureAsync([], [Result(Entrant, Ace, Second + 1, newer)], ct), missingTournament);
            Check(sender.Attempts == 0, "current bracket failures cannot trigger a recursive repair");
            await Rejected(() => writer.IntakePlayerStandingData([Result(Entrant, Ace, First, newer, 5),
                Result(Entrant + 1, Rival, Second + 1, newer), Result(Entrant + 2, Ace, Second + 2, newer)], ct), missingTournament);
            Check(sender.Attempts == 1, "one repair request per missing parent never becomes a successful batch");
            sender.Accept = false;
            await Rejected(() => writer.IntakePlayerStandingData([Result(Entrant, Ace, Second + 1, newer)], ct), "Tournament repair was not accepted.");
            Check(sender.Attempts == 2, "a rejected repair is not sent twice");
            Check(await db.ExecuteScalarAsync<bool>("""
                SELECT NOT EXISTS(SELECT FROM players WHERE startgg_link = @missing)
                    AND EXISTS(SELECT FROM players WHERE startgg_link = @ace AND user_link = 42 AND player_name = 'Newer')
                    AND EXISTS(SELECT FROM standings WHERE entrant_id = @entrant AND gained_points = 95 AND tournament_link = @first)
                """, new { missing = Rival + 1, ace = Ace, entrant = Entrant, first = First }),
                "stale, conflicting and incomplete writes preserve owners, standings and atomicity");
            Console.WriteLine($"PASS player identity collisions, overlapping captures, stale writes, rollback and recovery ({assertions} assertions)");
        }
        finally
        {
            await db.ExecuteAsync("""
                DELETE FROM standings WHERE entrant_id = ANY(@entrants);
                DELETE FROM players WHERE startgg_link = ANY(@people);
                DELETE FROM tournament_links WHERE id = ANY(@children) AND event_link = @parent
                """, keys);
        }
    }

    private sealed class RejectionSink : IOperationSink
    {
        public List<OperationStage> Rejections { get; } = [];
        public void Write(OperationPackage package) =>
            Rejections.AddRange(package.Stages.Where(stage => stage.Title == "PlayerIntake.Rejected"));
    }

    private sealed class RepairQueue : IAzureBusApiService
    {
        public int Attempts { get; private set; }
        public bool Accept { get; set; } = true;
        public Task<bool> SendBatchAsync(string? queueName, string messages)
        {
            Attempts++;
            return Task.FromResult(Accept && queueName == "event-repair");
        }
    }
}
