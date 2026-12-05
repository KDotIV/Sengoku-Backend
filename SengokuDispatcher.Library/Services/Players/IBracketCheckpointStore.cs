using Npgsql;
using SengokuProvider.Library.Models.Players;

namespace SengokuDispatcher.Library.Services.Players;

public interface IBracketCheckpointStore
{
    Task<BracketProcessingCheckpoint?> GetAsync(Guid operationId);
    Task<BracketProcessingCheckpoint?> FindAsync(string requestKey);
    Task<BracketProcessingCheckpoint> ExecuteAsync(string requestKey,
        Func<BracketProcessingCheckpoint?, NpgsqlConnection, NpgsqlTransaction, Task<BracketProcessingCheckpoint>> action);
    Task EnqueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid operationId,
        string queue, object message, DateTime availableAt);
    Task EnqueueResumeAsync(Guid operationId, string queue);
}

public sealed record BracketRefreshLease(Guid WatchId, Guid Token, string EventSlug, int StartggPlayerId);
public sealed class BracketRefreshClaim
{
    public BracketRefreshLease? Lease { get; set; }
    public BracketWatchResult Result { get; set; } = new();
}
public sealed class BracketCardClaim
{
    public string Outcome { get; set; } = "Refreshing";
    public BracketPlayerCard? Card { get; set; }
}
public interface IBracketRunnerStore
{
    Task<BracketRefreshClaim> Request(BracketSnapshotRequest request, int cooldown, int leaseSeconds, CancellationToken ct);
    Task<BracketRefreshLease?> ClaimDue(int leaseSeconds, CancellationToken ct);
    Task<BracketWatchResult?> Read(Guid id, int cooldown, CancellationToken ct);
    Task<bool> Complete(BracketRefreshLease lease, BracketSnapshot snapshot, int delaySeconds, bool terminal, CancellationToken ct);
    Task Fail(BracketRefreshLease lease, string message, int delaySeconds, bool terminal, CancellationToken ct);
    Task<BracketCardClaim> ClaimCard(int playerId, Guid token, int leaseSeconds, CancellationToken ct);
    Task<bool> CompleteCard(int playerId, Guid token, BracketPlayerCard card, int ttlSeconds, CancellationToken ct);
    Task ReleaseCard(int playerId, Guid token, CancellationToken ct);
}
