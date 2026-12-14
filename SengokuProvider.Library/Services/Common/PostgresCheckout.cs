using System.Diagnostics;
using System.Diagnostics.Metrics;
using Npgsql;

namespace SengokuProvider.Library.Services.Common;

/// <summary>Time explicit opens without changing connection ownership or retry semantics.</summary>
public static class PostgresCheckout
{
    public const string BracketRunner = "bracket-runner";
    public const string LeagueScoring = "league-scoring";
    public const string Customer = "customer";

    private static readonly Meter Meter = new("Sengoku.PostgreSQL");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("sengoku.checkout.duration", "s");

    public static Task OpenMeasuredAsync(this NpgsqlConnection connection, CancellationToken ct = default) =>
        Duration.Enabled ? Open(connection, "main", ct) : connection.OpenAsync(ct);

    internal static Task OpenMeasuredSchedulerAsync(this NpgsqlConnection connection, CancellationToken ct) =>
        Duration.Enabled ? Open(connection, "scheduler", ct) : connection.OpenAsync(ct);

    public static ValueTask<NpgsqlConnection> OpenMeasuredConnectionAsync(this NpgsqlDataSource source, string pool, CancellationToken ct = default) =>
        Duration.Enabled ? Open(source, pool, ct) : source.OpenConnectionAsync(ct);

    private static async Task Open(NpgsqlConnection connection, string pool, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        try { await connection.OpenAsync(ct).ConfigureAwait(false); }
        catch (Exception error)
        {
            Record(start, pool, error);
            throw;
        }
        Record(start, pool, null);
    }

    private static async ValueTask<NpgsqlConnection> Open(NpgsqlDataSource source, string pool, CancellationToken ct)
    {
        if (pool is not (BracketRunner or LeagueScoring or Customer)) pool = "unknown";
        var start = Stopwatch.GetTimestamp();
        NpgsqlConnection connection;
        try { connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false); }
        catch (Exception error)
        {
            Record(start, pool, error);
            throw;
        }
        Record(start, pool, null);
        return connection;
    }

    internal static string Classify(Exception? error) => error switch
    {
        null => "ok",
        OperationCanceledException => "cancelled",
        PostgresException { SqlState: PostgresErrorCodes.TooManyConnections } => "53300",
        PostgresException { SqlState: PostgresErrorCodes.CannotConnectNow } => "57P03",
        TimeoutException or NpgsqlException { InnerException: TimeoutException } => "timeout",
        _ => "other"
    };

    private static void Record(long start, string pool, Exception? error)
    {
        try
        {
            Duration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds,
                new KeyValuePair<string, object?>("pool", pool), new KeyValuePair<string, object?>("outcome", Classify(error)));
        }
        catch (Exception)
        {
            // A misbehaving listener must never leak a successful lease or mask the original error.
        }
    }
}
