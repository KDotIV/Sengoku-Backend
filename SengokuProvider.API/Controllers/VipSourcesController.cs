using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SengokuProvider.Library.Models.Broadcasts;
using SengokuProvider.Library.Services.Broadcasts;

namespace SengokuProvider.API.Controllers;

[ApiController, Route("api/admin/vip-sources"), Authorize(Roles = "Admin", Policy = "JunesVipAdmin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VipSourcesController(VipAdminService service) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct) => Handle(async () => Ok(await service.ListAsync(User, ct)));

    [HttpPut("{key}"), ValidateAntiForgeryToken, RequestSizeLimit(32768)]
    public Task<IActionResult> Save(string key, VipSourceDefinition source, CancellationToken ct) =>
        Handle(async () => Ok(await service.SaveAsync(User, key, source, HttpContext.TraceIdentifier, ct)));

    private async Task<IActionResult> Handle(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (ArgumentException error) { return Problem(statusCode: 400, title: error.Message); }
        catch (JunesVipException error) { return Problem(statusCode: error.StatusCode, title: error.Message); }
    }
}
