using GraphQL;
using GraphQL.Client.Abstractions;
using GraphQL.Client.Http;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Sengoku.Observability;
using SengokuProvider.Library.Models.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace SengokuProvider.Library.Services.Common;

/// <summary>Coordinates all service credentials under one budget. Sessions own their outgoing authorization.</summary>
public class RequestThrottler : IDisposable
{
    // Standalone clients retain the existing rolling window during the staged rollout.
    private const int MaximumRequestsPerMinute = 80;
    private static readonly AsyncLocal<RequestPriority> Priority = new();
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RotationDelay = TimeSpan.FromSeconds(5);
    private readonly Lock _gate = new();
    private readonly Queue<long> _starts = new(MaximumRequestsPerMinute);
    private readonly int _requestsPerMinute = MaximumRequestsPerMinute;
    private readonly TimeProvider _clock;
    private readonly string[] _tokens;
    private readonly PostgresRequestScheduler? _scheduler;
    private long _pauseStart;
    private TimeSpan _pause;

    public RequestThrottler(IConfiguration config) : this(config, TimeProvider.System) { }

    public RequestThrottler(IConfiguration config, TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        // Legacy standalone clients can supply their own pool. Hosting a second
        // provider must never clear another host's credentials or rotation state.
        if (config == null)
        {
            lock (BearerConstants.TokenQueue)
                _tokens = BearerConstants.TokenQueue.Where(token => !string.IsNullOrWhiteSpace(token)).Distinct(StringComparer.Ordinal).ToArray();
            return;
        }

        var limit = config.GetSection("GraphQLSettings").GetChildren()
            .FirstOrDefault(item => item.Key.Equals("RequestsPerMinute", StringComparison.OrdinalIgnoreCase));
        if (limit != null && (limit.GetChildren().Any() ||
            !int.TryParse(limit.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _requestsPerMinute) ||
            _requestsPerMinute is < 1 or > MaximumRequestsPerMinute))
            throw new InvalidOperationException($"GraphQLSettings:RequestsPerMinute must be an integer from 1 to {MaximumRequestsPerMinute}.");

        _scheduler = PostgresRequestScheduler.Create(config, clock, limit is null ? null : _requestsPerMinute);
        var section = config.GetSection("GraphQLSettings:Bearer");
        _tokens = section.GetChildren().Select(item => item.Value)
            .OfType<string>().Where(token => !string.IsNullOrWhiteSpace(token)).Distinct(StringComparer.Ordinal).ToArray();
        if (_tokens.Length == 0 && !string.IsNullOrWhiteSpace(section.Value)) _tokens = [section.Value];
    }

    public static RequestPriority CurrentPriority => Priority.Value;

    // Set only at trusted operation boundaries. A scoped service may serve both
    // scheduled and interactive operations, so resolve priority on every send.
    public static IDisposable UsePriority(RequestPriority priority)
    {
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        var scope = new PriorityScope(Priority.Value);
        Priority.Value = priority;
        return scope;
    }

    private sealed class PriorityScope(RequestPriority previous) : IDisposable
    {
        public void Dispose() => Priority.Value = previous;
    }

    public void Dispose() => _scheduler?.Dispose();

    public Session CreateSession(GraphQLHttpClient client, string? preferredToken = null) =>
        new(this, client, !string.IsNullOrWhiteSpace(preferredToken) ? preferredToken :
            client.HttpClient.DefaultRequestHeaders.Authorization?.Parameter ?? _tokens.FirstOrDefault());

    public Task WaitIfPaused() => WaitIfPaused(CancellationToken.None);

    public Task WaitIfPaused(CancellationToken cancellationToken) => WaitForPermit(false, cancellationToken);

    internal bool IsPaused
    {
        get
        {
            lock (_gate) return _pause > _clock.GetElapsedTime(_pauseStart);
        }
    }

    // Retained for direct clients. Rotation now belongs to a session, never to mutable HttpClient defaults.
    public Task PauseRequests(GraphQLHttpClient currentClient, IReadOnlySet<string>? exhaustedTokens = null)
    {
        ArgumentNullException.ThrowIfNull(currentClient);
        Pause(RotationDelay);
        return WaitIfPaused();
    }

    private void Pause(TimeSpan duration)
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_pause - _clock.GetElapsedTime(_pauseStart, now) >= duration) return;
            _pauseStart = now;
            _pause = duration;
        }
    }

    private async Task Admit(RequestPriority priority, CancellationToken ct)
    {
        var started = _clock.GetTimestamp();
        var outcome = "Rejected";
        OperationLog.Event("Startgg.Requested", ("Priority", priority));
        try
        {
            if (_scheduler == null)
                await WaitForPermit(true, ct);
            else
                await _scheduler.Acquire(priority, this, ct);
            ct.ThrowIfCancellationRequested();
            outcome = "Granted";
        }
        catch (OperationCanceledException)
        {
            outcome = "Cancelled";
            throw;
        }
        finally
        {
            OperationLog.Event("Startgg.Admission", ("Priority", priority), ("Outcome", outcome),
                ("WaitMs", _clock.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private async Task RateLimited(RequestPriority priority, TimeSpan? requested)
    {
        var duration = requested > TimeSpan.Zero ? requested.Value : TimeSpan.FromSeconds(1);
        Pause(duration);
        OperationLog.Event("Startgg.Throttled", ("Priority", priority), ("HttpStatusCode", 429),
            ("RetryAfterMs", duration.TotalMilliseconds));
        if (_scheduler == null) return;
        try { await _scheduler.Pause(duration); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            // Preserve the upstream exception and local cooldown. Subsequent
            // requests still require successful admission through PostgreSQL.
            OperationLog.Event("Startgg.Cooldown", ("Outcome", "PublishFailed"));
        }
    }

    private async Task WaitForPermit(bool reserve, CancellationToken cancellationToken)
    {
        var started = _clock.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan wait;
            lock (_gate)
            {
                var now = _clock.GetTimestamp();
                wait = _pause - _clock.GetElapsedTime(_pauseStart, now);
                if (reserve)
                {
                    while (_starts.TryPeek(out var first) && _clock.GetElapsedTime(first, now) >= Window)
                        _starts.Dequeue();
                    if (_starts.Count >= _requestsPerMinute)
                    {
                        var budgetDelay = Window - _clock.GetElapsedTime(_starts.Peek(), now);
                        if (budgetDelay > wait) wait = budgetDelay;
                    }
                }
                if (wait <= TimeSpan.Zero)
                {
                    if (reserve) _starts.Enqueue(now);
                    return;
                }
            }
            // Even overlapping cooldowns must not park one callback indefinitely.
            var remaining = Window - _clock.GetElapsedTime(started, _clock.GetTimestamp());
            if (wait > Window || remaining <= TimeSpan.Zero)
                throw new HttpRequestException("Start.gg requested an extended cooldown.", null, HttpStatusCode.TooManyRequests);
            if (wait > remaining) wait = remaining;
            await Task.Delay(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, _clock, cancellationToken);
        }
    }

    public sealed class Session
    {
        private readonly RequestThrottler _owner;
        private readonly GraphQLHttpClient _client;
        private string? _token;

        internal Session(RequestThrottler owner, GraphQLHttpClient client, string? token)
        {
            _owner = owner;
            _client = client;
            _token = token;
        }

        public async Task<GraphQLResponse<T>> SendQueryAsync<T>(GraphQLRequest request, CancellationToken cancellationToken = default)
        {
            var priority = CurrentPriority;
            await _owner.Admit(priority, cancellationToken);
            var token = Volatile.Read(ref _token);
            try
            {
                var outgoing = token == null ? request : new AuthenticatedRequest(request, token);
                return await _client.SendQueryAsync<T>(outgoing, cancellationToken);
            }
            catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = ex.ResponseHeaders?.RetryAfter;
                var requested = retry?.Delta ?? retry?.Date - _owner._clock.GetUtcNow();
                await _owner.RateLimited(priority, requested);
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await _owner.RateLimited(priority, null);
                throw;
            }
        }

        public async Task<bool> PauseRequests(HashSet<string>? exhaustedTokens = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = Volatile.Read(ref _token);
            if (current != null) exhaustedTokens?.Add(current);
            var next = _owner._tokens.FirstOrDefault(candidate => candidate != current && exhaustedTokens?.Contains(candidate) != true);
            _owner.Pause(RotationDelay);
            await _owner.WaitIfPaused(cancellationToken);
            if (next == null) return false;
            Volatile.Write(ref _token, next);
            return true;
        }

        private sealed class AuthenticatedRequest(GraphQLRequest request, string token) : GraphQLHttpRequest(request)
        {
            public override HttpRequestMessage ToHttpRequestMessage(GraphQLHttpClientOptions options, IGraphQLJsonSerializer serializer)
            {
                var authorization = new AuthenticationHeaderValue("Bearer", token);
                var message = base.ToHttpRequestMessage(options, serializer);
                message.Headers.Authorization = authorization;
                return message;
            }
        }
    }
}
