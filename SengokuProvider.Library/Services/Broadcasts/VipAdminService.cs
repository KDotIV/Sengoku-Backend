using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using SengokuProvider.Library.Models.Broadcasts;

namespace SengokuProvider.Library.Services.Broadcasts;

public static class VipAdministrator
{
    public static bool TryResolve(ClaimsPrincipal principal, out int userId)
    {
        userId = 0;
        var ids = principal.FindAll(ClaimTypes.NameIdentifier).ToArray();
        return principal.Identity?.IsAuthenticated == true && principal.IsInRole("Admin") && ids.Length == 1 &&
            int.TryParse(ids[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out userId) && userId > 0;
    }
    public static int Require(ClaimsPrincipal principal) => TryResolve(principal, out var id)
        ? id : throw new UnauthorizedAccessException("An authenticated administrator account is required.");
}

public sealed class VipAdminService(JunesVipClient client, ILogger<VipAdminService> logger)
{
    private static readonly EventId SavedEvent = new(8401, "VipSourceSaved");

    public Task<IReadOnlyList<VipSourceDefinition>> ListAsync(ClaimsPrincipal administrator, CancellationToken ct)
    {
        VipAdministrator.Require(administrator);
        return client.ListAsync(ct);
    }
    public async Task<VipSourceDefinition> SaveAsync(ClaimsPrincipal administrator, string key, VipSourceDefinition? source,
        string requestId, CancellationToken ct)
    {
        var userId = VipAdministrator.Require(administrator);
        VipSourceValidation.Validate(source);
        if (!VipSourceValidation.ValidKey(key) || source!.Key != key || source.Version == int.MaxValue)
            throw new ArgumentException("The source key must match the route and its version must be editable.");
        var saved = await client.SaveAsync(key, source, ct);
        // Keep audit fields on one line even if a future caller relaxes input validation.
        logger.LogInformation(SavedEvent,
            "VIP source edit accepted: AdministratorUserId={AdministratorUserId} SourceKey={SourceKey} Version={Version} RequestId={RequestId} TraceId={TraceId}",
            userId, key.ReplaceLineEndings(string.Empty), saved.Version,
            requestId.ReplaceLineEndings(string.Empty), Activity.Current?.TraceId.ToString());
        return saved;
    }
}
