using Dapper;
using Newtonsoft.Json;
using Npgsql;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;
using SengokuDispatcher.Library.Models.Messaging;
using Sengoku.Observability;
using SengokuProvider.Library.Services.Common;

namespace SengokuDispatcher.Library.Services.Players;

// The application owns one pooled data source; each operation returns its connection before HTTP work.
public sealed class BracketRunnerStore(NpgsqlDataSource source) : IBracketRunnerStore
{
    private async Task<T?> ReadJson<T>(string sql, object args, CancellationToken ct)
    {
        await using var db = await source.OpenMeasuredConnectionAsync(PostgresCheckout.BracketRunner, ct);
        var json = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(sql, args, cancellationToken: ct));
        return json == null ? default : JsonConvert.DeserializeObject<T>(json);
    }
    private async Task<bool> Write(string sql, object args, CancellationToken ct)
    {
        await using var db = await source.OpenMeasuredConnectionAsync(PostgresCheckout.BracketRunner, ct);
        return await db.ExecuteScalarAsync<bool>(new CommandDefinition(sql, args, cancellationToken: ct));
    }
    public async Task<BracketRefreshClaim> Request(BracketSnapshotRequest request, int cooldown, int leaseSeconds, CancellationToken ct) =>
        await ReadJson<BracketRefreshClaim>("SELECT bracket_runner_request(@id,@EventSlug,@StartggPlayerId,@ForceRefresh,@cooldown,@token,@leaseSeconds)::text",
            new { id = Guid.NewGuid(), request.EventSlug, request.StartggPlayerId, request.ForceRefresh, cooldown, token = Guid.NewGuid(), leaseSeconds }, ct)
        ?? throw new InvalidOperationException("Snapshot request was not persisted.");
    public Task<BracketRefreshLease?> ClaimDue(int leaseSeconds, CancellationToken ct) => ReadJson<BracketRefreshLease>(
        "SELECT bracket_runner_claim(@token,@leaseSeconds)::text", new { token = Guid.NewGuid(), leaseSeconds }, ct);
    public Task<BracketWatchResult?> Read(Guid id, int cooldown, CancellationToken ct) => ReadJson<BracketWatchResult>(
        "SELECT bracket_runner_read(@id,@cooldown)::text", new { id, cooldown }, ct);
    public Task<bool> Complete(BracketRefreshLease lease, BracketSnapshot snapshot, int delaySeconds, bool terminal, CancellationToken ct) => Write(
        "SELECT bracket_runner_complete(@WatchId,@Token,CAST(@payload AS jsonb),@delaySeconds,@terminal)",
        new { lease.WatchId, lease.Token, payload = JsonConvert.SerializeObject(snapshot), delaySeconds, terminal }, ct);
    public async Task Fail(BracketRefreshLease lease, string message, int delaySeconds, bool terminal, CancellationToken ct) =>
        _ = await Write("SELECT bracket_runner_fail(@WatchId,@Token,@message,@delaySeconds,@terminal)",
            new { lease.WatchId, lease.Token, message, delaySeconds, terminal }, ct);
    public async Task<BracketCardClaim> ClaimCard(int playerId, Guid token, int leaseSeconds, CancellationToken ct) =>
        await ReadJson<BracketCardClaim>("SELECT bracket_runner_card_claim(@playerId,@token,@leaseSeconds)::text", new { playerId, token, leaseSeconds }, ct)
        ?? throw new InvalidOperationException("Player history cache is unavailable.");
    public Task<bool> CompleteCard(int playerId, Guid token, BracketPlayerCard card, int ttlSeconds, CancellationToken ct) => Write(
        "SELECT bracket_runner_card_complete(@playerId,@token,CAST(@payload AS jsonb),@ttlSeconds)",
        new { playerId, token, payload = JsonConvert.SerializeObject(card), ttlSeconds }, ct);
    public async Task ReleaseCard(int playerId, Guid token, CancellationToken ct)
    {
        await using var db = await source.OpenMeasuredConnectionAsync(PostgresCheckout.BracketRunner, ct);
        await db.ExecuteAsync(new CommandDefinition("UPDATE bracket_runner_player_cards SET lease_token=NULL,lease_until=NULL WHERE player_id=@playerId AND lease_token=@token",
            new { playerId, token }, cancellationToken: ct));
    }
}

public sealed class BracketCheckpointStore(string connectionString) : IBracketCheckpointStore
{
    public async Task<BracketProcessingCheckpoint?> FindAsync(string requestKey)
    {
        await using var connection=new NpgsqlConnection(connectionString);
        var payload=await connection.QuerySingleOrDefaultAsync<string>(
            "SELECT payload::text FROM bracket_processing_checkpoints WHERE request_key=@requestKey",new {requestKey});
        return payload==null ? null : JsonConvert.DeserializeObject<BracketProcessingCheckpoint>(payload);
    }
    public async Task<BracketProcessingCheckpoint?> GetAsync(Guid operationId)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            var payload = await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT payload::text FROM bracket_processing_checkpoints WHERE operation_id = @operationId", new { operationId });
            return payload == null ? null : JsonConvert.DeserializeObject<BracketProcessingCheckpoint>(payload);
        }
        catch (NpgsqlException ex)
        {
            OperationLog.Failure(ex);
            var errorMessage = $"Database error while reading bracket checkpoint {operationId} (SQLSTATE {ex.SqlState}): {ex.Message}";
            Console.Error.WriteLine($"{errorMessage}{Environment.NewLine}{ex}");
            throw new ApplicationException(errorMessage, ex);
        }
        catch (Exception ex)
        {
            OperationLog.Failure(ex);
            Console.Error.WriteLine($"Error while reading bracket checkpoint {operationId}: {ex}");
            throw;
        }
    }

    public async Task<BracketProcessingCheckpoint> ExecuteAsync(string requestKey,
        Func<BracketProcessingCheckpoint?, NpgsqlConnection, NpgsqlTransaction, Task<BracketProcessingCheckpoint>> action)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenMeasuredAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            // Serializes initial requests as well as resumes across API/worker replicas.
            await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended(@requestKey, 0))", new { requestKey }, transaction);

            var payload = await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT payload::text FROM bracket_processing_checkpoints WHERE request_key = @requestKey", new { requestKey }, transaction);

            var checkpoint = await action(payload == null ? null : JsonConvert.DeserializeObject<BracketProcessingCheckpoint>(payload), connection, transaction);
            checkpoint.Result.OperationId = checkpoint.OperationId;

            await connection.ExecuteAsync("""
            INSERT INTO bracket_processing_checkpoints (operation_id, request_key, payload, status, expires_at, updated_at)
            VALUES (@OperationId, @RequestKey, CAST(@payload AS jsonb), @status, @ExpiresAt, now())
            ON CONFLICT (request_key) DO UPDATE SET payload = EXCLUDED.payload,
                status = EXCLUDED.status, expires_at = EXCLUDED.expires_at, updated_at = now()
            """, new
            {
                checkpoint.OperationId,
                checkpoint.RequestKey,
                payload = JsonConvert.SerializeObject(checkpoint),
                status = checkpoint.Result.Status,
                checkpoint.ExpiresAt
            }, transaction);

            if (checkpoint.Result.Status != "Pending")
                await connection.ExecuteAsync("DELETE FROM bracket_processing_outbox WHERE operation_id = @OperationId AND sent_at IS NULL",
                    new { checkpoint.OperationId }, transaction);

            await transaction.CommitAsync();
            OperationLog.Event("Database.Committed", ("Committed", true));
            return checkpoint;
        }
        catch (NpgsqlException ex)
        {
            OperationLog.Failure(ex);
            var errorMessage = $"Database error while saving bracket checkpoint {requestKey} (SQLSTATE {ex.SqlState}): {ex.Message}";
            Console.Error.WriteLine($"{errorMessage}{Environment.NewLine}{ex}");
            throw new ApplicationException(errorMessage, ex);
        }
        catch (Exception ex)
        {
            OperationLog.Failure(ex);
            Console.Error.WriteLine($"Error while processing bracket checkpoint {requestKey}: {ex}");
            throw;
        }
    }

    public async Task EnqueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid operationId,
        string queue, object message, DateTime availableAt)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(queue)) throw new InvalidOperationException("Bracket processing queue is not configured.");
            await connection.ExecuteAsync("""
                INSERT INTO bracket_processing_outbox (id, operation_id, queue_name, payload, available_at)
                VALUES (@id, @operationId, @queue, CAST(@payload AS jsonb), @availableAt)
                """, new { id = Guid.NewGuid(), operationId, queue, payload = JsonConvert.SerializeObject(message), availableAt }, transaction);
        }
        catch (NpgsqlException ex)
        {
            OperationLog.Failure(ex);
            var errorMessage = $"Database error while enqueuing bracket operation {operationId} for queue {queue} (SQLSTATE {ex.SqlState}): {ex.Message}";
            Console.Error.WriteLine($"{errorMessage}{Environment.NewLine}{ex}");
            throw new ApplicationException(errorMessage, ex);
        }
        catch (Exception ex)
        {
            OperationLog.Failure(ex);
            Console.Error.WriteLine($"Error while enqueuing bracket operation {operationId} for queue {queue}: {ex}");
            throw;
        }
    }

    public async Task EnqueueResumeAsync(Guid operationId, string queue)
    {
        var checkpoint = await GetAsync(operationId);
        if (checkpoint == null) return;

        await ExecuteAsync(checkpoint.RequestKey, async (current, connection, transaction) =>
        {
            if (current == null) throw new InvalidOperationException("Checkpoint was removed.");
            if (current.Result.Status == "Pending")
                await EnqueueAsync(connection, transaction, operationId, queue,
                    new PlayerReceivedData
                    {
                        Command = new ResumeBracketProcessingCommand { OperationId = operationId },
                        MessagePriority = MessagePriority.SystemIntake
                    }, DateTime.UtcNow);
            return current;
        });
    }
}
