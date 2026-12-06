using Dapper;
using GraphQL;
using GraphQL.Client.Http;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.User;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Common.Interfaces;
using System.Net;
using System.Net.Http.Headers;

namespace SengokuProvider.Library.Services.Players
{
    public partial class PlayerQueryService : IPlayerQueryService
    {
        private readonly GraphQLHttpClient _client;
        private readonly string _connectionString;
        private readonly RequestThrottler _requestThrottler;
        private readonly ICommonDatabaseService _commonDatabaseServices;
        private readonly IConfiguration _configuration;
        private const string BracketEntrantFields = """
            id name isDisqualified standing { placement isFinal }
            participants { player { id gamerTag } }
            seeds { id phase { id name phaseOrder state }
              phaseGroup { id displayIdentifier bracketType startAt firstRoundTime state wave { startAt }
                phase { id name phaseOrder state } progressionsOut { originPlacement } } }
            """;

        public PlayerQueryService(string connectionString, IConfiguration config, GraphQLHttpClient graphQlClient, RequestThrottler throttler, ICommonDatabaseService commonServices)
        {
            _requestThrottler = throttler;
            _connectionString = connectionString;
            _configuration = config;
            _client = graphQlClient;
            _commonDatabaseServices = commonServices;
            _client.HttpClient.DefaultRequestHeaders.Clear();
            _client.HttpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _configuration["GraphQLSettings:PlayerBearer"]);
        }
        public Task<List<BracketVictoryPathData>> GetBracketPathByPlayerId(int playerId) => GetBracketPathByPlayerIds([playerId]);
        public Task<List<BracketVictoryPathData>> GetBracketPathByPlayerIds(int[] playerIds)
        {
            ArgumentNullException.ThrowIfNull(playerIds);
            if (playerIds.Length == 0) return Task.FromResult(new List<BracketVictoryPathData>());
            if (playerIds.Any(id => id <= 0)) throw new ArgumentException("Player IDs must be valid.");

            return QueryBracketPaths("bp.player_id = ANY(@playerIds)", new { playerIds });
        }
        public Task<List<BracketVictoryPathData>> GetBracketPathByPlayerName(string playerName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
            if (playerName.Length > 100) throw new ArgumentException("Player name is too long.");

            return QueryBracketPaths("lower(p.player_name) = lower(@playerName)", new { playerName = playerName.Trim() });
        }
        public Task<List<BracketVictoryPathData>> GetBracketPathByTournamentSlug(string tournamentSlug)
        {
            var slug = StartggNormalization.Normalize(tournamentSlug);
            return QueryBracketPaths(slug.Contains('/') ? "tl.url_slug = @slug" : "split_part(tl.url_slug, '/event/', 2) = @slug", new { slug });
        }
        public async Task<List<PlayerData>> GetRegisteredPlayersByTournamentId(int[] tournamentIds)
        {
            if (tournamentIds.Length == 0 || tournamentIds.Length < 0) { List<PlayerData> badResult = new List<PlayerData>(); Console.WriteLine("TournamentId cannot be invalid"); return badResult; }

            var result = await QueryPlayerDataByTournamentId(tournamentIds);

            return result;
        }
        public async Task<PlayerGraphQLResult?> QueryPlayerDataFromStartgg(int tournamentLink)
        {
            return await QueryStartggPlayerData(tournamentLink);
        }
        public async Task<PhaseGroupGraphQL> QueryBracketDataFromStartggByBracketId(int bracketId)
        {
            return await QueryPhaseGroupDataByID(bracketId);
        }
        public async Task<List<PlayerStandingResult>> GetStandingsDataByPlayerIds(int[] playerIds, int[] tournamentIds)
        {
            return await QueryStandingsByPlayerIds(playerIds, tournamentIds);
        }
        public async Task<List<PlayerStandingResult>> GetStandingsDataByPlayerLinks(int[] playerLinks)
        {
            return await QueryStandingsByPlayerLinks(playerLinks);
        }
        public async Task<List<PlayerStandingResult>> QueryStartggPlayerStandings(int tournamentLink)
        {
            try
            {
                var data = await QueryStartggEventStandings(tournamentLink);

                var newStandingResults = MapStandingsData(data);

                if (newStandingResults.Count == 0) { Console.WriteLine("No Data found for this Tournament"); }

                return newStandingResults;
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ArgumentNullException($"Error found while Querying for Player Standings data {ex.Message} - {ex.StackTrace}");
            }
        }
        public async Task<List<PlayerStandingResult>> GetPlayerStandingResults(GetPlayerStandingsCommand command)
        {
            List<PlayerStandingResult> playerStandingResults = new List<PlayerStandingResult>();
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new NpgsqlCommand(@"SELECT standings.entrant_id, standings.player_id, standings.tournament_link, 
                                                        standings.placement, standings.entrants_num, standings.active, standings.last_updated,
                                                        players.player_name, tournament_links.event_link, tournament_links.id, tournament_links.url_slug, 
                                                        events.event_name
                                                        FROM standings
                                                        JOIN players ON standings.player_id = players.id
                                                        JOIN tournament_links ON standings.tournament_link = tournament_links.id
                                                        JOIN events ON events.link_id = tournament_links.id
                                                        WHERE standings.player_id = @Input
                                                        ORDER BY standings.active DESC;", conn))
                    {
                        cmd.Parameters.AddWithValue("@Input", command.PlayerId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows)
                            {
                                Console.WriteLine("No standings found for the provided player ID.");
                                return playerStandingResults;
                            }
                            while (await reader.ReadAsync())
                            {
                                playerStandingResults.Add(ParseStandingsRecords(reader));
                            }
                        }
                    }
                }
                return playerStandingResults;
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }
        }
        public async Task<List<PlayerStandingResult>> GetPlayerStandingsCodexModule(int[] playerIds, int[] tournamentIds, int[] gameIds, DateTime startDate = default, DateTime endDate = default)
        {
            var playerResults = new List<PlayerStandingResult>();

            if (playerIds.Length < 1) return playerResults;
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new NpgsqlCommand(@"SELECT standings.entrant_id, standings.player_id, standings.tournament_link, 
                                                        standings.placement, standings.entrants_num,
                                                        players.player_name, tournament_links.event_link,
                                                        tournament_links.url_slug, events.event_name, events.end_time, standings.last_updated
                                                        FROM standings
                                                        JOIN players ON standings.player_id = players.id
                                                        JOIN tournament_links ON standings.tournament_link = tournament_links.id
                                                        JOIN events ON events.link_id = tournament_links.event_link
                                                        WHERE standings.player_id = @PlayerArray 
                                                        and tournament_links.game_id = @TournamentsArray
                                                        and start_time = @StartTimeInput
                                                        and end_time = @EndTimeInput
                                                        and tournament_links.game_id = @GamesArray
                                                        ORDER BY players.player_name, events.end_time ASC;", conn))
                    {
                        cmd.Parameters.Add(_commonDatabaseServices.CreateDBIntArrayType("@TournamentsArray", tournamentIds));
                        cmd.Parameters.Add(_commonDatabaseServices.CreateDBIntArrayType("@PlayerArray", playerIds));
                        cmd.Parameters.AddWithValue("@StartTimeInput", startDate);
                        cmd.Parameters.AddWithValue("@EndTimeInput", endDate);
                        cmd.Parameters.AddWithValue("@GamesArray", gameIds);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows)
                            {
                                Console.WriteLine("No standings were found for given Ids. Check parameters...");
                                return playerResults;
                            }
                            while (await reader.ReadAsync())
                            {
                                playerResults.Add(ParseStandingsRecords(reader));
                            }
                        }
                    }
                    ;
                }
                return playerResults;
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }
        }
        public async Task<List<PlayerTournamentCard>> GetTournamentCardsByPlayerIDs(int[] playerIds)
        {
            if (playerIds.Length < 1) throw new ArgumentException("playerIds cannot be empty or invalid array");

            var playerCards = new List<PlayerTournamentCard>();
            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    const string sql = @"SELECT * FROM get_player_standings(@PlayerIds)";

                    var flatRows = await conn.QueryAsync<FlatPlayerStandings>(sql, new { PlayerIds = playerIds });

                    playerCards = flatRows.GroupBy(r => r.PlayerID)
                        .Select(g =>
                        {
                            var firstRecord = g.First();
                            return new PlayerTournamentCard
                            {
                                PlayerID = g.Key,
                                PlayerName = firstRecord.PlayerName,
                                PlayerResults = g.Take(10) //takes the top 10 from player
                                .Select(r => new PlayerStandingResult
                                {
                                    StandingDetails = new StandingDetails
                                    {
                                        GamerTag = firstRecord.PlayerName,
                                        TournamentId = r.Tournament_Link,
                                        Placement = r.Placement
                                    },
                                    LastUpdated = r.LastUpdated,
                                    EntrantsNum = r.EntrantsNum,
                                }).ToList()
                            };
                        }).ToList();
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException("Database error occurred: ", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException("Unexpected Error Occurred: ", ex);
            }

            return playerCards;
        }
        public async Task<UserPlayerData> GetUserDataByUserLink(int userLink)
        {
            return await QueryUserDataByUserLink(userLink);
        }
        public async Task<UserPlayerData> GetUserDataByUserSlug(string userSlug)
        {
            var result = new UserPlayerData
            {
                PlayerId = 0,
                PlayerEmail = "",
                PlayerName = "",
                userLink = 0,
                GameIds = []
            };
            try
            {
                var queryResult = await QueryStartggUserData(userSlug);
                if (queryResult == null) return result;

                return await MapUserPlayerDataAsync(result, queryResult);
            }
            catch (Exception)
            {

                throw;
            }
        }
        public Task<UserPlayerData> GetUserDataByPlayerName(string playerName)
        {
            throw new NotImplementedException();
        }
        public async Task<PlayerData> GetPlayerByName(string playerName)
        {
            var result = new PlayerData
            {
                Id = 0,
                PlayerName = "",
                PlayerLinkID = 0,
                UserLink = 0,
                LastUpdate = DateTime.UtcNow
            };
            return await QueryPlayersByPlayerName(playerName, result);
        }
        public async Task<PlayerData> GetPlayerDataById(int playerId)
        {
            var result = new PlayerData
            {
                Id = 0,
                PlayerName = "",
                PlayerLinkID = 0,
                UserLink = 0,
                LastUpdate = DateTime.UtcNow
            };
            return await QueryPlayersById(playerId, result);
        }
        private async Task<PlayerData> QueryPlayersById(int playerId, PlayerData result)
        {
            try
            {
                using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();

                const string sql = @"SELECT * FROM public.players where id = @PlayerId;";
                using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PlayerId", playerId);
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (!reader.HasRows) return result;
                    if (await reader.ReadAsync())
                    {
                        result.Id = reader.GetInt32(reader.GetOrdinal("id"));
                        result.PlayerName = reader.GetString(reader.GetOrdinal("player_name"));
                        result.PlayerLinkID = reader.GetInt32(reader.GetOrdinal("startgg_link"));
                        result.UserLink = reader.GetInt32(reader.GetOrdinal("user_link"));
                    }
                    return result;
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<List<Links>> GetPlayersByEntrantLinks(int[] entrantId)
        {
            return await QueryPlayersByEntrantLinks(entrantId);
        }
        private async Task<List<Links>> QueryPlayersByEntrantLinks(int[] entrantIds)
        {
            if (entrantIds.Length < 1)
            {
                Console.WriteLine("Entrant IDs cannot be empty or invalid array");
                return new List<Links>();
            }
            var result = new List<Links>();
            try
            {
                using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();
                using (var cmd = new NpgsqlCommand(@"SELECT player_id, entrant_id FROM standings WHERE entrant_id = ANY(@entrantIds)", conn))
                {
                    cmd.Parameters.AddWithValue("entrantIds", entrantIds);
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (!reader.HasRows)
                        {
                            Console.WriteLine("No player found for the provided entrant ID.");
                            return result;
                        }
                        while (await reader.ReadAsync())
                        {
                            result.Add(new Links
                            {
                                PlayerId = reader.GetInt32(reader.GetOrdinal("player_id")),
                                EntrantId = reader.GetInt32(reader.GetOrdinal("entrant_id"))
                            });
                        }
                    }
                }
                return result;
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private async Task<List<PlayerStandingResult>> QueryStandingsByPlayerLinks(int[] playerLinks)
        {
            if (playerLinks.Length < 1)
            {
                Console.WriteLine("Player Links cannot be empty or invalid array");
                return new List<PlayerStandingResult>();
            }
            var playerResults = new List<PlayerStandingResult>();

            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new NpgsqlCommand(@"SELECT s.entrant_id, p.startgg_link, s.player_id, s.tournament_link, s.placement, s.entrants_num, 
                                                        s.active, tl.url_slug, tl.event_link, s.last_updated 
                                                        FROM standings s 
                                                        JOIN tournament_links tl ON s.tournament_link = tl.id
                                                        JOIN players p ON p.id = s.player_id
                                                        WHERE p.startgg_link = ANY(@playerLinks)
                                                        ORDER BY entrants_num DESC;", conn))
                    {
                        cmd.Parameters.AddWithValue("playerLinks", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer, playerLinks);
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows) return playerResults;

                            while (await reader.ReadAsync())
                            {
                                playerResults.Add(new PlayerStandingResult
                                {
                                    EntrantsNum = reader.GetInt32(reader.GetOrdinal("entrants_num")),
                                    StandingDetails = new StandingDetails
                                    {
                                        IsActive = reader.GetBoolean(reader.GetOrdinal("active")),
                                        Placement = reader.GetInt32(reader.GetOrdinal("placement")),
                                        TournamentId = reader.GetInt32(reader.GetOrdinal("tournament_link")),
                                        TournamentName = _commonDatabaseServices.CleanUrlSlugName(reader.GetString(reader.GetOrdinal("url_slug"))),
                                        EventId = reader.GetInt32(reader.GetOrdinal("event_link"))
                                    },
                                    TournamentLinks = new Links
                                    {
                                        PlayerLinkId = reader.GetInt32(reader.GetOrdinal("startgg_link")),
                                        EntrantId = reader.GetInt32(reader.GetOrdinal("entrant_id")),
                                        PlayerId = reader.GetInt32(reader.GetOrdinal("player_id"))
                                    },
                                    LastUpdated = reader.GetDateTime(reader.GetOrdinal("last_updated"))
                                });
                            }
                            return playerResults;
                        }
                    }
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private async Task<List<PlayerStandingResult>> QueryStandingsByPlayerIds(int[] playerIds, int[] tournamentIds)
        {
            if (playerIds.Length < 1 || tournamentIds.Length < 1)
            {
                Console.WriteLine("Player or Tournament Ids cannot be empty or invalid array");
                return new List<PlayerStandingResult>();
            }
            var playerResults = new List<PlayerStandingResult>();

            try
            {
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new NpgsqlCommand(@"SELECT s.entrant_id, s.player_id, s.tournament_link, s.placement, s.entrants_num, s.active, tl.url_slug, tl.event_link, s.last_updated
                                                            FROM standings s JOIN tournament_links tl ON s.tournament_link = tl.id 
                                                            WHERE player_id = ANY(@playerIds) 
                                                            AND tournament_link = ANY(@tournamentIds);", conn))
                    {
                        cmd.Parameters.AddWithValue("playerIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer, playerIds);
                        cmd.Parameters.AddWithValue("tournamentIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer, tournamentIds);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!reader.HasRows)
                            {
                                Console.WriteLine("No standings found for the provided player IDs and tournament IDs.");
                                return playerResults;
                            }
                            while (await reader.ReadAsync())
                            {
                                playerResults.Add(new PlayerStandingResult
                                {
                                    EntrantsNum = reader.GetInt32(reader.GetOrdinal("entrants_num")),

                                    StandingDetails = new StandingDetails
                                    {
                                        IsActive = reader.GetBoolean(reader.GetOrdinal("active")),
                                        Placement = reader.GetInt32(reader.GetOrdinal("placement")),
                                        TournamentId = reader.GetInt32(reader.GetOrdinal("tournament_link")),
                                        TournamentName = _commonDatabaseServices.CleanUrlSlugName(reader.GetString(reader.GetOrdinal("url_slug"))),
                                        EventId = reader.GetInt32(reader.GetOrdinal("event_link"))
                                    },
                                    TournamentLinks = new Links
                                    {
                                        EntrantId = reader.GetInt32(reader.GetOrdinal("entrant_id")),
                                        PlayerId = reader.GetInt32(reader.GetOrdinal("player_id"))
                                    },
                                    LastUpdated = reader.GetDateTime(reader.GetOrdinal("last_updated"))
                                });
                            }
                            return playerResults;
                        }
                    }
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private async Task<PlayerData> QueryPlayersByPlayerName(string playerName, PlayerData result)
        {
            try
            {
                using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();

                const string sql = @"SELECT * FROM public.players where player_name like '%@PlayerName%';";
                using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PlayerName", playerName);

                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        if (!reader.HasRows) return result;

                        result.Id = reader.GetInt32(reader.GetOrdinal("id"));
                        result.PlayerName = reader.GetString(reader.GetOrdinal("player_name"));
                        result.PlayerLinkID = reader.GetInt32(reader.GetOrdinal("startgg_link"));
                        result.UserLink = reader.GetInt32(reader.GetOrdinal("user_link"));
                        result.LastUpdate = reader.GetDateTime(reader.GetOrdinal("last_updated"));
                    }
                    return result;
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private async Task<UserPlayerData> MapUserPlayerDataAsync(UserPlayerData result, UserGraphQLResult queryResult)
        {
            if (queryResult.UserNode.Player == null) return result;

            int existing = await CheckExistingPlayerbase(queryResult.UserNode.Player.Id);

            if (existing > 0) { result.PlayerId = existing; }
            else { result.PlayerId = 0; }
            result.LocalPlayerId = existing > 0 ? existing : null;
            result.StartggPlayerId = queryResult.UserNode.Player.Id;
            result.PlayerName = queryResult.UserNode.Player.GamerTag ?? "";
            result.userLink = queryResult.UserNode.Id;

            return result;
        }
        private async Task<int> CheckExistingPlayerbase(int playerLinkId)
        {
            using var conn = new NpgsqlConnection(_connectionString);
            try
            {
                await conn.OpenAsync();

                using var cmd = new NpgsqlCommand(@"SELECT * FROM players where startgg_link = @Input", conn);
                cmd.Parameters.AddWithValue("@Input", playerLinkId);
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        if (!reader.HasRows) return 0;

                        return reader.GetInt32(reader.GetOrdinal("id"));
                    }
                }
                return 0;
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }

        }
        private async Task<UserGraphQLResult?> QueryStartggUserData(string userSlug)
        {
            var query = @"query UserQuery($userSlug: String) { 
                            user(slug: $userSlug) { 
                                id name slug player { id gamerTag }}}";

            var request = new GraphQLHttpRequest
            {
                Query = query,
                Variables = new { userSlug }
            };

            var jsonSerializerSettings = new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include,
                MissingMemberHandling = MissingMemberHandling.Ignore,
                DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate
            };
            bool success = false;
            int retryCount = 0;
            const int maxRetries = 3;
            const int delay = 3000;

            while (!success && retryCount < maxRetries)
            {
                await _requestThrottler.WaitIfPaused();

                try
                {
                    var response = await _client.SendQueryAsync<JObject>(request);

                    if (response.Errors != null && response.Errors.Any())
                    {
                        throw new ApplicationException($"GraphQL errors: {string.Join(", ", response.Errors.Select(e => e.Message))}");
                    }

                    if (response.Data == null)
                    {
                        throw new ApplicationException("Failed to retrieve standing data");
                    }

                    var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                    var userData = JsonConvert.DeserializeObject<UserGraphQLResult>(tempJson, jsonSerializerSettings);
                    success = true;
                    return userData;
                }
                catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests || ex.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    Sengoku.Observability.OperationLog.Event("Dependency.Retry", ("Retryable", true));
                    var errorContent = ex.Content;
                    Console.WriteLine($"Rate limit exceeded: {errorContent}");
                    retryCount++;
                    if (retryCount >= maxRetries)
                    {
                        Console.WriteLine("Max retries reached. Pausing further requests.");
                        await _requestThrottler.PauseRequests(_client);
                    }
                    Console.WriteLine($"Too many requests. Retrying in {delay}ms... Attempt {retryCount}/{maxRetries}");
                    await Task.Delay(delay);
                }
                catch (Exception ex)
                {
                    Sengoku.Observability.OperationLog.Failure(ex);
                    Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                    return null;
                }
            }
            throw new ApplicationException("Failed to retrieve standing data after multiple attempts.");
        }
        private async Task<UserPlayerData> QueryUserDataByUserLink(int userLink)
        {
            var result = new UserPlayerData
            {
                PlayerId = 0,
                PlayerEmail = "",
                PlayerName = "",
                userLink = 0,
                GameIds = []
            };
            try
            {
                using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();

                const string sql = @"SELECT users.user_name, users.email, users.user_link, p.id, p.player_name FROM users 
                                        JOIN players p ON users.player_id = p.id 
                                        WHERE users.user_link = @UserLink;";

                using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserLink", userLink);

                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        if (!reader.HasRows) return result;

                        result.PlayerId = reader.GetInt32(reader.GetOrdinal("id"));
                        result.PlayerEmail = reader.GetString(reader.GetOrdinal("email"));
                        result.PlayerName = reader.GetString(reader.GetOrdinal("player_name"));
                        result.userLink = reader.GetInt32(reader.GetOrdinal("user_link"));
                    }
                    return result;
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.InnerException}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private PlayerStandingResult ParseStandingsRecords(NpgsqlDataReader reader)
        {
            return new PlayerStandingResult
            {
                StandingDetails = new StandingDetails
                {
                    IsActive = reader.IsDBNull(reader.GetOrdinal("active")) ? false : reader.GetBoolean(reader.GetOrdinal("active")),
                    Placement = reader.IsDBNull(reader.GetOrdinal("placement")) ? 0 : reader.GetInt32(reader.GetOrdinal("placement")),
                    GamerTag = reader.IsDBNull(reader.GetOrdinal("player_name")) ? "" : reader.GetString(reader.GetOrdinal("player_name")),
                    EventId = reader.IsDBNull(reader.GetOrdinal("event_link")) ? 0 : reader.GetInt32(reader.GetOrdinal("event_link")),
                    EventName = reader.IsDBNull(reader.GetOrdinal("event_name")) ? "" : reader.GetString(reader.GetOrdinal("event_name")),
                    TournamentId = reader.IsDBNull(reader.GetOrdinal("id")) ? 0 : reader.GetInt32(reader.GetOrdinal("id")),
                    TournamentName = reader.IsDBNull(reader.GetOrdinal("url_slug")) ? "" : reader.GetString(reader.GetOrdinal("url_slug"))
                },
                TournamentLinks = new Links
                {
                    EntrantId = reader.GetInt32(reader.GetOrdinal("entrant_id")),
                    PlayerId = reader.GetInt32(reader.GetOrdinal("player_id"))
                },
                EntrantsNum = reader.IsDBNull(reader.GetOrdinal("entrants_num")) ? 0 : reader.GetInt32(reader.GetOrdinal("entrants_num")),
                LastUpdated = reader.IsDBNull(reader.GetOrdinal("last_updated")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("last_updated")),
            };
        }
        private List<PlayerStandingResult> MapStandingsData(PlayerGraphQLResult? data)
        {
            List<PlayerStandingResult> mappedResult = new List<PlayerStandingResult>();
            if (data == null) return mappedResult;
            foreach (var tempNode in data.TournamentLink.Entrants.Nodes)
            {
                if (tempNode.Standing == null) continue;
                int numEntrants = data.TournamentLink.NumEntrants ?? 0;

                var newStandings = new PlayerStandingResult
                {
                    Response = "Open",
                    EntrantsNum = numEntrants,
                    LastUpdated = DateTime.UtcNow,
                    UrlSlug = data.TournamentLink.Slug,
                    StandingDetails = new StandingDetails
                    {
                        IsActive = tempNode.Standing.IsActive ?? false,
                        Placement = tempNode.Standing.Placement ?? 0,
                        GamerTag = tempNode.Participants?.FirstOrDefault()?.Player.GamerTag ?? "",
                        EventId = data.TournamentLink.EventLink.Id,
                        EventName = data.TournamentLink.EventLink.Name,
                        TournamentId = data.TournamentLink.Id,
                        TournamentName = data.TournamentLink.Name
                    },
                    TournamentLinks = new Links
                    {
                        EntrantId = tempNode.Id,
                        StandingId = tempNode.Standing.Id,
                        PlayerId = tempNode.Participants?.FirstOrDefault()?.Player?.Id ?? 0,
                    }
                };
                mappedResult.Add(newStandings);
            }
            return mappedResult;
        }
        public Task<PhaseGroupGraphQL> QueryBracketSnapshotGroup(int bracketId, CancellationToken ct) => QueryPhaseGroupDataByID(bracketId, ct: ct);
        private async Task<PhaseGroupGraphQL> QueryPhaseGroupDataByID(int phaseGroupId, int perPage = 50, CancellationToken ct = default)
        {
            if (phaseGroupId <= 0) throw new ArgumentException("A positive bracket ID is required.");
            const string query = """
                query PhaseGroupSets($phaseGroupId: ID!, $page: Int!, $perPage: Int!) {
                  phaseGroup(id: $phaseGroupId) { id displayIdentifier bracketType
                    sets(page: $page, perPage: $perPage, sortType: STANDARD) {
                      pageInfo { total totalPages page perPage }
                      nodes { id identifier round fullRoundText state winnerId
                        slots { id prereqId prereqType prereqPlacement seed { id isBye }
                          entrant { id name participants { player { id gamerTag } } } } }
                    }
                  }
                }
                """;
            var nodes = new Dictionary<string, SetNode>(StringComparer.Ordinal);
            PhaseGroup? captured = null;
            int pages = 1;
            int? expectedTotal = null;
            for (int page = 1; page <= pages; page++)
            {
                int requestedPage = page;
                var group = await ReadBracketQuery(new GraphQL.GraphQLRequest
                {
                    Query = query, Variables = new { phaseGroupId, page, perPage }
                }, data =>
                {
                    var raw = data["phaseGroup"] as JObject;
                    var value = raw?.ToObject<PhaseGroup>();
                    var info = (raw?["sets"] as JObject)?["pageInfo"] as JObject;
                    int? count = (int?)info?["totalPages"], total = (int?)info?["total"];
                    if (value?.Id != phaseGroupId || value.Sets?.Nodes == null || info == null ||
                        raw?["bracketType"]?.Type != JTokenType.String || count == null || total == null || total < 0 ||
                        count > 500 || (count < requestedPage && !(page == 1 && count == 0 && total == 0 && value.Sets.Nodes.Count == 0)) ||
                        (info["page"] != null && (int?)info["page"] != requestedPage) ||
                        value.Sets.Nodes.Any(node => string.IsNullOrWhiteSpace(node.Id)) ||
                        (captured != null && (count != pages || total != expectedTotal || value.BracketType != captured.BracketType)))
                        throw new ApplicationException("Start.gg returned incomplete bracket data or inconsistent pagination metadata.");
                    return (Value: value, Pages: count.Value, Total: total.Value);
                }, ct);
                captured ??= group.Value;
                pages = group.Pages;
                expectedTotal = group.Total;
                foreach (var node in group.Value.Sets.Nodes!)
                {
                    if (nodes.TryGetValue(node.Id, out var prior) &&
                        !JToken.DeepEquals(JToken.FromObject(prior), JToken.FromObject(node)))
                        throw new ApplicationException("The bracket changed during pagination. Request a fresh snapshot.");
                    nodes[node.Id] = node;
                }
            }
            if (captured == null || nodes.Count != expectedTotal)
                throw new ApplicationException("The bracket download is incomplete. No partial snapshot was saved.");
            captured.Sets.Nodes = nodes.Values.ToList();
            return new PhaseGroupGraphQL { PhaseGroup = captured };
        }
        public async Task<BracketLookupResult> LookupBracketPlayers(BracketLookupRequest request, CancellationToken ct)
        {
            var slug = StartggNormalization.BracketSlug(request.TournamentSlug);
            var result = new BracketLookupResult();
            if (!slug.Contains("/event/", StringComparison.Ordinal))
            {
                var events = await ReadBracketQuery(new GraphQL.GraphQLRequest { Query = """
                    query BracketEvents($slug: String!) { tournament(slug: $slug) {
                      id events(limit: 512) { id slug name type teamRosterSize { maxPlayers } videogame { name } } } }
                    """, Variables = new { slug } }, data => (data["tournament"] as JObject)?["events"] as JArray
                        ?? throw new ArgumentException("Tournament not found or its events are not public."), ct);
                if (events.Count >= 512) throw new ArgumentException("Please supply the specific game event URL for this tournament.");
                result.Events = events.Where(IsSinglesEvent).Select(e => new BracketEventChoice(
                    RequiredId(e), (string?)e["slug"] ?? throw new ApplicationException("Missing event slug."),
                    (string?)e["name"] ?? "Unknown", (string?)e.SelectToken("videogame.name"))).ToList();
                return result; // The caller chooses the game event explicitly.
            }
            if (request.StartggPlayerId is <= 0 || request.PlayerName?.Length > 100)
                throw new ArgumentException("Supply a positive player ID or a player name of at most 100 characters.");
            if (request.StartggPlayerId == null && string.IsNullOrWhiteSpace(request.PlayerName))
            {
                var ev = await ReadBracketQuery(new GraphQLRequest { Query = """
                    query BracketEventDiscovery($slug: String!) {
                      event(slug: $slug) { id slug name type teamRosterSize {maxPlayers} videogame {name} }
                    }
                    """, Variables = new { slug } }, data => {
                        if (data["event"] is not JObject value || !IsSinglesEvent(value))
                            throw new ArgumentException("A public singles event is required.");
                        return value;
                    }, ct);
                result.Events.Add(new(RequiredId(ev), (string?)ev["slug"] ?? slug,
                    (string?)ev["name"] ?? "Unknown", (string?)ev.SelectToken("videogame.name")));
                return result;
            }
            var entrants = await ReadBracketPages(page => new GraphQL.GraphQLRequest { Query = """
                query BracketEntrants($slug: String!, $page: Int!) {
                  event(slug: $slug) { id type teamRosterSize { maxPlayers }
                    entrants(query: {page: $page, perPage: 50}) {
                      pageInfo {total totalPages page} nodes {id participants {player {id gamerTag prefix}}} } } }
                """, Variables = new { slug, page } }, data =>
                {
                    var ev = data["event"];
                    if (ev == null || !IsSinglesEvent(ev)) throw new ArgumentException("A public singles event is required.");
                    return ev["entrants"];
                }, ct);
            foreach (var entrant in entrants)
            {
                var participants = entrant["participants"] as JArray;
                if (participants?.Count != 1 || participants[0]["player"] is not JObject player) continue;
                int id = RequiredId(player);
                string tag = (string?)player["gamerTag"] ?? "Unknown";
                string? prefix = ((string?)player["prefix"])?.Trim();
                string? name = request.PlayerName?.Trim();
                bool matchesName = string.Equals(tag, name, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(prefix) &&
                        (string.Equals($"{prefix} {tag}", name, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals($"{prefix} | {tag}", name, StringComparison.OrdinalIgnoreCase)));
                if (request.StartggPlayerId.HasValue ? id == request.StartggPlayerId : matchesName)
                    result.Players.Add(new(id, RequiredId(entrant), tag) { Prefix = prefix });
            }
            result.Players = result.Players.DistinctBy(x => (x.StartggPlayerId, x.EntrantId)).ToList();
            return result;
        }
        public async Task<BracketEventContext> QueryBracketEvent(string eventSlug, int playerId, CancellationToken ct)
        {
            var identity = await ReadBracketQuery(new GraphQL.GraphQLRequest { Query = """
                query BracketIdentity($playerId: ID!, $slug: String!) {
                  player(id: $playerId) { id user { id } }
                  event(slug: $slug) { id slug name state type startAt numEntrants teamRosterSize { maxPlayers } } }
                """, Variables = new { playerId, slug = eventSlug } }, data =>
                {
                    if ((int?)data.SelectToken("player.id") != playerId || data["event"] is not JObject ev || !IsSinglesEvent(ev))
                        throw new ArgumentException("The player and a public singles event are required.");
                    return (Event: ev.ToObject<BracketEventContext>()!, User: (int?)data.SelectToken("player.user.id"));
                }, ct);
            Entrant? entrant;
            if (identity.User is > 0)
                entrant = await ReadBracketQuery(new GraphQL.GraphQLRequest {
                    Query = "query BracketAssignment($slug: String!, $userId: ID!) { event(slug: $slug) { userEntrant(userId: $userId) { " + BracketEntrantFields + " } } }",
                    Variables = new { slug = eventSlug, userId = identity.User } }, data => data["event"]?["userEntrant"]?.ToObject<Entrant>(), ct);
            else
            {
                var choices = await LookupBracketPlayers(new() { TournamentSlug = eventSlug, StartggPlayerId = playerId }, ct);
                if (choices.Players.Count != 1) throw new ArgumentException("The player does not have one confirmed singles entrant in this event.");
                entrant = await ReadBracketQuery(new GraphQL.GraphQLRequest {
                    Query = "query BracketAssignmentByEntrant($entrantId: ID!) { entrant(id: $entrantId) { " + BracketEntrantFields + " } }",
                    Variables = new { entrantId = choices.Players[0].EntrantId } }, data => data["entrant"]?.ToObject<Entrant>(), ct);
            }
            if (entrant?.Participants?.Count != 1 || entrant.Participants[0].Player?.Id != playerId || entrant.Seeds == null)
                throw new ArgumentException("No confirmed singles assignment is available for this player in the event.");
            identity.Event.UserEntrant = entrant;
            return identity.Event;
        }
        public async Task<List<SetNode>> QueryBracketPlayedSets(int entrantId, int eventId, CancellationToken ct)
        {
            if (entrantId <= 0 || eventId <= 0) throw new ArgumentException("Positive entrant and event IDs are required.");
            var rows = await ReadBracketPages(page => new GraphQLRequest { Query = """
                query BracketPlayedSets($entrantId: ID!, $page: Int!) {
                  entrant(id: $entrantId) { id event {id}
                    paginatedSets(page: $page, perPage: 50, sortType: STANDARD, filters: {state: [3], showByes: true}) {
                      pageInfo {total totalPages page}
                      nodes { id identifier state round fullRoundText winnerId completedAt startedAt
                        displayScore(mainEntrantId: $entrantId) event {id}
                        phaseGroup {id displayIdentifier bracketType phase {id name phaseOrder}}
                        slots(includeByes: true) {id prereqId prereqType prereqPlacement seed {isBye}
                          entrant {id name participants {player {id gamerTag}}}
                          standing {stats {score {value displayValue}}} }
                      }
                    }
                  }
                }
                """, Variables = new { entrantId, page } }, data => {
                    if (data["entrant"] is not JObject entrant || (int?)entrant["id"] != entrantId ||
                        (int?)entrant.SelectToken("event.id") != eventId)
                        throw new ApplicationException("Start.gg returned inconsistent entrant history identity.");
                    return entrant["paginatedSets"];
                }, ct);
            var sets = rows.Select(row => row.ToObject<SetNode>()!).ToList();
            if (sets.Any(set => set.Event?.Id != eventId))
                throw new ApplicationException("Start.gg returned sets from another event.");
            return sets;
        }
        public async Task<BracketPlayerCard> QueryBracketPlayerCard(int playerId, DateTimeOffset asOf, CancellationToken ct)
        {
            var player = await ReadBracketQuery(new GraphQL.GraphQLRequest { Query = """
                query BracketPlayerProfile($playerId: ID!) { player(id: $playerId) {
                  id gamerTag user { id images(type: "profile") { url width height } } } }
                """, Variables = new { playerId } }, data => data["player"] as JObject
                    ?? throw new ApplicationException("Player profile is unavailable."), ct);
            if (RequiredId(player) != playerId) throw new ApplicationException("Player identity did not match.");
            var card = new BracketPlayerCard { StartggPlayerId = playerId, GamerTag = (string?)player["gamerTag"] ?? "Unknown",
                AsOf = asOf, WindowStart = asOf.AddMonths(-6) };
            var images = player.SelectToken("user.images") as JArray;
            card.ProfileImageUrl = images?.OfType<JObject>().OrderByDescending(i => (double?)i["width"] ?? 0).Select(i => (string?)i["url"])
                .FirstOrDefault(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https");
            if ((int?)player.SelectToken("user.id") is not > 0)
            {
                card.HistoryStatus = "Unavailable";
                return card; // A missing public account is not evidence of zero tournament history.
            }
            int userId = (int)player["user"]!["id"]!;
            // No date filter exists on UserEventsPaginationFilter. Read the complete connection,
            // then apply the window locally. recentStandings is capped at 20 and is insufficient.
            var events = await ReadBracketPages(page => new GraphQL.GraphQLRequest { Query = """
                query BracketPlayerHistory($userId: ID!, $page: Int!) {
                  user(id: $userId) { events(query: {page: $page, perPage: 25, filter: {eventType: 1}}) {
                    pageInfo {total totalPages page}
                    nodes { id slug name type startAt numEntrants teamRosterSize {maxPlayers}
                      videogame {id name} tournament {id name}
                      userEntrant(userId: $userId) { id isDisqualified participants {player {id}}
                        standing {placement isFinal} } } } } }
                """, Variables = new { userId, page } }, data => (data["user"] as JObject)?["events"], ct);
            var eligible = events.Where(e => IsSinglesEvent(e) && (long?)e["startAt"] >= card.WindowStart.ToUnixTimeSeconds()
                && (long?)e["startAt"] <= asOf.ToUnixTimeSeconds() && e["userEntrant"] is JObject entry
                && (bool?)entry["isDisqualified"] != true && entry["participants"] is JArray { Count: 1 } participants
                && (int?)participants[0].SelectToken("player.id") == playerId).ToList();
            card.TopGames = eligible.Where(e => (int?)e.SelectToken("videogame.id") > 0)
                .GroupBy(e => (int)e["videogame"]!["id"]!).Select(g => new BracketGameActivity(g.Key,
                    (string?)g.First()["videogame"]?["name"] ?? "Unknown", g.Count()))
                .OrderByDescending(g => g.EnteredEvents).ThenBy(g => g.GameId).Take(3).ToList();
            card.BestPlacements = eligible.Where(e => (bool?)e.SelectToken("userEntrant.standing.isFinal") == true
                && (int?)e.SelectToken("userEntrant.standing.placement") > 0 && (int?)e.SelectToken("tournament.id") > 0)
                .Select(e => new BracketPlacement(RequiredId(e["tournament"]!), (string?)e["tournament"]?["name"] ?? "Unknown",
                    RequiredId(e), (string?)e["slug"] ?? "", (string?)e["name"] ?? "Unknown", (int?)e.SelectToken("videogame.id") ?? 0,
                    (string?)e.SelectToken("videogame.name") ?? "Unknown", (int)e["userEntrant"]!["standing"]!["placement"]!,
                    (int?)e["numEntrants"] ?? 0, DateTimeOffset.FromUnixTimeSeconds((long)e["startAt"]!)))
                .OrderBy(p => p.Placement).ThenByDescending(p => p.Entrants).ThenByDescending(p => p.StartTime)
                .ThenBy(p => p.EventId).DistinctBy(p => p.TournamentId).Take(5).ToList();
            return card;
        }
        private static bool IsSinglesEvent(JToken ev) => ev is JObject && (int?)ev["type"] == 1 && ((int?)ev.SelectToken("teamRosterSize.maxPlayers") ?? 1) == 1;
        private static int RequiredId(JToken node) => (int?)node["id"] is > 0 and var id ? id : throw new ApplicationException("Missing Start.gg identity.");
        private async Task<List<JToken>> ReadBracketPages(Func<int, GraphQL.GraphQLRequest> request,
            Func<JObject, JToken?> select, CancellationToken ct)
        {
            var nodes = new Dictionary<int, JToken>();
            int pages = 1; int? total = null;
            for (int page = 1; page <= pages; page++)
            {
                var connection = await ReadBracketQuery(request(page), data =>
                {
                    var value = select(data) as JObject;
                    var pageInfo = value?["pageInfo"] as JObject;
                    int? count = (int?)pageInfo?["totalPages"], expected = (int?)pageInfo?["total"];
                    if (value?["nodes"] is not JArray rows || count is null or < 0 or > 500 || expected is null or < 0 ||
                        (count < page && !(page == 1 && count == 0 && expected == 0 && rows.Count == 0)) ||
                        ((int?)pageInfo?["page"] is int reported && reported != page) ||
                        (total != null && (count != pages || total != expected)))
                        throw new ApplicationException("Incomplete or changing Start.gg pagination.");
                    return (Rows: rows, Pages: count.Value, Total: expected.Value);
                }, ct);
                pages = connection.Pages; total = connection.Total;
                foreach (var node in connection.Rows)
                {
                    int id = RequiredId(node);
                    if (nodes.TryGetValue(id, out var prior) && !JToken.DeepEquals(prior, node))
                        throw new ApplicationException("Start.gg data changed during pagination.");
                    nodes[id] = node;
                }
            }
            if (nodes.Count != total) throw new ApplicationException("Start.gg returned an incomplete collection.");
            return nodes.Values.ToList();
        }
        // Every page must succeed. A failed later page must never turn into a completed partial snapshot.
        private async Task<T> ReadBracketQuery<T>(GraphQLRequest request, Func<JObject, T> read, CancellationToken ct = default)
        {
            static bool RetryableStatus(HttpStatusCode? status) => status == null ||
                status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;
            var exhausted = new HashSet<string>(StringComparer.Ordinal);
            int ordinaryFailures = 0, rateLimits = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await _requestThrottler.WaitIfPaused().WaitAsync(ct);
                try
                {
                    var response = await _client.SendQueryAsync<JObject>(request, ct);
                    if (response.Errors is { Length: > 0 } || response.Data == null)
                        throw new ApplicationException("Start.gg did not return a complete GraphQL response.");
                    return read(response.Data);
                }
                catch (OperationCanceledException) { throw; }
                // Selectors deliberately reject invalid public player/event requests. Keep
                // their type/message so HTTP callers and snapshot termination can classify them.
                catch (ArgumentException) { throw; }
                catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    Sengoku.Observability.OperationLog.Event("Dependency.Retry", ("Retryable", true));
                    if (++rateLimits < 3) { await Task.Delay(1000, ct); continue; }
                    exhausted.Add(_client.HttpClient.DefaultRequestHeaders.Authorization?.Parameter ?? "");
                    await _requestThrottler.PauseRequests(_client, exhausted).WaitAsync(ct);
                    if (exhausted.Contains(_client.HttpClient.DefaultRequestHeaders.Authorization?.Parameter ?? ""))
                        throw new ApplicationException("Bracket query failed after exhausting the token rotation; no partial snapshot was saved.", ex);
                    rateLimits = 0;
                }
                catch (Exception ex) when (ex is ApplicationException or JsonException ||
                    ex is HttpRequestException http && RetryableStatus(http.StatusCode) ||
                    ex is GraphQLHttpRequestException graphQl && RetryableStatus(graphQl.StatusCode))
                {
                    if (++ordinaryFailures >= 3)
                        throw new ApplicationException("Bracket query failed after 3 attempts; no partial snapshot was saved.", ex);
                    await Task.Delay(1000, ct);
                }
            }
        }
        private async Task<PlayerGraphQLResult> QueryStartggPlayerData(int tournamentLink, int perPage = 80)
        {
            var tempQuery = @"query EventEntrants($perPage: Int!, $pageNum: Int!, $eventId: ID!) {
                    event(id: $eventId) {
                        id
                        name
                        tournament { id, name }
                        slug
                        numEntrants
                        entrants(query: {perPage: $perPage, page: $pageNum filter: {}}) {
                            nodes { id, paginatedSets(sortType: ROUND) {
                                            nodes { round, displayScore, winnerId }},
                                        participants { 
                                            id, player { 
                                                id, gamerTag },
                                                user {
                                                    id }} 
                                        standing { id, placement, isFinal }}
                            pageInfo { total totalPages page perPage sortBy filter}}}}";

            var jsonSerializerSettings = new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include,
                MissingMemberHandling = MissingMemberHandling.Ignore,
                DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate
            };

            var allNodes = new List<CommonEntrantNode>();
            string currentEventLinkName = string.Empty;
            int currentEventLinkId = 0;
            int currentPage = 1;
            int totalPages = 1;
            string currentTournamentLinkName = string.Empty;
            int currentTournamentLinkId = 0;
            int currentEntrantsNum = 0;
            string currentTournamentLinkSlug = string.Empty;

            for (; currentPage <= totalPages; currentPage++)
            {
                var request = new GraphQLHttpRequest
                {
                    Query = tempQuery,
                    Variables = new
                    {
                        perPage,
                        eventId = tournamentLink,
                        pageNum = currentPage
                    }
                };

                bool success = false;
                int retryCount = 0;
                int rateLimitFailures = 0;
                var exhaustedTokens = new HashSet<string>(StringComparer.Ordinal);
                const int maxRetries = 3;
                const int delay = 1000;

                while (!success && retryCount < maxRetries)
                {
                    await _requestThrottler.WaitIfPaused();

                    try
                    {
                        var response = await _client.SendQueryAsync<JObject>(request);

                        if (response.Errors != null && response.Errors.Any())
                        {
                            throw new ApplicationException($"GraphQL errors: {string.Join(", ", response.Errors.Select(e => e.Message))}");
                        }

                        if (response.Data == null)
                        {
                            throw new ApplicationException("start.gg returned null player data without GraphQL errors.");
                        }

                        var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                        var playerData = JsonConvert.DeserializeObject<PlayerGraphQLResult>(tempJson, jsonSerializerSettings);

                        var eventData = playerData?.TournamentLink;
                        var entrants = eventData?.Entrants;
                        var reportedPages = entrants?.PageInfo?.TotalPages;
                        if (eventData == null || entrants?.Nodes == null || reportedPages == null ||
                            (reportedPages < currentPage && !(currentPage == 1 && reportedPages == 0 && entrants.Nodes.Count == 0)))
                            throw new ApplicationException("start.gg returned incomplete player data or invalid pagination metadata.");

                        // Append only after validating the whole page so a retry cannot duplicate nodes.
                        allNodes.AddRange(entrants.Nodes);

                        currentEventLinkName = eventData.EventLink?.Name ?? string.Empty;
                        currentEventLinkId = eventData.EventLink?.Id ?? 0;
                        currentTournamentLinkName = eventData.Name ?? string.Empty;
                        currentTournamentLinkSlug = eventData.Slug ?? string.Empty;
                        currentTournamentLinkId = eventData.Id;
                        currentEntrantsNum = eventData.NumEntrants ?? 0;

                        // Update pagination info for the next iteration
                        totalPages = reportedPages.Value;
                        Console.WriteLine($"Current PlayerStandings Page: {currentPage}/{totalPages}");
                        success = true;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        Sengoku.Observability.OperationLog.Event("Dependency.Retry", ("Retryable", true));
                        rateLimitFailures++;
                        if (rateLimitFailures < maxRetries)
                        {
                            await Task.Delay(delay);
                            continue;
                        }

                        exhaustedTokens.Add(_client.HttpClient.DefaultRequestHeaders.Authorization?.Parameter ?? string.Empty);
                        Console.WriteLine($"Rate limit reached for {tournamentLink}, page {currentPage}. Pausing and switching bearer; keeping completed pages.");
                        await _requestThrottler.PauseRequests(_client, exhaustedTokens);
                        var nextToken = _client.HttpClient.DefaultRequestHeaders.Authorization?.Parameter ?? string.Empty;
                        if (exhaustedTokens.Contains(nextToken))
                            throw new ApplicationException(
                                $"All available bearer tokens are rate limited for {tournamentLink}, page {currentPage}. Aborting operation after exhausting the token rotation.", ex);

                        rateLimitFailures = 0;
                    }
                    catch (Exception ex)
                    {
                        Sengoku.Observability.OperationLog.Failure(ex);
                        retryCount++;
                        if (retryCount >= maxRetries)
                        {
                            // Throw out of both loops; never advance to another page after exhaustion.
                            throw new ApplicationException(
                                $"Failed to retrieve player data for {tournamentLink}, page {currentPage}, after {maxRetries} attempts. Aborting operation.", ex);
                        }
                        Console.WriteLine($"Player query failed for {tournamentLink}, page {currentPage}, attempt {retryCount}/{maxRetries}: {ex.Message}. Retrying in {delay}ms.");
                        await Task.Delay(delay);
                    }
                }
            }

            // Return the aggregated result
            var result = new PlayerGraphQLResult
            {
                TournamentLink = new CommonEventNode
                {
                    Id = tournamentLink,
                    Name = currentTournamentLinkName,
                    Slug = currentTournamentLinkSlug,
                    NumEntrants = currentEntrantsNum,
                    Entrants = new CommonEntrantList
                    {
                        Nodes = allNodes
                    },
                    EventLink = new CommonTournament
                    {
                        Id = currentEventLinkId,
                        Name = currentEventLinkName
                    }
                }
            };
            return result;
        }
        private async Task<PlayerGraphQLResult?> QueryStartggEventStandings(int tournamentLink, int perPage = 50)
        {
            var tempQuery = @"query EventEntrants($eventId: ID!, $perPage: Int!) {
                                event(id: $eventId) { id name numEntrants slug tournament {
                                    id name } entrants(query: {perPage: $perPage}) {
                                        nodes { id participants {
                                            id player { id gamerTag }} standing { id placement isFinal }}
                                    pageInfo { total totalPages page perPage sortBy filter }}}}";

            var request = new GraphQLHttpRequest
            {
                Query = tempQuery,
                Variables = new
                {
                    tournamentLink,
                    perPage
                }
            };

            var jsonSerializerSettings = new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include,
                MissingMemberHandling = MissingMemberHandling.Ignore,
                DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate
            };
            bool success = false;
            int retryCount = 0;
            const int maxRetries = 3;
            const int delay = 3000;

            while (!success && retryCount < maxRetries)
            {
                await _requestThrottler.WaitIfPaused();

                try
                {
                    var response = await _client.SendQueryAsync<JObject>(request);

                    if (response.Errors != null && response.Errors.Any())
                    {
                        throw new ApplicationException($"GraphQL errors: {string.Join(", ", response.Errors.Select(e => e.Message))}");
                    }

                    if (response.Data == null)
                    {
                        throw new ApplicationException("Failed to retrieve standing data");
                    }

                    var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                    var standingsData = JsonConvert.DeserializeObject<PlayerGraphQLResult>(tempJson, jsonSerializerSettings);
                    success = true;
                    return standingsData;
                }
                catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests || ex.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    Sengoku.Observability.OperationLog.Event("Dependency.Retry", ("Retryable", true));
                    var errorContent = ex.Content;
                    Console.WriteLine($"Rate limit exceeded: {errorContent}");
                    retryCount++;
                    if (retryCount >= maxRetries)
                    {
                        Console.WriteLine("Max retries reached. Pausing further requests.");
                        await _requestThrottler.PauseRequests(_client);
                    }
                    Console.WriteLine($"Too many requests. Retrying in {delay}ms... Attempt {retryCount}/{maxRetries}");
                    await Task.Delay(delay);
                }
                catch (Exception ex)
                {
                    Sengoku.Observability.OperationLog.Failure(ex);
                    Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                    return null;
                }
            }
            throw new ApplicationException("Failed to retrieve standing data after multiple attempts.");
        }
        public async Task<PastEventPlayerData> QueryStartggPreviousEventData(int playerId, string gamerTag, int perPage = 10)
        {
            var tempQuery = @"query UserPreviousEventsQuery($playerId: ID!, $perPage: Int!, $playerName: String!) {
                                    player(id: $playerId) {id, gamerTag
                                    user { id
                                        events(query: {perPage: $perPage, filter: {location: {countryCode: ""US""}}}) {
                                        nodes { id name numEntrants slug
                                            tournament { id name }
                                            entrants(query: { filter: {name: $playerName}}) {
                                            nodes { id
                                                paginatedSets(sortType: ROUND) {
                                                nodes { round displayScore winnerId }}
                                                participants { id player { id gamerTag }}
                                                standing { id placement isFinal }}}}
                                        pageInfo { total totalPages page perPage}}}}}";

            var allNodes = new List<CommonEventNode>();
            int currentPage = 1;
            int totalPages = int.MaxValue; // Initialize to a large number

            for (; currentPage <= totalPages; currentPage++)
            {
                var request = new GraphQLHttpRequest
                {
                    Query = tempQuery,
                    Variables = new
                    {
                        playerId,
                        perPage,
                        playerName = gamerTag,
                        pageNum = currentPage
                    }
                };

                bool success = false;
                int retryCount = 0;
                const int maxRetries = 3;
                const int delay = 3000;

                while (!success && retryCount < maxRetries)
                {
                    await _requestThrottler.WaitIfPaused();

                    try
                    {
                        var response = await _client.SendQueryAsync<JObject>(request);

                        if (response.Errors != null && response.Errors.Any())
                        {
                            throw new ApplicationException($"GraphQL errors: {string.Join(", ", response.Errors.Select(e => e.Message))}");
                        }

                        if (response.Data == null)
                        {
                            throw new ApplicationException("Failed to retrieve standing data");
                        }

                        var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                        var playerData = JsonConvert.DeserializeObject<PastEventPlayerData>(tempJson);

                        if (playerData?.PlayerQuery?.User?.Events?.Nodes != null)
                        {
                            allNodes.AddRange(playerData.PlayerQuery.User.Events.Nodes);
                            Console.WriteLine("Tournament Node Added");
                        }

                        // Update pagination info for the next iteration
                        var pageInfo = playerData?.PlayerQuery?.User?.Events?.PageInfo;
                        if (pageInfo != null)
                        {
                            totalPages = pageInfo.TotalPages ?? 1;
                            Console.WriteLine($"Current PlayerStandings Page: {currentPage}/{totalPages}");
                        }

                        success = true;
                    }
                    catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests || ex.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        Sengoku.Observability.OperationLog.Event("Dependency.Retry", ("Retryable", true));
                        var errorContent = ex.Content;
                        Console.WriteLine($"Rate limit exceeded: {errorContent}");
                        retryCount++;
                        if (retryCount >= maxRetries)
                        {
                            Console.WriteLine("Max retries reached. Pausing further requests.");
                            await _requestThrottler.PauseRequests(_client);
                        }
                        Console.WriteLine($"Too many requests. Retrying in {delay}ms... Attempt {retryCount}/{maxRetries}");
                        await Task.Delay(delay);
                    }
                    catch (Exception ex)
                    {
                        Sengoku.Observability.OperationLog.Failure(ex);
                        Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                    }
                }
            }

            // Construct the final result using the paginated results
            var result = new PastEventPlayerData
            {
                PlayerQuery = new CommonPlayer
                {
                    Id = playerId,
                    GamerTag = gamerTag,
                    User = new CommonUser
                    {
                        Events = new CommonEvents
                        {
                            Nodes = allNodes
                        }
                    }
                }
            };
            return result;
        }
        private async Task<List<PlayerData>> QueryPlayerDataByTournamentId(int[] tournamentLinks)
        {
        List<PlayerData> playerResult = new List<PlayerData>();
        try
        {
            using (var conn = new NpgsqlConnection(_connectionString))
            {
                await conn.OpenAsync();
                using (var cmd = new NpgsqlCommand(@"SELECT * FROM get_players_by_tournament_link(@TournamentLinks)", conn))
                {
                    cmd.Parameters.Add(_commonDatabaseServices.CreateDBIntArrayType("@TournamentLinks", tournamentLinks));

                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (!reader.HasRows)
                        {
                            Console.WriteLine("No players found with that TournamentLink Id");
                            return playerResult;
                        }
                        while (await reader.ReadAsync())
                        {
                            playerResult.Add(new PlayerData
                            {
                                Id = reader.GetInt32(reader.GetOrdinal("id")),
                                PlayerName = reader.GetString(reader.GetOrdinal("player_name")),
                                UserLink = reader.GetInt32(reader.GetOrdinal("user_link")),
                                PlayerLinkID = reader.GetInt32(reader.GetOrdinal("startgg_link")),
                                LastUpdate = reader.GetDateTime(reader.GetOrdinal("last_updated"))
                            });
                        }
                    }
                }
            }
            return playerResult;
        }
        catch (NpgsqlException ex)
        {
            Sengoku.Observability.OperationLog.Failure(ex);
            throw new ApplicationException("Database error occurred: ", ex);
        }
        catch (Exception ex)
        {
            Sengoku.Observability.OperationLog.Failure(ex);
            throw new ApplicationException("Unexpected Error Occurred: ", ex);
        }
        }
        private async Task<List<BracketVictoryPathData>> QueryBracketPaths(string filter, object parameters)
            {
                // filter contains only the fixed expressions above; all user data is bound.
                const string select = """
                SELECT bp.id AS BracketPathId, bp.bracket_id AS BracketId, bp.tournament_link AS TournamentLink,
                    bp.tournament_name AS TournamentName, bp.event_link AS EventLink, bp.round_num AS RoundNum,
                    bp.player_id AS PlayerId, p.player_name AS PlayerName, p.startgg_link AS PlayerStartggLink,
                    tl.url_slug AS TournamentSlug, tl.startgg_state AS StartggState, tl.start_time AS StartTime, tl.end_time AS EndTime,
                    bp.last_updated AS LastUpdated, COALESCE(bp.entrant_id, s.entrant_id, 0) AS EntrantId,
                    s.placement AS Placement, s.entrants_num AS EntrantsNum, s.active AS IsActive, s.last_updated AS StandingUpdated,
                    ts.id AS SetId, ts.playerone_id AS PlayerOneId, ts.playertwo_id AS PlayerTwoId,
                    ts.playerone_name AS PlayerOneName, ts.playertwo_name AS PlayerTwoName,
                    ts.entrantone_id AS EntrantOneId, ts.entranttwo_id AS EntrantTwoId, ts.path_step AS PathStep, ts.path_set_id AS PathSetId
                FROM bracket_paths bp
                JOIN players p ON p.id = bp.player_id
                LEFT JOIN tournament_links tl ON tl.id = bp.tournament_link
                LEFT JOIN LATERAL (SELECT * FROM standings st WHERE st.player_id = bp.player_id AND st.tournament_link = bp.tournament_link
                    ORDER BY st.last_updated DESC NULLS LAST, st.entrant_id LIMIT 1) s ON true
                LEFT JOIN LATERAL unnest(bp.set_ids) WITH ORDINALITY selected(set_id, position) ON true
                LEFT JOIN tournament_sets ts ON ts.id = selected.set_id
                WHERE
                """;
                await using var conn = new NpgsqlConnection(_connectionString);

                var rows = await conn.QueryAsync<FlatBracketPathEntrantCards>(select + " " + filter +
                    " ORDER BY tl.start_time DESC NULLS LAST, bp.id, ts.path_step NULLS LAST, selected.position", parameters);
                return MapBracketPaths(rows);
            }
        internal static List<BracketVictoryPathData> MapBracketPaths(IEnumerable<FlatBracketPathEntrantCards> rows) => rows
            .GroupBy(r => new { r.PlayerId, r.BracketPathId }).Select(group => {
                var first = group.First();
                var standings = new List<PlayerStandingResult>();
                if (first.Placement.HasValue)
                    standings.Add(new PlayerStandingResult
                    {
                        StandingDetails = new StandingDetails
                        {
                            GamerTag = first.PlayerName,
                            TournamentId = first.TournamentLink,
                            EventId = first.EventLink,
                            TournamentName = first.TournamentName,
                            Placement = first.Placement.Value,
                            IsActive = first.IsActive
                        },

                        TournamentLinks = new Links { PlayerId = first.PlayerId, PlayerLinkId = first.PlayerStartggLink, EntrantId = first.EntrantId },

                        EntrantsNum = first.EntrantsNum,
                        UrlSlug = first.TournamentSlug,
                        LastUpdated = first.StandingUpdated ?? first.LastUpdated
                    });
                return new BracketVictoryPathData
                {
                    BracketPathId = first.BracketPathId,
                    BracketId = first.BracketId,
                    PlayerStartggLink = first.PlayerStartggLink,
                    TournamentLinkID = first.TournamentLink,
                    EventLinkID = first.EventLink,
                    TournamentName = first.TournamentName,
                    TournamentSlug = first.TournamentSlug,
                    RoundNum = first.RoundNum,
                    StartTime = first.StartTime,
                    EndTime = first.EndTime,
                    Lifecycle = first.StartggState is "COMPLETED" or "3" ? "Completed" : first.StartggState is "ACTIVE" or "2" ? "InProgress" : first.StartTime > DateTime.UtcNow ? "Upcoming" : first.EndTime <= DateTime.UtcNow ? "Completed" :
                        first.StartTime <= DateTime.UtcNow && first.EndTime > DateTime.UtcNow ? "InProgress" : "Unknown",
                    PlayerTournamentCard = new PlayerTournamentCard
                    {
                        PlayerID = first.PlayerId,
                        PlayerName = first.PlayerName,
                        EntrantID = first.EntrantId,
                        PlayerResults = standings
                    },
                    EntrantSetCards = group.Where(row => row.SetId > 0).Select(row => new EntrantSetCard
                    {
                        SetID = row.SetId.ToString(),
                        PlayerOneID = row.PlayerOneId,
                        PlayerTwoID = row.PlayerTwoId,
                        EntrantOneID = row.EntrantOneId,
                        EntrantTwoID = row.EntrantTwoId,
                        EntrantOneName = row.PlayerOneName,
                        EntrantTwoName = row.PlayerTwoName,
                        PathStep = row.PathStep,
                        PathSetId = row.PathSetId
                    }).ToList()
                };
            }).ToList();
    }
}
