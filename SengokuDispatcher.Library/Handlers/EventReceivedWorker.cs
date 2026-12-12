using SengokuDispatcher.Library.Models.Messaging;
using Azure.Messaging.ServiceBus;
using Newtonsoft.Json;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Services.Common;
using SengokuDispatcher.Library.Factories;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Handlers
{
    public class EventReceivedWorker : BackgroundService
    {
        private readonly ILogger<EventReceivedWorker> _log;
        private readonly IEventHandlerFactory _eventFactory;
        private readonly IConfiguration _configuration;
        private readonly OperationLogger _operations;

        private ServiceBusClient _client;
        private ServiceBusProcessor? _processor;

        public EventReceivedWorker(ILogger<EventReceivedWorker> logger, IConfiguration config, ServiceBusClient client, IEventHandlerFactory eventFactory, OperationLogger operations)
        {
            _log = logger;
            _operations = operations;
            _configuration = config;
            _client = client;
            _eventFactory = eventFactory;
        }
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _processor = _client.CreateProcessor(_configuration["ServiceBusSettings:EventReceivedQueue"], new ServiceBusProcessorOptions { AutoCompleteMessages = false, MaxConcurrentCalls = 1, PrefetchCount = 2, });
            _processor.ProcessMessageAsync += MessageHandler;
            _processor.ProcessErrorAsync += Errorhandler;

            await _processor.StartProcessingAsync(stoppingToken);

            //await GroomEventData();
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

        private async Task GroomEventData()
        {
            var _integrityHandler = _eventFactory.CreateIntegrityHandler();
            var _intakeHandler = _eventFactory.CreateIntakeHandler();

            var eventsToUpdate = await _integrityHandler.BeginEventIntegrity();
            Console.WriteLine($"Events to Update: {eventsToUpdate.Count}");
            foreach (var currentEventLink in eventsToUpdate)
            {
                try
                {
                    Console.WriteLine($"Attempting to Update EventId: {currentEventLink}");

                    UpdateEventCommand? updatedEventCommand = await _integrityHandler.CreateUpdateCommand(currentEventLink);
                    if (updatedEventCommand == null) { continue; }

                    var updatedEvent = await _intakeHandler.UpdateEventData(updatedEventCommand);
                    if (updatedEvent) { Console.WriteLine($"Successfully Updated: {updatedEventCommand.EventId}"); }
                    else { Console.WriteLine("Failed to update Event"); }
                }
                catch (Exception ex)
                {
                    OperationLog.Failure(ex);
                    Console.WriteLine($"Error while Processing EventData Integrity {ex.Message} - {ex.StackTrace}");
                }
            }

            var linksToProcess = await _integrityHandler.BeginIntegrityTournamentLinks();
            if (linksToProcess.Count == 0) { Console.WriteLine("No Links to Process"); return; }
            Console.WriteLine($"Links to Process: {linksToProcess.Count}");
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
        private Task MessageHandler(ProcessMessageEventArgs args) => MessageOperation.Run(_operations, "EventReceived.Process", args, () => ProcessMessage(args));
        private async Task ProcessMessage(ProcessMessageEventArgs args)
        {
            _log.LogWarning("Received Message...");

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
                    case CommandRegistry.UpdateEvent:
                        await UpdateEvent(currentMessage);
                        break;
                    case CommandRegistry.IntakeEventsByLocation:
                        if (currentMessage.Command is not IntakeEventsByLocationCommand location || !location.Validate())
                            throw new InvalidOperationException("Invalid location intake command.");
                        var locationResult = await _eventFactory.CreateIntakeHandler().IntakeTournamentData(location, args.CancellationToken);
                        if (locationResult is not [var addresses, var parents, var children])
                            throw new InvalidOperationException("Incomplete location intake result.");
                        _log.LogInformation("Location intake saved {Addresses} addresses, {Parents} tournaments and {Children} events.",
                            addresses, parents, children);
                        break;
                    case CommandRegistry.LinkTournamentByEvent:
                        int tournamentResult = await IntakeEventByTournamentId(currentMessage);
                        if (tournamentResult == 0) { Console.WriteLine($"Failed to Intake Tournament"); }
                        Console.WriteLine($"Successfully Added Tournament Data");
                        break;
                    case CommandRegistry.IntakeOnlineEvents:
                        if (currentMessage.Command is not IntakeOnlineEventsCommand online || !online.Validate())
                            throw new InvalidOperationException("Invalid online intake command.");
                        var onlineResult = await _eventFactory.CreateIntakeHandler().IntakeOnlineTournamentData(online, args.CancellationToken);
                        if (onlineResult is not [var onlineParents, var onlineChildren])
                            throw new InvalidOperationException("Incomplete online intake result.");
                        _log.LogInformation("Online intake saved {Parents} tournaments and {Children} events.", onlineParents, onlineChildren);
                        break;
                    default:
                        throw new NotSupportedException("Unsupported event command.");
                }
                await args.CompleteMessageAsync(args.Message, args.CancellationToken);
                OperationLog.Event("Message.Settled", ("Settlement", "Completed"));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                OperationLog.Failure(ex);
                _log.LogError("Command processing failed for message {MessageId} ({ErrorType})", args.Message.MessageId, ex.GetType().Name);
                await args.DeadLetterMessageAsync(args.Message, ex.Message, ex.StackTrace?.ToString());
                throw;
            }
            finally
            {
                cts.Cancel();
                await lockRenewalTask;
                cts.Dispose();
            }
        }

        private async Task<int> IntakeEventByTournamentId(EventReceivedData currentMessage)
        {
            if (currentMessage == null) { return 0; }
            if (currentMessage.Command is LinkTournamentByEventIdCommand intakeCommand)
            {
                var currentIntakeHandler = _eventFactory.CreateIntakeHandler();
                return await currentIntakeHandler.IntakeTournamentIdData(intakeCommand);
            }
            return 0;
        }
        private async Task UpdateEvent(EventReceivedData? currentMessage)
        {
            if (currentMessage?.Command == null)
            {
                throw new ArgumentException("An event command is required.");
            }
            if (currentMessage.Command is UpdateEventCommand updateCommand)
            {
                var currentUpdateHandler = _eventFactory.CreateIntakeHandler();
                var result = await currentUpdateHandler.UpdateEventData(updateCommand);
                if (!result) new ApplicationException($"Failed to update Event Data");
            }
            else { throw new InvalidOperationException("Command is not of expected type UpdateEventCommand"); }
            _log.LogInformation("Successfully Updated Event");
        }
        private async Task<EventReceivedData?> ParseMessage(ServiceBusReceivedMessage message)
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
                return JsonConvert.DeserializeObject<EventReceivedData>(data, settings);
            }
            catch (JsonException ex)
            {
                OperationLog.Failure(ex);
                _log.LogError(ex.Message);
            }
            return null;
        }
    }
}
