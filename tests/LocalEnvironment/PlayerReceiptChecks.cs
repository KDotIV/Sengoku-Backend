using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Factories;
using SengokuDispatcher.Library.Handlers;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Services.Common;

namespace LocalEnvironment;

// Exercise the real SDK callback and database receipt. No listener or upstream transport is opened.
static class PlayerReceiptChecks
{
    private const int Parent = 1_950_003_000;

    public static async Task Run(string connection)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection);
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1") ||
            settings.Database?.StartsWith("sengoku_local", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Player receipt checks require a disposable local database.");
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        if (await db.ExecuteScalarAsync<bool>("SELECT to_regclass('sengoku_local_control.snapshot_metadata') IS NOT NULL"))
            throw new InvalidOperationException("Player receipt checks cannot run on a persistent snapshot.");

        var store = new PlayerIntakeOutbox(connection);
        var calls = 0;
        Func<Task<int>> handle = () => Task.FromResult(0);
        var handler = BoundaryProxy.For<IPlayerOperations>(() => { calls++; return handle(); });
        using var services = new ServiceCollection().AddSingleton(handler).AddSingleton(store)
            .AddScoped<IPlayerHandlerFactory, PlayerHandlerFactory>().BuildServiceProvider(validateScopes: true);
        await using var client = new Client();
        await using var receiver = new Receiver();
        var sink = new Sink();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ServiceBusSettings:PlayerReceivedQueue"] = "player-receipt-checks";
        using var worker = new PlayerReceivedWorker(NullLogger<PlayerReceivedWorker>.Instance, config,
            client, services.GetRequiredService<IServiceScopeFactory>(), new OperationLogger(sink, new OperationDataPolicy()));
        var ids = new List<Guid>();
        async Task<Guid> Seed(int child)
        {
            var id = await db.ExecuteScalarAsync<Guid>("""
                INSERT INTO public.player_intake_outbox(event_link,tournament_link,attempts,sent_at)
                VALUES (@parent,@child,1,now()) RETURNING id
                """, new { parent = Parent, child });
            ids.Add(id);
            return id;
        }
        Task Deliver(string key, int child, CommandRegistry topic = CommandRegistry.IntakePlayersByTournament, CancellationToken ct = default)
        {
            receiver.Settlements.Clear();
            var body = JsonSerializer.Serialize(new { MessagePriority = 0, Command = new { Topic = topic, TournamentLink = child } });
            var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: new BinaryData(body), messageId: key);
            return client.Processor.Deliver(new ProcessMessageEventArgs(message, receiver, ct));
        }
        static string Key(Guid id) => PlayerIntakeOutbox.MessagePrefix + id.ToString("N");
        void Check(bool valid, string name)
        {
            if (!valid) throw new InvalidOperationException("Player receipt check failed: " + name);
        }

        try
        {
            await worker.StartAsync(default);
            await client.Processor.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var id = await Seed(Parent + 1);
            foreach (var (key, child, topic) in new[]
            {
                (PlayerIntakeOutbox.MessagePrefix + "invalid", Parent + 1, CommandRegistry.IntakePlayersByTournament),
                (Key(Guid.NewGuid()), Parent + 1, CommandRegistry.IntakePlayersByTournament),
                (Key(id), Parent + 2, CommandRegistry.IntakePlayersByTournament),
                (Key(id), Parent + 1, CommandRegistry.OnboardPlayerData)
            })
            {
                await Deliver(key, child, topic);
                Check(calls == 0 && receiver.Settlements.SequenceEqual(["InvalidPlayerIntake"]), "invalid job, topic or bracket");
            }

            // Commit the receipt first, then lose the broker response. The next delivery must only settle.
            receiver.Acknowledge = async () =>
            {
                Check(await db.ExecuteScalarAsync<bool>("SELECT completed_at IS NOT NULL FROM public.player_intake_outbox WHERE id=@id",
                    new { id }), "durable completion precedes settlement");
                throw new TimeoutException("Synthetic ambiguous completion.");
            };
            // The SDK would auto-abandon an unsettled message if this callback threw.
            await Deliver(Key(id), Parent + 1);
            Check(calls == 1 && receiver.Settlements.SequenceEqual(["Completed"]) && sink.LastStatus == "Failed",
                "a lost acknowledgement is recorded as failed without a contradictory settlement");
            receiver.Acknowledge = () => Task.CompletedTask;
            await Deliver(Key(id), Parent + 1);
            Check(calls == 1 && receiver.Settlements.SequenceEqual(["Completed"]), "completed duplicate");

            var active = await Seed(Parent + 2);
            var owner = Guid.NewGuid();
            Check(await store.TryStart(active, Parent + 2, owner, default) == PlayerIntakeClaim.Acquired, "initial lease");
            await Deliver(Key(active), Parent + 2);
            Check(calls == 1 && receiver.Settlements.SequenceEqual(["Completed"]) && await store.Renew(active, owner, default),
                "concurrent duplicate cannot steal an active lease");

            var failure = await Seed(Parent + 3);
            handle = () => throw new InvalidOperationException("Sensitive test detail");
            await Deliver(Key(failure), Parent + 3);
            Check(calls == 2 && receiver.Settlements.SequenceEqual(["PlayerIntakeFailed"]) &&
                await store.TryStart(failure, Parent + 3, Guid.NewGuid(), default) == PlayerIntakeClaim.Invalid,
                "failed work is blocked and dead-lettered once with a safe reason");

            var stale = await Seed(Parent + 4);
            handle = () => db.ExecuteAsync("UPDATE public.player_intake_outbox SET processing_until=now()-interval '1 second' WHERE id=@stale",
                new { stale });
            try { await Deliver(Key(stale), Parent + 4); throw new Exception("Missing lease failure."); }
            catch (InvalidOperationException ex) when (ex.Message == "Player intake receipt lease was lost.") { }
            Check(calls == 3 && receiver.Settlements.Count == 0, "stale processor cannot settle");

            var cancelled = await Seed(Parent + 5);
            using var stop = new CancellationTokenSource();
            handle = () => { stop.Cancel(); return Task.FromResult(0); };
            try { await Deliver(Key(cancelled), Parent + 5, ct: stop.Token); throw new Exception("Missing cancellation."); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(calls == 4 && receiver.Settlements.Count == 0 && await db.ExecuteScalarAsync<bool>("""
                SELECT completed_at IS NULL AND blocked_at IS NULL FROM public.player_intake_outbox WHERE id=@cancelled
                """, new { cancelled }), "cancellation cannot block or acknowledge work");

            handle = () => Task.FromResult(1);
            await Deliver("legacy", Parent + 1);
            Check(calls == 5 && receiver.Settlements.SequenceEqual(["Completed"]), "legacy player commands still run without receipts");
            var team = await Seed(Parent + 6);
            handle = () => throw new UnsupportedTeamIntakeException();
            await Deliver(Key(team), Parent + 6);
            Check(calls == 6 && receiver.Settlements.SequenceEqual(["TeamEntrantUnsupported"]) && sink.LastStatus == "Failed" &&
                await db.ExecuteScalarAsync<bool>("""
                    SELECT completed_at IS NULL AND blocked_at IS NOT NULL AND last_error='TeamEntrantUnsupported'
                    FROM public.player_intake_outbox WHERE id=@team
                    """, new { team }), "team entrants leave a blocked receipt for review");
            Console.WriteLine("PASS player receipt ownership, duplicate suppression, ambiguous completion, terminal failures and cancellation");
        }
        finally
        {
            await worker.StopAsync(default);
            await db.ExecuteAsync("DELETE FROM public.player_intake_outbox WHERE id=ANY(@ids)", new { ids = ids.ToArray() });
        }
    }

    private sealed class Sink : IOperationSink
    {
        public string? LastStatus { get; private set; }
        public void Write(OperationPackage package) { if (package.IsFinal) LastStatus = package.Status; }
    }

    private sealed class Client : ServiceBusClient
    {
        public Callback Processor { get; } = new();
        public override ServiceBusProcessor CreateProcessor(string queueName, ServiceBusProcessorOptions options) => Processor;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Callback : ServiceBusProcessor
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Deliver(ProcessMessageEventArgs args) => OnProcessMessageAsync(args);
        public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
        { Ready.SetResult(); return Task.CompletedTask; }
        public override Task StopProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Receiver : ServiceBusReceiver
    {
        public List<string> Settlements { get; } = [];
        public Func<Task> Acknowledge { get; set; } = () => Task.CompletedTask;
        public override string EntityPath => "player-receipt-checks";
        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        { Settlements.Add("Completed"); return Acknowledge(); }
        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null,
            CancellationToken cancellationToken = default)
        { Settlements.Add(deadLetterReason + deadLetterErrorDescription); return Task.CompletedTask; }
        public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
