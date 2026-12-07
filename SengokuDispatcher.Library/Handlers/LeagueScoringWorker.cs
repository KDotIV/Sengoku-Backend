using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuProvider.Library.Services.Leagues;

namespace SengokuDispatcher.Library.Handlers;

public sealed class LeagueScoringWorker(ILeagueScoringService scoring, IConfiguration configuration,
    WorkerActivity activity, ILogger<LeagueScoringWorker> logger, OperationLogger operations) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("LeagueScoring:RefreshEnabled", true)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var operation = operations.Begin("LeagueScoring.RefreshPending");
            try
            {
                var pending = await scoring.GetPendingLeagueIdsAsync(25, stoppingToken);
                activity.Success("league-scoring");
                foreach (var job in pending)
                {
                    try
                    {
                        var outcome = await scoring.RefreshAsync(job, stoppingToken);
                        if (outcome.Status == "deferred")
                            logger.LogWarning("League scoring refresh deferred for league {LeagueId}: {Reason} (SQLSTATE {SqlState})",
                                job.LeagueId, outcome.Reason, outcome.SqlState);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        // Only dependency failures retry automatically. Conflicts and unexpected
                        // failures wait for corrected source data or an explicit administrator repair.
                        var reason = error switch
                        {
                            LeagueScoringConflictException => "conflict",
                            LeagueScoringUnavailableException => "unavailable",
                            NpgsqlException { IsTransient: true } => "unavailable",
                            _ => "unexpected"
                        };
                        logger.LogError(error, "League scoring refresh failed for league {LeagueId}", job.LeagueId);
                        await scoring.DeferAsync(job.LeagueId, job.SourceVersion, reason, stoppingToken);
                    }
                    activity.Success("league-scoring");
                }
                activity.Success("league-scoring");
                operation.Complete();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { operation.Cancel(); break; }
            catch (Exception error)
            {
                activity.Failure("league-scoring");
                operation.Fail(error);
                logger.LogError(error, "League scoring refresh cycle failed");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
