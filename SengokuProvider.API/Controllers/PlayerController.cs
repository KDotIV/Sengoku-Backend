using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Newtonsoft.Json;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Players;
using SengokuDispatcher.Library.Workflows.Players;

namespace SengokuProvider.API.Controllers
{
    [ApiController]
    [Route("api/players/")]
    public class PlayerController : Controller
    {
        private readonly ILogger<PlayerController> _log;
        private readonly IPlayerOperations _playerOpService;
        private readonly IPlayerQueryService _playerQueryService;
        private readonly CommandProcessor _commandProcessor;

        public PlayerController(ILogger<PlayerController> logger, IPlayerOperations intakeService, IPlayerQueryService queryService,
            CommandProcessor commandProcessor)
        {
            _log = logger;
            _playerOpService = intakeService;
            _playerQueryService = queryService;
            _commandProcessor = commandProcessor;
        }
        [Authorize, ValidateAntiForgeryToken, EnableRateLimiting("bracket-runner")]
        [HttpPost("BracketRunner/Lookup")]
        public async Task<IActionResult> LookupBracket([FromBody] BracketLookupRequest request,
            [FromServices] IBracketRunnerService brackets, CancellationToken ct)
        {
            try { return Ok(await brackets.Lookup(request, ct)); }
            catch (ArgumentException ex) { return BadRequest(new { response=ex.Message }); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log.LogWarning(ex,"Bracket player lookup failed"); return StatusCode(503,new { response="Start.gg lookup is temporarily unavailable." }); }
        }
        [Authorize, ValidateAntiForgeryToken, EnableRateLimiting("bracket-runner")]
        [HttpPost("BracketRunner/Snapshots")]
        public async Task<IActionResult> RefreshBracketSnapshot([FromBody] BracketSnapshotRequest request,
            [FromServices] IBracketRunnerService brackets, CancellationToken ct)
        {
            try
            {
                var result=await brackets.Refresh(request,ct);
                if (result.Outcome == "Cooldown")
                {
                    Response.Headers.RetryAfter=Math.Max(1,(int)Math.Ceiling((result.RefreshAllowedAt-DateTimeOffset.UtcNow)?.TotalSeconds ?? 60)).ToString();
                    return StatusCode(429,result);
                }
                return result.Outcome == "Refreshing" ? Accepted(result) : result.Snapshot == null ? StatusCode(503,result) : Ok(result);
            }
            catch (ArgumentException ex) { return BadRequest(new { response=ex.Message }); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log.LogError(ex,"Bracket snapshot request failed"); return StatusCode(503,new { response="Bracket snapshots are temporarily unavailable." }); }
        }
        [AllowAnonymous]
        [HttpGet("BracketRunner/Snapshots/{watchId:guid}")]
        public async Task<IActionResult> GetBracketSnapshot(Guid watchId, [FromServices] IBracketRunnerService brackets, CancellationToken ct)
        {
            try
            {
                var result=await brackets.Get(watchId,ct);
                return result == null ? NotFound() : Ok(result);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log.LogError(ex,"Bracket snapshot read failed"); return StatusCode(503,new { response="Bracket snapshots are temporarily unavailable." }); }
        }
        [HttpGet("GetRegisteredPlayersByTournamentId")]
        public async Task<IActionResult> GetRegisteredPlayersByTournamentId([FromQuery] int[] tournamentLinks)
        {
            if (tournamentLinks == null || tournamentLinks.Length == 0) return BadRequest("Tournament Request cannot be null");
            try
            {
                var result = await _playerQueryService.GetRegisteredPlayersByTournamentId(tournamentLinks);
                if (result.Count == 0)
                {
                    return new ObjectResult($"No PlayerData found") { StatusCode = StatusCodes.Status404NotFound };
                }
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Player Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");

            }
        }
        [HttpPost("IntakePlayersByTournament")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> IntakePlayersByTournament([FromBody] IntakePlayersByTournamentCommand command)
        {
            if (command == null)
            {
                _log.LogError("Command cannot be empty or null");
                return new BadRequestObjectResult("Command cannot be null") { StatusCode = StatusCodes.Status400BadRequest };
            }

            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }

            try
            {
                var result = await _playerOpService.IntakePlayerData(command.TournamentLink);
                if (result == 0) { return new OkObjectResult($"No New Standings to Add for Tournament: {command.TournamentLink}"); }
                if (result > 0) { return new OkObjectResult($"{result} Successful Player Stadings Added"); }
                else { return new ObjectResult($"Failed to Intake Player with TournamentLink: {command.TournamentLink}"); }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Player Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");

            }
        }
        [HttpPost("OnboardPreviousTournamentDataByPlayer")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> OnboardPreviousTournamentDataByPlayer([FromBody] OnboardPlayerDataCommand command)
        {
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }
            try
            {
                var result = await _playerOpService.OnboardPreviousTournamentData(command);
                return new OkObjectResult($"Total Successful Tournament Data Inserted: {result}");
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [HttpPost("GetPlayerStandings")]
        public async Task<IActionResult> GetPlayerStandingsByPlayerId([FromBody] GetPlayerStandingsCommand command)
        {
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }
            try
            {
                var result = await _playerQueryService.GetPlayerStandingResults(parsedRequest);
                if (result.Count == 0)
                {
                    return new ObjectResult($"No Standings exist for this Player") { StatusCode = StatusCodes.Status404NotFound };
                }
                var resultJson = JsonConvert.SerializeObject(result);
                return new OkObjectResult($"{resultJson}");
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [HttpGet("GetTournamentCardsByPlayerIDs")]
        public async Task<IActionResult> GetTournamentCardsByPlayerIDs([FromQuery] int[] playerIds)
        {
            if (playerIds.Length < 1) return new OkObjectResult("Must have at least 1 playerId to get Tournament Cards");

            try
            {
                var result = await _playerQueryService.GetTournamentCardsByPlayerIDs(playerIds);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [Authorize]
        [HttpGet("BracketProcessing/{operationId:guid}")]
        public async Task<IActionResult> GetBracketProcessingStatus(Guid operationId)
        {
            if (!int.TryParse(User.FindFirstValue("player_id"), out var owner)) return NotFound();
            var result = await _playerOpService.GetBracketProcessingStatus(operationId, owner);
            return result == null ? NotFound() : Ok(result);
        }
        [Authorize, ValidateAntiForgeryToken]
        [HttpPost("BracketProcessing/{operationId:guid}/Retry")]
        public async Task<IActionResult> RetryBracketProcessing(Guid operationId, [FromServices] SengokuProvider.Library.Services.Users.StartggOAuthService oauth, CancellationToken cancellationToken)
        {
            if (!int.TryParse(User.FindFirstValue("player_id"), out var owner) || await _playerOpService.GetBracketProcessingStatus(operationId, owner) == null) return NotFound();
            if (await oauth.GetLink(int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), cancellationToken) == null)
                return StatusCode(403, new { response = "Verify your Start.gg account before retrying a bracket import." });
            var result = await _playerOpService.RetryBracketProcessing(operationId, owner);
            if (result == null) return NotFound();
            return result.Status == "Pending" ? AcceptedAtAction(nameof(GetBracketProcessingStatus), new { operationId }, result) : Ok(result);
        }
        [Authorize]
        [ValidateAntiForgeryToken]
        [HttpPost("OnboardBracketPathByBracketSlug")]
        public async Task<IActionResult> OnboardBracketPathByBracketSlug([FromBody] OnboardBracketPathByBracketSlug command, [FromServices] SengokuProvider.Library.Services.Users.StartggOAuthService oauth, CancellationToken cancellationToken)
        {
            if (command == null || command.PlayerId.ToString() != User.FindFirstValue("player_id")) return Forbid();
            if (await oauth.GetLink(int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), cancellationToken) == null)
                return StatusCode(403, new { response = "Verify your Start.gg account before importing a bracket." });
            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return new BadRequestObjectResult(parsedRequest.Response);
            }
            try
            {
                var result = await _playerOpService.OnboardBracketPathByBracketSlug(command.BracketSlug, command.PlayerId);
                if (result.Status == "Pending")
                    return AcceptedAtAction(nameof(GetBracketProcessingStatus), new { operationId = result.OperationId }, result);
                if (result.Status is "Failed" or "Expired" || result.Response.StartsWith("FAILED:", StringComparison.Ordinal))
                    return BadRequest(result);
                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Tournament Data.");
                return StatusCode(500, new { response = "Bracket import failed. Please try again later." });
            }
        }
        [HttpGet("GetBracketPathByPlayerId")]
        public async Task<IActionResult> GetBracketPathByPlayerId([FromQuery] int playerId)
        {
            try
            {
                var result = await _playerQueryService.GetBracketPathByPlayerId(playerId);

                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Bracket Path Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [AllowAnonymous]
        [HttpGet("GetBracketPathByPlayerName")]
        public async Task<IActionResult> GetBracketPathByPlayerName([FromQuery] string playerName)
        {
            try { return Ok(await _playerQueryService.GetBracketPathByPlayerName(playerName)); }
            catch (ArgumentException ex) { return BadRequest(new { response = ex.Message }); }
        }
        [AllowAnonymous]
        [HttpGet("GetBracketPathByTournamentSlug")]
        public async Task<IActionResult> GetBracketPathByTournamentSlug([FromQuery] string tournamentSlug)
        {
            try { return Ok(await _playerQueryService.GetBracketPathByTournamentSlug(tournamentSlug)); }

            catch (ArgumentException ex) { return BadRequest(new { response = ex.Message }); }
        }
        [HttpGet("GetBracketPathByPlayerIds")]
        public async Task<IActionResult> GetBracketPathByPlayerIds([FromQuery] int[] playerIds)
        {
            try
            {
                var results = await _playerQueryService.GetBracketPathByPlayerIds(playerIds);
                return Ok(results);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error querying bracket paths for multiple players.");
                return StatusCode(StatusCodes.Status500InternalServerError, "Error querying bracket paths.");
            }
        }
    }
}
