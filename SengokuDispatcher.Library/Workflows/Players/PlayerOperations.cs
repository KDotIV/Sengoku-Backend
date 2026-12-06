using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuDispatcher.Library.Services.Players;
using Dapper;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Npgsql;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Models.Legends;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Common.Interfaces;
using SengokuProvider.Library.Services.Events;
using SengokuProvider.Library.Services.Legends;
using SengokuProvider.Library.Services.Players;
using SengokuDispatcher.Library.Models.Messaging;
using System.Collections.Concurrent;
using System.Text;

namespace SengokuDispatcher.Library.Workflows.Players
{
    public sealed class BracketRunnerService(IPlayerQueryService query, IBracketRunnerStore store,
        BracketRunnerOptions options, Microsoft.Extensions.Logging.ILogger<BracketRunnerService> logger) : IBracketRunnerService
    {
        public async Task<BracketLookupResult> Lookup(BracketLookupRequest request, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            return await query.LookupBracketPlayers(request, timeout.Token);
        }
        public Task<BracketWatchResult?> Get(Guid watchId, CancellationToken ct) => store.Read(watchId, options.ManualSeconds, ct);
        public async Task<BracketWatchResult> Refresh(BracketSnapshotRequest request, CancellationToken ct)
        {
            request.EventSlug = StartggNormalization.BracketSlug(request.EventSlug, requireEvent: true);
            if (request.StartggPlayerId <= 0) throw new ArgumentException("A positive Start.gg player ID is required.");
            var claim = await store.Request(request, options.ManualSeconds, options.LeaseSeconds, ct);
            if (claim.Lease == null) return claim.Result;
            await Capture(claim.Lease, ct);
            return await Get(claim.Lease.WatchId, ct) ?? throw new InvalidOperationException("Snapshot watch was not found.");
        }
        public async Task<bool> RefreshNext(CancellationToken ct)
        {
            var lease = await store.ClaimDue(options.LeaseSeconds, ct);
            if (lease == null) return false;
            await Capture(lease, ct);
            return true;
        }
        private async Task Capture(BracketRefreshLease lease, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            var ct = deadline.Token;
            try
            {
                var ev = await query.QueryBracketEvent(lease.EventSlug, lease.StartggPlayerId, ct);
                var entrant = ev.UserEntrant ?? throw new ArgumentException("No confirmed entrant is available.");
                var snapshot = new BracketSnapshot { WatchId=lease.WatchId, EventId=ev.Id, EventSlug=lease.EventSlug,
                    EventName=ev.Name ?? "Unknown", StartggPlayerId=lease.StartggPlayerId, EntrantId=entrant.Id,
                    CapturedAt=DateTimeOffset.UtcNow, StartTime=Timestamp(ev.StartAt),
                    FinalPlacement=entrant.Standing?.IsFinal == true && entrant.Standing.Placement > 0 ? entrant.Standing.Placement : null,
                    EntrantCount=ev.NumEntrants > 0 ? ev.NumEntrants : null };
                bool final = entrant.IsDisqualified == true || entrant.Standing?.IsFinal == true || ev.State == "COMPLETED";
                var seeds = (entrant.Seeds ?? []).Where(s => s.PhaseGroup?.Id > 0).DistinctBy(s => s.PhaseGroup!.Id).ToList();
                if (seeds.Count > 1 && seeds.Any(s => s.Phase?.PhaseOrder == null && s.PhaseGroup?.Phase?.PhaseOrder == null))
                    throw new ApplicationException("Start.gg has not provided an unambiguous phase order.");
                seeds = seeds.OrderBy(s => s.Phase?.PhaseOrder ?? s.PhaseGroup?.Phase?.PhaseOrder ?? 0).ToList();
                PhaseGroup? selected = null;
                bool active = false;
                bool waitingForSeeding = false;
                foreach (var seed in seeds)
                {
                    selected = seed.PhaseGroup!;
                    selected.Phase ??= seed.Phase;
                    if (selected.BracketType is not ("SINGLE_ELIMINATION" or "DOUBLE_ELIMINATION" or "ROUND_ROBIN"))
                        throw new ArgumentException("This singles bracket format is not supported.");
                    if (final) continue;
                    var downloaded = await query.QueryBracketSnapshotGroup(selected.Id, ct);
                    selected.Sets = downloaded.PhaseGroup?.Sets ?? throw new ApplicationException("Incomplete pool download.");
                    if (downloaded.PhaseGroup?.BracketType != selected.BracketType)
                        throw new ApplicationException("The pool format changed while downloading.");
                    var played = selected.Sets.Nodes!.Where(s => s.Slots?.Any(x => x.Entrant?.Id == entrant.Id) == true).ToList();
                    active = BracketCardBuilder.HasRemainingSets(selected, entrant.Id);
                    waitingForSeeding = played.Count == 0 && selected.State != 3;
                    if (active || waitingForSeeding) break;
                }
                if (selected != null)
                {
                    snapshot.PhaseGroupId=selected.Id; snapshot.PhaseId=selected.Phase?.Id;
                    snapshot.PhaseName=selected.Phase?.Name; snapshot.PoolName=selected.DisplayIdentifier;
                    snapshot.BracketType=selected.BracketType;
                    snapshot.StartTime=new[] {selected.FirstRoundTime,selected.StartAt,selected.Wave?.StartAt,ev.StartAt}.Select(Timestamp).FirstOrDefault(t=>t!=null);
                    if (active && !final) snapshot.Path=BracketCardBuilder.BuildPath(selected, entrant.Id);
                }
                snapshot.State = entrant.IsDisqualified == true ? "Disqualified" : final
                    ? entrant.Standing?.Placement == 1 ? "Completed" : "Eliminated"
                    : selected == null ? "AwaitingAssignment" : waitingForSeeding ? "AwaitingSeeding"
                    : active ? selected?.State != 2 && snapshot.StartTime > DateTimeOffset.UtcNow ? "Scheduled" : "Active" : "AwaitingNextRound";
                var history = BracketCardBuilder.BuildPlayedHistory(
                    await query.QueryBracketPlayedSets(entrant.Id, ev.Id, ct), entrant.Id, lease.EventSlug);
                snapshot.PlayedSets=history.Sets;
                snapshot.ByeCount=history.Byes;
                snapshot.PlayedSetsOrder=history.Order;
                snapshot.PlayedSetsStatus="Complete";
                var players = snapshot.Path.Select(p => p.PlayerLink)
                    .Concat(history.Sets.Select(set => set.OpponentStartggPlayerId))
                    .Prepend(lease.StartggPlayerId).Distinct().ToArray();
                if (players.Length > 256) throw new ArgumentException("This pool exceeds the supported snapshot size of 256 players.");
                foreach (var playerId in players) snapshot.Players.Add(await PlayerCard(playerId, ct));
                // A full snapshot replaces the last successful one atomically, only while this lease is owned.
                snapshot.CapturedAt=DateTimeOffset.UtcNow;
                int delay = snapshot.State != "Active" && snapshot.StartTime > snapshot.CapturedAt ? options.PrestartMinutes*60 : options.ActiveMinutes*60;
                if (!await store.Complete(lease, snapshot, delay, final, ct))
                    throw new ApplicationException("A newer refresh owns this snapshot; the stale result was discarded.");
                Sengoku.Observability.OperationLog.Event("BracketRunner.SnapshotSaved", ("WatchId",lease.WatchId),
                    ("PhaseGroupId",snapshot.PhaseGroupId), ("State",snapshot.State), ("PlayerCount",players.Length));
            }
            catch (Exception ex)
            {
                // Cleanup has its own short deadline so request/host cancellation cannot strand a lease.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await store.Fail(lease, ex is ArgumentException ? ex.Message : "Refresh unavailable; the previous snapshot is retained.",
                    options.ActiveMinutes*60, ex is ArgumentException and not IncompleteBracketException, cleanup.Token); }
                catch (Exception cleanupError) { Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, cleanupError, "Could not release snapshot lease {WatchId}",lease.WatchId); }
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, ex, "Bracket snapshot refresh failed for {WatchId}",lease.WatchId);
                Sengoku.Observability.OperationLog.Failure(ex);
            }
        }
        private async Task<BracketPlayerCard> PlayerCard(int playerId, CancellationToken ct)
        {
            var token=Guid.NewGuid();
            for (int wait=0; wait<20; wait++)
            {
                var claim=await store.ClaimCard(playerId,token,options.LeaseSeconds,ct);
                if (claim.Card != null) return claim.Card;
                if (claim.Outcome == "Claimed")
                {
                    try
                    {
                        var card=await query.QueryBracketPlayerCard(playerId,DateTimeOffset.UtcNow,ct);
                        if (!await store.CompleteCard(playerId,token,card,options.HistoryHours*3600,ct))
                            throw new ApplicationException("The player history cache lease expired.");
                        return card;
                    }
                    finally
                    {
                        using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await store.ReleaseCard(playerId,token,cleanup.Token);
                    }
                }
                await Task.Delay(250,ct);
            }
            throw new ApplicationException("Player history is being refreshed by another request.");
        }
        private static DateTimeOffset? Timestamp(long? value) => value is > 0 ? DateTimeOffset.FromUnixTimeSeconds(value.Value) : null;
    }

    public class PlayerOperations : IPlayerOperations
    {
        private readonly ICommonDatabaseService _commonDatabaseService;
        private readonly IPlayerQueryService _queryService;
        private readonly ILegendQueryService _legendQueryService;
        private readonly IEventQueryService _eventQueryService;
        private readonly IAzureBusApiService _azureBusApiService;
        private readonly IConfiguration _config;
        private readonly IPlayerIntakeService _intakeService;
        private readonly IBracketCheckpointStore _checkpoints;
        private readonly IBracketTournamentBootstrap? _bootstrap;

        private readonly string _connectionString;
        private ConcurrentDictionary<int, int> _playersCache;
        private ConcurrentDictionary<int, string> _playerRegistry;
        private HashSet<int> _eventCache;
        private int _currentEventId;
        private static Random _rand = new Random();

        public PlayerOperations(string connectionString, IConfiguration configuration, ICommonDatabaseService commonServices, IPlayerQueryService playerQueryService,
            ILegendQueryService legendQueryService, IEventQueryService eventQueryService, IAzureBusApiService serviceBus, IPlayerIntakeService intakeService,
            IBracketCheckpointStore checkpoints, IBracketTournamentBootstrap? bootstrap = null)
        {
            _connectionString = connectionString;
            _config = configuration;
            _commonDatabaseService = commonServices;
            _queryService = playerQueryService;
            _legendQueryService = legendQueryService;
            _eventQueryService = eventQueryService;
            _azureBusApiService = serviceBus;
            _intakeService = intakeService;
            _checkpoints = checkpoints;
            _bootstrap = bootstrap;
            _playersCache = new ConcurrentDictionary<int, int>();
            _playerRegistry = new ConcurrentDictionary<int, string>();
            _eventCache = new HashSet<int>();
        }
        public async Task<bool> SendPlayerIntakeMessage(int tournamentLink)
        {
            if (_config == null || string.IsNullOrEmpty(_config["ServiceBusSettings:PlayerReceivedQueue"]))
            {
                Console.WriteLine("Service Bus Settings Cannot be empty or null");
                return false;
            }
            if (tournamentLink == 0)
            {
                Console.WriteLine("Event Url cannot be null or empty");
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
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred: {ex.StackTrace}", ex);
            }
        }
        public async Task<int> IntakePlayerData(int tournamentLink)
        {
            try
            {
                PlayerGraphQLResult? newPlayerData = await _queryService.QueryPlayerDataFromStartgg(tournamentLink);
                if (newPlayerData == null) { return 0; }

                _eventCache.Add(newPlayerData.TournamentLink.EventLink.Id);
                _currentEventId = newPlayerData.TournamentLink.EventLink.Id;
                int playerSuccess = await ProcessPlayerData(newPlayerData);

                Console.WriteLine($"Players Inserted from Registry: {_playerRegistry.Count}");

                Console.WriteLine("Starting Standings Processing");
                var standingsSuccess = await ProcessNewPlayerStandings(newPlayerData);

                Console.WriteLine($"{standingsSuccess} total standings added for player");

                return standingsSuccess;
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred during Player Intake: {ex.StackTrace}", ex);
            }
        }
        public async Task<int> OnboardPreviousTournamentData(OnboardPlayerDataCommand command, int volumeLimit = 100)
        {
            List<Task<int>> batchTasks = new List<Task<int>>();
            List<PlayerStandingResult> currentBatch = new List<PlayerStandingResult>();
            try
            {
                PastEventPlayerData queryResult = await _queryService.QueryStartggPreviousEventData(command.PlayerId, command.GamerTag, command.PerPage);

                if (queryResult == null || queryResult.PlayerQuery == null || queryResult.PlayerQuery.User == null || queryResult.PlayerQuery.User.Events == null || queryResult?.PlayerQuery?.User?.Events?.Nodes?.Count == 0) { return 0; }

                var mappedResult = MapPreviousTournamentData(queryResult);
                var standingsSuccess = await _intakeService.IntakePlayerStandingData(mappedResult);

                Console.WriteLine($"{standingsSuccess} total standings added for player");

                return standingsSuccess;
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Unexpected Error Occurred during Player Intake: {ex.StackTrace}", ex);
            }
        }
        public async Task<PlayerOnboardResult> OnboardBracketPathByBracketSlug(string bracketSlug, int playerId)
        {
            var onboardResult = new PlayerOnboardResult { Response = "Open" };

            if (string.IsNullOrEmpty(bracketSlug) || playerId <= 0)
            {
                onboardResult.Response = "FAILED: BracketSlug or PlayerId cannot be null or empty";
                return onboardResult;
            }
            (bool flowControl, PlayerOnboardResult value, string[] returnedSlug) = await VerifyBracketSlug(bracketSlug, onboardResult);
            if (!flowControl)
            {
                return value;
            }

            if (!int.TryParse(returnedSlug[2], out var tempBracketId) || tempBracketId <= 0 ||
                !int.TryParse(returnedSlug[1], out var phaseId) || phaseId <= 0)
                return new PlayerOnboardResult { Response = "FAILED: Invalid bracket or phase ID", Status = "Failed" };

            int tempTournamentId = Convert.ToInt32(returnedSlug[3]);
            var requestKey = $"{tempTournamentId}:{tempBracketId}:{playerId}";

            var saved=await _checkpoints.FindAsync(requestKey);
            if (saved!=null) return ExpireIfNeeded(saved).Result;
            var player = await _queryService.GetPlayerDataById(playerId);
            if (player == null || player.Id <= 0 || player.PlayerLinkID <= 0)
                throw new ArgumentException("Player was not found or has no start.gg link.");
            // Upstream HTTP must finish before taking a database connection/transaction lock.
            var bracket = await _queryService.QueryBracketDataFromStartggByBracketId(tempBracketId);
            var prepared = await ProcessNewBracketData(bracket, player, tempTournamentId, requestKey);
            var checkpoint = await _checkpoints.ExecuteAsync(requestKey, async (existing, connection, transaction) =>
            {
                // Another caller may have committed while we were downloading; its checkpoint wins.
                if (existing != null) return ExpireIfNeeded(existing);
                return await AdvanceBracketAsync(prepared, connection, transaction);
            });
            return checkpoint.Result;
        }
        public async Task<PlayerOnboardResult?> GetBracketProcessingStatus(Guid operationId, int? ownerPlayerId = null)
        {
            var checkpoint = await _checkpoints.GetAsync(operationId);
            if (ownerPlayerId.HasValue && checkpoint?.Data.PlayerTournamentCard.PlayerID != ownerPlayerId) return null;
            return checkpoint == null ? null : ExpireIfNeeded(checkpoint).Result;
        }
        public async Task<PlayerOnboardResult?> ResumeBracketProcessing(Guid operationId)
        {
            var checkpoint = await _checkpoints.GetAsync(operationId);
            if (checkpoint == null) return null; // Retention cleanup may precede a late duplicate.

            var resumed = await _checkpoints.ExecuteAsync(checkpoint.RequestKey, async (current, connection, transaction) =>
            {
                if (current == null) throw new InvalidOperationException("Checkpoint was removed.");

                ExpireIfNeeded(current);

                if (current.Result.Status != "Pending") return current;
                if (current.SchemaVersion != 1)
                {
                    current.Result.Status = "Failed";
                    current.Result.Response = "Unsupported bracket checkpoint schema.";
                    return current;
                }
                return await AdvanceBracketAsync(current, connection, transaction);
            });
            return resumed.Result;
        }
        public async Task<PlayerOnboardResult?> RetryBracketProcessing(Guid operationId, int? ownerPlayerId = null)
        {
            var checkpoint = await _checkpoints.GetAsync(operationId);
            if (checkpoint == null || (ownerPlayerId.HasValue && checkpoint.Data.PlayerTournamentCard.PlayerID != ownerPlayerId)) return null;
            var retried = await _checkpoints.ExecuteAsync(checkpoint.RequestKey, async (current, conn, tx) =>
            {
                if (current == null) throw new KeyNotFoundException("Operation no longer exists.");
                ExpireIfNeeded(current);
                if (current.Result.Status is not ("Failed" or "Expired")) return current;
                current.ExpiresAt = DateTime.UtcNow.AddHours(24);
                current.NextAttemptAt = DateTime.MinValue;
                current.Result = new PlayerOnboardResult { OperationId = current.OperationId, Status = "Pending", Response = "Retrying saved bracket snapshot." };
                return await AdvanceBracketAsync(current, conn, tx);
            });
            return retried.Result;
        }
        private static BracketProcessingCheckpoint ExpireIfNeeded(BracketProcessingCheckpoint checkpoint)
        {
            checkpoint.Result.OperationId = checkpoint.OperationId;
            if (checkpoint.Result.Status == "Pending" && checkpoint.ExpiresAt <= DateTime.UtcNow)
            {
                checkpoint.Result.Status = "Expired";
                checkpoint.Result.Response = "Bracket processing expired while waiting for legends.";
            }
            return checkpoint;
        }
        private async Task<BracketProcessingCheckpoint> AdvanceBracketAsync(BracketProcessingCheckpoint checkpoint,
            NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            var links = checkpoint.Attempts > 0 ? checkpoint.MissingPlayerLinks
                : checkpoint.ExpectedOpponents.Select(x => x.PlayerLink).Distinct().ToArray();
            if (checkpoint.RequestingPlayerLink > 0 && !checkpoint.RequestingLegendReady)
                links = links.Append(checkpoint.RequestingPlayerLink).Distinct().ToArray();

            var legends = links.Length == 0 ? new List<LegendData>() : await _legendQueryService.GetLegendsByPlayerLink(links);
            checkpoint.RequestingLegendReady |= (legends ?? []).Any(x => x.PlayerLinkId == checkpoint.RequestingPlayerLink && x.PlayerId == checkpoint.Data.PlayerTournamentCard.PlayerID);
            checkpoint.MissingPlayerLinks = BracketCardBuilder.Build(checkpoint, legends ?? []);
            if (checkpoint.RequestingPlayerLink > 0 && !checkpoint.RequestingLegendReady)
                checkpoint.MissingPlayerLinks = checkpoint.MissingPlayerLinks.Append(checkpoint.RequestingPlayerLink).Distinct().ToArray();

            if (checkpoint.MissingPlayerLinks.Length == 0)
            {
                checkpoint.Result = await _intakeService.SaveVictoryPathData(checkpoint.Data, connection, transaction);
                checkpoint.Result.Status = "Completed";
                return checkpoint;
            }

            // Completion notifications may arrive before the fallback retry. Recheck
            // legends immediately, but avoid issuing duplicate intake requests early.
            if (checkpoint.NextAttemptAt > DateTime.UtcNow) return checkpoint;
            checkpoint.Attempts++;
            checkpoint.NextAttemptAt = DateTime.UtcNow.AddMinutes(2);
            var legendQueue = _config["ServiceBusSettings:LegendReceivedQueue"];
            var playerQueue = _config["ServiceBusSettings:PlayerReceivedQueue"];

            if (string.IsNullOrWhiteSpace(legendQueue) || string.IsNullOrWhiteSpace(playerQueue))
                throw new InvalidOperationException("LegendReceivedQueue and PlayerReceivedQueue must be configured.");
            await _checkpoints.EnqueueAsync(connection, transaction, checkpoint.OperationId, legendQueue,
                new OnboardReceivedData
                {
                    Command = new OnboardLegendsByPlayerLinkCommand
                    {
                        Topic = CommandRegistry.OnboardPlayersByLinkData,
                        PlayerLinkIds = checkpoint.MissingPlayerLinks,
                        OperationId = checkpoint.OperationId
                    },
                    MessagePriority = MessagePriority.SystemIntake
                }, DateTime.UtcNow);

            var standings = await _queryService.GetStandingsDataByPlayerLinks(checkpoint.MissingPlayerLinks);
            var linksWithStandings = (standings ?? []).Select(x => x.TournamentLinks.PlayerLinkId).ToHashSet();

            // Only bootstrap tournament intake when a missing legend also lacks
            // standings. Do not repeat that work when legends alone are missing.
            if (checkpoint.MissingPlayerLinks.Any(x => !linksWithStandings.Contains(x)))
                await _checkpoints.EnqueueAsync(connection, transaction, checkpoint.OperationId, playerQueue,
                    new PlayerReceivedData
                    {
                        Command = new IntakePlayersByTournamentCommand
                        { Topic = CommandRegistry.IntakePlayersByTournament, TournamentLink = checkpoint.Data.TournamentLinkID },
                        MessagePriority = MessagePriority.SystemIntake
                    }, DateTime.UtcNow);

            await _checkpoints.EnqueueAsync(connection, transaction, checkpoint.OperationId, playerQueue,
                new PlayerReceivedData
                {
                    Command = new ResumeBracketProcessingCommand { OperationId = checkpoint.OperationId },
                    MessagePriority = MessagePriority.SystemIntake
                }, checkpoint.NextAttemptAt < checkpoint.ExpiresAt ? checkpoint.NextAttemptAt : checkpoint.ExpiresAt);

            return checkpoint;
        }
        private async Task<BracketProcessingCheckpoint> ProcessNewBracketData(PhaseGroupGraphQL bracketData, PlayerData playerData, int tournamentId, string requestKey)
        {
            if (bracketData?.PhaseGroup?.Sets?.Nodes == null || bracketData.PhaseGroup.Id == 0 || bracketData.PhaseGroup.Sets.Nodes.Count == 0)
            {
                throw new ArgumentException("No bracket sets are available to process.");
            }
            try
            {
                var result = new BracketVictoryPathData
                {
                    TournamentLinkID = tournamentId,
                    BracketId = bracketData.PhaseGroup.Id,
                    PlayerStartggLink = playerData.PlayerLinkID,
                    EventLinkID = 0,
                    TournamentName = "Unknown",
                    RoundNum = bracketData.PhaseGroup.DisplayIdentifier ?? "Unknown",
                    PlayerTournamentCard = new PlayerTournamentCard
                    {
                        PlayerID = playerData.Id,
                        PlayerName = playerData.PlayerName,
                        PlayerResults = new List<PlayerStandingResult>()
                    },
                    EntrantSetCards = new List<EntrantSetCard>()
                };

                foreach (var setData in bracketData.PhaseGroup.Sets.Nodes)
                {
                    if (setData == null || setData.Slots == null || setData.Slots.Count < 2) continue;
                    var entrantOne = setData.Slots[0].Entrant;
                    var entrantTwo = setData.Slots[1].Entrant;
                    var entrantOnePlayerId = entrantOne?.Participants?.FirstOrDefault()?.Player?.Id;
                    var entrantTwoPlayerId = entrantTwo?.Participants?.FirstOrDefault()?.Player?.Id;

                    if (entrantOnePlayerId == playerData.PlayerLinkID || entrantTwoPlayerId == playerData.PlayerLinkID)
                    {
                        if (entrantOne?.Participants?.Count(x => x.Player != null) > 1 ||
                            entrantTwo?.Participants?.Count(x => x.Player != null) > 1)
                            throw new ArgumentException("Bracket runner currently supports singles entrants only.");
                        if (entrantOnePlayerId == entrantTwoPlayerId)
                        {
                            Console.WriteLine($"Entrant One and Two are the same: {entrantOne?.Name} - {entrantOne?.Id}");
                            continue;
                        }
                        result.PlayerTournamentCard.EntrantID = entrantOnePlayerId == playerData.PlayerLinkID ? entrantOne?.Id ?? 0 : entrantTwo?.Id ?? 0;
                        Console.WriteLine($"Player Entrant ID found: {result.PlayerTournamentCard.EntrantID} for Player: {playerData.PlayerName} in Tournament: {tournamentId}");
                        break;
                    }
                }
                var tempPlayerArr = new int[] { playerData.Id };
                var tempTournamentArr = new int[] { tournamentId };
                var tournament = (await _eventQueryService.GetTournamentLinksById(tempTournamentArr)).FirstOrDefault();
                if (tournament != null)
                {
                    result.EventLinkID = tournament.EventId;
                    result.TournamentName = _commonDatabaseService.CleanUrlSlugName(tournament.UrlSlug);
                }
                PlayerStandingResult? firstRecord;
                List<PlayerStandingResult> playerStanding = await _queryService.GetStandingsDataByPlayerIds(tempPlayerArr, tempTournamentArr);
                if (playerStanding == null || playerStanding.Count == 0)
                {
                    firstRecord = new PlayerStandingResult
                    {
                        TournamentLinks = new Links
                        {
                            PlayerId = playerData.Id,
                            EntrantId = result.PlayerTournamentCard.EntrantID,
                        },
                        LastUpdated = DateTime.UtcNow,
                    };
                }
                else firstRecord = playerStanding.FirstOrDefault(x => x.TournamentLinks?.PlayerId == playerData.Id);
                result.PlayerTournamentCard.PlayerResults = playerStanding ?? [];
                if (firstRecord?.StandingDetails != null)
                {
                    if (firstRecord.StandingDetails.EventId > 0) result.EventLinkID = firstRecord.StandingDetails.EventId;
                    if (!string.IsNullOrWhiteSpace(firstRecord.StandingDetails.TournamentName))
                        result.TournamentName = firstRecord.StandingDetails.TournamentName;
                }
                if (result.PlayerTournamentCard.EntrantID == 0)
                    throw new ArgumentException("The player is not present in this bracket.");

                var expectedOpponents = BracketCardBuilder.BuildPath(bracketData.PhaseGroup, result.PlayerTournamentCard.EntrantID);

                return new BracketProcessingCheckpoint
                {
                    RequestKey = requestKey,
                    BracketId = bracketData.PhaseGroup.Id,
                    Data = result,
                    RequestingPlayerLink = playerData.PlayerLinkID,
                    ExpectedOpponents = expectedOpponents
                };
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                Console.WriteLine($"BracketRunner error occurred: {ex.Message}");
                throw;
            }
        }
        private async Task<(bool flowControl, PlayerOnboardResult value, string[] returnedSlug)> VerifyBracketSlug(string bracketSlug, PlayerOnboardResult onboardResult)
        {
            if (!Uri.TryCreate(bracketSlug, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host is not ("start.gg" or "www.start.gg") || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
            {
                onboardResult.Response = "FAILED: bracketSlug is not a valid URL";
                return (false, onboardResult, Array.Empty<string>());
            }
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // Find "brackets" marker
            var bracketIndex = Array.IndexOf(segments, "brackets");
            // we need at least two IDs after it
            if (bracketIndex != 4 || segments.Length != bracketIndex + 3)
            {
                onboardResult.Response = "FAILED: URL must contain '/brackets/{id1}/{id2}'";
                return (false, onboardResult, Array.Empty<string>());
            }

            var firstPart = StartggNormalization.Normalize(string.Join("/", segments.Take(bracketIndex)), false);
            var id1 = segments[bracketIndex + 1];
            var id2 = segments[bracketIndex + 2];

            if (!int.TryParse(id1, out var phaseId) || phaseId <= 0 || !int.TryParse(id2, out var bracketId) || bracketId <= 0)
                throw new ArgumentException("Invalid phase or bracket ID.");
            if (_bootstrap != null)
            {
                var tournamentId = await _bootstrap.Ensure(firstPart, phaseId, bracketId);
                return (true, onboardResult, new[] { firstPart, id1, id2, tournamentId.ToString() });
            }
            TournamentData tournamentLink = await _eventQueryService.GetTournamentLinkbyUrl(firstPart);
            if (tournamentLink == null || tournamentLink.Id == 0)
            {
                onboardResult.Response = "FAILED: Tournament Link not found for the provided URL";
                return (false, onboardResult, Array.Empty<string>());
            }
            return (flowControl: true, value: onboardResult, returnedSlug: new[] { firstPart, id1, id2, tournamentLink.Id.ToString() });
        }
        private List<PlayerStandingResult> MapPreviousTournamentData(PastEventPlayerData? playerData)
        {
            List<PlayerStandingResult> mappedResult = new List<PlayerStandingResult>();

            if (playerData == null || playerData.PlayerQuery?.User?.Events?.Nodes == null || playerData.PlayerQuery.User.Events.Nodes.Count == 0)
            {
                Console.WriteLine("No PastPlayerData to process");
                return mappedResult;
            }

            foreach (var tempNode in playerData.PlayerQuery.User.Events.Nodes)
            {
                if (tempNode == null || tempNode.Entrants?.Nodes == null || tempNode.Entrants.Nodes.Count == 0 || tempNode.NumEntrants == 0)
                {
                    continue;
                }

                var firstRecord = tempNode.Entrants.Nodes.First();
                if (firstRecord.Standing == null)
                {
                    continue;
                }

                int numEntrants = tempNode.NumEntrants ?? 0;
                int totalPoints = CalculateLeaguePoints(firstRecord, numEntrants);

                var newStanding = new PlayerStandingResult
                {
                    Response = "Open",
                    EntrantsNum = numEntrants,
                    UrlSlug = tempNode.Slug ?? string.Empty,
                    LastUpdated = DateTime.UtcNow,
                    StandingDetails = new StandingDetails
                    {
                        IsActive = firstRecord.Standing.IsActive ?? false,
                        Placement = firstRecord.Standing.Placement ?? 0,
                        GamerTag = playerData.PlayerQuery.GamerTag ?? string.Empty,
                        EventId = tempNode.EventLink?.Id ?? 0,
                        EventName = tempNode.EventLink?.Name ?? string.Empty,
                        TournamentId = tempNode.Id,
                        TournamentName = tempNode.Name ?? string.Empty
                    },
                    TournamentLinks = new Links
                    {
                        EntrantId = firstRecord.Id,
                        StandingId = firstRecord.Standing.Id,
                        PlayerId = firstRecord?.Participants?.FirstOrDefault()?.Player?.Id ?? 0
                    }
                };
                mappedResult.Add(newStanding);
            }
            return mappedResult;
        }
        private async Task<int> ProcessNewPlayerStandings(PlayerGraphQLResult tournamentData, int volumeLimit = 100)
        {

            var mappedStandings = MapStandingsData(tournamentData);
            var result = await _intakeService.IntakePlayerStandingData(mappedStandings);
            return result;
        }
        private List<PlayerStandingResult> MapStandingsData(PlayerGraphQLResult? data)
        {
            List<PlayerStandingResult> mappedResult = new List<PlayerStandingResult>();
            if (data == null) return mappedResult;

            // Guard against null tournament/entrants/nodes to avoid CS8602
            if (data.TournamentLink?.Entrants?.Nodes == null || data.TournamentLink.Entrants.Nodes.Count == 0)
                return mappedResult;

            var allIds = data.TournamentLink.Entrants.Nodes
                           .Select(n => n.Id);

            var duplicates = allIds
                .GroupBy(id => id)
                .Where(g => g.Count() > 1)
                .Select(g => new { EntrantId = g.Key, Count = g.Count() })
                .ToList();

            if (duplicates.Any())
            {
                Console.WriteLine("Found duplicate entrant IDs:");
                foreach (var dup in duplicates)
                    Console.WriteLine($"  • {dup.EntrantId} appears {dup.Count} times");
            }
            else
            {
                Console.WriteLine("No duplicate entrant IDs detected.");
            }

            Dictionary<int, int> entrantsRegistry = new Dictionary<int, int>();
            foreach (var tempNode in data.TournamentLink.Entrants.Nodes)
            {
                if (tempNode.Standing == null) continue;
                int numEntrants = data.TournamentLink.NumEntrants ?? 0;
                try
                {
                    int totalPoints = CalculateLeaguePoints(tempNode, numEntrants);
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
                            GamerTag = tempNode.Participants?.FirstOrDefault()?.Player?.GamerTag ?? "",
                            EventId = data.TournamentLink.EventLink.Id,
                            EventName = data.TournamentLink.EventLink.Name,
                            TournamentId = data.TournamentLink.Id,
                            TournamentName = data.TournamentLink.Name,
                            LeaguePoints = totalPoints
                        },
                        TournamentLinks = new Links
                        {
                            EntrantId = tempNode.Id,
                            StandingId = tempNode.Standing.Id,
                            PlayerId = tempNode.Participants?.FirstOrDefault()?.Player?.Id ?? 0,
                        }
                    };
                    mappedResult.Add(newStandings);
                    entrantsRegistry[tempNode.Id] = mappedResult.Count - 1; // Track index in list
                }
                catch (Exception ex)
                {
                    Sengoku.Observability.OperationLog.Failure(ex);
                    Console.WriteLine($"Error Occured populating Standing Data: {ex.Message}, {ex.StackTrace}");
                    continue;
                }
            }
            return mappedResult;
        }
        private int CalculateLeaguePoints(CommonEntrantNode tempNode, int totalEntrants, bool isRookieEvent = false)
        {
            // Base participation points
            int participationPoints = 10;
            double multiplier = 1.0;

            if (isRookieEvent)
            {
                participationPoints = 5;
                multiplier = CommonConstants.RookieMultiplier;
            }

            double totalPoints = participationPoints;

            int placement = tempNode.Standing?.Placement ?? int.MaxValue;

            // Apply main or rookie distribution
            foreach (var entry in CommonConstants.EnhancedPointDistribution)
            {
                if (placement <= entry.Key)
                {
                    totalPoints += entry.Value;
                    break;
                }
            }

            totalPoints *= multiplier;

            // Use a logarithmic scale to reduce the impact of large tournaments
            double entrantFactor = Math.Log(totalEntrants + 1); // +1 to avoid log(1) = 0
            totalPoints *= entrantFactor;

            // Ensure minimum points for participation
            int finalPoints = (int)Math.Floor(totalPoints);
            if (finalPoints < participationPoints)
            {
                finalPoints = participationPoints;
            }

            return finalPoints;
        }
        private async Task SendOnboardMessage(int playerId, string playerName)
        {
            if (string.IsNullOrEmpty(_config["ServiceBusSettings:legendreceivedqueue"]) || _config == null)
            {
                Console.WriteLine("Service Bus Settings Cannot be empty or null");
                return;
            }
            try
            {
                var newCommand = new OnboardReceivedData
                {
                    Command = new OnboardPlayerDataCommand
                    {
                        PlayerId = playerId,
                        GamerTag = playerName,
                        Topic = CommandRegistry.OnboardPlayerData,
                    },
                    MessagePriority = MessagePriority.SystemIntake
                };
                var messageJson = JsonConvert.SerializeObject(newCommand, JsonSettings.DefaultSettings);
                var result = await _azureBusApiService.SendBatchAsync(_config["ServiceBusSettings:legendreceivedqueue"], messageJson);

                if (!result)
                {
                    Console.WriteLine("Failed to Send Onboarding Message to Service Bus. Check Data");
                    return;
                }
                _playerRegistry.TryRemove(playerId, out _);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                Console.WriteLine($"Unexpected Error Sending Onboarding Message {ex.Message} {ex.StackTrace}");
            }
        }
        private async Task<int> ProcessPlayerData(PlayerGraphQLResult queryData)
        {
            var players = new List<PlayerData>();
            if (queryData.TournamentLink == null) throw new ApplicationException("Player Query Data was null from Start.gg");

            // Guard Entrants/Nodes before enumerating
            if (queryData.TournamentLink.Entrants?.Nodes == null || queryData.TournamentLink.Entrants.Nodes.Count == 0)
                return 0;

            foreach (var node in queryData.TournamentLink.Entrants.Nodes)
            {
                var firstRecord = node.Participants.FirstOrDefault();
                if (firstRecord == null) continue;
                if (!_playersCache.TryGetValue(firstRecord.Player.Id, out int databaseId))
                {
                    if (firstRecord.User == null) continue;
                    databaseId = await CheckDuplicatePlayer(firstRecord);
                    if (databaseId == 0)
                    {
                        var newPlayerData = new PlayerData
                        {
                            Id = await GenerateNewPlayerId(),
                            PlayerName = firstRecord.Player.GamerTag,
                            PlayerLinkID = firstRecord.Player.Id,
                            LastUpdate = DateTime.UtcNow,
                            UserLink = firstRecord.User.Id
                        };
                        players.Add(newPlayerData);
                        databaseId = newPlayerData.Id;
                    }
                }
                _playerRegistry.TryAdd(databaseId, firstRecord.Player.GamerTag);
            }
            return await _intakeService.InsertNewPlayerData(players);
        }
        private async Task<int> GenerateNewPlayerId()
        {
            using (var conn = new NpgsqlConnection(_connectionString))
            {
                await conn.OpenAsync();
                while (true)
                {
                    var newId = _rand.Next(100000, 1000000);

                    var newQuery = @"SELECT id FROM players where id = @Input";
                    var queryResult = await conn.QueryFirstOrDefaultAsync<int>(newQuery, new { Input = newId });
                    if (newId != queryResult || queryResult == 0) return newId;
                }
            }
        }
        private async Task<int> CheckDuplicatePlayer(CommonParticipant participantRecord)
        {
            try
            {

                if (_playersCache.TryGetValue(participantRecord.Player.Id, out int databaseId) && databaseId != 0) return databaseId;
                using (var conn = new NpgsqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    var newQuery = @"SELECT id FROM players WHERE startgg_link = @Input";
                    databaseId = await conn.QueryFirstOrDefaultAsync<int>(newQuery, new { Input = participantRecord.Player.Id });
                    if (databaseId != 0) _playersCache.TryAdd(participantRecord.Player.Id, databaseId);

                    return databaseId;
                }
            }
            catch (NpgsqlException ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                throw new ApplicationException($"Database error occurred: {ex.StackTrace}", ex);
            }
            catch (Exception ex)
            {
                Sengoku.Observability.OperationLog.Failure(ex);
                Console.WriteLine($"Error While Processing: {ex.Message} - {ex.StackTrace}");
            }
            return 0;
        }
    }
}
