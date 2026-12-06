using SengokuProvider.Library.Models.Legends;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.Events;

namespace SengokuProvider.Library.Services.Players;

public static class BracketCardBuilder
{
    public static (List<BracketPlayedSet> Sets, int Byes, string Order) BuildPlayedHistory(
        IReadOnlyCollection<SetNode> downloaded, int entrantId, string eventSlug)
    {
        var completed = downloaded.Where(set => set.State == 3).ToList();
        if (completed.Any(set => string.IsNullOrWhiteSpace(set.Id)) || completed.Select(set => set.Id).Distinct().Count() != completed.Count)
            throw new IncompleteBracketException("Completed set identities are missing or duplicated.");
        var played = new List<SetNode>();
        int byes = 0;
        foreach (var set in completed)
        {
            var group = set.PhaseGroup;
            if (group?.Id is not > 0 || group.Phase?.Id is not > 0 || group.Phase.PhaseOrder == null)
                throw new IncompleteBracketException("Completed sets are missing their phase or pool identity.");
            if (group.BracketType is not ("SINGLE_ELIMINATION" or "DOUBLE_ELIMINATION" or "ROUND_ROBIN"))
                throw new ArgumentException("This singles bracket format is not supported.");
            var slots = set.Slots;
            if (slots?.Count != 2 || slots.Any(slot => slot == null) || slots.Count(slot => slot.Entrant?.Id == entrantId) != 1)
                throw new IncompleteBracketException("A completed set does not identify the selected entrant and opponent slots.");
            var opponent = slots.Single(slot => slot.Entrant?.Id != entrantId);
            if (opponent.Entrant == null && (opponent.Seed?.IsBye == true || opponent.PrereqType == "bye"))
            {
                if (set.WinnerId != entrantId)
                    throw new IncompleteBracketException("A completed bye does not identify the advancing entrant.");
                byes++;
                continue;
            }
            if (slots.Any(slot => slot.Entrant?.Id is not > 0 || slot.Entrant.Participants?.Count != 1 ||
                slot.Entrant.Participants[0].Player?.Id is not > 0))
                throw new IncompleteBracketException("A completed singles set is missing a confirmed player identity.");
            if (set.WinnerId is > 0 && !slots.Any(slot => slot.Entrant!.Id == set.WinnerId))
                throw new IncompleteBracketException("A completed set winner does not match either entrant.");
            played.Add(set);
        }
        var result = new List<BracketPlayedSet>();
        foreach (var pool in played.GroupBy(set => set.PhaseGroup!.Id)
            .OrderBy(group => group.First().PhaseGroup!.Phase!.PhaseOrder).ThenBy(group => group.Key))
        {
            var remaining = pool.ToDictionary(set => set.Id, StringComparer.Ordinal);
            while (remaining.Count > 0)
            {
                // Published progression is authoritative. Timestamps order independent rows;
                // missing/tied times use a stable ID, never an invented played-at timestamp.
                var next = remaining.Values.Where(set => !set.Slots!.Any(slot =>
                    slot.PrereqType == "set" && slot.PrereqId != null && remaining.ContainsKey(slot.PrereqId)))
                    .OrderBy(set => set.CompletedAt is > 0 ? set.CompletedAt : long.MaxValue)
                    .ThenBy(set => set.Id, StringComparer.Ordinal).FirstOrDefault()
                    ?? throw new IncompleteBracketException("Completed set progression contains a cycle.");
                remaining.Remove(next.Id);
                var own = next.Slots!.Single(slot => slot.Entrant!.Id == entrantId);
                var other = next.Slots!.Single(slot => slot.Entrant!.Id != entrantId);
                var opponent = other.Entrant!;
                var player = opponent.Participants![0].Player!;
                var group = next.PhaseGroup!;
                result.Add(new BracketPlayedSet {
                    SetId=next.Id, SetUrl=$"https://www.start.gg/{eventSlug}/set/{Uri.EscapeDataString(next.Id)}",
                    Sequence=result.Count+1, PhaseId=group.Phase!.Id, PhaseGroupId=group.Id,
                    PhaseName=group.Phase.Name, PoolName=group.DisplayIdentifier,
                    RoundLabel=next.FullRoundText, Round=next.Round,
                    OpponentEntrantId=opponent.Id, OpponentStartggPlayerId=player.Id,
                    OpponentName=opponent.Name ?? player.GamerTag,
                    Result=next.WinnerId is not > 0 ? "Unresolved" : next.WinnerId == entrantId ? "Win" : "Loss",
                    PlayerScore=PublishedScore(own), OpponentScore=PublishedScore(other),
                    DisplayScore=next.DisplayScore?.Any(char.IsLetterOrDigit) == true ? next.DisplayScore : null,
                    CompletedAt=PublishedTime(next.CompletedAt), StartedAt=PublishedTime(next.StartedAt)
                });
            }
        }
        return (result, byes, played.Any(set => PublishedTime(set.CompletedAt) == null)
            ? "PhaseProgressionFallback" : "PhaseProgressionCompletion");
    }
    private static double? PublishedScore(Slot slot) => slot.Standing?.Stats?.Score?.Value is double value &&
        double.IsFinite(value) && value >= 0 ? value : null;
    private static DateTimeOffset? PublishedTime(long? value) => value is > 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(value.Value) : null;

    public static List<ExpectedOpponent> BuildPath(PhaseGroup group, int entrantId)
    {
        var nodes = group.Sets?.Nodes ?? throw new ArgumentException("No bracket sets are available.");
        if (group.BracketType is not ("SINGLE_ELIMINATION" or "DOUBLE_ELIMINATION" or "ROUND_ROBIN"))
            throw new ArgumentException("This singles bracket format is not supported.");
        var start = FindStartingSet(nodes, entrantId);
        var path = new List<SetNode>();
        if (group.BracketType == "ROUND_ROBIN")
            path = nodes.Where(s => !SetFinished(s) && s.Slots?.Any(slot => slot.Entrant?.Id == entrantId) == true)
                .OrderBy(s => s.Round).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        else if (start != null)
        {
            path = FindPath(nodes, start.Id);
            path.Insert(0, start);
        }
        return GetExpectedOpponents(nodes, path, entrantId, group.BracketType == "ROUND_ROBIN");
    }
    public static int[] Build(BracketProcessingCheckpoint checkpoint, IEnumerable<LegendData> legends)
    {
        var byLink = legends.Where(x => x.PlayerLinkId > 0 && x.PlayerId > 0)
            .GroupBy(x => x.PlayerLinkId).ToDictionary(x => x.Key, x => x.First());
        var cards = checkpoint.Data.EntrantSetCards.ToDictionary(x => x.SetID);
        var missing = new HashSet<int>();
        var player = checkpoint.Data.PlayerTournamentCard;
        foreach (var opponent in checkpoint.ExpectedOpponents)
        {
            // Candidate matchups are not actual start.gg sets. Include both entrants
            // so multiple possible opponents in one round have different identities.
            var setId = $"br:{checkpoint.BracketId}:{opponent.PathSetId}:{player.EntrantID}:{opponent.EntrantId}";
            if (cards.ContainsKey(setId)) continue;
            if (!byLink.TryGetValue(opponent.PlayerLink, out var legend))
            {
                missing.Add(opponent.PlayerLink);
                continue;
            }
            cards[setId] = new EntrantSetCard
            {
                SetID = setId, PathStep = opponent.PathStep, PathSetId = opponent.PathSetId,
                EntrantOneID = player.EntrantID, PlayerOneID = player.PlayerID, EntrantOneName = player.PlayerName,
                EntrantTwoID = opponent.EntrantId, PlayerTwoID = legend.PlayerId, EntrantTwoName = opponent.GamerTag
            };
        }
        checkpoint.Data.EntrantSetCards = cards.Values.ToList();
        return missing.Order().ToArray();
    }
        private static List<SetNode> FindPath(IReadOnlyCollection<SetNode> nodes, string startingSetId, int requiredPlacement = 1)
        {
            var destinationsBySource = nodes
                .SelectMany(destination => (destination.Slots ?? [])
                    .Where(slot => !string.IsNullOrEmpty(slot.PrereqId))
                    .Select(slot => new
                    {
                        SourceSetId = slot.PrereqId!,
                        Destination = destination,
                        DestinationSlot = slot
                    }))
                .ToLookup(x => x.SourceSetId);

            var path = new List<SetNode>();
            var visited = new HashSet<string>();
            var currentSetId = startingSetId;

            while (visited.Add(currentSetId))
            {
                // Placement 1 means the winner of currentSetId feeds this slot.
                var edges = destinationsBySource[currentSetId]
                    .Where(x => x.DestinationSlot.PrereqType == "set" && x.DestinationSlot.PrereqPlacement == requiredPlacement)
                    .DistinctBy(x => x.Destination.Id).ToArray();
                if (edges.Length > 1) throw new IncompleteBracketException("The bracket has ambiguous progression edges.");
                var edge = edges.SingleOrDefault();

                if (edge == null)
                    break;
                if (SetFinished(edge.Destination))
                    throw new IncompleteBracketException("The bracket changed while selecting the current path. Refresh the snapshot.");

                path.Add(edge.Destination);
                if (visited.Contains(edge.Destination.Id))
                    throw new IncompleteBracketException("The bracket contains a cycle in its winner path.");
                currentSetId = edge.Destination.Id;
            }

            return path;
        }
        public static bool HasRemainingSets(PhaseGroup group, int entrantId) => FindStartingSet(group.Sets.Nodes ?? [], entrantId) != null;
        private static bool ConfirmedSlot(Slot slot, int entrantId, IReadOnlyDictionary<string,SetNode> nodes)
        {
            if (slot.Entrant != null) return slot.Entrant.Id == entrantId;
            if (slot.PrereqType != "set" || slot.PrereqId == null || !nodes.TryGetValue(slot.PrereqId,out var source) || !SetFinished(source)) return false;
            var entrants=GetPossibleEntrants(slot,nodes).Select(x=>x.Entrant.Id).Distinct().ToArray();
            return entrants.Length==1 && entrants[0]==entrantId;
        }
        private static SetNode? FindStartingSet(IReadOnlyCollection<SetNode> nodes, int entrantId)
        {
            var byId=nodes.DistinctBy(s=>s.Id).ToDictionary(s=>s.Id);
            return nodes.Where(set => !SetFinished(set) && set.Slots?.Any(slot => ConfirmedSlot(slot,entrantId,byId)) == true)
                        .OrderBy(set => Math.Abs(set.Round))
                        .ThenBy(set => set.Id, StringComparer.Ordinal)
                        .FirstOrDefault();
        }
        private static bool SetFinished(SetNode set) => set.State == 3 || set.WinnerId is > 0;
        private static List<ExpectedOpponent> GetExpectedOpponents(IReadOnlyCollection<SetNode> nodes, IReadOnlyList<SetNode> playerPath, int playerEntrantId, bool roundRobin = false)
        {
            // Duplicate set records can occur at page boundaries or in cached
            // upstream data. They represent the same bracket vertex, so retain
            // one record per non-empty set ID

            var setsById = nodes
                .Where(set => !string.IsNullOrWhiteSpace(set.Id))
                .GroupBy(set => set.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var opponents = new List<ExpectedOpponent>();
            string? previousPathSetId = null;

            int pathStep = 0;
            foreach (var pathSet in playerPath)
            {
                pathStep++;
                var slots = pathSet.Slots ?? [];
                Slot? playerSideSlot;

                if (previousPathSetId == null || roundRobin)
                {
                    //Starting set: user may have been seeded here with free bye
                    playerSideSlot = slots.FirstOrDefault(slot => ConfirmedSlot(slot,playerEntrantId,setsById));
                }
                else
                {
                    // Later set: this slot is sfed by preceding set in path
                    playerSideSlot = slots.FirstOrDefault(slot => slot.PrereqType == "set" && slot.PrereqId == previousPathSetId && slot.PrereqPlacement == 1);
                }

                if (playerSideSlot == null)
                { previousPathSetId = pathSet.Id; continue; }

                var opponentSlot = slots.FirstOrDefault(slot => slot.Id != playerSideSlot.Id);

                if (opponentSlot != null)
                {
                    var immediateSSsourceIdentifier = opponentSlot.PrereqId != null && setsById.TryGetValue(opponentSlot.PrereqId, out var immediatesource) ? immediatesource.Identifier : "Direct";

                    foreach (var candidate in GetPossibleEntrants(opponentSlot, setsById))
                    {
                        var particcipant = candidate.Entrant.Participants?.FirstOrDefault(x => x.Player != null);

                        if (candidate.Entrant.Participants?.Count(x => x.Player != null) > 1)
                            throw new ArgumentException("Bracket runner currently supports singles entrants only.");

                        if (particcipant?.Player == null || particcipant.Player.Id <= 0)
                            throw new ArgumentException("An opponent entrant has no valid start.gg player link.");

                        opponents.Add(new ExpectedOpponent(candidate.Entrant.Id, particcipant.Player.Id, particcipant.Player.GamerTag ?? "Unknown", pathSet.Identifier, candidate.SourcceIdentifier) { PathSetId = pathSet.Id, PathStep = pathStep });
                    }
                }
                previousPathSetId = pathSet.Id;
            }
            return opponents.Where(x => x.EntrantId != playerEntrantId).DistinctBy(x => (x.PathSetId, x.EntrantId)).ToList();
        }
        private static IEnumerable<(Entrant Entrant, string SourcceIdentifier)> GetPossibleEntrants(Slot slot, IReadOnlyDictionary<string, SetNode> setsById, HashSet<string>? visited = null)
        {
            //If slot is already populated, its entrant is authoritative
            if (slot.Entrant != null)
            {
                yield return (slot.Entrant, "Direct");
                yield break;
            }
            if (slot.PrereqType != "set" || string.IsNullOrWhiteSpace(slot.PrereqId))
            {
                if (slot.PrereqType is "seed" or "phase" && slot.Seed?.IsBye != true)
                    throw new IncompleteBracketException("An opponent seed has not been assigned yet.");
                yield break;
            }
            if (!setsById.TryGetValue(slot.PrereqId, out var feederSet))
                throw new IncompleteBracketException("The bracket is missing an opponent's prerequisite set.");

            visited ??= new HashSet<string>();

            if (!visited.Add(feederSet.Id))
                throw new IncompleteBracketException("The bracket contains a cycle in its prerequisite sets.");

            var feederSlots = feederSet.Slots ?? [];
            if (SetFinished(feederSet))
            {
                if (feederSet.WinnerId is not > 0 || slot.PrereqPlacement is not (1 or 2))
                    throw new IncompleteBracketException("A completed feeder set has no usable result.");
                feederSlots = feederSlots.Where(s => s.Entrant != null &&
                    (slot.PrereqPlacement == 1 ? s.Entrant.Id == feederSet.WinnerId : s.Entrant.Id != feederSet.WinnerId)).ToList();
            }
            foreach (var feederSlot in feederSlots)
            {
                foreach (var candidate in GetPossibleEntrants(feederSlot, setsById, visited))
                {
                    yield return (candidate.Entrant, feederSet.Identifier);
                }
            }

            visited.Remove(feederSet.Id);
        }
}
