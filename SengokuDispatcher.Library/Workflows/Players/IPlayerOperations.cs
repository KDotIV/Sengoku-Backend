using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.Leagues;
namespace SengokuDispatcher.Library.Workflows.Players;

public interface IPlayerOperations
{
    Task<bool> SendPlayerIntakeMessage(int tournamentLink);
    Task<int> IntakePlayerData(int tournamentLink);
    Task<int> IntakePlayerData(int tournamentLink, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return IntakePlayerData(tournamentLink);
    }
    Task<int> OnboardPreviousTournamentData(OnboardPlayerDataCommand command, int volumeLimit = 100);
    Task<int> OnboardPreviousTournamentData(OnboardPlayerDataCommand command, int volumeLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return OnboardPreviousTournamentData(command, volumeLimit);
    }
    Task<PlayerOnboardResult> OnboardBracketPathByBracketSlug(string bracketSlug, int playerId);
    Task<PlayerOnboardResult?> RetryBracketProcessing(Guid operationId, int? ownerPlayerId = null);
    Task<PlayerOnboardResult?> ResumeBracketProcessing(Guid operationId);
    Task<PlayerOnboardResult?> GetBracketProcessingStatus(Guid operationId, int? ownerPlayerId = null);
}

public interface IBracketRunnerService
{
    Task<BracketLookupResult> Lookup(BracketLookupRequest request, CancellationToken ct);
    Task<BracketWatchResult> Refresh(BracketSnapshotRequest request, CancellationToken ct);
    Task<BracketWatchResult?> Get(Guid watchId, CancellationToken ct);
    Task<bool> RefreshNext(CancellationToken ct);
}

public sealed class BracketRunnerOptions
{
    public int ActiveMinutes { get; init; } = 5;
    public int PrestartMinutes { get; init; } = 15;
    public int ManualSeconds { get; init; } = 60;
    public int HistoryHours { get; init; } = 6;
    public int TimeoutSeconds { get; init; } = 90;
    public int LeaseSeconds => TimeoutSeconds + 30;
    public static BracketRunnerOptions Read(Microsoft.Extensions.Configuration.IConfiguration config)
    {
        int Value(string key, int fallback, int maximum)
        {
            var raw = config["BracketRunner:" + key];
            if (raw == null) return fallback;
            if (!int.TryParse(raw, out var value) || value < 1 || value > maximum)
                throw new InvalidOperationException($"BracketRunner:{key} must be between 1 and {maximum}.");
            return value;
        }
        return new() { ActiveMinutes=Value(nameof(ActiveMinutes),5,60), PrestartMinutes=Value(nameof(PrestartMinutes),15,1440),
            ManualSeconds=Value(nameof(ManualSeconds),60,3600), HistoryHours=Value(nameof(HistoryHours),6,24),
            TimeoutSeconds=Value(nameof(TimeoutSeconds),90,90) };
    }
}
