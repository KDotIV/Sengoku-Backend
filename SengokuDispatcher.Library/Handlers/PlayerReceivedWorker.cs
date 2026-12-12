using SengokuDispatcher.Library.Models.Messaging;
using Azure.Messaging.ServiceBus;
using Newtonsoft.Json;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using SengokuDispatcher.Library.Factories;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Handlers
{
    public class PlayerReceivedWorker : BackgroundService
    {
        private readonly ILogger<PlayerReceivedWorker> _log;
        private readonly IPlayerHandlerFactory _playerFactory;
        private readonly IConfiguration _configuration;
        private readonly OperationLogger _operations;
        private readonly PlayerIntakeOutbox _outbox;

        private ServiceBusClient _client;
        private ServiceBusProcessor _processor;

        public PlayerReceivedWorker(ILogger<PlayerReceivedWorker> logger, IConfiguration config, ServiceBusClient serviceBus,
            IPlayerHandlerFactory playerFactory, OperationLogger operations, PlayerIntakeOutbox outbox)
        {
            _log = logger;
            _operations = operations;
            _outbox = outbox;
            _playerFactory = playerFactory;
            _configuration = config;
            _client = serviceBus;
            _processor = _client.CreateProcessor(_configuration["ServiceBusSettings:PlayerReceivedQueue"], new ServiceBusProcessorOptions { AutoCompleteMessages = false, MaxConcurrentCalls = 1, PrefetchCount = 2, });
            _processor.ProcessMessageAsync += MessageHandler;
            _processor.ProcessErrorAsync += Errorhandler;
        }
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await _processor.StartProcessingAsync(stoppingToken);

            if (_log.IsEnabled(LogLevel.Information))
            {
                _log.LogInformation("Worker running at: {time}", DateTimeOffset.Now);
            }
            //await GroomLegendData();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            finally
            {
                await _processor.StopProcessingAsync(CancellationToken.None);
                await _processor.DisposeAsync();
            }
        }

        private Task Errorhandler(ProcessErrorEventArgs args)
        {
            _log.LogError($"Error Processing Message: {args.ErrorSource}: {args.FullyQualifiedNamespace} {args.EntityPath} {args.Exception}");
            return Task.CompletedTask;
        }
        private async Task RenewMessageLockUntilComplete(ProcessMessageEventArgs args, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken); // Renew lock every 30 seconds
                    await args.RenewMessageLockAsync(args.Message, cancellationToken);
                    Console.WriteLine("Message Lock was renewed");
                }
                catch (TaskCanceledException)
                {
                    // Task was cancelled, no action needed
                }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    _log.LogError($"Error renewing message lock: {ex.Message}", ex);
                }
            }
        }
        private Task MessageHandler(ProcessMessageEventArgs args) => MessageOperation.Run(_operations, "PlayerReceived.Process", args, () => ProcessMessage(args));
        private async Task ProcessMessage(ProcessMessageEventArgs args)
        {
            _log.LogWarning("Received Message...");

            // Existing Admin and bracket-bootstrap messages have no catalog receipt.
            if (args.Message.MessageId?.StartsWith(PlayerIntakeOutbox.MessagePrefix, StringComparison.Ordinal) == true)
            {
                await ProcessCatalogIntake(args);
                return;
            }

            var currentMessage = await ParseMessage(args.Message);
            if (currentMessage?.Command == null)
            {
                OperationLog.Current?.Reject("InvalidCommand");
                await args.DeadLetterMessageAsync(args.Message, "InvalidCommand", cancellationToken: args.CancellationToken);
                return;
            }
            CancellationTokenSource cts = new CancellationTokenSource();
            var lockRenewalTask = RenewMessageLockUntilComplete(args, cts.Token);

            try
            {
                switch (currentMessage.Command.Topic)
                {
                    case CommandRegistry.ResumeBracketProcessing:
                        if (currentMessage.Command is not ResumeBracketProcessingCommand resume || !resume.Validate())
                            throw new ArgumentException("Invalid resume command.");
                        await _playerFactory.CreateIntakeHandler().ResumeBracketProcessing(resume.OperationId);
                        break;
                    case CommandRegistry.UpdatePlayer:
                        break;
                    case CommandRegistry.OnboardPlayerData:
                        int onboardResult = await OnboardNewPlayer(currentMessage);
                        Console.WriteLine($"{onboardResult}");
                        break;
                    case CommandRegistry.IntakePlayersByTournament:
                        int result = await IntakeNewPlayers(currentMessage);
                        Console.WriteLine($"{result}");
                        break;
                    case CommandRegistry.QueryPlayerStandingsCommand:
                        List<PlayerStandingResult> playerResults = await QueryPlayerStandings(currentMessage);
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported player command: {currentMessage.Command.Topic}");
                }
                await args.CompleteMessageAsync(args.Message);
                OperationLog.Event("Message.Settled", ("Settlement", "Completed"));
                cts.Cancel();
            }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                _log.LogError("Command processing failed for message {MessageId} ({ErrorType})", args.Message.MessageId, ex.GetType().Name);
                if (currentMessage.Command.Topic == CommandRegistry.ResumeBracketProcessing &&
                    ex is not ArgumentException && ex is not NotSupportedException)
                    await args.AbandonMessageAsync(args.Message);
                else
                    await args.DeadLetterMessageAsync(args.Message, ex.Message, ex.StackTrace?.ToString());
                cts.Cancel();
                throw;
            }
            finally
            {
                cts.Cancel();
                await lockRenewalTask;
                cts.Dispose();
            }
        }

        private async Task ProcessCatalogIntake(ProcessMessageEventArgs args)
        {
            var ct = args.CancellationToken;
            ct.ThrowIfCancellationRequested();
            var key = args.Message.MessageId[PlayerIntakeOutbox.MessagePrefix.Length..];
            PlayerReceivedData? message;
            try { message = await ParseMessage(args.Message); }
            catch (Exception ex) when (ex is NotSupportedException or NotImplementedException or OverflowException)
            {
                // CommandSerializer rejects unsupported and unimplemented topics before returning a command.
                OperationLog.Failure(ex);
                message = null;
            }
            if (key.Length != 32 || !Guid.TryParseExact(key, "N", out var id) || id == Guid.Empty ||
                message?.Command is not IntakePlayersByTournamentCommand { Topic: CommandRegistry.IntakePlayersByTournament } intake ||
                !intake.Validate())
            {
                await RejectCatalogIntake(args, "InvalidPlayerIntake");
                return;
            }

            OperationLog.Identity(("WorkflowId", id), ("TournamentLink", intake.TournamentLink));
            var token = Guid.NewGuid();
            var claim = await _outbox.TryStart(id, intake.TournamentLink, token, ct);
            OperationLog.Event("PlayerIntake.Claim", ("Outcome", claim.ToString()));
            switch (claim)
            {
                case PlayerIntakeClaim.Acquired:
                    if (!await RunCatalogIntake(args, id, token, intake.TournamentLink)) return;
                    break;
                case PlayerIntakeClaim.Completed:
                case PlayerIntakeClaim.Busy:
                    // Another delivery owns the work. Expired processing leases are held for review.
                    break;
                default:
                    await RejectCatalogIntake(args, "InvalidPlayerIntake");
                    return;
            }

            // The receipt is already durable. A lost acknowledgement must never trigger a second settlement.
            ct.ThrowIfCancellationRequested();
            await args.CompleteMessageAsync(args.Message, ct);
            OperationLog.Event("Message.Settled", ("Settlement", "Completed"));
        }

        private async Task<bool> RunCatalogIntake(ProcessMessageEventArgs args, Guid id, Guid token, int tournamentLink)
        {
            var ct = args.CancellationToken;
            using var renewal = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var messageLock = RenewMessageLockUntilComplete(args, renewal.Token);
            var receiptLease = RenewReceiptLease(id, token, renewal.Token);
            var failed = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                await _playerFactory.CreateIntakeHandler().IntakePlayerData(tournamentLink);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = true;
                OperationLog.Failure(ex);
                _log.LogError("Player intake {JobId} failed ({ErrorType})", id, ex.GetType().Name);
            }
            finally
            {
                await renewal.CancelAsync();
                await Task.WhenAll(messageLock, receiptLease);
            }

            ct.ThrowIfCancellationRequested();
            var recorded = failed
                ? await _outbox.Block(id, token, ct)
                : await _outbox.Complete(id, token, ct);
            if (!recorded) throw new InvalidOperationException("Player intake receipt lease was lost.");
            if (failed) await RejectCatalogIntake(args, "PlayerIntakeFailed");
            return !failed;
        }

        private async Task RenewReceiptLease(Guid id, Guid token, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                    if (!await _outbox.Renew(id, token, ct))
                        throw new InvalidOperationException("Player intake receipt lease was lost.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private static async Task RejectCatalogIntake(ProcessMessageEventArgs args, string reason)
        {
            OperationLog.Current?.Reject(reason);
            await args.DeadLetterMessageAsync(args.Message, reason, cancellationToken: args.CancellationToken);
            OperationLog.Event("Message.Settled", ("Settlement", "DeadLettered"));
        }

        private async Task<List<PlayerStandingResult>> QueryPlayerStandings(PlayerReceivedData currentMessage)
        {
            List<PlayerStandingResult> result = new List<PlayerStandingResult>();
            if (currentMessage == null) { return result; }
            var currentQuery = _playerFactory.CreateQueryHandler();
            if (currentMessage.Command is GetPlayerStandingsCommand command)
            {
                result = await currentQuery.GetPlayerStandingResults(command);
            }
            return result;
        }

        private async Task<int> OnboardNewPlayer(PlayerReceivedData currentMessage)
        {
            if (currentMessage == null) { return 0; }
            var currentIntake = _playerFactory.CreateIntakeHandler();
            if (currentMessage.Command is OnboardPlayerDataCommand command)
            {
                return await currentIntake.OnboardPreviousTournamentData(command);
            }
            return 0;
        }
        private async Task<int> IntakeNewPlayers(PlayerReceivedData currentMessage)
        {
            if (currentMessage == null) { return 0; }

            var currentIntake = _playerFactory.CreateIntakeHandler();
            if (currentMessage.Command is IntakePlayersByTournamentCommand intakeCommand)
            {
                var successfulPlayers = await currentIntake.IntakePlayerData(intakeCommand.TournamentLink);

                return successfulPlayers;
            }
            return 0;
        }

        private async Task<PlayerReceivedData?> ParseMessage(ServiceBusReceivedMessage message)
        {
            using Stream bodyStream = message.Body.ToStream();
            using var reader = new StreamReader(bodyStream);

            var data = await reader.ReadToEndAsync();

            try
            {

                var settings = new JsonSerializerSettings
                {
                    Converters = new List<JsonConverter> { new CommandSerializer() }
                };
                return JsonConvert.DeserializeObject<PlayerReceivedData>(data, settings);
            }
            catch (JsonException ex)
            {
                OperationLog.Failure(ex);
                _log.LogError("Invalid player command ({ErrorType})", ex.GetType().Name);
            }
            return null;
        }
    }
}
