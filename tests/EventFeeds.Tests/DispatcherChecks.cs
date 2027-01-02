using GraphQL;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Sengoku.Observability;
using SengokuDispatcher.Library.DiscordServices;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuDispatcher.API;
using SengokuDispatcher.Library.Configurations;
using SengokuDispatcher.Library.Handlers;
using SengokuDispatcher.Library.Models.Messaging;
using SengokuDispatcher.Library.Services.Common;
using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuDispatcher.Library.Services.Feeds;
using SengokuDispatcher.Library.Services.Players;
using SengokuDispatcher.Library.Services.Scheduling;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Events;
using SengokuProvider.Library.Services.Legends;
using SengokuProvider.Library.Services.Players;
using Newtonsoft.Json;

static class DispatcherChecks
{
    public static async Task Run()
    {
        await CheckConfigurationBinding();
        await CheckStartggBudget();
        CheckSharedSchedulerConfiguration();
        await CheckPlayerCapture();
        await CheckScheduledTeamHold();
        await CheckScheduledDiscovery();
        await CheckBracketPriorities();
        foreach (bool enabled in new[] { false, true })
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration["ConnectionStrings:AlexandriaConnectionString"] = "Host=localhost;Database=unused;Username=unused";
            builder.Configuration["GraphQLSettings:Endpoint"] = "https://example.test/graphql";
            builder.Configuration["GraphQLSettings:Bearer:0"] = "configured-test-token";
            builder.Configuration["Dispatcher:ServiceBusEnabled"] = enabled.ToString();
            builder.Configuration["Dispatcher:DiscordEnabled"] = "false";
            builder.Configuration["Dispatcher:SchedulingEnabled"] = "false";
            builder.Configuration["EventFeeds:DeliveryEnabled"] = "false";
            builder.Configuration["ServiceBusSettings:AzureWebJobsServiceBus"] =
                "Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dGVzdA==";
            foreach (string queue in new[] { "EventReceivedQueue", "PlayerReceivedQueue", "LegendReceivedQueue" })
                builder.Configuration["ServiceBusSettings:" + queue] = queue.ToLowerInvariant();
            builder.AddAccountAuthentication(builder.Configuration["ConnectionStrings:AlexandriaConnectionString"]!);
            builder.AddDispatcher();
            builder.AddEventFeeds();
            builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            await using var provider = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            await using var scope = provider.CreateAsyncScope();
            var services = scope.ServiceProvider;
            Check(services.GetRequiredService<GraphQLHttpClient>()
                .HttpClient.DefaultRequestHeaders.Authorization?.Parameter == "configured-test-token",
                "GraphQL client uses the configured bearer array");
            _ = services.GetRequiredService<IEventFeedStore>();
            _ = services.GetRequiredService<IDiscordWebhookConnection>();
            _ = services.GetRequiredService<IPlayerOperations>();
            await using var second = provider.CreateAsyncScope();
            Check(ReferenceEquals(services.GetRequiredService<RequestThrottler>(), second.ServiceProvider.GetRequiredService<RequestThrottler>())
                && !ReferenceEquals(services.GetRequiredService<GraphQLHttpClient>(), second.ServiceProvider.GetRequiredService<GraphQLHttpClient>()),
                "GraphQL scopes share one request budget and own separate clients");
            if (enabled)
            {
                // Resolve without starting: no broker connections or external messages.
                _ = services.GetRequiredService<EventReceivedWorker>();
                _ = services.GetRequiredService<LegendReceivedWorker>();
                _ = services.GetRequiredService<BracketOutboxWorker>();
                _ = services.GetRequiredService<PlayerIntakeOutboxWorker>();
                _ = services.GetRequiredService<PlayerReceivedWorker>();
            }
            else
            {
                Check(services.GetRequiredService<IAzureBusApiService>() is DisabledBusApiService, "disabled publisher");
                Check(services.GetService<PlayerIntakeOutboxWorker>() is null, "disabled Service Bus has no player publisher");
            }
        }

        var command = new PlayerReceivedData
        {
            Command = new ResumeBracketProcessingCommand { OperationId = Guid.NewGuid() },
            MessagePriority = MessagePriority.SystemIntake
        };
        var roundTrip = JsonConvert.DeserializeObject<PlayerReceivedData>(JsonConvert.SerializeObject(command),
            new JsonSerializerSettings { Converters = [new CommandSerializer()] });
        Check(roundTrip?.Command is ResumeBracketProcessingCommand resume && resume.OperationId == ((ResumeBracketProcessingCommand)command.Command).OperationId,
            "shared command serializer preserves message contract");
        DateTime midnight = new(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc);
        Check(IntakeScheduleRunner.NextRun(midnight, 0, 6, 12, 18) == midnight.AddHours(6), "six-hour schedule");
        Check(IntakeScheduleRunner.NextRun(midnight.AddHours(14), 1, 13) == midnight.AddDays(1).AddHours(1), "next-day schedule");

        var collection = new ServiceCollection();
        collection.AddScoped<FailingWorker>();
        await using var owner = collection.BuildServiceProvider();
        await using var driver = new HostedServiceDriver<FailingWorker>(owner.GetRequiredService<IServiceScopeFactory>());
        try
        {
            await driver.StartAsync(default);
            await driver.ExecuteTask!;
            throw new Exception("Worker failure was swallowed.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "expected worker failure") { }
        await CheckWorkerLifecycle();
        Console.WriteLine("PASS Dispatcher dependency scopes, optional integrations, shared serialization, UTC schedules, worker startup/shutdown, cancellation, scope disposal and failure propagation");
    }

    private static GraphQLHttpClient TestClient(HttpClient http) => new(
        new GraphQLHttpClientOptions { EndPoint = new Uri("https://example.test/graphql"), EnableAutomaticPersistedQueries = _ => false },
        new NewtonsoftJsonSerializer(), http);

    private static async Task CheckPlayerCapture()
    {
        var at = DateTime.UtcNow;
        var calls = new List<string>();
        var entrant = new CommonEntrantNode
        {
            Id = 13, Standing = new() { Id = 14, Placement = 2 },
            Participants = [new() { Player = new() { Id = 12, GamerTag = "Example" }, User = null! }]
        };
        var team = new CommonEntrantNode { Id = 15, Participants = [new(), new()] };
        var bracket = new CommonEventNode { Id = 11, EventLink = new() { Id = 10 }, NumEntrants = 2,
            Entrants = new() { Nodes = [entrant, team] } };
        var reader = BoundaryServiceProxy.For<IPlayerQueryService>((method, args) =>
        {
            calls.Add("download");
            if (method?.Name == nameof(IPlayerQueryService.QueryStartggPreviousEventData))
                return Task.FromResult(new PastEventPlayerData { PlayerQuery = new() { Id = 12,
                    User = new() { Events = new() { Nodes = [bracket] } } } });
            Check((int)args![0]! == bracket.Id, "download uses the requested bracket");
            return Task.FromResult(new PlayerGraphQLResult { TournamentLink = bracket });
        });
        var writer = BoundaryServiceProxy.For<IPlayerIntakeService>((method, args) =>
        {
            if (method?.Name == nameof(IPlayerIntakeService.GetCaptureTimeAsync))
            {
                calls.Add("clock");
                return Task.FromResult(at);
            }
            calls.Add("save");
            Check(method?.Name == nameof(IPlayerIntakeService.SaveCaptureAsync), "no partial player or standing writes");
            var player = ((List<PlayerData>)args![0]!).Single();
            var row = ((List<PlayerStandingResult>)args[1]!).Single();
            Check(player.Id == 0 && player.PlayerLinkID == 12 && player.UserLink == 0 && row.TournamentLinks.PlayerId == 12 &&
                player.LastUpdate == at && row.LastUpdated == at, "one database-clock observation and one external identity");
            return Task.FromResult(1);
        });
        var workflow = new PlayerOperations("", null!, null!, reader, null!, null!, null!, writer, null!);
        foreach (bool historical in new[] { false, true })
        {
            calls.Clear();
            try
            {
                if (historical) await workflow.OnboardPreviousTournamentData(new() { PlayerId = 12, GamerTag = "Example" });
                else await workflow.IntakePlayerData(bracket.Id);
                throw new Exception("Team bracket accepted");
            }
            catch (UnsupportedTeamIntakeException) { }
            Check(calls.SequenceEqual(["clock","download"]), "a team after valid singles must hold the entire capture");
        }
        calls.Clear();
        bracket.Entrants.Nodes = [entrant];
        Check(await workflow.IntakePlayerData(bracket.Id) == 1 && calls.SequenceEqual(["clock","download","save"]),
            "valid singles persist in one atomic capture");
        calls.Clear();
        entrant.Participants[0].Player.Id = 33;
        try
        {
            await workflow.OnboardPreviousTournamentData(new() { PlayerId = 12, GamerTag = "Example" });
            throw new Exception("A matching name was mistaken for a matching player ID");
        }
        catch (IncompleteIntakeException) { }
        Check(calls.SequenceEqual(["clock","download"]), "ambiguous historical player ownership cannot write standings");
        Console.WriteLine("PASS team review holds, identity mapping and capture clock ordering");
    }

    private static async Task CheckScheduledTeamHold()
    {
        var leagues = BoundaryServiceProxy.For<ILegendQueryService>((_, _) =>
            Task.FromResult(new List<LeagueByOrgResults>
            {
                new() { LeagueId = 1, LeagueName = "Test", OrgId = 1, StartDate = null,
                    EndDate = null, LastUpdate = null, IsActive = true }
            }));
        var events = BoundaryServiceProxy.For<IEventQueryService>((_, _) =>
            Task.FromResult(new List<TournamentData>
            {
                new() { Id = 11, EventId = 10, UrlSlug = "team", LastUpdated = DateTime.UtcNow },
                new() { Id = 12, EventId = 10, UrlSlug = "singles", LastUpdated = DateTime.UtcNow }
            }));
        var processed = new List<int>();
        var players = BoundaryServiceProxy.For<IPlayerOperations>((_, args) =>
        {
            Check(RequestThrottler.CurrentPriority == RequestPriority.Background, "historical standings run in the background");
            var id = (int)args![0]!;
            processed.Add(id);
            return id == 11 ? Task.FromException<int>(new UnsupportedTeamIntakeException()) : Task.FromResult(1);
        });
        var schedule = new ScheduledIntakeService(null!, events, leagues, null!, players);
        try
        {
            await schedule.RunTournamentUpdate(CancellationToken.None);
            throw new Exception("A schedule with held brackets reported success");
        }
        catch (UnsupportedTeamIntakeException) { }
        Check(processed.SequenceEqual([11, 12]), "a held team bracket cannot starve later singles refreshes");
        Check(RequestThrottler.CurrentPriority == RequestPriority.High, "a failed schedule restores interactive priority");
        Console.WriteLine("PASS scheduled team hold preserves unrelated singles work and reports an incomplete run");
    }

    private static async Task CheckScheduledDiscovery()
    {
        var clock = new StartggClock(new DateTimeOffset(2026, 12, 31, 23, 59, 55, TimeSpan.Zero));
        var online = new List<IntakeOnlineEventsCommand>();
        var states = new List<IntakeEventsByLocationCommand>();
        var countries = new List<IntakeEventsByCountryCommand>();
        var rejectJapan = false;
        var events = BoundaryServiceProxy.For<IEventOperations>((_, args) =>
        {
            Check(RequestThrottler.CurrentPriority == RequestPriority.Normal, "scheduled discovery uses normal priority");
            switch (args![0])
            {
                case IntakeOnlineEventsCommand search: online.Add(search); break;
                case IntakeEventsByLocationCommand location: states.Add(location); break;
                case IntakeEventsByCountryCommand country:
                    countries.Add(country);
                    if (rejectJapan && country.CountryCode == "JP") return Task.FromResult(false);
                    break;
            }
            // Simulate the first queue send crossing midnight and the year boundary.
            clock.Advance(TimeSpan.FromSeconds(10));
            return Task.FromResult(true);
        });
        var scheduler = new ScheduledIntakeService(events, null!, null!, null!, null!, clock);
        await scheduler.RunEventIntakeScheduler(CancellationToken.None);

        var start = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var end = new DateTimeOffset(2027, 1, 14, 23, 59, 55, TimeSpan.Zero).ToUnixTimeSeconds();
        var command = online.Single();
        Check(command.StartDate == start && command.EndDate == end,
            "online discovery keeps the prior two UTC dates and the next full 14 days");
        Check(states.Count == 50 && states.Select(s => s.StateCode).Distinct().Count() == 50 &&
            states.All(s => s.Validate() && s.StartDate == start && s.EndDate == end),
            "all state searches use the same UTC bounds even across midnight");
        int[] junesGames = [43868, 49783, 33945, 73221, 107706, 18, 114292, 48548];
        Check(command.Validate() && junesGames.All(game => command.GameIDs.Count(id => id == game) == 1),
            "each of the eight Junes channels is explicitly included in online discovery exactly once");
        Check(countries.Count == 0, "country searches require explicit opt-in");
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Dispatcher:CountryDiscovery:JP"] = "true";
        config["Dispatcher:CountryDiscovery:KR"] = "invalid";
        config["Dispatcher:CountryDiscovery:US"] = "true";
        // Production registers the scheduler by type. The clock is optional, but
        // the dispatcher configuration must still reach the selected constructor.
        await using var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(events)
            .AddSingleton(BoundaryServiceProxy.For<IEventQueryService>((_, _) => throw new Exception("Unexpected event query")))
            .AddSingleton(BoundaryServiceProxy.For<ILegendQueryService>((_, _) => throw new Exception("Unexpected league query")))
            .AddSingleton(BoundaryServiceProxy.For<ILegendIntakeService>((_, _) => throw new Exception("Unexpected league intake")))
            .AddSingleton(BoundaryServiceProxy.For<IPlayerOperations>((_, _) => throw new Exception("Unexpected player intake")))
            .AddScoped<ScheduledIntakeService>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        scheduler = scope.ServiceProvider.GetRequiredService<ScheduledIntakeService>();
        await scheduler.RunEventIntakeScheduler(default);
        Check(countries.Single() is { CountryCode: "JP", PerPage: 10 } japan && japan.Validate() &&
            japan.StartDate == online.Last().StartDate && japan.EndDate == online.Last().EndDate &&
            EventRequestConstants.VenueGameIds.Order().SequenceEqual(junesGames.Order()) &&
            online.Last().GameIDs.SequenceEqual(command.GameIDs) && states.Count == 100,
            "per-country opt-in keeps the worldwide and fifty-state searches intact");
        countries.Clear();
        config["Dispatcher:CountryDiscovery:KR"] = "true";
        rejectJapan = true;
        var dispatchFailed = false;
        try { await scheduler.RunEventIntakeScheduler(default); }
        catch (InvalidOperationException) { dispatchFailed = true; }
        Check(dispatchFailed && countries.Select(c => c.CountryCode).SequenceEqual(["JP", "KR"]),
            "failed JP dispatch is visible and does not suppress KR");
        Console.WriteLine("PASS rolling 14-day UTC discovery across midnight, all 50 states and eight Junes games");
    }

    private static async Task CheckBracketPriorities()
    {
        var lease = new BracketRefreshLease(Guid.NewGuid(), Guid.NewGuid(), "tournament/test/event/singles", 10);
        var priorities = new List<RequestPriority>();
        var store = BoundaryServiceProxy.For<IBracketRunnerStore>((method, _) => method!.Name switch
        {
            nameof(IBracketRunnerStore.ClaimDue) => Task.FromResult<BracketRefreshLease?>(lease),
            nameof(IBracketRunnerStore.Request) => Task.FromResult(new BracketRefreshClaim { Lease = lease }),
            nameof(IBracketRunnerStore.Read) => Task.FromResult<BracketWatchResult?>(new() { WatchId = lease.WatchId }),
            nameof(IBracketRunnerStore.Fail) => Task.CompletedTask,
            _ => throw new InvalidOperationException("Unexpected bracket store call")
        });
        var query = BoundaryServiceProxy.For<IPlayerQueryService>((method, _) =>
        {
            Check(method!.Name == nameof(IPlayerQueryService.QueryBracketEvent), "expected the first bracket download");
            priorities.Add(RequestThrottler.CurrentPriority);
            throw new IncompleteIntakeException("Synthetic download failure");
        });
        var runner = new BracketRunnerService(query, store, new BracketRunnerOptions(), NullLogger<BracketRunnerService>.Instance);
        await runner.RefreshNext(default);
        await runner.Refresh(new BracketSnapshotRequest { EventSlug = lease.EventSlug, StartggPlayerId = lease.StartggPlayerId }, default);
        Check(priorities.SequenceEqual([RequestPriority.Background, RequestPriority.High]),
            "automatic and manual refreshes of one watch use separate priorities even after a failed capture");
    }

    private static async Task CheckStartggBudget()
    {
        var clock = new StartggClock();
        var config = JsonBuilder(Setting("GraphQLSettings", "Bearer", "[\"first-bearer\",\"backup-bearer\"]")).Configuration;
        var budget = new RequestThrottler(config, clock);
        using var handler = new StartggTransport();
        using var http = new HttpClient(handler);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "default-bearer");
        using var client = TestClient(http);
        var events = budget.CreateSession(client, "event-bearer");
        var players = budget.CreateSession(client, "player-bearer");
        var request = new GraphQLRequest("query Synthetic { ok }");

        await Task.WhenAll(Enumerable.Range(0, 80).Select(i =>
            (i % 2 == 0 ? events : players).SendQueryAsync<object>(request)));
        Check(http.DefaultRequestHeaders.Authorization.Parameter == "default-bearer"
            && handler.Authorizations.Count(token => token == "event-bearer") == 40
            && handler.Authorizations.Count(token => token == "player-bearer") == 40,
            "Concurrent queries attach their own bearer and preserve client defaults");

        async Task Blocked(RequestThrottler.Session session)
        {
            var count = handler.Authorizations.Count;
            using var stop = new CancellationTokenSource();
            var pending = session.SendQueryAsync<object>(request, stop.Token);
            Check(!pending.IsCompleted, "The shared request gate must block before sending");
            stop.Cancel();
            try { await pending; throw new Exception("Start.gg budget ignored cancellation."); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(handler.Authorizations.Count == count, "A canceled wait does not send an HTTP request");
        }

        // Newly resolved sessions must observe the same rolling window. Cancellation cannot strand a permit.
        await Blocked(budget.CreateSession(client));
        clock.Advance(TimeSpan.FromMinutes(1));
        handler.RetryAfter = TimeSpan.FromSeconds(12);
        try { await events.SendQueryAsync<object>(request); throw new Exception("Rate limit was swallowed."); }
        catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { }
        handler.RetryAfter = null;
        clock.Advance(TimeSpan.FromSeconds(11));
        await Blocked(players);
        clock.Advance(TimeSpan.FromSeconds(1));
        await players.SendQueryAsync<object>(request);
        Check(handler.Authorizations.Count == 82, "Retry-After is shared across callbacks without implicit retries");

        handler.RetryAfter = TimeSpan.FromMinutes(5);
        try { await players.SendQueryAsync<object>(request); throw new Exception("Long Retry-After was swallowed."); }
        catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { }
        try { await events.SendQueryAsync<object>(request); throw new Exception("Accepted a request during an excessive pause."); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { }
        Check(handler.Authorizations.Count == 83, "Long Retry-After rejects new work without sending or an unbounded hold");

        handler.RetryAfter = null;
        foreach (var value in new[] { "1", "\"2\"", "80" })
        {
            var builder = JsonBuilder(Setting("GraphQLSettings", "RequestsPerMinute", value));
            builder.AddDispatcher(backgroundHost: false);
            await using var provider = builder.Services.BuildServiceProvider();
            var limited = provider.GetServices<RequestThrottler>().Single();
            var start = handler.Authorizations.Count;
            var limit = int.Parse(value.Trim('"'));
            for (var index = 0; index < limit; index++)
                await limited.CreateSession(client).SendQueryAsync<object>(request);
            await Blocked(limited.CreateSession(client));
            Check(handler.Authorizations.Count == start + limit, "Only the configured number of requests were admitted");
        }
        foreach (var value in new[] { "null", "\"\"", "[]", "{}", "false", "0", "-1", "81", "1.25", "\"oops\"" })
        {
            var builder = JsonBuilder(Setting("GraphQLSettings", "RequestsPerMinute", value));
            try { builder.AddDispatcher(); throw new Exception("Accepted an invalid host rate budget."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("GraphQLSettings:RequestsPerMinute")) { }
        }
        Console.WriteLine("PASS host-wide Start.gg budget, request authentication, cross-session cooldown and cancellation");
    }

    private static void CheckSharedSchedulerConfiguration()
    {
        foreach (var value in new[]
        {
            """{"Enabled":false}""", """{"Enabled":true}""",
            """{"Enabled":true,"High":45,"Normal":35,"Background":20}"""
        })
        {
            var config = JsonBuilder(Setting("GraphQLSettings", "SharedScheduler", value)).Configuration;
            using var scheduler = new RequestThrottler(config);
        }
        foreach (var value in new[]
        {
            "null", "true", "{}", """{"Enabled":"maybe"}""", """{"Enabled":true,"Hgh":40}""",
            """{"Enabled":true,"High":0,"Normal":75}""", """{"Enabled":true,"High":39}""",
            """{"Enabled":true,"Background":25.5}""", """{"Enabled":true,"Normal":null}"""
        })
        {
            var config = JsonBuilder(Setting("GraphQLSettings", "SharedScheduler", value)).Configuration;
            try { using var bad = new RequestThrottler(config); throw new Exception("Accepted invalid scheduler configuration."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("SharedScheduler")) { }
        }
        var missing = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["GraphQLSettings:SharedScheduler:Enabled"] = "true" }).Build();
        try { using var bad = new RequestThrottler(missing); throw new Exception("Shared scheduler without PostgreSQL."); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Alexandria")) { }
        try { using var bad = RequestThrottler.UsePriority((RequestPriority)3); throw new Exception("Invalid priority."); }
        catch (ArgumentOutOfRangeException) { }
        Check(RequestThrottler.CurrentPriority == RequestPriority.High, "The interactive default was preserved.");
        Console.WriteLine("PASS shared scheduler configuration, weight totals and priority validation");
    }

    private sealed class StartggClock(DateTimeOffset? start = null) : TimeProvider
    {
        private long _timestamp;
        public override DateTimeOffset GetUtcNow() => (start ?? DateTimeOffset.UnixEpoch).AddTicks(_timestamp);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }

    private sealed class StartggTransport : HttpMessageHandler
    {
        public ConcurrentQueue<string?> Authorizations { get; } = new();
        public TimeSpan? RetryAfter { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            Authorizations.Enqueue(request.Headers.Authorization?.Parameter);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Check(!body.Contains("-bearer"), "Bearer tokens must not enter GraphQL bodies");
            var response = new HttpResponseMessage(RetryAfter == null ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests)
                { Content = new StringContent("{\"data\":{\"ok\":true}}", Encoding.UTF8, "application/json") };
            if (RetryAfter.HasValue) response.Headers.RetryAfter = new(RetryAfter.Value);
            return response;
        }
    }

    private static async Task CheckConfigurationBinding()
    {
        string[] previousTokens;
        lock (BearerConstants.TokenQueue) previousTokens = BearerConstants.TokenQueue.ToArray();
        try
        {
            var cases = new (string Name, string? Value, string[] Tokens)[] {
                ("missing", null, []),
                ("null", "null", []),
                ("empty array", "[]", []),
                ("empty string", "\"\"", []),
                ("whitespace", "\"   \"", []),
                ("invalid array entries", "[null,\"\",\"  \",{}]", []),
                ("valid array", "[\"token-a\",\"token-b\",\"token-a\"]", ["token-a", "token-b"]),
                ("mixed array", "[null,\"\",\"  \",\"token-a\",null,\"token-b\",\"token-a\"]", ["token-a", "token-b"]),
                ("legacy scalar", "\"legacy-token\"", ["legacy-token"])
            };
            foreach (var test in cases)
            {
                var builder = JsonBuilder(Setting("GraphQLSettings", "Bearer", test.Value));
                lock (BearerConstants.TokenQueue)
                {
                    BearerConstants.TokenQueue.Clear();
                    BearerConstants.TokenQueue.Enqueue("stale-token");
                }
                var throttle = new RequestThrottler(builder.Configuration);
                lock (BearerConstants.TokenQueue)
                    Check(BearerConstants.TokenQueue.SequenceEqual(["stale-token"]), test.Name + " does not mutate another host's legacy pool");

                using var handler = new StartggTransport();
                using var http = new HttpClient(handler);
                using var client = TestClient(http);
                await throttle.CreateSession(client).SendQueryAsync<object>(new GraphQLRequest("query Synthetic { ok }"));
                Check(handler.Authorizations.Single() == test.Tokens.FirstOrDefault(), test.Name + " only selects a token from this host");

                builder.AddDispatcher(backgroundHost: false);
                await using var provider = builder.Services.BuildServiceProvider();
                await using var scope = provider.CreateAsyncScope();
                var authorization = scope.ServiceProvider.GetRequiredService<GraphQLHttpClient>()
                    .HttpClient.DefaultRequestHeaders.Authorization;
                Check(authorization?.Scheme == "Bearer" && (test.Tokens.Length == 0
                    ? string.IsNullOrWhiteSpace(authorization.Parameter) : authorization.Parameter == test.Tokens[0]),
                    test.Name + " initial GraphQL authorization uses the same first usable credential as the rotation pool");
            }
        }
        finally
        {
            lock (BearerConstants.TokenQueue)
            {
                BearerConstants.TokenQueue.Clear();
                foreach (var token in previousTokens) BearerConstants.TokenQueue.Enqueue(token);
            }
        }

        var flags = new (string Section, string Key, Type? Worker)[] {
            ("Dispatcher", "ServiceBusEnabled", typeof(HostedServiceDriver<EventReceivedWorker>)),
            ("Dispatcher", "SchedulingEnabled", typeof(HostedServiceDriver<IntakeScheduleRunner>)),
            ("Dispatcher", "DiscordEnabled", typeof(HostedServiceDriver<DiscordStartupService>)),
            ("EventFeeds", "CommsDeliverablesEnabled", typeof(CommsDeliverablesWorker)),
            ("EventFeeds", "DeliveryEnabled", null)
        };
        foreach (var flag in flags)
        foreach (var test in new (string? Value, bool Enabled, bool Reject)[] {
            (null, false, false), ("null", false, false), ("[]", false, true),
            ("false", false, false), ("\"false\"", false, false),
            ("true", true, false), ("\"true\"", true, false),
            ("\"\"", false, true), ("\"   \"", false, true), ("\"enabled\"", false, true), ("1", false, true)
        })
        {
            var builder = JsonBuilder(Setting(flag.Section, flag.Key, test.Value));
            // Supply only prerequisites, leaving the flag under test absent when requested.
            if (flag.Key != "ServiceBusEnabled") builder.Configuration["Dispatcher:ServiceBusEnabled"] = "true";
            if (flag.Key == "DeliveryEnabled") builder.Configuration["EventFeeds:CommsDeliverablesEnabled"] = "true";
            if (test.Reject)
            {
                try
                {
                    await using var unexpected = DispatcherApplication.Build(builder);
                    throw new Exception("Malformed flag was accepted: " + flag.Key);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains(flag.Section + ":" + flag.Key, StringComparison.Ordinal)) { }
                continue;
            }
            await using var app = DispatcherApplication.Build(builder);
            if (flag.Worker != null)
            {
                Check(builder.Services.Any(service => service.ServiceType == typeof(IHostedService) && service.ImplementationType == flag.Worker) == test.Enabled,
                    flag.Key + " worker enablement for " + (test.Value ?? "missing"));
            }
            else
            {
                using var cancellation = new CancellationTokenSource();
                var scopes = new DeliveryScopeProbe(cancellation);
                using var worker = new EventFeedWorker(scopes, builder.Configuration, NullLogger<EventFeedWorker>.Instance,
                    app.Services.GetRequiredService<OperationLogger>(), new WorkerActivity());
                try
                {
                    await worker.StartAsync(cancellation.Token);
                    await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(scopes.Calls == (test.Enabled ? 1 : 0), "delivery flag controls whether the worker touches delivery services");
                }
                finally { await worker.StopAsync(default); }
            }
        }

        // Null/missing prerequisites must not silently enable dependent integrations.
        foreach (var prerequisite in new string?[] { null, "null", "false" })
        foreach (var dependency in new[] { "delivery", "calendar", "scheduling" })
        {
            var builder = dependency == "delivery"
                ? JsonBuilder(Setting("EventFeeds", "CommsDeliverablesEnabled", prerequisite))
                : JsonBuilder(Setting("Dispatcher", "ServiceBusEnabled", prerequisite));
            var expected = dependency switch {
                "delivery" => "Feed delivery requires EventFeeds:CommsDeliverablesEnabled.",
                "calendar" => "Calendar refresh requires Dispatcher:ServiceBusEnabled.",
                _ => "Scheduled intake requires Dispatcher:ServiceBusEnabled."
            };
            builder.Configuration[dependency switch {
                "delivery" => "EventFeeds:DeliveryEnabled",
                "calendar" => "EventFeeds:CommsDeliverablesEnabled",
                _ => "Dispatcher:SchedulingEnabled"
            }] = "true";
            try
            {
                await using var unexpected = DispatcherApplication.Build(builder);
                throw new Exception("Missing integration prerequisite was accepted: " + dependency);
            }
            catch (InvalidOperationException ex) when (ex.Message == expected) { }
        }
        Console.WriteLine("PASS JSON configuration: missing/null/empty/mixed bearer pools, initial authorization, five worker flags, malformed values and integration prerequisites");
    }

    private static string Setting(string section, string key, string? jsonValue) =>
        jsonValue == null ? "{}" : "{\"" + section + "\":{\"" + key + "\":" + jsonValue + "}}";

    private static WebApplicationBuilder JsonBuilder(string json)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["ConnectionStrings:AlexandriaConnectionString"] = "Host=localhost;Database=unused;Username=unused",
            ["GraphQLSettings:Endpoint"] = "https://example.test/graphql",
            ["Dispatcher:ApiKey"] = "configuration-tests-only-12345678901234567890",
            ["ServiceBusSettings:AzureWebJobsServiceBus"] = "Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dGVzdA==",
            ["ServiceBusSettings:CommsDeliverablesConnection"] = "Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dGVzdA==",
            ["ServiceBusSettings:EventReceivedQueue"] = "event-test",
            ["ServiceBusSettings:PlayerReceivedQueue"] = "player-test",
            ["ServiceBusSettings:LegendReceivedQueue"] = "legend-test"
        });
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        builder.Configuration.AddJsonStream(stream);
        return builder;
    }

    private sealed class DeliveryScopeProbe(CancellationTokenSource cancellation) : IServiceScopeFactory
    {
        public int Calls { get; private set; }
        public IServiceScope CreateScope()
        {
            Calls++;
            cancellation.Cancel();
            throw new InvalidOperationException("Stop the delivery probe before resolving any database or transport service.");
        }
    }

    private static async Task CheckWorkerLifecycle()
    {
        foreach (var scenario in new[] { "slow resolution", "cancel resolution", "stop during resolution", "stop during startup", "startup failure" })
        {
            var state = new LifecycleState
            {
                PauseResolution = scenario is "slow resolution" or "cancel resolution" or "stop during resolution",
                PauseStartup = scenario == "stop during startup",
                FailStartup = scenario == "startup failure"
            };
            var collection = new ServiceCollection();
            collection.AddScoped(_ => new ScopeResource(state));
            collection.AddScoped(services =>
            {
                _ = services.GetRequiredService<ScopeResource>();
                state.Resolving.TrySetResult();
                if (state.PauseResolution) state.AllowResolution.Task.GetAwaiter().GetResult();
                return new LifecycleWorker(state);
            });
            await using var owner = collection.BuildServiceProvider();
            var driver = new HostedServiceDriver<LifecycleWorker>(owner.GetRequiredService<IServiceScopeFactory>());
            using var startupCancellation = new CancellationTokenSource();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var startup = Task.Run(() => driver.StartAsync(startupCancellation.Token));
            try
            {
                await state.Resolving.Task.WaitAsync(deadline.Token);
                if (scenario == "cancel resolution") startupCancellation.Cancel();
                var earlyStop = scenario == "stop during resolution" ? driver.StopAsync(deadline.Token) : null;
                state.AllowResolution.TrySetResult();

                if (earlyStop != null)
                {
                    await ExpectCancellation(startup, deadline.Token);
                    await earlyStop.WaitAsync(deadline.Token);
                }
                else if (scenario == "stop during startup")
                {
                    await state.Starting.Task.WaitAsync(deadline.Token);
                    var stopping = driver.StopAsync(deadline.Token);
                    await ExpectCancellation(startup, deadline.Token);
                    await stopping.WaitAsync(deadline.Token);
                }
                else if (scenario == "cancel resolution")
                {
                    await ExpectCancellation(startup, deadline.Token);
                }
                else if (scenario == "startup failure")
                {
                    try
                    {
                        await startup.WaitAsync(deadline.Token);
                        throw new Exception("Worker startup failure was swallowed.");
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "expected startup failure") { }
                }
                else
                {
                    await startup.WaitAsync(deadline.Token);
                }

                await driver.StopAsync(deadline.Token);
                await driver.StopAsync(deadline.Token);
                Check(state.Starts == (scenario is "cancel resolution" or "stop during resolution" ? 0 : 1), scenario + " start count");
                Check(state.Stops == 1, scenario + " stops the owned worker exactly once");
                Check(!state.StartedCanceled, scenario + " must not start after cancellation");
                if (scenario == "stop during startup") Check(state.StartupCanceled, "shutdown cancels pending startup");
            }
            finally
            {
                startupCancellation.Cancel();
                state.AllowResolution.TrySetResult();
                state.AllowStartup.TrySetResult();
                await driver.DisposeAsync();
            }
            await driver.DisposeAsync();
            await driver.StopAsync(default);
            Check(state.WorkerDisposals == 1 && state.ScopeDisposals == 1, scenario + " disposes worker and scope exactly once");
        }

        // Failed construction can leave already-resolved asynchronous dependencies in the scope.
        var failedResolution = new LifecycleState();
        var services = new ServiceCollection();
        services.AddScoped(_ => new ScopeResource(failedResolution));
        services.AddScoped<LifecycleWorker>(sp =>
        {
            _ = sp.GetRequiredService<ScopeResource>();
            throw new InvalidOperationException("expected resolution failure");
        });
        await using var serviceProvider = services.BuildServiceProvider();
        var failedDriver = new HostedServiceDriver<LifecycleWorker>(serviceProvider.GetRequiredService<IServiceScopeFactory>());
        try
        {
            await failedDriver.StartAsync(default);
            throw new Exception("Worker resolution failure was swallowed.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "expected resolution failure") { }
        finally { await failedDriver.DisposeAsync(); }
        await failedDriver.DisposeAsync();
        Check(failedResolution.ScopeDisposals == 1, "failed resolution disposes its partial scope once");
    }

    private static async Task ExpectCancellation(Task task, CancellationToken deadline)
    {
        try
        {
            await task.WaitAsync(deadline);
            throw new Exception("Worker startup was not canceled.");
        }
        catch (OperationCanceledException) when (task.IsCanceled && !deadline.IsCancellationRequested) { }
    }

    private sealed class LifecycleState
    {
        public bool PauseResolution, PauseStartup, FailStartup, StartedCanceled, StartupCanceled;
        public int Starts, Stops, WorkerDisposals, ScopeDisposals;
        public readonly TaskCompletionSource Resolving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowResolution = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Starting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowStartup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ScopeResource(LifecycleState state) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { state.ScopeDisposals++; return ValueTask.CompletedTask; }
    }

    private sealed class LifecycleWorker(LifecycleState state) : IHostedService, IAsyncDisposable
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            state.Starts++;
            state.StartedCanceled = cancellationToken.IsCancellationRequested;
            state.Starting.TrySetResult();
            if (state.FailStartup) throw new InvalidOperationException("expected startup failure");
            if (state.PauseStartup)
            {
                try { await state.AllowStartup.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    state.StartupCanceled = true;
                    throw;
                }
            }
        }
        public Task StopAsync(CancellationToken cancellationToken) { state.Stops++; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { state.WorkerDisposals++; return ValueTask.CompletedTask; }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class FailingWorker : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.FromException(new InvalidOperationException("expected worker failure"));
    }
}
