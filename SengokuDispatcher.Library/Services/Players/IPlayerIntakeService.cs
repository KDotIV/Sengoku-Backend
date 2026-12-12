using Npgsql;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Models.Players;

namespace SengokuDispatcher.Library.Services.Players
{
    public interface IPlayerIntakeService
    {
        Task<PlayerOnboardResult> SaveVictoryPathData(BracketVictoryPathData processedData);
        Task<PlayerOnboardResult> SaveVictoryPathData(BracketVictoryPathData processedData, NpgsqlConnection connection, NpgsqlTransaction transaction);
        Task<DateTime> GetCaptureTimeAsync(CancellationToken cancellationToken);
        Task<int> SaveCaptureAsync(List<PlayerData> players, List<PlayerStandingResult> currentStandings, CancellationToken cancellationToken);
        Task<int> IntakePlayerStandingData(List<PlayerStandingResult> currentStandings, CancellationToken cancellationToken);
        Task<int> IntakePlayerStandingData(List<PlayerStandingResult> currentStandings);
        Task<int> InsertNewPlayerData(List<PlayerData> players);
    }
}
