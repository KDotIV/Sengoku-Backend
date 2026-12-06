using SengokuDispatcher.Library.Services.Players;
using Dapper;
using Npgsql;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Players;
using SengokuDispatcher.Library.Models.Messaging;

static class PostgresChecks
{
    public static async Task Run()
    {
        var configured = Environment.GetEnvironmentVariable("BRACKET_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(configured))
        {
            Console.WriteLine("SKIP PostgreSQL integration checks: BRACKET_TEST_POSTGRES is not set.");
            return;
        }
        // The name is generated locally, never supplied by configuration or a test.
        var schema = "bracket_tests_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(configured);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"CREATE SCHEMA {schema}");
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(configured) { SearchPath = schema }.ConnectionString;
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "database/migrations/001_bracket_processing.sql"))) root = root.Parent;
            if (root == null) throw new InvalidOperationException("Migration file not found.");
            var migration = await File.ReadAllTextAsync(Path.Combine(root.FullName, "database/migrations/001_bracket_processing.sql"));
            await connection.ExecuteAsync(migration);
            await connection.ExecuteAsync(migration); // safe to apply twice
            var matchupMigration = await File.ReadAllTextAsync(Path.Combine(root.FullName, "database/migrations/002_bracket_matchup_keys.sql"));
            await connection.ExecuteAsync(matchupMigration);
            await connection.ExecuteAsync(matchupMigration);
            await connection.ExecuteAsync("""
                CREATE TABLE tournament_sets (id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY, playerone_id integer, playerone_name text,
                    playertwo_id integer, playertwo_name text, last_updated timestamptz, entrantone_id integer, entranttwo_id integer, tournament_link integer, path_step integer, path_set_id text);
                CREATE TABLE bracket_paths (id integer PRIMARY KEY, tournament_link integer, tournament_name text,
                    event_link integer, round_num text, player_id integer, last_updated timestamptz, set_ids integer[], bracket_id integer, entrant_id integer, player_startgg_link integer);
                INSERT INTO tournament_sets (id, playerone_name) OVERRIDING SYSTEM VALUE VALUES (1, 'Legacy set');
                """);
            var store = new BracketCheckpointStore(scoped);
            try
            {
                await store.ExecuteAsync("rollback", async (_, conn, tx) =>
                {
                    await store.EnqueueAsync(conn, tx, Guid.NewGuid(), "players", new PlayerReceivedData
                    { Command = new ResumeBracketProcessingCommand { OperationId = Guid.NewGuid() }, MessagePriority = MessagePriority.SystemIntake }, DateTime.UtcNow);
                    throw new InvalidOperationException("Simulated failure before checkpoint commit");
                });
            }
            catch (InvalidOperationException) { }
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_processing_outbox") == 0, "outbox rollback");
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_processing_checkpoints") == 0, "checkpoint rollback");
            Console.WriteLine("PASS PostgreSQL checkpoint/outbox rollback and repeatable migration");

            var pending = Fixture.Checkpoint();
            pending.RequestKey = "pending-outbox";
            pending.Result.Status = "Pending";
            await store.ExecuteAsync(pending.RequestKey, async (_, conn, tx) =>
            {
                // Production queues the notification before inserting its checkpoint.
                await store.EnqueueAsync(conn, tx, pending.OperationId, "players",
                    new PlayerReceivedData
                    {
                        Command = new ResumeBracketProcessingCommand { OperationId = pending.OperationId },
                        MessagePriority = MessagePriority.SystemIntake
                    }, DateTime.UtcNow);
                return pending;
            });
            Assert(await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM bracket_processing_outbox WHERE operation_id = @OperationId AND attempts = 0 AND sent_at IS NULL",
                new { pending.OperationId }) == 1, "pending notification committed with its checkpoint");
            await store.ExecuteAsync(pending.RequestKey, (current, _, _) =>
            {
                current!.Result.Status = "Completed";
                return Task.FromResult(current);
            });
            Assert(await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM bracket_processing_outbox WHERE operation_id = @OperationId",
                new { pending.OperationId }) == 0, "completion removes unsent notifications");
            Console.WriteLine("PASS PostgreSQL pending outbox commit and completion cleanup");

            var concurrent = Enumerable.Range(0, 12).Select(_ => store.ExecuteAsync("serialized", (current, _, _) =>
            {
                var checkpoint = current ?? Fixture.Checkpoint(); checkpoint.RequestKey = "serialized"; checkpoint.Attempts++;
                return Task.FromResult(checkpoint);
            }));
            await Task.WhenAll(concurrent);
            var payload = await connection.QuerySingleAsync<string>("SELECT payload::text FROM bracket_processing_checkpoints WHERE request_key = 'serialized'");
            var serialized = Newtonsoft.Json.JsonConvert.DeserializeObject<BracketProcessingCheckpoint>(payload)!;
            Assert(serialized.Attempts == 12, "concurrent resumes did not lose progress");
            Console.WriteLine("PASS PostgreSQL concurrent checkpoint serialization");

            var intake = new PlayerIntakeService(scoped, null!, null!, null!, null!);
            var finished = Fixture.Checkpoint(); finished.RequestKey = "complete";
            finished.ExpectedOpponents = [new(200, 20, "Opponent", "A", "Direct") { PathSetId = "1" }];
            BracketCardBuilder.Build(finished, [Fixture.Legend(20, 2)]);
            await store.ExecuteAsync("complete", async (_, conn, tx) =>
            {
                finished.Result = await intake.SaveVictoryPathData(finished.Data, conn, tx);
                return finished;
            });
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => intake.SaveVictoryPathData(finished.Data)));
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_paths") == 1, "duplicate paths");
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM tournament_sets") == 2, "duplicate cards or legacy set overwritten");
            Assert(await connection.ExecuteScalarAsync<string>("SELECT playerone_name FROM tournament_sets WHERE id = 1") == "Legacy set", "legacy ID collision avoided");
            Assert(await connection.ExecuteScalarAsync<string>("SELECT pg_typeof(set_ids)::text FROM bracket_paths LIMIT 1") == "integer[]", "integer array contract");
            Assert((await store.GetAsync(finished.OperationId))!.Result.Status == "Completed", "completed checkpoint committed");
            Console.WriteLine("PASS PostgreSQL atomic final save and concurrent idempotent path writes");

            var nomar = Fixture.StoredCheckpoint();
            BracketCardBuilder.Build(nomar, nomar.ExpectedOpponents.Select((opponent, index) => Fixture.Legend(opponent.PlayerLink, 800001 + index)));
            var mappingsBefore = await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_matchup_keys");
            try
            {
                await store.ExecuteAsync(nomar.RequestKey, async (_, conn, tx) =>
                {
                    await intake.SaveVictoryPathData(nomar.Data, conn, tx);
                    throw new InvalidOperationException("Simulated failure after writing sets and path");
                });
                throw new Exception("Expected transaction failure");
            }
            catch (InvalidOperationException) { }
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_matchup_keys") == mappingsBefore, "mapping allocation rolled back with save");
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_paths") == 1, "path rolled back with checkpoint");
            await store.ExecuteAsync(nomar.RequestKey, async (_, conn, tx) =>
            {
                nomar.Result = await intake.SaveVictoryPathData(nomar.Data, conn, tx);
                return nomar;
            });
            var firstIds = await connection.QuerySingleAsync<int[]>("SELECT set_ids FROM bracket_paths WHERE player_id = 774869");
            Assert(firstIds.Length == 4 && firstIds.Distinct().Count() == 4, "four distinct integer set references");
            var replay = await intake.SaveVictoryPathData(nomar.Data);
            Assert(replay.Successful.Select(int.Parse).Order().SequenceEqual(firstIds.Order()), "resume reuses stable integer identities");
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM bracket_paths WHERE player_id = 774869") == 1, "NOMAR replay has one path");
            Assert(await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM tournament_sets WHERE id = ANY(@ids)", new { ids = firstIds }) == 4, "all numeric references resolve");
            Console.WriteLine("PASS PostgreSQL NOMAR payload, integer[] persistence, mapping rollback and replay");
            var generatedId = await connection.ExecuteScalarAsync<int>(
                "INSERT INTO tournament_sets (playerone_name) VALUES ('Independent identity insert') RETURNING id");
            Assert(!firstIds.Contains(generatedId), "existing identity sequence remains usable by other callers");

            // Exercise deployments where IDs are application-assigned rather than identity/serial.
            await connection.ExecuteAsync("ALTER TABLE tournament_sets ALTER COLUMN id DROP IDENTITY");
            nomar.ExpectedOpponents.Add(new ExpectedOpponent(999, 40, "Another candidate", "D", "Direct") { PathSetId = "103228116" });
            BracketCardBuilder.Build(nomar, [Fixture.Legend(40, 800005)]);
            var expanded = await intake.SaveVictoryPathData(nomar.Data);
            var expandedIds = expanded.Successful.Select(int.Parse).ToArray();
            Assert(expandedIds.Length == 5 && expandedIds.Distinct().Count() == 5, "same-round candidates have distinct database IDs");
            Assert(firstIds.All(expandedIds.Contains), "fallback allocation preserves prior mappings");
            Assert(!expandedIds.Contains(generatedId) && !expandedIds.Contains(1), "fallback skips existing IDs");
            Console.WriteLine("PASS PostgreSQL fallback allocation and multiple candidates in one round");
            await SnapshotConcurrency(scoped,connection,root.FullName);
        }
        finally { await admin.ExecuteAsync($"DROP SCHEMA {schema} CASCADE"); }
    }
    static void Assert(bool condition, string description) { if (!condition) throw new Exception(description); }

    private static async Task SnapshotConcurrency(string scoped, NpgsqlConnection db, string root)
    {
        var migration=await File.ReadAllTextAsync(Path.Combine(root,"database/migrations/003_bracket_runner_snapshots.sql"));
        await db.ExecuteAsync(migration); await db.ExecuteAsync(migration);
        // A small pool exercises connection return/disposal across many simultaneous callers.
        await using var source=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(scoped) { MaxPoolSize=3 }.ConnectionString);
        var store=new BracketRunnerStore(source);
        var request=new BracketSnapshotRequest { EventSlug="tournament/test/event/singles",StartggPlayerId=10,ForceRefresh=true };
        var claims=await Task.WhenAll(Enumerable.Range(0,12).Select(_ => store.Request(request,60,120,default)));
        Assert(claims.Count(x => x.Lease != null)==1,"only one manual refresh owns the watch across callers");
        var lease=claims.Single(x => x.Lease != null).Lease!;
        var snapshot=new BracketSnapshot { WatchId=lease.WatchId,PhaseGroupId=7,StartggPlayerId=10,CapturedAt=DateTimeOffset.UtcNow,State="Active" };
        Assert(await store.Complete(lease,snapshot,300,false,default),"owned snapshot committed");
        var limited=await store.Request(request,60,120,default);
        Assert(limited.Lease==null && limited.Result.Outcome=="Cooldown","manual cooldown persists across instances");
        Assert((await store.Read(lease.WatchId,60,default))!.Snapshot!.SnapshotId==snapshot.SnapshotId,"committed snapshot can be read publicly");
        Assert(await store.ClaimDue(120,default)==null,"active interval suppresses automatic refresh");
        await db.ExecuteAsync("UPDATE bracket_runner_watches SET next_check_at=now()-interval '1 second' WHERE id=@WatchId",new {lease.WatchId});
        var automatic=await Task.WhenAll(Enumerable.Range(0,8).Select(_ => store.ClaimDue(120,default)));
        Assert(automatic.Count(x=>x!=null)==1,"SKIP LOCKED claims exactly one automatic job");
        var oldLease=automatic.Single(x=>x!=null)!;
        await db.ExecuteAsync("UPDATE bracket_runner_watches SET lease_until=now()-interval '1 second' WHERE id=@WatchId",new {lease.WatchId});
        var newLease=(await store.ClaimDue(120,default))!;
        var newer=new BracketSnapshot { WatchId=lease.WatchId,PhaseGroupId=8,StartggPlayerId=10,CapturedAt=DateTimeOffset.UtcNow,State="AwaitingNextRound" };
        Assert(await store.Complete(newLease,newer,300,false,default),"replacement worker commits");
        Assert(!await store.Complete(oldLease,snapshot,300,false,default),"expired worker cannot overwrite newer snapshot");
        await store.Fail(oldLease,"late failure",300,false,default);
        var result=(await store.Read(lease.WatchId,60,default))!;
        Assert(result.LastError==null && result.Rounds.Count==2 && result.Snapshot!.PhaseGroupId==8,"late failure cannot mutate newer work; pool history retained");
        await db.ExecuteAsync("UPDATE bracket_runner_watches SET next_check_at=now()-interval '1 second' WHERE id=@WatchId",new {lease.WatchId});
        var failed=(await store.ClaimDue(120,default))!;
        await store.Fail(failed,"Upstream incomplete",300,false,default);
        result=(await store.Read(lease.WatchId,60,default))!;
        Assert(result.LastError=="Upstream incomplete" && result.Snapshot!.SnapshotId==newer.SnapshotId,"failed downloads preserve last successful snapshot");
        var cardToken=Guid.NewGuid();
        var cards=await Task.WhenAll(Enumerable.Range(0,12).Select(_=>store.ClaimCard(10,cardToken,120,default)));
        Assert(cards.Count(c=>c.Outcome=="Claimed")==1,"shared card cache has one builder");
        await db.ExecuteAsync("UPDATE bracket_runner_player_cards SET lease_until=now()-interval '1 second' WHERE player_id=10");
        var nextToken=Guid.NewGuid();
        Assert((await store.ClaimCard(10,nextToken,120,default)).Outcome=="Claimed","expired history cache lease can be recovered");
        var card=new BracketPlayerCard {StartggPlayerId=10,GamerTag="New",AsOf=DateTimeOffset.UtcNow};
        Assert(await store.CompleteCard(10,nextToken,card,21600,default),"new cache owner saves");
        card.GamerTag="Old";
        Assert(!await store.CompleteCard(10,cardToken,card,21600,default),"stale cache builder cannot overwrite a newer card");
        await store.ReleaseCard(10,cardToken,default);
        Assert((await store.ClaimCard(10,Guid.NewGuid(),120,default)).Card!.GamerTag=="New","late cleanup does not invalidate current cache");
        Console.WriteLine("PASS PostgreSQL snapshot/cooldown concurrency, automatic leases, stale-writer fencing, pool history, cache races and pooled connection reuse");
        await SnapshotTransitions(store,db);
    }

    private static async Task SnapshotTransitions(IBracketRunnerStore store,NpgsqlConnection db)
    {
        var f=new Fixture();
        var first=new SengokuProvider.Library.Models.Events.PhaseGroup {Id=17,BracketType="SINGLE_ELIMINATION",DisplayIdentifier="A",
            StartAt=DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),Phase=new() {Id=6,Name="Round 1",PhaseOrder=1},State=2};
        var next=new SengokuProvider.Library.Models.Events.PhaseGroup {Id=18,BracketType="SINGLE_ELIMINATION",DisplayIdentifier="B",
            StartAt=DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),Phase=new() {Id=8,Name="Top 8",PhaseOrder=2},State=1};
        var entrant=new SengokuProvider.Library.Models.Events.Entrant {Id=100,Participants=[new() {Player=new() {Id=50}}],Seeds=[new() {Id=1,PhaseGroup=first,Phase=first.Phase}]};
        var ev=new SengokuProvider.Library.Models.Events.BracketEventContext {Id=1,Name="Test",UserEntrant=entrant};
        bool finished=false; int histories=0; bool failDownload=false;
        var query=Stub.For<SengokuProvider.Library.Services.Players.IPlayerQueryService>((name,args)=>name switch {
            "QueryBracketEvent"=>Task.FromResult(ev),
            "QueryBracketPlayedSets"=>PlayedSets(),
            "QueryBracketSnapshotGroup"=>Group((int)args![0]!),
            "QueryBracketPlayerCard"=>Card((int)args![0]!),
            _=>throw new Exception(name)
        });
        Task<SengokuProvider.Library.Models.Events.PhaseGroupGraphQL> Group(int id)
        {
            if (failDownload) throw new ApplicationException("Incomplete page");
            var set=Fixture.Set("s1",1,Fixture.Slot("a",100,50),Fixture.Slot("b",200,60));
            if (finished && id==17) {set.State=3;set.WinnerId=100;}
            return Task.FromResult(new SengokuProvider.Library.Models.Events.PhaseGroupGraphQL {PhaseGroup=new() {Id=id,BracketType="SINGLE_ELIMINATION",Sets=new() {Nodes=[set]}}});
        }
        Task<List<SengokuProvider.Library.Models.Events.SetNode>> PlayedSets()
        {
            if (failDownload) throw new ApplicationException("Incomplete history page");
            var set=Fixture.Set("1",1,Fixture.Slot("a",100,50),Fixture.Slot("b",200,60));
            set.State=3; set.WinnerId=100; set.PhaseGroup=first;
            return Task.FromResult(finished ? new List<SengokuProvider.Library.Models.Events.SetNode> {set} : []);
        }
        Task<BracketPlayerCard> Card(int id) {histories++;return Task.FromResult(new BracketPlayerCard {StartggPlayerId=id,GamerTag="Player "+id,AsOf=DateTimeOffset.UtcNow});}
        var service=new SengokuDispatcher.Library.Workflows.Players.BracketRunnerService(query,store,new(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SengokuDispatcher.Library.Workflows.Players.BracketRunnerService>.Instance);
        var request=new BracketSnapshotRequest {EventSlug="tournament/test/event/transitions",StartggPlayerId=50,ForceRefresh=true};
        var result=await service.Refresh(request,default);
        Assert(result.Snapshot!.State=="Active" && result.Snapshot.Path.Count==1,"active group captures reachable opponent");
        var id=result.WatchId;
        async Task<BracketWatchResult> Refresh()
        {
            await db.ExecuteAsync("UPDATE bracket_runner_watches SET last_requested_at=now()-interval '2 minutes' WHERE id=@id",new {id});
            return await service.Refresh(request,default);
        }
        finished=true;
        result=await Refresh();
        Assert(result.Snapshot!.State=="AwaitingNextRound" && result.Snapshot.Path.Count==0 && result.Snapshot.PhaseGroupId==17,"player can finish before the pool; no unconfirmed advancement");
        entrant.Seeds!.Add(new() {Id=2,PhaseGroup=next,Phase=next.Phase});
        result=await Refresh();
        Assert(result.Snapshot!.PhaseGroupId==18 && result.Snapshot.State=="Scheduled" && result.Rounds.Count==2,"confirmed assignment advances with previous pool retained");
        Assert(result.NextCheckAt>DateTimeOffset.UtcNow.AddMinutes(14),"future group uses configured prestart interval");
        Assert(histories==2,"history cache reused across all pool refreshes");
        var saved=result.Snapshot.SnapshotId; failDownload=true;
        result=await Refresh();
        Assert(result.Snapshot!.SnapshotId==saved && result.LastError!=null,"upstream failure retains previous pool snapshot");
        failDownload=false; entrant.Standing=new() {IsFinal=true,Placement=5};
        result=await Refresh();
        Assert(result.Snapshot!.State=="Eliminated" && result.NextCheckAt==null && result.Snapshot.Path.Count==0,"confirmed final standing stops automatic refresh");
        Assert(result.Snapshot.PlayedSetsStatus=="Complete" && result.Snapshot.PlayedSets?.Count==1 && result.Snapshot.FinalPlacement==5,
            "final capture persists completed history and authoritative placement");
        var goodHistory=result.Snapshot.SnapshotId; failDownload=true;
        result=await Refresh();
        Assert(result.Snapshot!.SnapshotId==goodHistory && result.Snapshot.PlayedSets?.Count==1 && result.LastError!=null,
            "failed history download retains the complete previous terminal history");
        Console.WriteLine("PASS snapshot service current pool, awaiting progression, confirmed next assignment, scheduled cadence, cached player history and terminal standing");
    }
}
