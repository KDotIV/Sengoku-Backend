using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Leagues;
using System.Security.Claims;

namespace SengokuProvider.API.Controllers;

[ApiController, Authorize]
[Route("api/leagues/{leagueId:int:min(1)}/registration")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LeagueRegistrationController(ILeagueRegistrationService registration) : ControllerBase
{
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private int PlayerId => int.Parse(User.FindFirstValue("player_id")!);

    [HttpGet]
    public async Task<IActionResult> Get(int leagueId, CancellationToken ct) =>
        ToResponse(await registration.Get(leagueId, UserId, PlayerId, ct));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Join(int leagueId, CancellationToken ct) =>
        ToResponse(await registration.Join(leagueId, UserId, PlayerId, ct));

    private IActionResult ToResponse(LeagueRegistrationResult result) => result.Status switch
    {
        LeagueRegistrationStatus.Success => Ok(result.Membership),
        LeagueRegistrationStatus.AccountNotFound => Unauthorized(),
        LeagueRegistrationStatus.IdentityChanged => Conflict(new { response = "Your player identity changed. Refresh your account before joining." }),
        LeagueRegistrationStatus.VerificationRequired => StatusCode(403, new { response = "Verify your Start.gg account before joining a league." }),
        LeagueRegistrationStatus.LeagueNotFound => NotFound(new { response = "This league is unavailable." }),
        LeagueRegistrationStatus.RegistrationClosed => Conflict(new { response = "This league is not accepting registrations." }),
        _ => throw new InvalidOperationException("Unknown league registration status.")
    };
}
