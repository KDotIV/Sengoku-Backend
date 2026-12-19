using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SengokuProvider.Library.Models.Broadcasts;
using SengokuProvider.Library.Services.Broadcasts;

namespace SengokuProvider.API.Controllers;

[ApiController, Route("api/admin/junes/operations"), Authorize(Roles = "Admin", Policy = "JunesVipAdmin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class JunesOperationsController(JunesOperationsService service) : ControllerBase
{
    private const int MaximumRequestBytes = 32768;

    [HttpGet("status")]
    public Task<IActionResult> Status(CancellationToken ct) =>
        Handle(() => service.StatusAsync(User, ct));

    [HttpGet("receipts/{requestId?}")]
    public Task<IActionResult> Receipt([FromRoute] string? requestId, CancellationToken ct) =>
        Handle(() => service.ReceiptAsync(User, requestId, ct));

    [HttpPost("commands"), ValidateAntiForgeryToken, RequestSizeLimit(MaximumRequestBytes)]
    public Task<IActionResult> Command(CancellationToken ct) =>
        Handle(async () => await service.CommandAsync(User, await Read<OperatorCommand>(ct), ct));

    [HttpPost("adjustments/preview"), ValidateAntiForgeryToken, RequestSizeLimit(MaximumRequestBytes)]
    public Task<IActionResult> Preview(CancellationToken ct) =>
        Handle(async () => await service.PreviewAsync(User, await Read<ScheduleProposal>(ct), ct));

    [HttpPost("adjustments/commit"), ValidateAntiForgeryToken, RequestSizeLimit(MaximumRequestBytes)]
    public Task<IActionResult> Commit(CancellationToken ct) =>
        Handle(async () => await service.CommitAsync(User, await Read<ScheduleCommit>(ct), ct));

    private ValueTask<T> Read<T>(CancellationToken ct) where T : class
    {
        if (Request.ContentLength > MaximumRequestBytes)
            throw new JunesOperationsException(413, "The operator request exceeds 32 KiB.");
        if (!Request.HasJsonContentType()) throw new JunesOperationsException(415, "Send a JSON document.");
        return OperatorContracts.ReadAsync<T>(Request.Body, ct);
    }

    private async Task<IActionResult> Handle<T>(Func<Task<T>> action)
    {
        try
        {
            VipAdministrator.Require(User);
            return Ok(await action());
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (JsonException) { return Problem(statusCode: 400, title: "Invalid TV operator request."); }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        {
            return Problem(statusCode: 413, title: "The operator request exceeds 32 KiB.");
        }
        catch (JunesOperationsException e) { return Problem(statusCode: e.Status, title: e.Message); }
    }
}
