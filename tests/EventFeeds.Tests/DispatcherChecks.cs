using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
using SengokuDispatcher.Library.Services.Scheduling;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using Newtonsoft.Json;

static class DispatcherChecks
{
    public static async Task Run()
    {
        await CheckConfigurationBinding();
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
            Check(services.GetRequiredService<GraphQL.Client.Http.GraphQLHttpClient>()
                .HttpClient.DefaultRequestHeaders.Authorization?.Parameter == "configured-test-token",
                "GraphQL client uses the configured bearer array");
            _ = services.GetRequiredService<IEventFeedStore>();
            _ = services.GetRequiredService<IDiscordWebhookConnection>();
            _ = services.GetRequiredService<IPlayerOperations>();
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
                _ = new RequestThrottler(builder.Configuration);
                lock (BearerConstants.TokenQueue)
                    Check(BearerConstants.TokenQueue.SequenceEqual(test.Tokens), test.Name + " replaces the bearer pool with usable, distinct tokens");

                builder.AddDispatcher(backgroundHost: false);
                await using var provider = builder.Services.BuildServiceProvider();
                await using var scope = provider.CreateAsyncScope();
                var authorization = scope.ServiceProvider.GetRequiredService<GraphQL.Client.Http.GraphQLHttpClient>()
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
