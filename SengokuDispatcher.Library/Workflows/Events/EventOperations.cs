using SengokuDispatcher.Library.Services.Common.Interfaces;
using Dapper;
using GraphQL.Client.Http;
using Microsoft.Extensions.Configuration;
using NetTopologySuite.Geometries;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.Regions;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Common.Interfaces;
using SengokuProvider.Library.Services.Events;
using SengokuDispatcher.Library.Models.Messaging;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Workflows.Events
{
    public class EventOperations : IEventOperations
    {
        private readonly IntakeValidator _validator;
        private readonly GraphQLHttpClient _client;
        private readonly IEventQueryService _queryService;
        private readonly RequestThrottler _requestThrottler;
        private readonly IConfiguration _config;
        private readonly IAzureBusApiService _azureBusApiService;
        private readonly IEventIntakeService _intakeService;

        private readonly string _connectionString;
        public EventOperations(string connectionString, IConfiguration configuration, GraphQLHttpClient client, IEventQueryService eventQueryService,
            IAzureBusApiService busApiService, IntakeValidator validator, RequestThrottler throttler, IEventIntakeService intakeService)
        {
            _config = configuration;
            _connectionString = connectionString;
            _validator = validator;
            _client = client;
            _queryService = eventQueryService;
            _requestThrottler = throttler;
            _azureBusApiService = busApiService;
            _intakeService = intakeService;

            _client.HttpClient.DefaultRequestHeaders.Clear();
            _client.HttpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _config["GraphQLSettings:EventBearer"]);
        }
        #region Create Tournament Data
        public async Task<List<int>> IntakeTournamentData(IntakeEventsByLocationCommand intakeCommand)
        {
            try
            {
                EventGraphQLResult newEventData = await QueryStartggTournamentsByState(intakeCommand);

                var intakeResult = new List<int>();
                var eventsResult = await ProcessEventData(newEventData);
                intakeResult.Add(eventsResult.Item1);
                intakeResult.Add(eventsResult.Item2);

                Console.WriteLine($"Addresses Inserted: {eventsResult.Item1} - Events Inserted: {eventsResult.Item2}");

                intakeResult.Add(await ProcessTournamentData(newEventData));

                return intakeResult;
            }
            catch (ArgumentException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw;
            }
        }
        public async Task<List<int>> IntakeOnlineTournamentData(IntakeOnlineEventsCommand command)
        {
            try
            {
                EventGraphQLResult newEventData = await QueryStartggOnlineTournamentDataByGameIDs(command);
                var intakeResult = new List<int>();
                var eventsResult = await ProcessOnlineEventData(newEventData);
                intakeResult.Add(eventsResult);

                Console.WriteLine($"Online Events Inserted: {eventsResult}");

                intakeResult.Add(await ProcessOnlineTournamentData(newEventData));

                return intakeResult;
            }
            catch (ArgumentException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw;
            }
        }
        public async Task<int> IntakeTournamentIdData(LinkTournamentByEventIdCommand command)
        {
            EventGraphQLResult? newEventData = await QueryStartggTournamentDataByEventLink(command.EventLinkId);
            if (newEventData == null) { return 0; }

            var eventsResult = await ProcessEventData(newEventData);
            Console.WriteLine($"Addresses Inserted: {eventsResult.Item1} - Events Inserted: {eventsResult.Item2}");

            return await ProcessTournamentData(newEventData);
        }
        public async Task<int> IntakeTournamentsByLinkId(int[] tournamentLinks)
        {
            if (tournamentLinks == null || tournamentLinks.Length == 0) throw new ArgumentNullException("Tournament Links cannot be empty or null");
            var intakeResult = new List<int>();
            try
            {
                var tournamentBatch = new List<TournamentLinkGraphQLResult?>();

                foreach (var link in tournamentLinks)
                {
                    tournamentBatch.Add(await QueryStartggTournamentDataByLinkId(link));
                }

                var builtTournaments = BuildTournamentData(tournamentBatch);
                var totalSuccess = await _intakeService.InsertNewTournamentData(0, builtTournaments);

                Console.WriteLine($"Sending Tournament Links for Player Intake");
                foreach (var tournamentLink in builtTournaments)
                {
                    await SendTournamentPlayerIntakeMessage(tournamentLink.Id);
                }
                return totalSuccess;
            }
            catch (NpgsqlException ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.StackTrace}", ex);
            }
            catch (ArgumentException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                Console.WriteLine($"Error While Processing: {ex.Message} - {ex.StackTrace}");
                return 0;
            }
        }
        public async Task<int> IntakeEventsByGameId(IntakeEventsByGameIdCommand intakeCommand)
        {
            try
            {
                EventGraphQLResult? newEventData = await QueryStartggEventsByGameId(intakeCommand);
                if (newEventData == null) { return 0; }

                return await ProcessTournamentData(newEventData);
            }
            catch (ArgumentException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<bool> SendTournamentLinkEventMessage(int eventLinkId)
        {
            if (string.IsNullOrEmpty(_config["ServiceBusSettings:eventreceivedqueue"]) || _config == null)
            {
                Console.WriteLine("Service Bus Settings Cannot be empty or null");
                return false;
            }
            try
            {
                var newCommand = new EventReceivedData
                {
                    Command = new LinkTournamentByEventIdCommand
                    {
                        EventLinkId = eventLinkId,
                        Topic = CommandRegistry.LinkTournamentByEvent,
                    },
                    MessagePriority = MessagePriority.SystemIntake
                };
                var messageJson = JsonConvert.SerializeObject(newCommand, JsonSettings.DefaultSettings);
                var result = await _azureBusApiService.SendBatchAsync(_config["ServiceBusSettings:eventreceivedqueue"], messageJson);

                if (!result)
                {
                    Console.WriteLine("Failed to Send Service Bus Message to Event Received Queue. Check Data");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<bool> SendEventIntakeLocationMessage(IntakeEventsByLocationCommand command)
        {
            if (string.IsNullOrEmpty(_config["ServiceBusSettings:eventreceivedqueue"]) || _config == null)
            {
                Console.WriteLine("Service Bus Settings Cannot be empty or null");
                return false;
            }
            try
            {
                var newCommand = new EventReceivedData
                {
                    Command = new IntakeEventsByLocationCommand
                    {
                        PerPage = command.PerPage,
                        StateCode = command.StateCode,
                        StartDate = command.StartDate,
                        EndDate = command.EndDate,
                        Topic = CommandRegistry.IntakeEventsByLocation
                    },
                    MessagePriority = MessagePriority.SystemIntake
                };
                var messageJson = JsonConvert.SerializeObject(newCommand, JsonSettings.DefaultSettings);
                var result = await _azureBusApiService.SendBatchAsync(_config["ServiceBusSettings:eventreceivedqueue"], messageJson);

                if (!result)
                {
                    Console.WriteLine("Failed to Send Service Bus Message to Event Received Queue. Check Data");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<bool> SendEventIntakeOnlineMessage(IntakeOnlineEventsCommand eventCmd)
        {
            if (string.IsNullOrEmpty(_config["ServiceBusSettings:eventreceivedqueue"]) || _config == null)
            {
                Console.WriteLine("Service Bus Settings Cannot be empty or null");
                return false;
            }
            try
            {
                var newCommand = new EventReceivedData
                {
                    Command = new IntakeOnlineEventsCommand
                    {
                        PerPage = eventCmd.PerPage,
                        StartDate = eventCmd.StartDate,
                        EndDate = eventCmd.EndDate,
                        GameIDs = eventCmd.GameIDs,
                        Topic = CommandRegistry.IntakeOnlineEvents
                    },
                    MessagePriority = MessagePriority.SystemIntake
                };
                var messageJson = JsonConvert.SerializeObject(newCommand, JsonSettings.DefaultSettings);
                var result = await _azureBusApiService.SendBatchAsync(_config["ServiceBusSettings:eventreceivedqueue"], messageJson);

                if (!result)
                {
                    Console.WriteLine("Failed to Send Service Bus Message to Event Received Queue. Check Data");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        private async Task<bool> SendTournamentPlayerIntakeMessage(int tournamentLink)
        {
            return await OperationLog.RunAsync<bool>("EventOperations.SendTournamentPlayerIntakeMessage", async () =>
            {
                if (string.IsNullOrEmpty(_config["ServiceBusSettings:PlayerReceivedQueue"]) || _config == null)
                {
                    Console.WriteLine("Service Bus Settings Cannot be empty or null");
                    return false;
                }
                try
                {
                    var newCommand = new PlayerReceivedData
                    {
                        Command = new IntakePlayersByTournamentCommand
                        {
                            Topic = CommandRegistry.IntakePlayersByTournament,
                            TournamentLink = tournamentLink,
                        },
                        MessagePriority = MessagePriority.SystemIntake
                    };
                    var messageJson = JsonConvert.SerializeObject(newCommand, JsonSettings.DefaultSettings);
                    var result = await _azureBusApiService.SendBatchAsync(_config["ServiceBusSettings:PlayerReceivedQueue"], messageJson);

                    if (!result)
                    {
                        Console.WriteLine("Failed to Send Service Bus Message to Event Received Queue. Check Data");
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
                }
            });
        }
        private async Task<int> ProcessTournamentData(EventGraphQLResult newEventData)
        {
            return await OperationLog.RunAsync<int>("EventOperations.ProcessTournamentData", async () =>
            {
                var totalSuccess = 0;
                try
                {
                    var currentBatch = BuildTournamentData(newEventData);
                    if (currentBatch == null || currentBatch.Count == 0) { return 0; }
                    totalSuccess = await _intakeService.InsertNewTournamentData(totalSuccess, currentBatch);

                    Console.WriteLine($"Sending Tournament Links for Player Intake");
                    foreach (var tournamentLink in currentBatch)
                    {
                        await SendTournamentPlayerIntakeMessage(tournamentLink.Id);
                    }
                    return totalSuccess;
                }
                catch (NpgsqlException ex)
                {
                    OperationLog.Failure(ex);
                    throw new ApplicationException($"Database error occurred: {ex.StackTrace}", ex);
                }
                catch (ArgumentException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    Console.WriteLine($"Error While Processing: {ex.Message} - {ex.StackTrace}");
                }
                return totalSuccess;
            });
        }
        private async Task<int> ProcessOnlineTournamentData(EventGraphQLResult newEventData)
        {
            return await OperationLog.RunAsync<int>("EventOperations.ProcessTournamentData", async () =>
            {
                var totalSuccess = 0;
                try
                {
                    var currentBatch = BuildTournamentData(newEventData);
                    if (currentBatch == null || currentBatch.Count == 0) { return 0; }
                    totalSuccess = await _intakeService.InsertNewTournamentData(totalSuccess, currentBatch);

                    Console.WriteLine($"Sending Tournament Links for Player Intake");
                    foreach (var tournamentLink in currentBatch)
                    {
                        await SendTournamentPlayerIntakeMessage(tournamentLink.Id);
                    }
                    return totalSuccess;
                }
                catch (NpgsqlException ex)
                {
                    OperationLog.Failure(ex);
                    throw new ApplicationException($"Database error occurred: {ex.StackTrace}", ex);
                }
                catch (ArgumentException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    Console.WriteLine($"Error While Processing: {ex.Message} - {ex.StackTrace}");
                }
                return totalSuccess;
            });
        }
        private List<TournamentData>? BuildTournamentData(EventGraphQLResult newEventData)
        {
            ArgumentNullException.ThrowIfNull(newEventData);
            if (newEventData.Events?.Nodes is null)
                throw new ArgumentException("Tournament capture is missing its parent records.", nameof(newEventData));
            var tournamentBatch = new List<TournamentData>();
            var childIds = new HashSet<int>();

            foreach (var currentEvent in newEventData.Events.Nodes)
            {
                if (currentEvent?.Tournaments is null)
                    throw new InvalidOperationException("Start.gg returned incomplete child tournament data.");
                if (currentEvent.Tournaments.Count == 0) continue;

                foreach (var tournament in currentEvent.Tournaments)
                {
                    if (tournament is null) throw new InvalidOperationException("Start.gg returned a missing child tournament.");
                    TournamentData newTournamentData = new TournamentData
                    {
                        Id = tournament.Id,
                        UrlSlug = tournament.UrlSlug ?? "",
                        EventId = currentEvent.Id,
                        GameId = tournament?.Videogame?.Id ?? 0,
                        EntrantsNum = tournament?.NumEntrants ?? 0,
                        StartTimeUtc = tournament?.StartAt is > 0 ? DateTimeOffset.FromUnixTimeSeconds(tournament.StartAt.Value).UtcDateTime : null,
                        LastUpdated = DateTime.UtcNow
                    };
                    newTournamentData.ValidateForIntake();
                    if (!childIds.Add(newTournamentData.Id)) { Console.WriteLine($"Duplicate Child ID {newTournamentData.Id} for {currentEvent.Id}, Skipping."); continue; }

                    tournamentBatch.Add(newTournamentData);
                }
            }
            OperationLog.Data(("ItemCount", tournamentBatch.Count));
            return tournamentBatch;
        }
        private List<TournamentData> BuildTournamentData(List<TournamentLinkGraphQLResult?> newEventData)
        {
            return OperationLog.Run<List<TournamentData>>("EventOperations.BuildTournamentData", () =>
            {
                if (newEventData == null || newEventData.Count == 0) { throw new ArgumentNullException("Event Data cannot be Null"); }
                var tournamentBatch = new List<TournamentData>();
                var childIds = new HashSet<int>();

                foreach (var currentLink in newEventData)
                {
                    if (currentLink?.TournamentLink == null) continue;
                    TournamentData newTournamentData = new TournamentData
                    {
                        Id = currentLink.TournamentLink.Id,
                        UrlSlug = currentLink.TournamentLink.UrlSlug ?? "",
                        EventId = currentLink.TournamentLink?.EventLink?.Id ?? 0,
                        GameId = currentLink.TournamentLink?.Videogame?.Id ?? 0,
                        EntrantsNum = currentLink.TournamentLink?.NumEntrants ?? 0,
                        StartTimeUtc = currentLink.TournamentLink?.StartAt is > 0 ? DateTimeOffset.FromUnixTimeSeconds(currentLink.TournamentLink.StartAt.Value).UtcDateTime : null,
                        LastUpdated = DateTime.UtcNow
                    };
                    newTournamentData.ValidateForIntake();
                    if (!childIds.Add(newTournamentData.Id))
                        Console.WriteLine($"Duplicate Child ID {newTournamentData.Id} for {currentLink.TournamentLink}, Skipping.");
                    tournamentBatch.Add(newTournamentData);
                }
                OperationLog.Data(("ItemCount", tournamentBatch.Count));
                return tournamentBatch;
            });
        }
        private async Task<int> ProcessOnlineEventData(EventGraphQLResult queryData)
        {
            if (queryData.Events?.Nodes is null)
                throw new ArgumentException("Tournament capture is missing its parent records.");
            _ = BuildTournamentData(queryData); // Validate child identities before parent/address persistence
            var captures = new List<EventCatalogEntry>(queryData.Events.Nodes.Count);

            foreach (var node in queryData.Events.Nodes)
            {
                if(node is null || node.StartAt <= 0)
                    throw new ArgumentException("Tournament capture is missing a valid parent start time.");

                var onlineCheck = (node.IsOnline is true && node.HasOfflineEvents is false);
                if(onlineCheck is false)
                {
                    Console.WriteLine($"Skipping non-online event {node.Id}");
                    continue;
                }

                var data = new EventData
                {
                    LinkID = node.Id, EventName = node.Name, UrlSlug = node.Slug, City = node.City, AddrState = node.AddrState,
                    CountryCode = node.CountryCode, StartTime = DateTimeOffset.FromUnixTimeSeconds(node.StartAt).UtcDateTime,
                    EndTime = node.EndAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(node.EndAt).UtcDateTime : null,
                    ClosingRegistration = node.RegistrationClosesAt > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(node.RegistrationClosesAt).UtcDateTime : null,
                    IsRegistrationOpen = node.IsRegistrationOpen, IsOnline = node.IsOnline, HasOfflineEvents = node.HasOfflineEvents, 
                    LastUpdate = DateTime.UtcNow
                };
                var capture = new EventCatalogEntry(data, null, onlineCheck);
                captures.Add(capture);
            }

            foreach (var capture in captures)
                capture.Event.Region = await GetRegionId(capture.Event.City);

            var events = 0;
            foreach (var batch in captures.Chunk(1000))
            {
                var result = await _intakeService.InsertOnlineEventCatalogData(batch);
                events += result.Events;
            }
            return events;
        }
        private async Task<Tuple<int, int>> ProcessEventData(EventGraphQLResult queryData)
        {
            return await OperationLog.RunAsync<Tuple<int, int>>("EventOperations.ProcessEventData", async () =>
            {
                if (queryData.Events?.Nodes is null)
                    throw new ArgumentException("Tournament capture is missing its parent records.");
                _ = BuildTournamentData(queryData); // Validate child identities before parent/address persistence.
                var captures = new List<EventCatalogEntry>(queryData.Events.Nodes.Count);
                foreach (var node in queryData.Events.Nodes)
                {
                    if (node is null || node.StartAt <= 0)
                    {
                        Console.WriteLine($"Tournament: {node?.Id} capture is missing a valid parent start time, Skipping...");
                        continue;
                    }
                    var requiresAddress = !(node.IsOnline is true && node.HasOfflineEvents is false);
                    var address = string.IsNullOrWhiteSpace(node.VenueAddress) ? null : new AddressData
                    {
                        Address = node.VenueAddress.Trim(), Latitude = node.Lat, Longitude = node.Lng
                    };
                    var data = new EventData
                    {
                        LinkID = node.Id, EventName = node.Name, UrlSlug = node.Slug,
                        City = node.City, AddrState = node.AddrState, CountryCode = node.CountryCode,
                        StartTime = DateTimeOffset.FromUnixTimeSeconds(node.StartAt).UtcDateTime,
                        EndTime = node.EndAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(node.EndAt).UtcDateTime : null,
                        ClosingRegistration = node.RegistrationClosesAt > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(node.RegistrationClosesAt).UtcDateTime : null,
                        IsRegistrationOpen = node.IsRegistrationOpen, IsOnline = node.IsOnline,
                        HasOfflineEvents = node.HasOfflineEvents, LastUpdate = DateTime.UtcNow
                    };
                    var capture = new EventCatalogEntry(data, address, requiresAddress);
                    capture.Validate();
                    captures.Add(capture);
                }

                // Validate the complete capture before any writes. Address resolution and parent
                // persistence then share a database transaction, without a connection over HTTP.
                foreach (var capture in captures)
                    capture.Event.Region = await GetRegionId(capture.Event.City);

                var addresses = 0;
                var events = 0;

                foreach (var batch in captures.Chunk(1000))
                {
                    var result = await _intakeService.InsertEventCatalogData(batch);
                    addresses += result.Addresses;
                    events += result.Events;
                }
                return Tuple.Create(addresses, events);
            });
        }
        private async Task<string?> GetRegionId(string? city)
        {
            return await OperationLog.RunAsync<string?>("EventOperations.GetRegionId", async () =>
            {
                if (string.IsNullOrWhiteSpace(city)) return null;
                var queryResult = await _queryService.QueryRegion(new GetRegionCommand { QueryParameter = new Tuple<string, string>("name", city) });
                OperationLog.Data(("RegionId", queryResult?.Id), ("Outcome", queryResult == null ? "RegionNotFound" : "ExistingRegion"));
                return queryResult?.Id;
            });
        }
        public async Task<string> IntakeNewRegion(AddressData addressData)
        {
            if (string.IsNullOrEmpty(addressData.Address))
            {
                OperationLog.Current?.Reject("RegionInputMissing");
                return "00000";
            }

            var addressSplit = addressData.Address.Split(",");
            if (addressSplit.Length < 3)
            {
                Console.WriteLine("Address data is insufficient for processing.");
                return "00000";
            }

            var tempCity = addressSplit[1].Trim();
            string tempZipCode = "0000";

            // Ensure the split operation has the expected length to avoid out-of-bounds errors
            if (addressSplit.Length > 2)
            {
                var zipCodePart = addressSplit[2].Trim().Split(" ");
                if (zipCodePart.Length > 1 && string.IsNullOrEmpty(zipCodePart[1]))
                {
                    Console.WriteLine("Failed to parse ZIP code from address.");
                    return "00000";
                }
            }

            var cityQuery = new GetRegionCommand { QueryParameter = new Tuple<string, string>("name", tempCity) };
            var result = await VerifyRegion(cityQuery);
            OperationLog.Event("Region.Lookup", ("HasResult", result != null), ("RegionId", result?.Id));

            if (result == null)
            {
                Console.WriteLine($"Determining Province for City: {tempCity}");
                var regionResult = DetermineProvince(addressData);
                try
                {
                    var insertResult = await _intakeService.InsertNewRegionData(new RegionData
                    {
                        Id = tempZipCode,
                        Name = tempCity,
                        Latitude = addressData.Latitude ?? 0.0,
                        Longitude = addressData.Longitude ?? 0.0,
                        Province = regionResult
                    });

                    if (insertResult > 0)
                    {
                        OperationLog.Event("Region.Created", ("RegionId", tempZipCode), ("Created", true), ("RowsAffected", insertResult));
                        return tempZipCode;
                    }
                }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    Console.WriteLine($"Error While Inserting Region Data: {ex.Message} - {ex.StackTrace}");
                }
            }

            return "0000";
        }
        private string DetermineProvince(AddressData addressData)
        {
            if (!addressData.Latitude.HasValue || !addressData.Longitude.HasValue)
                return "DF";

            var point = new Point(addressData.Longitude.Value, addressData.Latitude.Value) { SRID = 4326 };

            foreach (var region in GeoConstants.Regions)
            {
                if (region.Value.Contains(point))
                {
                    return region.Key;
                }
            }
            return "DF";
        }
        private NpgsqlParameter CreateDBIntArrayType(string parameterName, int[] array)
        {
            var newParameters = new NpgsqlParameter();
            newParameters.ParameterName = parameterName;
            newParameters.Value = array ?? Array.Empty<int>();
            newParameters.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer;

            return newParameters;
        }
        private NpgsqlParameter CreateDBTextArrayType(string parameterName, string[] array)
        {
            var newParameters = new NpgsqlParameter();
            newParameters.ParameterName = parameterName;
            newParameters.Value = array;
            newParameters.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text;

            return newParameters;
        }
        #endregion
        #region Query Commands
        private async Task<EventGraphQLResult> QueryStartggOnlineTournamentDataByGameIDs(IntakeOnlineEventsCommand command)
        {
            var tempQuery = @"query TournamentQuery($perPage: Int, $videogameIds: [ID], $yearStart: Timestamp, $yearEnd: Timestamp) {
                      tournaments( query: {perPage: $perPage, filter: { hasOnlineEvents: true, videogameIds: $videogameIds, afterDate: $yearStart, beforeDate: $yearEnd}}) {
                        nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents 
                            events { id startAt videogame { id } slug numEntrants }}pageInfo { total totalPages page perPage }}}";

            var allNodes = new List<EventNode>();
            int currentPage = 1;
            int totalPages = int.MaxValue;

            for (; currentPage <= totalPages; currentPage++)
            {
                var request = new GraphQLHttpRequest
                {
                    Query = tempQuery,
                    Variables = new
                    {
                        perPage = command.PerPage,
                        videogameIds = command.GameIDs,
                        yearStart = command.StartDate,
                        yearEnd = command.EndDate
                    }
                };
                bool success = false;
                int retryCount = 0;
                const int maxRetries = 3;
                const int delay = 1000;

                while (!success && retryCount < maxRetries)
                {
                    await _requestThrottler.WaitIfPaused();

                    try
                    {
                        var response = await _client.SendQueryAsync<JObject>(request);
                        if (response.Errors is { Length: > 0 }) throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                        if (response.Data == null) throw new InvalidOperationException("Start.gg returned no tournament data.");

                        var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                        var eventData = JsonConvert.DeserializeObject<EventGraphQLResult>(tempJson);

                        if (eventData?.Events?.Nodes is null || eventData.Events.PageInfo is not { } pageInfo)
                            throw new InvalidOperationException("Start.gg returned incomplete tournament page metadata.");
                        allNodes.AddRange(eventData.Events.Nodes);
                        totalPages = pageInfo.TotalPages;
                        Console.WriteLine($"On Location Events Page: {currentPage}");
                        success = true;
                    }
                    catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        OperationLog.Event("Dependency.Retry", ("Retryable", true));
                        var errorContent = ex.Content;
                        Console.WriteLine($"Rate limit exceeded: {errorContent}");
                        retryCount++;
                        if (retryCount >= maxRetries)
                        {
                            Console.WriteLine("Max retries reached. Pausing further requests.");
                            await _requestThrottler.PauseRequests(_client);
                            OperationLog.Current?.Reject("DependencyRetriesExhausted");
                            throw;
                        }
                        Console.WriteLine($"Too many requests. Retrying in {delay}ms... Attempt {retryCount}/{maxRetries}");
                        await Task.Delay(delay);
                    }
                    catch (Exception ex)
                    {
                        OperationLog.Failure(ex);
                        Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                        throw;
                    }
                }
                if (!success) throw new InvalidOperationException("Start.gg returned an incomplete tournament capture.");
            }
            var eventResult = new EventGraphQLResult
            {
                Events = new EventResult { Nodes = allNodes }
            };
            return eventResult;
        }
        private async Task<EventGraphQLResult?> QueryStartggTournamentDataByEventLink(int eventLinkId)
        {
            return await OperationLog.RunAsync<EventGraphQLResult?>("EventOperations.QueryStartggTournamentDataByEventLink", async () =>
            {
                var tempQuery = @"query TournamentQuery($tournamentId: ID) {
                                tournaments(query: {filter: {id: $tournamentId}}) {
                                    pageInfo { total totalPages page perPage }
                                    nodes { id, name, addrState,countryCode, lat, lng, registrationClosesAt, isRegistrationOpen, city, isOnline, hasOfflineEvents, venueAddress, startAt, endAt, slug,
                                        events { id, slug, startAt, numEntrants, videogame { id }}}}}";

                var request = new GraphQLHttpRequest
                {
                    Query = tempQuery,
                    Variables = new
                    {
                        tournamentId = eventLinkId
                    }
                };

                bool success = false;
                int retryCount = 0;
                const int maxRetries = 3;
                const int delay = 1000;

                while (!success && retryCount < maxRetries)
                {
                    await _requestThrottler.WaitIfPaused();

                    try
                    {
                        var response = await _client.SendQueryAsync<JObject>(request);
                        if (response.Errors is { Length: > 0 }) throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                        if (response.Data == null) throw new Exception($"Failed to retrieve tournament data.");

                        var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                        var eventData = JsonConvert.DeserializeObject<EventGraphQLResult>(tempJson);

                        success = true;
                        return eventData;
                    }
                    catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        OperationLog.Event("Dependency.Retry", ("Retryable", true));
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
                        OperationLog.Failure(ex);
                        Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                        throw;
                    }
                }
                OperationLog.Current?.Reject("DependencyRetriesExhausted");
                return null;
            });
        }
        private async Task<EventGraphQLResult?> QueryStartggEventsByGameId(IntakeEventsByGameIdCommand intakeCommand)
        {
            return await OperationLog.RunAsync<EventGraphQLResult?>("EventOperations.QueryStartggEventsByGameId", async () =>
            {
                var tempQuery = @"query TournamentQuery($perPage: Int, $videogameIds: [ID], $state: String!, $yearStart: Timestamp, $yearEnd: Timestamp) {
                          tournaments(query: {
                            perPage: $perPage
                            filter: {
                              videogameIds: $videogameIds, addrState: $state, afterDate: $yearStart, beforeDate: $yearEnd
                            }}) {
                            nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents events { id, slug, startAt, numEntrants, videogame { id }}}}}";

                var request = new GraphQLHttpRequest
                {
                    Query = tempQuery,
                    Variables = new
                    {
                        perPage = intakeCommand.Page,
                        state = intakeCommand.StateCode,
                        yearStart = intakeCommand.StartDate,
                        yearEnd = intakeCommand.EndDate,
                        videogameIds = intakeCommand.GameIDs
                    }
                };

                bool success = false;
                int retryCount = 0;
                const int maxRetries = 3;
                const int delay = 1000;

                while (!success && retryCount < maxRetries)
                {
                    await _requestThrottler.WaitIfPaused();

                    try
                    {
                        var response = await _client.SendQueryAsync<JObject>(request);
                        if (response.Errors is { Length: > 0 }) throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                        if (response.Data == null) throw new Exception($"Failed to retrieve tournament data.");

                        var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                        var eventData = JsonConvert.DeserializeObject<EventGraphQLResult>(tempJson);

                        success = true;
                        return eventData;
                    }
                    catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        OperationLog.Event("Dependency.Retry", ("Retryable", true));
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
                        OperationLog.Failure(ex);
                        Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                        throw;
                    }
                }
                OperationLog.Current?.Reject("DependencyRetriesExhausted");
                return null;
            });
        }
        private async Task<EventGraphQLResult> QueryStartggTournamentsByState(IntakeEventsByLocationCommand command)
        {
            return await OperationLog.RunAsync<EventGraphQLResult>("EventOperations.QueryStartggTournamentsByState", async () =>
            {
                var tempQuery = @"query TournamentQuery($perPage: Int, $pagenum:Int, $state: String!, $yearStart: Timestamp, $yearEnd: Timestamp)
                        { tournaments(query: {
                            perPage: $perPage, page: $pagenum
                            filter: {
                                addrState: $state,afterDate: $yearStart,beforeDate: $yearEnd
                                    }}) {
                                    nodes { id,name,addrState,countryCode,lat,lng,registrationClosesAt,isRegistrationOpen,city,isOnline,hasOfflineEvents,venueAddress,startAt,endAt, 
                                        slug, events { id, slug, startAt, numEntrants, videogame { id }}}
                                    pageInfo { total totalPages page perPage }}}";

                var allNodes = new List<EventNode>();
                int currentPage = 1;
                int totalPages = int.MaxValue;

                for (; currentPage <= totalPages; currentPage++)
                {
                    var request = new GraphQLHttpRequest
                    {
                        Query = tempQuery,
                        Variables = new
                        {
                            perPage = command.PerPage,
                            pagenum = currentPage,
                            state = command.StateCode,
                            yearStart = command.StartDate,
                            yearEnd = command.EndDate,
                        }
                    };

                    bool success = false;
                    int retryCount = 0;
                    const int maxRetries = 3;
                    const int delay = 1000;

                    while (!success && retryCount < maxRetries)
                    {
                        await _requestThrottler.WaitIfPaused();

                        try
                        {
                            var response = await _client.SendQueryAsync<JObject>(request);
                            if (response.Errors is { Length: > 0 }) throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                            if (response.Data == null) throw new InvalidOperationException("Start.gg returned no tournament data.");

                            var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                            var eventData = JsonConvert.DeserializeObject<EventGraphQLResult>(tempJson);

                            if (eventData?.Events?.Nodes is null || eventData.Events.PageInfo is not { } pageInfo)
                                throw new InvalidOperationException("Start.gg returned incomplete tournament page metadata.");
                            allNodes.AddRange(eventData.Events.Nodes);
                            totalPages = pageInfo.TotalPages;
                            Console.WriteLine($"On Location Events Page: {currentPage}");
                            success = true;
                        }
                        catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            OperationLog.Event("Dependency.Retry", ("Retryable", true));
                            var errorContent = ex.Content;
                            Console.WriteLine($"Rate limit exceeded: {errorContent}");
                            retryCount++;
                            if (retryCount >= maxRetries)
                            {
                                Console.WriteLine("Max retries reached. Pausing further requests.");
                                await _requestThrottler.PauseRequests(_client);
                                OperationLog.Current?.Reject("DependencyRetriesExhausted");
                                throw;
                            }
                            Console.WriteLine($"Too many requests. Retrying in {delay}ms... Attempt {retryCount}/{maxRetries}");
                            await Task.Delay(delay);
                        }
                        catch (Exception ex)
                        {
                            OperationLog.Failure(ex);
                            Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                            throw;
                        }
                    }
                    if (!success) throw new InvalidOperationException("Start.gg returned an incomplete tournament capture.");
                }
                var eventResult = new EventGraphQLResult
                {
                    Events = new EventResult { Nodes = allNodes }
                };
                return eventResult;
            });
        }
        private async Task<TournamentLinkGraphQLResult?> QueryStartggTournamentDataByLinkId(int tournamentLink)
        {
            return await OperationLog.RunAsync<TournamentLinkGraphQLResult?>("EventOperations.QueryStartggTournamentDataByLinkId", async () =>
            {
                var tempQuery = @"query getEventById($id: ID) {
                                        event(id: $id) { id slug startAt numEntrants videogame { id }
                                            tournament { id, name, addrState,countryCode, lat, lng, registrationClosesAt, isRegistrationOpen, city, isOnline, hasOfflineEvents, venueAddress, startAt, endAt, slug }}}";
                var request = new GraphQLHttpRequest
                {
                    Query = tempQuery,
                    Variables = new
                    {
                        id = tournamentLink
                    }
                };

                bool success = false;
                int retryCount = 0;
                const int maxRetries = 3;
                const int delay = 1000;

                while (!success && retryCount < maxRetries)
                {
                    await _requestThrottler.WaitIfPaused();

                    try
                    {
                        var response = await _client.SendQueryAsync<JObject>(request);
                        if (response.Errors is { Length: > 0 }) throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                        if (response.Data == null) throw new Exception($"Failed to retrieve tournament data.");

                        var tempJson = JsonConvert.SerializeObject(response.Data, Formatting.Indented);
                        var eventData = JsonConvert.DeserializeObject<TournamentLinkGraphQLResult>(tempJson);

                        success = true;
                        return eventData;
                    }
                    catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        OperationLog.Event("Dependency.Retry", ("Retryable", true));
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
                        OperationLog.Failure(ex);
                        Console.WriteLine(ex.Message + ": " + ex.StackTrace);
                        throw;
                    }
                }
                OperationLog.Current?.Reject("DependencyRetriesExhausted");
                return null;
            });
        }
        #endregion
        #region Update Commands
        #endregion

        #region Verify Data
        public Task<bool> UpdateEventData(UpdateEventCommand command) => _intakeService.UpdateEventData(command);

        private async Task<RegionData?> VerifyRegion(GetRegionCommand regionQuery)
        {
            return await OperationLog.RunAsync<RegionData?>("EventOperations.VerifyRegion", async () =>
            {
                return await _queryService.QueryRegion(regionQuery);
            });
        }
        private async Task<bool> VerifyTournamentLink(int tournamentLinkId)
        {
            return await OperationLog.RunAsync<bool>("EventOperations.VerifyTournamentLink", async () =>
            {
                try
                {
                    using (var conn = new NpgsqlConnection(_connectionString))
                    {
                        await conn.OpenAsync();

                        var newQuery = @"SELECT link_id FROM events WHERE link_id = @Input;";
                        var result = await conn.QueryFirstOrDefaultAsync<int>(newQuery, new { Input = tournamentLinkId });

                        if (result <= 0) return false;
                    }
                    return true;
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
                return false;
            });
        }
        #endregion
    }
}
