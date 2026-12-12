using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.User;

namespace SengokuProvider.Library.Services.Players
{
    public interface IPlayerQueryService
    {
        public Task<PlayerGraphQLResult?> QueryPlayerDataFromStartgg(int tournamentLink);
        public Task<PlayerGraphQLResult?> QueryPlayerDataFromStartgg(int tournamentLink, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return QueryPlayerDataFromStartgg(tournamentLink);
        }
        public Task<List<PlayerStandingResult>> QueryStartggPlayerStandings(int tournamentLink);
        public Task<PastEventPlayerData> QueryStartggPreviousEventData(int playerId, string gamerTag, int perPage);
        public Task<PastEventPlayerData> QueryStartggPreviousEventData(int playerId, string gamerTag, int perPage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return QueryStartggPreviousEventData(playerId, gamerTag, perPage);
        }
        public Task<List<PlayerStandingResult>> GetPlayerStandingResults(GetPlayerStandingsCommand command);
        public Task<List<PlayerStandingResult>> GetStandingsDataByPlayerLinks(int[] playerLinks);
        public Task<PlayerData> GetPlayerDataById(int playerId);
        public Task<List<PlayerData>> GetRegisteredPlayersByTournamentId(int[] tournamentIds);
        public Task<UserPlayerData> GetUserDataByUserLink(int userLink);
        public Task<UserPlayerData> GetUserDataByUserSlug(string userSlug);
        public Task<UserPlayerData> GetUserDataByPlayerName(string playerName);
        public Task<List<PlayerTournamentCard>> GetTournamentCardsByPlayerIDs(int[] playerIds);
        public Task<PhaseGroupGraphQL> QueryBracketDataFromStartggByBracketId(int bracketId);
        Task<PhaseGroupGraphQL> QueryBracketSnapshotGroup(int bracketId, CancellationToken ct);
        Task<BracketLookupResult> LookupBracketPlayers(BracketLookupRequest request, CancellationToken ct);
        Task<BracketEventContext> QueryBracketEvent(string eventSlug, int playerId, CancellationToken ct);
        Task<List<SetNode>> QueryBracketPlayedSets(int entrantId, int eventId, CancellationToken ct);
        Task<BracketPlayerCard> QueryBracketPlayerCard(int playerId, DateTimeOffset asOf, CancellationToken ct);
        public Task<List<PlayerStandingResult>> GetStandingsDataByPlayerIds(int[] playerIds, int[] tournamentIds);
        public Task<List<Links>> GetPlayersByEntrantLinks(int[] entrantId);
        public Task<List<BracketVictoryPathData>> GetBracketPathByPlayerId(int playerId) => GetBracketPathByPlayerIds([playerId]);
        public Task<List<BracketVictoryPathData>> GetBracketPathByPlayerIds(int[] playerIds);
        Task<List<BracketVictoryPathData>> GetBracketPathByPlayerName(string playerName);
        Task<List<BracketVictoryPathData>> GetBracketPathByTournamentSlug(string tournamentSlug);
    }
}
