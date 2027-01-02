using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Dapper;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Factories;
using SengokuDispatcher.Library.Handlers;
using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuDispatcher.Library.Services.Scheduling;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Regions;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Events;

namespace LocalEnvironment;

// Uses the real private SQL in the disposable local database; upstream and queue I/O are synthetic.
static class CatalogIntakeChecks
{
    private const int FirstId = 1_950_000_000;
    private static readonly DateTime Start = new(2020, 1, 2, 18, 0, 0, DateTimeKind.Utc);

    public static async Task Run(string connection)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection);
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1") ||
            settings.Database?.StartsWith("sengoku_local", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Catalog checks require a disposable local database.");

        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        if (await db.ExecuteScalarAsync<bool>("SELECT to_regclass('sengoku_local_control.snapshot_metadata') IS NOT NULL"))
            throw new InvalidOperationException("Catalog checks cannot modify a persistent snapshot.");
        if (await db.ExecuteScalarAsync<bool>("""
            SELECT EXISTS(SELECT FROM events WHERE link_id>=@first)
                OR EXISTS(SELECT FROM tournament_links WHERE id>=@first)
                OR EXISTS(SELECT FROM public.player_intake_outbox WHERE event_link>=@first OR tournament_link>=@first)
            """, new { first = FirstId }))
            throw new InvalidOperationException("Catalog synthetic identities are already occupied; use a fresh test database.");

        try { await RunCatalogChecks(connection, db); }
        finally
        {
            // Leave the subsequent hosted Dispatcher tests only their own work to publish.
            await db.ExecuteAsync("""
                DELETE FROM public.player_intake_outbox
                WHERE event_link BETWEEN @first AND @last AND tournament_link BETWEEN @first AND @last
                """, new { first = FirstId, last = FirstId + 999 });
        }
    }

    private static async Task RunCatalogChecks(string connection, NpgsqlConnection db)
    {
        var region = await db.QueryFirstAsync<Region>("SELECT id::text AS \"Id\", name AS \"Name\" FROM regions ORDER BY id LIMIT 1");
        var assertions = 0;
        void Check(bool valid, string message)
        {
            assertions++;
            if (!valid) throw new Exception("Catalog intake: " + message);
        }

        var bus = new RecordingBus();
        using var fixture = new WorkflowFixture(connection, bus);
        var writer = new EventIntakeService(connection);
        var venue = "123 Catalog Regression Avenue, Savannah, GA 31401";

        // Parent IDs must never be used to reserve child rows.
        fixture.Nodes = [Node(FirstId, FirstId + 1, venue, region.Name)];
        Check(await fixture.ImportParent(FirstId) == 1, "parent import reports its real child");
        Check(await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM events WHERE link_id=@parent) AND EXISTS(SELECT FROM tournament_links WHERE id=@child AND event_link=@parent)",
            new { parent = FirstId, child = FirstId + 1 }), "distinct parent and child identities persist");
        Check(!await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM tournament_links WHERE id=@parent)", new { parent = FirstId }),
            "parent intake creates no ID-only child placeholder");
        Check(bus.Children.Count == 0 && await HasPendingWork(db, (FirstId, FirstId + 1)),
            "parent intake records only the real child for durable publication without contacting the broker");

        // GraphQL can return data and errors together; a plausible partial node is not a capture.
        {
            var before = await Snapshot(db);
            var sends = bus.Children.Count;
            var requests = fixture.QueryCount;
            fixture.Nodes = [Node(FirstId + 2, FirstId + 3, venue, region.Name)];
            fixture.GraphQlErrors = true;
            var rejected = false;
            try { await fixture.ImportParent(FirstId + 2); }
            catch (InvalidOperationException ex) when (ex.Message == "Start.gg returned an incomplete tournament response.") { rejected = true; }
            finally { fixture.GraphQlErrors = false; }
            Check(rejected && fixture.QueryCount == requests + 1, "partial GraphQL data is rejected without a hidden retry");
            Check(await Snapshot(db) == before && bus.Children.Count == sends, "partial GraphQL data causes no catalog or queue effects");
        }

        // Enter the real worker callback. A failed later page must preserve the
        // original message for retry or review and never persist earlier pages.
        foreach (var incomplete in new[] { "errors", "missingData", "missingPageInfo", "missingChildren" })
        {
            var before = await Snapshot(db);
            var queue = new RecordingBus();
            var second = Node(FirstId + 6, FirstId + 7, "4 Catalog Queue Regression Road", region.Name);
            if (incomplete == "missingChildren") second["events"] = null;
            using var location = new WorkflowFixture(connection, queue)
            {
                Pages = [new([Node(FirstId + 4, FirstId + 5, "2 Catalog Queue Regression Road", region.Name)]),
                    new([second],
                        Errors: incomplete == "errors", MissingData: incomplete == "missingData", MissingPageInfo: incomplete == "missingPageInfo")]
            };
            var expectedMessage = incomplete switch
            {
                "errors" => "Start.gg returned an incomplete tournament response.",
                "missingData" => "Start.gg returned no tournament data.",
                "missingChildren" => "Start.gg returned incomplete child tournament data.",
                _ => "Start.gg returned incomplete tournament page metadata."
            };
            var result = await location.ProcessLocationMessage();

            Check(result.Failure is InvalidOperationException { InnerException: null } && result.Failure.Message == expectedMessage,
                "incomplete later location page propagates its original exception type/message through the worker");
            Check(result.Preserved(retryable: incomplete != "errors"),
                "incomplete location downloads are abandoned and explicit GraphQL errors dead-lettered safely");
            int[] attempts = incomplete == "errors" ? [1, 2] : [1, 2, 2, 2];
            Check(location.QueryCount == attempts.Length && location.RequestedPages.SequenceEqual(attempts),
                "incomplete downloads retry only the failed page, explicit GraphQL errors propagate immediately");
            Check(location.Rejections.Count == attempts.Length - 1 && location.Rejections.All(stage =>
                stage.Data["StateCode"] == "GA" && stage.Data["Page"] == "2"),
                "the rejection identifies the requested page even when no page metadata was returned");
            Check(await Snapshot(db) == before && queue.Children.Count == 0,
                "incomplete later location page writes no addresses, parents or children and sends no player work");
        }

        {
            var before = await Snapshot(db);
            var queue = new RecordingBus();
            using var location = new WorkflowFixture(connection, queue)
            {
                Pages = [new([Node(FirstId + 4, FirstId + 5, "2 Catalog Queue Regression Road", region.Name)]),
                    new([Node(FirstId + 6, FirstId + 7, "4 Catalog Queue Regression Road", region.Name)], Status: HttpStatusCode.TooManyRequests, RetryAfter: 1),
                    new([Node(FirstId + 8, FirstId + 9, "8 Catalog Queue Regression Road", region.Name)])]
            };
            var result = await location.ProcessLocationMessage();
            Check(result.Failure is GraphQLHttpRequestException { StatusCode: HttpStatusCode.TooManyRequests },
                "exhausted later-page throttling preserves the original HTTP429 failure");
            Check(result.Preserved(retryable: true), "exhausted location throttling abandons the original work once");
            Check(location.QueryCount == 4 && location.RequestedPages.SequenceEqual([1, 2, 2, 2]),
                "location retries are bounded to three attempts at the failed page and never advance beyond it");
            Check(await Snapshot(db) == before && queue.Children.Count == 0,
                "exhausted later-page throttling writes no catalog data and sends no player work");
        }

        {
            var before = await Snapshot(db);
            var queue = new RecordingBus();
            using var parent = new WorkflowFixture(connection, queue)
            {
                Pages = [new([], Status: HttpStatusCode.TooManyRequests, RetryAfter: 1)]
            };
            var result = await parent.ProcessMessage(JsonSerializer.Serialize(new
            {
                MessagePriority = 0,
                Command = new LinkTournamentByEventIdCommand { EventLinkId = FirstId + 4, Topic = CommandRegistry.LinkTournamentByEvent }
            }));
            Check(result.Failure is GraphQLHttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } &&
                result.Preserved(retryable: true) && parent.QueryCount == 3,
                "exhausted parent-link throttling cannot masquerade as a valid empty result");
            Check(await Snapshot(db) == before && queue.Children.Count == 0,
                "a throttled parent-link lookup leaves the catalog and queue unchanged");
        }

        // Complete multi-page and empty scans remain successful worker no-error paths.
        {
            var queue = new RecordingBus();
            using var location = new WorkflowFixture(connection, queue)
            {
                Pages = [new([Node(FirstId + 120, FirstId + 121, "6 Catalog Queue Regression Road", region.Name)]),
                    new([Node(FirstId + 122, FirstId + 123, "6 Catalog Queue Regression Road", region.Name)])]
            };
            var result = await location.ProcessLocationMessage();
            Check(result.Failure is null && result.Receiver.Completed.Count == 1 && ReferenceEquals(result.Receiver.Completed[0], result.Message)
                && result.Receiver.DeadLetters.Count == 0, "valid multi-page location work completes once without dead-lettering");
            Check(location.QueryCount == 2 && location.RequestedPages.SequenceEqual([1, 2]), "valid location capture reads every page exactly once");
            Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events WHERE link_id=ANY(@ids)", new { ids = new[] { FirstId + 120, FirstId + 122 } }) == 2
                && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM tournament_links WHERE id=ANY(@ids)", new { ids = new[] { FirstId + 121, FirstId + 123 } }) == 2
                && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses WHERE address='6 Catalog Queue Regression Road'") == 1,
                "valid multi-page location capture persists both pages and reuses their venue");
            Check(queue.Children.Count == 0 && await HasPendingWork(db, (FirstId + 120, FirstId + 121), (FirstId + 122, FirstId + 123)),
                "multi-page location work commits one job per child without inline publication");
        }
        {
            var before = await Snapshot(db);
            var queue = new RecordingBus();
            using var location = new WorkflowFixture(connection, queue) { Pages = [new([])] };
            var result = await location.ProcessLocationMessage();
            Check(result.Failure is null && result.Receiver.Completed.Count == 1 && ReferenceEquals(result.Receiver.Completed[0], result.Message)
                && result.Receiver.DeadLetters.Count == 0, "valid empty location scan completes once without dead-lettering");
            Check(location.QueryCount == 1 && location.RequestedPages.SequenceEqual([1]), "valid empty scan makes exactly one upstream request");
            Check(await Snapshot(db) == before && queue.Children.Count == 0, "valid empty scan has no catalog or downstream effects");
        }

        await CheckPageRecovery(connection, db, region.Name, Check);
        await CheckVenueConflicts(connection, db, region.Name, Check);
        await CheckScheduledIntake(connection, db, region.Name, Check);
        await CheckRegionGroup(fixture.Query, db, Check);
        await CheckCountryIntake(connection, db, region, Check);

        // A real child may legitimately share an integer with an unrelated parent.
        fixture.Nodes = [Node(FirstId + 10, FirstId + 20, venue, region.Name)];
        await fixture.ImportParent(FirstId + 10);
        var existingChild = await db.ExecuteScalarAsync<string>("SELECT to_jsonb(t)::text FROM tournament_links t WHERE id=@id", new { id = FirstId + 20 });
        fixture.Nodes = [Node(FirstId + 20, FirstId + 21, venue, region.Name)];
        await fixture.ImportParent(FirstId + 20);
        Check(existingChild == await db.ExecuteScalarAsync<string>("SELECT to_jsonb(t)::text FROM tournament_links t WHERE id=@id", new { id = FirstId + 20 }),
            "overlapping parent identity preserves the unrelated genuine child row");
        Check(await db.ExecuteScalarAsync<int>("SELECT event_link FROM tournament_links WHERE id=@id", new { id = FirstId + 21 }) == FirstId + 20,
            "overlapping identity still imports the new parent's own child");

        // Reuse within one response, in the same workflow, and in a fresh workflow instance.
        var shared = "456 Catalog Regression Street, Savannah, GA 31401";
        fixture.Nodes = [Node(FirstId + 30, FirstId + 31, shared, region.Name), Node(FirstId + 32, FirstId + 33, shared, region.Name)];
        await fixture.ImportLocation();
        var sharedId = await db.ExecuteScalarAsync<int>("SELECT id FROM addresses WHERE address=@shared", new { shared });
        Check(sharedId > 0 && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses WHERE address=@shared", new { shared }) == 1,
            "two parents in one response share one stored address");
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events WHERE link_id=ANY(@ids) AND address_id=@sharedId",
            new { ids = new[] { FirstId + 30, FirstId + 32 }, sharedId }) == 2, "both parents reference the resolved shared address");
        await fixture.ImportLocation();
        using (var fresh = new WorkflowFixture(connection, bus) { Nodes = fixture.Nodes })
            await fresh.ImportLocation();
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses WHERE address=@shared", new { shared }) == 1,
            "repeated imports and fresh workflows do not duplicate the venue");
        Check(await db.ExecuteScalarAsync<bool>("SELECT latitude IS NULL AND longitude IS NULL FROM addresses WHERE id=@sharedId", new { sharedId }),
            "omitted coordinates stay null instead of becoming zero");
        var sharedAddress = await fixture.ReadAddress(sharedId);
        Check(sharedAddress.Id == sharedId && sharedAddress.Address == shared && sharedAddress.Latitude is null && sharedAddress.Longitude is null,
            "legacy address reads preserve nullable coordinates and the resolved identity");
        var knownRegion = await db.ExecuteScalarAsync<string?>("SELECT region FROM events WHERE link_id=@id", new { id = FirstId + 30 });
        fixture.Nodes = [Node(FirstId + 30, FirstId + 31, shared, "")];
        await fixture.ImportParent(FirstId + 30);
        Check(await db.ExecuteScalarAsync<string?>("SELECT region FROM events WHERE link_id=@id", new { id = FirstId + 30 }) == knownRegion,
            "unknown region on refresh preserves the previously resolved region");

        // Only positive online-only evidence permits an absent physical venue.
        var addressCount = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses");
        fixture.Nodes = [Node(FirstId + 40, FirstId + 41, null, region.Name, online: true, offline: false)];
        await fixture.ImportParent(FirstId + 40);
        Check(await db.ExecuteScalarAsync<bool>("SELECT address_id IS NULL AND online_tournament FROM events WHERE link_id=@id", new { id = FirstId + 40 }),
            "online-only intake persists a null address reference");
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses") == addressCount,
            "online-only intake creates no invented address or coordinates");
        fixture.Nodes = [Node(FirstId + 42, FirstId + 43, "  ", region.Name, online: true, offline: false)];
        await fixture.ImportParent(FirstId + 42);
        Check(await db.ExecuteScalarAsync<bool>("SELECT address_id IS NULL FROM events WHERE link_id=@id", new { id = FirstId + 42 }),
            "blank online-only venue is treated as unknown, not persisted");
        fixture.Nodes = [Node(FirstId + 44, FirstId + 45, venue, region.Name, online: true, offline: true),
            Node(FirstId + 46, FirstId + 47, venue, region.Name, online: null, offline: null)];
        await fixture.ImportLocation();
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events WHERE link_id=ANY(@ids) AND address_id IS NOT NULL",
            new { ids = new[] { FirstId + 44, FirstId + 46 } }) == 2,
            "hybrid and unknown attendance remain valid when a real venue is supplied");
        foreach (var sentinel in new[] { "online", "default", "unknown", "n/a" })
        {
            fixture.Nodes = [Node(FirstId + 48, FirstId + 49, sentinel, region.Name, online: true, offline: false)];
            Check(await fixture.ImportParent(FirstId + 48) == 1 && bus.Children.Count == 0
                && await HasPendingWork(db, (FirstId + 48, FirstId + 49)),
                "repeated online-only imports with venue markers share one pending job for the real child");
            Check(await db.ExecuteScalarAsync<bool>("SELECT address_id IS NULL AND online_tournament FROM events WHERE link_id=@id",
                new { id = FirstId + 48 }) && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses") == addressCount,
                "online-only venue markers never create an address");
        }

        // Reject an invalid refresh before it overwrites any last-good metadata or publishes work.
        foreach (var invalid in new string?[] { null, "", "  ", "online", "DEFAULT", "unknown", "n/a" })
        {
            var before = await Snapshot(db);
            var sends = bus.Children.Count;
            var refresh = Node(FirstId, FirstId + 1, invalid, region.Name);
            refresh["name"] = "Rejected replacement";
            refresh["slug"] = "tournament/rejected-replacement";
            refresh["startAt"] = new DateTimeOffset(Start.AddDays(2)).ToUnixTimeSeconds();
            fixture.Nodes = [refresh];
            await Reject(() => fixture.ImportParent(FirstId));
            Check(await Snapshot(db) == before, "invalid offline refresh preserves all stored parent/child/address data");
            Check(bus.Children.Count == sends, "invalid offline refresh sends no player work");
        }
        foreach (var attendance in new[] { (Online: (bool?)true, Offline: (bool?)true), (Online: (bool?)null, Offline: (bool?)null), (Online: (bool?)true, Offline: (bool?)null) })
        {
            var before = await Snapshot(db);
            var sends = bus.Children.Count;
            fixture.Nodes = [Node(FirstId + 50, FirstId + 51, null, region.Name, attendance.Online, attendance.Offline)];
            await Reject(() => fixture.ImportParent(FirstId + 50));
            Check(await Snapshot(db) == before && bus.Children.Count == sends,
                "hybrid or insufficient attendance evidence cannot bypass the street-address requirement");
        }

        // Validate every node before beginning address or parent persistence.
        {
            var before = await Snapshot(db);
            var sends = bus.Children.Count;
            fixture.Nodes = [Node(FirstId + 60, FirstId + 61, "789 Catalog Regression Lane, Savannah, GA 31401", region.Name),
                Node(FirstId + 62, FirstId + 63, null, region.Name)];
            await Reject(fixture.ImportLocation);
            Check(await Snapshot(db) == before && bus.Children.Count == sends,
                "invalid second node leaves the valid first node, its address and downstream work unapplied");
        }

        // Duplicate child identities are rejected before valid parents or venues can be written.
        {
            var before = await Snapshot(db);
            var sends = bus.Children.Count;
            fixture.Nodes = [Node(FirstId + 64, FirstId + 65, "812 Catalog Duplicate Lane, Savannah, GA 31401", region.Name),
                Node(FirstId + 66, FirstId + 65, "814 Catalog Duplicate Lane, Savannah, GA 31401", region.Name)];
            await Reject(fixture.ImportLocation);
            Check(await Snapshot(db) == before && bus.Children.Count == sends,
                "duplicate child identities across valid parents leave all parents, addresses and downstream work unapplied");

            var child = new TournamentData
            {
                Id = FirstId + 67, EventId = FirstId, GameId = 33945,
                UrlSlug = "tournament/synthetic-duplicate/event/duplicate", LastUpdated = DateTime.UtcNow
            };
            await Reject(() => writer.InsertNewTournamentData(0, [child, child]));
            Check(await Snapshot(db) == before && bus.Children.Count == sends,
                "direct child persistence rejects duplicate identities before database effects");
            var conflict = new TournamentData
            {
                Id = FirstId + 1, EventId = FirstId + 40, GameId = 33945,
                UrlSlug = "tournament/synthetic-conflict/event/duplicate", LastUpdated = DateTime.UtcNow
            };
            await Reject(() => writer.InsertNewTournamentData(0, [child, conflict]));
            Check(await Snapshot(db) == before, "a later batch cannot reparent a stored child or commit its earlier siblings");
        }

        // Coordinates are optional, but supplied coordinates must be valid.
        foreach (var coordinate in new[] { (91d, 0d), (-91d, 0d), (0d, 181d), (0d, -181d) })
        {
            var before = await Snapshot(db);
            var sends = bus.Children.Count;
            var invalid = Node(FirstId + 70, FirstId + 71, venue, region.Name);
            invalid["lat"] = coordinate.Item1;
            invalid["lng"] = coordinate.Item2;
            fixture.Nodes = [invalid];
            await Reject(() => fixture.ImportParent(FirstId + 70));
            Check(await Snapshot(db) == before && bus.Children.Count == sends, "out-of-range coordinates fail without side effects");
        }

        // Legacy public writer entry points cannot recreate incomplete records.
        var legacy = Parent(FirstId + 80, region.Id, online: false);
        legacy.AddressID = sharedId;
        await writer.InsertNewEventsData([legacy]);
        Check(await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM events WHERE link_id=@id) AND NOT EXISTS(SELECT FROM tournament_links WHERE id=@id)", new { id = legacy.LinkID }),
            "legacy parent writer no longer creates child placeholders");
        Check(await db.ExecuteScalarAsync<int>("SELECT address_id FROM events WHERE link_id=@id", new { id = legacy.LinkID }) == sharedId,
            "legacy parent writer retains the supplied existing venue");
        await writer.InsertNewEventsData([Parent(FirstId + 81, region.Id, online: true)]);
        Check(await db.ExecuteScalarAsync<bool>("SELECT online_tournament AND address_id IS NULL FROM events WHERE link_id=@id",
            new { id = FirstId + 81 }), "legacy parent writer accepts an online-only parent without a venue");
        await CheckAtomicPlayerWork(connection, db, FirstId + 81, Check);
        var beforeLegacyRejection = await Snapshot(db);
        await Reject(() => writer.InsertNewEventsData([Parent(FirstId + 82, region.Id, online: false)]));
        Check(await Snapshot(db) == beforeLegacyRejection,
            "legacy parent writer rejects an offline parent without a venue");
        foreach (var invalid in new[] { "", "  ", "online", "default", "unknown", "n/a" })
        {
            var before = await Snapshot(db);
            await Reject(() => writer.InsertNewAddressData([
                new AddressData { Address = "901 Catalog Regression Drive, Savannah, GA 31401" }, new AddressData { Address = invalid }]));
            Check(await Snapshot(db) == before, "legacy address writer validates the entire batch before inserting");
        }
        foreach (var coordinate in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var before = await Snapshot(db);
            await Reject(() => writer.InsertNewAddressData([new AddressData { Address = venue, Latitude = coordinate }]));
            Check(await Snapshot(db) == before, "legacy address writer rejects non-finite coordinates");
        }

        // A database failure after the first valid row must roll back the address and parents together.
        var beforeRollback = await Snapshot(db);
        try
        {
            await db.ExecuteAsync("""
                CREATE FUNCTION catalog_regression_reject_parent() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.link_id = 1950000091 THEN
                        RAISE EXCEPTION 'Synthetic catalog persistence failure' USING ERRCODE='P0001';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER catalog_regression_reject_parent BEFORE INSERT OR UPDATE ON events
                    FOR EACH ROW EXECUTE FUNCTION catalog_regression_reject_parent();
                """);
            var rollbackVenue = "950 Catalog Regression Court, Savannah, GA 31401";
            await RejectDatabase(() => writer.InsertEventCatalogData([
                new EventCatalogEntry(Parent(FirstId + 90, region.Id, online: false), new AddressData { Address = rollbackVenue }, true),
                new EventCatalogEntry(Parent(FirstId + 91, region.Id, online: false), new AddressData { Address = rollbackVenue }, true)], CancellationToken.None));
            Check(await Snapshot(db) == beforeRollback, "second parent database failure rolls back first parent and new shared address");
        }
        finally
        {
            await db.ExecuteAsync("DROP TRIGGER IF EXISTS catalog_regression_reject_parent ON events; DROP FUNCTION IF EXISTS catalog_regression_reject_parent();");
        }

        // Database coordination must hold across independent writer instances, not just a workflow cache.
        const int writers = 8;
        var concurrentVenue = "1000 Catalog Regression Boulevard, Savannah, GA 31401";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, writers).Select(async index =>
        {
            await gate.Task;
            var isolatedWriter = new EventIntakeService(connection);
            await isolatedWriter.InsertEventCatalogData([new EventCatalogEntry(
                Parent(FirstId + 100 + index, region.Id, online: false),
                new AddressData { Address = concurrentVenue, Latitude = 0, Longitude = 0 }, true)], CancellationToken.None);
        }).ToArray();
        gate.SetResult();
        await Task.WhenAll(tasks);
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses WHERE address=@address", new { address = concurrentVenue }) == 1,
            "concurrent independent writers resolve exactly one shared address");
        Check(await db.ExecuteScalarAsync<bool>("SELECT count(*)=@writers AND count(DISTINCT address_id)=1 AND count(address_id)=@writers FROM events WHERE link_id>=@first AND link_id<@last",
            new { writers, first = FirstId + 100, last = FirstId + 100 + writers }), "all concurrent parents reference that same address");
        Check(await db.ExecuteScalarAsync<bool>("SELECT latitude=0 AND longitude=0 FROM addresses WHERE address=@address", new { address = concurrentVenue }),
            "explicit valid zero coordinates are preserved");
        Check(!await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM tournament_links WHERE id>=@first AND id<@last)",
            new { first = FirstId + 100, last = FirstId + 100 + writers }), "concurrent parent writes create no child placeholders");
        Check(bus.Children.Count == 0, "catalog persistence never sends player work inline");
        Check(fixture.QueryCount > 0, "workflow assertions traversed the GraphQL transport");
        Console.WriteLine($"PASS catalog identity, venue validation, last-good preservation, concurrent address reuse and atomic player work ({assertions} assertions)");
    }

    private static async Task<bool> HasPendingWork(NpgsqlConnection db, params (int Parent, int Child)[] expected)
    {
        var jobs = await db.QueryAsync<(int Parent, int Child, bool Pending)>("""
            SELECT event_link, tournament_link, sent_at IS NULL AND completed_at IS NULL
            FROM public.player_intake_outbox WHERE event_link=ANY(@parents) ORDER BY tournament_link
            """, new { parents = expected.Select(row => row.Parent).Distinct().ToArray() });
        return jobs.SequenceEqual(expected.OrderBy(row => row.Child).Select(row => (row.Parent, row.Child, true)));
    }

    private static async Task CheckAtomicPlayerWork(string connection, NpgsqlConnection db, int parent, Action<bool, string> check)
    {
        const int first = FirstId + 92;
        TournamentData Bracket(int id) => new()
        {
            Id = id, EventId = parent, GameId = 33945, EntrantsNum = 16, StartTimeUtc = Start, LastUpdated = DateTime.UtcNow,
            UrlSlug = $"tournament/catalog-regression-{parent}/event/{id}"
        };

        // Fail only once a sibling job is visible in this transaction, regardless of insert order.
        var before = await Snapshot(db);
        try
        {
            await db.ExecuteAsync("""
                CREATE FUNCTION catalog_regression_reject_job() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT FROM public.player_intake_outbox WHERE event_link=NEW.event_link) THEN
                        RAISE EXCEPTION 'Synthetic player job persistence failure' USING ERRCODE='P0001';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER catalog_regression_reject_job BEFORE INSERT ON public.player_intake_outbox
                    FOR EACH ROW WHEN (NEW.tournament_link IN (1950000092, 1950000093))
                    EXECUTE FUNCTION catalog_regression_reject_job();
                """);
            var writer = new EventIntakeService(connection);
            await RejectDatabase(() => writer.InsertNewTournamentData(0, [Bracket(first), Bracket(first + 1)]));
            check(await Snapshot(db) == before, "second job failure rolls back both child writes and the first job");
        }
        finally
        {
            await db.ExecuteAsync("""
                DROP TRIGGER IF EXISTS catalog_regression_reject_job ON public.player_intake_outbox;
                DROP FUNCTION IF EXISTS catalog_regression_reject_job();
                """);
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(0, 8).Select(async _ =>
        {
            await gate.Task;
            return await new EventIntakeService(connection).InsertNewTournamentData(0, [Bracket(first)]);
        }).ToArray();
        gate.SetResult();
        var counts = await Task.WhenAll(writers);
        check(counts.All(count => count == 1) && await HasPendingWork(db, (parent, first)),
            "independent concurrent child writers preserve intake counts and share one pending job");

        const string jobIdSql = "SELECT id FROM public.player_intake_outbox WHERE tournament_link=@first";
        var original = await db.QuerySingleAsync<Guid>(jobIdSql, new { first });
        await new EventIntakeService(connection).InsertNewTournamentData(0, [Bracket(first)]);
        check(original != Guid.Empty && await db.QuerySingleAsync<Guid>(jobIdSql, new { first }) == original,
            "a repeated capture preserves the pending job identity used for delivery deduplication");
    }

    private static async Task CheckScheduledIntake(string connection, NpgsqlConnection db, string city, Action<bool, string> check)
    {
        // Replay the scheduler's actual JSON through the worker, including the ICommand converter.
        var scheduleBus = new RecordingBus();
        using var scheduler = new WorkflowFixture(connection, scheduleBus);
        // The fixture starts 13 days and 22 hours after dispatch, beyond the old
        // horizon and beyond a cutoff rounded down to midnight on day 14.
        var cutoff = new DateTimeOffset(Start.AddHours(2));
        await scheduler.DispatchScheduled(new ScheduleClock(cutoff.AddDays(-14)));
        var message = scheduleBus.OnlineMessages.Single();
        using var envelope = JsonDocument.Parse(message);
        var command = envelope.RootElement.GetProperty("Command").Deserialize<IntakeOnlineEventsCommand>()!;
        check((int)command.Topic == 105 && command.GameIDs.SequenceEqual(EventRequestConstants.GameIDs)
            && command.StartDate > 0 && command.EndDate == cutoff.ToUnixTimeSeconds() && command.PerPage > 1,
            "scheduler dispatches one online intake with the configured games and the full 14-day horizon");
        check(scheduleBus.LocationMessages.Count == 50 && scheduleBus.LocationMessages.All(item =>
            (int)item.Command.Topic == 103 && item.Command.StartDate == command.StartDate && item.Command.EndDate == command.EndDate),
            "the serialized state and online commands share the same time window");
        // TNS rotates tournament IDs and short links. The stable discovery keys are the game IDs.
        int[] tnsGames = [33945, 49783, 37, 43868, 64423, 18, 107706, 114292];
        check(tnsGames.All(game => command.GameIDs.Count(id => id == game) == 1),
            "the scheduled message includes each weekly TNS game exactly once");
        check(command.GameIDs.Count(id => id == 73221) == 1 && command.GameIDs.Count(id => id == 48548) == 1,
            "the online search also covers Fatal Fury and Granblue for Junes");

        const int first = FirstId + 200;
        var online = Node(first, first + 1, null, null, online: true, offline: false);
        online["addrState"] = online["countryCode"] = null;
        online["endAt"] = online["registrationClosesAt"] = online["isRegistrationOpen"] = null;
        online["events"] = new[] { Child(first, first + 1), Child(first, first + 2, "tekken", 49783) };
        // hasOnlineEvents can also match hybrids. Their parents and children belong to local intake.
        var hybrids = Enumerable.Range(1, command.PerPage - 1).Select(i =>
            Node(first + 100 + 2 * i, first + 101 + 2 * i, "7 Hybrid Road", "Savannah", online: true, offline: true));
        var firstPage = new GraphQlPage([online, .. hybrids]);
        var lastPage = new GraphQlPage([Node(first + 10, first + 11, "Online", null, online: true, offline: false)]);
        foreach (var (scenario, page) in new[]
        {
            ("partial data", lastPage with { Errors = true }),
            ("missing data", lastPage with { MissingData = true }),
            ("missing page metadata", lastPage with { MissingPageInfo = true }),
            ("wrong page number", lastPage with { ReportedPage = 1 }),
            ("child claimed by two parents", new GraphQlPage([Node(first + 10, first + 1, null, null, true, false)]))
        })
        {
            var before = await Snapshot(db);
            var queue = new RecordingBus();
            using var worker = new WorkflowFixture(connection, queue) { Pages = [firstPage, page], ExpectedOnline = command };
            var result = await worker.ProcessMessage(message);
            int[] attempts = page.MissingData || page.MissingPageInfo ? [1, 2, 2, 2] : [1, 2];
            check(worker.RequestedPages.SequenceEqual(attempts), $"online {scenario} retries only incomplete downloads");
            check(result.Failure is InvalidOperationException or ArgumentException &&
                result.Preserved(retryable: page.MissingData || page.MissingPageInfo || page.ReportedPage.HasValue),
                $"online {scenario} preserves failed work");
            check(await Snapshot(db) == before && queue.Children.Count == 0, $"online {scenario} has no catalog or downstream effects");
        }
        {
            var before = await Snapshot(db);
            var queue = new RecordingBus();
            using var worker = new WorkflowFixture(connection, queue) { Pages = [new([])], ExpectedOnline = command };
            var result = await worker.ProcessMessage(message);
            check(result.Failure is null && result.Receiver.Completed.SequenceEqual([result.Message]) && result.Receiver.DeadLetters.Count == 0
                && worker.RequestedPages.SequenceEqual([1]), "valid empty online scan completes exactly once");
            check(await Snapshot(db) == before && queue.Children.Count == 0, "empty online scan has no catalog or downstream effects");
        }
        {
            var addresses = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses");
            var queue = new RecordingBus();
            using var worker = new WorkflowFixture(connection, queue) { Pages = [firstPage, lastPage], ExpectedOnline = command };
            var result = await worker.ProcessMessage(message);
            check(result.Failure is null && result.Receiver.Completed.SequenceEqual([result.Message]) && result.Receiver.DeadLetters.Count == 0
                && worker.RequestedPages.SequenceEqual([1, 2]), "online worker reads two distinct pages and completes exactly once");
            var parents = await db.QueryAsync<(int Id, bool Online, int? Address)>(
                "SELECT link_id, online_tournament, address_id FROM events WHERE link_id>=@first ORDER BY link_id", new { first });
            check(parents.SequenceEqual([(first, true, null), (first + 10, true, null)])
                && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM addresses") == addresses,
                "only online-only parents persist, with neither null nor marker venues creating addresses");
            check(await db.ExecuteScalarAsync<bool>("""
                SELECT end_time IS NULL AND closing_registration_date IS NULL AND registration_open IS NULL
                FROM events WHERE link_id=@first
                """, new { first }), "absent online metadata stays unknown");
            var children = await db.QueryAsync<(int Parent, int Child)>(
                "SELECT event_link, id FROM tournament_links WHERE event_link>=@first OR id>=@first ORDER BY id", new { first });
            check(children.SequenceEqual([(first, first + 1), (first, first + 2), (first + 10, first + 11)]),
                "each accepted online child retains its own parent across pages");
            check(queue.Children.Count == 0 && await HasPendingWork(db, children.ToArray()),
                "the online worker records exactly one job per accepted child without inline publication");
        }

        // Junes reads edition identities and distinct linked game IDs without a venue or games-table join.
        const int start = first + 500;
        // A second Tōkon edition must keep its own parent and brackets in the same search window.
        int[] editionGames = [.. tnsGames, 107706, 48548, 73221];
        var week = editionGames.Select((game, i) =>
        {
            var parent = start + 3 * i;
            var node = Node(parent, parent + 1, null, null, online: true, offline: false);
            node["addrState"] = node["countryCode"] = null;
            node["events"] = new[] { Child(parent, parent + 1, "main", game), Child(parent, parent + 2, "redemption", game) };
            return node;
        }).ToArray();
        var weeklyQueue = new RecordingBus();
        using var weeklyWorker = new WorkflowFixture(connection, weeklyQueue)
        {
            Pages = week.Chunk(command.PerPage).Select(nodes => new GraphQlPage(nodes)).ToArray(),
            ExpectedOnline = command
        };
        var intake = await weeklyWorker.ProcessMessage(message);
        var weeklyParents = Enumerable.Range(0, week.Length).Select(i => start + 3 * i).ToArray();
        var weeklyJobs = weeklyParents.SelectMany(id => new[] { (id, id + 1), (id, id + 2) }).ToArray();
        check(intake.Failure is null && intake.Receiver.Completed.SequenceEqual([intake.Message])
            && weeklyQueue.Children.Count == 0 && await HasPendingWork(db, weeklyJobs),
            "the TNS and Junes lineup records one durable job per main and redemption bracket without sending inline");
        var editions = await db.QueryAsync<(int Parent, int Game, int Brackets)>("""
            SELECT e.link_id, l.game_id, count(*)::int
            FROM event_feed_editions e JOIN tournament_links l ON l.event_link=e.link_id
            WHERE e.link_id=ANY(@weeklyParents) AND e.online AND e.ends>e.starts AND l.game_id>0
            GROUP BY e.link_id,l.game_id ORDER BY e.link_id
            """, new { weeklyParents });
        check(editions.SequenceEqual(editionGames.Select((game, i) => (weeklyParents[i], game, 2))),
            "the catalog keeps both brackets for each online edition even when two editions share a game");

        var georgia = scheduleBus.LocationMessages.Single(item => item.Command.StateCode == "GA");
        const int local = FirstId + 900;
        var offline = Node(local, local + 1, "900 Catalog Test Street, Savannah, GA", city);
        offline["events"] = new[] { Child(local, local + 1, "fatal-fury", 73221) };
        using var localWorker = new WorkflowFixture(connection, new RecordingBus())
        {
            Nodes = [offline], ExpectedLocation = georgia.Command
        };
        var location = await localWorker.ProcessMessage(georgia.Body);
        check(location.Failure is null && location.Receiver.Completed.SequenceEqual([location.Message])
            && await HasPendingWork(db, (local, local + 1)), "the state worker saves the late-window local bracket");
        var onlineParent = weeklyParents[Array.IndexOf(editionGames, 73221)];
        var fatalFury = await db.QueryAsync<(int Parent, bool Online, bool HasVenue, int Count)>("""
            SELECT e.link_id, e.online_tournament, e.address_id IS NOT NULL, count(*)::int
            FROM events e JOIN tournament_links l ON l.event_link=e.link_id
            WHERE e.link_id IN (@onlineParent, @local) AND l.game_id=73221
                AND extract(epoch FROM e.start_time)=@starts AND extract(epoch FROM e.end_time)=@ends
                AND extract(epoch FROM l.start_time)=@childStart
            GROUP BY e.link_id,e.online_tournament,e.address_id ORDER BY e.link_id
            """, new { onlineParent, local, starts = cutoff.AddHours(-2).ToUnixTimeSeconds(),
                ends = cutoff.AddHours(2).ToUnixTimeSeconds(), childStart = cutoff.AddHours(-1).ToUnixTimeSeconds() });
        check(fatalFury.SequenceEqual([(onlineParent, true, false, 2), (local, false, true, 1)]),
            "Fatal Fury preserves each parent's dates, bracket starts and venue policy even when the end exceeds the search cutoff");

        await CheckConnecticutIntake(connection, db, scheduleBus.LocationMessages.Single(item => item.Command.StateCode == "CT"), check);
    }

    private static async Task CheckConnecticutIntake(string connection, NpgsqlConnection db,
        (IntakeEventsByLocationCommand Command, string Body) scheduled, Action<bool, string> check)
    {
        const int parent = FirstId + 910;
        const string venue = "910 Test Street, Hartford, CT";
        var local = Node(parent, parent + 1, venue, "Hartford");
        local["events"] = new[] { Child(parent, parent + 1), Child(parent, parent + 2, "tekken", 49783) };
        var empty = Node(parent + 3, parent + 4, venue, "Hartford");
        empty["events"] = Array.Empty<object>();
        // Start.gg also uses CT in Spain. Without a country filter this null list blocks the state search.
        var foreign = Node(parent + 5, parent + 6, "5 Test Street", "Barcelona");
        foreign["countryCode"] = "ES";
        foreign["events"] = null;
        local["addrState"] = empty["addrState"] = foreign["addrState"] = "CT";

        var queue = new RecordingBus();
        using var worker = new WorkflowFixture(connection, queue)
        {
            ExpectedLocation = scheduled.Command, FilterByCountry = true, Nodes = [foreign, local, empty]
        };
        var result = await worker.ProcessMessage(scheduled.Body);
        check(worker.LocationFilter == ("CT", "US", false) && worker.RequestedPages.SequenceEqual([1])
            && result.Failure is null && result.Receiver.Completed.SequenceEqual([result.Message])
            && result.Receiver.Abandoned.Count == 0 && result.Receiver.DeadLetters.Count == 0,
            "the scheduled CT search scopes the upstream result to the US and completes once");
        check(worker.LocationsSaved is [var saved] && saved.Data["StateCode"] == "CT"
            && saved.Data["ResultCount"] == "2" && saved.Data["ItemCount"] == "2" && worker.Rejections.Count == 0,
            "the saved location stage reports parent and bracket counts after persistence");
        var parents = await db.QueryAsync<(int Id, string Address)>("""
            SELECT e.link_id, a.address FROM events e LEFT JOIN addresses a ON a.id=e.address_id
            WHERE e.link_id>=@parent ORDER BY e.link_id
            """, new { parent });
        var children = await db.QueryAsync<(int Parent, int Child, int Game)>("""
            SELECT event_link, id, game_id FROM tournament_links WHERE event_link>=@parent OR id>=@parent ORDER BY id
            """, new { parent });
        check(parents.SequenceEqual([(parent, venue), (parent + 3, venue)])
            && children.SequenceEqual([(parent, parent + 1, 33945), (parent, parent + 2, 49783)]),
            "both CT parents persist with their venue, and an explicit empty array creates no placeholder");
        check(queue.Children.Count == 0 && await HasPendingWork(db, (parent, parent + 1), (parent, parent + 2))
            && !await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM public.player_intake_outbox WHERE event_link>@parent)", new { parent }),
            "only the two actual CT brackets receive durable player jobs, with no inline sends");

        var before = await Snapshot(db);
        foreach (var scenario in new[] { "ChildrenNull", "ChildrenMissing", "ChildNull", "WrongCountry", "WrongState", "UnknownCountry" })
        {
            var invalid = new Dictionary<string, object?>(local) { ["name"] = "Rejected replacement" };
            switch (scenario)
            {
                case "ChildrenNull": invalid["events"] = null; break;
                case "ChildrenMissing": invalid.Remove("events"); break;
                case "ChildNull": invalid["events"] = new object?[] { null }; break;
                case "WrongCountry": invalid["countryCode"] = "ES"; break;
                case "WrongState": invalid["addrState"] = "GA"; break;
                case "UnknownCountry": invalid["countryCode"] = null; break;
            }
            var reason = scenario is "WrongCountry" or "WrongState" or "UnknownCountry" ? "LocationMismatch" : scenario;
            using var refresh = new WorkflowFixture(connection, queue) { ExpectedLocation = scheduled.Command, Nodes = [empty, invalid] };
            var failed = await refresh.ProcessMessage(scheduled.Body);
            check(failed.Failure is IncompleteIntakeException && failed.Preserved(retryable: true)
                && refresh.RequestedPages.SequenceEqual([1, 1, 1]), $"CT {scenario} exhausts bounded retries and preserves the message");
            check(refresh.LocationsSaved.Count == 0 && refresh.Rejections.Count == 3 && refresh.Rejections.All(stage => stage.Data["ReasonCode"] == reason
                && stage.Data["StateCode"] == "CT" && stage.Data["Page"] == "1" && stage.Data["EventLinkId"] == parent.ToString()),
                $"CT {scenario} records the rejected parent and requested page");
            check(await Snapshot(db) == before && queue.Children.Count == 0, $"CT {scenario} preserves the last complete capture and player work");
        }

        foreach (var (input, state, country) in new[] { (" ct ", "CT", "US"), ("QC", "QC", (string?)null) })
        {
            using var manual = new WorkflowFixture(connection, queue);
            await manual.ImportLocation(input);
            check(manual.LocationFilter == (state, country, false), $"manual {state} search uses the appropriate country scope");
            await manual.ImportGame(input);
            check(manual.LocationFilter == (state, country, true), $"game-filtered {state} search preserves its game and country scope");
        }
    }

    private static async Task CheckRegionGroup(EventQueryService query, NpgsqlConnection db, Action<bool, string> check)
    {
        string[] aliases = [" jp ", "Kr", " oCe ", " jp/KR/oce "];
        foreach (var alias in aliases)
            check((await query.QueryRelatedRegionsById(alias)).Count == 0, "a group without members has no synthetic region IDs");

        // The service opens independent connections. Commit one synthetic insert and
        // remove exactly those rows afterward, even if a lookup assertion fails.
        (string Id, string Name, string Province)[] rows =
        [
            ("QO001", "Synthetic Pacific", "OCE"),
            ("00043", "Synthetic Japan", "JP"),
            ("QG001", "Synthetic Group", "JP/KR/OCE"),
            ("00042", "Synthetic Korea", "KR"),
            ("JP-01", "合成テスト", "JP/KR/OCE"),
            ("KR-11", "가상 도시", "JP/KR/OCE"),
            ("AU-NSW", "Synthetic Local", "JP/KR/OCE"),
            ("NZ-AUK", "Synthetic Pacific", "JP/KR/OCE"),
            ("00041", "Synthetic Local", "GA"),
            ("00051", "Synthetic Related", "GA"),
            ("000421", "Synthetic Australia", "AU"), // Longer than the grouped ID 00042.
            ("QN001", "Synthetic New Zealand", "NZ"),
            ("OC001", "OCE", "OC")
        ];
        var parameters = new
        {
            ids = rows.Select(row => row.Id).ToArray(), names = rows.Select(row => row.Name).ToArray(),
            provinces = rows.Select(row => row.Province).ToArray()
        };
        var inserted = await db.ExecuteAsync("""
            INSERT INTO public.regions(id, name, province, latitude, longitude)
            SELECT id, name, province,
                   CASE WHEN strpos(id, '-') = 0 THEN 12.3 END,
                   CASE WHEN strpos(id, '-') = 0 THEN 45.6 END
            FROM unnest(@ids, @names, @provinces) AS r(id, name, province)
            """, parameters);
        try
        {
            check(inserted == rows.Length, "all synthetic lookup rows were inserted");
            string[] expected = ["00042", "00043", "AU-NSW", "JP-01", "KR-11", "NZ-AUK", "QG001", "QO001"];
            var origins = await query.GetRegionData([.. expected, "00041"]);
            check(origins.Count == 1 && origins[0].Id == "00041",
                "grouped rows with and without coordinates are excluded from distance origins");
            foreach (var partial in new[] { "AU", "NZ", "JP-0", "KR-" })
                check((await query.QueryRelatedRegionsById(partial)).Count == 0,
                    "partial country-prefixed IDs cannot identify the whole lookup group");
            foreach (var selector in aliases.Concat(expected))
            {
                check((await query.QueryRelatedRegionsById(selector)).SequenceEqual(expected),
                    "group lookup returns only explicitly labelled members once in ascending ID order");
                check((await query.QueryLocalRegionsById(selector)).Count == 0,
                    "a lookup group cannot serve as a local ZIP prefix");
                var events = await query.GetEventsByLocation(new GetTournamentsByLocationCommand
                {
                    RegionId = selector, Priority = "distance", PerPage = 10, GameIds = [33945]
                }, 1);
                check(events.Count == 0, "group lookup cannot use fallback coordinates for event searches");
            }

            var local = await query.QueryLocalRegionsById("0004");
            var related = await query.QueryRelatedRegionsById("0004");
            check(local.Contains("00041") && !local.Contains("00051") && !local.Intersect(expected).Any()
                && related.Contains("00041") && related.Contains("00051") && !related.Intersect(expected).Any(),
                "ordinary US ZIP prefixes and province expansion exclude grouped rows");
            foreach (var column in new[] { "id", "name" })
            {
                var grouped = await query.QueryRegion(new GetRegionCommand
                    { QueryParameter = Tuple.Create(column, column == "id" ? "00042" : "Synthetic Korea") });
                var ordinary = await query.QueryRegion(new GetRegionCommand
                    { QueryParameter = Tuple.Create(column, column == "id" ? "00041" : "Synthetic Local") });
                check(grouped is null && ordinary?.Id == "00041", "US city and ZIP assignment ignore grouped rows");
            }
        }
        finally
        {
            var removed = await db.ExecuteAsync("""
                DELETE FROM public.regions r USING unnest(@ids, @names, @provinces) AS fixture(id, name, province)
                WHERE r.id=fixture.id AND r.name=fixture.name AND r.province=fixture.province
                """, parameters);
            check(removed == rows.Length, "removed only the synthetic lookup rows");
        }
    }

    private static async Task CheckCountryIntake(string connection, NpgsqlConnection db, Region region, Action<bool, string> check)
    {
        var bus = new RecordingBus();
        using var scheduler = new WorkflowFixture(connection, bus, enableCountries: true);
        var cutoff = new DateTimeOffset(Start.AddHours(2));
        await scheduler.DispatchScheduled(new ScheduleClock(cutoff.AddDays(-14)));
        check(bus.LocationMessages.Count == 50 && bus.OnlineMessages.Count == 1
            && bus.CountryMessages.Select(item => item.Command.CountryCode).Order().SequenceEqual(["JP", "KR"])
            && bus.CountryMessages.All(item => (int)item.Command.Topic == 107 && item.Command.PerPage == 10
                && item.Command.EndDate == cutoff.ToUnixTimeSeconds() && item.Command.StartDate == bus.LocationMessages[0].Command.StartDate),
            "only JP and KR are scheduled in the same UTC window, even with OCE configured");
        var rejectedGroup = await scheduler.ProcessMessage(JsonSerializer.Serialize(new
        {
            MessagePriority = 0,
            Command = new { Topic = 107, CountryCode = "OCE", PerPage = 10, StartDate = 1, EndDate = 2 }
        }));
        check(rejectedGroup.Receiver.DeadLetters.SequenceEqual([(rejectedGroup.Message, "InvalidCommand")])
            && scheduler.QueryCount == 0, "an OCE lookup label cannot trigger country intake");
        var hasProjection = await db.ExecuteScalarAsync<bool>("SELECT to_regprocedure('public.junes_bracket_catalog_v1(bigint[])') IS NOT NULL");
        foreach (var (command, body) in bus.CountryMessages)
        {
            var country = command.CountryCode;
            var japan = country == "JP";
            var first = FirstId + (japan ? 920 : 960);
            var second = first + 3;
            var street = japan ? "架空町１丁目２番３号 テスト会館" : "가상로 123 테스트홀";
            var city = japan ? "東京都" : "서울특별시";
            var subdivision = japan ? "13" : "11";
            var name = japan ? "架空大会" : "가상 대회";

            // A previously local parent moves abroad. Its new city collides with a US region name.
            var original = Parent(first, region.Id, online: false);
            original.City = region.Name;
            await new EventIntakeService(connection).InsertEventCatalogData([
                new EventCatalogEntry(original, new AddressData { Address = $"{first} Country Test Road, GA" }, true)
            ]);
            check(await db.ExecuteScalarAsync<bool>("""
                SELECT region=@id AND addr_state='GA' AND country_code='US' FROM events WHERE link_id=@first
                """, new { first, id = region.Id }), $"{country} starts with a US region and subdivision");

            var local = Node(first, first + 1, street, region.Name);
            local["countryCode"] = country;
            local["addrState"] = null;
            local["name"] = name;
            local["events"] = new[] { Child(first, first + 1), Child(first, first + 2, "unlisted", 1900000001) };
            var hybrid = Node(second, second + 1, street, city, online: true, offline: true);
            hybrid["countryCode"] = country;
            hybrid["addrState"] = subdivision;
            hybrid["events"] = new[] { Child(second, second + 1, "tekken", 49783) };

            // Online-only parents count toward page totals but belong to the worldwide scan.
            var skipped = Enumerable.Range(0, command.PerPage - 1).Select(index =>
            {
                var id = first + 5 + 2 * index;
                var online = Node(id, id + 1, null, null, online: true, offline: false);
                online["countryCode"] = country;
                online["addrState"] = null;
                return online;
            });
            var firstPage = new GraphQlPage([local, .. skipped]);
            if (japan)
            {
                var before = await Snapshot(db);
                foreach (var (field, value, retryable) in new (string, object?, bool)[]
                {
                    ("countryCode", "KR", true), ("countryCode", null, true), ("events", null, true),
                    ("events", Array.Empty<object>(), true),
                    ("events", new[] { Child(second, second + 1, "unsupported", 1900000001) }, true),
                    ("venueAddress", null, false)
                })
                {
                    var rejected = new Dictionary<string, object?>(hybrid) { [field] = value };
                    using var broken = new WorkflowFixture(connection, bus, enableCountries: true)
                    {
                        ExpectedCountry = command, Pages = [firstPage, new([rejected])]
                    };
                    var failed = await broken.ProcessMessage(body);
                    check(failed.Preserved(retryable) && (retryable
                            ? failed.Failure is IncompleteIntakeException && broken.RequestedPages.SequenceEqual([1, 2, 2, 2])
                            : failed.Failure is ArgumentException && broken.RequestedPages.SequenceEqual([1, 2])),
                        $"invalid {field} on the last country page preserves failed work and bounds retries");
                    check(await Snapshot(db) == before && bus.Children.Count == 0,
                        $"invalid {field} on the last country page preserves the US parent and writes no venue, bracket or job");
                }
                using var repeated = new WorkflowFixture(connection, bus, enableCountries: true)
                {
                    ExpectedCountry = command, Pages = [firstPage, new([firstPage.Nodes[1]])]
                };
                var duplicate = await repeated.ProcessMessage(body);
                check(duplicate.Preserved(true) && duplicate.Failure is IncompleteIntakeException &&
                    await Snapshot(db) == before, "filtered online duplicates cannot conceal a missing venue on the last page");
            }

            using var worker = new WorkflowFixture(connection, bus, enableCountries: true)
            {
                ExpectedCountry = command, Pages = [firstPage, new([hybrid])]
            };
            var result = await worker.ProcessMessage(body);
            check(result.Failure is null && result.Receiver.Completed.SequenceEqual([result.Message])
                && result.Receiver.Abandoned.Count == 0 && result.Receiver.DeadLetters.Count == 0
                && worker.RequestedPages.SequenceEqual([1, 2]), $"{country} completes both pages exactly once");
            var parents = await db.QueryAsync<(int Id, bool Online, bool Venue, string City, string? State, string Name)>("""
                SELECT e.link_id, e.online_tournament,
                       e.has_offline_events AND e.country_code=@country AND e.region IS NULL
                       AND a.address=@street AND a.latitude IS NULL AND a.longitude IS NULL,
                       e.city, e.addr_state, e.event_name
                FROM events e LEFT JOIN addresses a ON a.id=e.address_id
                WHERE e.link_id BETWEEN @first AND @last ORDER BY e.link_id
                """, new { country, street, first, last = first + 39 });
            check(parents.SequenceEqual([(first, false, true, region.Name, null, name),
                (second, true, true, city, subdivision, "Synthetic catalog " + second)]),
                $"{country} preserves international text, clears stale US geography and skips online-only parents");
            (int Parent, int Child, int Game)[] expected =
                [(first, first + 1, 33945), (first, first + 2, 1900000001), (second, second + 1, 49783)];
            var children = await db.QueryAsync<(int Parent, int Child, int Game)>("""
                SELECT t.event_link, t.id, t.game_id FROM tournament_links t
                WHERE t.event_link BETWEEN @first AND @last OR t.id BETWEEN @first AND @last ORDER BY t.id
                """, new { first, last = first + 39 });
            check(children.SequenceEqual(expected) && bus.Children.Count == 0
                && await HasPendingWork(db, expected.Select(row => (row.Parent, row.Child)).ToArray()),
                $"{country} durably queues every real bracket, including the unlisted sibling, without inline sends");
            var editions = await db.QueryAsync<int>("""
                SELECT link_id FROM event_feed_editions WHERE link_id BETWEEN @first AND @last AND ends>starts ORDER BY link_id
                """, new { first, last = first + 39 });
            check(editions.SequenceEqual([first, second]), $"{country} exposes both dated editions to Junes");
            if (!hasProjection) continue; // Older local fixture bundles predate optional Backend migration 008.
            var projected = await db.QueryAsync<(int Parent, int Child, int Game)>("""
                SELECT tournament_id::int, bracket_id::int, game_id
                FROM public.junes_bracket_catalog_v1(ARRAY[@first,@second]::bigint[])
                WHERE venue_country=@country AND venue_state IS NULL AND online_region IS NULL AND is_online IS NULL
                    AND edition_id IS NOT NULL AND bracket_starts_at=@starts
                ORDER BY bracket_id
                """, new { first, second, country, starts = Start.AddHours(1) });
            check(projected.SequenceEqual(expected), $"{country} exposes exact Junes bracket identities, UTC starts and venue evidence only");
        }
        await CheckCountryMoves(connection, db, region, check);
    }

    private static async Task CheckCountryMoves(string connection, NpgsqlConnection db, Region region, Action<bool, string> check)
    {
        var intake = new EventIntakeService(connection);
        const int first = FirstId + 990;
        const string street = "990 Synthetic Venue Street";
        EventCatalogEntry Venue(int id, string code, string address)
        {
            var parent = Parent(id, region.Id, online: false);
            parent.CountryCode = code;
            parent.City = code == "US" ? null : "架空町";
            parent.AddrState = code == "US" ? null : "13";
            return new EventCatalogEntry(parent, new AddressData { Address = address }, true);
        }

        await intake.InsertEventCatalogData([Venue(first, "jp", street)]);
        var unknown = Venue(first, "JP", street);
        unknown.Event.CountryCode = null;
        await intake.InsertEventCatalogData([unknown]);
        check(await db.ExecuteScalarAsync<bool>("SELECT country_code='JP' AND region IS NULL FROM events WHERE link_id=@first",
            new { first }), "a missing country on refresh cannot restore a US region to a known JP venue");
        var before = await Snapshot(db);
        await Reject(() => intake.InsertEventCatalogData([Venue(first, "US", street)]));
        await Reject(() => intake.InsertEventCatalogData([Venue(first + 1, "KR", street.ToUpperInvariant())]));
        await Reject(() => intake.InsertEventCatalogData([
            Venue(first, "US", "992 New Test Street, GA"), Venue(first + 1, "KR", street)
        ]));
        check(await Snapshot(db) == before, "national moves and separate venues cannot reuse a conflicting address");
        await intake.InsertEventCatalogData([Venue(first, "US", "992 New Test Street, GA")]);
        check(await db.ExecuteScalarAsync<bool>("""
            SELECT region=@id AND city IS NULL AND addr_state IS NULL AND country_code='US'
            FROM events WHERE link_id=@first
            """, new { first, id = region.Id }), "returning US venue does not inherit a foreign city or subdivision");

        async Task<bool> TryConcurrentMove(string code)
        {
            try { await intake.InsertEventCatalogData([Venue(first + 2, code, "993 Concurrent Venue")]); return true; }
            catch (ArgumentException) { return false; }
        }
        var results = await Task.WhenAll(TryConcurrentMove("JP"), TryConcurrentMove("KR"));
        check(results.Count(saved => saved) == 1, "overlapping first writes serialize conflicting venue countries");

        foreach (var (id, country) in new[] { (first + 3, "JP"), (first + 5, "KR") })
        {
            var address = $"994 Synthetic Venue {country}";
            var original = Venue(id, "US", address);
            original.Event.CountryCode = null;
            var neighbor = Venue(id + 1, "US", address);
            neighbor.Event.CountryCode = null;
            await intake.InsertEventCatalogData([original, neighbor]);
            var addressId = await db.QuerySingleAsync<int>(
                "SELECT address_id FROM public.events WHERE link_id=@id AND country_code IS NULL", new { id });
            await intake.InsertEventCatalogData([Venue(id, country, address)]);
            check(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (
                    SELECT FROM public.events e JOIN public.events other USING (address_id)
                    WHERE e.link_id=@id AND e.address_id=@addressId AND e.country_code=@country AND e.region IS NULL
                      AND other.link_id=@id+1 AND other.country_code IS NULL)
                """, new { id, country, addressId }), $"{country} fills only the confirmed parent's missing country at a shared venue");
            var enriched = await Snapshot(db);
            await Reject(() => intake.InsertEventCatalogData([Venue(id + 1, "US", address)]));
            check(await Snapshot(db) == enriched, $"a confirmed {country} country still blocks conflicting venue reuse");
        }
    }

    private static EventData Parent(int id, string region, bool online) => new()
    {
        LinkID = id, EventName = "Synthetic catalog " + id, EventDescription = "Catalog regression",
        Region = region, City = "Savannah", AddrState = "GA", CountryCode = "US", AddressID = null,
        StartTime = Start, EndTime = Start.AddHours(4), ClosingRegistration = Start.AddHours(-1),
        IsRegistrationOpen = false, IsOnline = online, HasOfflineEvents = !online,
        UrlSlug = "tournament/catalog-regression-" + id, LastUpdate = Start
    };

    private static async Task CheckPageRecovery(string connection, NpgsqlConnection db, string city, Action<bool, string> check)
    {
        const int first = FirstId + 150;
        const string venue = "150 Test Street, Savannah, GA";
        var partial = Node(first + 2, first + 3, venue, city);
        partial["events"] = null;
        var second = new GraphQlPage([Node(first + 2, first + 3, venue, city)]);
        using var worker = new WorkflowFixture(connection, new RecordingBus())
        {
            Pages = [new([Node(first, first + 1, venue, city)]), second],
            PageResponse = (page, index, attempt) => (index, attempt) switch
            {
                (2, 1) => page with { Status = HttpStatusCode.TooManyRequests, RetryAfter = 1 },
                (2, 2) => new GraphQlPage([partial]),
                _ => page
            }
        };
        var result = await worker.ProcessLocationMessage();
        check(result.Failure is null && worker.RequestedPages.SequenceEqual([1, 2, 2, 2]) &&
            result.Receiver.Completed.SequenceEqual([result.Message]) && result.Receiver.DeadLetters.Count == 0,
            "recovering from rate limiting then missing children reuses earlier pages and completes once");
        check(await HasPendingWork(db, (first, first + 1), (first + 2, first + 3)),
            "both pages commit their player jobs once after successful recovery");

        var before = await Snapshot(db);
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden,
            HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable })
        {
            using var rejected = new WorkflowFixture(connection, new RecordingBus())
            {
                Pages = [second with { Status = status, RetryAfter = status == HttpStatusCode.TooManyRequests ? 300 : null }]
            };
            var failed = await rejected.ProcessLocationMessage();
            var attempts = status == HttpStatusCode.ServiceUnavailable ? 3 : 1;
            check(failed.Failure is GraphQLHttpRequestException error && error.StatusCode == status &&
                rejected.QueryCount == attempts && failed.Preserved(retryable: status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) &&
                await Snapshot(db) == before, $"HTTP {(int)status} retains its status, attempt limit and original work");
        }

        using var cancel = new CancellationTokenSource();
        using var cancelled = new WorkflowFixture(connection, new RecordingBus())
        {
            Pages = [second],
            PageResponse = (page, _, _) =>
            {
                cancel.Cancel();
                return page with { Status = HttpStatusCode.TooManyRequests, RetryAfter = 30 };
            }
        };
        var interrupted = await cancelled.ProcessLocationMessage(cancel.Token);
        check(interrupted.Failure is OperationCanceledException && cancelled.QueryCount == 1 &&
            interrupted.Receiver.Completed.Count == 0 && interrupted.Receiver.DeadLetters.Count == 0 &&
            interrupted.Receiver.Abandoned.Count == 0 && await Snapshot(db) == before,
            "shutdown interrupts retries without settling the message or writing a partial capture");
    }

    private static async Task CheckVenueConflicts(string connection, NpgsqlConnection db, string city, Action<bool, string> check)
    {
        const int first = FirstId + 130;
        const string street = "130 Test Street, Savannah, GA";
        const string existing = "134 Test Street, Savannah, GA";
        var known = new AddressData { Address = existing, Latitude = 31.5, Longitude = -81.0 };
        await new EventIntakeService(connection).InsertNewAddressData([known]);

        GraphQlPage Page(int offset, string address, double lat, double lng)
        {
            var node = Node(first + offset, first + offset + 1, address, city);
            node["lat"] = lat;
            node["lng"] = lng;
            return new([node]);
        }

        using var worker = new WorkflowFixture(connection, new RecordingBus())
        {
            Pages = [Page(0, street, 32, -81), Page(2, " 130 TEST \t Street, Savannah, GA ", 32.01, -81),
                Page(4, existing, 32, -81), Page(6, existing, 32, -81.2),
                Page(8, "138 Test Street, Savannah, GA", 0, -82)]
        };
        var result = await worker.ProcessLocationMessage();
        check(result.Failure is null && result.Receiver.Completed.SequenceEqual([result.Message]) && result.Receiver.DeadLetters.Count == 0,
            "multiple pages with disputed coordinates still complete once");
        check(await db.ExecuteScalarAsync<bool>("""
            SELECT count(*)=2 AND count(DISTINCT a.id)=1 AND bool_and(a.address=@street AND a.latitude IS NULL AND a.longitude IS NULL)
            FROM events e JOIN addresses a ON e.address_id=a.id WHERE e.link_id IN (@first,@first+2)
            """, new { first, street }), "a new normalized venue keeps its address without guessing either coordinate");
        check(await db.ExecuteScalarAsync<bool>("""
            SELECT count(*)=2 AND bool_and(a.id=@id AND a.latitude=31.5 AND a.longitude=-81)
            FROM events e JOIN addresses a ON e.address_id=a.id WHERE e.link_id IN (@first+4,@first+6)
            """, new { first, id = known.Id }), "a repeated venue retains existing coordinates on conflict");
        check(await db.ExecuteScalarAsync<bool>("""
            SELECT a.latitude=0 AND a.longitude=-82 FROM events e JOIN addresses a ON e.address_id=a.id WHERE e.link_id=@first+8
            """, new { first }), "a conflict cannot strip valid coordinates from an unrelated venue");
        check(await HasPendingWork(db, (first, first + 1), (first + 2, first + 3), (first + 4, first + 5),
            (first + 6, first + 7), (first + 8, first + 9)), "every child of a disputed venue retains its player job");
        var before = await Snapshot(db);
        worker.Pages = [Page(0, street, 32, -81), Page(2, street, 91, -81)];
        result = await worker.ProcessLocationMessage();
        check(result.Failure is ArgumentException && result.Receiver.Completed.Count == 0 && await Snapshot(db) == before,
            "out-of-range coordinates cannot be hidden by conflict resolution");
    }

    private static Dictionary<string, object?> Node(int parent, int child, string? venue, string? city, bool? online = false, bool? offline = true) => new()
    {
        ["id"] = parent, ["name"] = "Synthetic catalog " + parent, ["countryCode"] = "US", ["addrState"] = "GA",
        ["city"] = city, ["lat"] = null, ["lng"] = null, ["venueAddress"] = venue,
        ["startAt"] = new DateTimeOffset(Start).ToUnixTimeSeconds(), ["endAt"] = new DateTimeOffset(Start.AddHours(4)).ToUnixTimeSeconds(),
        ["registrationClosesAt"] = new DateTimeOffset(Start.AddHours(-1)).ToUnixTimeSeconds(), ["isRegistrationOpen"] = false,
        ["isOnline"] = online, ["hasOnlineEvents"] = online, ["hasOfflineEvents"] = offline, ["slug"] = "tournament/catalog-regression-" + parent,
        ["events"] = new[] { Child(parent, child) }
    };

    private static object Child(int parent, int child, string slug = "strive", int game = 33945) => new
    {
        id = child, slug = $"tournament/catalog-regression-{parent}/event/{slug}",
        startAt = new DateTimeOffset(Start.AddHours(1)).ToUnixTimeSeconds(), numEntrants = 16, videogame = new { id = game }
    };

    private static Task<string> Snapshot(NpgsqlConnection db) => db.ExecuteScalarAsync<string>("""
        SELECT jsonb_build_object(
            'events', (SELECT jsonb_agg(to_jsonb(e) ORDER BY id) FROM events e),
            'children', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM tournament_links t),
            'playerJobs', (SELECT jsonb_agg(to_jsonb(j) ORDER BY id) FROM public.player_intake_outbox j),
            'addresses', (SELECT jsonb_agg(to_jsonb(a) ORDER BY id) FROM addresses a))::text
        """)!;

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (ArgumentException) { return; }
        throw new Exception("Expected catalog validation to reject invalid input.");
    }

    private static async Task RejectDatabase(Func<Task> action)
    {
        try { await action(); }
        catch (PostgresException ex) when (ex.SqlState == "P0001") { return; }
        catch (ApplicationException ex) when (ex.InnerException is PostgresException { SqlState: "P0001" }) { return; }
        throw new Exception("Catalog intake did not report the injected database failure.");
    }

    private sealed class Region
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class ScheduleClock(DateTimeOffset at) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => at;
    }

    private sealed class RecordingBus : IAzureBusApiService
    {
        public List<int> Children { get; } = [];
        public List<string> OnlineMessages { get; } = [];
        public List<(IntakeEventsByLocationCommand Command, string Body)> LocationMessages { get; } = [];
        public List<(IntakeEventsByCountryCommand Command, string Body)> CountryMessages { get; } = [];
        public Task<bool> SendBatchAsync(string? queueName, string messages)
        {
            using var message = JsonDocument.Parse(messages);
            var command = message.RootElement.GetProperty("Command");
            if (queueName == "catalog-regression-player") Children.Add(command.GetProperty("TournamentLink").GetInt32());
            else if (queueName == "catalog-regression-event")
            {
                if (command.GetProperty("Topic").GetInt32() == (int)CommandRegistry.IntakeOnlineEvents)
                    OnlineMessages.Add(messages);
                else if (command.GetProperty("Topic").GetInt32() == (int)CommandRegistry.IntakeEventsByLocation)
                    LocationMessages.Add((command.Deserialize<IntakeEventsByLocationCommand>()!, messages));
                else if (command.GetProperty("Topic").GetInt32() == (int)CommandRegistry.IntakeEventsByCountry)
                {
                    if (command.EnumerateObject().Any(property => property.Name.Contains("game", StringComparison.OrdinalIgnoreCase)))
                        throw new Exception("Country game filters must be decided by the worker.");
                    CountryMessages.Add((command.Deserialize<IntakeEventsByCountryCommand>()!, messages));
                }
            }
            else throw new Exception("Unexpected catalog queue.");
            return Task.FromResult(true);
        }
    }

    private sealed record GraphQlPage(Dictionary<string, object?>[] Nodes, bool Errors = false, bool MissingData = false,
        bool MissingPageInfo = false, HttpStatusCode Status = HttpStatusCode.OK, int? ReportedPage = null, int? RetryAfter = null);
    private sealed record WorkerResult(ServiceBusReceivedMessage Message, SettlementReceiver Receiver, Exception? Failure)
    {
        public bool Preserved(bool retryable) => Receiver.Completed.Count == 0 && (retryable
            ? Receiver.Abandoned.SequenceEqual([Message]) && Receiver.DeadLetters.Count == 0
            : Receiver.Abandoned.Count == 0 && Receiver.DeadLetters.SequenceEqual([(Message, "IntakeFailed")]));
    }

    private sealed class SettlementReceiver : ServiceBusReceiver
    {
        public List<ServiceBusReceivedMessage> Completed { get; } = [];
        public List<ServiceBusReceivedMessage> Abandoned { get; } = [];
        public List<(ServiceBusReceivedMessage Message, string Reason)> DeadLetters { get; } = [];
        public override string EntityPath => "catalog-regression-event";
        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        { Completed.Add(message); return Task.CompletedTask; }
        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
        { DeadLetters.Add((message, deadLetterReason + deadLetterErrorDescription)); return Task.CompletedTask; }
        public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default)
        { Abandoned.Add(message); return Task.CompletedTask; }
        public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class WorkflowFixture : IDisposable, IOperationSink
    {
        private readonly IConfiguration _configuration;
        private readonly HttpClient _http;
        private readonly GraphQLHttpClient _graphql;
        private readonly EventOperations _operations;
        private readonly EventQueryService _query;
        public Dictionary<string, object?>[] Nodes { get; set; } = [];
        public GraphQlPage[]? Pages { get; set; }
        public Func<GraphQlPage, int, int, GraphQlPage>? PageResponse { get; init; }
        public IntakeOnlineEventsCommand? ExpectedOnline { get; init; }
        public IntakeEventsByLocationCommand? ExpectedLocation { get; init; }
        public IntakeEventsByCountryCommand? ExpectedCountry { get; init; }
        public bool FilterByCountry { get; init; }
        public (string? State, string? Country, bool ByGame) LocationFilter { get; private set; }
        public List<OperationStage> Rejections { get; } = [];
        public List<OperationStage> LocationsSaved { get; } = [];
        public bool GraphQlErrors { get; set; }
        public int QueryCount { get; private set; }
        public List<int> RequestedPages { get; } = [];

        public WorkflowFixture(string connection, RecordingBus bus, bool enableCountries = false)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GraphQLSettings:EventBearer"] = "synthetic-catalog-token",
                ["ServiceBusSettings:EventReceivedQueue"] = "catalog-regression-event",
                ["ServiceBusSettings:PlayerReceivedQueue"] = "catalog-regression-player"
            }).Build();
            if (enableCountries)
            {
                configuration["Dispatcher:CountryDiscovery:JP"] = "true";
                configuration["Dispatcher:CountryDiscovery:KR"] = "true";
                configuration["Dispatcher:CountryDiscovery:OCE"] = "true";
            }
            _configuration = configuration;
            _http = new HttpClient(new Transport(this));
            _graphql = new GraphQLHttpClient(new GraphQLHttpClientOptions
            {
                EndPoint = new Uri("https://catalog-intake.local.test/graphql"), EnableAutomaticPersistedQueries = _ => false
            }, new NewtonsoftJsonSerializer(), _http);
            var validator = new IntakeValidator();
            var throttler = new RequestThrottler(configuration);
            _query = new EventQueryService(connection, _graphql, validator, throttler, new CommonDatabaseService(connection));
            _operations = new EventOperations(connection, configuration, _graphql, _query, bus, validator, throttler, new EventIntakeService(connection));
        }

        public Task<int> ImportParent(int id) => _operations.IntakeTournamentIdData(new LinkTournamentByEventIdCommand { EventLinkId = id, Topic = default });
        public void Write(OperationPackage package)
        {
            Rejections.AddRange(package.Stages.Where(stage => stage.Title == "Catalog.PageRejected"));
            LocationsSaved.AddRange(package.Stages.Where(stage => stage.Title == "Catalog.LocationSaved"));
        }
        public EventQueryService Query => _query;
        public Task<AddressData> ReadAddress(int id) => _query.GetAddressById(id);
        public Task DispatchScheduled(TimeProvider clock) => new ScheduledIntakeService(_operations, _query, null!, null!, null!, clock, _configuration)
            .RunEventIntakeScheduler(CancellationToken.None);
        public Task<WorkerResult> ProcessLocationMessage(CancellationToken cancellationToken = default)
        {
            var command = new IntakeEventsByLocationCommand
            {
                PerPage = 1, StateCode = "GA", StartDate = (int)new DateTimeOffset(Start.AddDays(-1)).ToUnixTimeSeconds(),
                EndDate = (int)new DateTimeOffset(Start.AddDays(1)).ToUnixTimeSeconds(), Topic = CommandRegistry.IntakeEventsByLocation
            };
            return ProcessMessage(JsonSerializer.Serialize(new { MessagePriority = 0, Command = command }), cancellationToken);
        }
        public async Task<WorkerResult> ProcessMessage(string body, CancellationToken cancellationToken = default)
        {
            using var services = new ServiceCollection().AddSingleton<IEventOperations>(_operations)
                .AddScoped<IEventHandlerFactory, EventHandlerFactory>().BuildServiceProvider(validateScopes: true);
            await using var client = new MemoryBus();
            await using var receiver = new SettlementReceiver();
            using var worker = new EventReceivedWorker(NullLogger<EventReceivedWorker>.Instance, _configuration,
                client, services.GetRequiredService<IServiceScopeFactory>(), new OperationLogger(this, new OperationDataPolicy()));
            var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(body), messageId: "catalog-regression");
            // Reflection enters the production callback without starting a listener.
            // SDK args/settlement, command parsing, factory and workflow remain real.
            var handler = typeof(EventReceivedWorker).GetMethod("MessageHandler", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Event worker callback was not found.");
            Exception? failure = null;
            try { await (Task)handler.Invoke(worker, [new ProcessMessageEventArgs(message, receiver, cancellationToken)])!; }
            catch (Exception ex) { failure = ex; }
            return new WorkerResult(message, receiver, failure);
        }
        public Task ImportLocation() => ImportLocation("GA");
        public Task ImportLocation(string state) =>
            _operations.IntakeTournamentData(new IntakeEventsByLocationCommand
            {
                PerPage = 10, StateCode = state, StartDate = (int)new DateTimeOffset(Start.AddDays(-1)).ToUnixTimeSeconds(),
                EndDate = (int)new DateTimeOffset(Start.AddDays(1)).ToUnixTimeSeconds(), Topic = CommandRegistry.IntakeEventsByLocation
            });
        public Task ImportGame(string state) =>
            _operations.IntakeEventsByGameId(new IntakeEventsByGameIdCommand
            {
                Page = 10, StateCode = state, StartDate = (int)new DateTimeOffset(Start.AddDays(-1)).ToUnixTimeSeconds(),
                EndDate = (int)new DateTimeOffset(Start.AddDays(1)).ToUnixTimeSeconds(), GameIDs = [33945], Topic = CommandRegistry.IntakeEventsByGames
            });
        public void Dispose() { _graphql.Dispose(); _http.Dispose(); }

        private sealed class Transport(WorkflowFixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://catalog-intake.local.test/graphql")
                    throw new Exception("Unexpected catalog dependency request.");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var query = body.RootElement.GetProperty("query").GetString()!;
                if (!query.Contains("tournaments(", StringComparison.Ordinal) || !query.Contains("hasOfflineEvents", StringComparison.Ordinal))
                    throw new Exception("Catalog query must request the attendance evidence used for venue validation.");
                fixture.QueryCount++;
                var variables = body.RootElement.GetProperty("variables");
                var compact = string.Concat(query.Where(c => !char.IsWhiteSpace(c)));
                if (fixture.ExpectedCountry is { } scope)
                {
                    int[] games = [114292, 73221, 48548, 33945, 107706, 43868, 49783, 18];
                    if (!compact.Contains("countryCode:$countryCode") || !compact.Contains("videogameIds:$videogameIds")
                        || compact.Contains("addrState:") || variables.TryGetProperty("state", out _)
                        || !compact.Contains("addrState") || !compact.Contains("venueAddress")
                        || !compact.Contains("page:$pagenum") || !compact.Contains("perPage:$perPage")
                        || !compact.Contains("afterDate:$yearStart") || !compact.Contains("beforeDate:$yearEnd")
                        || variables.GetProperty("countryCode").GetString() != scope.CountryCode
                        || variables.GetProperty("yearStart").GetInt32() != scope.StartDate
                        || variables.GetProperty("yearEnd").GetInt32() != scope.EndDate
                        || variables.GetProperty("perPage").GetInt32() != scope.PerPage
                        || !variables.GetProperty("videogameIds").EnumerateArray().Select(id => id.GetInt32()).Order().SequenceEqual(games.Order()))
                        throw new Exception("Country discovery must page by country, date and the eight TV games without a state filter.");
                }
                else if (variables.TryGetProperty("state", out var state))
                {
                    var country = variables.TryGetProperty("countryCode", out var code) ? code.GetString() : null;
                    if (!compact.Contains("addrState:$state") || (country != null &&
                        (!compact.Contains("$countryCode:String") || !compact.Contains("countryCode:$countryCode"))))
                        throw new Exception("Location filters must use the supplied state and country variables.");
                    fixture.LocationFilter = (state.GetString(), country, compact.Contains("videogameIds:$videogameIds")
                        && variables.GetProperty("videogameIds").EnumerateArray().Select(id => id.GetInt32()).SequenceEqual([33945]));
                }
                else if (compact.Contains("countryCode:") || compact.Contains("addrState:") || variables.TryGetProperty("countryCode", out _))
                    throw new Exception("Online and direct parent searches must remain worldwide.");
                if (fixture.ExpectedOnline is { } expected)
                {
                    if (!compact.Contains("page:$pagenum") || !compact.Contains("hasOnlineEvents:true")
                        || !compact.Contains("videogameIds:$videogameIds") || compact.Contains("addrState:")
                        || !compact.Contains("afterDate:$yearStart") || !compact.Contains("beforeDate:$yearEnd")
                        || variables.GetProperty("yearStart").GetInt32() != expected.StartDate
                        || variables.GetProperty("yearEnd").GetInt32() != expected.EndDate
                        || variables.GetProperty("perPage").GetInt32() != expected.PerPage
                        || !variables.GetProperty("videogameIds").EnumerateArray().Select(id => id.GetInt32()).SequenceEqual(expected.GameIDs))
                        throw new Exception("Online intake must page by game and date without a state filter.");
                }
                if (fixture.ExpectedLocation is { } location)
                {
                    if (fixture.LocationFilter.Country != "US" || !compact.Contains("page:$pagenum") || compact.Contains("videogameIds:")
                        || !compact.Contains("afterDate:$yearStart") || !compact.Contains("beforeDate:$yearEnd")
                        || variables.GetProperty("perPage").GetInt32() != location.PerPage
                        || variables.GetProperty("yearStart").GetInt32() != location.StartDate
                        || variables.GetProperty("yearEnd").GetInt32() != location.EndDate
                        || variables.GetProperty("state").GetString() != location.StateCode)
                        throw new Exception("Location intake must retain the shared date range and state without a game filter.");
                }
                var pageNumber = variables.TryGetProperty("pagenum", out var pageValue) ? pageValue.GetInt32() : 1;
                fixture.RequestedPages.Add(pageNumber);
                if (fixture.Pages is { } pages && (pageNumber < 1 || pageNumber > pages.Length))
                    throw new Exception("Unexpected catalog page request.");
                var page = fixture.Pages?[pageNumber - 1];
                if (page != null && fixture.PageResponse != null)
                    page = fixture.PageResponse(page, pageNumber, fixture.RequestedPages.Count(p => p == pageNumber));
                if (page is { Status: not HttpStatusCode.OK })
                {
                    var error = new HttpResponseMessage(page.Status) { Content = new StringContent("Synthetic location error", Encoding.UTF8, "text/plain") };
                    if (page.RetryAfter is int seconds) error.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
                    return error;
                }
                var nodes = page?.Nodes ?? fixture.Nodes;
                if (fixture.FilterByCountry && fixture.LocationFilter.Country is { } countryFilter)
                    nodes = nodes.Where(node => Equals(node["countryCode"], countryFilter)).ToArray();
                var total = fixture.Pages?.Sum(item => item.Nodes.Length) ?? nodes.Length;
                var perPage = variables.TryGetProperty("perPage", out var sizeValue) ? sizeValue.GetInt32() : 10;
                var response = new { data = page?.MissingData == true ? null : new { tournaments = new { nodes,
                    pageInfo = page?.MissingPageInfo == true ? null : new { total,
                        totalPages = total == 0 ? 0 : fixture.Pages?.Length ?? 1, page = page?.ReportedPage ?? pageNumber, perPage } } },
                    errors = (page?.Errors ?? fixture.GraphQlErrors) ? new[] { new { message = "Synthetic partial catalog response" } } : null };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
