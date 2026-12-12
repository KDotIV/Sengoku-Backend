using SengokuDispatcher.Library.Models.Common;
using SengokuDispatcher.Library.Models.Feeds;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Common;
using SengokuDispatcher.Library.Services.Comms;
using SengokuProvider.Library.Services.Legends;
using SengokuProvider.Library.Services.Leagues;
using SengokuDispatcher.Library.Workflows.Legends;
using Sengoku.Observability;

namespace SengokuProvider.API.Controllers
{
    [Route("api/leagues/")]
    [ApiController, Authorize, AutoValidateAntiforgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class LeagueController : Controller
    {
        private int CurrentUserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        private readonly ILogger<LeagueController> _log;
        private readonly ILegendIntakeService _legendIntakeService;
        private readonly ILegendQueryService _legendQueryService;
        private readonly ILegendsOperations _legendsOperations;
        private readonly IDiscordWebhookHandler _webhookHandler;
        private readonly CommandProcessor _commandProcessor;

        public LeagueController(ILogger<LeagueController> logger, ILegendIntakeService legendIntake, ILegendQueryService legendQuery, ILegendsOperations legendsOperations,
            IDiscordWebhookHandler webhookHandler, CommandProcessor command)
        {
            _log = logger;
            _legendIntakeService = legendIntake;
            _legendQueryService = legendQuery;
            _legendsOperations = legendsOperations;
            _webhookHandler = webhookHandler;
            _commandProcessor = command;
        }
        [Authorize(Roles = "Admin")]
        [HttpPost("SendLeaderboardUpdateMessage")]
        public async Task<IActionResult> SendLeaderboardUpdateMessage([FromBody] SendLeaderboardUpdateCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                var result = await _webhookHandler.SendLeaderboardUpdateMessage(command.WebhookUrl, command.MessageContent, command.RoleMentionIds);
                return new OkObjectResult(result);
            }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var status = ex switch
                {
                    HttpRequestException { StatusCode: { } code } when (int)code is >= 400 and <= 599 => (int)code,
                    HttpRequestException => StatusCodes.Status503ServiceUnavailable,
                    FeedConflictException => StatusCodes.Status409Conflict,
                    UnauthorizedAccessException => StatusCodes.Status403Forbidden,
                    ArgumentException => StatusCodes.Status400BadRequest,
                    _ => StatusCodes.Status500InternalServerError
                };
                _log.LogError("League notification failed ({ErrorType}, HTTP {StatusCode}).", ex.GetType().Name, status);
                return StatusCode(status, new { response = "The league request could not be completed." });
            }
        }
        [AllowAnonymous]
        [HttpGet("GetLeaderboardResultsByLeagueId")]
        public async Task<IActionResult> GetLeaderboardResultsByLeagueId([FromQuery] int[] leagueIds, [FromQuery] int topN = 3)
        {
            if (leagueIds.Length == 0 || leagueIds.Any(id => id <= 0))
                return BadRequest(new { response = "Provide positive league IDs." });
            if (topN is < 1 or > 100)
                return BadRequest(new { response = "topN must be between 1 and 100 scoring results per player and game." });
            try
            {
                List<LeaderboardData> result = await _legendQueryService.GetLeaderboardResultsByLeagueId(leagueIds, topN);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [AllowAnonymous]
        [HttpGet("GetLeagueTournamentSchedule")]
        public async Task<IActionResult> GetLeagueTournamentScheduleByLeagueId([FromQuery] int[] leagueIds)
        {
            if (leagueIds.Length == 0 || leagueIds.Any(id => id <= 0))
                return BadRequest(new { response = "Provide positive league IDs." });
            try
            {
                List<LeagueTournamentData> result = await _legendQueryService.GetLeagueTournamentScheduleByLeagueId(leagueIds);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Finding Tournament Schedule");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [Authorize(Roles = "Admin")]
        [HttpPost("AddTournamentToLeague")]
        public async Task<IActionResult> AddTournamentToLeague([FromBody] OnboardTournamentToLeagueCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                var result = await _legendIntakeService.AddTournamentToLeague(command.TournamentIds, command.LeagueId);
                return new OkObjectResult(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });

            }
        }
        [AllowAnonymous]
        [HttpGet("{leagueId:int}/standings")]
        public async Task<IActionResult> GetStandings(int leagueId, [FromServices] ILeagueScoringService scoring, CancellationToken ct)
        {
            try
            {
                var result = await scoring.GetAsync(leagueId, ct);
                return result == null ? NotFound(new { response = "This league does not exist." }) : Ok(result);
            }
            catch (ArgumentException error) { return BadRequest(new { response = error.Message }); }
            catch (LeagueScoringNotFoundException error) { return NotFound(new { response = error.Message }); }
            catch (LeagueScoringUnavailableException error)
            {
                _log.LogWarning(error, "League standings read unavailable for league {LeagueId}", leagueId);
                return StatusCode(503, new { response = error.Message });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                _log.LogError(error, "League standings read failed for league {LeagueId}", leagueId);
                return StatusCode(500, new { response = "The league standings could not be read." });
            }
        }
        [Authorize(Roles = "Admin", Policy = "LeagueScoringAdmin"), ValidateAntiForgeryToken]
        [HttpPut("UpdateLeaderboardStandingsLeague")]
        public async Task<IActionResult> UpdateLeaderboardStandingsByLeagueId([FromBody] UpdateLeaderboardStandingsByLeague command)
        {
            if (!LeagueScoringAdministrator.TryResolve(User, out var administratorId)) return Unauthorized();

            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                OperationLog.Event("LeagueScoring.Request", ("ActorUserId", administratorId), ("LeagueCount", command.LeagueIds.Distinct().Count()));
                var result = await _legendIntakeService.UpdateLeaderboardStandingsByLeagueId(command.LeagueIds, HttpContext.RequestAborted);
                return new OkObjectResult(result);
            }
            catch (ArgumentException error) { return BadRequest(new { response = error.Message }); }
            catch (LeagueScoringNotFoundException error) { return NotFound(new { response = error.Message }); }
            catch (LeagueScoringConflictException error)
            {
                _log.LogWarning(error, "League scoring publication rejected");
                return Conflict(new { response = error.Message });
            }
            catch (LeagueScoringUnavailableException error)
            {
                _log.LogWarning(error, "League scoring publication unavailable");
                return StatusCode(503, new { response = error.Message });
            }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Updating Leaderboard");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("AddPlayerToLeague")]
        public async Task<IActionResult> AddPlayerToLeague([FromBody] OnboardPlayerToLeagueCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                var result = await _legendIntakeService.AddPlayerToLeague(command.PlayerIds, command.LeagueId);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        // The old operation created another password account after adding membership.
        // Keep an explicit, side-effect-free retirement response for old clients.
        [HttpPost("RegisterUserToLeague")]
        public IActionResult AddUserToLeague() => StatusCode(StatusCodes.Status410Gone, new {
            response = "This registration route is retired. Verify Start.gg and use POST /api/leagues/{leagueId}/registration with your signed-in account."
        });
        [Authorize(Roles = "Admin")]
        [HttpPost("OnboardTournamentStandingstoLeague")]
        public async Task<IActionResult> OnboardTournamentStandingstoLeague([FromBody] OnboardTournamentStandingstoLeague command)
        {
            if (command == null)
            {
                _log.LogError("Command was null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }
            try
            {
                var results = await _legendsOperations.IntakeTournamentStandingsByEventLink(command.TournamentLinks, command.EventLinkSlug, command.GameIds, command.LeagueId, command.Open);
                return Ok(results);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [AllowAnonymous]
        [HttpGet("GetLeaguesByOrgId")]
        public async Task<IActionResult> GetLeaguesByOrgId([FromQuery] int orgId)
        {
            var command = new GetLeaderboardsByOrgCommand { OrgId = orgId };
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                var result = await _legendQueryService.GetLeaderboardsByOrgId(command.OrgId);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Leaderboard Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [AllowAnonymous]
        [HttpGet("GetLeaguesByLeagueIds")]
        public async Task<IActionResult> GetLeaguesByLeagueIds([FromQuery] int[] leagueIds)
        {
            try
            {
                var result = await _legendQueryService.GetLeagueByLeagueIds(leagueIds);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying League Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [Authorize(Roles = "Admin")]
        [HttpPost("CreateLeagueByOrg")]
        public async Task<IActionResult> CreateLeagueByOrg([FromBody] CreateLeagueByOrgCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                LeagueByOrgResults result = await _legendIntakeService.InsertNewLeagueByOrg(command.OrgId, command.LeagueName, command.StartDate, command.EndDate, command.GameId, command.Description);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Leaderboard Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [HttpPost("CreateNewRunnerBoard")]
        public async Task<IActionResult> CreateNewRunnerBoard([FromBody] CreateNewRunnerBoardCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            if (command.UserId != CurrentUserId) return Forbid();
            // No organization-membership role model exists for this legacy board.
            if (command.OrgId < 0) return BadRequest(new { response = "Organization ID cannot be negative." });
            if (command.OrgId != 0 && !User.IsInRole("Admin")) return Forbid();
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }
            try
            {
                var result = await _legendsOperations.CreateNewRunnerBoard(command.TournamentIds, CurrentUserId, User.Identity!.Name!, command.OrgId, command.OrgName);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Adding Bracket check IDs");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [HttpGet("GetCurrentRunnerBoard")]
        public async Task<IActionResult> GetCurrentRunnerBoard([FromQuery] int? userId)
        {
            if (userId.HasValue && userId.Value != CurrentUserId) return Forbid();
            try
            {
                List<TournamentBoardResult> result = await _legendQueryService.GetCurrentRunnerBoard(CurrentUserId);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Retrieving RunnerBoard");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [HttpPut("AddTournamentToRunnerBoard")]
        public async Task<IActionResult> AddTournamentToRunnerBoard([FromBody] AddTournamentToRunnerBoardCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command is null");
                return new BadRequestObjectResult("Command cannot be null.") { StatusCode = StatusCodes.Status400BadRequest };
            }
            if (command.UserId != CurrentUserId) return Forbid();
            // No organization-membership role model exists for this legacy board.
            if (command.OrgId < 0) return BadRequest(new { response = "Organization ID cannot be negative." });
            if (command.OrgId != 0 && !User.IsInRole("Admin")) return Forbid();
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }
            try
            {
                var result = await _legendIntakeService.AddTournamentsToRunnerBoard(CurrentUserId, command.OrgId, command.TournamentIds);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Adding Tournament to RunnerBoard");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [AllowAnonymous]
        [HttpGet("GetAvailableLeagues")]
        public async Task<IActionResult> GetAvailableLeagues()
        {
            try
            {
                var result = await _legendQueryService.GetAvailableLeagues();
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Fetching League Data.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
        [HttpPost("AddLeagueToUser")]
        public async Task<IActionResult> AddLeagueToUser([FromQuery] int leagueId, [FromQuery] int? userId)
        {
            if (userId.HasValue && userId.Value != CurrentUserId) return Forbid();
            if (leagueId <= 0) return BadRequest(new { response = "A positive league ID is required." });
            try
            {
                bool result = await _legendsOperations.AddLeagueToUser(leagueId, CurrentUserId);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Registering League to User.");
                return StatusCode(500, new { response = "The league request could not be completed." });
            }
        }
    }
}
