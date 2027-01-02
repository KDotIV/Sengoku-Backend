using Dapper;
using Npgsql;
using NpgsqlTypes;
using System.Diagnostics;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Regions;
using System.Text;
using System.Text.Json;
using System.Globalization;
using Sengoku.Observability;
using SengokuProvider.Library.Services.Common;

namespace SengokuProvider.Library.Services.Events;

public sealed class EventIntakeService : IEventIntakeService
{
    private readonly string _connectionString;
    public EventIntakeService(string connectionString) => _connectionString = connectionString;
    public Task<int> InsertNewTournamentData(int totalSuccess, List<TournamentData> currentBatch) =>
        InsertNewTournamentData(totalSuccess, currentBatch, CancellationToken.None);

    public async Task<int> InsertNewTournamentData(int totalSuccess, List<TournamentData> currentBatch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(currentBatch);
        if (currentBatch.Count == 0) return 0;
        var childIds = new HashSet<int>();
        foreach (var tournament in currentBatch)
        {
            ArgumentNullException.ThrowIfNull(tournament);
            tournament.ValidateForIntake();
            if (!childIds.Add(tournament.Id))
                throw new ArgumentException("Tournament batches cannot contain duplicate child identities.", nameof(currentBatch));
        }

        // Lock overlapping batches in a consistent order. Array binding also avoids the
        // per-statement parameter limit on large multi-page captures.
        var rows = currentBatch.OrderBy(t => t.Id).ToArray();
        var ids = rows.Select(t => t.Id).ToArray();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenMeasuredAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.tournament_links (id,url_slug,game_id,event_link,entrants_num,last_updated,start_time)
            SELECT * FROM unnest(@ids,@slugs,@games,@parents,@entrants,@updates,@starts) ORDER BY 1
            ON CONFLICT (id) DO UPDATE SET url_slug=EXCLUDED.url_slug, game_id=EXCLUDED.game_id,
                event_link=EXCLUDED.event_link, last_updated=EXCLUDED.last_updated,
                entrants_num=EXCLUDED.entrants_num, start_time=EXCLUDED.start_time
            WHERE tournament_links.event_link IS NULL OR tournament_links.event_link=EXCLUDED.event_link
            """, connection, transaction);
        command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("slugs", rows.Select(t => t.UrlSlug).ToArray());
        command.Parameters.AddWithValue("games", rows.Select(t => t.GameId).ToArray());
        command.Parameters.AddWithValue("parents", rows.Select(t => t.EventId).ToArray());
        command.Parameters.AddWithValue("entrants", rows.Select(t => t.EntrantsNum).ToArray());
        command.Parameters.AddWithValue("updates", rows.Select(t => t.LastUpdated).ToArray());
        command.Parameters.AddWithValue("starts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz,
            rows.Select(t => t.StartTimeUtc).ToArray());
        var written = await command.ExecuteNonQueryAsync(cancellationToken);
        if (written != rows.Length)
            throw new ArgumentException("A child tournament already belongs to another parent.", nameof(currentBatch));

        var jobs = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT public.player_intake_enqueue(@ids, @parent)",
            new { ids, parent = Activity.Current?.Id }, transaction, cancellationToken: cancellationToken));
        if (jobs != written) throw new InvalidOperationException("Player work was not durably recorded for every child.");
        await transaction.CommitAsync(cancellationToken);
        OperationLog.Event("Database.Committed", ("Committed", true), ("ItemCount", written));
        return written;
    }
    public async Task<int> InsertNewAddressData(List<AddressData> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count == 0) return 0;
        if (data.Count > 1000) throw new ArgumentException("Address batches cannot exceed 1000 records.", nameof(data));
        foreach (var address in data) EventCatalogEntry.ValidateAddress(address);
        var payload = JsonSerializer.Serialize(data.Select(address => new
        {
            address = address.Address!.Trim(), latitude = address.Latitude, longitude = address.Longitude
        }));
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenMeasuredAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT ordinal, address_id, created FROM public.event_catalog_resolve_addresses(@records)", connection, transaction);
        command.Parameters.AddWithValue("records", NpgsqlDbType.Jsonb, payload);
        var resolved = new List<(int Ordinal, int Id, bool Created)>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) resolved.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetBoolean(2)));
        if (resolved.Count != data.Count || resolved.Any(x => x.Ordinal < 0 || x.Ordinal >= data.Count || x.Id <= 0) ||
            resolved.Select(x => x.Ordinal).Distinct().Count() != data.Count)
            throw new InvalidOperationException("Address resolution returned an incomplete result.");
        await transaction.CommitAsync();
        foreach (var row in resolved) data[row.Ordinal].Id = row.Id;
        OperationLog.Event("Database.Committed", ("Committed", true));
        return resolved.Count(x => x.Created);
    }
    public async Task<OnlineEventCatalogIntakeResult> InsertOnlineEventCatalogData(IReadOnlyList<EventCatalogEntry> data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        foreach (var capture in data)
        {
            ArgumentNullException.ThrowIfNull(capture);
            capture.ValidateOnline();
        }

        // Migration 005 resolves venues only when supplied and supports online-only rows.
        var result = await InsertEventCatalogData(data, cancellationToken);
        return new OnlineEventCatalogIntakeResult(result.Events);
    }
    public async Task<EventCatalogIntakeResult> InsertEventCatalogData(
        IReadOnlyList<EventCatalogEntry> data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count == 0) return new(0, 0);
        if (data.Count > 1000) throw new ArgumentException("Catalog batches cannot exceed 1000 records.", nameof(data));

        foreach (var capture in data) { ArgumentNullException.ThrowIfNull(capture); capture.Validate(); }

        var ids = data.Select(x => x.Event.LinkID).ToArray();
        if (ids.Distinct().Count() != data.Count)
            throw new ArgumentException("Catalog batches cannot contain duplicate parent identities.", nameof(data));

        var payload = JsonSerializer.Serialize(data.Select(capture => new
        {
            link_id = capture.Event.LinkID, event_name = capture.Event.EventName,
            event_description = capture.Event.EventDescription,
            region = EventCatalogEntry.UsesUnmappedVenueCountry(capture.Event.CountryCode) ? null : capture.Event.Region,
            start_time = JsonUtcClock(capture.Event.StartTime), end_time = JsonUtcClock(capture.Event.EndTime),
            closing_registration_date = JsonUtcClock(capture.Event.ClosingRegistration),
            registration_open = capture.Event.IsRegistrationOpen, online_tournament = capture.Event.IsOnline,
            has_offline_events = capture.Event.HasOfflineEvents, url_slug = capture.Event.UrlSlug,
            last_updated = JsonUtcClock(capture.Event.LastUpdate), city = capture.Event.City,
            addr_state = capture.Event.AddrState, country_code = capture.Event.CountryCode,
            address = capture.Address?.Address?.Trim(), latitude = capture.Address?.Latitude, longitude = capture.Address?.Longitude
        }));

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenMeasuredAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Serialize concurrent first inserts and moves before reading old geography.
        // Use a separate two-key namespace so 005 still locks addresses before parents.
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT pg_advisory_xact_lock(hashtext('sengoku.catalog.geography'), link_id)
            FROM unnest(@ids) AS parent(link_id) ORDER BY link_id
            """, new { ids }, transaction, cancellationToken: cancellationToken));
        var previous = (await connection.QueryAsync<(int Link, string? Country, int? Address)>(new CommandDefinition(
            "SELECT link_id, country_code, address_id FROM public.events WHERE link_id = ANY(@ids)",
            new { ids }, transaction, cancellationToken: cancellationToken))).ToDictionary(x => x.Link);

        await using var command = new NpgsqlCommand(
            "SELECT events_written, addresses_created FROM public.event_catalog_intake(@records)", connection, transaction);
        command.Parameters.AddWithValue("records", NpgsqlDbType.Jsonb, payload);
        EventCatalogIntakeResult result;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Catalog persistence returned no result.");
            result = new EventCatalogIntakeResult(reader.GetInt32(0), reader.GetInt32(1));
            if (result.Events != data.Count || await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Catalog persistence returned an incomplete result.");
        }
        await CheckVenueCountries(connection, transaction, data, ids, previous, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        OperationLog.Event("Database.Committed", ("Committed", true));
        return result;
    }

    private static async Task CheckVenueCountries(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<EventCatalogEntry> data, int[] ids, Dictionary<int, (int Link, string? Country, int? Address)> previous,
        CancellationToken cancellationToken)
    {
        // 005 preserves omitted location fields. Never carry a US region into JP/KR
        // or keep the last country's city or subdivision after a confirmed move.
        var international = data.Where(x => EventCatalogEntry.UsesUnmappedVenueCountry(
                string.IsNullOrWhiteSpace(x.Event.CountryCode) ? previous.GetValueOrDefault(x.Event.LinkID).Country : x.Event.CountryCode))
            .Select(x => x.Event.LinkID).ToArray();
        var moved = data.Where(x => !string.IsNullOrWhiteSpace(x.Event.CountryCode) &&
            previous.TryGetValue(x.Event.LinkID, out var prior) &&
            (EventCatalogEntry.UsesUnmappedVenueCountry(prior.Country) || EventCatalogEntry.UsesUnmappedVenueCountry(x.Event.CountryCode)) &&
            !string.Equals(prior.Country?.Trim(), x.Event.CountryCode?.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (international.Length > 0 || moved.Length > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE public.events SET region = CASE WHEN link_id = ANY(@international) THEN NULL ELSE region END,
                    city = CASE WHEN link_id = ANY(@clearCities) THEN NULL ELSE city END,
                    addr_state = CASE WHEN link_id = ANY(@clearStates) THEN NULL ELSE addr_state END
                WHERE (link_id = ANY(@international) AND region IS NOT NULL)
                   OR link_id = ANY(@clearCities) OR link_id = ANY(@clearStates)
                """, new
            {
                international,
                clearCities = moved.Where(x => string.IsNullOrWhiteSpace(x.Event.City)).Select(x => x.Event.LinkID).ToArray(),
                clearStates = moved.Where(x => string.IsNullOrWhiteSpace(x.Event.AddrState)).Select(x => x.Event.LinkID).ToArray()
            }, transaction, cancellationToken: cancellationToken));
        }
        // Include addresses vacated in the same batch. The resolver still owns
        // the address locks, so a conflict can roll back any coordinate updates.
        // Compare only known codes. A missing country can be filled in later.
        if (!data.Any(entry => entry.Address is not null)) return;
        var priorVenues = previous.Values.Where(row => row.Address.HasValue).ToArray();
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            WITH incoming AS (
                SELECT DISTINCT address_id, upper(trim(country_code)) AS country
                FROM public.events WHERE link_id = ANY(@ids) AND address_id IS NOT NULL
            ), venues AS (
                SELECT address_id, country_code FROM public.events
                UNION ALL
                SELECT * FROM unnest(@oldAddresses, @oldCountries)
            )
            SELECT EXISTS (
                SELECT FROM incoming
                JOIN venues other ON other.address_id = incoming.address_id
                WHERE (incoming.country IN ('JP','KR') OR upper(trim(other.country_code)) IN ('JP','KR'))
                  AND NULLIF(upper(trim(other.country_code)), '') <> NULLIF(incoming.country, '')
            )
            """, new
        {
            ids,
            oldAddresses = priorVenues.Select(x => x.Address!.Value).ToArray(),
            oldCountries = priorVenues.Select(x => x.Country).ToArray()
        }, transaction, cancellationToken: cancellationToken)))
            throw new ArgumentException("A venue address has conflicting country evidence.", nameof(data));
    }
    private static string? JsonUtcClock(DateTime? value) => value.HasValue
        ? DateTime.SpecifyKind((DateTime)UtcClock(value), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)
        : null;
    public async Task<int> InsertNewEventsData(List<EventData> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count == 0) return 0;
        foreach (var row in data)
        {
            ArgumentNullException.ThrowIfNull(row);
            if (row.AddressID is <= 0 || (row.AddressID is null && !EventCatalogEntry.IsOnlineOnly(row.IsOnline, row.HasOfflineEvents)))
                throw new ArgumentException("An existing venue address is required for in-person or unknown attendance.", nameof(data));
        }

        var ids = data.Where(row => row.AddressID.HasValue).Select(row => row.AddressID!.Value).Distinct().ToArray();
        var addresses = new Dictionary<int, AddressData>();
        if (ids.Length > 0)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            var rows = await connection.QueryAsync<AddressData>(
                "SELECT id, address, latitude, longitude FROM public.addresses WHERE id=ANY(@Ids)", new { Ids = ids });
            addresses = rows.ToDictionary(x => x.Id);
            if (addresses.Count != ids.Length)
                throw new ArgumentException("The supplied venue address does not exist.", nameof(data));
        }

        var captures = data.Select(row => new EventCatalogEntry(row,
            row.AddressID is int id ? addresses[id] : null,
            !EventCatalogEntry.IsOnlineOnly(row.IsOnline, row.HasOfflineEvents))).ToArray();
        return (await InsertEventCatalogData(captures)).Events;
    }
    public async Task<int> InsertNewRegionData(RegionData newData)
        {
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();
                    using (var cmd = new NpgsqlCommand(@"INSERT INTO regions (id, name, latitude, longitude, Province)
                                                    VALUES (@ZipCode, @NameInput, @LatInput, @LongInput, @ProvInput)
                                                    ON CONFLICT (id) DO NOTHING", conn))
                    {
                        cmd.Parameters.AddWithValue("@ZipCode", newData.Id);
                        cmd.Parameters.AddWithValue("@NameInput", newData.Name);
                        cmd.Parameters.AddWithValue("@LatInput", newData.Latitude);
                        cmd.Parameters.AddWithValue("@LongInput", newData.Longitude);
                        cmd.Parameters.AddWithValue("@ProvInput", newData.Province);

                        var result = await cmd.ExecuteNonQueryAsync();
                        OperationLog.Data(("RegionId", newData.Id), ("RowsAffected", result), ("Created", result > 0));
                        return result;
                    }
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.StackTrace}", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                Console.WriteLine($"Error While Processing: {ex.Message} - {ex.StackTrace}");
            }
            return 0;
        }
    public async Task<bool> UpdateEventData(UpdateEventCommand command)
    {
        if (!command.Validate())
        {
            throw new ArgumentException("Invalid command parameters");
        }

        try
        {
            using (var conn = new NpgsqlConnection(_connectionString))
            {
                await conn.OpenMeasuredAsync();

                var updateCommand = new StringBuilder("UPDATE public.events SET ");
                var parameters = new List<NpgsqlParameter>();

                for (int i = 0; i < command.UpdateParameters.Count; i++)
                {
                    var param = command.UpdateParameters[i];
                    var paramValue = $"@ParamValue{i}";

                    // Add the column assignment to the SQL command
                    updateCommand.Append($"{param.Item1} = {paramValue}");
                    if (i < command.UpdateParameters.Count - 1)
                    {
                        updateCommand.Append(", ");
                    }

                    // Determine the parameter type and add the parameter to the list
                    var parameter = new NpgsqlParameter(paramValue, param.Item2);

                    if (int.TryParse(param.Item2, out int intValue))
                    {
                        parameter.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer;
                        parameter.Value = intValue;
                    }
                    else if (DateTime.TryParse(param.Item2, out DateTime dateValue))
                    {
                        parameter.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Timestamp;
                        parameter.Value = dateValue;
                    }
                    else if (bool.TryParse(param.Item2, out bool boolValue))
                    {
                        parameter.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Boolean;
                        parameter.Value = boolValue;
                    }
                    else
                    {
                        parameter.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
                    }

                    parameters.Add(parameter);
                }

                // Complete the SQL command with the WHERE clause
                updateCommand.Append(" WHERE id = @EventId");
                parameters.Add(new NpgsqlParameter("@EventId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = command.EventId });

                // Execute the dynamically built SQL command
                using (var cmd = new NpgsqlCommand(updateCommand.ToString(), conn))
                {
                    cmd.Parameters.AddRange(parameters.ToArray());
                    var result = await cmd.ExecuteNonQueryAsync();
                    return result > 0;
                }
            }
        }
        catch (NpgsqlException ex)
        {
            OperationLog.Failure(ex);
            throw new ApplicationException($"Database error occurred: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            OperationLog.Failure(ex);
            Console.WriteLine($"Error While Processing: {ex.Message} - {ex.StackTrace}");
        }

        return false;
    }
    // PostgreSQL's legacy timestamp columns store UTC clock values without a timezone.
    private static object UtcClock(DateTime? value) => value.HasValue
        ? DateTime.SpecifyKind(value.Value.Kind == DateTimeKind.Local ? value.Value.ToUniversalTime() : value.Value, DateTimeKind.Unspecified)
        : DBNull.Value;
}
