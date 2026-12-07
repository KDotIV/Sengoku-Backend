namespace SengokuProvider.Library.Models.Leagues
{
    public class LeaderboardResponse
    {
    }
    public class UpdateLeaderboardResponse
    {
        public required List<int> SuccessfulPayers { get; set; } = new List<int>();
        public required List<int> FailedPlayers { get; set; } = new List<int>();
        public required string Message { get; set; }
        public List<LeaguePublicationOutcome> Publications { get; set; } = [];
    }
    public class GetLeaderboardsResponse
    {

    }

    // Published aggregates are intentionally separate from legacy tournament-result rows.
    public sealed class LeagueStandingsResponse
    {
        public int LeagueId { get; set; }
        public long? Revision { get; set; }
        public DateTimeOffset? CalculatedAt { get; set; }
        public string Freshness { get; set; } = "pending";
        public bool IsBaseline { get; set; }
        public LeagueScoringPolicy Policy { get; set; } = new();
        public List<LeagueGameStandings> Games { get; set; } = [];
        public List<LeagueCompatibilityTotal> LeagueTotals { get; set; } = [];
    }

    public sealed class LeagueScoringPolicy
    {
        public string Version { get; set; } = "best-results-v1";
        public int ResultsPerPlayerPerGame { get; set; } = 3;
        public string Ranking { get; set; } = "competition";
    }

    public sealed class LeagueGameStandings
    {
        public int? GameId { get; set; }
        public List<LeaguePlayerStanding> Players { get; set; } = [];
    }

    public sealed class LeaguePlayerStanding
    {
        public int PlayerId { get; set; }
        public string PlayerName { get; set; } = "";
        public int? Rank { get; set; }
        public int CurrentScore { get; set; }
        public int? PreviousScore { get; set; }
        public int? ScoreChange { get; set; }
        public int ScoringResultCount { get; set; }
        public List<int> CountedTournamentIds { get; set; } = [];
        public DateTimeOffset? LastResultUpdatedAt { get; set; }
    }

    public sealed class LeagueCompatibilityTotal
    {
        public string Scope { get; set; } = "wholeLeague";
        public int PlayerId { get; set; }
        public int CurrentScore { get; set; }
        public int? PreviousScore { get; set; }
        public int? ScoreChange { get; set; }
    }

    public sealed class LeaguePublicationOutcome
    {
        public int LeagueId { get; set; }
        public long Revision { get; set; }
        public DateTimeOffset CalculatedAt { get; set; }
        public bool IsBaseline { get; set; }
        public bool NoOp { get; set; }
        public List<LeagueScoringPlayerIdentity> Players { get; set; } = [];
    }

    public sealed class LeagueScoringPlayerIdentity
    {
        public int LeagueId { get; set; }
        public int? GameId { get; set; }
        public int PlayerId { get; set; }
    }
}

