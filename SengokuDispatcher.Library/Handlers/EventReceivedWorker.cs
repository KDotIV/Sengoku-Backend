using Azure.Messaging.ServiceBus;
using Sengoku.Observability;
using SengokuDispatcher.Library.Factories;
using SengokuDispatcher.Library.Models.Messaging;
using SengokuDispatcher.Library.Services.Scheduling;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Services.Common;

namespace SengokuDispatcher.Library.Handlers;

public class EventReceivedWorker(ILogger<EventReceivedWorker> log, IConfiguration config, ServiceBusClient client,
    IServiceScopeFactory scopes, OperationLogger operations) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        MessageOperation.Listen(client, config["ServiceBusSettings:EventReceivedQueue"], log, MessageHandler, stoppingToken);

    private Task MessageHandler(ProcessMessageEventArgs args) =>
        MessageOperation.Run<EventReceivedData>(operations, log, "EventReceived.Process", args, scopes, ProcessMessage);

    private async Task<MessageOutcome> ProcessMessage(IServiceProvider services, ICommand command, CancellationToken ct)
    {
        // Broker deliveries start a new execution context. Never trust priority from the payload.
        using var priority = RequestThrottler.UsePriority(RequestPriority.Normal);
        var factory = services.GetRequiredService<IEventHandlerFactory>();
        switch (command)
        {
            case IntakeEventsByCountryCommand country when country.Validate():
                OperationLog.Data(("CountryCode", country.CountryCode));
                // A rollout can be paused between enqueue and delivery. Preserve
                // those messages for review without querying or writing anything.
                if (!EventRequestConstants.CountryEnabled(config, country.CountryCode))
                    return MessageOutcome.CountryDiscoveryDisabled;
                var countryResult = await factory.CreateIntakeHandler().IntakeCountryTournamentData(country, ct);
                if (countryResult is not [var venues, var tournaments, var events] || venues < 0 || tournaments < 0 || events < 0)
                    throw new InvalidOperationException("Incomplete country intake result.");
                log.LogInformation("Country {CountryCode} saved {Addresses} addresses, {Parents} tournaments and {Children} events.",
                    country.CountryCode, venues, tournaments, events);
                break;
            case IntakeEventsByLocationCommand location when location.Validate():
                var result = await factory.CreateIntakeHandler().IntakeTournamentData(location, ct);
                if (result is not [var addresses, var parents, var children] || addresses < 0 || parents < 0 || children < 0)
                    throw new InvalidOperationException("Incomplete location intake result.");
                log.LogInformation("Location intake saved {Addresses} addresses, {Parents} tournaments and {Children} events.",
                    addresses, parents, children);
                break;
            case LinkTournamentByEventIdCommand link when link.Validate():
                var saved = await factory.CreateIntakeHandler().IntakeTournamentIdData(link, ct);
                if (saved < 0) throw new InvalidOperationException("Incomplete parent intake result.");
                log.LogInformation("Parent intake saved {Children} events.", saved);
                break;
            case IntakeOnlineEventsCommand online when online.Validate():
                var onlineResult = await factory.CreateIntakeHandler().IntakeOnlineTournamentData(online, ct);
                if (onlineResult is not [var onlineParents, var onlineChildren] || onlineParents < 0 || onlineChildren < 0)
                    throw new InvalidOperationException("Incomplete online intake result.");
                log.LogInformation("Online intake saved {Parents} tournaments and {Children} events.", onlineParents, onlineChildren);
                break;
            default:
                return MessageOutcome.InvalidCommand;
        }
        return MessageOutcome.Completed;
    }
}
