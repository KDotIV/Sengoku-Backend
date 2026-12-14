using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Newtonsoft.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Common.Interfaces;
using SengokuProvider.Library.Services.Events;
using SengokuDispatcher.Library.Models.Messaging;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Services.Players;

public sealed class PlayerIntakeService : IPlayerIntakeService
{
    private const int MaxAllocationAttempts = 32;
    private readonly string _connectionString;
    private readonly IConfiguration _config;
    private readonly IAzureBusApiService _azureBusApiService;

    // Existing package consumers can keep the original constructor while registrations
    // in both hosts avoid building query services that the writer no longer needs.
    public PlayerIntakeService(string connectionString, ICommonDatabaseService commonDatabaseService,
        IEventQueryService eventQueryService, IConfiguration config, IAzureBusApiService azureBusApiService)
        : this(connectionString, config, azureBusApiService) { }

    public PlayerIntakeService(string connectionString, IConfiguration config, IAzureBusApiService azureBusApiService)
    {
        _connectionString = connectionString;
        _config = config;
        _azureBusApiService = azureBusApiService;
    }
    public async Task<PlayerOnboardResult> SaveVictoryPathData(BracketVictoryPathData processedData)
    {
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenMeasuredAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var result = await SaveVictoryPathData(processedData, connection, transaction);
            await transaction.CommitAsync();
            OperationLog.Event("Database.Committed", ("Committed", true));
            return result;
        }
        catch (NpgsqlException ex)
        {
            OperationLog.Failure(ex);
            var message = $"Database error while committing bracket path for tournament {processedData?.TournamentLinkID} (SQLSTATE {ex.SqlState}): {ex.Message}";
            Console.Error.WriteLine($"{message}{Environment.NewLine}{ex}");
            throw new ApplicationException(message, ex);
        }
        catch (Exception ex)
        {
            OperationLog.Failure(ex);
            Console.Error.WriteLine($"Error while committing bracket path for tournament {processedData?.TournamentLinkID}: {ex}");
            throw;
        }
    }
    public async Task<PlayerOnboardResult> SaveVictoryPathData(BracketVictoryPathData data,
        NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        try
        {
            if (data?.EntrantSetCards == null || data.PlayerTournamentCard.PlayerID <= 0 ||
                data.EntrantSetCards.Any(x => x.PlayerOneID <= 0 || x.PlayerTwoID <= 0 || string.IsNullOrWhiteSpace(x.SetID)))
                throw new ArgumentException("Cannot save incomplete bracket data.");

            var matchupKeys = data.EntrantSetCards.Select(x => x.SetID).Distinct().Order(StringComparer.Ordinal).ToArray();
            // Also protects callers outside the checkpoint workflow. A retry must reuse
            // the existing path rather than allocate another random primary key.

            var identity = $"{data.TournamentLinkID}:{data.PlayerTournamentCard.PlayerID}:{data.BracketId}:{data.RoundNum}";
            await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended(@identity, 1))", new { identity }, transaction);
            // Checkpoint SetID is a logical matchup key, not a database integer ID.
            // Allocate the mapping in the same transaction as the sets and path.

            await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(728349104)", transaction: transaction);
            var setIdSequence = await connection.ExecuteScalarAsync<string>(
                "SELECT COALESCE(pg_get_serial_sequence('tournament_sets', 'id'), 'bracket_matchup_set_id_seq')", transaction: transaction);
            var setIdsByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var key in matchupKeys)
            {
                var mappedId = await connection.QuerySingleOrDefaultAsync<int?>(
                    "SELECT set_id FROM bracket_matchup_keys WHERE matchup_key = @key", new { key }, transaction);
                if (mappedId == null)
                {
                    int candidate;
                    bool occupied;
                    do
                    {
                        candidate = await connection.ExecuteScalarAsync<int>("SELECT nextval(CAST(@setIdSequence AS regclass))", new { setIdSequence }, transaction);
                        // Existing sets may predate this mapping. Never overwrite one
                        // merely because the new sequence allocated its integer ID.

                        occupied = await connection.ExecuteScalarAsync<bool>("""
                            SELECT EXISTS(SELECT 1 FROM tournament_sets WHERE id::text = @idText)
                                OR EXISTS(SELECT 1 FROM bracket_matchup_keys WHERE set_id = @candidate)
                            """, new { candidate, idText = candidate.ToString(CultureInfo.InvariantCulture) }, transaction);
                    } while (occupied);
                    await connection.ExecuteAsync("INSERT INTO bracket_matchup_keys (matchup_key, set_id) VALUES (@key, @candidate)",
                        new { key, candidate }, transaction);
                    mappedId = candidate;
                }
                setIdsByKey.Add(key, mappedId.Value);
            }
            var setIds = data.EntrantSetCards.OrderBy(x => x.PathStep).Select(x => setIdsByKey[x.SetID]).Distinct().ToArray(); // Npgsql binds this as integer[].
            var existing = await connection.QuerySingleOrDefaultAsync<int?>("""
                SELECT id FROM bracket_paths
                WHERE tournament_link = @TournamentLinkID AND player_id = @PlayerID
                    AND ((CAST(@BracketId AS integer) IS NOT NULL AND bracket_id = @BracketId)
                        OR (CAST(@BracketId AS integer) IS NULL AND bracket_id IS NULL AND round_num = @RoundNum AND set_ids @> @setIds AND set_ids <@ @setIds))
                ORDER BY id LIMIT 1
                """, new { data.TournamentLinkID, data.PlayerTournamentCard.PlayerID, data.BracketId, data.RoundNum, setIds }, transaction);

            foreach (var card in data.EntrantSetCards.DistinctBy(x => x.SetID))
                await connection.ExecuteAsync("""
                    INSERT INTO tournament_sets (id, playerone_id, playerone_name, playertwo_id, playertwo_name, last_updated, entrantone_id, entranttwo_id, tournament_link, path_step, path_set_id)
                    OVERRIDING SYSTEM VALUE
                    VALUES (@SetID, @PlayerOneID, @EntrantOneName, @PlayerTwoID, @EntrantTwoName, now(), @EntrantOneID, @EntrantTwoID, @TournamentLinkID, @PathStep, @PathSetId)
                    ON CONFLICT (id) DO UPDATE SET playerone_id = EXCLUDED.playerone_id,
                        playerone_name = EXCLUDED.playerone_name, playertwo_id = EXCLUDED.playertwo_id,
                        playertwo_name = EXCLUDED.playertwo_name, last_updated = now(),
                        entrantone_id = EXCLUDED.entrantone_id, entranttwo_id = EXCLUDED.entranttwo_id,
                        tournament_link = EXCLUDED.tournament_link, path_step = EXCLUDED.path_step, path_set_id = EXCLUDED.path_set_id
                    """, new
                {
                    SetID = setIdsByKey[card.SetID],
                    card.PlayerOneID,
                    card.EntrantOneName,
                    card.PlayerTwoID,
                    card.EntrantTwoName,
                    card.EntrantOneID,
                    card.EntrantTwoID,
                    data.TournamentLinkID,
                    card.PathStep,
                    card.PathSetId
                }, transaction);

            if (existing == null)
            {
                // Serialize random-ID allocation too, avoiding a collision between
                // concurrent saves for different bracket requests.
                await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(728349102)", transaction: transaction);
                int pathId;

                do { pathId = Random.Shared.Next(100000, 1000000); }
                while (await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM bracket_paths WHERE id = @pathId)", new { pathId }, transaction));

                await connection.ExecuteAsync("""
                    INSERT INTO bracket_paths (id, tournament_link, tournament_name, event_link, round_num, player_id, last_updated, set_ids, bracket_id, entrant_id, player_startgg_link)
                    VALUES (@pathId, @TournamentLinkID, @TournamentName, @EventLinkID, @RoundNum, @PlayerID, now(), @setIds, @BracketId, @EntrantID, @PlayerStartggLink)
                    """, new
                {
                    pathId,
                    data.TournamentLinkID,
                    data.TournamentName,
                    data.EventLinkID,
                    data.RoundNum,
                    data.PlayerTournamentCard.PlayerID,
                    data.BracketId,
                    data.PlayerTournamentCard.EntrantID,
                    data.PlayerStartggLink,
                    setIds
                }, transaction);
            }
            else
                await connection.ExecuteAsync("""
                    UPDATE bracket_paths SET set_ids = @setIds, entrant_id = @EntrantID,
                        player_startgg_link = @PlayerStartggLink, last_updated = CURRENT_TIMESTAMP WHERE id = @id
                    """, new { id = existing.Value, setIds, data.PlayerTournamentCard.EntrantID, data.PlayerStartggLink }, transaction);
            return new PlayerOnboardResult
            {
                Response = existing == null ? "Bracket path saved successfully" : "Bracket path already exists",
                Status = "Completed",
                Successful = setIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList()
            };
        }
        catch (NpgsqlException ex)
        {
            OperationLog.Failure(ex);
            var message = $"Database error while saving bracket path for tournament {data?.TournamentLinkID}, player {data?.PlayerTournamentCard?.PlayerID} (SQLSTATE {ex.SqlState}): {ex.Message}";
            Console.Error.WriteLine($"{message}{Environment.NewLine}{ex}");
            throw new ApplicationException(message, ex);
        }
        catch (Exception ex)
        {
            OperationLog.Failure(ex);
            Console.Error.WriteLine($"Error while saving bracket path for tournament {data?.TournamentLinkID}, player {data?.PlayerTournamentCard?.PlayerID}: {ex}");
            throw;
        }
    }
    // Obtain the timestamp before downloading, then release the connection. All hosts
    // use the same clock, even when the older HTTP request finishes last.
    public async Task<DateTime> GetCaptureTimeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenMeasuredAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<DateTime>(
            new CommandDefinition("SELECT clock_timestamp()", cancellationToken: cancellationToken));
    }

    public Task<int> SaveCaptureAsync(List<PlayerData> players, List<PlayerStandingResult> currentStandings, CancellationToken cancellationToken) =>
        SaveBatch(players, currentStandings, historical: false, countPlayers: false, cancellationToken);

    public Task<int> InsertNewPlayerData(List<PlayerData> players) =>
        SaveBatch(players, [], historical: false, countPlayers: true, CancellationToken.None);

    public Task<int> IntakePlayerStandingData(List<PlayerStandingResult> currentStandings) =>
        IntakePlayerStandingData(currentStandings, CancellationToken.None);

    public Task<int> IntakePlayerStandingData(List<PlayerStandingResult> currentStandings, CancellationToken cancellationToken) =>
        SaveBatch([], currentStandings, historical: true, countPlayers: false, cancellationToken);

    private async Task<int> SaveBatch(List<PlayerData> players, List<PlayerStandingResult> currentStandings,
        bool historical, bool countPlayers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(players);
        ArgumentNullException.ThrowIfNull(currentStandings);
        if (players.Count == 0 && currentStandings.Count == 0) return 0;

        var identities = NormalizePlayers(players);
        var results = NormalizeStandings(currentStandings);
        var links = identities.Select(p => p.PlayerLinkID).Concat(results.Select(s => s.PlayerLink))
            .Distinct().Order().ToArray();
        int[] missingParents;
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenMeasuredAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            // Lock in the same order on each writer: tournaments, players, then entrant IDs.
            // Historical work can span multiple tournaments. Validate all references first.
            missingParents = await CheckTournaments(connection, transaction, results, ct);
            if (missingParents.Length == 0)
            {
                var (ids, affected) = await SavePlayers(connection, transaction, identities, links, ct);
                var standingCount = await SaveStandings(connection, transaction, results, ids, ct);
                await transaction.CommitAsync(ct);
                OperationLog.Event("Database.Committed", ("Committed", true));
                return countPlayers ? affected : standingCount;
            }
        }

        // Historical imports may discover previously unknown tournaments. Queue one
        // repair per parent without holding a transaction. This batch is still incomplete.
        if (historical)
        {
            foreach (var parent in missingParents)
            {
                ct.ThrowIfCancellationRequested();
                await RequestTournamentRepair(parent);
            }
        }
        throw new InvalidOperationException("Player standings reference a missing tournament. No changes were saved.");
    }

    private static PlayerData[] NormalizePlayers(List<PlayerData> players)
    {
        if (players.Any(p => p is null || p.PlayerLinkID <= 0 || p.Id < 0 || p.UserLink < 0 ||
            string.IsNullOrWhiteSpace(p.PlayerName) || p.LastUpdate == default || p.LastUpdate.Kind != DateTimeKind.Utc))
            throw new ArgumentException("Incomplete player capture.", nameof(players));

        return players.GroupBy(p => p.PlayerLinkID).OrderBy(g => g.Key).Select(group =>
        {
            var player = group.MaxBy(p => p.UserLink)!;
            if (group.Any(p => p.UserLink > 0 && p.UserLink != player.UserLink ||
                p.PlayerName != player.PlayerName || p.LastUpdate != player.LastUpdate))
                throw new InvalidOperationException("A capture contains conflicting data for one Start.gg player.");
            return player;
        }).ToArray();
    }

    private sealed record Standing(int EntrantId, int PlayerLink, int TournamentId, int ParentId,
        int Placement, int Entrants, bool Active, int Points, DateTime Captured);

    private static Standing[] NormalizeStandings(List<PlayerStandingResult> standings)
    {
        var unique = new Dictionary<int, Standing>();
        foreach (var row in standings)
        {
            if (row?.TournamentLinks is not { EntrantId: > 0, PlayerId: > 0 } identity ||
                row.StandingDetails is not { TournamentId: > 0, EventId: > 0 } details ||
                row.LastUpdated == default || row.LastUpdated.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Incomplete player standing.", nameof(standings));

            var entry = new Standing(identity.EntrantId, identity.PlayerId, details.TournamentId, details.EventId,
                details.Placement, row.EntrantsNum, details.IsActive, details.LeaguePoints, row.LastUpdated);
            if (!unique.TryAdd(entry.EntrantId, entry) && unique[entry.EntrantId] != entry)
                throw new InvalidOperationException("A capture contains conflicting results for one entrant.");
        }
        return unique.Values.OrderBy(s => s.EntrantId).ToArray();
    }

    private static InvalidOperationException RejectCapture(string reason, string message)
    {
        // The worker already correlates the receipt and bracket. Never log player or account identities here.
        OperationLog.Event("PlayerIntake.Rejected", ("ReasonCode", reason));
        return new InvalidOperationException(message);
    }

    private static async Task<int[]> CheckTournaments(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Standing[] standings, CancellationToken ct)
    {
        if (standings.Length == 0) return [];
        var tournaments = standings.Select(s => s.TournamentId).Distinct().ToArray();
        var parents = (await connection.QueryAsync<(int Id, int? Parent)>(new CommandDefinition("""
            SELECT id, event_link FROM tournament_links WHERE id = ANY(@tournaments)
            ORDER BY id FOR UPDATE
            """, new { tournaments }, transaction, cancellationToken: ct))).ToDictionary(t => t.Id, t => t.Parent);
        if (standings.Any(s => parents.TryGetValue(s.TournamentId, out var parent) && parent != s.ParentId))
            throw RejectCapture("TournamentParentConflict", "Standing references a tournament owned by a different parent.");
        return standings.Where(s => !parents.ContainsKey(s.TournamentId)).Select(s => s.ParentId).Distinct().Order().ToArray();
    }

    private static async Task<(Dictionary<int, int> Ids, int Affected)> SavePlayers(
        NpgsqlConnection connection, NpgsqlTransaction transaction, PlayerData[] players, int[] links, CancellationToken ct)
    {
        var known = new Dictionary<int, (int Id, int? User)>();
        async Task Resolve(int[] requested)
        {
            var rows = await connection.QueryAsync<(int Link, int Id, int? User)>(new CommandDefinition("""
                SELECT startgg_link, id, user_link FROM players WHERE startgg_link = ANY(@requested)
                ORDER BY startgg_link FOR UPDATE
                """, new { requested }, transaction, cancellationToken: ct));
            foreach (var row in rows) known.Add(row.Link, (row.Id, row.User));
        }

        await Resolve(links);
        var pending = players.Where(p => !known.ContainsKey(p.PlayerLinkID)).ToArray();
        int affected = 0;
        for (var attempt = 0; pending.Length > 0 && attempt < MaxAllocationAttempts; attempt++)
        {
            // The primary key and unique Start.gg link arbitrate concurrent creation.
            // Resolve the winning ID after each insert. Retry only still-missing links.
            affected += await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO players (id, player_name, startgg_link, last_updated, user_link)
                SELECT id, name, link, captured, NULLIF(owner_id, 0)
                FROM unnest(@ids, @names, @external, @times, @owners) AS src(id,name,link,captured,owner_id)
                ORDER BY link ON CONFLICT DO NOTHING
                """, new
                {
                    ids = pending.Select(p => attempt == 0 && p.Id > 0 ? p.Id : RandomNumberGenerator.GetInt32(100000, 1000000)).ToArray(),
                    names = pending.Select(p => p.PlayerName).ToArray(),
                    external = pending.Select(p => p.PlayerLinkID).ToArray(),
                    times = pending.Select(p => AsTimestamp(p.LastUpdate)).ToArray(),
                    owners = pending.Select(p => p.UserLink).ToArray()
                }, transaction, cancellationToken: ct));
            await Resolve(pending.Select(p => p.PlayerLinkID).ToArray());
            pending = pending.Where(p => !known.ContainsKey(p.PlayerLinkID)).ToArray();
        }

        if (pending.Length > 0) throw RejectCapture("AllocationExhausted", "Unable to allocate a unique local player ID.");
        if (known.Count != links.Length) throw RejectCapture("UnknownPlayer", "Standing references an unknown Start.gg player.");
        if (players.Any(p => p.UserLink > 0 && known[p.PlayerLinkID].User is > 0 && known[p.PlayerLinkID].User != p.UserLink))
            throw RejectCapture("PlayerUserConflict", "Start.gg player already belongs to another user.");

        if (players.Length > 0)
        {
            affected += await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE players AS p
                SET player_name = src.name, last_updated = src.captured,
                    user_link = COALESCE(NULLIF(p.user_link, 0), NULLIF(src.owner_id, 0))
                FROM unnest(@names, @external, @times, @owners) AS src(name,link,captured,owner_id)
                WHERE p.startgg_link = src.link AND (p.last_updated IS NULL OR p.last_updated < src.captured)
                    AND (COALESCE(p.user_link, 0) = 0 OR p.user_link = src.owner_id)
                """, new
                {
                    names = players.Select(p => p.PlayerName).ToArray(),
                    external = players.Select(p => p.PlayerLinkID).ToArray(),
                    times = players.Select(p => AsTimestamp(p.LastUpdate)).ToArray(),
                    owners = players.Select(p => p.UserLink).ToArray()
                }, transaction, cancellationToken: ct));
        }
        return (known.ToDictionary(pair => pair.Key, pair => pair.Value.Id), affected);
    }

    private static async Task<int> SaveStandings(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Standing[] standings, Dictionary<int, int> ids, CancellationToken ct)
    {
        if (standings.Length == 0) return 0;

        var entrants = standings.Select(s => s.EntrantId).ToArray();
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO standings (entrant_id, player_id, tournament_link, placement, entrants_num, active, gained_points, last_updated)
            SELECT * FROM unnest(@entrants, @players, @tournaments, @placements, @counts, @active, @points, @times) AS src
            ORDER BY 1 ON CONFLICT (entrant_id) DO UPDATE
            SET placement = EXCLUDED.placement, entrants_num = EXCLUDED.entrants_num,
                active = EXCLUDED.active, gained_points = EXCLUDED.gained_points, last_updated = EXCLUDED.last_updated
            WHERE standings.player_id = EXCLUDED.player_id AND standings.tournament_link = EXCLUDED.tournament_link
                AND (standings.last_updated IS NULL OR standings.last_updated < EXCLUDED.last_updated)
            """, new
            {
                entrants,
                players = standings.Select(s => ids[s.PlayerLink]).ToArray(),
                tournaments = standings.Select(s => s.TournamentId).ToArray(),
                placements = standings.Select(s => s.Placement).ToArray(),
                counts = standings.Select(s => s.Entrants).ToArray(),
                active = standings.Select(s => s.Active).ToArray(),
                points = standings.Select(s => s.Points).ToArray(),
                times = standings.Select(s => AsTimestamp(s.Captured)).ToArray()
            }, transaction, cancellationToken: ct));

        // ON CONFLICT locks even rows skipped by its WHERE predicate. Disambiguate
        // legitimate stale/replayed captures from attempts to reassign an entrant.
        if (affected < standings.Length)
        {
            var existing = (await connection.QueryAsync<(int Entrant, int Player, int Tournament)>(new CommandDefinition("""
                SELECT entrant_id, player_id, tournament_link FROM standings WHERE entrant_id = ANY(@entrants)
                """, new { entrants }, transaction, cancellationToken: ct))).ToDictionary(s => s.Entrant);
            const string message = "Entrant already belongs to another player or tournament.";
            foreach (var standing in standings)
            {
                if (!existing.TryGetValue(standing.EntrantId, out var row))
                    throw RejectCapture("EntrantMissing", message);
                if (row.Tournament != standing.TournamentId)
                    throw RejectCapture("EntrantTournamentConflict", message);
                if (row.Player != ids[standing.PlayerLink])
                    throw RejectCapture("EntrantPlayerConflict", message);
            }
        }
        return affected;
    }

    // The legacy columns are timestamp without time zone and contain UTC wall time.
    private static DateTime AsTimestamp(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);

    private async Task RequestTournamentRepair(int parent)
    {
        var queue = _config["ServiceBusSettings:eventreceivedqueue"];
        if (string.IsNullOrWhiteSpace(queue)) throw new InvalidOperationException("The event repair queue is not configured.");
        var message = new EventReceivedData
        {
            Command = new LinkTournamentByEventIdCommand { EventLinkId = parent, Topic = CommandRegistry.LinkTournamentByEvent },
            MessagePriority = MessagePriority.SystemIntake
        };
        if (!await _azureBusApiService.SendBatchAsync(queue, JsonConvert.SerializeObject(message, JsonSettings.DefaultSettings)))
            throw new InvalidOperationException("Tournament repair was not accepted.");
    }
}
