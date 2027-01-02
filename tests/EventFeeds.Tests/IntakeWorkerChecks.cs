using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using GraphQL.Client.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sengoku.Observability;
using SengokuDispatcher.Library.Factories;
using SengokuDispatcher.Library.Handlers;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Legends;

// Drive the registered SDK callbacks with synthetic deliveries. The processor itself stays at one.
static class IntakeWorkerChecks
{
    public static async Task Run()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ServiceBusSettings:EventReceivedQueue"] = "events";
        config["ServiceBusSettings:PlayerReceivedQueue"] = "players";
        config["ServiceBusSettings:LegendReceivedQueue"] = "legends";
        var sink = new Sink();
        var operations = new OperationLogger(sink, new OperationDataPolicy());
        var created = 0;
        var disposed = 0;
        Func<CancellationToken, Task<int>> handle = _ => Task.FromResult(0);
        var registrations = new ServiceCollection();
        registrations.AddScoped<IEventHandlerFactory, EventHandlerFactory>();
        registrations.AddScoped(_ => BoundaryServiceProxy.For<IEventOperations>((method, _) =>
        {
            Check(method!.Name == nameof(IEventOperations.IntakeTournamentIdData)
                && RequestThrottler.CurrentPriority == RequestPriority.Normal, "event worker uses normal priority");
            return Task.FromResult(1);
        }));
        registrations.AddScoped<IPlayerHandlerFactory, PlayerHandlerFactory>();
        registrations.AddScoped(_ => new Probe(() => Interlocked.Increment(ref disposed)));
        registrations.AddScoped(scope =>
        {
            var probe = scope.GetRequiredService<Probe>();
            Interlocked.Increment(ref created);
            return BoundaryServiceProxy.For<IPlayerOperations>((method, args) =>
            {
                Check(!probe.Disposed && method!.Name == nameof(IPlayerOperations.IntakePlayerData), "unexpected player handler");
                Check(RequestThrottler.CurrentPriority == RequestPriority.Background, "player ingestion uses background priority");
                return handle((CancellationToken)args![1]!);
            });
        });
        registrations.AddScoped<ILegendHandlerFactory, LegendHandlerFactory>();
        registrations.AddScoped(_ => BoundaryServiceProxy.For<ILegendIntakeService>((_, _) =>
        {
            Check(RequestThrottler.CurrentPriority == RequestPriority.Normal, "league tournament updates use normal priority");
            return Task.FromResult(new TournamentOnboardResult { Response = "Partial", Successful = [1], Failures = [2] });
        }));
        await using var services = registrations.BuildServiceProvider(validateScopes: true);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await using var client = new Client();
        await using var receiver = new Receiver();
        using var events = new EventReceivedWorker(NullLogger<EventReceivedWorker>.Instance, config, client, scopes, operations);
        using var player = new PlayerReceivedWorker(NullLogger<PlayerReceivedWorker>.Instance, config, client, scopes, operations);
        using var legend = new LegendReceivedWorker(NullLogger<LegendReceivedWorker>.Instance, config, client, scopes, operations);
        await events.StartAsync(default);
        await player.StartAsync(default);
        await legend.StartAsync(default);
        await Task.WhenAll(client.Events.Started.Task, client.Players.Started.Task, client.Legends.Started.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Delivery Job(int id = 42) => new(receiver, new { Topic = CommandRegistry.IntakePlayersByTournament, TournamentLink = id });
        Delivery Country(string code, int size = 10, int start = 1, int end = 2) => new(receiver, new
        {
            Topic = CommandRegistry.IntakeEventsByCountry, CountryCode = code, PerPage = size, StartDate = start, EndDate = end
        });
        try
        {
            foreach (var invalid in new[] { Country("US"), Country("jp"), Country("KR", 11),
                         Country("KR", 0), Country("JP", start: 0), Country("JP", end: 1) })
            {
                await client.Events.Deliver(invalid);
                Check(invalid.Actions.SequenceEqual(["InvalidCommand"]), "invalid country delivery rejected before intake");
            }
            var paused = Country("KR");
            await client.Events.Deliver(paused);
            Check(paused.Actions.SequenceEqual(["CountryDiscoveryDisabled"]) && sink.Last == "Failed",
                "pausing country discovery preserves queued work without intake");
            foreach (var bad in new[] { Job(0), new Delivery(receiver, new { Topic = CommandRegistry.UpdatePlayer }),
                new Delivery(receiver, new { Topic = 555 }), new Delivery(receiver, new { Topic = CommandRegistry.LinkTournamentByEvent, EventLinkId = 1 }),
                new Delivery(receiver, "invalid-json") })
            {
                await client.Players.Deliver(bad);
                Check(bad.Actions.SequenceEqual(["InvalidCommand"]) && created == 0 && sink.Last == "Failed", "invalid, unsupported or misrouted work");
            }
            var partial = new Delivery(receiver, new { Topic = CommandRegistry.OnboardTournamentToLeague, TournamentIds = new[] { 1, 2 }, LeagueId = 3 });
            await client.Legends.Deliver(partial);
            Check(partial.Actions.SequenceEqual(["IntakeFailed"]) && sink.Last == "Failed", "partial tournament-to-league failure");

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handle = async ct =>
            {
                if (Volatile.Read(ref created) == 2) entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Check(RequestThrottler.CurrentPriority == RequestPriority.Background, "overlapping work preserves player priority");
                return 0; // Valid empty capture.
            };
            var first = Job();
            var second = Job(43);
            var overlapping = Task.WhenAll(client.Players.Deliver(first), client.Players.Deliver(second));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(created == 2 && disposed == 0, "independent scopes stay alive for both callbacks");
            var refresh = new Delivery(receiver, new { Topic = CommandRegistry.LinkTournamentByEvent, EventLinkId = 2 });
            await client.Events.Deliver(refresh);
            Check(refresh.Actions.SequenceEqual(["Completed"]) && RequestThrottler.CurrentPriority == RequestPriority.High,
                "queued event and player priorities never leak into interactive requests");
            release.SetResult();
            await overlapping;
            Check(disposed == 2 && first.Actions.SequenceEqual(["Completed"]) && second.Actions.SequenceEqual(["Completed"]),
                "valid empty results complete once and both async scopes are disposed");

            using var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            foreach (var (failure, expected) in new (Exception, string)[]
            {
                (new HttpRequestException("private"), "Abandoned"),
                (new HttpRequestException("private", null, HttpStatusCode.RequestTimeout), "Abandoned"),
                (new HttpRequestException("private", null, HttpStatusCode.TooManyRequests), "Abandoned"),
                (new HttpRequestException("private", null, HttpStatusCode.BadGateway), "Abandoned"),
                (new IncompleteIntakeException("private"), "Abandoned"),
                (new ApplicationException("page", new IncompleteIntakeException("private")), "Abandoned"),
                (new ApplicationException("page", new GraphQLHttpRequestException(limited.StatusCode, limited.Headers, "private")), "Abandoned"),
                (new ApplicationException("page", new HttpRequestException("private", null, HttpStatusCode.Forbidden)), "IntakeFailed"),
                (new ApplicationException("page", new InvalidOperationException("private")), "IntakeFailed"),
                (new HttpRequestException("private", null, HttpStatusCode.Unauthorized), "IntakeFailed"),
                (new InvalidOperationException("private"), "IntakeFailed"),
                (new UnsupportedTeamIntakeException(), "TeamEntrantUnsupported")
            })
            {
                handle = _ => throw failure;
                var message = Job();
                try { await client.Players.Deliver(message); throw new Exception("Handler failure was hidden."); }
                catch (Exception ex) when (ReferenceEquals(ex, failure)) { }
                Check(message.Actions.SequenceEqual([expected]) && sink.Last == "Failed", $"single safe {expected} after {failure.GetType().Name}");
            }

            foreach (var action in new[] { "Completed", "Abandoned", "IntakeFailed" })
            {
                handle = _ => action switch
                {
                    "Completed" => Task.FromResult(1),
                    "Abandoned" => throw new TimeoutException(),
                    _ => throw new ArgumentException("private")
                };
                var message = Job();
                message.Ambiguous = true;
                // An exception escaping an unsettled callback causes automatic SDK abandonment.
                await client.Players.Deliver(message);
                Check(message.Actions.SequenceEqual([action]) && sink.Last == "Failed", "ambiguous " + action);
            }

            var lost = Job();
            handle = async ct =>
            {
                await lost.LoseLock();
                ct.ThrowIfCancellationRequested();
                return 1;
            };
            try { await client.Players.Deliver(lost); throw new Exception("Lost lock was ignored."); }
            catch (OperationCanceledException) { }
            Check(lost.Actions.Count == 0 && sink.Last == "Cancelled" && created == disposed, "lost lock cancels without explicit settlement");
            Check(RequestThrottler.CurrentPriority == RequestPriority.High, "cancellation restores interactive priority");
        }
        finally
        {
            await events.StopAsync(default);
            await player.StopAsync(default);
            await legend.StopAsync(default);
        }
        Check(client.Events.Closed && client.Players.Closed && client.Legends.Closed, "processor disposal after shutdown");
        foreach (var failure in new[] { "start", "stop" })
        {
            await using var broken = new Client();
            broken.Players.ThrowAt = failure;
            using var worker = new PlayerReceivedWorker(NullLogger<PlayerReceivedWorker>.Instance, config, broken, scopes, operations);
            await worker.StartAsync(default);
            await broken.Players.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await worker.StopAsync(default);
            try { await worker.ExecuteTask!; throw new Exception("Lifecycle error was hidden."); }
            catch (InvalidOperationException ex) when (ex.Message == failure) { }
            Check(broken.Players.Closed, "processor disposal after failed " + failure);
        }
        Console.WriteLine("PASS scoped intake callbacks, settlement, lock loss, malformed messages and processor lifecycle");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("Intake callback check failed: " + name);
    }

    private sealed class Probe(Action dispose) : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Sink : IOperationSink
    {
        private readonly ConcurrentQueue<string> _outcomes = new();
        public string Last => _outcomes.Last();
        public void Write(OperationPackage package) { if (package.IsFinal) _outcomes.Enqueue(package.Status); }
    }

    private sealed class Client : ServiceBusClient
    {
        public Processor Events { get; } = new();
        public Processor Players { get; } = new();
        public Processor Legends { get; } = new();
        public override ServiceBusProcessor CreateProcessor(string queueName, ServiceBusProcessorOptions options)
        {
            Check(!options.AutoCompleteMessages && options.MaxConcurrentCalls == 1 && options.PrefetchCount == 0 &&
                options.MaxAutoLockRenewalDuration == TimeSpan.FromMinutes(30), "manual settlement and bounded SDK lock renewal");
            return queueName switch { "events" => Events, "players" => Players, "legends" => Legends, _ => throw new InvalidOperationException() };
        }
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Processor : ServiceBusProcessor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Closed { get; private set; }
        public string? ThrowAt { get; set; }
        public Task Deliver(Delivery delivery) => OnProcessMessageAsync(delivery);
        public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
        {
            Started.SetResult();
            if (ThrowAt == "start") throw new InvalidOperationException("start");
            return Task.CompletedTask;
        }
        public override Task StopProcessingAsync(CancellationToken cancellationToken = default) =>
            ThrowAt == "stop" ? throw new InvalidOperationException("stop") : Task.CompletedTask;
        public override Task CloseAsync(CancellationToken cancellationToken = default)
        { Closed = true; return Task.CompletedTask; }
    }

    private sealed class Receiver : ServiceBusReceiver
    {
        public override string EntityPath => "synthetic-intake";
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Delivery(Receiver receiver, object command) : ProcessMessageEventArgs(
        ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(command is string raw ? raw :
            JsonSerializer.Serialize(new { Command = command, MessagePriority = 0 })), messageId: Guid.NewGuid().ToString("N")), receiver, default)
    {
        public List<string> Actions { get; } = [];
        public bool Ambiguous { get; set; }
        public Task LoseLock() => OnMessageLockLostAsync(new MessageLockLostEventArgs(Message, new TimeoutException()));
        private Task Settle(string action)
        {
            Actions.Add(action);
            if (Ambiguous) throw new TimeoutException("Acknowledgement lost.");
            return Task.CompletedTask;
        }
        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) => Settle("Completed");
        public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default) => Settle("Abandoned");
        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason,
            string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default) => Settle(deadLetterReason + deadLetterErrorDescription);
    }
}
