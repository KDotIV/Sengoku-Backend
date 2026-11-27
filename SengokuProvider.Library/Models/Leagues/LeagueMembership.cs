namespace SengokuProvider.Library.Models.Leagues;

public sealed record LeagueMembership(int LeagueId, int PlayerId, bool Registered, bool AlreadyRegistered = false);
