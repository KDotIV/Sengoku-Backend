using Newtonsoft.Json;

namespace SengokuProvider.Library.Models.Events
{
    public class PhaseGroupGraphQL
    {
        [JsonProperty("phaseGroup")]
        public PhaseGroup? PhaseGroup { get; set; }
    }

    public class PhaseGroup
    {
        [JsonProperty("id")]
        public int Id { get; set; }
        [JsonProperty("displayIdentifier")]
        public string? DisplayIdentifier { get; set; }
        [JsonProperty("bracketType")]
        public string? BracketType { get; set; }
        public long? StartAt { get; set; }
        public long? FirstRoundTime { get; set; }
        public int? State { get; set; }
        public BracketPhase? Phase { get; set; }
        public BracketWave? Wave { get; set; }
        public List<BracketProgression>? ProgressionsOut { get; set; }
        [JsonProperty("sets")]
        public Sets Sets { get; set; } = new();
    }

    public class Sets
    {
        [JsonProperty("pageInfo")]
        public PageInfo? PageInfo { get; set; }
        [JsonProperty("nodes")]
        public List<SetNode>? Nodes { get; set; }
    }

    public class SetNode
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;
        [JsonProperty("identifier")]
        public string Identifier { get; set; } = string.Empty;

        [JsonProperty("round")]
        public int Round { get; set; }

        [JsonProperty("fullRoundText")]
        public string FullRoundText { get; set; } = string.Empty;

        [JsonProperty("state")]
        public int State { get; set; }

        [JsonProperty("winnerId")]
        public int? WinnerId { get; set; }
        public long? CompletedAt { get; set; }
        public long? StartedAt { get; set; }
        public string? DisplayScore { get; set; }
        public PhaseGroup? PhaseGroup { get; set; }
        public BracketEventContext? Event { get; set; }
        [JsonProperty("slots")]
        public List<Slot>? Slots { get; set; }
    }

    public class Slot
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;
        [JsonProperty("prereqId")]
        public string? PrereqId { get; set; }

        [JsonProperty("prereqType")]
        public string? PrereqType { get; set; }

        [JsonProperty("prereqPlacement")]
        public int? PrereqPlacement { get; set; }
        [JsonProperty("entrant")]
        public Entrant? Entrant { get; set; }
        public BracketSeed? Seed { get; set; }
        public Standing? Standing { get; set; }
    }

    public class Entrant
    {
        [JsonProperty("id")]
        public int Id { get; set; }
        [JsonProperty("name")]
        public string? Name { get; set; }
        [JsonProperty("standing")]
        public Standing? Standing { get; set; }
        [JsonProperty("participants")]
        public List<Participant>? Participants { get; set; } = new List<Participant>();
        public bool? IsDisqualified { get; set; }
        public List<BracketSeed>? Seeds { get; set; }
    }
    public class Standing
    {
        public int? Placement { get; set; }
        public bool? IsFinal { get; set; }
        public BracketStandingStats? Stats { get; set; }
        [JsonProperty("player")]
        public Player? Player { get; set; }
    }
    public sealed class BracketStandingStats { public BracketScore? Score { get; set; } }
    public sealed class BracketScore
    {
        public double? Value { get; set; }
        public string? DisplayValue { get; set; }
    }
    public class Player
    {
        [JsonProperty("id")]
        public int Id { get; set; }
        [JsonProperty("gamerTag")]
        public string GamerTag { get; set; } = string.Empty;
    }
    public class Participant
    {
        [JsonProperty("id")]
        public int Id { get; set; }
        [JsonProperty("player")]
        public Player? Player { get; set; }
    }

    // The upstream fields below are nullable in the documented Start.gg schema.
    public sealed class BracketPhase
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int? PhaseOrder { get; set; }
        public string? State { get; set; }
    }
    public sealed class BracketWave { public long? StartAt { get; set; } }
    public sealed class BracketProgression { public int? OriginPlacement { get; set; } }
    public sealed class BracketSeed
    {
        public int Id { get; set; }
        public bool? IsBye { get; set; }
        public BracketPhase? Phase { get; set; }
        public PhaseGroup? PhaseGroup { get; set; }
    }
    public sealed class BracketEventContext
    {
        public int Id { get; set; }
        public string? Slug { get; set; }
        public string? Name { get; set; }
        public string? State { get; set; }
        public int? Type { get; set; }
        public long? StartAt { get; set; }
        public BracketRosterSize? TeamRosterSize { get; set; }
        public int? NumEntrants { get; set; }
        public Entrant? UserEntrant { get; set; }
    }
    public sealed class BracketRosterSize { public int? MaxPlayers { get; set; } }
    public sealed class IncompleteBracketException(string message) : ArgumentException(message);
}
