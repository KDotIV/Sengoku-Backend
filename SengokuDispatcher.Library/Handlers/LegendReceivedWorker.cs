using Azure.Messaging.ServiceBus;
using Sengoku.Observability;
using SengokuDispatcher.Library.Factories;
using SengokuDispatcher.Library.Models.Messaging;
using SengokuDispatcher.Library.Services.Players;
using SengokuDispatcher.Library.Workflows.Legends;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Models.Legends;
using SengokuProvider.Library.Services.Common;

namespace SengokuDispatcher.Library.Handlers;

public class LegendReceivedWorker(ILogger<LegendReceivedWorker> log, IConfiguration config, ServiceBusClient client,
    IServiceScopeFactory scopes, OperationLogger operations) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        MessageOperation.Listen(client, config["ServiceBusSettings:LegendReceivedQueue"], log, MessageHandler, stoppingToken);

    private Task MessageHandler(ProcessMessageEventArgs args) =>
        MessageOperation.Run<OnboardReceivedData>(operations, log, "LegendReceived.Process", args, scopes, ProcessMessage);

    private async Task<MessageOutcome> ProcessMessage(IServiceProvider services, ICommand command, CancellationToken ct)
    {
        using var priority = RequestThrottler.UsePriority(command is OnboardTournamentToLeagueCommand
            ? RequestPriority.Normal : RequestPriority.Background);
        switch (command)
        {
            case OnboardTournamentToLeagueCommand tournament when tournament.TournamentIds is { Length: > 0 }
                && tournament.TournamentIds.All(id => id > 0) && tournament.Validate():
                var intake = services.GetRequiredService<ILegendHandlerFactory>().CreateIntakeHandler();
                var result = await intake.AddTournamentToLeague(tournament.TournamentIds, tournament.LeagueId);
                // Existing associations are valid no-ops. Any reported failure rejects the batch.
                return result is { Failures.Count: 0 } ? MessageOutcome.Completed : MessageOutcome.IntakeFailed;
            case OnboardLegendsByPlayerLinkCommand links when links.Validate() && links.OperationId != Guid.Empty:
                return await OnboardPlayerLinks(services, links, ct);
            default:
                return MessageOutcome.InvalidCommand;
        }
    }

    private async Task<MessageOutcome> OnboardPlayerLinks(IServiceProvider services, OnboardLegendsByPlayerLinkCommand command,
        CancellationToken ct)
    {
        var checkpoints = services.GetRequiredService<IBracketCheckpointStore>();
        if (command.OperationId is Guid operationId)
        {
            var checkpoint = await checkpoints.GetAsync(operationId);
            if (checkpoint == null || checkpoint.Result.Status != "Pending" || checkpoint.ExpiresAt <= DateTime.UtcNow)
                return MessageOutcome.Completed;
        }
        ct.ThrowIfCancellationRequested();
        var legends = await services.GetRequiredService<ILegendsOperations>().GenerateNewLegendsByPlayerLinks(command.PlayerLinkIds);
        ct.ThrowIfCancellationRequested();
        if (legends.Count > 0)
        {
            var intake = services.GetRequiredService<ILegendHandlerFactory>().CreateIntakeHandler();
            if (await intake.InsertNewLegendData(legends) != legends.Count) return MessageOutcome.IntakeFailed;
        }

        // A duplicate or a still-missing player must wake the waiting operation.
        // The checkpoint owns the bounded follow-up when no player record exists yet.
        if (command.OperationId is Guid resumeId)
        {
            ct.ThrowIfCancellationRequested();
            await checkpoints.EnqueueResumeAsync(resumeId, config["ServiceBusSettings:PlayerReceivedQueue"]!);
        }
        else if (!command.PlayerLinkIds.ToHashSet().SetEquals(legends.Select(legend => legend.PlayerLinkId)))
            return MessageOutcome.IntakeFailed;
        return MessageOutcome.Completed;
    }
}
