using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Sengoku.Observability;

namespace SengokuProvider.Library.Services.Common;

// The numbers are the lane identifiers in private migration 007.
public enum RequestPriority { High = 0, Normal = 1, Background = 2 }

/// <summary>
/// PostgreSQL admits one attempt at a time across hosts. Each process contributes
/// at most one FIFO head per priority, independent of the number of waiting users.
/// The permit gates a start, never the duration of the HTTP request.
/// </summary>
internal sealed class PostgresRequestScheduler : IDisposable
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(1);
    private const int MaxPollMs = 1000; // Ticket leases expire after four seconds.
    private const int CommandSeconds = 3;
    private readonly string _connectionString;
    private readonly TimeProvider _clock;
    private readonly int _rpm, _high, _normal, _background;
    private readonly ConcurrencyLimiter[] _lanes;

    private PostgresRequestScheduler(string connectionString, TimeProvider clock, int rpm, int high, int normal, int background)
    {
        // Never enlist a permit or a cooldown in a caller's transaction.
        _connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false }.ConnectionString;
        _clock = clock;
        (_rpm, _high, _normal, _background) = (rpm, high, normal, background);
        _lanes = [Lane(), Lane(), Lane()];
    }

    private static ConcurrencyLimiter Lane() => new(new ConcurrencyLimiterOptions
    {
        PermitLimit = 1,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        QueueLimit = 32
    });

    public static PostgresRequestScheduler? Create(IConfiguration config, TimeProvider clock, int? configuredRpm)
    {
        var section = config.GetSection("GraphQLSettings").GetChildren()
            .FirstOrDefault(child => child.Key.Equals("SharedScheduler", StringComparison.OrdinalIgnoreCase));
        if (section is null) return null;
        var fields = section.GetChildren().ToDictionary(c => c.Key, StringComparer.OrdinalIgnoreCase);
        string[] allowed = ["Enabled", "High", "Normal", "Background"];
        if (section.Value != null || fields.Keys.Except(allowed, StringComparer.OrdinalIgnoreCase).Any() ||
            fields.Values.Any(c => c.GetChildren().Any()) || !bool.TryParse(section["Enabled"], out var enabled))
            throw new InvalidOperationException("GraphQLSettings:SharedScheduler requires Enabled and optional priority weights.");

        int Weight(string key, int fallback)
        {
            if (!fields.TryGetValue(key, out var field)) return fallback;
            if (int.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is > 0 and < 100)
                return value;
            throw new InvalidOperationException($"GraphQLSettings:SharedScheduler:{key} must be a positive integer below 100.");
        }

        var high = Weight("High", 40);
        var normal = Weight("Normal", 35);
        var background = Weight("Background", 25);
        if (high + normal + background != 100)
            throw new InvalidOperationException("GraphQLSettings:SharedScheduler priority weights must sum to 100.");
        if (!enabled) return null;
        var database = config.GetConnectionString("AlexandriaConnectionString");
        if (string.IsNullOrWhiteSpace(database))
            throw new InvalidOperationException("SharedScheduler requires the Alexandria database.");
        return new PostgresRequestScheduler(database, clock, configuredRpm ?? 70, high, normal, background);
    }

    public async Task Acquire(RequestPriority priority, RequestThrottler owner, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(MaxWait, _clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var ct = lifetime.Token;
        try
        {
            using var head = await _lanes[(int)priority].AcquireAsync(1, ct);
            if (!head.IsAcquired)
                throw new HttpRequestException("Start.gg request queue is full.", null, HttpStatusCode.ServiceUnavailable);

            // A concurrent 429 can establish a pause even if publication fails.
            // Rejoin under the same deadline and never send on a stale permit.
            do
            {
                await owner.WaitIfPaused(ct);
            }
            while (!await TryAcquireTicket(priority, owner, ct));
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Start.gg request queue wait expired.", null, HttpStatusCode.ServiceUnavailable);
        }
    }

    private async Task<bool> TryAcquireTicket(RequestPriority priority, RequestThrottler owner, CancellationToken ct)
    {
        var ticket = Guid.NewGuid();
        var granted = false;
        try
        {
            while (!owner.IsPaused)
            {
                ct.ThrowIfCancellationRequested();
                var delay = await Poll(ticket, priority, ct);
                if (delay == 0)
                {
                    granted = true;
                    ct.ThrowIfCancellationRequested();
                    return !owner.IsPaused;
                }
                if (delay > MaxWait.TotalMilliseconds)
                    throw new HttpRequestException("Start.gg requested an extended cooldown.", null, HttpStatusCode.TooManyRequests);
                // Poll has disposed its connection before any wait begins.
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delay, MaxPollMs)), _clock, ct);
            }
            return false;
        }
        finally
        {
            if (!granted) await Cancel(ticket);
        }
    }

    private async Task<int> Poll(Guid ticket, RequestPriority priority, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenMeasuredSchedulerAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT public.request_scheduler_acquire($1,$2,$3,$4,$5,$6)", db) { CommandTimeout = CommandSeconds };
        command.Parameters.AddWithValue(ticket);
        command.Parameters.AddWithValue((int)priority);
        command.Parameters.AddWithValue(_rpm);
        command.Parameters.AddWithValue(_high);
        command.Parameters.AddWithValue(_normal);
        command.Parameters.AddWithValue(_background);
        return await command.ExecuteScalarAsync(ct) is int delay and >= 0
            ? delay : throw new InvalidOperationException("Invalid shared request budget response.");
    }

    private async Task Cancel(Guid ticket)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Execute("SELECT public.request_scheduler_cancel($1)", ticket, timeout.Token);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            // A crashed caller has the same expiry path. Preserve the original failure.
            OperationLog.Event("Startgg.LeaseCleanup", ("Outcome", "ExpiryPending"));
        }
    }

    public async Task Pause(TimeSpan delay)
    {
        // A 429 belongs to the shared budget even if this caller disconnects.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(CommandSeconds));
        var milliseconds = (int)Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 1, int.MaxValue);
        await Execute("SELECT public.request_scheduler_pause($1)", milliseconds, timeout.Token);
    }

    private async Task Execute(string sql, object value, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenMeasuredSchedulerAsync(ct);
        await using var command = new NpgsqlCommand(sql, db) { CommandTimeout = CommandSeconds };
        command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync(ct);
    }

    public void Dispose()
    {
        foreach (var lane in _lanes) lane.Dispose();
    }
}
