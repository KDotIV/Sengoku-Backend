using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuDispatcher.Library.Services.Scheduling;
using Dapper;
using GraphQL.Client.Http;
using Microsoft.Extensions.Configuration;
using NetTopologySuite.Geometries;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Npgsql;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Regions;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Common.Interfaces;
using SengokuProvider.Library.Services.Events;
using SengokuDispatcher.Library.Models.Messaging;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Workflows.Events
{
    public class EventOperations : IEventOperations
    {
        private readonly IntakeValidator _validator;
        private readonly RequestThrottler.Session _requests;
        private readonly IEventQueryService _queryService;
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
            _requests = throttler.CreateSession(client, configuration["GraphQLSettings:EventBearer"]);
            _queryService = eventQueryService;
            _azureBusApiService = busApiService;
            _intakeService = intakeService;
        }
        #region Create Tournament Data
        public Task<List<int>> IntakeTournamentData(IntakeEventsByLocationCommand intakeCommand) =>
            IntakeTournamentData(intakeCommand, CancellationToken.None);
        public async Task<List<int>> IntakeTournamentData(IntakeEventsByLocationCommand intakeCommand, CancellationToken cancellationToken)
        {
            var capture = await QueryStartggTournamentsByState(intakeCommand, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var result = await PersistCatalog(capture, cancellationToken);
            OperationLog.Event("Catalog.LocationSaved", ("StateCode", SafeStateCode(intakeCommand.StateCode)),
                ("ResultCount", result.Parents), ("ItemCount", result.Children));
            return [result.Addresses, result.Parents, result.Children];
        }
        public async Task<List<int>> IntakeCountryTournamentData(IntakeEventsByCountryCommand command, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (!command.Validate()) throw new ArgumentException("Invalid country intake command.", nameof(command));
            cancellationToken.ThrowIfCancellationRequested();
            var capture = await QueryStartggTournamentsByCountry(command, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Keep online-only work on topic 105. Remove it after validating the
            // original page counts and before deriving either parents or children.
            capture.Events.Nodes.RemoveAll(node => EventCatalogEntry.IsOnlineOnly(node.IsOnline, node.HasOfflineEvents));
            var result = await PersistCatalog(capture, cancellationToken);
            OperationLog.Event("Catalog.CountrySaved", ("CountryCode", command.CountryCode),
                ("ResultCount", result.Parents), ("ItemCount", result.Children));
            return [result.Addresses, result.Parents, result.Children];
        }
        public Task<List<int>> IntakeOnlineTournamentData(IntakeOnlineEventsCommand command) =>
            IntakeOnlineTournamentData(command, CancellationToken.None);
        public async Task<List<int>> IntakeOnlineTournamentData(IntakeOnlineEventsCommand command, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (!command.Validate()) throw new ArgumentException("Invalid online intake command.", nameof(command));
            var capture = await QueryStartggOnlineTournamentDataByGameIDs(command, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var result = await PersistCatalog(capture, cancellationToken, onlineOnly: true);
            return [result.Parents, result.Children];
        }
        public Task<int> IntakeTournamentIdData(LinkTournamentByEventIdCommand command) =>
            IntakeTournamentIdData(command, CancellationToken.None);

        public async Task<int> IntakeTournamentIdData(LinkTournamentByEventIdCommand command, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (!command.Validate()) throw new ArgumentException("Invalid parent tournament ID.", nameof(command));
            var capture = await QueryStartggTournamentDataByEventLink(command.EventLinkId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return (await PersistCatalog(capture, cancellationToken)).Children;
        }

        public async Task<int> IntakeTournamentsByLinkId(int[] tournamentLinks)
        {
            ArgumentNullException.ThrowIfNull(tournamentLinks);
            if (tournamentLinks.Length == 0 || tournamentLinks.Any(id => id <= 0))
                throw new ArgumentException("Positive tournament IDs are required.", nameof(tournamentLinks));
            var tournamentBatch = new List<TournamentLinkGraphQLResult>();
            foreach (var link in tournamentLinks.Distinct())
                tournamentBatch.Add(await QueryStartggTournamentDataByLinkId(link));

            return await ProcessTournamentData(BuildTournamentData(tournamentBatch));
        }

        public async Task<int> IntakeEventsByGameId(IntakeEventsByGameIdCommand intakeCommand)
        {
            ArgumentNullException.ThrowIfNull(intakeCommand);
            if (!intakeCommand.Validate() || intakeCommand.GameIDs is not { Length: > 0 })
                throw new ArgumentException("Invalid game intake command.", nameof(intakeCommand));
            var capture = await QueryStartggEventsByGameId(intakeCommand);
            return await ProcessTournamentData(BuildTournamentData(capture));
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
        public Task<bool> SendEventIntakeCountryMessage(IntakeEventsByCountryCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (!command.Validate()) throw new ArgumentException("Invalid country intake command.", nameof(command));
            var queue = _config["ServiceBusSettings:EventReceivedQueue"];
            if (string.IsNullOrWhiteSpace(queue)) return Task.FromResult(false);
            var envelope = new EventReceivedData { Command = command, MessagePriority = MessagePriority.SystemIntake };
            return _azureBusApiService.SendBatchAsync(queue, JsonConvert.SerializeObject(envelope, JsonSettings.DefaultSettings));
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
        private Task<int> ProcessTournamentData(List<TournamentData> children, CancellationToken cancellationToken = default)
        {
            return OperationLog.RunAsync<int>("EventOperations.ProcessTournamentData", async () =>
            {
                if (children.Count == 0) return 0;
                var written = await _intakeService.InsertNewTournamentData(0, children, cancellationToken);
                if (written != children.Count)
                    throw new InvalidOperationException("Tournament persistence returned an incomplete result.");

                return written;
            });
        }
        private static List<TournamentData> BuildTournamentData(EventGraphQLResult capture)
        {
            if (capture.Events?.Nodes is null)
                throw new ArgumentException("Tournament capture is missing its parent records.", nameof(capture));
            var children = new List<TournamentData>();
            var childIds = new HashSet<int>();
            var parentIds = new HashSet<int>();
            foreach (var parent in capture.Events.Nodes)
            {
                if (parent?.Tournaments is null)
                    throw new InvalidOperationException("Start.gg returned incomplete child tournament data.");
                if (!parentIds.Add(parent.Id))
                    throw new ArgumentException("Catalog batches cannot contain duplicate parent identities.", nameof(capture));

                foreach (var child in parent.Tournaments)
                {
                    if (child is null) throw new InvalidOperationException("Start.gg returned a missing child tournament.");
                    if (!childIds.Add(child.Id))
                        throw new ArgumentException("Tournament batches cannot contain duplicate child identities.", nameof(capture));

                    var tournament = new TournamentData
                    {
                        Id = child.Id, UrlSlug = child.UrlSlug ?? "", EventId = parent.Id,
                        GameId = child.Videogame?.Id ?? 0, EntrantsNum = child.NumEntrants ?? 0,
                        StartTimeUtc = child.StartAt is > 0 ? DateTimeOffset.FromUnixTimeSeconds(child.StartAt.Value).UtcDateTime : null,
                        LastUpdated = DateTime.UtcNow
                    };
                    tournament.ValidateForIntake();
                    children.Add(tournament);
                }
            }
            OperationLog.Data(("ItemCount", children.Count));
            return children;
        }
        private List<TournamentData> BuildTournamentData(List<TournamentLinkGraphQLResult> newEventData)
        {
            return OperationLog.Run<List<TournamentData>>("EventOperations.BuildTournamentData", () =>
            {
                if (newEventData == null || newEventData.Count == 0) { throw new ArgumentNullException("Event Data cannot be Null"); }
                var tournamentBatch = new List<TournamentData>();
                var childIds = new HashSet<int>();

                foreach (var currentLink in newEventData)
                {
                    var child = currentLink.TournamentLink
                        ?? throw new IncompleteIntakeException("Start.gg returned a missing child tournament.");
                    TournamentData newTournamentData = new TournamentData
                    {
                        Id = child.Id,
                        UrlSlug = child.UrlSlug ?? "",
                        EventId = child.EventLink?.Id ?? 0,
                        GameId = child.Videogame?.Id ?? 0,
                        EntrantsNum = child.NumEntrants ?? 0,
                        StartTimeUtc = child.StartAt is > 0 ? DateTimeOffset.FromUnixTimeSeconds(child.StartAt.Value).UtcDateTime : null,
                        LastUpdated = DateTime.UtcNow
                    };
                    newTournamentData.ValidateForIntake();
                    if (!childIds.Add(newTournamentData.Id))
                        throw new ArgumentException("Tournament batches cannot contain duplicate child identities.", nameof(newEventData));
                    tournamentBatch.Add(newTournamentData);
                }
                OperationLog.Data(("ItemCount", tournamentBatch.Count));
                return tournamentBatch;
            });
        }
        private Task<(int Addresses, int Parents, int Children)> PersistCatalog(EventGraphQLResult capture,
            CancellationToken cancellationToken, bool onlineOnly = false)
        {
            return OperationLog.RunAsync<(int, int, int)>("EventOperations.ProcessEventData", async () =>
            {
                if (capture.Events?.Nodes is null || capture.Events.Nodes.Any(node => node is null))
                    throw new InvalidOperationException("Start.gg returned incomplete parent tournament data.");

                // The online search also finds hybrids. Filter once, before deriving either side
                // of the relationship, so an excluded parent can never publish a child.
                if (onlineOnly)
                    capture.Events.Nodes.RemoveAll(node => !EventCatalogEntry.IsOnlineOnly(node.IsOnline, node.HasOfflineEvents));

                var children = BuildTournamentData(capture);
                var parents = new List<EventCatalogEntry>(capture.Events.Nodes.Count);
                foreach (var node in capture.Events.Nodes)
                {
                    if (node.StartAt <= 0)
                        throw new ArgumentException("Tournament capture is missing a valid parent start time.");
                    var requiresAddress = !EventCatalogEntry.IsOnlineOnly(node.IsOnline, node.HasOfflineEvents);
                    var address = !EventCatalogEntry.HasVenue(node.VenueAddress) ? null : new AddressData
                    {
                        Address = node.VenueAddress!.Trim(), Latitude = node.Lat, Longitude = node.Lng
                    };
                    var data = new EventData
                    {
                        LinkID = node.Id, EventName = node.Name, UrlSlug = node.Slug,
                        City = node.City, AddrState = node.AddrState, CountryCode = node.CountryCode,
                        StartTime = DateTimeOffset.FromUnixTimeSeconds(node.StartAt).UtcDateTime,
                        EndTime = node.EndAt is > 0 ? DateTimeOffset.FromUnixTimeSeconds(node.EndAt.Value).UtcDateTime : null,
                        ClosingRegistration = node.RegistrationClosesAt is > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(node.RegistrationClosesAt.Value).UtcDateTime : null,
                        IsRegistrationOpen = node.IsRegistrationOpen, IsOnline = node.IsOnline,
                        HasOfflineEvents = node.HasOfflineEvents, LastUpdate = DateTime.UtcNow
                    };
                    var entry = new EventCatalogEntry(data, address, requiresAddress);
                    entry.Validate();
                    parents.Add(entry);
                }

                // Resolve disagreement across the entire validated capture, before chunking.
                OmitDisputedCoordinates(parents);
                foreach (var parent in parents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // The legacy city index has no country namespace. It cannot
                    // identify a JP/KR region, even when the city text matches.
                    if (!EventCatalogEntry.UsesUnmappedVenueCountry(parent.Event.CountryCode))
                        parent.Event.Region = await GetRegionId(parent.Event.City);
                }

                var addresses = 0;
                var events = 0;
                foreach (var batch in parents.Chunk(1000))
                {
                    var result = await _intakeService.InsertEventCatalogData(batch, cancellationToken);
                    addresses += result.Addresses;
                    events += result.Events;
                }
                return (addresses, events, await ProcessTournamentData(children, cancellationToken));
            });
        }
        private static void OmitDisputedCoordinates(List<EventCatalogEntry> parents)
        {
            // Match the catalog resolver's case and whitespace normalization. These are
            // capture-local objects. Sending null leaves any stored coordinate unchanged.
            var venues = parents.Select(parent => parent.Address).OfType<AddressData>()
                .GroupBy(venue => Regex.Replace(venue.Address!.Trim(), @"\s+", " "), StringComparer.OrdinalIgnoreCase);
            var conflicts = 0;
            foreach (var group in venues)
            {
                if (!Disagree(group.Select(a => a.Latitude)) && !Disagree(group.Select(a => a.Longitude)))
                    continue;

                foreach (var address in group)
                    address.Latitude = address.Longitude = null;
                conflicts++;
            }
            if (conflicts > 0)
                OperationLog.Event("Catalog.CoordinatesOmitted", ("ItemCount", conflicts));

            static bool Disagree(IEnumerable<double?> values) =>
                values.Where(value => value.HasValue).Distinct().Skip(1).Any();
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
        private Task<EventGraphQLResult> QueryStartggOnlineTournamentDataByGameIDs(IntakeOnlineEventsCommand command, CancellationToken cancellationToken)
        {
            const string query = """
                query TournamentQuery($perPage: Int, $pagenum: Int, $videogameIds: [ID], $yearStart: Timestamp, $yearEnd: Timestamp) {
                  tournaments(query: { perPage: $perPage, page: $pagenum, filter: {
                    hasOnlineEvents: true, videogameIds: $videogameIds, afterDate: $yearStart, beforeDate: $yearEnd
                  }}) {
                    nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress
                      registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents
                      events { id startAt videogame { id } slug numEntrants }
                    }
                    pageInfo { total totalPages page perPage }
                  }
                }
                """;
            return QueryTournamentPages(query, command.PerPage, page => new
            {
                perPage = command.PerPage, pagenum = page, videogameIds = command.GameIDs,
                yearStart = command.StartDate, yearEnd = command.EndDate
            }, onlineOnly: true, cancellationToken);
        }
        private Task<EventGraphQLResult> QueryStartggTournamentDataByEventLink(int eventLinkId, CancellationToken cancellationToken) =>
            OperationLog.RunAsync<EventGraphQLResult>("EventOperations.QueryStartggTournamentDataByEventLink", async () =>
            {
                const string query = """
                    query TournamentQuery($tournamentId: ID) {
                      tournaments(query: {filter: {id: $tournamentId}}) {
                        pageInfo { total totalPages page perPage }
                        nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress
                          registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents
                          events { id startAt videogame { id } slug numEntrants }
                        }
                      }
                    }
                    """;
                var request = new GraphQLHttpRequest { Query = query, Variables = new { tournamentId = eventLinkId } };
                var context = new TournamentPageContext(1, ParentId: eventLinkId);
                var page = await DownloadTournamentPage(request, context, false, cancellationToken);
                if (page.Nodes.Count != 1 || page.Nodes[0].Id != eventLinkId ||
                    page.PageInfo is not { Page: 1, Total: 1, TotalPages: 1 })
                    throw context.Incomplete("ParentMismatch", "Start.gg did not return the requested parent tournament.");
                return new EventGraphQLResult { Events = page };
            });

        // State codes are not globally unique (e.g. CT also matches Catalonia).
        // Scope before pagination so the totals and every node describe the same search.
        private static (string? State, string? CountryCode) StateFilter(string? stateCode)
        {
            var trimmed = stateCode?.Trim();
            var usState = EventRequestConstants.StateCodes.FirstOrDefault(code =>
                string.Equals(code, trimmed, StringComparison.OrdinalIgnoreCase));
            return usState is null ? (stateCode, null) : (usState, "US");
        }

        private Task<EventGraphQLResult> QueryStartggEventsByGameId(IntakeEventsByGameIdCommand command)
        {
            const string query = """
                query TournamentQuery($perPage: Int, $pagenum: Int, $videogameIds: [ID], $state: String!, $countryCode: String, $yearStart: Timestamp, $yearEnd: Timestamp) {
                  tournaments(query: {perPage: $perPage, page: $pagenum, filter: {
                    videogameIds: $videogameIds, addrState: $state, countryCode: $countryCode, afterDate: $yearStart, beforeDate: $yearEnd
                  }}) {
                    pageInfo { total totalPages page perPage }
                    nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress
                      registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents
                      events { id startAt videogame { id } slug numEntrants }
                    }
                  }
                }
                """;
            // The existing game command calls its page size Page.
            var (state, countryCode) = StateFilter(command.StateCode);
            return QueryTournamentPages(query, command.Page, page => new
            {
                perPage = command.Page, pagenum = page, state, countryCode, videogameIds = command.GameIDs,
                yearStart = command.StartDate, yearEnd = command.EndDate
            }, onlineOnly: false, CancellationToken.None, state, countryCode);
        }

        private Task<EventGraphQLResult> QueryStartggTournamentsByCountry(IntakeEventsByCountryCommand command, CancellationToken cancellationToken)
        {
            const string query = """
                query TournamentQuery($perPage: Int, $pagenum: Int, $countryCode: String!, $videogameIds: [ID], $yearStart: Timestamp, $yearEnd: Timestamp) {
                  tournaments(query: { perPage: $perPage, page: $pagenum, filter: {
                    countryCode: $countryCode, videogameIds: $videogameIds, afterDate: $yearStart, beforeDate: $yearEnd
                  }}) {
                    nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress
                      registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents
                      events { id startAt videogame { id } slug numEntrants }
                    }
                    pageInfo { total totalPages page perPage }
                  }
                }
                """;
            return QueryTournamentPages(query, command.PerPage, page => new
            {
                perPage = command.PerPage, pagenum = page, countryCode = command.CountryCode,
                videogameIds = EventRequestConstants.VenueGameIds, yearStart = command.StartDate, yearEnd = command.EndDate
            }, onlineOnly: false, cancellationToken, countryCode: command.CountryCode);
        }

        private Task<EventGraphQLResult> QueryStartggTournamentsByState(IntakeEventsByLocationCommand command, CancellationToken cancellationToken)
        {
            const string query = """
                query TournamentQuery($perPage: Int, $pagenum: Int, $state: String!, $countryCode: String, $yearStart: Timestamp, $yearEnd: Timestamp) {
                  tournaments(query: { perPage: $perPage, page: $pagenum, filter: {
                    addrState: $state, countryCode: $countryCode, afterDate: $yearStart, beforeDate: $yearEnd
                  }}) {
                    nodes { id name slug startAt endAt addrState countryCode city lat lng venueAddress
                      registrationClosesAt isRegistrationOpen isOnline hasOfflineEvents
                      events { id startAt videogame { id } slug numEntrants }
                    }
                    pageInfo { total totalPages page perPage }
                  }
                }
                """;
            var (state, countryCode) = StateFilter(command.StateCode);
            return QueryTournamentPages(query, command.PerPage, page => new
            {
                perPage = command.PerPage, pagenum = page, state, countryCode,
                yearStart = command.StartDate, yearEnd = command.EndDate
            }, onlineOnly: false, cancellationToken, state, countryCode);
        }

        private async Task<EventGraphQLResult> QueryTournamentPages(string query, int perPage, Func<int, object> variables,
            bool onlineOnly, CancellationToken cancellationToken, string? state = null, string? countryCode = null)
        {
            var nodes = new List<EventNode>();
            // Repeated online-only results can hide a missing venue at a page boundary.
            // Verify raw identities before any attendance-based filtering.
            HashSet<int>? countryParents = countryCode is not null && state is null ? [] : null;
            int? total = null;
            for (var page = 1; ; page++)
            {
                var request = new GraphQLHttpRequest { Query = query, Variables = variables(page) };
                var context = new TournamentPageContext(page, state, countryCode);
                var result = await DownloadTournamentPage(request, context, onlineOnly, cancellationToken);
                var info = result.PageInfo!;
                var batch = result.Nodes;

                total ??= info.Total;
                if (info.Page != page || info.PerPage != perPage || perPage <= 0 || info.Total < 0 || info.Total != total ||
                    (info.Total == 0 ? info.TotalPages is not (0 or 1) : info.TotalPages != 1 + (info.Total - 1) / perPage) ||
                    batch.Count != Math.Min(perPage, info.Total - nodes.Count))
                    throw context.Incomplete("PageMismatch", "Start.gg returned inconsistent tournament page metadata.");

                if (countryParents is not null)
                    foreach (var node in batch)
                        if (node.Id <= 0 || !countryParents.Add(node.Id))
                            throw context.Incomplete("ParentIdentity", "Start.gg returned an invalid or repeated tournament identity.", node.Id);
                nodes.AddRange(batch);
                if (page >= info.TotalPages)
                    return new EventGraphQLResult { Events = new EventResult { Nodes = nodes } };
            }
        }
        private static string? SafeStateCode(string? value) =>
            value?.Trim() is { Length: 2 } code && code.All(char.IsAsciiLetter) ? code.ToUpperInvariant() : null;
        private readonly record struct TournamentPageContext(int Page, string? State = null, string? CountryCode = null, int? ParentId = null)
        {
            public bool CountrySearch => CountryCode is not null && State is null;

            public void Report(string reason, int? parentId = null) =>
                OperationLog.Event("Catalog.PageRejected", ("ReasonCode", reason), ("Page", Page),
                    ("StateCode", SafeStateCode(State)), ("CountryCode", CountryCode),
                    ("EventLinkId", parentId is > 0 ? parentId : ParentId));

            public IncompleteIntakeException Incomplete(string reason, string message, int? parentId = null)
            {
                Report(reason, parentId);
                return new IncompleteIntakeException(message);
            }
        }
        private Task<EventResult> DownloadTournamentPage(GraphQLHttpRequest request, TournamentPageContext context,
            bool onlineOnly, CancellationToken cancellationToken) =>
            DownloadTournament(request, data => ReadTournamentPage(data, onlineOnly, context), cancellationToken, context);
        private async Task<T> DownloadTournament<T>(GraphQLHttpRequest request, Func<JObject?, T> read,
            CancellationToken cancellationToken, TournamentPageContext? context = null)
        {
            const int maxAttempts = 3;
            for (var attempt = 1; ; attempt++)
            {
                var delay = TimeSpan.FromMilliseconds(500 * attempt);
                try
                {
                    var response = await _requests.SendQueryAsync<JObject>(request, cancellationToken);
                    if (response.Errors is { Length: > 0 })
                    {
                        context?.Report("GraphQLErrors");
                        throw new InvalidOperationException("Start.gg returned an incomplete tournament response.");
                    }
                    return read(response.Data);
                }
                catch (IncompleteIntakeException) when (attempt < maxAttempts) { }
                catch (GraphQLHttpRequestException ex) when (attempt < maxAttempts && RetryableStatus(ex.StatusCode))
                {
                    var retry = ex.ResponseHeaders?.RetryAfter;
                    var requested = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                    // Never retry earlier than requested or hold a message indefinitely.
                    if (requested > TimeSpan.FromMinutes(1)) throw;
                    if (requested > TimeSpan.Zero) delay = requested.Value;
                    else if (ex.StatusCode == HttpStatusCode.TooManyRequests)
                        delay = TimeSpan.FromSeconds(5 * attempt);
                }
                catch (HttpRequestException ex) when (attempt < maxAttempts && ex.StatusCode is null &&
                    ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)
                {
                    // Retry transport failures only. Authorization and validation errors propagate.
                }
                OperationLog.Event("Dependency.Retry", ("Retryable", true), ("Attempt", attempt));
                await Task.Delay(delay, cancellationToken);
            }
        }
        private static bool RetryableStatus(HttpStatusCode status) => status is HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

        private static EventResult ReadTournamentPage(JObject? data, bool onlineOnly, TournamentPageContext context)
        {
            if (data is null) throw context.Incomplete("DataMissing", "Start.gg returned no tournament data.");
            if (data["tournaments"] is not JObject tournaments || tournaments["pageInfo"] is not JObject metadata ||
                metadata["total"]?.Type != JTokenType.Integer || metadata["totalPages"]?.Type != JTokenType.Integer ||
                metadata["page"]?.Type != JTokenType.Integer || metadata["perPage"]?.Type != JTokenType.Integer)
                throw context.Incomplete("PageInfoMissing", "Start.gg returned incomplete tournament page metadata.");
            if (tournaments["nodes"] is not JArray rawNodes ||
                tournaments.ToObject<EventResult>() is not { Nodes: { } nodes, PageInfo: not null } page)
                throw context.Incomplete("NodesMissing", "Start.gg returned incomplete tournament page metadata.");
            for (var i = 0; i < nodes.Count; i++)
            {
                var parent = nodes[i];
                if (parent is null) throw context.Incomplete("ParentNull", "Start.gg returned incomplete parent tournament data.");
                if (context.CountryCode is not null &&
                    (!string.Equals(parent.CountryCode, context.CountryCode, StringComparison.OrdinalIgnoreCase) ||
                      (context.State is not null && !string.Equals(parent.AddrState, context.State, StringComparison.OrdinalIgnoreCase))))
                    throw context.Incomplete("LocationMismatch", "Start.gg returned a tournament outside the requested location.", parent.Id);
                var isOnlineOnly = EventCatalogEntry.IsOnlineOnly(parent.IsOnline, parent.HasOfflineEvents);
                if ((onlineOnly && !isOnlineOnly) || (context.CountrySearch && isOnlineOnly)) continue;
                if (parent.Tournaments is null)
                {
                    var reason = rawNodes[i]?["events"] is null ? "ChildrenMissing" : "ChildrenNull";
                    throw context.Incomplete(reason, "Start.gg returned incomplete child tournament data.", parent.Id);
                }
                if (parent.Tournaments.Any(child => child is null))
                    throw context.Incomplete("ChildNull", "Start.gg returned a missing child tournament.", parent.Id);
                if (context.CountrySearch && !parent.Tournaments.Any(child =>
                    child.Videogame is { } game && EventRequestConstants.VenueGameIds.Contains(game.Id)))
                    throw context.Incomplete("GameMismatch", "Start.gg returned no bracket for the requested games.", parent.Id);
            }
            return page;
        }
        private Task<TournamentLinkGraphQLResult> QueryStartggTournamentDataByLinkId(int tournamentLink)
        {
            return OperationLog.RunAsync<TournamentLinkGraphQLResult>("EventOperations.QueryStartggTournamentDataByLinkId", () =>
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

                return DownloadTournament(request, data =>
                {
                    var child = data?.ToObject<TournamentLinkGraphQLResult>();
                    if (child?.TournamentLink?.Id != tournamentLink)
                        throw new IncompleteIntakeException("Start.gg did not return the requested child tournament.");
                    return child;
                }, CancellationToken.None);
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
                        await conn.OpenMeasuredAsync();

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
