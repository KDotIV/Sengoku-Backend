namespace SengokuProvider.Library.Models.Leagues;

public enum LeagueRegistrationStatus
{
    Success,
    AccountNotFound,
    IdentityChanged,
    VerificationRequired,
    LeagueNotFound,
    RegistrationClosed
}

public sealed record LeagueRegistrationResult(LeagueRegistrationStatus Status, LeagueMembership? Membership = null);
