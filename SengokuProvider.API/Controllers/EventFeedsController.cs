using SengokuDispatcher.Library.Models.Feeds;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SengokuDispatcher.Library.Services.Feeds;
using SengokuProvider.Library.Models.Feeds;
using SengokuProvider.Library.Services.Events;
using System.Security.Claims;
using SengokuProvider.Library.Services.Users;

namespace SengokuProvider.API.Controllers;

[ApiController, Authorize, Route("api/event-feeds")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class EventFeedsController(IEventFeedStore store, IEventFeedQueryService events, IDiscordFeedConnection discord, IDiscordWebhookConnection webhookConnection, IConfiguration config, ILogger<EventFeedsController> log) : ControllerBase
{
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!, System.Globalization.CultureInfo.InvariantCulture);

    [Authorize(Roles = "Admin"), HttpGet("major-calendar")]
    public Task<IActionResult> MajorCalendar([FromServices] EventFeedStore calendar, CancellationToken ct) =>
        Handle(async () => Ok(await calendar.MajorCalendar(ct)));

    [Authorize(Roles = "Admin"), HttpPost("major-calendar"), ValidateAntiForgeryToken]
    public Task<IActionResult> CreateMajor([FromServices] EventFeedStore calendar, MajorCalendarEdition edition, CancellationToken ct) =>
        Handle(async () => Ok(new { id = await calendar.SaveMajor(UserId, null, edition, ct) }));

    [Authorize(Roles = "Admin"), HttpPut("major-calendar/{id:int}"), ValidateAntiForgeryToken]
    public Task<IActionResult> EditMajor(int id, [FromServices] EventFeedStore calendar, MajorCalendarEdition edition, CancellationToken ct) =>
        Handle(async () => Ok(new { id = await calendar.SaveMajor(UserId, id, edition, ct) }));

    [HttpGet("options")]
    public Task<IActionResult> Options(CancellationToken ct) => Handle(async () => {
        var catalogue = await store.Options(ct);

        return Ok(new { catalogue.Games, catalogue.Regions, catalogue.Schedules,
            supportedProviders = new[] { "Discord" },
            discordConnectionAvailable = discord.Enabled,
            discordWebhookConnectionAvailable = true,
            deliveryEnabled = config.GetValue<bool>("EventFeeds:DeliveryEnabled") });
    });

    [HttpPost("subscriptions/{id:guid}/discord/connect"), ValidateAntiForgeryToken, EnableRateLimiting("account-entry")]
    public Task<IActionResult> ConnectDiscord(Guid id, CancellationToken ct) => Handle(async () => {
        if (!discord.Enabled) return Problem("Discord connection is not configured.", statusCode: 503);

        var session = Request.Cookies[SessionAuthenticationHandler.CookieName];
        if (session == null) return Unauthorized();

        return Ok(new { authorizationUrl = await discord.Begin(UserId, id, session, ct) });
    });

    [HttpPost("discord/webhook"), ValidateAntiForgeryToken, EnableRateLimiting("account-entry")]
    public Task<IActionResult> ConnectWebhook(ConnectDiscordWebhookRequest request, CancellationToken ct) => Handle(async () => {
        var feed = await webhookConnection.Connect(UserId, request, ct);

        return feed == null ? NotFound() : Ok(feed);
    });

    [HttpGet("discord/callback"), EnableRateLimiting("account-entry")]
    public Task<IActionResult> DiscordCallback(string? state, string? code, string? error, CancellationToken ct) => Handle(async () => {
        if (!discord.Enabled) return Problem("Discord connection is not configured.", statusCode: 503);

        var session = Request.Cookies[SessionAuthenticationHandler.CookieName];
        if (session == null) return Unauthorized();

        return Ok(await discord.Complete(UserId, session, state, code, error, ct));
    });

    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct) => Handle(async () => Ok(await store.List(UserId, ct)));

    [HttpGet("{id:guid}")]
    public Task<IActionResult> Get(Guid id, CancellationToken ct) => Handle(async () => {
        var feed = await store.Get(UserId, id, ct); return feed == null ? NotFound() : Ok(feed);
    });

    [Authorize(Roles = "Admin"), HttpGet("subscriptions/{id:guid}/deliveries")]
    public Task<IActionResult> History(Guid id, CancellationToken ct) => Handle(async () => 
    {
        var identifiers = User.FindAll(ClaimTypes.NameIdentifier).ToArray();
        if (User.Identity?.IsAuthenticated != true || identifiers.Length != 1 ||
            !int.TryParse(identifiers[0].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var userId) || userId <= 0)
            return Unauthorized();
        if (await store.GetSubscription(userId, id, ct) == null) return NotFound();
        return Ok(await store.History(userId, id, ct));
    });

    [HttpPost("preview"), ValidateAntiForgeryToken, EnableRateLimiting("account-entry")]
    public Task<IActionResult> Preview(EventFeedFilter filter, CancellationToken ct) => Handle(async () =>
        Ok(await events.GetUpcomingFeedEvents(filter, DateTime.UtcNow, ct)));

    [Authorize(Roles = "Admin")]
    [HttpPost("create"), ValidateAntiForgeryToken, EnableRateLimiting("account-entry")]
    public Task<IActionResult> Create(SaveEventFeedRequest request, CancellationToken ct) => Handle(async () => 
    {
        var feed = await store.Save(UserId, null, request, ct);
        return CreatedAtAction(nameof(Get), new { id = feed!.Id }, feed);
    });

    [Authorize(Roles = "Admin")]
    [HttpPut("{id:guid}"), ValidateAntiForgeryToken, EnableRateLimiting("account-entry")]
    public Task<IActionResult> Update(Guid id, SaveEventFeedRequest request, CancellationToken ct) => Handle(async () => {
        var feed = await store.Save(UserId, id, request, ct); return feed == null ? NotFound() : Ok(feed);
    });

    [Authorize(Roles = "Admin")]
    [HttpDelete("{id:guid}"), ValidateAntiForgeryToken]
    public Task<IActionResult> Delete(Guid id, CancellationToken ct) => Handle(async () =>
        await store.Delete(UserId, id, ct) ? NoContent() : NotFound());

    [HttpPost("{id:guid}/subscriptions"), ValidateAntiForgeryToken, EnableRateLimiting("account-entry")]
    public Task<IActionResult> Subscribe(Guid id, SubscribeEventFeedRequest request, CancellationToken ct) => Handle(async () => {
        var subscription = await store.Subscribe(UserId, id, request.Provider, ct);
        return subscription == null ? NotFound() : Ok(subscription);
    });

    [HttpGet("subscriptions")]
    public Task<IActionResult> Subscriptions(CancellationToken ct) => Handle(async () => Ok(await store.Subscriptions(UserId, ct)));

    [HttpGet("subscriptions/{id:guid}")]
    public Task<IActionResult> Subscription(Guid id, CancellationToken ct) => Handle(async () => {
        var subscription = await store.GetSubscription(UserId,id,ct);
        return subscription == null ? NotFound() : Ok(subscription);
    });

    [HttpDelete("subscriptions/{id:guid}"), ValidateAntiForgeryToken]
    public Task<IActionResult> Unsubscribe(Guid id, CancellationToken ct) => Handle(async () =>
        await store.Unsubscribe(UserId,id,ct) ? NoContent() : NotFound());

    private async Task<IActionResult> Handle(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (ArgumentException ex) { return BadRequest(new { response = ex.Message }); }
        catch (FeedConflictException ex) { return Conflict(new { response = ex.Message }); }
        catch (HttpRequestException ex)
        {
            var status = (int?)ex.StatusCode;
            return Problem("Dispatcher communication is unavailable.", statusCode: status is >= 400 and <= 599 ? status : 503);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogError("Event feed request failed ({ErrorType}).", ex.GetType().Name);
            return Problem("Unable to process the event feed request.");
        }
    }
}
