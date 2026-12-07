using SengokuDispatcher.Library.Services.Players;
using System.Reflection;
using SengokuProvider.Library.Services.Players;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Models.Leagues;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Cors.Infrastructure;
using System.Text;
using Dapper;
using Npgsql;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Services.Users;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Workflows.Users;

if (args is ["--league-scoring-only", var scoringSettings])
{
    using var scoringConfig = JsonDocument.Parse(await File.ReadAllTextAsync(scoringSettings));
    await LeagueScoringChecks.Run(scoringConfig.RootElement.GetProperty("ConnectionStrings").GetProperty("AlexandriaConnectionString").GetString()!);
    return;
}

const string password = "A long passphrase! 123 + unicode 雪";
var hash = AccountPassword.Hash(password);
Check(hash != AccountPassword.Hash(password), "random password salts");
Check(AccountPassword.Verify(password, hash), "password verifies");
Check(!AccountPassword.Verify("wrong", hash) && !AccountPassword.Verify(password, password), "wrong and plaintext passwords rejected");
Check(!AccountPassword.Verify(password, "sengoku-pbkdf2-sha256-v1$bad$bad"), "malformed hash rejected");
Console.WriteLine("PASS password hashing checks");
await CheckAccountConfiguration();
// An empty connection string ensures rejection happens before any database access.
await CheckInvalidEmails(new UserService("", new IntakeValidator()), password);
Console.WriteLine("PASS registration rejects consecutive dots and malformed emails before database access");
await LeagueRegistrationControllerChecks.Run();
if (args.Length != 1) { Console.WriteLine("SKIP database/HTTP tests: pass appsettings path for an isolated test schema."); return; }
var config = JsonDocument.Parse(await File.ReadAllTextAsync(args[0]));
var connectionString = config.RootElement.GetProperty("ConnectionStrings").GetProperty("AlexandriaConnectionString").GetString()!;
await LeagueScoringChecks.Run(connectionString);
var schema = "auth_tests_" + Guid.NewGuid().ToString("N");
await using var admin = new NpgsqlConnection(connectionString);
await admin.OpenAsync();
await admin.ExecuteAsync($"CREATE SCHEMA {schema}");
try
{
    var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
    await using var db = new NpgsqlConnection(scoped);
    await db.OpenAsync();
    await db.ExecuteAsync("""
        CREATE TABLE players (id integer PRIMARY KEY, player_name text NOT NULL, startgg_link integer UNIQUE, user_link integer, last_updated timestamptz);
        CREATE TABLE user_permissions(id integer PRIMARY KEY,user_type integer);
        CREATE TABLE users (id integer PRIMARY KEY, user_name text NOT NULL, email text UNIQUE NOT NULL, password text NOT NULL,
            player_id integer NOT NULL REFERENCES players(id), user_link integer NOT NULL);
        """);
    var migration = (await File.ReadAllTextAsync("database/migrations/20261009_user_authentication.sql")).Replace("public.", schema + ".");
    await db.ExecuteAsync(migration);
    await db.ExecuteAsync(migration);
    await E2EChecks.CreateSchema(db, schema);
    var users = new UserService(scoped, new IntakeValidator());
    var userId = await users.CreateUser("Test user", "Case@Example.test", password);
    var user = (await users.GetUserById(userId))!;
    Check(user.PlayerId > 0 && user.Password != password && AccountPassword.Verify(password, user.Password), "atomic registration provisions local player and hashes password");
    var beforeInvalidEmails = await db.QuerySingleAsync<(int Users, int Players)>(
        "SELECT (SELECT count(*)::int FROM users), (SELECT count(*)::int FROM players)");
    await CheckInvalidEmails(users, password);
    Check(await db.QuerySingleAsync<(int Users, int Players)>(
        "SELECT (SELECT count(*)::int FROM users), (SELECT count(*)::int FROM players)") == beforeInvalidEmails,
        "rejected emails leave users and players unchanged");
    var dottedUserId = await users.CreateUser("Dotted address", "  First.Last+tag@Sub.Example.test  ", password);
    Check(dottedUserId > 0 && (await users.GetUserById(dottedUserId))?.Email == "first.last+tag@sub.example.test",
        "single dots, plus tags and subdomains remain valid and normalize casing/whitespace");
    var before = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM players");
    Check(await users.CreateUser("Duplicate", "CASE@example.test", password) == 0, "case-insensitive duplicate rejected");
    Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM players") == before, "duplicate leaves no orphan player");
    await db.ExecuteAsync("ALTER TABLE users ADD CONSTRAINT reject_registration CHECK (email <> 'rollback@example.test')");
    try { await users.CreateUser("Rollback", "rollback@example.test", password); throw new Exception("Expected failure"); }
    catch (PostgresException) { }
    Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM players") == before, "failed user insert rolls back new player");
    var sessions = new AccountSessionStore(scoped);
    // Simulate an account created before stricter registration validation; login must still work.
    await db.ExecuteAsync("UPDATE users SET email='legacy..account@example.test' WHERE id=@dottedUserId", new { dottedUserId });
    Check((await sessions.Authenticate("LEGACY..ACCOUNT@example.test", password, default))?.UserId == dottedUserId,
        "legacy consecutive-dot email retains login access");
    Console.WriteLine("PASS PostgreSQL email validation, no rejected-registration side effects, valid dotted addresses and legacy account login");
    Check((await sessions.Authenticate("CASE@example.test", password, default))?.UserId == userId, "login identity");
    Check(await sessions.Authenticate("case@example.test", "wrong", default) == null, "wrong password");
    var token = await sessions.Create(userId, null, default);
    Check((await sessions.Find(token, default))?.PlayerId == user.PlayerId, "session identity");
    Check(await db.ExecuteScalarAsync<bool>("SELECT NOT EXISTS(SELECT 1 FROM user_sessions WHERE token_hash = @token)", new { token }), "raw token never stored");
    var rotated = await sessions.Create(userId, token, default);
    Check(await sessions.Find(token, default) == null && await sessions.Find(rotated, default) != null, "login rotates session");
    await sessions.Revoke(rotated, default);
    Check(await sessions.Find(rotated, default) == null, "logout revokes server session");
    token = await sessions.Create(userId, null, default);
    await db.ExecuteAsync("UPDATE user_sessions SET expires_at = CURRENT_TIMESTAMP - INTERVAL '1 second'");
    Check(await sessions.Find(token, default) == null, "expired session rejected");
    Console.WriteLine("PASS isolated PostgreSQL registration rollback, uniqueness, hashing, session rotation/expiry/revocation, repeatable migration");

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders(); builder.Logging.AddConsole(); builder.Logging.SetMinimumLevel(LogLevel.Error);
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration["Authentication:AllowedOrigins:0"] = "https://frontend.example.test";
    builder.Configuration["ConnectionStrings:AlexandriaConnectionString"] = scoped;
    builder.AddAccountAuthentication(scoped);
    builder.AddLeagueRegistration(scoped);
    builder.Services.AddControllersWithViews().AddApplicationPart(typeof(AccountSessionController).Assembly);
    builder.Services.AddScoped<IUserService>(_ => new UserService(scoped, new IntakeValidator()));
    builder.Services.AddScoped<IUserOperations>(_ => new UserOperations(null!, null!, null!, null!));
    builder.Services.AddScoped<CommandProcessor>();
    var legacyLeagueChecks = new LegacyLeagueChecks();
    legacyLeagueChecks.Configure(builder.Services);
    var operationId = Guid.NewGuid();
    var ownedCheckpoint = new BracketProcessingCheckpoint {
        RequestKey = "test", OperationId = operationId,
        Data = new BracketVictoryPathData { TournamentLinkID = 1, EventLinkID = 1, EntrantSetCards = [],
            PlayerTournamentCard = new PlayerTournamentCard { PlayerID = user.PlayerId!.Value, PlayerName = "test", PlayerResults = [] } }
    };
    var onboardCalls = 0;
    builder.Services.AddSingleton(Proxy.For<IPlayerOperations>((method, arguments) => {
        if (method == nameof(IPlayerOperations.OnboardBracketPathByBracketSlug)) {
            onboardCalls++;
            return Task.FromResult(new PlayerOnboardResult { Status = "Pending", OperationId = operationId, Response = "Waiting" });
        }
        Check(arguments?.Length == 2 && (int?)arguments[1] == user.PlayerId,"controller passes session ownership into the application service");
        return Task.FromResult<PlayerOnboardResult?>((int?)arguments![1] != ownedCheckpoint.Data.PlayerTournamentCard.PlayerID ? null
            : new PlayerOnboardResult { Status = "Completed", OperationId = operationId, Response = "Done" });
    }));
    builder.Services.AddSingleton(Proxy.For<IPlayerQueryService>((_, _) => throw new Exception("Unexpected player query")));
    builder.Services.AddSingleton(Proxy.For<IBracketCheckpointStore>((_, _) => Task.FromResult<BracketProcessingCheckpoint?>(ownedCheckpoint)));
    await using var app = builder.Build();
    // Loopback test transport only; exercise the HTTPS cookie policy without a certificate.
    app.Use((context, next) => { context.Request.Scheme = "https"; return next(context); });
    app.UseCors("AccountFrontend");
    app.UseAuthentication(); app.UseRateLimiter(); app.UseAuthorization(); app.MapControllers();
    await app.StartAsync();
    using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
    };
    Check((await client.GetAsync("/api/user/Session")).StatusCode == HttpStatusCode.Unauthorized, "anonymous session is 401, no redirect");
    Check((await client.PostAsJsonAsync("/api/user/Login", new { email = "case@example.test", password })).StatusCode == HttpStatusCode.BadRequest, "login requires CSRF");
    var csrfResponse = await client.GetAsync("/api/user/Csrf");
    var csrf = (await csrfResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestToken").GetString();
    var csrfCookie = Cookie(csrfResponse, "__Host-sengoku-csrf");
    var beforeInvalidHttpEmails = await db.QuerySingleAsync<(int Users, int Players)>(
        "SELECT (SELECT count(*)::int FROM users), (SELECT count(*)::int FROM players)");
    foreach (var email in InvalidEmails().Take(2))
    {
        using var invalidRegistration = new HttpRequestMessage(HttpMethod.Post, "/api/user/CreateUser") {
            Content = JsonContent.Create(new { userName = "Invalid email", email, password }) };
        invalidRegistration.Headers.Add("Cookie", csrfCookie);
        invalidRegistration.Headers.Add("X-CSRF-TOKEN", csrf);
        using var rejected = await client.SendAsync(invalidRegistration);
        Check(rejected.StatusCode == HttpStatusCode.BadRequest, "consecutive-dot email returns HTTP 400 with valid CSRF");
        Check(!rejected.Headers.Contains("Set-Cookie"), "rejected registration creates no session cookie");
    }
    Check(await db.QuerySingleAsync<(int Users, int Players)>(
        "SELECT (SELECT count(*)::int FROM users), (SELECT count(*)::int FROM players)") == beforeInvalidHttpEmails,
        "HTTP email validation creates no user or orphan player");
    Console.WriteLine("PASS HTTP email validation rejects consecutive dots without database or session side effects");
    var registration = new HttpRequestMessage(HttpMethod.Post, "/api/user/CreateUser") {
        Content = JsonContent.Create(new { userName = "HTTP account", email = "First.Last+http@Example.test", password }) };
    registration.Headers.Add("Cookie", csrfCookie); registration.Headers.Add("X-CSRF-TOKEN", csrf);
    var registered = await client.SendAsync(registration);
    Check(registered.StatusCode == HttpStatusCode.OK, "HTTP registration");
    var registeredBody = await registered.Content.ReadFromJsonAsync<JsonElement>();
    Check(registeredBody.GetProperty("userId").GetInt32() > 0 && registeredBody.GetProperty("playerId").GetInt32() > 0, "registration returns both local IDs");
    Check(await db.ExecuteScalarAsync<string>("SELECT email FROM users WHERE id=@id",
        new { id = registeredBody.GetProperty("userId").GetInt32() }) == "first.last+http@example.test",
        "HTTP registration accepts and normalizes single dots and plus tags");
    Check(!registered.Headers.Contains("Set-Cookie"), "registration does not claim a login session");
    var login = new HttpRequestMessage(HttpMethod.Post, "/api/user/Login") { Content = JsonContent.Create(new { email = "case@example.test", password }) };
    login.Headers.Add("Cookie", csrfCookie); login.Headers.Add("X-CSRF-TOKEN", csrf);
    var response = await client.SendAsync(login);
    Check(response.StatusCode == HttpStatusCode.OK, "valid login");
    var sessionCookie = Cookie(response, SessionAuthenticationHandler.CookieName);
    var setCookie = response.Headers.GetValues("Set-Cookie").Single();
    Check(setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase), "secure HttpOnly session cookie");
    client.DefaultRequestHeaders.Add("Cookie", sessionCookie + "; " + csrfCookie);
    var session = await client.GetAsync("/api/user/Session");
    Check(session.StatusCode == HttpStatusCode.OK && !(await session.Content.ReadAsStringAsync()).Contains("password", StringComparison.OrdinalIgnoreCase), "session returns safe account data");
    var authedCsrf = await client.GetAsync("/api/user/Csrf");
    csrf = (await authedCsrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestToken").GetString();
    await using (var registrationScope = app.Services.CreateAsyncScope())
        await LeagueRegistrationChecks.Run(client, db, userId, user.PlayerId!.Value, csrf!,
            registrationScope.ServiceProvider.GetRequiredService<SengokuProvider.Library.Services.Leagues.ILeagueRegistrationService>());
    await legacyLeagueChecks.Run(client, db, userId, csrf!);
    await db.ExecuteAsync("UPDATE users SET user_link=876630, startgg_verified_user_id=876630, startgg_verified_at=now(), startgg_profile='{\"slug\":\"user/test\"}' WHERE id=@userId", new { userId });
    await db.ExecuteAsync("UPDATE players SET startgg_link=456,user_link=876630 WHERE id=@id", new { id=user.PlayerId });
    foreach (var localPlayerId in new[] { user.PlayerId!.Value + 1, user.PlayerId.Value })
    {
        var onboard = new HttpRequestMessage(HttpMethod.Post, "/api/players/OnboardBracketPathByBracketSlug") {
            Content = JsonContent.Create(new { bracketSlug = "test bracket", playerId = localPlayerId }) };
        onboard.Headers.Add("X-CSRF-TOKEN", csrf);
        var onboardResponse = await client.SendAsync(onboard);
        Check(onboardResponse.StatusCode == (localPlayerId == user.PlayerId ? HttpStatusCode.Accepted : HttpStatusCode.Forbidden), "bracket write ownership");
    }
    Check(onboardCalls == 1, "unauthorized player never reaches onboarding workflow");
    using (var invalidOnboard = new HttpRequestMessage(HttpMethod.Post, "/api/players/OnboardBracketPathByBracketSlug") {
        Content = JsonContent.Create(new { bracketSlug = "", playerId = user.PlayerId!.Value }) })
    {
        invalidOnboard.Headers.Add("X-CSRF-TOKEN", csrf);
        using var invalidResponse = await client.SendAsync(invalidOnboard);
        Check(invalidResponse.StatusCode == HttpStatusCode.BadRequest && onboardCalls == 1, "invalid bracket command never reaches onboarding workflow");
    }
    Check((await client.GetAsync($"/api/players/BracketProcessing/{operationId}")).StatusCode == HttpStatusCode.OK, "owned operation readable");
    ownedCheckpoint.Data.PlayerTournamentCard.PlayerID++;
    Check((await client.GetAsync($"/api/players/BracketProcessing/{operationId}")).StatusCode == HttpStatusCode.NotFound, "other player's operation hidden");
    var logout = new HttpRequestMessage(HttpMethod.Post, "/api/user/Logout"); logout.Headers.Add("X-CSRF-TOKEN", csrf);
    Check((await client.SendAsync(logout)).StatusCode == HttpStatusCode.NoContent, "logout");
    Check((await client.GetAsync("/api/user/Session")).StatusCode == HttpStatusCode.Unauthorized, "replayed cookie rejected after logout");
    foreach (var origin in new[] { "https://frontend.example.test", "https://evil.example.test" })
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/user/Login");
        request.Headers.Add("Origin", origin); request.Headers.Add("Access-Control-Request-Method", "POST");
        var cors = await client.SendAsync(request);
        Check(cors.Headers.Contains("Access-Control-Allow-Origin") == origin.Contains("frontend"), "CORS allowlist");
    }
    var throttled = false;
    for (var attempt = 0; attempt < 12; attempt++)
        throttled |= (await client.PostAsJsonAsync("/api/user/Login", new { email = "case@example.test", password = "wrong" })).StatusCode == HttpStatusCode.TooManyRequests;
    Check(throttled, "account entry rate limiting");
    await app.StopAsync();
    await E2EChecks.Run(scoped, db);
    Console.WriteLine("PASS HTTP anonymous rejection, CSRF, secure cookies, authenticated session, logout replay and CORS allowlist");
}
finally { await admin.ExecuteAsync($"DROP SCHEMA {schema} CASCADE"); }
static string[] InvalidEmails() => [
    "person..name@example.test", "person@sub..example.test", "person@example..test", "missing-at-sign"
];
static async Task CheckInvalidEmails(UserService users, string password)
{
    foreach (var email in InvalidEmails())
    {
        try
        {
            await users.CreateUser("Email validation", email, password);
            throw new Exception("Invalid registration email was accepted: " + email);
        }
        catch (ArgumentException ex) when (ex.Message == "Enter a valid username and email address.") { }
    }
}
static async Task CheckAccountConfiguration()
{
    var cases = new (string Name, string? Value, string[] Allowed, bool Reject)[] {
        ("missing", null, [], false),
        ("null", "null", [], false),
        ("empty array", "[]", [], false),
        ("empty scalar", "\"\"", [], false),
        ("explicit origins", "[\"https://frontend.example.test\",\"https://other.example.test:8443\"]",
            ["https://frontend.example.test", "https://other.example.test:8443"], false),
        ("null array entry", "[null]", [], true),
        ("mixed null entry", "[\"https://frontend.example.test\",null]", [], true),
        ("empty entry", "[\"\"]", [], true),
        ("blank entry", "[\"   \"]", [], true),
        ("non-string entry", "[42]", [], true),
        ("scalar instead of array", "\"https://frontend.example.test\"", [], false),
        ("insecure origin", "[\"http://frontend.example.test\"]", [], true),
        ("wildcard", "[\"*\"]", [], true),
        ("origin with path", "[\"https://frontend.example.test/path\"]", [], true)
    };
    foreach (var test in cases)
    {
        var builder = AccountJsonBuilder(test.Value == null ? "{}" : "{\"Authentication\":{\"AllowedOrigins\":" + test.Value + "}}");
        if (test.Reject)
        {
            try
            {
                builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
                throw new Exception("Invalid CORS configuration was accepted: " + test.Name);
            }
            catch (InvalidOperationException) { }
            continue;
        }
        builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
        await using var provider = builder.Services.BuildServiceProvider();
        var policy = provider.GetRequiredService<IOptions<CorsOptions>>().Value.GetPolicy("AccountFrontend")!;
        Check(policy.Origins.SequenceEqual(test.Allowed) && !policy.AllowAnyOrigin, test.Name + " retains an explicit CORS allowlist");
        Check(policy.SupportsCredentials == (test.Allowed.Length > 0), test.Name + " only enables credentials with explicit origins");
        foreach (var origin in test.Allowed) Check(policy.IsOriginAllowed(origin), test.Name + " allows its configured origin");
        Check(!policy.IsOriginAllowed("https://evil.example.test"), test.Name + " denies unrelated origins");
    }
    foreach (var value in new string?[] { null, "null", "\"Lax\"", "\"None\"", "\"\"", "\"Strict\"", "42" })
    {
        var builder = AccountJsonBuilder(value == null ? "{}" : "{\"Authentication\":{\"CookieSameSite\":" + value + "}}");
        if (value is "\"\"" or "\"Strict\"" or "42")
        {
            try
            {
                builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
                throw new Exception("Invalid SameSite configuration was accepted.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Authentication:CookieSameSite", StringComparison.Ordinal)) { }
        }
        else
        {
            builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
            var cookie = AccountAuthenticationConfiguration.SessionCookie(builder.Configuration);
            Check(cookie.Secure && cookie.HttpOnly && cookie.SameSite == (value == "\"None\"" ? Microsoft.AspNetCore.Http.SameSiteMode.None : Microsoft.AspNetCore.Http.SameSiteMode.Lax),
                "missing/null SameSite stays Lax and valid settings retain secure cookies");
        }
    }
    Console.WriteLine("PASS JSON authentication configuration: missing/null/empty origins deny cross-origin access, malformed origins fail closed, SameSite defaults preserve secure cookies");
}
static WebApplicationBuilder AccountJsonBuilder(string json)
{
    var builder = WebApplication.CreateBuilder();
    builder.Configuration.Sources.Clear();
    builder.Logging.ClearProviders();
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
    builder.Configuration.AddJsonStream(stream);
    return builder;
}
static void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); }
static string Cookie(HttpResponseMessage response, string name) => response.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith(name + "=")).Split(';')[0];

public class Proxy : DispatchProxy
{
    public Func<string, object?[]?, object?> InvokeMethod = null!;
    public static T For<T>(Func<string, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, Proxy>();
        ((Proxy)(object)proxy).InvokeMethod = handler;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => InvokeMethod(targetMethod!.Name, args);
}
