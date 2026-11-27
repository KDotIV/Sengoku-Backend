using SengokuProvider.Library.Models.Leagues;

namespace SengokuProvider.Library.Services.Leagues;

public interface ILeagueRegistrationService
{
    Task<LeagueRegistrationResult> Get(int leagueId, int userId, int playerId, CancellationToken ct);
    Task<LeagueRegistrationResult> Join(int leagueId, int userId, int playerId, CancellationToken ct);
}
