using Azure.Messaging.ServiceBus;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Models.Messaging;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;

namespace SengokuDispatcher.Library.Handlers;

public enum PlayerIntakeClaim { Acquired, Completed, Busy, Invalid }

// The message ID is also the receipt key. Legacy player commands keep their existing wire format.
public sealed class PlayerIntakeOutbox(string connectionString)
{
    public const string MessagePrefix = "player-intake:";

    public async Task<PlayerIntakeClaim> TryStart(Guid id, int tournamentLink, Guid token, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connectionString);
        var result = await db.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT public.player_intake_start(@id,@tournamentLink,@token)",
            new { id, tournamentLink, token }, cancellationToken: ct));
        return Enum.Parse<PlayerIntakeClaim>(result);
    }

    public Task<bool> Complete(Guid id, Guid token, CancellationToken ct) =>
        Execute("SELECT public.player_intake_complete(@id,@token)", new { id, token }, ct);

    public Task<bool> Renew(Guid id, Guid token, CancellationToken ct) => Execute("""
        UPDATE public.player_intake_outbox SET processing_until=now()+interval '5 minutes'
        WHERE id=@id AND processing_token=@token AND processing_until>now() RETURNING true
        """, new { id, token }, ct);

    public Task<bool> Block(Guid id, Guid token, CancellationToken ct) =>
        Block(id, token, MessageOutcome.PlayerIntakeFailed, ct);

    internal Task<bool> Block(Guid id, Guid token, MessageOutcome result, CancellationToken ct) => Execute("""
        UPDATE public.player_intake_outbox SET processing_until=NULL,processing_token=NULL,
            blocked_at=now(),last_error=@reason
        WHERE id=@id AND processing_token=@token AND processing_until>now() RETURNING true
        """, new { id, token, reason = result == MessageOutcome.TeamEntrantUnsupported
            ? nameof(MessageOutcome.TeamEntrantUnsupported) : "ProcessingFailed" }, ct);

    public async Task<bool> PublishNext(ServiceBusSender sender, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        Job? job;
        await using (var db = new NpgsqlConnection(connectionString))
        {
            job = await db.QuerySingleOrDefaultAsync<Job>(new CommandDefinition("""
                SELECT id,tournament_link AS TournamentLink,traceparent,attempts
                FROM public.player_intake_claim(@token)
                """, new { token }, cancellationToken: ct));
        }
        if (job is null) return false;

        var data = new PlayerReceivedData
        {
            Command = new IntakePlayersByTournamentCommand
            {
                Topic = CommandRegistry.IntakePlayersByTournament,
                TournamentLink = job.TournamentLink
            },
            MessagePriority = MessagePriority.SystemIntake
        };
        var message = new ServiceBusMessage(JsonConvert.SerializeObject(data, JsonSettings.DefaultSettings))
        {
            MessageId = MessagePrefix + job.Id.ToString("N"),
            ContentType = "application/json"
        };
        if (job.Traceparent is not null) message.ApplicationProperties["traceparent"] = job.Traceparent;
        OperationLog.Event("PlayerIntake.Publish", ("MessageId", message.MessageId),
            ("TournamentLink", job.TournamentLink), ("Attempt", job.Attempts));

        // Never hold a connection across the broker call. If the process exits after send
        // but before acknowledgement, the next lease publishes the same receipt key.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await sender.SendMessagesAsync(new[] { message }, deadline.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is ServiceBusException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            var retry = ex is ServiceBusException { IsTransient: true } or TimeoutException or OperationCanceledException;
            await Execute("""
                UPDATE public.player_intake_outbox SET publish_token=NULL,
                    blocked_at=CASE WHEN NOT @retry OR attempts>=8 THEN now() END,
                    last_error=CASE WHEN NOT @retry THEN 'PublishRejected' WHEN attempts>=8 THEN 'PublishExhausted' ELSE 'PublishTransient' END,
                    available_at=now()+make_interval(secs => least(300,5*power(2,attempts-1)))
                WHERE id=@id AND publish_token=@token AND available_at>now() RETURNING true
                """, new { job.Id, token, retry }, ct);
            throw;
        }

        // A fast consumer may already have recorded its receipt. A stale publisher
        // must never overwrite that receipt or a replacement publisher's lease.
        await Execute("""
            UPDATE public.player_intake_outbox SET sent_at=now(),publish_token=NULL,last_error=NULL
            WHERE id=@id AND publish_token=@token AND available_at>now() RETURNING true
            """, new { job.Id, token }, ct);
        return true;
    }

    private async Task<bool> Execute(string sql, object args, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connectionString);
        return await db.QuerySingleOrDefaultAsync<bool>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    private sealed class Job
    {
        public Guid Id { get; init; }
        public int TournamentLink { get; init; }
        public string? Traceparent { get; init; }
        public int Attempts { get; init; }
    }
}

public sealed class PlayerIntakeOutboxWorker(PlayerIntakeOutbox outbox, ServiceBusClient bus,
    IConfiguration config, WorkerActivity activity, OperationLogger operations,
    ILogger<PlayerIntakeOutboxWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sender = bus.CreateSender(config["ServiceBusSettings:PlayerReceivedQueue"]);
        while (!stoppingToken.IsCancellationRequested)
        {
            using var operation = operations.Begin("PlayerIntakeOutbox.Cycle");
            try
            {
                for (var count = 0; count < 25; count++)
                {
                    var published = await outbox.PublishNext(sender, stoppingToken);
                    activity.Success("player-intake");
                    if (!published) break;
                }
                operation.Complete();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                operation.Cancel();
                break;
            }
            catch (Exception ex)
            {
                activity.Failure("player-intake");
                operation.Fail(ex);
                log.LogError("Player publication failed ({ErrorType}). Durable work is retained.", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
