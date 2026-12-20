using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SengokuDispatcher.Library.Configurations;
using SengokuDispatcher.Library.Models.Feeds;
using SengokuDispatcher.Library.Services.Common.Interfaces;
using SengokuDispatcher.Library.Services.Feeds;
using SengokuDispatcher.Library.Services.Remote;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuProvider.Library.Configurations;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Models.Orgs;
using SengokuProvider.Library.Services.Orgs;
using SengokuProvider.Library.Workflows.Orgs;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Leagues;
using SengokuProvider.Library.Services.Legends;
using SengokuDispatcher.Library.Workflows.Legends;
using SengokuDispatcher.Library.Services.Comms;

static class ProviderBoundaryChecks
{
    public static async Task Run()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:AlexandriaConnectionString"] = "Host=localhost;Database=unused;Username=unused";
        builder.Configuration["GraphQLSettings:Endpoint"] = "https://example.test/graphql";
        builder.Configuration["Dispatcher:BaseUrl"] = "https://dispatcher.example.test";
        builder.Configuration["Dispatcher:ApiKey"] = new string('k', 32);
        // Even copied background settings must not start communications inside Provider.
        builder.Configuration["Dispatcher:ServiceBusEnabled"] = "true";
        builder.Configuration["Dispatcher:DiscordEnabled"] = "true";
        builder.Configuration["EventFeeds:DeliveryEnabled"] = "true";
        builder.AddAccountAuthentication(builder.Configuration["ConnectionStrings:AlexandriaConnectionString"]!);
        builder.AddDispatcher(backgroundHost: false);
        builder.AddEventFeeds(backgroundHost: false);
        await using var services = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = services.CreateAsyncScope();
        Check(scope.ServiceProvider.GetRequiredService<IAzureBusApiService>() is RemoteBusApiService, "Provider uses a remote publisher");
        Check(scope.ServiceProvider.GetRequiredService<IDiscordFeedConnection>() is RemoteDiscordFeedConnection, "Provider delegates Discord OAuth");
        Check(scope.ServiceProvider.GetRequiredService<IDiscordWebhookConnection>() is RemoteDiscordWebhookConnection, "Provider delegates webhook verification");
        Check(scope.ServiceProvider.GetService<ServiceBusClient>() == null && scope.ServiceProvider.GetService<IEventFeedDispatcher>() == null, "Provider has no broker or delivery worker");
        _ = scope.ServiceProvider.GetRequiredService<IEventOperations>();

        var transport = new Transport();
        using var http = new HttpClient(transport);
        var client = new DispatcherClient(http, builder.Configuration, builder.Environment);
        var publisher = new RemoteBusApiService(client);
        Check(await publisher.SendBatchAsync("events", "{\"Command\":{}}"), "private publish acknowledgement");
        Check(transport.Path == "/internal/messages" && transport.Key == new string('k', 32), "private endpoint and server credential");
        using var body = JsonDocument.Parse(transport.Body!);
        Check(body.RootElement.GetProperty("queueName").GetString() == "events", "queue contract preserved");
        transport.Status = HttpStatusCode.Conflict;
        try
        {
            await client.Post<bool>("internal/discord/connect-webhook", new { });
            throw new Exception("Missing conflict translation");
        }
        catch (FeedConflictException ex) { Check(ex.Message == "Version changed.", "Dispatcher conflict message preserved"); }
        Check(transport.Calls == 2, "communication requests are not automatically retried");
        await CheckDispatcherFailures(transport, client, publisher);

        int accepted = 0;
        var middleware = new DispatcherAccessMiddleware(_ => { accepted++; return Task.CompletedTask; }, builder.Configuration, NullLogger<DispatcherAccessMiddleware>.Instance);
        var rejected = new DefaultHttpContext();
        rejected.Response.Body = new MemoryStream();
        rejected.Request.Path = "/internal/messages";
        await middleware.InvokeAsync(rejected);
        Check(rejected.Response.StatusCode == 401 && accepted == 0, "browser requests cannot access internal controls");
        var allowed = new DefaultHttpContext();
        allowed.Request.Path = "/internal/messages";
        allowed.Request.Headers["X-Dispatcher-Key"] = new string('k', 32);
        await middleware.InvokeAsync(allowed);
        Check(accepted == 1, "authenticated service request accepted");
        foreach (var path in new[] { "/internal/messages", "/internal/exclusights/AddDiscordServerListener", "/internal/exclusights/GetCustomersReportByGuildId" })
        {
            foreach (var key in new[] { "", "incorrect-key" })
            {
                using var output = new MemoryStream();
                var context = new DefaultHttpContext();
                context.Request.Path = path;
                context.Request.Method = "POST";
                context.Request.Headers.Cookie = "__Host-sengoku-session=browser-cookie";
                if (key.Length > 0) context.Request.Headers["X-Dispatcher-Key"] = key;
                context.Response.Body = output;
                await middleware.InvokeAsync(context);
                Check(context.Response.StatusCode == 401 && accepted == 1, "cookies/wrong keys never authenticate internal POSTs");
            }
            var contextWithKey = new DefaultHttpContext();
            contextWithKey.Request.Path = path;
            contextWithKey.Request.Method = "POST";
            contextWithKey.Request.Headers["X-Dispatcher-Key"] = new string('k', 32);
            await middleware.InvokeAsync(contextWithKey);
            Check(accepted == 2, "service POST requires no browser CSRF token");
            accepted = 1;
        }
        var roleReads = 0;
        var socket = BoundaryServiceProxy.For<SengokuDispatcher.Library.DiscordServices.ISocketEngine>((method, _) => {
            Check(method?.Name == "GetRolesForConnectedGuild", "GET roles must not start/backfill the Discord socket");
            roleReads++;
            return Array.Empty<SengokuDispatcher.Library.DiscordModels.DiscordRoleData>();
        });
        var manager = new SengokuDispatcher.Library.DiscordServices.EventListenerManager(
            NullLogger<SengokuDispatcher.Library.DiscordServices.EventListenerManager>.Instance, socket, null!);
        Check((await manager.GetGuildRoles(123)).Count == 0 && roleReads == 1, "Discord roles are read-only");

        Check(typeof(SengokuProvider.API.Controllers.EventFeedsController).Assembly.GetName().Name == "SengokuProvider.API", "frontend feed routes remain Provider-owned");
        Check(!typeof(SengokuDispatcher.API.Controllers.CommunicationController).Assembly.GetTypes().Any(t => t.Name == "EventFeedsController" || t.Name == "PlayerController"), "Dispatcher has no frontend feed/player controllers");
        Console.WriteLine("PASS Provider frontend ownership, remote communications, private authentication and no automatic send retries");
        await CheckHttpSecurity();
        await VipAdminProxyChecks.Run();
        await JunesOperationsChecks.Run();
    }

    private static async Task CheckDispatcherFailures(Transport transport, DispatcherClient client, RemoteBusApiService publisher)
    {
        foreach (var (status, mediaType, payload) in new[] {
            (HttpStatusCode.ServiceUnavailable, "text/html", "<html>private-gateway-details</html>"),
            (HttpStatusCode.BadGateway, "text/plain", "private-gateway-details"),
            (HttpStatusCode.GatewayTimeout, "application/json", "{\"message\":\"private-gateway-details"),
            (HttpStatusCode.TooManyRequests, "application/json", ""),
            (HttpStatusCode.Unauthorized, "application/json", "{\"message\":\"private-gateway-details\"}")
        })
        {
            transport.Status = status;
            transport.Reply = () => new StringContent(payload, Encoding.UTF8, mediaType);
            var before = transport.Calls;
            try
            {
                await publisher.SendBatchAsync("players", "{\"Command\":{}}");
                throw new Exception("Dispatcher failure became a publish acknowledgement");
            }
            catch (HttpRequestException ex)
            {
                Check(ex.StatusCode == status && !ex.ToString().Contains("private-gateway-details"),
                    "Publisher retains the HTTP status without disclosing the error body");
            }
            Check(transport.Calls == before + 1 && transport.Path == "/internal/messages", "Ambiguous publication is never retried");
        }
        transport.Status = HttpStatusCode.NotFound;
        transport.Reply = () => new StringContent("<html>missing</html>", Encoding.UTF8, "text/html");
        Check(await client.Post<string>("internal/discord/connect-webhook", new { }) == null, "404 keeps the missing-result contract");
        transport.Status = HttpStatusCode.OK;
        try
        {
            await publisher.SendBatchAsync("players", "{}");
            throw new Exception("Malformed successful response became an acknowledgement");
        }
        catch (JsonException) { }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await client.Post<bool>("internal/messages", new { }, cancellation.Token);
            throw new Exception("Dispatcher request ignored cancellation");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Console.WriteLine("PASS Dispatcher failure status, safe publisher errors, strict acknowledgements and cancellation");
    }

    private static async Task CheckHttpSecurity()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("BoundaryTest")
            .AddScheme<AuthenticationSchemeOptions, BoundaryAuthentication>("BoundaryTest", _ => { });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(ExclusiveInsightsController).Assembly);
        var transport = new Transport();
        using var remoteHttp = new HttpClient(transport);
        builder.Configuration["Dispatcher:BaseUrl"] = "https://dispatcher.example.test";
        builder.Configuration["Dispatcher:ApiKey"] = new string('k', 32);
        builder.Services.AddSingleton(new DispatcherClient(remoteHttp, builder.Configuration, builder.Environment));
        builder.Services.AddScoped<SengokuProvider.Library.Services.Common.CommandProcessor>();
        var coOpCalls = 0;
        var coOpServiceCalls = 0;
        var ownership = new OrganizerOperations("", null!, null!, null!, null!);
        builder.Services.AddSingleton(BoundaryServiceProxy.For<IOrganizerIntakeService>((_, args) => {
            coOpServiceCalls++;
            var command = (CreateTravelCoOpCommand)args![0]!;
            var ownerId = (int)args[1]!;
            if (ownerId != command.UserId) return ownership.CreateTravelCoOp(command, ownerId);
            coOpCalls++;
            Check(ownerId == 7, "co-op receives authenticated user ID");
            return Task.FromResult(true);
        }));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<IOrganizerQueryService>((_, _) => throw new Exception("Unexpected query")));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<SengokuProvider.Library.Services.Events.IEventQueryService>((_, _) => throw new Exception("Unexpected query")));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<SengokuProvider.Library.Services.Users.IUserService>((_, _) => throw new Exception("Unexpected user access")));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<SengokuProvider.Library.Workflows.Users.IUserOperations>((_, _) => throw new Exception("Unexpected user access")));
        var scoringWrites = 0;
        var scoringReads = 0;
        Exception? scoringFailure = null;
        builder.Services.AddSingleton(BoundaryServiceProxy.For<ILegendIntakeService>((method, args) => {
            Check(method?.Name == nameof(ILegendIntakeService.UpdateLeaderboardStandingsByLeagueId), "Unexpected league mutation");
            scoringWrites++;
            Check(args is { Length: 2 } && args[1] is CancellationToken, "League publication propagates request cancellation");
            if (scoringFailure != null) return Task.FromException<UpdateLeaderboardResponse>(scoringFailure);
            return Task.FromResult(new UpdateLeaderboardResponse { SuccessfulPayers = [900601], FailedPlayers = [], Message = "Published", Publications = [] });
        }));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<ILegendQueryService>((_, _) => throw new Exception("Unexpected legacy league read")));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<ILegendsOperations>((_, _) => throw new Exception("Unexpected league workflow")));
        builder.Services.AddSingleton<IDiscordWebhookHandler, RemoteDiscordWebhookHandler>();
        builder.Services.AddSingleton(BoundaryServiceProxy.For<ILeagueScoringService>((method, _) => {
            Check(method?.Name == nameof(ILeagueScoringService.GetAsync), "Public standings cannot publish or schedule scoring");
            scoringReads++;
            return Task.FromResult<LeagueStandingsResponse?>(new LeagueStandingsResponse {
                LeagueId = 71, Revision = 2, Freshness = "current", IsBaseline = false,
                Games = [new LeagueGameStandings { GameId = null, Players = [new LeaguePlayerStanding { PlayerId = 900601, Rank = 1, CurrentScore = 0, PreviousScore = null, ScoreChange = null, ScoringResultCount = 1 }] }]
            });
        }));
        var adminSubscription = new EventFeedSubscriptionView(Guid.NewGuid(), "Admin feed", "Discord", new(),
            new() { Mode = "OnInsert" }, true, null, 1, "Connected", null, null) { FeedId = Guid.NewGuid() };
        var memberSubscription = adminSubscription with { Id = Guid.NewGuid(), Name = "Member feed" };
        IReadOnlyList<FeedDelivery> deliveries = [new() {
            Id = Guid.NewGuid(), FeedId = adminSubscription.FeedId, SubscriptionId = adminSubscription.Id,
            Status = "Sent", Attempts = 2, ScheduledFor = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
            CompletedAt = new DateTime(2026, 12, 1, 12, 0, 1, DateTimeKind.Utc), MessageId = "synthetic-message", Outcome = null
        }];
        var subscriptionReads = 0;
        var historyReads = 0;
        builder.Services.AddSingleton(BoundaryServiceProxy.For<IEventFeedStore>((method, args) => {
            var actor = (int)args![0]!;
            if (method?.Name == nameof(IEventFeedStore.Subscriptions))
                return Task.FromResult<IReadOnlyList<EventFeedSubscriptionView>>(actor == 7 ? [memberSubscription] : [adminSubscription]);
            var subscription = (Guid)args[1]!;
            Check(args[2] is CancellationToken, "History and ownership reads propagate cancellation");
            if (method?.Name == nameof(IEventFeedStore.GetSubscription))
            {
                subscriptionReads++;
                return Task.FromResult<EventFeedSubscriptionView?>(actor == 9 && subscription == adminSubscription.Id ? adminSubscription
                    : actor == 7 && subscription == memberSubscription.Id ? memberSubscription : null);
            }
            Check(method?.Name == nameof(IEventFeedStore.History), "Unexpected feed operation");
            historyReads++;
            return Task.FromResult(deliveries);
        }));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<SengokuProvider.Library.Services.Events.IEventFeedQueryService>((_, _) => throw new Exception("Unexpected feed preview")));
        builder.Services.AddSingleton(BoundaryServiceProxy.For<IDiscordFeedConnection>((_, _) => throw new Exception("Unexpected Discord access")));
        builder.Services.AddSingleton<IDiscordWebhookConnection, RemoteDiscordWebhookConnection>();
        await using var app = builder.Build();
        // Like the account harness, emulate TLS termination on loopback; retain production cookie policy.
        app.Use((context, next) => { context.Request.Scheme = "https"; return next(context); });
        app.UseAuthentication(); app.UseRateLimiter(); app.UseAuthorization(); app.MapControllers();
        CheckEndpointPolicies(app.Services);
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
        };

        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? role = null,
            (string Cookie, string Token)? csrf = null, object? body = null, string? rawJson = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (role != null) request.Headers.Add("X-Test-Role", role);
            if (csrf is { } pair) {
                request.Headers.Add("Cookie", pair.Cookie);
                request.Headers.Add("X-CSRF-TOKEN", pair.Token);
            }
            if (body != null) request.Content = JsonContent.Create(body);
            if (rawJson != null) request.Content = new StringContent(rawJson, System.Text.Encoding.UTF8, "application/json");
            return await client.SendAsync(request);
        }
        async Task<(string Cookie, string Token)> Csrf(string? role)
        {
            using var response = await Send(HttpMethod.Get, "/api/user/Csrf", role);
            response.EnsureSuccessStatusCode();
            return (response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-sengoku-csrf=")).Split(';')[0],
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestToken").GetString()!);
        }
        async Task Status(HttpMethod method, string path, HttpStatusCode expected, string? role = null,
            (string Cookie, string Token)? csrf = null, object? body = null, string? rawJson = null)
        {
            using var response = await Send(method, path, role, csrf, body, rawJson);
            Check(response.StatusCode == expected, $"{method} {path} ({role ?? "anonymous"}): expected {expected}, got {response.StatusCode}");
        }
        var adminHistory = $"/api/event-feeds/subscriptions/{adminSubscription.Id}/deliveries";
        var memberHistory = $"/api/event-feeds/subscriptions/{memberSubscription.Id}/deliveries";
        await Status(HttpMethod.Get, memberHistory, HttpStatusCode.Unauthorized);
        await Status(HttpMethod.Get, memberHistory, HttpStatusCode.Forbidden, "User");
        await Status(HttpMethod.Get, adminHistory, HttpStatusCode.Unauthorized, "Revoked");
        foreach (var role in new[] { "AdminMissingId", "AdminMalformedId", "AdminZeroId", "AdminNegativeId", "AdminOverflowId", "AdminDuplicateId" })
            await Status(HttpMethod.Get, adminHistory, HttpStatusCode.Unauthorized, role);
        using (var forged = new HttpRequestMessage(HttpMethod.Get, memberHistory + "?userId=9&isAdmin=true&userName=Admin"))
        {
            forged.Headers.Add("X-Test-Role", "User");
            forged.Headers.Add("X-Role", "Admin");
            forged.Headers.Add("X-User-Id", "9");
            using var response = await client.SendAsync(forged);
            Check(response.StatusCode == HttpStatusCode.Forbidden, "Client identity/role fields cannot grant history access");
        }
        Check(subscriptionReads == 0 && historyReads == 0, "Denied history requests cannot reach ownership or delivery reads");
        using (var response = await Send(HttpMethod.Get, adminHistory, "Admin"))
        {
            Check(response.StatusCode == HttpStatusCode.OK, "Admin owner can read history without CSRF on GET");
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var row = body[0];
            Check(body.ValueKind == JsonValueKind.Array && body.GetArrayLength() == 1 &&
                row.GetProperty("id").GetGuid() == deliveries[0].Id && row.GetProperty("feedId").GetGuid() == adminSubscription.FeedId &&
                row.GetProperty("subscriptionId").GetGuid() == adminSubscription.Id && row.GetProperty("status").GetString() == "Sent" &&
                row.GetProperty("attempts").GetInt32() == 2 && row.GetProperty("scheduledFor").GetDateTime() == deliveries[0].ScheduledFor &&
                row.GetProperty("completedAt").GetDateTime() == deliveries[0].CompletedAt && row.GetProperty("messageId").GetString() == "synthetic-message" &&
                row.GetProperty("outcome").ValueKind == JsonValueKind.Null && row.EnumerateObject().Count() == 9,
                "History preserves the existing FeedDelivery array wire contract");
        }
        await Status(HttpMethod.Get, memberHistory + "?userId=7", HttpStatusCode.NotFound, "Admin");
        await Status(HttpMethod.Get, $"/api/event-feeds/subscriptions/{Guid.NewGuid()}/deliveries", HttpStatusCode.NotFound, "Admin");
        Check(subscriptionReads == 3 && historyReads == 1, "Admin retains ownership checks; unavailable subscriptions never read history");
        await Status(HttpMethod.Get, "/api/event-feeds/subscriptions", HttpStatusCode.OK, "User");
        await Status(HttpMethod.Get, $"/api/event-feeds/subscriptions/{memberSubscription.Id}", HttpStatusCode.OK, "User");
        Console.WriteLine("PASS HTTP history Admin/identity gates before reads, owner-only success and unchanged subscriber access");
        var anonymousCsrf = await Csrf(null);
        var userCsrf = await Csrf("User");
        var adminCsrf = await Csrf("Admin");
        foreach (var action in new[] { "AddDiscordServerListener", "GetCustomersReportByGuildId" })
        {
            var path = "/api/exclusights/" + action + "?guildId=123";
            await Status(HttpMethod.Post, path, HttpStatusCode.Unauthorized, csrf: anonymousCsrf);
            await Status(HttpMethod.Post, path, HttpStatusCode.Forbidden, "User", userCsrf);
            await Status(HttpMethod.Post, path, HttpStatusCode.BadRequest, "Admin");
            await Status(HttpMethod.Post, path, HttpStatusCode.BadRequest, "Admin", (adminCsrf.Cookie, "invalid"));
            await Status(HttpMethod.Post, path, HttpStatusCode.BadRequest, "Admin", userCsrf);
        }
        await Status(HttpMethod.Get, "/api/exclusights/GetCustomersReportByGuildId?guildId=123&saveLocal=true", HttpStatusCode.MethodNotAllowed, "Admin");
        await Status(HttpMethod.Get, "/api/exclusights/GetDiscordGuilds", HttpStatusCode.Unauthorized);
        await Status(HttpMethod.Get, "/api/exclusights/GetRolesByGuildId?guildId=123", HttpStatusCode.Forbidden, "User");
        Check(transport.Calls == 0, "rejected browser requests never reach Dispatcher");
        foreach (var action in new[] { "AddDiscordServerListener", "GetCustomersReportByGuildId" })
        {
            await Status(HttpMethod.Post, "/api/exclusights/" + action + "?guildId=123", HttpStatusCode.OK, "Admin", adminCsrf);
            Check(transport.Method == HttpMethod.Post && transport.Path == "/internal/exclusights/" + action
                && transport.Query == "?guildId=123" && transport.Key == new string('k', 32), "protected POST forwards service credentials and query");
        }
        Check(transport.Calls == 2, "authorized sends occur exactly once");
        await Status(HttpMethod.Get, "/api/exclusights/GetDiscordGuilds", HttpStatusCode.OK, "Admin");

        const string fallback = "The background communication request failed.";
        foreach (var (status, mediaType, payload, expected) in new[] {
            (HttpStatusCode.ServiceUnavailable, "text/html", "<html>private-details</html>", null),
            (HttpStatusCode.BadGateway, "text/html", "<html>private-details</html>", null),
            (HttpStatusCode.TooManyRequests, "text/plain", "", null),
            (HttpStatusCode.BadRequest, "application/json", "{\"message\":\"private-details", fallback),
            (HttpStatusCode.Conflict, "text/plain", "{\"message\":\"private-details\"}", fallback),
            (HttpStatusCode.Forbidden, "application/json", "", null),
            (HttpStatusCode.BadRequest, "application/json", "{\"message\":\"Provide a feed.\"}", "Provide a feed.")
        })
        {
            transport.Status = status;
            transport.Reply = () => new StringContent(payload, Encoding.UTF8, mediaType);
            var before = transport.Calls;
            using var response = await Send(HttpMethod.Post, "/api/event-feeds/discord/webhook", "User", userCsrf,
                new { feedName = "Feed", webhookUrl = "https://example.test/hook" });
            var content = await response.Content.ReadAsStringAsync();
            Check(response.StatusCode == status && !content.Contains("private-details") && transport.Calls == before + 1,
                "Provider maps Dispatcher errors once without disclosing invalid bodies");
            if (expected != null)
            {
                using var json = JsonDocument.Parse(content);
                Check(json.RootElement.GetProperty("response").GetString() == expected, "Only a valid Dispatcher business message reaches the caller");
            }
        }
        foreach (var status in new[] { HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout, HttpStatusCode.TooManyRequests,
            HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.Conflict })
        {
            transport.Status = status;
            transport.Reply = () => new StringContent("<html>private-details</html>", Encoding.UTF8, "text/html");
            var before = transport.Calls;
            using var response = await Send(HttpMethod.Post, "/api/leagues/SendLeaderboardUpdateMessage", "Admin", adminCsrf,
                new { webhookUrl = "https://example.test/hook", messageContent = "Test", roleMentionIds = new[] { "1" } });
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            Check(response.StatusCode == status && transport.Calls == before + 1 && transport.Path == "/internal/discord/send-webhook"
                && payload.GetProperty("response").GetString() == "The league request could not be completed.",
                "League notification preserves the Dispatcher status, safe error shape and one send attempt");
        }
        foreach (var (status, mediaType, payload) in new[] {
            (HttpStatusCode.BadGateway, "text/html", "<html>private-gateway-details</html>"),
            (HttpStatusCode.GatewayTimeout, "application/json", "<html>private-gateway-details</html>"),
            (HttpStatusCode.BadRequest, "application/problem+json", "{\"title\":\"Bad guild.\"}")
        })
        {
            transport.Status = status;
            transport.Reply = () => new StringContent(payload, Encoding.UTF8, mediaType);
            using var response = await Send(HttpMethod.Get, "/api/exclusights/GetDiscordGuilds", "Admin");
            var content = await response.Content.ReadAsStringAsync();
            Check(response.StatusCode == status && response.Content.Headers.ContentType?.MediaType == "application/problem+json"
                && !content.Contains("private-gateway-details"), "Admin proxy retains the upstream status and suppresses gateway HTML");
            if (status == HttpStatusCode.BadRequest) Check(content == payload, "Admin proxy keeps the Dispatcher problem response");
        }
        transport.Status = HttpStatusCode.OK;
        transport.Reply = null;

        foreach (var path in new[] { "/api/events/IntakeEventsByLocation", "/api/events/IntakeOnlineEvents", "/api/events/IntakeNewRegion",
            "/api/events/IntakeTournamentsByGameIds", "/api/events/LinkTournamentByEventIdCommand",
            "/api/players/IntakePlayersByTournament", "/api/players/OnboardPreviousTournamentDataByPlayer" })
        {
            await Status(HttpMethod.Post, path, HttpStatusCode.Unauthorized, csrf: anonymousCsrf, body: new { });
            await Status(HttpMethod.Post, path, HttpStatusCode.Forbidden, "User", userCsrf, new { });
            await Status(HttpMethod.Post, path, HttpStatusCode.BadRequest, "Admin", body: new { });
        }

        // This legacy action intentionally has no per-action CSRF attribute: prove the default executes.
        await Status(HttpMethod.Post, "/api/user/GetSearchedUsers", HttpStatusCode.BadRequest);
        await Status(HttpMethod.Post, "/api/user/GetSearchedUsers", HttpStatusCode.BadRequest, csrf: (anonymousCsrf.Cookie, "invalid"));
        await Status(HttpMethod.Post, "/api/user/GetSearchedUsers", HttpStatusCode.OK, csrf: anonymousCsrf);
        var coOp = new CreateTravelCoOpCommand { UserId = 7, UserName = "test", OperationName = "test", FundingGoal = 1, CurrentItems = [], CollabUserIds = [] };
        var payloads = new[] { "", "null", "{", "{}", JsonSerializer.Serialize(coOp) };
        foreach (var payload in payloads)
        {
            await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.Unauthorized,
                csrf: anonymousCsrf, rawJson: payload);
        }
        foreach (var role in new[] { "MissingId", "MalformedId", "ZeroId", "NegativeId", "OverflowId" })
        {
            var invalidPrincipalCsrf = await Csrf(role);
            foreach (var payload in payloads)
                await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.Unauthorized,
                    role, invalidPrincipalCsrf, rawJson: payload);
        }
        foreach (var payload in payloads.Take(4))
            await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.BadRequest,
                "User", userCsrf, rawJson: payload);
        var invalidCommand = new CreateTravelCoOpCommand { UserId = 7, UserName = "test", OperationName = "", FundingGoal = 1, CurrentItems = [], CollabUserIds = [] };
        await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.BadRequest, "User", userCsrf, invalidCommand);
        Check(coOpServiceCalls == 0, "body variations cannot bypass identity validation or reach the co-op service");
        await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.Unauthorized, csrf: anonymousCsrf, body: coOp);
        await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.BadRequest, "User", body: coOp);
        coOp.UserId = 8;
        await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.Forbidden, "User", userCsrf, coOp);
        Check(coOpCalls == 0, "cross-account co-op denied before any persistence");
        coOp.UserId = 7;
        await Status(HttpMethod.Post, "/api/orgs/CreateTravelCoOp", HttpStatusCode.OK, "User", userCsrf, coOp);
        Check(coOpCalls == 1, "own-account co-op accepted once");
        foreach (var owner in new[] { 0, -1, 8 }) {
            try { await ownership.CreateTravelCoOp(coOp, owner); throw new Exception("Ownership bypass"); }
            catch (UnauthorizedAccessException) { }
        }

        const string scoringPath = "/api/leagues/UpdateLeaderboardStandingsLeague";
        var scorePayloads = new[] { "", "null", "{", "{}", "{\"leagueIds\":null}", "{\"leagueIds\":[]}", "{\"leagueIds\":[0]}", "{\"leagueIds\":[71]}" };
        foreach (var payload in scorePayloads)
        {
            await Status(HttpMethod.Put, scoringPath, HttpStatusCode.Unauthorized, csrf: anonymousCsrf, rawJson: payload);
            await Status(HttpMethod.Put, scoringPath, HttpStatusCode.Forbidden, "User", userCsrf, rawJson: payload);
            foreach (var role in new[] { "AdminMissingId", "AdminMalformedId", "AdminZeroId", "AdminNegativeId", "AdminOverflowId", "AdminDuplicateId" })
                await Status(HttpMethod.Put, scoringPath, HttpStatusCode.Forbidden, role, rawJson: payload);
        }
        foreach (var payload in scorePayloads.Take(scorePayloads.Length - 1))
            await Status(HttpMethod.Put, scoringPath, HttpStatusCode.BadRequest, "Admin", adminCsrf, rawJson: payload);
        var leagueCommand = new { leagueIds = new[] { 71 } };
        await Status(HttpMethod.Put, scoringPath, HttpStatusCode.BadRequest, "Admin", body: leagueCommand);
        await Status(HttpMethod.Put, scoringPath, HttpStatusCode.BadRequest, "Admin", (adminCsrf.Cookie, "invalid"), leagueCommand);
        await Status(HttpMethod.Put, scoringPath, HttpStatusCode.BadRequest, "Admin", userCsrf, leagueCommand);
        Check(scoringWrites == 0, "League identity, role, CSRF and input denials cannot reach persistence");
        await Status(HttpMethod.Put, scoringPath, HttpStatusCode.OK, "Admin", adminCsrf, leagueCommand);
        Check(scoringWrites == 1, "Valid league publication reaches persistence once");
        foreach (var failure in new (Exception Error, HttpStatusCode Status)[] {
            (new ArgumentException("Invalid league IDs."), HttpStatusCode.BadRequest),
            (new LeagueScoringNotFoundException("League unavailable."), HttpStatusCode.NotFound),
            (new LeagueScoringConflictException("Conflicting source results."), HttpStatusCode.Conflict),
            (new LeagueScoringUnavailableException("Publication unavailable."), HttpStatusCode.ServiceUnavailable),
            (new Exception("private-database-details"), HttpStatusCode.InternalServerError)
        })
        {
            scoringFailure = failure.Error;
            using var response = await Send(HttpMethod.Put, scoringPath, "Admin", adminCsrf, leagueCommand);
            Check(response.StatusCode == failure.Status, "League publication preserves deliberate failure classification");
            Check(!(await response.Content.ReadAsStringAsync()).Contains("private-database-details"), "League failure responses do not disclose private details");
        }
        using (var response = await Send(HttpMethod.Get, "/api/leagues/71/standings?topN=1"))
        {
            response.EnsureSuccessStatusCode();
            var standings = await response.Content.ReadFromJsonAsync<JsonElement>();
            var game = standings.GetProperty("games")[0];
            var player = game.GetProperty("players")[0];
            Check(game.GetProperty("gameId").ValueKind == JsonValueKind.Null &&
                player.GetProperty("currentScore").GetInt32() == 0 && player.GetProperty("previousScore").ValueKind == JsonValueKind.Null &&
                player.GetProperty("scoreChange").ValueKind == JsonValueKind.Null && !standings.GetProperty("isBaseline").GetBoolean(),
                "Standings retain explicit unknowns and zero/false values on the wire");
            Check(standings.GetProperty("policy").GetProperty("resultsPerPlayerPerGame").GetInt32() == 3,
                "A legacy topN query does not control publication policy");
        }
        Check(scoringReads == 1 && scoringWrites == 6, "Public standings read performs no recalculation or notification");
        await app.StopAsync();
        Console.WriteLine("PASS HTTP CSRF defaults, admin-only Discord/scoring controls, read-only standings, identity-before-input validation and co-op ownership");
    }

    private static void CheckEndpointPolicies(IServiceProvider services)
    {
        var filters = services.GetRequiredService<IOptions<MvcOptions>>().Value.Filters;
        Check(filters.OfType<AutoValidateAntiforgeryTokenAttribute>().Any(), "Provider CSRF validation must remain enabled globally");
        // Public account entry/logout and read-only legacy POSTs still require CSRF. Keep exceptions explicit.
        var publicPosts = new HashSet<string> {
            "AccountSession.Login", "AccountSession.Logout", "User.CreateNewUser",
            "User.GetSearchedUsers", "User.SyncStartggDataToUserData", "Player.GetPlayerStandingsByPlayerId"
        };
        var bulkActions = new HashSet<string> {
            "Event.IntakeTournamentsByLocation", "Event.IntakeNewRegion", "Event.IntakeTournamentsByGameIds",
            "Event.LinkTournamentByEventIdCommand", "Player.IntakePlayersByTournament", "Player.OnboardPreviousTournamentDataByPlayer",
            "League.UpdateLeaderboardStandingsByLeagueId"
        };
        var actions = services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToArray();
        Check(actions.Length > 0, "Provider action inventory cannot be empty");
        var operatorActions = actions.Where(a => a.ControllerName == "JunesOperations").Select(a => a.ActionName).Order(StringComparer.Ordinal);
        Check(operatorActions.SequenceEqual(["ActiveNetworks", "Command", "Commit", "Preview", "Receipt", "Status"]),
            "Review any changes to the six TV operator actions");
        foreach (var action in actions)
        {
            Check(!action.FilterDescriptors.Any(f => f.Filter is IgnoreAntiforgeryTokenAttribute), "CSRF bypass: " + action.DisplayName);
            var methods = action.EndpointMetadata.OfType<Microsoft.AspNetCore.Routing.HttpMethodMetadata>().SelectMany(m => m.HttpMethods).ToArray();
            // MVC retains HTTP constraints in the action descriptor before endpoint materialization.
            methods = action.ActionConstraints?.OfType<Microsoft.AspNetCore.Mvc.ActionConstraints.HttpMethodActionConstraint>()
                .SelectMany(c => c.HttpMethods).ToArray() ?? methods;
            Check(methods.Length > 0, "Actions must declare their HTTP methods: " + action.DisplayName);
            var id = action.ControllerName + "." + action.ActionName;
            if (id == "JunesOperations.ActiveNetworks")
                Check(methods is ["GET"], "The active network list must remain read-only");
            var auth = action.EndpointMetadata.OfType<IAuthorizeData>().ToArray();
            var anonymous = action.EndpointMetadata.OfType<IAllowAnonymous>().Any();
            if (methods.Any(m => m is not ("GET" or "HEAD" or "OPTIONS" or "TRACE")) && !publicPosts.Contains(id))
                Check(auth.Length > 0 && !anonymous, "Unreviewed public write action: " + id);
            if (bulkActions.Contains(id) || id == "EventFeeds.History" || action.ControllerName is "ExclusiveInsights" or "VipSources" or "JunesOperations")
                Check(auth.Any(a => a.Roles?.Split(',').Contains("Admin") == true) && !anonymous, "Admin protection missing: " + id);
            if (action.ControllerName is "VipSources" or "JunesOperations")
            {
                Check(auth.Any(a => a.Policy == "JunesVipAdmin"), "Trusted Junes administrator policy missing: " + id);
                if (methods.Any(m => m is not ("GET" or "HEAD" or "OPTIONS")))
                    Check(action.FilterDescriptors.Any(f => f.Filter is ValidateAntiForgeryTokenAttribute), "Explicit Junes CSRF validation missing: " + id);
            }
            bool isOperator = action.ControllerName == "JunesOperations";
            Check(auth.Any(a => a.Policy == "JunesOperatorOrigin") == isOperator, "Unexpected TV operator origin authorization boundary: " + id);
            var cors = action.EndpointMetadata.OfType<IEnableCorsAttribute>().ToArray();
            if (isOperator)
                Check(cors is [{ PolicyName: "JunesOperatorOrigin" }] && !action.EndpointMetadata.OfType<IDisableCorsAttribute>().Any(),
                    "TV operator CORS policy missing or overridden: " + id);
            else
                Check(!cors.Any(a => a.PolicyName == "JunesOperatorOrigin"), "TV operator CORS policy on unrelated route: " + id);
            if (id == "League.UpdateLeaderboardStandingsByLeagueId")
                Check(auth.Any(a => a.Policy == "LeagueScoringAdmin"), "Scoring requires a trusted administrator before model validation");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Transport : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public Func<HttpContent>? Reply;
        public string? Path, Query, Key, Body;
        public HttpMethod? Method;
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Path = request.RequestUri!.AbsolutePath;
            Query = request.RequestUri.Query;
            Method = request.Method;
            Key = request.Headers.GetValues("X-Dispatcher-Key").Single();
            Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(Status)
            {
                Content = Reply?.Invoke() ?? (Status == HttpStatusCode.OK ? JsonContent.Create(true) : JsonContent.Create(new { message = "Version changed." }))
            };
        }
    }
}

// Only this test host registers the synthetic scheme. Production accepts server-side sessions only.
public sealed class BoundaryAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var role = Request.Headers["X-Test-Role"].ToString();
        if (role is not ("User" or "Admin" or "AdminOther" or "MissingId" or "MalformedId" or "ZeroId" or "NegativeId" or "OverflowId" or
            "AdminMissingId" or "AdminMalformedId" or "AdminZeroId" or "AdminNegativeId" or "AdminOverflowId" or "AdminDuplicateId"))
            return Task.FromResult(AuthenticateResult.NoResult());
        var identityVariant = role.StartsWith("Admin", StringComparison.Ordinal) && role != "Admin" ? role[5..] : role;
        var claims = new List<Claim> { new(ClaimTypes.Name, "boundary-" + role), new(ClaimTypes.Role, role.StartsWith("Admin", StringComparison.Ordinal) ? "Admin" : "User") };
        if (identityVariant != "MissingId") claims.Add(new Claim(ClaimTypes.NameIdentifier, identityVariant switch {
            "Admin" => "9", "MalformedId" => "invalid", "ZeroId" => "0", "NegativeId" => "-1", "OverflowId" => "2147483648", _ => "7"
        }));
        if (identityVariant == "DuplicateId") claims.Add(new Claim(ClaimTypes.NameIdentifier, "8"));
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

public class BoundaryServiceProxy : DispatchProxy
{
    private Func<MethodInfo?, object?[]?, object?> handler = null!;
    public static T For<T>(Func<MethodInfo?, object?[]?, object?> action) where T : class
    {
        var proxy = Create<T, BoundaryServiceProxy>();
        ((BoundaryServiceProxy)(object)proxy).handler = action;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => handler(targetMethod, args);
}
