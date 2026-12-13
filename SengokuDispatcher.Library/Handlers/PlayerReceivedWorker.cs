using Azure.Messaging.ServiceBus;
using Sengoku.Observability;
using SengokuDispatcher.Library.Factories;
using SengokuDispatcher.Library.Models.Messaging;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;

namespace SengokuDispatcher.Library.Handlers;

public class PlayerReceivedWorker(ILogger<PlayerReceivedWorker> log, IConfiguration config, ServiceBusClient client,
    IServiceScopeFactory scopes, OperationLogger operations) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        MessageOperation.Listen(client, config["ServiceBusSettings:PlayerReceivedQueue"], log, MessageHandler, stoppingToken);

    private async Task MessageHandler(ProcessMessageEventArgs args)
    {
        using var priority = RequestThrottler.UsePriority(RequestPriority.Background);
        // Existing Admin and bracket-bootstrap messages have no catalog receipt.
        var id = args.Message.MessageId;
        if (id?.StartsWith(PlayerIntakeOutbox.MessagePrefix, StringComparison.Ordinal) == true)
        {
            await MessageOperation.Run<PlayerReceivedData>(operations, log, "PlayerReceived.Process", args, scopes,
                (services, command, ct) => ProcessCatalogIntake(services, id, command, ct), hasReceipt: true);
            return;
        }

        await MessageOperation.Run<PlayerReceivedData>(operations, log, "PlayerReceived.Process", args, scopes, ProcessMessage);
    }

    private static async Task<MessageOutcome> ProcessMessage(IServiceProvider services, ICommand command, CancellationToken ct)
    {
        var factory = services.GetRequiredService<IPlayerHandlerFactory>();
        switch (command)
        {
            case ResumeBracketProcessingCommand resume when resume.Validate():
                var result = await factory.CreateIntakeHandler().ResumeBracketProcessing(resume.OperationId);
                // A missing checkpoint is a late duplicate after retention cleanup.
                if (result is { Status: "Failed" } or { Failures.Count: > 0 })
                    return MessageOutcome.IntakeFailed;
                break;
            case OnboardPlayerDataCommand onboard when onboard.Validate():
                if (await factory.CreateIntakeHandler().OnboardPreviousTournamentData(onboard, 100, ct) < 0)
                    return MessageOutcome.IntakeFailed;
                break;
            case IntakePlayersByTournamentCommand intake when intake.Validate():
                if (await factory.CreateIntakeHandler().IntakePlayerData(intake.TournamentLink, ct) < 0)
                    return MessageOutcome.IntakeFailed;
                break;
            default:
                return MessageOutcome.InvalidCommand;
        }
        return MessageOutcome.Completed;
    }

    private async Task<MessageOutcome> ProcessCatalogIntake(IServiceProvider services, string messageId, ICommand command, CancellationToken ct)
    {
        var key = messageId[PlayerIntakeOutbox.MessagePrefix.Length..];
        if (key.Length != 32 || !Guid.TryParseExact(key, "N", out var id) || id == Guid.Empty ||
            command is not IntakePlayersByTournamentCommand { Topic: CommandRegistry.IntakePlayersByTournament } intake ||
            !intake.Validate())
            return MessageOutcome.InvalidPlayerIntake;

        OperationLog.Identity(("WorkflowId", id), ("TournamentLink", intake.TournamentLink));
        var token = Guid.NewGuid();
        var outbox = services.GetRequiredService<PlayerIntakeOutbox>();
        var claim = await outbox.TryStart(id, intake.TournamentLink, token, ct);
        OperationLog.Event("PlayerIntake.Claim", ("Outcome", claim.ToString()));
        switch (claim)
        {
            case PlayerIntakeClaim.Acquired:
                return await RunCatalogIntake(services, outbox, id, token, intake.TournamentLink, ct);
            case PlayerIntakeClaim.Completed:
            case PlayerIntakeClaim.Busy:
                // Another delivery owns this work. Expired processing leases are held for review.
                return MessageOutcome.Completed;
            default:
                return MessageOutcome.InvalidPlayerIntake;
        }
    }

    private async Task<MessageOutcome> RunCatalogIntake(IServiceProvider services, PlayerIntakeOutbox outbox, Guid id,
        Guid token, int tournamentLink, CancellationToken ct)
    {
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiptLease = RenewReceiptLease(outbox, id, token, renewal);
        var result = MessageOutcome.Completed;
        try
        {
            renewal.Token.ThrowIfCancellationRequested();
            var handler = services.GetRequiredService<IPlayerHandlerFactory>().CreateIntakeHandler();
            if (await handler.IntakePlayerData(tournamentLink, renewal.Token) < 0)
                result = MessageOutcome.PlayerIntakeFailed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = ex is UnsupportedTeamIntakeException ? MessageOutcome.TeamEntrantUnsupported : MessageOutcome.PlayerIntakeFailed;
            OperationLog.Failure(ex);
            log.LogError("Player intake {JobId} failed ({ErrorType})", id, ex.GetType().Name);
        }
        finally
        {
            await renewal.CancelAsync();
            await receiptLease;
        }

        // Even a transient error can follow partial effects. Only a reviewed recovery
        // may release blocked work. Never settle before confirming receipt ownership.
        ct.ThrowIfCancellationRequested();
        var recorded = result == MessageOutcome.Completed
            ? await outbox.Complete(id, token, ct)
            : await outbox.Block(id, token, result, ct);
        if (!recorded) throw new InvalidOperationException("Player intake receipt lease was lost.");
        return result;
    }

    private static async Task RenewReceiptLease(PlayerIntakeOutbox outbox, Guid id, Guid token, CancellationTokenSource renewal)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(renewal.Token))
                if (!await outbox.Renew(id, token, renewal.Token))
                    throw new InvalidOperationException("Player intake receipt lease was lost.");
        }
        catch (OperationCanceledException) when (renewal.IsCancellationRequested) { }
        catch
        {
            await renewal.CancelAsync();
            throw;
        }
    }
}
