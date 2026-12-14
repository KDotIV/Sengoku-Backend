using Dapper;
using Npgsql;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Common;

namespace SengokuProvider.Library.Services.Leagues;

// Membership only: account creation and verified Start.gg linking are separate operations.
public sealed class LeagueRegistrationService(string connectionString) : ILeagueRegistrationService
{
    public async Task<LeagueRegistrationResult> Get(int leagueId, int userId, int playerId, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connectionString);
        var membership = await db.QuerySingleOrDefaultAsync<LeagueMembership>(new CommandDefinition("""
            SELECT l.id AS LeagueId, u.player_id AS PlayerId,
                EXISTS(SELECT 1 FROM player_leagues pl WHERE pl.league_id=l.id AND pl.player_id=u.player_id) AS Registered, false AS AlreadyRegistered
            FROM leagues l CROSS JOIN users u WHERE l.id=@leagueId AND u.id=@userId
            """, new { leagueId, userId }, cancellationToken: ct));

        if (membership == null) return new(LeagueRegistrationStatus.LeagueNotFound);
        if (membership.PlayerId != playerId) return new(LeagueRegistrationStatus.IdentityChanged);

        return new(LeagueRegistrationStatus.Success, membership);
    }

    public async Task<LeagueRegistrationResult> Join(int leagueId, int userId, int playerId, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenMeasuredAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);

        // Use the same user-first lock order as Start.gg linking. An adoption must not race a membership write.
        var account = await db.QuerySingleOrDefaultAsync<Account>(new CommandDefinition("""
            SELECT player_id AS PlayerId, user_link AS UserLink, startgg_verified_user_id AS VerifiedUserId,
                startgg_verified_at IS NOT NULL AS Verified FROM users WHERE id=@userId FOR UPDATE
            """, new { userId }, tx, cancellationToken: ct));

        if (account == null) return new(LeagueRegistrationStatus.AccountNotFound);
        if (account.PlayerId != playerId || account.PlayerId <= 0)
            return new(LeagueRegistrationStatus.IdentityChanged);

        var verifiedPlayer = await db.QuerySingleOrDefaultAsync<int?>(new CommandDefinition("""
            SELECT id FROM players WHERE id=@PlayerId AND user_link=@UserLink AND startgg_link > 0 FOR SHARE
            """, account, tx, cancellationToken: ct));

        if (!account.Verified || account.UserLink <= 0 || account.VerifiedUserId != account.UserLink || verifiedPlayer == null)
            return new(LeagueRegistrationStatus.VerificationRequired);

        var league = await db.QuerySingleOrDefaultAsync<League>(new CommandDefinition("""
            SELECT active AND end_date > CURRENT_DATE AS Open FROM leagues WHERE id=@leagueId FOR SHARE
            """, new { leagueId }, tx, cancellationToken: ct));

        if (league == null) return new(LeagueRegistrationStatus.LeagueNotFound);

        // Already joined is a successful, idempotent result even if registration has since closed.
        var registered = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM player_leagues WHERE player_id=@playerId AND league_id=@leagueId)
            """, new { playerId = account.PlayerId, leagueId }, tx, cancellationToken: ct));

        if (registered) return new(LeagueRegistrationStatus.Success, new(leagueId, account.PlayerId, true, true));
        if (!league.Open) return new(LeagueRegistrationStatus.RegistrationClosed);

        var added = await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO player_leagues(player_id,league_id,player_name,last_updated)
            SELECT id,@leagueId,player_name,now() AT TIME ZONE 'UTC' FROM players WHERE id=@playerId
            ON CONFLICT (player_id,league_id) DO NOTHING
            """, new { playerId = account.PlayerId, leagueId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);

        return new(LeagueRegistrationStatus.Success, new(leagueId, account.PlayerId, true, added == 0));
    }

    private sealed class Account
    {
        public int PlayerId { get; set; }
        public int UserLink { get; set; }
        public int? VerifiedUserId { get; set; }
        public bool Verified { get; set; }
    }

    private sealed class League { public bool Open { get; set; } }
}
