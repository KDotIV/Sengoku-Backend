using Microsoft.AspNetCore.Mvc;
using SengokuProvider.Library.Models.Events;
using Microsoft.AspNetCore.Authorization;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Events;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuProvider.Library.Services.Orgs;

namespace SengokuProvider.API.Controllers
{
    [ApiController]
    [Route("api/events/")]
    public class EventController : Controller
    {
        private readonly ILogger<EventController> _log;
        private readonly IEventOperations _eventIntakeService;
        private readonly IEventQueryService _eventQueryService;
        private readonly IOrganizerQueryService _organizerQueryService;
        private readonly CommandProcessor _commandProcessor;

        public EventController(ILogger<EventController> logger, IEventOperations eventIntakeService, IEventQueryService eventQueryService,
            IOrganizerQueryService orgQueryService, CommandProcessor command)
        {
            _log = logger;
            _eventIntakeService = eventIntakeService;
            _eventQueryService = eventQueryService;
            _commandProcessor = command;
            _organizerQueryService = orgQueryService;
        }

        [HttpPost("IntakeEventsByLocation")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> IntakeTournamentsByLocation([FromBody] IntakeEventsByLocationCommand command)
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
                var result = await _eventIntakeService.IntakeTournamentData(command);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");

            }
        }
        [HttpPost("IntakeOnlineEvents")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> IntakeOnlineEvents([FromBody] IntakeOnlineEventsCommand command)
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
                var result = await _eventIntakeService.IntakeOnlineTournamentData(command);
                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [HttpPost("IntakeNewRegion")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> IntakeNewRegion([FromBody] IntakeNewRegionByIdCommand command)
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
            return StatusCode(StatusCodes.Status501NotImplemented, "Region intake by ID is not implemented.");
        }
        [HttpPost("IntakeTournamentsByGameIds")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> IntakeTournamentsByGameIds([FromBody] IntakeEventsByGameIdCommand command)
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
                var result = await _eventIntakeService.IntakeEventsByGameId(command);
                return new OkObjectResult($"Tournaments Inserted: {result}");
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [HttpPost("LinkTournamentByEventIdCommand")]
        [Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> LinkTournamentByEventIdCommand([FromBody] LinkTournamentByEventIdCommand command)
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
                var result = await _eventIntakeService.IntakeTournamentIdData(command);
                return new OkObjectResult($"Tournaments Inserted: {result}");
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Intaking Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");

            }
        }
        [HttpGet("QueryEventsByLocation")]
        public async Task<IActionResult> QueryEventsByLocation(
            [FromQuery] string regionId,
            [FromQuery] int[] gameIds,
            [FromQuery] int perPage = 50,
            [FromQuery] string priority = "local")
        {
            if (string.IsNullOrEmpty(regionId))
            {
                _log.LogError("Invalid RegionId parameter");
                return BadRequest("RegionId must be a positive integer.");
            }
            var command = new GetTournamentsByLocationCommand
            {
                RegionId = regionId,
                PerPage = perPage,
                Priority = priority,
                GameIds = gameIds ?? new int[0]
            };

            var parsedRequest = await _commandProcessor.ParseRequest(command);
            if (parsedRequest.Response != "Success")
            {
                _log.LogError($"Request parsing failed: {parsedRequest.Response}");
                return BadRequest(parsedRequest.Response);
            }

            try
            {
                var result = await _eventQueryService.GetEventsByLocation(parsedRequest);
                if (result.Count == 0) { return Ok("There are no tournaments under that region id."); }

                return Ok(result);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Tournament Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [HttpGet("QueryRelatedRegionsById")]
        public async Task<IActionResult> QueryRelatedRegionsById([FromQuery] string regionId)
        {
            if (string.IsNullOrEmpty(regionId))
            {
                _log.LogError("Invalid RegionId parameter");
                return BadRequest("RegionId must be a positive integer.");
            }

            try
            {
                var result = await _eventQueryService.QueryRelatedRegionsById(regionId);
                if (result.Count == 0)
                {
                    return Ok("There are no related regions under that region id.");
                }

                return Ok(new { RelatedRegionsCount = result.Count, Regions = result });
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error Querying Regional Data.");
                return StatusCode(StatusCodes.Status500InternalServerError, "The request could not be completed.");
            }
        }
        [HttpGet("GetCurrentBracketQueue")]
        public Task<IActionResult> GetCurrentBracketQueueByTournamentId([FromQuery] int tournamentId)
        {
            if (tournamentId <= 0)
            {
                _log.LogError("Invalid TournamentId parameter");
                return Task.FromResult<IActionResult>(BadRequest("TournamentId must be a positive integer."));
            }

            return Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status501NotImplemented, "Bracket queue lookup is not implemented."));
        }
    }
}
