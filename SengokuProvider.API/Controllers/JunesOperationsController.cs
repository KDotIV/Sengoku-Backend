using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Models.Broadcasts;
using SengokuProvider.Library.Services.Broadcasts;

namespace SengokuProvider.API.Controllers;

[ApiController, Route("api/admin/junes/operations"), Authorize(Roles = "Admin", Policy = "JunesVipAdmin")]
[Authorize(Policy = AccountAuthenticationConfiguration.OperatorOriginPolicy)]
[EnableCors(AccountAuthenticationConfiguration.OperatorOriginPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class JunesOperationsController(JunesOperationsService service) : ControllerBase
{
    private const int MaximumRequestBytes = 32768;

    [HttpGet("status")]
    public Task<IActionResult> Status(CancellationToken ct) =>
        Handle(() => service.StatusAsync(User, ct));

    [HttpGet("active-networks")]
    public Task<IActionResult> ActiveNetworks(CancellationToken ct) =>
        Handle(() =>
        {
            if (Request.QueryString.HasValue || HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
                throw new JunesOperationsException(400, "This read accepts no parameters or body.");
            return service.ActiveNetworksAsync(User, ct);
        });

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
            throw new BadHttpRequestException("The operator request exceeds 32 KiB.", StatusCodes.Status413PayloadTooLarge);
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
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // Kestrel cannot drain an over-limit body. Prevent the next HTTP/1 request
            // from racing teardown of this connection. HTTP/2 and HTTP/3 use separate streams.
            if (HttpProtocol.IsHttp11(Request.Protocol) || HttpProtocol.IsHttp10(Request.Protocol))
                Response.Headers.Connection = "close";
            return Problem(statusCode: e.StatusCode, title: "The operator request exceeds 32 KiB.");
        }
        catch (JunesOperationsException e) { return Problem(statusCode: e.Status, title: e.Message); }
    }
}
