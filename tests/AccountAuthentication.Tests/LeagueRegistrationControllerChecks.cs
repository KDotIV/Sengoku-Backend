using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Leagues;
using System.Security.Claims;
using System.Text.Json;

static class LeagueRegistrationControllerChecks
{
    public static async Task Run()
    {
        using var cancellation = new CancellationTokenSource();
        var membership = new LeagueMembership(71, 23, true, true);
        var outcomes = new (LeagueRegistrationStatus Status, int HttpStatus, string? Message)[] {
            (LeagueRegistrationStatus.Success, 200, null),
            (LeagueRegistrationStatus.AccountNotFound, 401, null),
            (LeagueRegistrationStatus.IdentityChanged, 409, "Your player identity changed. Refresh your account before joining."),
            (LeagueRegistrationStatus.VerificationRequired, 403, "Verify your Start.gg account before joining a league."),
            (LeagueRegistrationStatus.LeagueNotFound, 404, "This league is unavailable."),
            (LeagueRegistrationStatus.RegistrationClosed, 409, "This league is not accepting registrations.")
        };
        foreach (var method in new[] { "Get", "Join" })
        foreach (var outcome in outcomes)
        {
            var calls = 0;
            var service = Proxy.For<ILeagueRegistrationService>((name, args) => {
                ArgumentNullException.ThrowIfNull(args);
                Check(name == method && (int)args[0]! == 71 && (int)args[1]! == 12 && (int)args[2]! == 23,
                    "route and authenticated IDs reach the service");
                Check((CancellationToken)args[3]! == cancellation.Token, "request cancellation reaches the service");
                calls++;
                return Task.FromResult(new LeagueRegistrationResult(outcome.Status, outcome.Status == LeagueRegistrationStatus.Success ? membership : null));
            });
            var controller = new LeagueRegistrationController(service) {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim(ClaimTypes.NameIdentifier, "12"), new Claim("player_id", "23")
                ], "test")) } }
            };
            var response = method == "Get" ? await controller.Get(71, cancellation.Token) : await controller.Join(71, cancellation.Token);
            var status = response is ObjectResult body ? body.StatusCode : ((StatusCodeResult)response).StatusCode;
            Check(calls == 1 && status == outcome.HttpStatus, method + " HTTP status");
            if (outcome.Message != null)
                Check(JsonSerializer.SerializeToElement(((ObjectResult)response).Value).GetProperty("response").GetString() == outcome.Message,
                    method + " error message");
            if (outcome.Status == LeagueRegistrationStatus.Success)
            {
                var json = JsonSerializer.SerializeToElement(((ObjectResult)response).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Check(json.EnumerateObject().Select(property => property.Name).SequenceEqual(["leagueId", "playerId", "registered", "alreadyRegistered"]),
                    "membership JSON contract");
                Check(Equals(((ObjectResult)response).Value, membership), "successful membership is unchanged");
            }
        }
        Console.WriteLine("PASS league registration controller delegation, cancellation and HTTP contracts");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL league registration controller: " + name);
    }
}
