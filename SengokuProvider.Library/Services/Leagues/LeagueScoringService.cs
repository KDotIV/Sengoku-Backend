using System.Text.Json;
using System.Globalization;
using System.Security.Claims;
using Npgsql;
using NpgsqlTypes;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Common;

namespace SengokuProvider.Library.Services.Leagues;

public interface ILeagueScoringService
{
    Task<LeagueStandingsResponse?> GetAsync(int leagueId, CancellationToken ct = default);
    Task<UpdateLeaderboardResponse> RecalculateAsync(int[] leagueIds, CancellationToken ct = default);
    Task<LeagueScoringRefreshOutcome> RefreshAsync(PendingLeagueScoring job, CancellationToken ct = default);
    Task<IReadOnlyList<PendingLeagueScoring>> GetPendingLeagueIdsAsync(int limit, CancellationToken ct = default);
    Task DeferAsync(int leagueId, long expectedSourceVersion, string reason, CancellationToken ct = default);
}

public sealed record PendingLeagueScoring(int LeagueId, long SourceVersion);
public sealed record LeagueScoringRefreshOutcome(string Status, string? Reason = null, string? SqlState = null);

// The PostgreSQL functions own canonical selection, locking and atomic publication. The
// data source is owned by DI, so requests never create or dispose an independent pool.
public sealed class LeagueScoringService(NpgsqlDataSource source) : ILeagueScoringService
{
    private const int MaxTransactionAttempts = 3;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<LeagueStandingsResponse?> GetAsync(int leagueId, CancellationToken ct = default)
    {
        if (leagueId <= 0) throw new ArgumentException("The league ID must be positive.", nameof(leagueId));
        try
        {
            await using var command = source.CreateCommand("SELECT league_standings_get(@leagueId)::text");
            command.Parameters.AddWithValue("leagueId", leagueId);
            var json = await command.ExecuteScalarAsync(ct);
            return json is null or DBNull ? null : Deserialize<LeagueStandingsResponse>((string)json);
        }
        catch (PostgresException error) when (MapDatabaseError(error) is { } mapped) { throw mapped; }
        catch (NpgsqlException error) when (error.IsTransient)
        {
            throw new LeagueScoringUnavailableException("League standings are temporarily unavailable.", error);
        }
    }

    public async Task<UpdateLeaderboardResponse> RecalculateAsync(int[] leagueIds, CancellationToken ct = default)
    {
        if (leagueIds is not { Length: > 0 } || leagueIds.Any(id => id <= 0))
            throw new ArgumentException("Provide a nonempty list of positive league IDs.", nameof(leagueIds));
        var orderedIds = leagueIds.Distinct().Order().ToArray();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await source.OpenMeasuredConnectionAsync(PostgresCheckout.LeagueScoring, ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await using var command = new NpgsqlCommand("SELECT league_standings_publish(@leagueIds)::text", connection, transaction);
                command.Parameters.AddWithValue("leagueIds", NpgsqlDbType.Array | NpgsqlDbType.Integer, orderedIds);
                var json = await command.ExecuteScalarAsync(ct);
                var result = Deserialize<UpdateLeaderboardResponse>(json as string
                    ?? throw new InvalidOperationException("The league publication returned no result."));
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                // These errors guarantee rollback. Transport/commit acknowledgement loss is
                // deliberately not retried here; a later explicit call uses publication no-op semantics.
                if (attempt == MaxTransactionAttempts)
                    throw new LeagueScoringUnavailableException("League scoring is busy. Retry the request.", error);
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), ct);
            }
            catch (PostgresException error) when (MapDatabaseError(error) is { } mapped) { throw mapped; }
            catch (NpgsqlException error) when (error.IsTransient)
            {
                throw new LeagueScoringUnavailableException("League scoring is temporarily unavailable. Check the published standings before retrying.", error);
            }
        }
    }

    public async Task<LeagueScoringRefreshOutcome> RefreshAsync(PendingLeagueScoring job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.LeagueId <= 0 || job.SourceVersion < 0) throw new ArgumentException("Provide a valid pending league scoring job.", nameof(job));
        try
        {
            // The background-only function rechecks eligibility while holding the state lock.
            // It commits publication or its classified failure/backoff together, so replicas
            // cannot exceed the attempt limit using candidates read before another deferral.
            await using var command = source.CreateCommand("SELECT league_standings_refresh(@leagueId, @expectedSourceVersion)::text");
            command.Parameters.AddWithValue("leagueId", job.LeagueId);
            command.Parameters.AddWithValue("expectedSourceVersion", job.SourceVersion);
            var json = await command.ExecuteScalarAsync(ct);
            var result = Deserialize<LeagueScoringRefreshOutcome>(json as string
                ?? throw new InvalidOperationException("The league refresh returned no result."));
            if (result.Status is not ("published" or "skipped" or "deferred") ||
                (result.Status == "deferred" && result.Reason is not ("conflict" or "overflow" or "unavailable" or "unexpected")))
                throw new InvalidOperationException("The league refresh returned an unknown outcome.");
            return result;
        }
        catch (NpgsqlException error) when (error.IsTransient)
        {
            // A transport error can lose the acknowledgement of a committed publication.
            // Do not replay it here; subsequent work and version-fenced deferral reconcile it.
            throw new LeagueScoringUnavailableException("League scoring refresh is temporarily unavailable.", error);
        }
    }

    public async Task<IReadOnlyList<PendingLeagueScoring>> GetPendingLeagueIdsAsync(int limit, CancellationToken ct = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "The batch size must be between 1 and 100.");
        await using var command = source.CreateCommand("SELECT * FROM league_standings_pending(@limit)");
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var leagueIds = new List<PendingLeagueScoring>();
        while (await reader.ReadAsync(ct)) leagueIds.Add(new(reader.GetInt32(0), reader.GetInt64(1)));
        return leagueIds;
    }

    public async Task DeferAsync(int leagueId, long expectedSourceVersion, string reason, CancellationToken ct = default)
    {
        if (leagueId <= 0) throw new ArgumentOutOfRangeException(nameof(leagueId));
        if (reason is not ("conflict" or "overflow" or "unavailable" or "unexpected"))
            throw new ArgumentException("Use a safe scoring failure code.", nameof(reason));
        await using var command = source.CreateCommand("SELECT league_standings_defer(@leagueId, @expectedSourceVersion, @reason)");
        command.Parameters.AddWithValue("leagueId", leagueId);
        command.Parameters.AddWithValue("expectedSourceVersion", expectedSourceVersion);
        command.Parameters.AddWithValue("reason", reason);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions)
        ?? throw new InvalidOperationException("The league publication returned invalid data.");

    private static Exception? MapDatabaseError(PostgresException error) => error.SqlState switch
    {
        PostgresErrorCodes.InvalidParameterValue => new ArgumentException("Provide a nonempty list of positive league IDs.", error),
        PostgresErrorCodes.NoDataFound => new LeagueScoringNotFoundException("One or more requested leagues do not exist.", error),
        "SG409" => new LeagueScoringConflictException("A league contains conflicting current results. Resolve the source results before publishing.", error),
        PostgresErrorCodes.NumericValueOutOfRange => new LeagueScoringConflictException("A league score exceeds the supported numeric range. No standings were published.", error),
        _ => null
    };
}

public sealed class LeagueScoringNotFoundException(string message, Exception? inner = null) : Exception(message, inner);
public sealed class LeagueScoringConflictException(string message, Exception? inner = null) : Exception(message, inner);
public sealed class LeagueScoringUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public static class LeagueScoringAdministrator
{
    public static bool TryResolve(ClaimsPrincipal principal, out int userId)
    {
        userId = 0;
        var claims = principal.FindAll(ClaimTypes.NameIdentifier).ToArray();
        return principal.Identity?.IsAuthenticated == true && principal.IsInRole("Admin") && claims.Length == 1 &&
            int.TryParse(claims[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out userId) && userId > 0;
    }
}
