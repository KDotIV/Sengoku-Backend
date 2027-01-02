namespace SengokuProvider.Library.Models.Common
{
    public enum CommandRegistry
    {
        //Event Commands
        UpdateEvent = 101,
        LinkTournamentByEvent = 102,
        IntakeEventsByLocation = 103,
        IntakeEventsByGames = 104,
        IntakeOnlineEvents = 105,
        GetTournamentByLocation = 106,
        IntakeEventsByCountry = 107,
        //Player Commands
        UpdatePlayer = 201,
        OnboardPlayerData = 202,
        IntakePlayersByTournament = 203,
        QueryPlayerStandingsCommand = 204,
        ResumeBracketProcessing = 205,
        //Legend Commands
        UpdateLegend = 301,
        OnboardLegendsByPlayerData = 302,
        OnboardPlayersByLinkData = 3021,
        IntakeLegendsByTournament = 303,
        OnboardTournamentToLeague = 304,
        OnboardPlayerToLeague = 305,
        //User Commands
        CreateNewUser = 401,
    }
}
