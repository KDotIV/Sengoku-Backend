namespace SengokuProvider.Library.Models.Players
{
    public class BracketVictoryPathData
    {
        public int BracketPathId { get; set; }
        public int? BracketId { get; set; }
        public int PlayerStartggLink { get; set; }
        public string? TournamentSlug { get; set; }
        public DateTime? StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public string Lifecycle { get; set; } = "Unknown";
        public required int TournamentLinkID { get; set; }
        public required int EventLinkID { get; set; }
        public string TournamentName { get; set; } = string.Empty;
        public string RoundNum { get; set; } = string.Empty;
        public required PlayerTournamentCard PlayerTournamentCard { get; set; }
        public required List<EntrantSetCard> EntrantSetCards { get; set; } = new List<EntrantSetCard>();
    }
    public sealed record ExpectedOpponent(int EntrantId, int PlayerLink, string GamerTag, string pathSetIdentifier, string SourceSetIdentifier)
    {
        public int? PathStep { get; init; }
        public string PathSetId { get; init; } = string.Empty;
    }

    public sealed class BracketLookupRequest
    {
        public string TournamentSlug { get; set; } = "";
        public string? PlayerName { get; set; }
        public int? StartggPlayerId { get; set; }
    }
    public sealed record BracketEventChoice(int EventId, string EventSlug, string Name, string? Game);
    public sealed record BracketPlayerChoice(int StartggPlayerId, int EntrantId, string GamerTag)
    {
        public string? Prefix { get; init; }
    }
    public sealed class BracketLookupResult
    {
        public List<BracketEventChoice> Events { get; set; } = [];
        public List<BracketPlayerChoice> Players { get; set; } = [];
    }
    public sealed class BracketSnapshotRequest
    {
        public string EventSlug { get; set; } = "";
        public int StartggPlayerId { get; set; }
        public bool ForceRefresh { get; set; }
    }
    public sealed class BracketSnapshot
    {
        public Guid SnapshotId { get; set; } = Guid.NewGuid();
        public Guid WatchId { get; set; }
        public int EventId { get; set; }
        public string EventSlug { get; set; } = "";
        public string EventName { get; set; } = "";
        public int StartggPlayerId { get; set; }
        public int EntrantId { get; set; }
        public int? PhaseId { get; set; }
        public int? PhaseGroupId { get; set; }
        public string? PhaseName { get; set; }
        public string? PoolName { get; set; }
        public string? BracketType { get; set; }
        public DateTimeOffset? StartTime { get; set; }
        public DateTimeOffset CapturedAt { get; set; }
        public string State { get; set; } = "AwaitingAssignment";
        public List<ExpectedOpponent> Path { get; set; } = [];
        public List<BracketPlayerCard> Players { get; set; } = [];
        public int? FinalPlacement { get; set; }
        public int? EntrantCount { get; set; }
        // Old persisted captures deliberately remain NotCaptured/null until an explicit refresh.
        public string PlayedSetsStatus { get; set; } = "NotCaptured";
        public string? PlayedSetsOrder { get; set; }
        public int? ByeCount { get; set; }
        public List<BracketPlayedSet>? PlayedSets { get; set; }
    }
    public sealed class BracketPlayedSet
    {
        public string SetId { get; set; } = "";
        public string SetUrl { get; set; } = "";
        public int Sequence { get; set; }
        public int PhaseId { get; set; }
        public int PhaseGroupId { get; set; }
        public string? PhaseName { get; set; }
        public string? PoolName { get; set; }
        public string RoundLabel { get; set; } = "";
        public int Round { get; set; }
        public int OpponentEntrantId { get; set; }
        public int OpponentStartggPlayerId { get; set; }
        public string OpponentName { get; set; } = "";
        public string Result { get; set; } = "Unresolved";
        public double? PlayerScore { get; set; }
        public double? OpponentScore { get; set; }
        public string? DisplayScore { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
    }
    public sealed class BracketPlayerCard
    {
        public int StartggPlayerId { get; set; }
        public string GamerTag { get; set; } = "";
        public string? ProfileImageUrl { get; set; }
        public DateTimeOffset AsOf { get; set; }
        public DateTimeOffset WindowStart { get; set; }
        public string HistoryStatus { get; set; } = "Complete";
        public List<BracketGameActivity> TopGames { get; set; } = [];
        public List<BracketPlacement> BestPlacements { get; set; } = [];
    }
    public sealed record BracketGameActivity(int GameId, string Name, int EnteredEvents);
    public sealed record BracketPlacement(int TournamentId, string TournamentName, int EventId, string EventSlug,
        string EventName, int GameId, string GameName, int Placement, int Entrants, DateTimeOffset StartTime);
    public sealed class BracketWatchResult
    {
        public Guid WatchId { get; set; }
        public string Outcome { get; set; } = "Cached";
        public DateTimeOffset? LastCheckedAt { get; set; }
        public DateTimeOffset? NextCheckAt { get; set; }
        public DateTimeOffset? RefreshAllowedAt { get; set; }
        public string? LastError { get; set; }
        public BracketSnapshot? Snapshot { get; set; }
        public List<BracketSnapshot> Rounds { get; set; } = [];
    }
}
