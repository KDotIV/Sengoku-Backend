using GraphQL.Client.Http;
using Newtonsoft.Json.Linq;
using Npgsql;
using NpgsqlTypes;
using Sengoku.Observability;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Regions;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Common.Interfaces;
using System.Net;

namespace SengokuProvider.Library.Services.Events
{
    public partial class EventQueryService : IEventQueryService
    {
        // Lookup labels only. They provide neither an origin for distance calculations
        // nor evidence about venue country or online competition eligibility.
        private static readonly string[] SharedProvinceLabels = ["JP", "KR", "OCE", "JP/KR/OCE"];
        private readonly string _connectionString;
        private readonly ICommonDatabaseService _commonServices;
        private readonly IntakeValidator _validator;
        private readonly GraphQLHttpClient _client;
        private readonly RequestThrottler _requestThrottler;
        public EventQueryService(string connectionString, GraphQLHttpClient client, IntakeValidator validator, RequestThrottler requestThrottler, ICommonDatabaseService commonServices)
        {
            _connectionString = connectionString;
            _validator = validator;
            _client = client;
            _requestThrottler = requestThrottler;
            _commonServices = commonServices;
        }
        private static bool IsSharedProvince(string key) =>
            SharedProvinceLabels.Contains(key.Trim(), StringComparer.OrdinalIgnoreCase);

        public async Task<List<string>> QueryRelatedRegionsById(string regionId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(regionId)) return [];
                await using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenMeasuredAsync();
                await using var cmd = new NpgsqlCommand("""
                    WITH grouped AS (
                        SELECT id FROM public.regions WHERE upper(btrim(province)) = ANY(@labels)
                    ), selection AS (
                        SELECT @alias OR EXISTS (SELECT FROM grouped WHERE id = @key) AS shared
                    )
                    SELECT r.id, s.shared FROM public.regions r CROSS JOIN selection s
                    WHERE CASE WHEN s.shared THEN r.id IN (SELECT id FROM grouped)
                               ELSE r.province IN (
                                    SELECT province FROM public.regions
                                    WHERE starts_with(id, @key) AND id NOT IN (SELECT id FROM grouped))
                          END
                    ORDER BY r.id COLLATE "C"
                    """, conn);
                cmd.Parameters.AddWithValue("key", regionId.Trim());
                cmd.Parameters.AddWithValue("alias", IsSharedProvince(regionId));
                cmd.Parameters.AddWithValue("labels", SharedProvinceLabels);
                var relatedRegions = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) return relatedRegions;
                var shared = reader.GetBoolean(1);
                do { relatedRegions.Add(reader.GetString(0)); } while (await reader.ReadAsync());
                // The legacy ZIP caller also expects its search prefix.
                if (!shared && !relatedRegions.Contains(regionId)) relatedRegions.Add(regionId);
                return relatedRegions;
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }
        }
        public async Task<List<string>> QueryLocalRegionsById(string regionId)
        {
            if (string.IsNullOrWhiteSpace(regionId) || IsSharedProvince(regionId)) return [];
            try
            {
                var relatedRegions = new List<string>();

                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();

                    using (var cmd = new NpgsqlCommand())
                    {
                        cmd.Connection = conn;
                        cmd.CommandText = """
                            SELECT id FROM public.regions WHERE starts_with(id, @InputRegionId)
                            AND NOT (upper(btrim(coalesce(province,''))) = ANY(@labels))
                            AND NOT EXISTS (SELECT FROM public.regions WHERE id = @InputRegionId
                                            AND upper(btrim(province)) = ANY(@labels))
                            """;
                        cmd.Parameters.AddWithValue("@InputRegionId", regionId);
                        cmd.Parameters.AddWithValue("labels", SharedProvinceLabels);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows) { return relatedRegions; }
                            while (await reader.ReadAsync())
                            {
                                relatedRegions.Add(reader.GetString(reader.GetOrdinal("id")));
                            }
                        }
                    }
                }
                return relatedRegions;
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }
        }
        public async Task<RegionData?> QueryRegion(GetRegionCommand command)
        {
            try
            {
                if (!command.Validate() || command.QueryParameter.Item1 is not ("id" or "name")) return null;
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();

                    // The legacy ZIP and city resolver cannot assign a shared province.
                    const string sql = """
                        SELECT id, name, latitude, longitude, province FROM public.regions
                        WHERE (CASE WHEN @byId THEN id ELSE name END) = @Value
                          AND NOT (upper(btrim(province)) = ANY(@labels))
                          AND latitude IS NOT NULL AND longitude IS NOT NULL
                        ORDER BY id LIMIT 1
                        """;

                    using (var cmd = new NpgsqlCommand(sql, conn))
                    {
                        cmd.Parameters.AddWithValue("byId", command.QueryParameter.Item1 == "id");
                        cmd.Parameters.AddWithValue("Value", command.QueryParameter.Item2);
                        cmd.Parameters.AddWithValue("labels", SharedProvinceLabels);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                return new RegionData
                                {
                                    Id = reader.GetString(reader.GetOrdinal("id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Latitude = reader.GetDouble(reader.GetOrdinal("latitude")),
                                    Longitude = reader.GetDouble(reader.GetOrdinal("longitude")),
                                    Province = reader.GetString(reader.GetOrdinal("province"))
                                };
                            }
                        }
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
            return null;
        }
        public Task<List<RegionData>> GetRegionData(List<string> regionIds) => GetRegionData(regionIds, null);
        private async Task<List<RegionData>> GetRegionData(List<string> regionIds, string? requestedOrigin)
        {
            var regions = new List<RegionData>();
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();
                    using (var cmd = new NpgsqlCommand("""
                        SELECT id, name, latitude, longitude, province FROM public.regions
                        WHERE id = ANY(@Input) AND NOT (upper(btrim(province)) = ANY(@labels))
                          AND NOT EXISTS (SELECT FROM public.regions WHERE id = @origin
                                          AND upper(btrim(province)) = ANY(@labels))
                        """, conn))
                    {
                        cmd.Parameters.AddWithValue("labels", SharedProvinceLabels);
                        cmd.Parameters.AddWithValue("origin", NpgsqlDbType.Text, (object?)requestedOrigin ?? DBNull.Value);
                        // Passing the list as an array parameter
                        var param = new NpgsqlParameter("@Input", NpgsqlDbType.Array | NpgsqlDbType.Text)
                        {
                            Value = regionIds.ToArray()
                        };
                        cmd.Parameters.Add(param);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                regions.Add(new RegionData
                                {
                                    Id = reader.GetString(reader.GetOrdinal("id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Latitude = reader.GetDouble(reader.GetOrdinal("latitude")),
                                    Longitude = reader.GetDouble(reader.GetOrdinal("longitude")),
                                    Province = reader.GetString(reader.GetOrdinal("province"))
                                });
                            }
                        }
                    }

                    return regions;
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }
        }
        public async Task<AddressData> GetAddressById(int addressId)
        {
            try
            {
                var addressData = new AddressData();
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();
                    using (var cmd = new NpgsqlCommand(@"Select * From addresses WHERE id = @Input", conn))
                    {
                        cmd.Parameters.AddWithValue("@Input", addressId);
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                addressData.Id = reader.GetInt32(reader.GetOrdinal("id"));
                                addressData.Address = reader.IsDBNull(reader.GetOrdinal("address"))
                                    ? null : reader.GetString(reader.GetOrdinal("address"));
                                addressData.Longitude = reader.IsDBNull(reader.GetOrdinal("longitude"))
                                    ? null : reader.GetDouble(reader.GetOrdinal("longitude"));
                                addressData.Latitude = reader.IsDBNull(reader.GetOrdinal("latitude"))
                                    ? null : reader.GetDouble(reader.GetOrdinal("latitude"));
                            }
                        }
                    }
                }
                return addressData;
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }
        }
        public async Task<List<TournamentData>> GetTournamentLinksById(int[] tournamentLinkId)
        {
            try
            {
                var tournamentResults = new List<TournamentData>();
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();
                    using (var cmd = new NpgsqlCommand(@"Select * From tournament_links WHERE id = ANY(@Input)", conn))
                    {
                        cmd.Parameters.AddWithValue("@Input", tournamentLinkId);
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                var newTournamentLink = new TournamentData { Id = 0, UrlSlug = string.Empty, EventId = 0, LastUpdated = DateTime.MinValue };
                                newTournamentLink.Id = reader.GetInt32(reader.GetOrdinal("id"));
                                newTournamentLink.UrlSlug = reader.GetString(reader.GetOrdinal("url_slug"));
                                newTournamentLink.GameId = reader.GetInt32(reader.GetOrdinal("game_id"));
                                newTournamentLink.EventId = reader.GetInt32(reader.GetOrdinal("event_link"));
                                newTournamentLink.EntrantsNum = reader.GetInt32(reader.GetOrdinal("entrants_num"));
                                newTournamentLink.LastUpdated = reader.GetDateTime(reader.GetOrdinal("last_updated"));
                                tournamentResults.Add(newTournamentLink);
                            }
                        }
                    }
                }
                return tournamentResults;
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<List<TournamentData>> GetTournamentsByEventIds(int[] eventIds)
        {
            try
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenMeasuredAsync();

                using (var cmd = new NpgsqlCommand(@"Select * FROM tournament_links WHERE event_link = ANY(@Input)", connection))
                {
                    cmd.Parameters.AddWithValue("@Input", eventIds);
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (!reader.HasRows) return new List<TournamentData>();
                        else
                        {
                            var tournamentResults = new List<TournamentData>();
                            while (await reader.ReadAsync())
                            {
                                var newTournamentLink = new TournamentData { Id = 0, UrlSlug = string.Empty, EventId = 0, LastUpdated = DateTime.MinValue };
                                newTournamentLink.Id = reader.GetInt32(reader.GetOrdinal("id"));
                                newTournamentLink.UrlSlug = reader.GetString(reader.GetOrdinal("url_slug"));
                                newTournamentLink.GameId = reader.GetInt32(reader.GetOrdinal("game_id"));
                                newTournamentLink.EventId = reader.GetInt32(reader.GetOrdinal("event_link"));
                                newTournamentLink.EntrantsNum = reader.GetInt32(reader.GetOrdinal("entrants_num"));
                                newTournamentLink.LastUpdated = reader.GetDateTime(reader.GetOrdinal("last_updated"));
                                tournamentResults.Add(newTournamentLink);
                            }
                            return tournamentResults;
                        }
                    }
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<List<AddressEventResult>> GetEventsByLocation(GetTournamentsByLocationCommand command, int pageNumber)
        {
            if (command == null || string.IsNullOrEmpty(command.RegionId)) throw new ArgumentNullException(nameof(command));
            if (IsSharedProvince(command.RegionId)) return [];
            if (command.GameIds.Length == 0) command.GameIds = [.. StartggGameIds.GameIds];

            try
            {
                var tempParts = StringExtensions.SplitByNum(command.RegionId, 2);
                var splitZipcode = tempParts.First();
                List<string> currentRegions = new List<string>();

                switch (command.Priority)
                {
                    case "local":
                        currentRegions = await QueryLocalRegionsById(splitZipcode);
                        break;
                    default:
                        currentRegions = await QueryRelatedRegionsById(splitZipcode);
                        break;
                }
                var sortedAddresses = new List<AddressEventResult>();
                var regionData = await GetRegionData(currentRegions, command.RegionId.Trim());
                if (regionData.Count == 0) return sortedAddresses;

                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();

                    var regionIds = new List<string>();
                    var locationReference = regionData.FirstOrDefault(x => x.Id == command.RegionId);

                    foreach (var region in regionData)
                    {
                        regionIds.Add(region.Id);
                    }
                    var priorityQueryString = "";

                    switch (command.Priority)
                    {
                        case "local":
                            priorityQueryString = QueryConstants.LocalPriority;
                            break;
                        case "national":
                            priorityQueryString = QueryConstants.NationalPriority;
                            break;
                        case "distance":
                            priorityQueryString = QueryConstants.DistancePriority;
                            break;
                        case "date":
                            priorityQueryString = QueryConstants.DatePriority;
                            break;
                        default:
                            priorityQueryString = QueryConstants.DatePriority;
                            break;
                    }

                    using (var cmd = new NpgsqlCommand())
                    {
                        cmd.Connection = conn;
                        cmd.CommandText = priorityQueryString;
                        cmd.Parameters.Add(_commonServices.CreateDBTextArrayType("@RegionIds", regionIds.ToArray()));
                        cmd.Parameters.Add(_commonServices.CreateDBIntArrayType("@GameIds", command.GameIds));
                        cmd.Parameters.AddWithValue("@ReferenceLatitude", locationReference?.Latitude ?? 0);
                        cmd.Parameters.AddWithValue("@ReferenceLongitude", locationReference?.Longitude ?? 0);
                        cmd.Parameters.AddWithValue("@PerPage", command.PerPage);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                sortedAddresses.Add(new AddressEventResult
                                {
                                    TournamentId = reader.IsDBNull(reader.GetOrdinal("id")) ? 0 : reader.GetInt32(reader.GetOrdinal("id")),
                                    EventLink = reader.IsDBNull(reader.GetOrdinal("event_link")) ? 0 : reader.GetInt32(reader.GetOrdinal("event_link")),
                                    Address = reader.IsDBNull(reader.GetOrdinal("address")) ? string.Empty : reader.GetString(reader.GetOrdinal("address")),
                                    Latitude = reader.IsDBNull(reader.GetOrdinal("latitude")) ? 0.0 : reader.GetDouble(reader.GetOrdinal("latitude")),
                                    Longitude = reader.IsDBNull(reader.GetOrdinal("longitude")) ? 0.0 : reader.GetDouble(reader.GetOrdinal("longitude")),
                                    Distance = reader.IsDBNull(reader.GetOrdinal("distance")) ? 0.0 : Math.Round(reader.GetDouble(reader.GetOrdinal("distance")), 4),
                                    EventName = reader.IsDBNull(reader.GetOrdinal("event_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("event_name")),
                                    Region = reader.IsDBNull(reader.GetOrdinal("region")) ? string.Empty : reader.GetString(reader.GetOrdinal("region")),
                                    StartTime = reader.IsDBNull(reader.GetOrdinal("start_time")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("start_time")),
                                    EndTime = reader.IsDBNull(reader.GetOrdinal("end_time")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("end_time")),
                                    ClosingRegistration = reader.IsDBNull(reader.GetOrdinal("closing_registration_date")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("closing_registration_date")),
                                    UrlSlug = reader.IsDBNull(reader.GetOrdinal("url_slug")) ? string.Empty : reader.GetString(reader.GetOrdinal("url_slug")),
                                    GameId = reader.IsDBNull(reader.GetOrdinal("game_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("game_id")),
                                    IsOnline = reader.IsDBNull(reader.GetOrdinal("online_tournament")) ? false : reader.GetBoolean(reader.GetOrdinal("online_tournament"))
                                });
                            }
                        }
                    }
                }
                return sortedAddresses;
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<EventGraphQLResult?> QueryStartggEventByEventId(int eventId)
        {
            var tempQuery = @"query TournamentQuery($tournamentId: ID!) 
                            { tournaments(query: {
                            filter: {
                                id: $tournamentId
                                    }}) {
                                    nodes {id,name,addrState,countryCode,city,isOnline,lat,lng,registrationClosesAt,isRegistrationOpen,venueAddress,startAt,endAt,slug}}}";

            var request = new GraphQLHttpRequest
            {
                Query = tempQuery,
                Variables = new
                {
                    tournamentId = eventId,
                }
            };
            return await DownloadEvent<EventGraphQLResult>(request);
        }
        public async Task<List<TournamentData>> GetTournamentLinksByUrl(string eventLinkSlug, int[]? gameIds = default)
        {
            if (string.IsNullOrEmpty(eventLinkSlug)) return new List<TournamentData>();

            return await VerifyEventLinkExists(eventLinkSlug);
        }
        public async Task<TournamentData> GetTournamentLinkbyUrl(string tournamentLinkSlug)
        {
            var result = new TournamentData { Id = 0, UrlSlug = string.Empty, EventId = 0, LastUpdated = DateTime.MinValue };
            if (string.IsNullOrEmpty(tournamentLinkSlug)) return result;
            return await VerifyTournamentLinkExists(tournamentLinkSlug);
        }
        public async Task<TournamentsBySlugGraphQLResult?> QueryStartggTournamentLinksByUrl(string eventLinkSlug)
        {
            var tempQuery = @"query TournamentEvents($tourneySlug: String!) { tournament(slug: $tourneySlug) {
                                    id, name, events { id, name }}}";

            var request = new GraphQLHttpRequest
            {
                Query = tempQuery,
                Variables = new
                {
                    tourneySlug = eventLinkSlug,
                }
            };
            return await DownloadEvent<TournamentsBySlugGraphQLResult>(request);
        }

        private async Task<T> DownloadEvent<T>(GraphQLHttpRequest request) where T : class
        {
            var session = _requestThrottler.CreateSession(_client);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var response = await session.SendQueryAsync<JObject>(request);
                    if (response.Errors is { Length: > 0 } || response.Data == null)
                        throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                    return response.Data.ToObject<T>()
                        ?? throw new InvalidOperationException("Start.gg returned invalid tournament data.");
                }
                catch (GraphQLHttpRequestException ex) when (attempt < 3 && ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // All sessions honor the shared Retry-After before the next send.
                    if (ex.ResponseHeaders?.RetryAfter?.Delta > TimeSpan.FromMinutes(1) ||
                        ex.ResponseHeaders?.RetryAfter?.Date > DateTimeOffset.UtcNow.AddMinutes(1)) throw;
                    OperationLog.Event("Dependency.Retry", ("Retryable", true), ("Attempt", attempt));
                }
            }
        }
        public async Task<List<AddressEventResult>> GetLocalEventsByLeagueRegions(int[] leagueIds, string[] regions, int page)
        {
            try
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenMeasuredAsync();

                var sql = @"SELECT * FROM get_nearby_events_for_leagues(@LeagueIds, @RegionIds, @PerPage)";
                await using var sqlcmd = new NpgsqlCommand(sql, connection);
                Console.WriteLine("RegionIds Type: " + regions.GetType().Name);
                Console.WriteLine("RegionIds Count: " + regions.Length);

                var cleanedRegions = _commonServices.SanitizeStringArray(regions);

                sqlcmd.Parameters.AddWithValue("LeagueIds", NpgsqlDbType.Array | NpgsqlDbType.Integer, leagueIds);
                sqlcmd.Parameters.AddWithValue("RegionIds", NpgsqlDbType.Array | NpgsqlDbType.Varchar, cleanedRegions);
                sqlcmd.Parameters.AddWithValue("PerPage", NpgsqlDbType.Integer, page);

                using (var reader = await sqlcmd.ExecuteReaderAsync())
                {
                    var results = new List<AddressEventResult>();
                    while (await reader.ReadAsync())
                    {
                        results.Add(
                            new AddressEventResult
                            {
                                EventId = reader.IsDBNull(reader.GetOrdinal("event_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("event_id")),
                                Address = reader.IsDBNull(reader.GetOrdinal("address")) ? string.Empty : reader.GetString(reader.GetOrdinal("address")),
                                Latitude = reader.IsDBNull(reader.GetOrdinal("latitude")) ? 0.0 : reader.GetDouble(reader.GetOrdinal("latitude")),
                                Longitude = reader.IsDBNull(reader.GetOrdinal("longitude")) ? 0.0 : reader.GetDouble(reader.GetOrdinal("longitude")),
                                Distance = reader.IsDBNull(reader.GetOrdinal("distance")) ? 0.0 : Math.Round(reader.GetDouble(reader.GetOrdinal("distance")), 4),
                                EventName = reader.IsDBNull(reader.GetOrdinal("event_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("event_name")),
                                EventDescription = reader.IsDBNull(reader.GetOrdinal("event_description")) ? string.Empty : reader.GetString(reader.GetOrdinal("event_description")),
                                Region = reader.IsDBNull(reader.GetOrdinal("region")) ? string.Empty : reader.GetString(reader.GetOrdinal("region")),
                                StartTime = reader.IsDBNull(reader.GetOrdinal("start_time")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("start_time")),
                                EndTime = reader.IsDBNull(reader.GetOrdinal("end_time")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("end_time")),
                                EventLink = reader.IsDBNull(reader.GetOrdinal("link_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("link_id")),
                                ClosingRegistration = reader.IsDBNull(reader.GetOrdinal("closing_registration_date")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("closing_registration_date")),
                                UrlSlug = reader.IsDBNull(reader.GetOrdinal("url_slug")) ? string.Empty : reader.GetString(reader.GetOrdinal("url_slug")),
                                IsOnline = reader.IsDBNull(reader.GetOrdinal("online_tournament")) ? false : reader.GetBoolean(reader.GetOrdinal("online_tournament"))
                            });
                    }
                    return results;
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                Console.WriteLine($"NpgsqlException: {ex.Message}");
                Console.WriteLine($"StackTrace: {ex.StackTrace}");
                throw;
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                Console.WriteLine($"Exception: {ex.Message}");
                Console.WriteLine($"StackTrace: {ex.StackTrace}");
                throw;
            }
        }
        public async Task<List<TournamentData>> GetTournamentsByLeagueIds(int[] leagueIds)
        {
            try
            {
                var result = new List<TournamentData>();
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenMeasuredAsync();

                var sql = @"select tl.id, tl.url_slug, tl.game_id, tl.event_link, tl.entrants_num, tl.last_updated 
                            FROM tournament_leagues l 
                            JOIN tournament_links tl ON l.tournament_id = tl.id 
                            WHERE league_id = ANY(@LeagueIds)";
                await using var sqlcmd = new NpgsqlCommand(sql, connection);

                sqlcmd.Parameters.AddWithValue("LeagueIds", leagueIds);
                using (var reader = await sqlcmd.ExecuteReaderAsync())
                {
                    if (!reader.HasRows)
                    {
                        Console.WriteLine("No tournaments were found with given LeagueIds");
                        return result;
                    }
                    while (await reader.ReadAsync())
                    {
                        result.Add(new TournamentData
                        {
                            Id = reader.GetInt32(0),
                            UrlSlug = reader.GetString(1),
                            GameId = reader.GetInt32(2),
                            EventId = reader.GetInt32(3),
                            EntrantsNum = reader.GetInt32(4),
                            LastUpdated = reader.GetDateTime(5)
                        });
                    }
                    return result;
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                Console.WriteLine($"NpgsqlException: {ex.Message}");
                Console.WriteLine($"StackTrace: {ex.StackTrace}");
                throw;
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                Console.WriteLine($"Exception: {ex.Message}");
                Console.WriteLine($"StackTrace: {ex.StackTrace}");
                throw;
            }
        }
        private async Task<List<TournamentData>> VerifyEventLinkExists(string eventLinkSlug, int[]? gameIds = null)
        {
            try
            {
                var result = new List<TournamentData>();
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();

                    using (var cmd = new NpgsqlCommand("SELECT * FROM get_tournament_links_by_url(@urlTextInput, @GameArrInput)", conn))
                    {
                        cmd.Parameters.AddWithValue("@urlTextInput", eventLinkSlug);
                        cmd.Parameters.AddWithValue("@GameArrInput", gameIds ?? (object)DBNull.Value);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows)
                            {
                                Console.WriteLine("No tournaments were found with that Url");
                                return result;
                            }
                            while (await reader.ReadAsync())
                            {
                                result.Add(new TournamentData
                                {
                                    Id = reader.GetInt32(0),
                                    UrlSlug = reader.GetString(1),
                                    GameId = reader.GetInt32(2),
                                    EventId = reader.GetInt32(3),
                                    EntrantsNum = reader.GetInt32(4),
                                    LastUpdated = reader.GetDateTime(5)
                                });
                            }
                            return result;
                        }
                    }
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private async Task<TournamentData> VerifyTournamentLinkExists(string tournamentLinkSlug)
        {
            try
            {
                var result = new TournamentData { Id = 0, UrlSlug = string.Empty, EventId = 0, LastUpdated = DateTime.MinValue };
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenMeasuredAsync();
                    using (var cmd = new NpgsqlCommand("SELECT id, url_slug, game_id, event_link, last_updated, entrants_num FROM public.tournament_links where url_slug like @urlTextInput;", conn))
                    {
                        cmd.Parameters.AddWithValue("@urlTextInput", tournamentLinkSlug);
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows)
                            {
                                Console.WriteLine("No tournaments were found with that Url");
                                return result;
                            }
                            while (await reader.ReadAsync())
                            {
                                var foundResult = new TournamentData
                                {
                                    Id = reader.GetInt32(0),
                                    UrlSlug = reader.GetString(1),
                                    GameId = reader.GetInt32(2),
                                    EventId = reader.GetInt32(3),
                                    EntrantsNum = reader.GetInt32(5),
                                    LastUpdated = reader.GetDateTime(4)
                                };
                                return foundResult;
                            }
                        }
                    }
                    return result;
                }
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
    }
}
