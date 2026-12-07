using Dapper;
using Npgsql;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Regions;
using System.Text;
using System.Text.Json;
using System.Globalization;
using Sengoku.Observability;

namespace SengokuProvider.Library.Services.Events;

public sealed class EventIntakeService : IEventIntakeService
{
    private readonly string _connectionString;
    public EventIntakeService(string connectionString) => _connectionString = connectionString;
    public async Task<int> InsertNewTournamentData(int totalSuccess, List<TournamentData> currentBatch)
        {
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
            Console.WriteLine($"Current Tournament Intake Batch:{currentBatch.Count}");
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var transaction = await conn.BeginTransactionAsync())
                    {
                        var insertQuery = new StringBuilder(@"INSERT INTO tournament_links (id, url_slug, game_id, event_link, entrants_num, last_updated, start_time) VALUES ");
                        var queryParams = new List<NpgsqlParameter>();
                        var valueCount = 0;
                        foreach (var tournament in currentBatch)
                        {
                            if (valueCount > 0)
                            {
                                insertQuery.Append(", ");
                            }

                            insertQuery.Append($"(@Input{valueCount}, @UrlSlug{valueCount}, @Game{valueCount}, @EventId{valueCount}, @EntrantsNum{valueCount}, @LastUpdated{valueCount}, @StartTime{valueCount})");

                            queryParams.Add(new NpgsqlParameter($"@Input{valueCount}", tournament.Id));
                            queryParams.Add(new NpgsqlParameter($"@UrlSlug{valueCount}", tournament.UrlSlug));
                            queryParams.Add(new NpgsqlParameter($"@Game{valueCount}", tournament.GameId));
                            queryParams.Add(new NpgsqlParameter($"@EventId{valueCount}", tournament.EventId));
                            queryParams.Add(new NpgsqlParameter($"@EntrantsNum{valueCount}", tournament.EntrantsNum));
                            queryParams.Add(new NpgsqlParameter($"@LastUpdated{valueCount}", tournament.LastUpdated));
                            queryParams.Add(new NpgsqlParameter($"@StartTime{valueCount}", NpgsqlTypes.NpgsqlDbType.TimestampTz)
                                { Value = (object?)tournament.StartTimeUtc ?? DBNull.Value });

                            Console.WriteLine($"Event: {tournament.EventId} - Tournament: {tournament.Id} Added");

                            valueCount++;
                        }
                        insertQuery.Append(" ON CONFLICT (id) DO UPDATE SET url_slug = EXCLUDED.url_slug,game_id = EXCLUDED.game_id,event_link = EXCLUDED.event_link,last_updated = EXCLUDED.last_updated,entrants_num = EXCLUDED.entrants_num,start_time = EXCLUDED.start_time;");

                        using (var cmd = new NpgsqlCommand(insertQuery.ToString(), conn))
                        {
                            cmd.Parameters.AddRange(queryParams.ToArray());
                            var result = await cmd.ExecuteNonQueryAsync();
                            if (result > 0)
                            {
                                totalSuccess = result;
                                Console.WriteLine($"Current Success: {result}");
                            }
                        }
                        await transaction.CommitAsync();
                        OperationLog.Event("Database.Committed", ("Committed", true));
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
                throw;
            }
            return totalSuccess;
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
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT ordinal, address_id, created FROM public.event_catalog_resolve_addresses(@records)", connection, transaction);
        command.Parameters.AddWithValue("records", NpgsqlTypes.NpgsqlDbType.Jsonb, payload);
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
        ArgumentNullException.ThrowIfNull(data, nameof(data));
        if (data.Count == 0) return new OnlineEventCatalogIntakeResult(0);
        if (data.Count > 1000) throw new ArgumentException("Catalog batches cannot exceed 1000 records.", nameof(data));

        foreach (var captured in data) { ArgumentNullException.ThrowIfNull(captured); captured.ValidateOnline(); }

        var payload = JsonSerializer.Serialize(data.Select(capture => new
        {
            link_id = capture.Event.LinkID, event_name = capture.Event.EventName, event_description = capture.Event.EventDescription,
            region = capture.Event.Region, start_time = JsonUtcClock(capture.Event.StartTime), end_time = JsonUtcClock(capture.Event.EndTime),
            closing_registration_date = JsonUtcClock(capture.Event.ClosingRegistration), registration_open = capture.Event.IsRegistrationOpen,
            online_tournament = capture.Event.IsOnline, has_offline_events = capture.Event.HasOfflineEvents,
            url_slug = capture.Event.UrlSlug, last_updated = JsonUtcClock(capture.Event.LastUpdate),
        }));
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var command = new NpgsqlCommand(
            "SELECT events_written FROM public.online_event_catalog_intake(@records)", connection, transaction);
        command.Parameters.AddWithValue("records", NpgsqlTypes.NpgsqlDbType.Jsonb, payload);
        OnlineEventCatalogIntakeResult result;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Catalog persistence returned no result.");
            result = new OnlineEventCatalogIntakeResult(reader.GetInt32(0));
            if (result.Events != data.Count || await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Catalog persistence returned an incomplete result.");
        }
        await transaction.CommitAsync(cancellationToken);
        OperationLog.Event("Database.Committed", ("Committed", true));
        return result;
    }
    public async Task<EventCatalogIntakeResult> InsertEventCatalogData(
        IReadOnlyList<EventCatalogEntry> data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count == 0) return new(0, 0);
        if (data.Count > 1000) throw new ArgumentException("Catalog batches cannot exceed 1000 records.", nameof(data));

        foreach (var capture in data) { ArgumentNullException.ThrowIfNull(capture); capture.Validate(); }

        if (data.Select(x => x.Event.LinkID).Distinct().Count() != data.Count)
            throw new ArgumentException("Catalog batches cannot contain duplicate parent identities.", nameof(data));

        var payload = JsonSerializer.Serialize(data.Select(capture => new
        {
            link_id = capture.Event.LinkID, event_name = capture.Event.EventName,
            event_description = capture.Event.EventDescription, region = capture.Event.Region,
            start_time = JsonUtcClock(capture.Event.StartTime), end_time = JsonUtcClock(capture.Event.EndTime),
            closing_registration_date = JsonUtcClock(capture.Event.ClosingRegistration),
            registration_open = capture.Event.IsRegistrationOpen, online_tournament = capture.Event.IsOnline,
            has_offline_events = capture.Event.HasOfflineEvents, url_slug = capture.Event.UrlSlug,
            last_updated = JsonUtcClock(capture.Event.LastUpdate), city = capture.Event.City,
            addr_state = capture.Event.AddrState, country_code = capture.Event.CountryCode,
            address = capture.Address?.Address?.Trim(), latitude = capture.Address?.Latitude, longitude = capture.Address?.Longitude
        }));

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var command = new NpgsqlCommand(
            "SELECT events_written, addresses_created FROM public.event_catalog_intake(@records)", connection, transaction);
        command.Parameters.AddWithValue("records", NpgsqlTypes.NpgsqlDbType.Jsonb, payload);
        EventCatalogIntakeResult result;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Catalog persistence returned no result.");
            result = new EventCatalogIntakeResult(reader.GetInt32(0), reader.GetInt32(1));
            if (result.Events != data.Count || await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Catalog persistence returned an incomplete result.");
        }
        await transaction.CommitAsync(cancellationToken);
        OperationLog.Event("Database.Committed", ("Committed", true));
        return result;
    }
    private static string? JsonUtcClock(DateTime? value) => value.HasValue
        ? DateTime.SpecifyKind((DateTime)UtcClock(value), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)
        : null;
    public async Task<int> InsertNewEventsData(List<EventData> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count == 0) return 0;
        foreach (var row in data)
            if (row is null || row.AddressID is not > 0)
                throw new ArgumentException("Legacy parent intake requires an existing venue address; use catalog intake for online-only tournaments.");
        Dictionary<int, AddressData> addresses;
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            var rows = await connection.QueryAsync<AddressData>(
                "SELECT id, address, latitude, longitude FROM public.addresses WHERE id=ANY(@Ids)",
                new { Ids = data.Select(x => x.AddressID!.Value).Distinct().ToArray() });
            addresses = rows.ToDictionary(x => x.Id);
        }
        var captures = data.Select(row => new EventCatalogEntry(row,
            addresses.GetValueOrDefault(row.AddressID!.Value), !(row.IsOnline is true && row.HasOfflineEvents is false))).ToArray();
        if (captures.Any(x => x.Address is null)) throw new ArgumentException("The supplied venue address does not exist.");
        return (await InsertEventCatalogData(captures)).Events;
    }
    public async Task<int> InsertNewRegionData(RegionData newData)
        {
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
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
                await conn.OpenAsync();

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
