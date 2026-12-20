using System.Reflection;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Dapper;
using Npgsql;
using System.Security.Claims;
using Microsoft.Extensions.Logging.Abstractions;
using SengokuDispatcher.Library.DiscordServices;
using SengokuDispatcher.Library.Models.Feeds;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Orgs;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Events;
using SengokuProvider.Library.Services.Orgs;
using SengokuProvider.Library.Services.Players;
using SengokuProvider.Library.Services.Users;
using SengokuProvider.Library.Workflows.Orgs;
using DispatcherInsights = SengokuDispatcher.API.Controllers.ExclusiveInsightsController;

namespace LocalEnvironment;

static class ControllerBoundaryChecks
{
    public static async Task Run()
    {
        var calls = 0;
        var failure = new InvalidOperationException("Synthetic private database detail that must stay in logs.");
        T Failing<T>() where T : class => BoundaryProxy.For<T>(() => { calls++; throw failure; });
        var eventLog = new CapturingLogger<EventController>();
        var playerLog = new CapturingLogger<PlayerController>();
        var orgLog = new CapturingLogger<OrganizerController>();
        var dispatcherLog = new CapturingLogger<DispatcherInsights>();
        var commands = new CommandProcessor();
        var events = new EventController(eventLog, Failing<IEventOperations>(), Failing<IEventQueryService>(), Failing<IOrganizerQueryService>(), commands);
        var players = new PlayerController(playerLog, Failing<IPlayerOperations>(), Failing<IPlayerQueryService>(), commands);
        var organizers = new OrganizerController(orgLog, Failing<IEventQueryService>(), Failing<IOrganizerQueryService>(), Failing<IOrganizerIntakeService>(), commands);
        organizers.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "test"))
        } };
        var signedInOwner = organizers.User;
        // Direct invocation additionally checks the defensive guard; HTTP middleware
        // tests separately prove that unauthenticated requests never enter the action.
        organizers.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")]));
        foreach (var body in new[] { null, CoOp(0), CoOp(1) })
            Check(await organizers.CreateTravelCoOp(body!) is UnauthorizedResult && calls == 0,
                "a claimed account ID without an authenticated identity cannot reach the workflow");
        organizers.HttpContext.User = signedInOwner;
        var manager = new EventListenerManager(NullLogger<EventListenerManager>.Instance, Failing<ISocketEngine>(), Failing<IDiscordRegistry>());
        var insights = new DispatcherInsights(dispatcherLog, manager, Failing<ICustomerReportService>(), commands) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        async Task SafeFailure(Func<Task<IActionResult>> action)
        {
            var before = calls;
            var response = await action() as ObjectResult;
            Check(calls == before + 1, "valid request reaches its service");
            Check(response?.StatusCode == 500 && Equals(response.Value, "The request could not be completed."), "generic 500 string response");
        }

        await SafeFailure(() => events.IntakeTournamentsByLocation(new() { PerPage = 1, StateCode = "GA", StartDate = 1, EndDate = 2 }));
        await SafeFailure(() => events.IntakeTournamentsByGameIds(new() { Page = 1, StateCode = "GA", StartDate = 1, EndDate = 2, GameIDs = [1], Topic = default }));
        await SafeFailure(() => events.LinkTournamentByEventIdCommand(new() { EventLinkId = 1, Topic = default }));
        await SafeFailure(() => events.QueryEventsByLocation("test", [1]));
        await SafeFailure(() => events.QueryRelatedRegionsById("test"));
        await SafeFailure(() => players.GetRegisteredPlayersByTournamentId([1]));
        await SafeFailure(() => players.IntakePlayersByTournament(new() { TournamentLink = 1 }));
        await SafeFailure(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = "test", PerPage = 1 }));
        await SafeFailure(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = "test" }));
        await SafeFailure(() => players.GetPlayerStandingsByPlayerId(new() { PlayerId = 1 }));
        await SafeFailure(() => players.GetTournamentCardsByPlayerIDs([1]));
        await SafeFailure(() => players.GetBracketPathByPlayerId(1));
        await SafeFailure(() => organizers.CreateTravelCoOp(CoOp(1)));
        await SafeFailure(() => Task.FromResult(insights.GetDiscordGuilds(Failing<IDiscordRegistry>())));
        await SafeFailure(() => insights.GetRolesByGuildId(1));
        await SafeFailure(() => insights.GetCustomersDataByGuildId(1));
        var logged = eventLog.Exceptions.Concat(playerLog.Exceptions).Concat(orgLog.Exceptions).Concat(dispatcherLog.Exceptions).ToArray();
        Check(logged.Length == calls && logged.All(exception => ReferenceEquals(exception, failure)), "original exceptions retained in server logs");

        async Task Rejected(Func<Task<IActionResult>> action)
        {
            var before = calls;
            var response = await action() as BadRequestObjectResult;
            Check(calls == before, "invalid command never reaches a service");
            Check(Equals(response?.Value, "BadRequest: Validation failed"), "existing validation response preserved");
        }

        await Rejected(() => events.IntakeTournamentsByLocation(new() { PerPage = 0, StateCode = "GA", StartDate = 1, EndDate = 2 }));
        await Rejected(() => events.IntakeNewRegion(new() { RegionId = "" }));
        await Rejected(() => events.IntakeTournamentsByGameIds(new() { Page = 0, StateCode = "GA", StartDate = 1, EndDate = 2, GameIDs = [1], Topic = default }));
        await Rejected(() => events.LinkTournamentByEventIdCommand(new() { EventLinkId = 0, Topic = default }));
        await Rejected(() => events.QueryEventsByLocation("test", [1], perPage: 0));
        await Rejected(() => players.IntakePlayersByTournament(new() { TournamentLink = 0 }));
        await Rejected(() => players.GetPlayerStandingsByPlayerId(new() { PlayerId = 0 }));
        await Rejected(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 0, GamerTag = "test" }));
        await Rejected(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = " " }));
        await Rejected(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = "test", PerPage = -1 }));
        await Rejected(() => organizers.CreateTravelCoOp(CoOp(0)));
        var callsBeforeUnsupported = calls;
        Check(await events.IntakeNewRegion(new() { RegionId = "test" }) is ObjectResult {
            StatusCode: 501, Value: "Region intake by ID is not implemented." }, "unfinished region intake is explicit");
        Check(await events.GetCurrentBracketQueueByTournamentId(1) is ObjectResult {
            StatusCode: 501, Value: "Bracket queue lookup is not implemented." }, "unfinished bracket queue is explicit");
        Check(await events.GetCurrentBracketQueueByTournamentId(0) is BadRequestObjectResult, "invalid bracket queue ID still returns 400");
        Check(calls == callsBeforeUnsupported, "unfinished endpoints do not call services");
        Console.WriteLine("PASS Provider/Dispatcher generic 500 responses, retained exception logs and invalid commands blocked before services");
    }

    public static async Task CheckCoOpPersistence(string connection)
    {
        var schema = "coop_security_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"CREATE SCHEMA {schema}");
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, MaxPoolSize = 1, Timeout = 2 }.ConnectionString;
            await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(scoped) { Pooling = false }.ConnectionString);
            await db.OpenAsync();
            await db.ExecuteAsync("""
                CREATE TABLE co_ops(id integer PRIMARY KEY, op_name text, op_owner text, funding_goal numeric,
                    current_funding numeric, current_items integer[], owner_userid integer, payledger_id integer,
                    collab_userids integer[], last_updated timestamptz);
                CREATE FUNCTION simulate_allocation_race() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.op_name = 'collision' THEN
                        INSERT INTO co_ops(id, op_name, owner_userid) VALUES(NEW.id, 'incumbent', 8);
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER allocation_race BEFORE INSERT ON co_ops
                    FOR EACH ROW EXECUTE FUNCTION simulate_allocation_race();
                """);
            var userChecks = 0;
            var users = BoundaryProxy.For<IUserService>(() => { userChecks++; return Task.FromResult(true); });
            var operations = new OrganizerOperations(scoped, null!, null!, users, new CommonDatabaseService(scoped));
            try { await operations.CreateTravelCoOp(CoOp(8), 7); throw new Exception("Cross-account write accepted"); }
            catch (UnauthorizedAccessException) { }
            Check(userChecks == 0 && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM co_ops") == 0,
                "wrong owner rejected before user query or persistence");
            Check(await operations.CreateTravelCoOp(CoOp(7), 7), "own co-op persists");
            Check(await db.ExecuteScalarAsync<int>("SELECT owner_userid FROM co_ops") == 7, "persisted owner is authenticated account");
            var collision = CoOp(7); collision.OperationName = "collision";
            Check(!await operations.CreateTravelCoOp(collision, 7), "concurrent ID allocation is rejected");
            Check(await db.ExecuteScalarAsync<int>("SELECT owner_userid FROM co_ops WHERE op_name='incumbent'") == 8
                && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM co_ops WHERE owner_userid=7") == 1,
                "ID collision never overwrites another owner's co-op");
            Console.WriteLine("PASS PostgreSQL co-op ownership, single-connection pool reuse and deterministic concurrent-ID collision protection");
        }
        finally { await admin.ExecuteAsync($"DROP SCHEMA {schema} CASCADE"); }
    }

    public static async Task CheckFeedHistoryAccess(HttpClient admin, X509Certificate2 certificate,
        NpgsqlConnection db, Guid feedId, Guid adminSubscriptionId)
    {
        var address = admin.BaseAddress!;
        using var anonymous = Client(new CookieContainer());
        var memberCookies = new CookieContainer();
        using var member = Client(memberCookies);
        HttpClient Client(CookieContainer cookies) => new(new HttpClientHandler {
            CookieContainer = cookies,
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
        }) { BaseAddress = address };
        static string History(Guid subscription) => $"/api/event-feeds/subscriptions/{subscription}/deliveries";
        static async Task Csrf(HttpClient client)
        {
            using var response = await client.GetAsync("/api/user/Csrf");
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", body.GetProperty("requestToken").GetString());
        }
        static async Task Status(HttpClient client, string path, HttpStatusCode expected)
        {
            using var response = await client.GetAsync(path);
            Check(response.StatusCode == expected, "History/session authorization preserves expected HTTP " + (int)expected);
        }
        using var identityResponse = await admin.GetAsync("/api/user/Session");
        identityResponse.EnsureSuccessStatusCode();
        var identity = await identityResponse.Content.ReadFromJsonAsync<AccountIdentity>();
        Check(identity is { IsAdmin: true }, "History integration starts with the actual Admin session");
        var adminId = identity!.UserId;
        var permissions = (await db.QueryAsync<int>("SELECT user_type FROM user_permissions WHERE id=@adminId", new { adminId })).ToArray();
        Guid? memberSubscriptionId = null;
        Guid[] extraDeliveries = [];
        var memberLoggedIn = false;
        try
        {
            await Status(anonymous, History(adminSubscriptionId), HttpStatusCode.Unauthorized);
            await Csrf(member);
            using (var login = await member.PostAsJsonAsync("/api/user/Login", new { email = "subscriber@local.test", password = "LocalOnly-12345!" }))
                login.EnsureSuccessStatusCode();
            memberLoggedIn = true;
            await Csrf(member);
            using (var subscribed = await member.PostAsJsonAsync($"/api/event-feeds/{feedId}/subscriptions", new { provider = "Discord" }))
            {
                subscribed.EnsureSuccessStatusCode();
                memberSubscriptionId = (await subscribed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            }
            await Status(member, History(memberSubscriptionId.Value), HttpStatusCode.Forbidden);
            using (var forged = new HttpRequestMessage(HttpMethod.Get, History(memberSubscriptionId.Value) + $"?userId={adminId}&isAdmin=true&userName=Admin"))
            {
                forged.Headers.Add("X-Role", "Admin");
                forged.Headers.Add("X-User-Id", adminId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var response = await member.SendAsync(forged);
                Check(response.StatusCode == HttpStatusCode.Forbidden, "Real regular session cannot forge history privileges");
            }
            await Status(admin, History(memberSubscriptionId.Value), HttpStatusCode.NotFound);
            await Status(admin, History(Guid.NewGuid()), HttpStatusCode.NotFound);
            await Status(member, "/api/event-feeds/options", HttpStatusCode.OK);
            await Status(member, "/api/event-feeds", HttpStatusCode.OK);
            await Status(member, "/api/event-feeds/subscriptions", HttpStatusCode.OK);
            await Status(member, $"/api/event-feeds/subscriptions/{memberSubscriptionId}", HttpStatusCode.OK);
            using (var preview = await member.PostAsJsonAsync("/api/event-feeds/preview", new {
                gameIds = new[] { 33945, 48548 }, regionIds = new[] { "southeast" }, maxEvents = 5
            })) preview.EnsureSuccessStatusCode();

            // Clone only a completed synthetic delivery. Preserve required private
            // storage fields while giving every fixture a unique ID/schedule; these
            // Sent rows cannot become worker jobs or external sends.
            extraDeliveries = (await db.QueryAsync<Guid>("""
                INSERT INTO event_feed_deliveries
                SELECT (jsonb_populate_record(NULL::event_feed_deliveries,
                    to_jsonb(d) || jsonb_build_object('id', gen_random_uuid(),
                        'scheduled_for', CURRENT_TIMESTAMP - n * INTERVAL '1 minute',
                        'completed_at', CURRENT_TIMESTAMP - n * INTERVAL '1 minute' + INTERVAL '1 second'))).*
                FROM (SELECT * FROM event_feed_deliveries WHERE subscription_id=@adminSubscriptionId AND status='Sent' LIMIT 1) d
                CROSS JOIN generate_series(1,60) n
                RETURNING id;
                """, new { adminSubscriptionId })).ToArray();
            Check(extraDeliveries.Length == 60, "History limit fixture requires more than fifty persisted outcomes");
            var expected = (await db.QueryAsync<Guid>("SELECT id FROM event_feed_deliveries WHERE subscription_id=@adminSubscriptionId ORDER BY scheduled_for DESC LIMIT 50",
                new { adminSubscriptionId })).ToArray();
            using (var response = await admin.GetAsync(History(adminSubscriptionId)))
            {
                response.EnsureSuccessStatusCode();
                var rows = await response.Content.ReadFromJsonAsync<FeedDelivery[]>();
                Check(rows is { Length: 50 } && rows.Select(row => row.Id).SequenceEqual(expected) &&
                    rows.All(row => row.FeedId == feedId && row.SubscriptionId == adminSubscriptionId),
                    "Production history retains owner scope, newest-first ordering and exact fifty-row limit");
            }
            var historyCount = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM event_feed_deliveries WHERE subscription_id=@adminSubscriptionId", new { adminSubscriptionId });
            await db.ExecuteAsync("UPDATE user_permissions SET user_type=2 WHERE id=@adminId AND user_type=0", new { adminId });
            await Status(admin, "/api/admin/junes/operations/active-networks", HttpStatusCode.Forbidden);
            await Status(admin, History(adminSubscriptionId), HttpStatusCode.Forbidden);
            await Status(admin, $"/api/event-feeds/subscriptions/{adminSubscriptionId}", HttpStatusCode.OK);
            using (var current = await admin.GetAsync("/api/user/Session"))
            {
                current.EnsureSuccessStatusCode();
                Check((await current.Content.ReadFromJsonAsync<AccountIdentity>()) is { IsAdmin: false },
                    "Existing session observes permission removal without relogin");
            }
            await db.ExecuteAsync("DELETE FROM user_permissions WHERE id=@adminId", new { adminId });
            await Status(admin, "/api/admin/junes/operations/active-networks", HttpStatusCode.Forbidden);
            await Status(admin, History(adminSubscriptionId), HttpStatusCode.Forbidden);
            await db.ExecuteAsync("INSERT INTO user_permissions(id,user_type) VALUES(@adminId,0)", new { adminId });
            await Status(admin, History(adminSubscriptionId), HttpStatusCode.OK);
            Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM event_feed_deliveries WHERE subscription_id=@adminSubscriptionId", new { adminSubscriptionId }) == historyCount,
                "History reads and permission denials never alter persisted delivery outcomes");

            member.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            using (var denied = await member.DeleteAsync($"/api/event-feeds/subscriptions/{memberSubscriptionId}"))
                Check(denied.StatusCode == HttpStatusCode.BadRequest, "Normal subscriber writes retain CSRF protection");
            await Csrf(member);
            using (var removed = await member.DeleteAsync($"/api/event-feeds/subscriptions/{memberSubscriptionId}"))
                Check(removed.StatusCode == HttpStatusCode.NoContent, "Non-admin owner retains unsubscribe access");
            var replay = memberCookies.GetCookies(address)[SessionAuthenticationHandler.CookieName]!.Value;
            using (var logout = await member.PostAsync("/api/user/Logout", null)) logout.EnsureSuccessStatusCode();
            memberLoggedIn = false;
            memberCookies.Add(address, new Cookie(SessionAuthenticationHandler.CookieName, replay, "/") { Secure = true, HttpOnly = true });
            await Status(member, History(adminSubscriptionId), HttpStatusCode.Unauthorized);
            Console.WriteLine("PASS production HTTPS delivery history: real role revocation/missing permission, Admin ownership/newest50, member denial/spoofing, revoked sessions and unchanged subscriber/CSRF access");
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM user_permissions WHERE id=@adminId", new { adminId });
            foreach (var userType in permissions)
                await db.ExecuteAsync("INSERT INTO user_permissions(id,user_type) VALUES(@adminId,@userType)", new { adminId, userType });
            if (extraDeliveries.Length > 0)
                await db.ExecuteAsync("DELETE FROM event_feed_deliveries WHERE id=ANY(@ids)", new { ids = extraDeliveries });
            if (memberSubscriptionId is { } subscriptionId)
                await db.ExecuteAsync("DELETE FROM event_feed_subscriptions WHERE id=@subscriptionId", new { subscriptionId });
            if (memberLoggedIn)
            {
                await Csrf(member);
                using var logout = await member.PostAsync("/api/user/Logout", null);
                logout.EnsureSuccessStatusCode();
            }
        }
    }

    private static CreateTravelCoOpCommand CoOp(int userId) => new() {
        OperationName = "test", UserId = userId, UserName = "test", FundingGoal = 10, CurrentItems = [], CollabUserIds = []
    };

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL controller boundary: " + name);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<Exception> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception != null) Exceptions.Add(exception);
        }
    }
}

public class BoundaryProxy : DispatchProxy
{
    private Func<object?> handler = null!;
    public static T For<T>(Func<object?> action) where T : class
    {
        var proxy = Create<T, BoundaryProxy>();
        ((BoundaryProxy)(object)proxy).handler = action;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => handler();
}
