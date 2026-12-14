using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Configurations;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuProvider.Library.Services.Common;

internal static class PostgresPoolChecks
{
    private const string Bracket = "bracket-runner";
    private const string Scoring = "league-scoring";
    private const string Sentinel = "DO-NOT-EXPORT-POOL";

    internal static async Task Run(Action<bool, string> check)
    {
        static PostgresException Refusal(string state) => new(Sentinel, "FATAL", "FATAL", state);
        check(PostgresCheckout.Classify(Refusal("53300")) == "53300" &&
            PostgresCheckout.Classify(Refusal("57P03")) == "57P03" &&
            PostgresCheckout.Classify(Refusal("28P01")) == "other" &&
            PostgresCheckout.Classify(new NpgsqlException("53300 " + Sentinel)) == "other",
            "only the two approved server SQLSTATE values classify refusals, never exception messages");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "localhost", Database = Sentinel + "-database", Username = Sentinel + "-user",
            Password = Sentinel + "-password", MinPoolSize = 1, MaxPoolSize = 16
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AlexandriaConnectionString"] = settings.ConnectionString
        }).Build();
        foreach (var (worker, flag, expected) in new[] { (false, (string?)null, 0), (true, "invalid", 0), (false, "true", 1), (true, "true", 1) })
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddConfiguration(configuration);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OperationLogging:PostgresPoolsEnabled"] = flag, ["GraphQLSettings:Bearer"] = "unused"
            });
            builder.AddDispatcher(backgroundHost: worker);
            check(builder.Services.Count(d => !d.IsKeyedService && d.ImplementationType == typeof(PostgresPoolMonitor)) == expected,
                "both hosts register exactly one pool monitor only on explicit opt-in");
            await using var app = builder.Build();
        }
        var scheduler = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Enlist = false };
        scheduler.Remove("Password");
        // The driver's default pool name can still contain host, database and user.
        settings.Remove("Password");
        var main = settings.ConnectionString;
        var sink = new MemorySink();
        using var monitor = new PostgresPoolMonitor(configuration, sink);
        using var unrelated = new Meter("Synthetic.Unrelated");
        var noise = unrelated.CreateHistogram<double>("db.client.commands.duration", "s");
        using var driver = new Meter("Npgsql", "0.1.0");
        var pending = driver.CreateUpDownCounter<int>("db.client.connections.pending_requests", "{request}");
        var timeouts = driver.CreateCounter<int>("db.client.connections.timeouts", "{timeout}");
        using (var disabledSink = new AzureOperationSink(configuration))
        using (var disabled = new PostgresPoolMonitor(configuration, disabledSink))
        {
            await disabled.StartAsync(default);
            check(!pending.Enabled, "no meter subscription without an enabled sink");
            await disabled.StopAsync(default);
        }
        await monitor.StartAsync(default);
        noise.Record(9, Pool(Bracket));
        monitor.Collect(publish: true);
        check(sink.Items.IsEmpty, "unobserved pools do not produce zero occupancy from unrelated instruments");

        // Exercise both already published and late instruments without opening a database.
        using var late = new Meter("Npgsql", "9.0.4");
        var command = late.CreateHistogram<double>("db.client.commands.duration", "s");
        var failed = late.CreateCounter<int>("db.client.commands.failed", "{command}");
        var create = late.CreateHistogram<double>("db.client.connections.create_time", "s");
        var busy = 4;
        driver.CreateObservableUpDownCounter<int>("db.client.connections.usage", () => new[]
        {
            Usage(main, "used", 1), Usage(main, "idle", 2),
            Usage(Bracket, "used", busy), Usage(Bracket, "idle", 1),
            Usage(Scoring, "used", 0), Usage(Scoring, "idle", 3)
        }, "{connection}");
        driver.CreateObservableUpDownCounter<int>("db.client.connections.max", () => new[]
        {
            new Measurement<int>(16, Pool(main)), new Measurement<int>(10, Pool(Bracket)), new Measurement<int>(5, Pool(Scoring))
        }, "{connection}");

        pending.Add(1, Pool(Bracket));
        monitor.Collect(publish: false);
        check(sink.Items.IsEmpty, "intermediate pool observations preserve peaks without an export");
        busy = 2;
        create.Record(0.125, Pool(Bracket));
        failed.Add(1, Pool(Scoring));
        timeouts.Add(1, Pool(Scoring));
        foreach (var invalid in new[] { -1d, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            command.Record(invalid, Pool(Bracket));
        Parallel.For(0, 1_000, _ => command.Record(0.001, Pool(Bracket)));
        command.Record(0, Pool(Bracket));
        command.Record(0.25, Pool(Bracket), new KeyValuePair<string, object?>("db.statement", Sentinel));
        for (var n = 0; n < 256; n++)
            command.Record(0.01, Pool(Bracket + "-" + Sentinel + n));
        command.Record(0.01, new KeyValuePair<string, object?>("pool.name", new HostileTag()));
        monitor.Collect(publish: true);

        var first = sink.Items.ToArray();
        check(first.Length == 4 && first.All(p => p.IsFinal && p.Title == "Database.Pool") &&
            first.Select(p => p.Data["Pool"]).ToHashSet().SetEquals(["main", Bracket, Scoring, "unknown"]),
            "untrusted pool names collapse to one category and known pools remain distinct");
        var mainData = first.Single(p => p.Data["Pool"] == "main").Data;
        check(mainData["Min"] == "1" && mainData["Max"] == "16" && mainData["Used"] == "1" && mainData["Idle"] == "2",
            "driver-normalized main pool exposes only the approved label and metrics");
        var bracket = first.Single(p => p.Data["Pool"] == Bracket);
        check(bracket.Data["Used"] == "2" && bracket.Data["PeakUsed"] == "4" && bracket.Data["Idle"] == "1" &&
            bracket.Data["Pending"] == "1" && bracket.Data["PeakPending"] == "1", "gauge snapshots and interval peaks differ");
        var scoring = first.Single(p => p.Data["Pool"] == Scoring);
        check(scoring.Data["PoolTimeouts"] == "1" && scoring.Data["CommandFailures"] == "1" &&
            bracket.Data["PoolTimeouts"] == "0" && bracket.Data["CommandFailures"] == "0", "failure counts stay pool-specific");
        var duration = bracket.Stages.Single(s => s.Title == "Pool.Command").Data;
        check(duration["Samples"] == "1002" && duration["MaxUs"] == "250000" &&
            Number(duration, "P95Us") > 0 && Number(duration, "P95Us") <= Number(duration, "P99Us") &&
            Number(duration, "P99Us") < Number(duration, "MaxUs"),
            "concurrent samples include zero, exclude invalid values and retain percentiles separately from the outlier");
        check(bracket.Stages.Single(s => s.Title == "Pool.Create").Data["MaxUs"] == "125000" &&
            bracket.Stages.All(s => s.Title != "Pool.Wait"), "creation duration uses microseconds and incomplete waits stay open");
        check(!JsonSerializer.Serialize(first).Contains(Sentinel, StringComparison.Ordinal) &&
            first.All(p => JsonSerializer.SerializeToUtf8Bytes(p.Stages).Length < 8192), "pool payloads remain bounded and redact raw tags");

        sink.Items.Clear();
        pending.Add(-1, Pool(Bracket));
        create.Record(0.01, Pool(scheduler.ConnectionString));
        monitor.Collect(publish: true);
        check(sink.Items.Single(p => p.Data["Pool"] == "scheduler").Stages.Single().Title == "Pool.Create" &&
            !JsonSerializer.Serialize(sink.Items).Contains(Sentinel, StringComparison.Ordinal),
            "non-enlisted scheduler measurements use the correct normalized key without exporting it");
        var next = sink.Items.Single(p => p.Data["Pool"] == Bracket);
        check(next.Data["Pending"] == "0" && next.Data["PeakUsed"] == "2" &&
            next.Stages.Single(s => s.Title == "Pool.Wait").Data["Samples"] == "1" &&
            next.Stages.All(s => s.Title is not ("Pool.Create" or "Pool.Command")),
            "a wait crossing publication is measured once and completed interval durations reset");
        var reset = sink.Items.Single(p => p.Data["Pool"] == Scoring);
        check(reset.Data["PoolTimeouts"] == "0" && reset.Data["CommandFailures"] == "0", "interval failures reset");
        await monitor.StopAsync(default);
        monitor.Dispose();
        check(!command.Enabled && !pending.Enabled, "stopping the monitor releases global instrument subscriptions");

        var throwing = new FailingSink();
        using var isolated = new PostgresPoolMonitor(configuration, throwing);
        await isolated.StartAsync(default);
        command.Record(0.001, Pool(Bracket));
        isolated.Collect(publish: true);
        check(throwing.Writes > 0 && OperationLog.Current == null, "a throwing pool exporter cannot break collection or leak ambient state");
        await isolated.StopAsync(default);
    }

    private static KeyValuePair<string, object?> Pool(string name) => new("pool.name", name);
    private static Measurement<int> Usage(string pool, string state, int value) =>
        new(value, Pool(pool), new KeyValuePair<string, object?>("state", state));
    private static long Number(IReadOnlyDictionary<string, string> fields, string key) =>
        long.Parse(fields[key], CultureInfo.InvariantCulture);

    private sealed class HostileTag
    {
        public override string ToString() => throw new InvalidOperationException("Metric tags must never be formatted.");
    }

    private sealed class FailingSink : IOperationSink
    {
        public int Writes { get; private set; }
        public void Write(OperationPackage package)
        {
            Writes++;
            throw new InvalidOperationException("Exporter unavailable");
        }
    }
}
