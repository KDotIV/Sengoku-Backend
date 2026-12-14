using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuProvider.Library.Services.Common;

namespace LocalEnvironment;

internal static class PostgresPoolChecks
{
    private sealed class Capture : IOperationSink
    {
        public ConcurrentQueue<OperationPackage> Packages { get; } = new();
        public void Write(OperationPackage package) => Packages.Enqueue(package);

        public OperationPackage For(string pool) => Packages.Single(p =>
            p.Title == "Database.Pool" && p.IsFinal && p.Data["Pool"] == pool);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static long Field(IReadOnlyDictionary<string, string> data, string key)
        => long.Parse(data[key], CultureInfo.InvariantCulture);

    private static long Samples(OperationPackage package, string title)
    {
        var data = package.Stages.Single(stage => stage.Title == title).Data;
        Require(Field(data, "MaxUs") >= 0 && Field(data, "P95Us") >= 0 &&
            Field(data, "P99Us") >= Field(data, "P95Us"), "Invalid pool duration summary.");
        return Field(data, "Samples");
    }

    public static async Task Run(string connection)
    {
        // A distinct connection string isolates this max-one test from the harness's open connection.
        var marker = "pool-probe-" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = marker, Pooling = true, MinPoolSize = 0, MaxPoolSize = 1,
            Timeout = 2, PersistSecurityInfo = false
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AlexandriaConnectionString"] = settings.ConnectionString
        }).Build();
        var sink = new Capture();
        using var monitor = new PostgresPoolMonitor(config, sink);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await monitor.StartAsync(ct);
        await using var held = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await using var source = new NpgsqlDataSourceBuilder(settings.ConnectionString)
            {
                Name = "bracket-runner"
            }.Build();
            await held.OpenMeasuredAsync(ct);
            await using (var independent = await source.OpenMeasuredConnectionAsync(PostgresCheckout.BracketRunner, ct))
            {
                Require(await independent.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: ct)) == 1,
                    "Keyed pool failed.");
                monitor.Collect(false);
            }
            Require(sink.Packages.IsEmpty, "Sampling should not publish a partial window.");
            await CheckWaiters(held, settings.ConnectionString, marker, monitor, ct);

            // Dapper opens closed connections itself. Its commands must remain visible.
            using var diagnostics = new OperationDiagnostics();
            await diagnostics.StartAsync(ct);
            var dependencySink = new Capture();
            var logger = new OperationLogger(dependencySink, new OperationDataPolicy());
            await using var implicitOpen = new NpgsqlConnection(settings.ConnectionString);
            var successful = new CommandDefinition("SELECT 42 /* synthetic_pool_sql */", cancellationToken: ct);
            Require(await implicitOpen.ExecuteScalarAsync<int>(successful) == 42,
                "Implicit open failed.");
            using (var operation = logger.Begin("Database.FailedCommand"))
            {
                try
                {
                    var invalid = new CommandDefinition("SELECT 1 / 0 /* synthetic_pool_sql */", cancellationToken: ct);
                    await implicitOpen.ExecuteScalarAsync<int>(invalid);
                    throw new InvalidOperationException("Expected the synthetic statement to fail.");
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.DivisionByZero) { }
                operation.Complete();
            }
            Require(dependencySink.Packages.Single().Stages.Single() is { Title: "Dependency.PostgreSQL", Status: "Failed" },
                "A failed PostgreSQL command was not recorded as a failed dependency.");

            monitor.Collect(true);
            var main = sink.For("main");
            var keyed = sink.For("bracket-runner");
            foreach (var pool in new[] { main, keyed })
            {
                Require(Field(pool.Data, "Min") == 0 && Field(pool.Data, "Max") == 1 &&
                    Field(pool.Data, "Used") == 0 && Field(pool.Data, "Idle") == 1 &&
                    Field(pool.Data, "PeakUsed") == 1 && Field(pool.Data, "Pending") == 0,
                    "Expected a released pool with an observed busy sample.");
                Require(Samples(pool, "Pool.Create") == 1, "Connection reuse counted as physical creation.");
            }
            Require(Field(main.Data, "PeakPending") >= 1 && Field(main.Data, "PoolTimeouts") == 1 &&
                Field(main.Data, "Timeouts") == 1 && Field(main.Data, "Cancelled") == 1 &&
                Field(main.Data, "CommandFailures") == 1, "Pool wait, cancellation or command failure lost.");
            Require(Samples(main, "Pool.Checkout") == 4 && Samples(main, "Pool.Wait") == 3 &&
                Samples(main, "Pool.Command") == 2, "Incorrect explicit checkout, wait or implicit command counts.");
            Require(Field(main.Stages.Single(stage => stage.Title == "Pool.Wait").Data, "MaxUs") >= 1_000_000,
                "Two-second pool timeout did not produce a measured wait in microseconds.");
            Require(Field(keyed.Data, "PeakPending") == 0 && Field(keyed.Data, "PoolTimeouts") == 0 &&
                Field(keyed.Data, "CommandFailures") == 0 && Samples(keyed, "Pool.Command") == 1 &&
                Samples(keyed, "Pool.Checkout") == 1, "Activity crossed pool boundaries.");
            var payload = JsonSerializer.Serialize(sink.Packages.Concat(dependencySink.Packages));
            foreach (var forbidden in new[] { marker, "synthetic_pool_sql", "division by zero", "Password=", "Host=", "Username=" })
                Require(!payload.Contains(forbidden, StringComparison.OrdinalIgnoreCase), "Pool export leaked private data.");
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None);
            NpgsqlConnection.ClearPool(held);
        }
        Console.WriteLine("PASS PostgreSQL pool telemetry, bounded contention, command failures and privacy.");
    }

    private static async Task CheckWaiters(NpgsqlConnection held, string connection, string marker,
        PostgresPoolMonitor monitor, CancellationToken ct)
    {
        // Observe the driver entering the queue before cancelling or releasing. No timing sleeps.
        using var queued = new SemaphoreSlim(0);
        using var observer = new MeterListener();
        observer.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.Name == "db.client.connections.pending_requests")
                listener.EnableMeasurementEvents(instrument);
        };
        observer.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            if (value != 1) return;
            foreach (var tag in tags)
                if (tag.Key == "pool.name" && tag.Value is string name && name.Contains(marker, StringComparison.Ordinal))
                    queued.Release();
        });
        observer.Start();
        await using var cancelled = new NpgsqlConnection(connection);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = cancelled.OpenMeasuredAsync(cancellation.Token);
        await queued.WaitAsync(ct);
        cancellation.Cancel();
        try
        {
            await waiting;
            throw new InvalidOperationException("Contended checkout ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !ct.IsCancellationRequested) { }

        await using var expired = new NpgsqlConnection(connection);
        try
        {
            await expired.OpenMeasuredAsync(ct);
            throw new InvalidOperationException("Contended checkout ignored the pool timeout.");
        }
        catch (NpgsqlException e) when (e.InnerException is TimeoutException) { }
        await queued.WaitAsync(ct);

        await using var released = new NpgsqlConnection(connection);
        var next = released.OpenMeasuredAsync(ct);
        await queued.WaitAsync(ct);
        monitor.Collect(false);
        await held.CloseAsync();
        await next;
    }
}
