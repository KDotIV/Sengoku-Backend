using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using SengokuDispatcher.Library.Services.Comms;
using SengokuDispatcher.Library.Workflows.Legends;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Leagues;
using SengokuProvider.Library.Services.Legends;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Security.Claims;
using System.Net;
using System.Net.Http.Json;

// Runs through the real service and production migration in a disposable schema.
static class LeagueScoringChecks
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int Main = 7101;
    private const int Other = 7102;
    private const int Ace = 8101;
    private const int Strive = 33945;
    private const int Sf6 = 43868;

    public static async Task Run(string connectionString)
    {
        var safety = new NpgsqlConnectionStringBuilder(connectionString);
        Check(safety.Host is "127.0.0.1" or "localhost" or "::1" &&
            safety.Database?.StartsWith("sengoku_local", StringComparison.Ordinal) == true,
            "Only an isolated loopback sengoku_local database may run scoring integration");
        var schema = "league_scoring_tests_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"CREATE SCHEMA {schema}");
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
            await using var db = new NpgsqlConnection(scoped);
            await db.OpenAsync();
            await Seed(db);
            var migration = (await File.ReadAllTextAsync("database/migrations/004_league_scoring.sql"))
                .Replace("public.", schema + ".", StringComparison.Ordinal);
            await db.ExecuteAsync(migration, commandTimeout: 60);
            await db.ExecuteAsync(migration, commandTimeout: 60);
            await using var source = NpgsqlDataSource.Create(scoped);
            var service = new LeagueScoringService(source);

            foreach (var ids in new int[][] { [], [0], [-1], [Main, 0] })
                await Reject(() => service.RecalculateAsync(ids), "invalid ID set");
            await Reject(() => service.RecalculateAsync(null!), "null ID set");
            Check(await service.GetAsync(7999) is null, "Missing league read is distinct from empty");
            var pending = await Read(service, Main);
            Check(pending.GetProperty("revision").ValueKind == JsonValueKind.Null &&
                Text(pending, "freshness") == "pending" && pending.GetProperty("games").GetArrayLength() == 0,
                "Before publication the read is pending, not a fabricated empty score");
            await Reject(() => service.RecalculateAsync([Main, 7999]), "unknown league rejects whole request");
            Check((await Read(service, Main)).GetProperty("revision").ValueKind == JsonValueKind.Null,
                "Unknown scope cannot partially publish a valid league");

            var first = await Publish(service, [Main, Other, Main, 7103, 7104, 7106, 7107, 7108]);
            Check(first.GetProperty("successfulPayers").EnumerateArray().All(id => id.GetInt32() > 1),
                "SuccessfulPayers contains actual player identities, never affected-row counts");
            Check(first.GetProperty("publications").GetArrayLength() == 7, "Duplicate league IDs are deduplicated");
            var baseline = await Read(service, Main);
            Check(baseline.GetProperty("isBaseline").GetBoolean(), "Historical rebuild is explicit baseline");
            Check(Int(Player(baseline, Strive, Ace), "currentScore") == 180 &&
                Int(Player(baseline, Sf6, Ace), "currentScore") == 650,
                "Baseline selects independent best-three game totals");
            Check(Player(baseline, Strive, Ace).GetProperty("previousScore").ValueKind == JsonValueKind.Null &&
                Player(baseline, Strive, Ace).GetProperty("scoreChange").ValueKind == JsonValueKind.Null,
                "Legacy membership total does not invent a historical gain");
            Check(await db.ExecuteScalarAsync<int>("SELECT current_score FROM player_leagues WHERE player_id=@Ace AND league_id=@Main", new { Ace, Main }) == 830,
                "Compatibility total sums the per-game totals");
            var legacy = new LegendQueryService(scoped, null!, new CommonDatabaseService(scoped), null!);
            var saved = await legacy.GetCurrentLeaderBoardResults([Main, Other], [Ace]);
            Check(saved.Count == 2 && saved.Single(row => row.LeagueId == Main).CurrentScore == 830,
                "Nonempty saved-score read maps real aggregate columns");
            var empty = await Read(service, 7103);
            Check(empty.GetProperty("revision").ValueKind == JsonValueKind.Number && empty.GetProperty("games").GetArrayLength() == 0 &&
                Text(empty, "freshness") == "current", "Published empty league is current with a revision");
            var unknown = Player(await Read(service, 7106), null, Ace);
            Check(Int(unknown, "currentScore") == 15 && unknown.GetProperty("lastResultUpdatedAt").ValueKind == JsonValueKind.Null,
                "Unknown game and source timestamp remain explicit nulls");

            await db.ExecuteAsync("""
                UPDATE standings SET gained_points=CASE entrant_id WHEN 9102 THEN 70 WHEN 9103 THEN 50 WHEN 9104 THEN 30 ELSE 700 END
                WHERE entrant_id IN (9102,9103,9104,9105);
                """);
            Check(Text(await Read(service, Main), "freshness") == "pending", "Source correction marks last publication pending");
            await Publish(service, [Other, Main]);
            var updated = await Read(service, Main);
            AssertScore(Player(updated, Strive, Ace), 210, 180, 30, 3, 1);
            AssertScore(Player(updated, Sf6, Ace), 700, 650, 50, 1, 1);
            Check(Player(updated, Strive, Ace).GetProperty("countedTournamentIds").EnumerateArray().Select(value => value.GetInt32())
                .SequenceEqual([9101, 9102, 9103]), "Stable best-three tournament IDs");
            AssertScore(Player(updated, Strive, 8102), 210, 210, 0, 1, 1);
            AssertScore(Player(updated, Strive, 8103), 0, 0, 0, 1, 3);
            AssertScore(Player(updated, Strive, 8104), -5, -5, 0, 1, 4);
            Check(Int(Player(await Read(service, Other), Strive, Ace), "scoreChange") == 30,
                "Same player in another league uses that league's previous score");
            var whole = await db.QuerySingleAsync<(int Score, int Change)>(
                "SELECT current_score,score_change FROM player_leagues WHERE league_id=@Main AND player_id=@Ace", new { Main, Ace });
            Check(whole == (910, 80), "Committed compatibility total/change is 910/+80");
            var freshService = new LeagueScoringService(source);
            Check((await Read(freshService, Main)).GetRawText() == updated.GetRawText(), "Fresh service reads the complete committed publication");
            var replay = await Publish(service, [Main]);
            Check(replay.GetProperty("publications")[0].GetProperty("noOp").GetBoolean() &&
                (await Read(service, Main)).GetRawText() == updated.GetRawText(),
                "Identical retries preserve revision, timestamp and prior delta");
            await db.ExecuteAsync("UPDATE standings SET last_updated=now() WHERE entrant_id=9101");
            await Publish(service, [Main]);
            Check((await Read(service, Main)).GetRawText() == updated.GetRawText(),
                "Polling-only timestamp changes do not erase prior deltas");
            await db.ExecuteAsync("UPDATE standings SET gained_points=gained_points WHERE entrant_id=9101");
            await Publish(service, [Main]);
            Check((await Read(service, Main)).GetRawText() == updated.GetRawText(),
                "Restating an unchanged scoring value preserves revision, timestamp and delta");

            await db.ExecuteAsync("""
                INSERT INTO tournament_links(id,game_id) VALUES(9106,33945);
                INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9106,7101);
                INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points) VALUES(9106,8101,9106,10);
                """);
            await Publish(service, [Main]);
            var outside = await Read(service, Main);
            Check(Long(outside, "revision") > Long(updated, "revision"), "New noncounting result still publishes a changed input revision");
            AssertScore(Player(outside, Strive, Ace), 210, 210, 0, 3, 1);

            // Duplicate joins/results cannot occupy another slot. An explicitly selected
            // current entrant can be corrected downward without resurrecting another entrant.
            await db.ExecuteAsync("""
                INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points,placement,entrants_num)
                SELECT 9190,player_id,tournament_link,gained_points,placement,entrants_num FROM standings WHERE entrant_id=9101;
                """);
            await Publish(service, [Main]);
            Check(Int(Player(await Read(service, Main), Strive, Ace), "currentScore") == 210, "Identical duplicate source result is collapsed");
            var legacyBest = (await legacy.GetLeaderboardResultsByLeagueId([Main], 3)).Where(row => row.PlayerId == Ace && row.GameId == Strive).ToArray();
            Check(legacyBest.Length == 3 && legacyBest.Select(row => row.TournamentId).Distinct().Count() == 3 &&
                legacyBest.Sum(row => row.GainedPoints) == 210, "Legacy result adapter deduplicates before applying topN");
            await db.ExecuteAsync("SELECT league_scoring_select_current_result(8101,9101,9101); UPDATE standings SET gained_points=40 WHERE entrant_id=9101");
            await Publish(service, [Main]);
            AssertScore(Player(await Read(service, Main), Strive, Ace), 160, 210, -50, 3, 2);
            Check((await legacy.GetLeaderboardResultsByLeagueId([Main], 3)).Where(row => row.PlayerId == Ace && row.GameId == Strive)
                .Sum(row => row.GainedPoints) == 160, "Legacy result rows use the same current lower correction");
            await db.ExecuteAsync("DELETE FROM standings WHERE entrant_id=9102");
            await Publish(service, [Main]);
            AssertScore(Player(await Read(service, Main), Strive, Ace), 120, 160, -40, 3, 2);
            await db.ExecuteAsync("DELETE FROM standings WHERE entrant_id=9101");
            await Publish(service, [Main]);
            AssertScore(Player(await Read(service, Main), Strive, Ace), 90, 120, -30, 3, 2);
            Check(!Player(await Read(service, Main), Strive, Ace).GetProperty("countedTournamentIds").EnumerateArray()
                .Any(value => value.GetInt32() == 9101), "Deleting the corrected current result cannot resurrect an older higher duplicate");
            await db.ExecuteAsync("DELETE FROM standings WHERE player_id=8101 AND tournament_link IN (9101,9102,9103,9104,9106)");
            await Publish(service, [Main]);
            AssertScore(Player(await Read(service, Main), Strive, Ace), 0, 90, -90, 0, null);
            Check(await db.ExecuteScalarAsync<int>("SELECT current_score FROM player_leagues WHERE league_id=@Main AND player_id=@Ace", new { Main, Ace }) == 700,
                "Clearing one game retains only the other game's compatibility total");

            await db.ExecuteAsync("""
                INSERT INTO tournament_links(id,game_id) VALUES(9140,33945);
                INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9140,7104);
                INSERT INTO player_leagues(player_id,league_id,player_name) VALUES(8101,7104,'Ace');
                INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points) VALUES(9140,8101,9140,25);
                """);
            await Publish(service, [7104]);
            var firstAfterEmpty = await Read(service, 7104);
            Check(!firstAfterEmpty.GetProperty("isBaseline").GetBoolean(), "Trusted empty baseline permits actual first gain");
            AssertScore(Player(firstAfterEmpty, Strive, Ace), 25, 0, 25, 1, 1);

            await Reject(() => service.RecalculateAsync([7109]), "Ambiguous historical duplicates reject publication");
            Check((await Read(service, 7109)).GetProperty("revision").ValueKind == JsonValueKind.Null,
                "Conflicting duplicates cannot publish fabricated scores");
            await db.ExecuteAsync("""
                INSERT INTO tournament_links(id,game_id) VALUES(9151,33945),(9152,33945);
                INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9151,7105),(9152,7105);
                INSERT INTO player_leagues(player_id,league_id,player_name) VALUES(8101,7105,'Ace');
                INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points) VALUES(9151,8101,9151,2147483647),(9152,8101,9152,1);
                """);
            await Reject(() => service.RecalculateAsync([7105]), "Checked sum rejects overflow");
            Check((await Read(service, 7105)).GetProperty("revision").ValueKind == JsonValueKind.Null,
                "Overflow cannot partially publish");

            await CheckAtomicFailure(db, service);
            await CheckConcurrency(scoped, db, service);
            await CheckRemovalAndStableTies(db, service);
            await CheckHttp(scoped, db, service);
            await CheckExplicitSourceRepair(db, service);
            await CheckRetryClassification(db, service);
            await CheckDeferredRefresh(db, service);
            await CheckReplicaRetryGate(db, service);
            await CheckSourceRace(scoped, db, service);
            await CheckAmbiguousIngestionBatch(db, service);
            await CheckEntrantCorrectionAndTimestamp(scoped, db, service);
            Console.WriteLine("PASS league scoring PostgreSQL migration, canonical results, best-three per-game publication, ranks, baselines/deltas, replay, clearing, concurrency and atomic rollback");
        }
        finally { await admin.ExecuteAsync($"DROP SCHEMA {schema} CASCADE"); }
    }

    private static async Task CheckAmbiguousIngestionBatch(NpgsqlConnection db, ILeagueScoringService service)
    {
        await db.ExecuteAsync("""
            INSERT INTO leagues(id,name) VALUES(7112,'Synthetic conflicting ingestion batch');
            INSERT INTO player_leagues(player_id,league_id,player_name) VALUES(8101,7112,'Ace');
            INSERT INTO tournament_links(id,game_id) VALUES(9220,33945);
            INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9220,7112);
            INSERT INTO standings(entrant_id,player_id,tournament_link,placement,entrants_num,gained_points) VALUES
              (9221,8101,9220,1,16,40),(9222,8101,9220,1,16,40);
            """);
        await Publish(service, [7112]);
        foreach (var order in new[] { new[] { 9221, 9222 }, new[] { 9222, 9221 } })
        {
            var before = await Read(service, 7112);
            await using (var transaction = await db.BeginTransactionAsync())
            {
                foreach (var id in order)
                    await db.ExecuteAsync("UPDATE standings SET gained_points=@points WHERE entrant_id=@id", new { id, points = id == 9221 ? 41 : 91 }, transaction);
                await transaction.CommitAsync();
            }
            Exception? failure = null;
            try { await service.RecalculateAsync([7112]); }
            catch (Exception error) { failure = error; }
            Check(failure is LeagueScoringConflictException { InnerException: PostgresException { SqlState: "SG409" } },
                "Conflicting rows corrected in one ingestion transaction stay ambiguous regardless of update order");
            var rejected = await Read(service, 7112);
            Check(Long(rejected, "revision") == Long(before, "revision") &&
                Int(Player(rejected, Strive, Ace), "currentScore") == Int(Player(before, Strive, Ace), "currentScore"),
                "Ambiguous batch preserves the last complete publication");
            await db.ExecuteAsync("UPDATE standings SET gained_points=gained_points,last_updated=now() WHERE entrant_id=9221");
            Exception? pollFailure = null;
            try { await service.RecalculateAsync([7112]); }
            catch (Exception error) { pollFailure = error; }
            Check(pollFailure is LeagueScoringConflictException, "Later polling cannot establish authority between conflicting entrants");
            await db.ExecuteAsync("UPDATE standings SET gained_points=40 WHERE entrant_id IN(9221,9222)");
            await Publish(service, [7112]);
            Check(Int(Player(await Read(service, 7112), Strive, Ace), "currentScore") == 40 &&
                Int(Player(await Read(service, 7112), Strive, Ace), "scoringResultCount") == 1,
                "A later identical corrected batch collapses the duplicates without choosing a higher score");
        }
        foreach (var order in new[] { new[] { 9221, 9222 }, new[] { 9222, 9221 } })
        {
            var before = await Read(service, 7112);
            await using (var transaction = await db.BeginTransactionAsync())
            {
                foreach (var id in order)
                    await db.ExecuteAsync("UPDATE standings SET gained_points=@points WHERE entrant_id=@id", new { id, points = id == 9221 ? 40 : 91 }, transaction);
                await transaction.CommitAsync();
            }
            Exception? failure = null;
            try { await service.RecalculateAsync([7112]); }
            catch (Exception error) { failure = error; }
            Check(failure is LeagueScoringConflictException { InnerException: PostgresException { SqlState: "SG409" } },
                "A conflicting ingestion batch remains ambiguous when one candidate's value is unchanged");
            Check(Long(await Read(service, 7112), "revision") == Long(before, "revision"),
                "Unchanged candidate in an ambiguous batch cannot be silently ignored");
            await db.ExecuteAsync("UPDATE standings SET gained_points=40 WHERE entrant_id IN(9221,9222)");
            await Publish(service, [7112]);
        }
        await db.ExecuteAsync("""
            SELECT league_scoring_select_current_result(8101,9220,9221);
            UPDATE standings SET gained_points=CASE entrant_id WHEN 9221 THEN 42 ELSE 92 END WHERE entrant_id IN(9221,9222);
            """);
        await Publish(service, [7112]);
        Check(Int(Player(await Read(service, 7112), Strive, Ace), "currentScore") == 42 &&
            Int(Player(await Read(service, 7112), Strive, Ace), "scoringResultCount") == 1,
            "Explicit operator selection remains authoritative across unrelated duplicate corrections");
        Console.WriteLine("PASS league scoring conflicting multirow ingestion rejects row-order guesses and preserves explicit repair");
    }

    private static async Task CheckReplicaRetryGate(NpgsqlConnection db, ILeagueScoringService service)
    {
        await db.ExecuteAsync("""
            UPDATE standings SET gained_points=gained_points+1 WHERE entrant_id=9170;
            CREATE SEQUENCE test_background_attempts;
            CREATE FUNCTION test_background_fault() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.league_id=7107 THEN
                PERFORM nextval('test_background_attempts');
                RAISE EXCEPTION 'synthetic background serialization failure' USING ERRCODE='40001';
              END IF;
              RETURN NEW;
            END $$;
            CREATE TRIGGER test_background_fault AFTER INSERT OR UPDATE ON league_scoring_totals
              FOR EACH ROW EXECUTE FUNCTION test_background_fault();
            """);
        var item = (await service.GetPendingLeagueIdsAsync(100)).Single(league => league.LeagueId == 7107);
        var before = await Read(service, 7107);
        try
        {
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.RefreshAsync(item)));
                Check(results.Count(result => result.Status == "deferred") == 1 && results.Count(result => result.Status == "skipped") == 5,
                    "Queued background replicas recheck eligibility under the same league lock");
                var failure = results.Single(result => result.Status == "deferred");
                Check(failure.Reason == "unavailable" && failure.SqlState == "40001", "Background failure preserves transient classification");
                Check(await db.ExecuteScalarAsync<long>("SELECT last_value FROM test_background_attempts") == attempt,
                    "Concurrent replicas consume one global retry attempt per due window");
                Check((await service.RefreshAsync(item)).Status == "skipped", "Immediate retry cannot bypass persisted backoff");
                await db.ExecuteAsync("UPDATE league_scoring_state SET next_attempt_at='-infinity' WHERE league_id=7107");
            }
            var exhausted = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.RefreshAsync(item)));
            Check(exhausted.All(result => result.Status == "skipped") &&
                await db.ExecuteScalarAsync<long>("SELECT last_value FROM test_background_attempts") == 5,
                "Exhausted retry budget remains bounded across replicas");
            Check(Long(await Read(service, 7107), "revision") == Long(before, "revision"), "Every failed background attempt rolls back publication");
        }
        finally
        {
            await db.ExecuteAsync("DROP TRIGGER test_background_fault ON league_scoring_totals; DROP FUNCTION test_background_fault(); DROP SEQUENCE test_background_attempts");
        }
        await db.ExecuteAsync("UPDATE standings SET gained_points=gained_points+1 WHERE entrant_id=9170");
        var current = (await service.GetPendingLeagueIdsAsync(100)).Single(league => league.LeagueId == 7107);
        Check((await service.RefreshAsync(item)).Status == "skipped", "Old queued source version cannot consume renewed work");
        Check((await service.RefreshAsync(current)).Status == "published" && Text(await Read(service, 7107), "freshness") == "current",
            "Changed input re-arms the background path and commits one complete publication");
        Console.WriteLine("PASS league scoring atomic replica refresh eligibility, global retry limits, backoff and source-version fencing");
    }

    private static async Task CheckEntrantCorrectionAndTimestamp(string scoped, NpgsqlConnection db, ILeagueScoringService service)
    {
        var before = await Read(service, 7107);
        var score = Int(Player(before, Strive, Ace), "currentScore");
        await db.ExecuteAsync("UPDATE standings SET entrant_id=9171 WHERE entrant_id=9170");
        Check(Text(await Read(service, 7107), "freshness") == "pending", "Changing current entrant identity invalidates its publication");
        await Publish(service, [7107]);
        var renamed = await Read(service, 7107);
        Check(Long(renamed, "revision") == Long(before, "revision") + 1, "Entrant identity correction publishes a new source revision");
        AssertScore(Player(renamed, Strive, Ace), score, score, 0, 1, 1);
        await db.ExecuteAsync("ALTER TABLE standings ALTER COLUMN last_updated TYPE timestamptz USING last_updated AT TIME ZONE 'UTC'");
        // A fresh physical session avoids reusing PostgreSQL RECORD plans compiled against
        // the earlier timestamp type; this variant exercises an already-timestamptz source.
        var variant = new NpgsqlConnectionStringBuilder(scoped) { Pooling = false }.ConnectionString;
        await using var timestampDb = new NpgsqlConnection(variant);
        await timestampDb.OpenAsync();
        await using var timestampSource = NpgsqlDataSource.Create(variant);
        var timestampService = new LeagueScoringService(timestampSource);
        await timestampDb.ExecuteAsync("""
            SET TIME ZONE 'America/New_York';
            UPDATE standings SET gained_points=31,last_updated='2026-12-06T23:00:00Z'::timestamptz WHERE entrant_id=9211;
            """);
        await Publish(timestampService, [7111]);
        var timestamp = Player(await Read(timestampService, 7111), Strive, Ace).GetProperty("lastResultUpdatedAt").GetDateTimeOffset();
        Check(timestamp == DateTimeOffset.Parse("2026-12-06T23:00:00Z"), "Source timestamps retain their instant in a non-UTC database session");
    }

    private static async Task CheckExplicitSourceRepair(NpgsqlConnection db, ILeagueScoringService service)
    {
        Check(await db.ExecuteScalarAsync<bool>("""
            SELECT NOT EXISTS(SELECT 1 FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
              WHERE p.oid=to_regprocedure(current_schema() || '.league_scoring_select_current_result(integer,integer,integer)')
                AND a.grantee=0 AND a.privilege_type='EXECUTE')
            """), "Historical-result repair is not executable by PUBLIC");
        await db.ExecuteAsync("SELECT league_scoring_select_current_result(8101,9199,9199)");
        await Publish(service, [7109]);
        var repaired = await Read(service, 7109);
        Check(repaired.GetProperty("isBaseline").GetBoolean() && Int(Player(repaired, Strive, Ace), "currentScore") == 40,
            "Explicit source repair can select a lower existing historical result without inventing a revision");
        await db.ExecuteAsync("SELECT league_scoring_select_current_result(8101,9199,9199)");
        var replay = await Publish(service, [7109]);
        Check(replay.GetProperty("publications")[0].GetProperty("noOp").GetBoolean() &&
            (await Read(service, 7109)).GetRawText() == repaired.GetRawText(), "Repeating the same explicit repair preserves the publication");
        await Reject(() => db.ExecuteAsync("SELECT league_scoring_select_current_result(8101,9199,9105)"), "Cross-tournament repair selection");
        Check((await Read(service, 7109)).GetRawText() == repaired.GetRawText(), "Rejected repair cannot change a different scoring scope");
    }

    private static async Task CheckSourceRace(string scoped, NpgsqlConnection db, ILeagueScoringService service)
    {
        await db.ExecuteAsync("""
            INSERT INTO leagues(id,name) VALUES(7111,'Synthetic source race');
            INSERT INTO player_leagues(player_id,league_id,player_name) VALUES(8101,7111,'Ace');
            INSERT INTO tournament_links(id,game_id) VALUES(9211,33945);
            INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9211,7111);
            INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points) VALUES(9211,8101,9211,10);
            """);
        await Publish(service, [7111]);
        await db.ExecuteAsync("""
            UPDATE standings SET gained_points=20 WHERE entrant_id=9211;
            CREATE FUNCTION test_pause_publication() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.league_id=7111 THEN PERFORM pg_advisory_xact_lock(71110001); END IF; RETURN NEW; END $$;
            CREATE TRIGGER test_pause_publication BEFORE INSERT OR UPDATE ON league_scoring_totals
                FOR EACH ROW EXECUTE FUNCTION test_pause_publication();
            """);
        await using var gate = new NpgsqlConnection(scoped);
        await using var writer = new NpgsqlConnection(scoped);
        await gate.OpenAsync(); await writer.OpenAsync();
        await using var gateTransaction = await gate.BeginTransactionAsync();
        await gate.ExecuteAsync("SELECT pg_advisory_xact_lock(71110001)", transaction: gateTransaction);
        Task? publication = null;
        Task? ingestion = null;
        var released = false;
        try
        {
            publication = service.RecalculateAsync([7111]);
            await WaitFor(async () => await db.ExecuteScalarAsync<bool>(
                "SELECT EXISTS(SELECT 1 FROM pg_locks WHERE locktype='advisory' AND objid=71110001 AND NOT granted)"),
                "Publication did not reach deterministic write gate");
            var writerPid = await writer.ExecuteScalarAsync<int>("SELECT pg_backend_pid()");
            ingestion = writer.ExecuteAsync("UPDATE standings SET gained_points=30 WHERE entrant_id=9211");
            await WaitFor(async () => await db.ExecuteScalarAsync<bool>(
                "SELECT EXISTS(SELECT 1 FROM pg_locks WHERE pid=@writerPid AND NOT granted)", new { writerPid }),
                "Source change did not wait for publication state");
            Check(Int(Player(await Read(service, 7111), Strive, Ace), "currentScore") == 10,
                "Readers retain the complete old publication while a new one is being written");
            await gateTransaction.CommitAsync();
            released = true;
            await Task.WhenAll(publication, ingestion).WaitAsync(TimeSpan.FromSeconds(20));
            var raced = await Read(service, 7111);
            Check(Int(Player(raced, Strive, Ace), "currentScore") == 20 && Text(raced, "freshness") == "pending",
                "Source change racing publication remains visibly pending instead of falsely current");
        }
        finally
        {
            if (!released) await gateTransaction.RollbackAsync();
            if (publication is not null) try { await publication.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            if (ingestion is not null) try { await ingestion.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            await db.ExecuteAsync("DROP TRIGGER test_pause_publication ON league_scoring_totals; DROP FUNCTION test_pause_publication()");
        }
        await Publish(service, [7111]);
        AssertScore(Player(await Read(service, 7111), Strive, Ace), 30, 20, 10, 1, 1);
        Console.WriteLine("PASS league scoring source ingestion racing publication retains complete reads and pending follow-up");
    }

    private static async Task WaitFor(Func<Task<bool>> predicate, string message)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < until)
        {
            if (await predicate()) return;
            await Task.Delay(25);
        }
        throw new Exception(message);
    }

    private static async Task CheckRetryClassification(NpgsqlConnection db, ILeagueScoringService service)
    {
        await db.ExecuteAsync("CREATE SEQUENCE test_scoring_attempts");
        foreach (var (state, failures, expectedAttempts, expectedError) in new[] {
            ("40001",2,3,(Type?)null), ("40P01",2,3,(Type?)null),
            ("40001",3,3,typeof(LeagueScoringUnavailableException)),
            ("40P01",3,3,typeof(LeagueScoringUnavailableException)),
            ("SG409",3,1,typeof(LeagueScoringConflictException)),
            ("22003",3,1,typeof(LeagueScoringConflictException)),
            ("P0001",3,1,typeof(PostgresException)) })
        {
            var before = await Read(service, 7107);
            await db.ExecuteAsync("UPDATE standings SET gained_points=gained_points+1 WHERE entrant_id=9170; ALTER SEQUENCE test_scoring_attempts RESTART WITH 1");
            // SQLSTATE values and counts are closed test constants, never request data.
            await db.ExecuteAsync($"""
                CREATE OR REPLACE FUNCTION test_scoring_fault() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                  IF NEW.league_id=7107 AND nextval('test_scoring_attempts') <= {failures}
                  THEN RAISE EXCEPTION 'synthetic transaction fault' USING ERRCODE='{state}'; END IF;
                  RETURN NEW;
                END $$;
                CREATE TRIGGER test_scoring_fault AFTER INSERT OR UPDATE ON league_scoring_totals
                  FOR EACH ROW EXECUTE FUNCTION test_scoring_fault();
                """);
            try
            {
                Exception? failure = null;
                try { await service.RecalculateAsync([7107]); }
                catch (Exception error) { failure = error; }
                Check(expectedError is null ? failure is null : failure?.GetType() == expectedError,
                    "Retry preserves the original dependency error classification for " + state);
                Check(await db.ExecuteScalarAsync<long>("SELECT last_value FROM test_scoring_attempts") == expectedAttempts,
                    "Expected bounded attempt count for " + state);
                if (failure is not null)
                {
                    var postgres = failure as PostgresException ?? failure.InnerException as PostgresException;
                    Check(postgres?.SqlState == state, "Mapped error retains original PostgreSQL cause");
                    Check(Long(await Read(service, 7107), "revision") == Long(before, "revision"), "Exhausted/terminal errors do not publish");
                }
                else Check(Long(await Read(service, 7107), "revision") == Long(before, "revision") + 1, "Retried transaction commits exactly once");
            }
            finally { await db.ExecuteAsync("DROP TRIGGER test_scoring_fault ON league_scoring_totals"); }
        }
        await db.ExecuteAsync("DROP FUNCTION test_scoring_fault(); DROP SEQUENCE test_scoring_attempts");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var beforeCancellation = await Read(service, 7107);
        try
        {
            await service.RecalculateAsync([7107], cancelled.Token);
            throw new Exception("FAIL expected scoring cancellation");
        }
        catch (OperationCanceledException) { }
        Check((await Read(service, 7107)).GetRawText() == beforeCancellation.GetRawText(), "Cancellation leaves the publication intact");
        Console.WriteLine("PASS league scoring retry attempt counts, terminal/transient classification, retained SQLSTATE and cancellation");
    }

    private static async Task CheckDeferredRefresh(NpgsqlConnection db, ILeagueScoringService service)
    {
        var item = (await service.GetPendingLeagueIdsAsync(100)).Single(league => league.LeagueId == 7107);
        await service.DeferAsync(item.LeagueId, item.SourceVersion, "conflict");
        Check(!(await service.GetPendingLeagueIdsAsync(100)).Any(league => league.LeagueId == 7107),
            "Terminal conflict is not immediately retried by the worker");
        await db.ExecuteAsync("UPDATE standings SET gained_points=gained_points+1 WHERE entrant_id=9170");
        var newer = (await service.GetPendingLeagueIdsAsync(100)).Single(league => league.LeagueId == 7107);
        Check(newer.SourceVersion > item.SourceVersion, "Relevant source changes re-arm terminal refresh work");
        await service.DeferAsync(item.LeagueId, item.SourceVersion, "unexpected");
        Check((await service.GetPendingLeagueIdsAsync(100)).Any(league => league.LeagueId == 7107),
            "Stale failed worker cannot defer newer scoring inputs");
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await service.DeferAsync(newer.LeagueId, newer.SourceVersion, "unavailable");
            Check(!(await service.GetPendingLeagueIdsAsync(100)).Any(league => league.LeagueId == 7107),
                "Transient worker failures wait for their persisted backoff");
            await service.DeferAsync(newer.LeagueId, newer.SourceVersion, "unavailable");
            Check(await db.ExecuteScalarAsync<int>("SELECT refresh_attempts FROM league_scoring_state WHERE league_id=7107") == attempt,
                "Transient worker retry count is persisted and repeated lost-ack deferral does not count twice");
            await db.ExecuteAsync("UPDATE league_scoring_state SET next_attempt_at='-infinity' WHERE league_id=7107");
            Check((await service.GetPendingLeagueIdsAsync(100)).Any(league => league.LeagueId == 7107) == (attempt < 5),
                "Transient worker retry budget ends after five failures");
        }
        await db.ExecuteAsync("UPDATE standings SET gained_points=gained_points+1 WHERE entrant_id=9170");
        newer = (await service.GetPendingLeagueIdsAsync(100)).Single(league => league.LeagueId == 7107);
        await Publish(service, [7107]);
        await service.DeferAsync(newer.LeagueId, newer.SourceVersion, "unavailable");
        Check(Text(await Read(service, 7107), "freshness") == "current" &&
            !(await service.GetPendingLeagueIdsAsync(100)).Any(league => league.LeagueId == 7107),
            "Late failed worker cannot poison a completed publication");
        Console.WriteLine("PASS league scoring terminal refresh failures, source-change recovery and stale-worker fencing");
    }

    private static async Task CheckHttp(string scoped, NpgsqlConnection db, ILeagueScoringService service)
    {
        await db.ExecuteAsync("""
            INSERT INTO leagues(id,name) VALUES(7110,'Synthetic HTTP league');
            INSERT INTO player_leagues(player_id,league_id,player_name) VALUES(8101,7110,'Ace');
            INSERT INTO tournament_links(id,game_id) VALUES(9201,33945),(9202,33945),(9203,33945),(9204,33945);
            INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9201,7110),(9202,7110),(9203,7110),(9204,7110);
            INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points) VALUES
                (9201,8101,9201,90),(9202,8101,9202,70),(9203,8101,9203,50),(9204,8101,9204,30);
            """);
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddAccountAuthentication(scoped);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("LeagueScoringTest")
            .AddScheme<AuthenticationSchemeOptions, LeagueScoringAuthentication>("LeagueScoringTest", _ => { });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(LeagueController).Assembly);
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton<ILegendIntakeService>(new LegendIntakeService(scoped, null!, service));
        builder.Services.AddSingleton(Proxy.For<ILegendQueryService>((_, _) => throw new Exception("Unexpected legacy read")));
        builder.Services.AddSingleton(Proxy.For<ILegendsOperations>((_, _) => throw new Exception("Unexpected league workflow")));
        builder.Services.AddSingleton(Proxy.For<IDiscordWebhookHandler>((_, _) => throw new Exception("Unexpected external message")));
        builder.Services.AddScoped<CommandProcessor>();
        await using var app = builder.Build();
        // Test-only loopback TLS termination; retain the production authorization and CSRF pipeline.
        app.Use((context, next) => { context.Request.Scheme = "https"; return next(context); });
        app.UseAuthentication(); app.UseRateLimiter(); app.UseAuthorization(); app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
        };
        const string route = "/api/leagues/UpdateLeaderboardStandingsLeague";
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? identity = null,
            (string Cookie, string Token)? csrf = null, string? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (identity is not null) request.Headers.Add("X-Scoring-Test-Identity", identity);
            if (csrf is { } pair)
            {
                request.Headers.Add("Cookie", pair.Cookie);
                request.Headers.Add("X-CSRF-TOKEN", pair.Token);
            }
            if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            return await client.SendAsync(request);
        }
        async Task<(string Cookie, string Token)> Csrf(string identity)
        {
            using var response = await Send(HttpMethod.Get, "/api/user/Csrf", identity);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-sengoku-csrf=")).Split(';')[0],
                body.GetProperty("requestToken").GetString()!);
        }
        var adminToken = await Csrf("Admin");
        var userToken = await Csrf("User");
        var valid = "{\"leagueIds\":[7110]}";
        foreach (var body in new[] { "", "null", "{", "{}", valid })
        {
            foreach (var (identity, expected) in new (string?, HttpStatusCode)[] {
                (null,HttpStatusCode.Unauthorized),("User",HttpStatusCode.Forbidden),("MalformedAdmin",HttpStatusCode.Forbidden) })
            {
                using var response = await Send(HttpMethod.Put, route, identity, identity == "User" ? userToken : null, body);
                Check(response.StatusCode == expected, "HTTP authorization runs before every payload variant");
            }
        }
        foreach (var token in new (string Cookie, string Token)?[] { null, (adminToken.Cookie, "invalid"), userToken })
        {
            using var response = await Send(HttpMethod.Put, route, "Admin", token, valid);
            Check(response.StatusCode == HttpStatusCode.BadRequest, "Missing, invalid or identity-mismatched CSRF cannot publish");
        }
        Check((await Read(service, 7110)).GetProperty("revision").ValueKind == JsonValueKind.Null &&
            await db.ExecuteScalarAsync<int>("SELECT current_score FROM player_leagues WHERE league_id=7110") == 0,
            "Denied HTTP requests have no publication or compatibility side effects");
        using (var pending = await Send(HttpMethod.Get, "/api/leagues/7110/standings"))
        {
            pending.EnsureSuccessStatusCode();
            var body = await pending.Content.ReadFromJsonAsync<JsonElement>();
            Check(Text(body, "freshness") == "pending" && body.GetProperty("revision").ValueKind == JsonValueKind.Null,
                "Anonymous GET is read-only while pending");
        }
        foreach (var body in new[] { "", "null", "{", "{}", "{\"leagueIds\":null}", "{\"leagueIds\":[]}", "{\"leagueIds\":[0]}" })
        {
            using var response = await Send(HttpMethod.Put, route, "Admin", adminToken, body);
            Check(response.StatusCode == HttpStatusCode.BadRequest, "Authorized invalid payload returns 400");
        }
        using (var response = await Send(HttpMethod.Put, route, "Admin", adminToken, "{\"leagueIds\":[7110,7999]}"))
            Check(response.StatusCode == HttpStatusCode.NotFound, "Unknown league maps to 404 atomically");
        foreach (var id in new[] { 7109, 7105 })
        {
            using var response = await Send(HttpMethod.Put, route, "Admin", adminToken, $"{{\"leagueIds\":[{id}]}}");
            var text = await response.Content.ReadAsStringAsync();
            Check(response.StatusCode == HttpStatusCode.Conflict && !text.Contains("SQLSTATE", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("gained_points", StringComparison.Ordinal), "Conflicting/overflow input maps to safe 409");
        }
        using (var published = await Send(HttpMethod.Put, route, "Admin", adminToken,
            "{\"leagueIds\":[7110,7110],\"topN\":1,\"currentScore\":-999,\"rank\":99}"))
        {
            published.EnsureSuccessStatusCode();
            var body = await published.Content.ReadFromJsonAsync<JsonElement>();
            Check(body.GetProperty("successfulPayers").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([Ace]) &&
                body.GetProperty("publications").GetArrayLength() == 1, "HTTP command returns real deduplicated identities/publications");
        }
        JsonElement publishedRead;
        using (var response = await Send(HttpMethod.Get, "/api/leagues/7110/standings?topN=1"))
        {
            response.EnsureSuccessStatusCode();
            publishedRead = await response.Content.ReadFromJsonAsync<JsonElement>();
            Check(Int(Player(publishedRead, Strive, Ace), "currentScore") == 210 &&
                Int(Player(publishedRead, Strive, Ace), "scoringResultCount") == 3 &&
                Int(publishedRead.GetProperty("policy"), "resultsPerPlayerPerGame") == 3,
                "Backend policy controls authoritative scores regardless of arbitrary client topN/totals");
            Check(publishedRead.GetProperty("isBaseline").GetBoolean() && Player(publishedRead, Strive, Ace).GetProperty("scoreChange").ValueKind == JsonValueKind.Null,
                "HTTP serializes baseline and nullable delta explicitly");
        }
        using (var response = await Send(HttpMethod.Put, route, "Admin", adminToken, valid))
        {
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Check(body.GetProperty("publications")[0].GetProperty("noOp").GetBoolean(), "HTTP replay reports no-op");
        }
        Check((await Read(service, 7110)).GetRawText() == publishedRead.GetRawText(), "HTTP read and durable service read expose one coherent publication");
        using (var missing = await Send(HttpMethod.Get, "/api/leagues/7999/standings"))
            Check(missing.StatusCode == HttpStatusCode.NotFound, "Missing public league returns 404");
        await app.StopAsync();
        Console.WriteLine("PASS league scoring real PostgreSQL + HTTP middleware/CSRF authorization, validation, conflict, baseline, no-op and authoritative readback");
    }

    private static async Task CheckAtomicFailure(NpgsqlConnection db, ILeagueScoringService service)
    {
        var beforeA = await Read(service, 7107);
        var beforeB = await Read(service, 7108);
        await db.ExecuteAsync("""
            UPDATE standings SET gained_points=60 WHERE entrant_id IN(9170,9180);
            CREATE FUNCTION test_reject_second_league() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.league_id=7108 THEN RAISE EXCEPTION 'synthetic forced publication failure'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER test_reject_second_league BEFORE INSERT OR UPDATE ON league_scoring_totals
                FOR EACH ROW EXECUTE FUNCTION test_reject_second_league();
            """);
        try
        {
            await Reject(() => service.RecalculateAsync([7108, 7107]), "Later-league database failure");
            var afterA = await Read(service, 7107);
            var afterB = await Read(service, 7108);
            Check(Long(afterA, "revision") == Long(beforeA, "revision") && Long(afterB, "revision") == Long(beforeB, "revision") &&
                Int(Player(afterA, Strive, Ace), "currentScore") == 50 && Int(Player(afterB, Strive, Ace), "currentScore") == 50,
                "Failure rolls back every league publication and aggregate");
            Check(await db.ExecuteScalarAsync<int>("SELECT sum(current_score)::int FROM player_leagues WHERE league_id IN(7107,7108)") == 100,
                "Failure rolls back compatibility totals too");
        }
        finally
        {
            await db.ExecuteAsync("DROP TRIGGER test_reject_second_league ON league_scoring_totals; DROP FUNCTION test_reject_second_league()");
        }
    }

    private static async Task CheckConcurrency(string scoped, NpgsqlConnection db, ILeagueScoringService service)
    {
        var before = await Read(service, 7107);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(index => Publish(service,
            index % 2 == 0 ? [7107, 7108] : [7108, 7107])));
        Check(results.Sum(result => result.GetProperty("publications").EnumerateArray().Count(publication => !publication.GetProperty("noOp").GetBoolean())) == 2,
            "Overlapping recalculations publish each changed league once without deadlock");
        var after = await Read(service, 7107);
        Check(Long(after, "revision") == Long(before, "revision") + 1, "Concurrent calls retain one revision increment");
        AssertScore(Player(after, Strive, Ace), 60, 50, 10, 1, 1);

        await using var writer = new NpgsqlConnection(scoped);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("UPDATE standings SET gained_points=65 WHERE entrant_id=9170", transaction: transaction);
        var visibleBeforeCommit = await Read(service, 7107);
        Check(Int(Player(visibleBeforeCommit, Strive, Ace), "currentScore") == 60,
            "Readers cannot observe uncommitted source/result mixtures");
        await transaction.CommitAsync();
        var waiting = await Read(service, 7107);
        Check(Text(waiting, "freshness") == "pending" && Long(waiting, "revision") == Long(after, "revision"),
            "Committed source mutation leaves last complete publication explicitly pending");
        await Publish(service, [7107]);
        AssertScore(Player(await Read(service, 7107), Strive, Ace), 65, 60, 5, 1, 1);
    }

    private static async Task CheckRemovalAndStableTies(NpgsqlConnection db, ILeagueScoringService service)
    {
        await db.ExecuteAsync("""
            INSERT INTO tournament_links(id,game_id) VALUES(9164,33945),(9162,33945),(9163,33945),(9161,33945);
            INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9164,7103),(9162,7103),(9163,7103),(9161,7103);
            INSERT INTO player_leagues(player_id,league_id,player_name) VALUES(8101,7103,'Ace');
            INSERT INTO standings(entrant_id,player_id,tournament_link,gained_points) VALUES
                (9164,8101,9164,10),(9162,8101,9162,10),(9163,8101,9163,10),(9161,8101,9161,10);
            """);
        await Publish(service, [7103]);
        var tie = Player(await Read(service, 7103), Strive, Ace);
        Check(tie.GetProperty("countedTournamentIds").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([9161, 9162, 9163]),
            "Equal points choose tournament IDs ascending regardless of insert order");
        await db.ExecuteAsync("DELETE FROM tournament_leagues WHERE league_id=7103 AND tournament_id=9161");
        Check(Text(await Read(service, 7103), "freshness") == "pending", "Tournament linkage mutation marks publication pending");
        await Publish(service, [7103]);
        Check(Player(await Read(service, 7103), Strive, Ace).GetProperty("countedTournamentIds").EnumerateArray()
            .Select(value => value.GetInt32()).SequenceEqual([9162, 9163, 9164]), "Unlinked result no longer counts");
        await db.ExecuteAsync("UPDATE tournament_links SET game_id=NULL WHERE id IN(9162,9163,9164)");
        await Publish(service, [7103]);
        var reassigned = await Read(service, 7103);
        AssertScore(Player(reassigned, Strive, Ace), 0, 30, -30, 0, null);
        AssertScore(Player(reassigned, null, Ace), 30, 0, 30, 3, 1);
        await db.ExecuteAsync("DELETE FROM player_leagues WHERE league_id=7103 AND player_id=8101");
        Check(Text(await Read(service, 7103), "freshness") == "pending", "Membership removal marks publication pending");
        await Publish(service, [7103]);
        Check((await Read(service, 7103)).GetProperty("games").EnumerateArray().SelectMany(game => game.GetProperty("players").EnumerateArray())
            .All(player => Int(player, "currentScore") == 0 && player.GetProperty("rank").ValueKind == JsonValueKind.Null),
            "Membership removal clears former scored scopes without retaining rank");
    }

    private static Task Seed(NpgsqlConnection db) => db.ExecuteAsync("""
        CREATE TABLE leagues(id integer PRIMARY KEY,name text,active boolean,start_date date,end_date date);
        CREATE TABLE players(id integer PRIMARY KEY,player_name text);
        CREATE TABLE player_leagues(player_id integer,league_id integer,player_name text,current_score integer DEFAULT 0,
            score_change integer DEFAULT 0,last_updated timestamp,PRIMARY KEY(player_id,league_id));
        CREATE TABLE tournament_links(id integer PRIMARY KEY,game_id integer,url_slug text);
        CREATE TABLE tournament_leagues(tournament_id integer,league_id integer,last_updated timestamp,PRIMARY KEY(tournament_id,league_id));
        CREATE TABLE standings(entrant_id integer PRIMARY KEY,player_id integer,tournament_link integer,placement integer,
            entrants_num integer,gained_points integer,last_updated timestamp,active boolean DEFAULT true);
        INSERT INTO leagues(id,name,active,start_date,end_date) SELECT id,'Synthetic league',false,'2020-01-01','2020-01-02' FROM generate_series(7101,7109) id;
        INSERT INTO players(id,player_name) VALUES(8101,'Ace'),(8102,'Rival'),(8103,'Zero'),(8104,'Negative');
        INSERT INTO player_leagues(player_id,league_id,player_name,current_score,score_change) VALUES
            (8101,7101,'Ace',9999,999),(8102,7101,'Rival',0,0),(8103,7101,'Zero',0,0),(8104,7101,'Negative',0,0),
            (8101,7102,'Ace',0,0),(8101,7106,'Ace',0,0),(8101,7107,'Ace',0,0),(8101,7108,'Ace',0,0),(8101,7109,'Ace',0,0);
        INSERT INTO tournament_links(id,game_id) VALUES(9101,33945),(9102,33945),(9103,33945),(9104,33945),(9105,43868),
            (9160,NULL),(9170,33945),(9180,33945),(9199,33945);
        INSERT INTO tournament_leagues(tournament_id,league_id) VALUES(9101,7101),(9102,7101),(9103,7101),(9104,7101),(9105,7101),
            (9101,7102),(9102,7102),(9103,7102),(9104,7102),(9160,7106),(9170,7107),(9180,7108),(9199,7109);
        INSERT INTO standings(entrant_id,player_id,tournament_link,placement,entrants_num,gained_points,last_updated,active) VALUES
            (9101,8101,9101,1,16,90,'2026-11-27 15:00:00',false),(9102,8101,9102,2,16,60,'2026-11-27 15:00:00',true),
            (9103,8101,9103,3,16,30,NULL,true),(9104,8101,9104,4,16,20,NULL,true),(9105,8101,9105,1,16,650,NULL,true),
            (9120,8102,9101,1,16,210,NULL,true),(9130,8103,9101,2,16,0,NULL,true),(9131,8104,9101,3,16,-5,NULL,true),
            (9160,8101,9160,1,16,15,NULL,true),(9170,8101,9170,1,16,50,NULL,true),(9180,8101,9180,1,16,50,NULL,true),
            (9198,8101,9199,1,16,90,NULL,true),(9199,8101,9199,2,16,40,NULL,true);
        """);

    private static async Task<JsonElement> Read(ILeagueScoringService service, int leagueId) =>
        JsonSerializer.SerializeToElement(await service.GetAsync(leagueId) ?? throw new Exception("Missing synthetic league"), Json);
    private static async Task<JsonElement> Publish(ILeagueScoringService service, int[] ids) =>
        JsonSerializer.SerializeToElement(await service.RecalculateAsync(ids), Json);
    private static JsonElement Player(JsonElement publication, int? gameId, int playerId) => publication.GetProperty("games").EnumerateArray()
        .Single(game => game.GetProperty("gameId").ValueKind == JsonValueKind.Null ? gameId is null : gameId == Int(game, "gameId"))
        .GetProperty("players").EnumerateArray().Single(player => Int(player, "playerId") == playerId);
    private static int Int(JsonElement element, string property) => element.GetProperty(property).GetInt32();
    private static long Long(JsonElement element, string property) => element.GetProperty(property).GetInt64();
    private static string? Text(JsonElement element, string property) => element.GetProperty(property).GetString();
    private static void AssertScore(JsonElement player, int score, int previous, int change, int count, int? rank)
    {
        Check(Int(player, "currentScore") == score && Int(player, "previousScore") == previous && Int(player, "scoreChange") == change &&
            Int(player, "scoringResultCount") == count && (rank is null ? player.GetProperty("rank").ValueKind == JsonValueKind.Null : Int(player, "rank") == rank),
            $"Expected score/previous/change/count/rank {score}/{previous}/{change}/{count}/{rank}");
    }
    private static async Task Reject(Func<Task> action, string description)
    {
        Exception? error = null;
        try { await action(); }
        catch (Exception exception) { error = exception; }
        Check(error is not null, description + " must fail");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL league scoring: " + message);
    }
}

// Synthetic identity is limited to this host; production still uses validated session cookies.
public sealed class LeagueScoringAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = Request.Headers["X-Scoring-Test-Identity"].ToString();
        if (identity is not ("Admin" or "User" or "MalformedAdmin")) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new[] { new Claim(ClaimTypes.Name, identity), new Claim(ClaimTypes.NameIdentifier, identity == "MalformedAdmin" ? "invalid" : identity == "User" ? "8102" : "8101"),
            new Claim(ClaimTypes.Role, identity == "User" ? "User" : "Admin") };
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
    }
}
