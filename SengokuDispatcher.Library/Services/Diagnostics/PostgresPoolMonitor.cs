using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Services.Diagnostics;

/// <summary>Process-wide Npgsql 9 aggregate for one Backend host. No database client is created here.</summary>
internal sealed class PostgresPoolMonitor : BackgroundService
{
    private const string Usage = "db.client.connections.usage";
    private const string Limit = "db.client.connections.max";
    private const string Pending = "db.client.connections.pending_requests";
    private const string Timeout = "db.client.connections.timeouts";
    private const string Create = "db.client.connections.create_time";
    private const string Command = "db.client.commands.duration";
    private const string Failed = "db.client.commands.failed";
    private const string Checkout = "sengoku.checkout.duration";
    private const int PollSeconds = 5;
    private const int PollsPerWindow = 60 / PollSeconds;

    private readonly MeterListener listener = new();
    private readonly Lock collection = new();
    private readonly AsyncLocal<(Pool? Pool, long Start)> waiter = new();
    private readonly Pool main, scheduler, bracket, league, customer, unknown = new("unknown", null);
    private readonly Pool[] pools;
    private readonly string mainKey, schedulerKey;
    private readonly OperationLogger operations;
    private readonly ILogger<PostgresPoolMonitor>? logger;
    private readonly bool disabled;
    private readonly long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private long windowStart = Stopwatch.GetTimestamp();
    private int disposed;

    public PostgresPoolMonitor(IConfiguration configuration, IOperationSink sink, ILogger<PostgresPoolMonitor>? logger = null)
    {
        this.logger = logger;
        disabled = sink is AzureOperationSink { Enabled: false };
        operations = new OperationLogger(sink, CreatePolicy());
        var connection = configuration.GetConnectionString("AlexandriaConnectionString");
        var settings = new NpgsqlConnectionStringBuilder(connection);
        // Match the scheduler's option order before removing credentials. Removing a key
        // first can change the insertion position of Enlist in the driver's pool name.
        var schedulerSettings = new NpgsqlConnectionStringBuilder(connection) { Enlist = false };
        // Compare only canonical, password-free keys. Never parse, cache or export driver-provided labels.
        settings.Remove("Password");
        mainKey = settings.ConnectionString;
        schedulerSettings.Remove("Password");
        schedulerKey = schedulerSettings.ConnectionString;
        main = new("main", settings.MinPoolSize);
        scheduler = mainKey == schedulerKey ? main : new("scheduler", settings.MinPoolSize);
        bracket = new("bracket-runner", Math.Min(settings.MinPoolSize, 10));
        league = new("league-scoring", Math.Min(settings.MinPoolSize, 5));
        customer = new("customer", CustomerMinimum(configuration));
        pools = [.. new[] { main, scheduler, bracket, league, customer, unknown }.Distinct()];
    }

    private static int? CustomerMinimum(IConfiguration configuration)
    {
        var value = configuration["ExclusiveInsightsSettings:CustomerPoolConnectionString"];
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return new NpgsqlConnectionStringBuilder(value).MinPoolSize; }
        catch (ArgumentException) { return null; }
    }

    private static OperationDataPolicy CreatePolicy()
    {
        // A private policy keeps the host's general request/argument allowlist unchanged.
        var policy = new OperationDataPolicy();
        policy.Allow("Pool", value => value is "main" or "scheduler" or "bracket-runner" or
            "league-scoring" or "customer" or "unknown" ? (string)value : null);
        policy.Allow("Revision", value => value is string { Length: 40 } sha && sha.All(char.IsAsciiHexDigit) ? sha : "unknown");
        foreach (var key in new[] { "StartedMs", "WindowMs", "Min", "Max", "Used", "Idle", "PeakUsed", "Pending",
            "PeakPending", "Polls", "PoolTimeouts", "CommandFailures", "Timeouts", "TooMany", "Unavailable",
            "Cancelled", "OtherFailures", "Unpaired", "Samples", "MaxUs", "P95Us", "P99Us" })
            policy.Allow(key, value => value is int and >= 0 or long and >= 0
                ? Convert.ToString(value, CultureInfo.InvariantCulture) : null);
        return policy;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (disabled) return Task.CompletedTask;
        listener.InstrumentPublished = static (instrument, subscriber) =>
        {
            if ((instrument.Meter.Name == "Npgsql" &&
                 instrument.Name is Usage or Limit or Pending or Timeout or Create or Command or Failed) ||
                (instrument.Meter.Name == "Sengoku.PostgreSQL" && instrument.Name == Checkout))
                subscriber.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>(OnCount);
        listener.SetMeasurementEventCallback<double>(OnDuration);
        listener.Start();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(PollSeconds));
        var polls = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { Collect(++polls % PollsPerWindow == 0); }
            catch (Exception)
            {
                // Meter implementations can throw, including from unrelated libraries. Never log their exception text.
                logger?.LogWarning("PostgreSQL pool telemetry sample unavailable.");
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await base.StopAsync(cancellationToken); }
        finally { Dispose(); }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        listener.Dispose();
        base.Dispose();
    }

    private Pool Resolve(string? name, bool explicitOpen = false) => name switch
    {
        "bracket-runner" => bracket,
        "league-scoring" => league,
        "customer" => customer,
        "main" when explicitOpen => main,
        "scheduler" when explicitOpen => scheduler,
        { Length: > 0 } when name == mainKey => main,
        { Length: > 0 } when name == schedulerKey => scheduler,
        _ => unknown
    };

    private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
            if (tag.Key == name) return tag.Value as string;
        return null;
    }

    private void OnCount(Instrument instrument, int value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        var pool = Resolve(Tag(tags, "pool.name"));
        lock (pool)
        {
            var window = pool.Current;
            switch (instrument.Name)
            {
                case Usage when value >= 0:
                    if (Tag(tags, "state") == "used") pool.Used = (pool.Used ?? 0) + value;
                    else if (Tag(tags, "state") == "idle") pool.Idle = (pool.Idle ?? 0) + value;
                    break;
                case Limit when value > 0:
                    pool.Limit = (pool.Limit ?? 0) + value;
                    break;
                case Pending when value == 1:
                    waiter.Value = (pool, Stopwatch.GetTimestamp());
                    window.PeakPending = Math.Max(window.PeakPending, ++pool.Waiting);
                    break;
                case Pending when value == -1:
                    var waiting = waiter.Value;
                    waiter.Value = default;
                    if (pool.Waiting > 0) pool.Waiting--;
                    if (waiting.Pool == pool)
                        window.Wait.Record(Stopwatch.GetElapsedTime(waiting.Start).TotalSeconds);
                    else window.Unpaired++;
                    break;
                case Timeout when value > 0:
                    window.PoolTimeouts += value;
                    break;
                case Failed when value > 0:
                    window.CommandFailures += value;
                    break;
            }
        }
    }

    private void OnDuration(Instrument instrument, double seconds, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > TimeSpan.MaxValue.TotalSeconds) return;
        var checkout = instrument.Name == Checkout;
        var pool = Resolve(Tag(tags, checkout ? "pool" : "pool.name"), checkout);
        lock (pool)
        {
            var window = pool.Current;
            switch (instrument.Name)
            {
                case Create: window.Create.Record(seconds); break;
                case Command: window.Command.Record(seconds); break;
                case Checkout:
                    window.Checkout.Record(seconds);
                    switch (Tag(tags, "outcome"))
                    {
                        case "ok": break;
                        case "timeout": window.Timeouts++; break;
                        case "53300": window.TooMany++; break;
                        case "57P03": window.Unavailable++; break;
                        case "cancelled": window.Cancelled++; break;
                        default: window.OtherFailures++; break;
                    }
                    break;
            }
        }
    }

    // Serialize timer and manual snapshots. Database callbacks never take the collection lock.
    internal void Collect(bool publish)
    {
        lock (collection)
        {
            if (!disabled && Volatile.Read(ref disposed) == 0) CollectWindow(publish);
        }
    }

    // Detach each window before exporting so a slow exporter never holds a pool lock.
    private void CollectWindow(bool publish)
    {
        foreach (var pool in pools) pool.Used = pool.Idle = pool.Limit = null;
        listener.RecordObservableInstruments();
        var now = Stopwatch.GetTimestamp();
        var elapsed = (long)Stopwatch.GetElapsedTime(windowStart, now).TotalMilliseconds;
        if (publish) windowStart = now;

        foreach (var pool in pools)
        {
            Window window;
            int pending;
            lock (pool)
            {
                window = pool.Current;
                if (pool.Used is { } used)
                {
                    window.Polls++;
                    window.PeakUsed = Math.Max(window.PeakUsed, used);
                }
                if (!publish) continue;
                pending = pool.Waiting;
                pool.Current = new Window { PeakPending = pending };
            }
            if (window.HasData) Publish(pool, window, pending, elapsed);
        }
    }

    private void Publish(Pool pool, Window window, int pending, long elapsed)
    {
        using var operation = operations.Begin("Database.Pool", OperationFields.Of(
            ("Pool", pool.Label), ("Revision", DispatcherReadiness.Revision), ("StartedMs", started), ("WindowMs", elapsed),
            ("Min", pool.Minimum), ("Max", pool.Limit), ("Used", pool.Used), ("Idle", pool.Idle),
            ("Polls", window.Polls), ("PeakUsed", window.Polls > 0 ? window.PeakUsed : null),
            ("Pending", pending), ("PeakPending", window.PeakPending), ("Unpaired", window.Unpaired),
            ("PoolTimeouts", window.PoolTimeouts), ("CommandFailures", window.CommandFailures),
            ("Timeouts", window.Timeouts), ("Cancelled", window.Cancelled), ("TooMany", window.TooMany),
            ("Unavailable", window.Unavailable), ("OtherFailures", window.OtherFailures)), forceNew: true);
        window.Checkout.Export("Pool.Checkout");
        window.Wait.Export("Pool.Wait");
        window.Create.Export("Pool.Create");
        window.Command.Export("Pool.Command");
        operation.Complete();
    }

    private sealed class Pool(string label, int? minimum)
    {
        public string Label { get; } = label;
        public int? Minimum { get; } = minimum;
        public long? Used, Idle, Limit;
        public int Waiting;
        public Window Current = new();
    }

    private sealed class Window
    {
        public readonly Distribution Checkout = new(), Wait = new(), Create = new(), Command = new();
        public int Polls, PeakPending;
        public long PeakUsed, Unpaired, PoolTimeouts, CommandFailures, Timeouts, Cancelled, TooMany, Unavailable, OtherFailures;

        public bool HasData => Polls > 0 || PeakPending > 0 || Unpaired + PoolTimeouts + CommandFailures > 0 ||
            Checkout.Count + Wait.Count + Create.Count + Command.Count > 0;
    }

    // Eight buckets per power of two, exact through 15 microseconds. Fixed memory regardless of
    // traffic. Percentiles use nearest-rank bucket ceilings capped at the actual observed maximum.
    private sealed class Distribution
    {
        private readonly long[] buckets = new long[64 * 8];
        private long maximum;
        public long Count { get; private set; }

        public void Record(double seconds)
        {
            var us = (long)Math.Round(seconds * 1_000_000);
            var shift = Math.Max(0, BitOperations.Log2((ulong)us) - 3);
            buckets[shift * 8 + (int)(us >> shift)]++;
            maximum = Math.Max(maximum, us);
            Count++;
        }

        private long Percentile(int percent)
        {
            var rank = (Count * percent + 99) / 100;
            for (var i = 0; i < buckets.Length; i++)
            {
                rank -= buckets[i];
                if (rank > 0) continue;
                var shift = Math.Max(0, i / 8 - 1);
                var upper = ((long)(i - shift * 8 + 1) << shift) - 1;
                return Math.Min(upper, maximum);
            }
            return maximum;
        }

        public void Export(string title)
        {
            if (Count > 0)
                OperationLog.Event(title, ("Samples", Count), ("MaxUs", maximum),
                    ("P95Us", Percentile(95)), ("P99Us", Percentile(99)));
        }
    }
}
