using Microsoft.Extensions.Configuration;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Events;
using SengokuProvider.Library.Services.Legends;
using SengokuDispatcher.Library.Workflows.Players;
using System.Text.Json;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Services.Scheduling
{
    public class ScheduledIntakeService
    {
        private readonly IEventOperations _events;
        private readonly IEventQueryService _eventQueryService;
        private readonly ILegendQueryService _legendQueryService;
        private readonly ILegendIntakeService _legendIntakeService;
        private readonly IPlayerOperations _playerIntakeService;
        private readonly TimeProvider _clock;
        private readonly IConfiguration? _configuration;

        public ScheduledIntakeService(IEventOperations events, IEventQueryService eventQuery, ILegendQueryService legendQuery, ILegendIntakeService legendIntake,
            IPlayerOperations playerIntake)
            : this(events, eventQuery, legendQuery, legendIntake, playerIntake, TimeProvider.System) { }

        public ScheduledIntakeService(IEventOperations events, IEventQueryService eventQuery, ILegendQueryService legendQuery, ILegendIntakeService legendIntake,
            IPlayerOperations playerIntake, TimeProvider clock)
            : this(events, eventQuery, legendQuery, legendIntake, playerIntake, clock, null) { }

        public ScheduledIntakeService(IEventOperations events, IEventQueryService eventQuery, ILegendQueryService legendQuery, ILegendIntakeService legendIntake,
            IPlayerOperations playerIntake, TimeProvider? clock = null, IConfiguration? configuration = null)
        {
            _clock = clock ?? TimeProvider.System;
            _configuration = configuration;
            _events = events;
            _eventQueryService = eventQuery;
            _legendQueryService = legendQuery;
            _legendIntakeService = legendIntake;
            _playerIntakeService = playerIntake;
        }
        public async Task RunTournamentUpdate(CancellationToken cancellationToken)
        {
            // This schedule reloads player standings for every bracket in the league history.
            using var priority = RequestThrottler.UsePriority(RequestPriority.Background);
            Console.WriteLine("Beginning TournamentStandingsUpdate");
            cancellationToken.ThrowIfCancellationRequested();
            var currentResults = await _legendQueryService.GetAvailableLeagues();

            var tempLeagueArr = new int[currentResults.Count];
            for (int i = 0; i < currentResults.Count; i++)
            {
                tempLeagueArr[i] = currentResults[i].LeagueId;
            }

            var currentTournaments = await _eventQueryService.GetTournamentsByLeagueIds(tempLeagueArr);
            int totalSuccess = 0;
            int held = 0;
            foreach (var tournament in currentTournaments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    totalSuccess += await _playerIntakeService.IntakePlayerData(tournament.Id, cancellationToken);
                }
                catch (UnsupportedTeamIntakeException)
                {
                    // Scheduled refreshes have no broker receipt. Identify the held bracket
                    // and continue independent captures before reporting the incomplete run.
                    held++;
                    OperationLog.Event("PlayerIntake.Held", ("TournamentLink", tournament.Id),
                        ("ReasonCode", "TeamEntrantUnsupported"));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (held > 0)
            {
                OperationLog.Data(("ErrorCount", held));
                throw new UnsupportedTeamIntakeException();
            }
            Console.WriteLine($"TournamentStandingsUpdate complete with {totalSuccess} Players Data Inserted");
        }
        public async Task RunCircuitScheduleUpdate(CancellationToken cancellationToken)
        {
            using var priority = RequestThrottler.UsePriority(RequestPriority.Normal);
            Console.WriteLine("Beginning CircuitScheduleUpdate");
            var currentResult = new CircuitUpdateScheduleResult
            {
                Success = new Dictionary<int, string>(),
                Errors = new Dictionary<int, string>()
            };

            var currentCircuits = await _legendQueryService.GetAllActiveLeagueRegions();

            foreach (var circuit in currentCircuits)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    List<AddressEventResult> currentEvents = await _eventQueryService.GetLocalEventsByLeagueRegions([circuit.LeagueId], circuit.Regions, 100);
                    var tempArr = new int[currentEvents.Count];
                    for (int i = 0; i < currentEvents.Count; i++)
                    {
                        tempArr[i] = currentEvents[i].EventLink;
                    }

                    var currentTournaments = await _eventQueryService.GetTournamentsByEventIds(tempArr);
                    if (currentTournaments.Count == 0)
                    {
                        currentResult.Errors.Add(circuit.LeagueId, "No Tournaments Found");
                        continue;
                    }

                    var tempHash = new HashSet<int>();
                    tempHash = currentTournaments.Where(tmnt => tmnt.GameId == circuit.GameId).Select(tmnt => tmnt.Id).ToHashSet();

                    var result = await _legendIntakeService.AddTournamentToLeague(tempHash.ToArray(), circuit.LeagueId);
                    if (result.Successful.Count > 0)
                    {
                        currentResult.Success.Add(circuit.LeagueId, $"{result.Successful.Count} Tournaments Successfully Added to League: {circuit.LeagueId}");
                    }
                    if (result.Failures.Count > 0)
                    {
                        currentResult.Errors.Add(circuit.LeagueId, $"{result.Failures.Count} Tournaments Failed to Add to League: {circuit.LeagueId} - {result.Response}");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    currentResult.Errors.Add(circuit.LeagueId, ex.Message);
                }
            }
            var tempJson = JsonSerializer.Serialize(currentResult);
            Console.WriteLine($"CircuitScheduleUpdate complete with Results:\n\n{tempJson}");
        }
        public async Task RunEventIntakeScheduler(CancellationToken cancellationToken)
        {
            using var priority = RequestThrottler.UsePriority(RequestPriority.Normal);
            Console.WriteLine("Beginning Scheduled Event Intake");
            // Keep the two prior UTC dates. Match Junes' rolling horizon from one
            // instant, even if the scheduler crosses midnight while queuing states.
            var now = _clock.GetUtcNow();
            var today = new DateTimeOffset(now.UtcDateTime.Date);
            int startTimestamp = checked((int)today.AddDays(-EventRequestConstants.LookbackDays).ToUnixTimeSeconds());
            int endTimestamp = checked((int)now.AddDays(EventRequestConstants.LookaheadDays).ToUnixTimeSeconds());
            var currentResult = new TournamentSchedulerResult
            {
                Success = new Dictionary<string, string>(),
                Errors = new Dictionary<string, string>()
            };
            Console.WriteLine("Intaking Online Events....");
            try
            {
                var eventCmd = new IntakeOnlineEventsCommand
                {
                    PerPage = 10,
                    StartDate = startTimestamp,
                    EndDate = endTimestamp,
                    GameIDs = EventRequestConstants.GameIDs,
                    Topic = CommandRegistry.IntakeOnlineEvents
                };
                cancellationToken.ThrowIfCancellationRequested();
                if(!await _events.SendEventIntakeOnlineMessage(eventCmd))
                {
                    currentResult.Errors.Add("Online", "The event command could not be dispatched.");
                }
                else
                {
                    currentResult.Success.Add("Online", "Queued");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                currentResult.Errors.Add("Online", $"Error Intaking Events: {ex.Message} - {ex.InnerException}");
            }
            Console.WriteLine("Verifying States...");
            foreach (var state in EventRequestConstants.StateCodes)
            {
                Console.WriteLine($"Currently on: {state}");
                try
                {
                    var eventCmd = new IntakeEventsByLocationCommand
                    {
                        PerPage = 10,
                        StateCode = state,
                        StartDate = startTimestamp,
                        EndDate = endTimestamp,
                        Filters = EventRequestConstants.Filters,
                        VariableDefinitions = EventRequestConstants.VariableDefinitions,
                        Topic = CommandRegistry.IntakeEventsByLocation
                    };
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!await _events.SendEventIntakeLocationMessage(eventCmd))
                    {
                        currentResult.Errors.Add(state, "The event command could not be dispatched.");
                    }
                    else
                    {
                        currentResult.Success.Add(state, "Queued");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    currentResult.Errors.Add(state, $"Error Intaking State: {ex.Message} - {ex.InnerException}");
                    continue;
                }
            }
            // Each country is an independent delivery. Keep both the US state
            // messages and worldwide online work ahead of this optional expansion.
            foreach (var country in EventRequestConstants.VenueCountries)
            {
                if (!EventRequestConstants.CountryEnabled(_configuration, country)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var command = new IntakeEventsByCountryCommand
                {
                    CountryCode = country, PerPage = 10, StartDate = startTimestamp, EndDate = endTimestamp
                };
                try
                {
                    if (await _events.SendEventIntakeCountryMessage(command))
                        currentResult.Success.Add(country, "Queued");
                    else
                        currentResult.Errors.Add(country, "The country command could not be dispatched.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    currentResult.Errors.Add(country, "The country command failed.");
                }
                OperationLog.Event("Catalog.CountryDispatch", ("CountryCode", country),
                    ("Outcome", currentResult.Success.ContainsKey(country) ? "Queued" : "Failed"));
            }
            Console.WriteLine($"Intake Completed: Success: {currentResult.Success.Count} \n\n Failed: {currentResult.Errors.Count}");
            if (EventRequestConstants.VenueCountries.Any(currentResult.Errors.ContainsKey))
                throw new InvalidOperationException("One or more scheduled country searches could not be queued.");
        }
    }
}
