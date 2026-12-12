using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SengokuDispatcher.Library.Services.Remote;

namespace SengokuProvider.API.Controllers;

[ApiController, Route("api/exclusights"), Authorize(Roles = "Admin")]
public sealed class ExclusiveInsightsController(DispatcherClient dispatcher) : ControllerBase
{
    [HttpPost("AddDiscordServerListener")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> AddDiscordServerListener(CancellationToken ct) => Forward(HttpMethod.Post, "AddDiscordServerListener", ct);

    [HttpGet("GetDiscordGuilds")]
    public Task<IActionResult> GetDiscordGuilds(CancellationToken ct) => Forward(HttpMethod.Get, "GetDiscordGuilds", ct);

    [HttpGet("GetRolesByGuildId")]
    public Task<IActionResult> GetRolesByGuildId(CancellationToken ct) => Forward(HttpMethod.Get, "GetRolesByGuildId", ct);

    [HttpPost("GetCustomersReportByGuildId")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> GetCustomersReportByGuildId(CancellationToken ct) => Forward(HttpMethod.Post, "GetCustomersReportByGuildId", ct);

    private async Task<IActionResult> Forward(HttpMethod method, string action, CancellationToken ct)
    {
        try
        {
            using var response = await dispatcher.Send(method, "internal/exclusights/" + action + Request.QueryString, null, ct);
            if (!response.IsSuccessStatusCode) return await ForwardError(response, ct);
            return new ContentResult
            {
                StatusCode = (int)response.StatusCode,
                ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json",
                Content = await response.Content.ReadAsStringAsync(ct)
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return Problem("Dispatcher communication is unavailable.", statusCode: 503);
        }
    }

    private async Task<IActionResult> ForwardError(HttpResponseMessage response, CancellationToken ct)
    {
        // Preserve the JSON contract without serving gateway error pages under Provider's origin.
        var status = (int)response.StatusCode;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                return new JsonResult(error) { StatusCode = status, ContentType = mediaType };
            }
            catch (JsonException) { }
            catch (InvalidOperationException ex) when (ex.InnerException is ArgumentException) { } // invalid charset
        }
        return Problem("Dispatcher communication is unavailable.", statusCode: status);
    }
}
