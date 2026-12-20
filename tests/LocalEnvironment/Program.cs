using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Dapper;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using LocalEnvironment;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Npgsql;
using SengokuDispatcher.API;
using SengokuDispatcher.Library.Configurations;
using SengokuDispatcher.Library.Services.Comms;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuDispatcher.Library.Services.Feeds;
using SengokuProvider.API;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Services.Users;
using SengokuProvider.Library.Services.Broadcasts;

if (args.Length == 0) throw new ArgumentException("Supply a local settings JSON path, optionally followed by --serve.");
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root != null && !File.Exists(Path.Combine(root.FullName, "SengokuProvider.API", "SengokuProvider.API.sln"))) root = root.Parent;
if (root == null) throw new DirectoryNotFoundException("Run the local harness from a source checkout.");
Directory.SetCurrentDirectory(root.FullName);
var serve = args.Contains("--serve");
var snapshot = args.Contains("--snapshot");
var validateDatabase = args.Contains("--validate-database");
if (snapshot && !serve) throw new ArgumentException("Snapshot mode is serve-only; regression checks require a fresh database.");
var liveIndex = Array.IndexOf(args, "--live-startgg-settings");
var operatorIndex = Array.IndexOf(args, "--junes-operator-connection");
LocalOperatorConnection? localOperator = null;
if (operatorIndex >= 0 && (!serve || snapshot || validateDatabase || liveIndex >= 0 || operatorIndex + 1 >= args.Length ||
    !LocalOperatorConnection.TryLoad(args[operatorIndex + 1], out localOperator)))
{
    Console.Error.WriteLine("Use -Serve with a disposable Docker database, synthetic Start.gg and a valid local Junes HTTPS handoff.");
    Environment.ExitCode = 1;
    return;
}
string? liveToken = null;
if (liveIndex >= 0)
{
    if (!serve || liveIndex + 1 >= args.Length) throw new ArgumentException("Live Start.gg requires --serve and a private settings file.");
    using var credentials = JsonDocument.Parse(await File.ReadAllTextAsync(args[liveIndex + 1]));
    var graphql = credentials.RootElement.GetProperty("GraphQLSettings");
    if (graphql.TryGetProperty("PlayerBearer", out var playerToken) && playerToken.ValueKind == JsonValueKind.String)
        liveToken = playerToken.GetString();
    if (string.IsNullOrWhiteSpace(liveToken) && graphql.TryGetProperty("Bearer", out var bearers))
        liveToken = bearers.ValueKind == JsonValueKind.Array
            ? bearers.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            : bearers.ValueKind == JsonValueKind.String ? bearers.GetString() : null;
    if (string.IsNullOrWhiteSpace(liveToken)) throw new ArgumentException("A private Start.gg bearer is required for live mode.");
}
if (!serve && !validateDatabase) await ControllerBoundaryChecks.Run();
using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(args[0]));
if (settings.RootElement.TryGetProperty("LocalDatabaseSnapshot", out var provenance) != snapshot)
    throw new InvalidOperationException("Snapshot settings require --serve --snapshot and provenance from LocalDatabase.ps1.");
if (snapshot)
{
    if (provenance.ValueKind != JsonValueKind.Object
        || !provenance.TryGetProperty("FormatVersion", out var formatVersion)
        || formatVersion.ValueKind != JsonValueKind.Number
        || !formatVersion.TryGetInt32(out var version) || version != 1)
        throw new InvalidOperationException("Snapshot provenance is invalid. Use LocalDatabase.ps1.");
    foreach (var key in new[] { "PackageVersion", "ManifestSha256", "DatasetKind", "SourceRevision", "RestoreToken" })
        if (!provenance.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException("Snapshot provenance is invalid. Use LocalDatabase.ps1.");
    if (!Guid.TryParse(provenance.GetProperty("RestoreToken").GetString(), out _))
        throw new InvalidOperationException("Snapshot provenance is invalid. Use LocalDatabase.ps1.");
}
var connection = settings.RootElement.GetProperty("ConnectionStrings").GetProperty("AlexandriaConnectionString").GetString()!;
var cs = new NpgsqlConnectionStringBuilder(connection);
if (cs.Host is not ("127.0.0.1" or "localhost" or "::1") || cs.Database?.StartsWith("sengoku_local", StringComparison.Ordinal) != true)
    throw new InvalidOperationException("This harness requires a loopback database named sengoku_local*. It cannot run against QA.");
var runtime = Path.GetDirectoryName(Path.GetFullPath(args[0]))!;
await using var db = new NpgsqlConnection(connection);
await db.OpenAsync();
if (snapshot)
{
    if (!await db.ExecuteScalarAsync<bool>("SELECT to_regclass('sengoku_local_control.snapshot_metadata') IS NOT NULL"))
        throw new InvalidOperationException("Snapshot provenance is invalid or restoration is incomplete. Use LocalDatabase.ps1.");
    var matches = await db.ExecuteScalarAsync<bool>("""
        SELECT EXISTS(SELECT FROM sengoku_local_control.snapshot_metadata
            WHERE singleton = true AND package_version = @version AND manifest_sha256 = @sha
              AND dataset_kind = @kind AND source_revision = @revision AND restore_token = @token)
        """, new {
            version = provenance.GetProperty("PackageVersion").GetString(),
            sha = provenance.GetProperty("ManifestSha256").GetString(),
            kind = provenance.GetProperty("DatasetKind").GetString(),
            revision = provenance.GetProperty("SourceRevision").GetString(),
            token = provenance.GetProperty("RestoreToken").GetString()
        });
    if (!matches) throw new InvalidOperationException("Snapshot settings do not match the restored database. Use LocalDatabase.ps1.");
}
else
{
    if (await db.ExecuteScalarAsync<bool>("SELECT to_regclass('sengoku_local_control.snapshot_metadata') IS NOT NULL"))
        throw new InvalidOperationException("A persistent snapshot cannot be reseeded by the deterministic harness.");
}
if (validateDatabase)
{
    Console.WriteLine("Local database provenance validated; no setup or hosts were started.");
    return;
}
string[] localMigrations = ["004_league_scoring.sql", "005_CatalogIntegrity.sql", "006_PlayerIntakeOutbox.sql", "007_RequestScheduler.sql"];
// The first Junes 010 snapshot predates the optional Worker projection. Do not
// install it into a database that has only the original private SQL bundle.
const string bracketCatalogMigration = "008_JunesBracketCatalog.sql";
var bracketCatalogPath = Path.Combine("database/migrations", bracketCatalogMigration);
var hasBracketCatalog = File.Exists(bracketCatalogPath);
if (hasBracketCatalog)
    localMigrations = [.. localMigrations, bracketCatalogMigration];
// Fail before applying any migrations if the artifact predates a required contract.
foreach (var migration in localMigrations)
{
    var file = new FileInfo(Path.Combine("database/migrations", migration));
    if (!file.Exists || file.Length == 0)
        throw new FileNotFoundException($"The local migration {migration} is missing or empty. Sync the private database artifact before starting the current backend.");
}
if (snapshot)
{
    // Apply repeatable contracts only to this verified local copy, never fixture seeds.
    foreach (var migration in localMigrations)
    {
        var migrationPath = Path.Combine("database/migrations", migration);
        var migrationBytes = await File.ReadAllBytesAsync(migrationPath);
        var migrationSql = System.Text.Encoding.UTF8.GetString(migrationBytes).TrimStart('\uFEFF');
        await db.ExecuteAsync(migrationSql, commandTimeout: 90);
        var migrationHash = Convert.ToHexString(SHA256.HashData(migrationBytes)).ToLowerInvariant();
        Console.WriteLine($"Applied local migration {migration} (SHA256 {migrationHash}); the source snapshot is unchanged.");
    }
}
if (!snapshot)
{
    if (!serve) await ControllerBoundaryChecks.CheckCoOpPersistence(connection);
    if (!await db.ExecuteScalarAsync<bool>("SELECT to_regclass('public.user_sessions') IS NOT NULL"))
        await db.ExecuteAsync(await File.ReadAllTextAsync("database/schema/local-baseline.sql"), commandTimeout: 60);
    await db.ExecuteAsync(await File.ReadAllTextAsync("database/schema/local-seed.sql"), new { password = AccountPassword.Hash("LocalOnly-12345!") });
    await db.ExecuteAsync(await File.ReadAllTextAsync("database/migrations/003_bracket_runner_snapshots.sql"));
    await db.ExecuteAsync(await File.ReadAllTextAsync("database/migrations/004_league_scoring.sql"));
    await db.ExecuteAsync("""
        INSERT INTO games(id,game_name) VALUES(33945,'Guilty Gear Strive'),(48548,'Granblue Fantasy Versus Rising'),(43868,'Street Fighter 6')
        ON CONFLICT DO NOTHING;
        """);

    // Synthetic leagues for browser membership checks. Only the local harness seeds these.
    await db.ExecuteAsync("""
        INSERT INTO organizations(id,org_name) VALUES(900011,'Local League Organizer') ON CONFLICT DO NOTHING;
        INSERT INTO leagues(id,name,org_id,start_date,end_date,game,active) VALUES
        (900021,'Local Starter League',900011,CURRENT_DATE,CURRENT_DATE+30,33945,true),
        (900022,'Local Closed League',900011,CURRENT_DATE,CURRENT_DATE+30,33945,false)
        ON CONFLICT DO NOTHING;
        """);

    await LeagueReadChecks.Seed(db);
    // Preserve deliberate legacy-null reader fixtures before the NOT VALID guards.
    // Every subsequent catalog write, including the new regression checks, is constrained.
    await db.ExecuteAsync(await File.ReadAllTextAsync("database/migrations/005_CatalogIntegrity.sql"), commandTimeout: 90);
    await db.ExecuteAsync(await File.ReadAllTextAsync("database/migrations/006_PlayerIntakeOutbox.sql"), commandTimeout: 90);
    await db.ExecuteAsync(await File.ReadAllTextAsync("database/migrations/007_RequestScheduler.sql"), commandTimeout: 90);
    if (hasBracketCatalog)
        await db.ExecuteAsync(await File.ReadAllTextAsync(bracketCatalogPath), commandTimeout: 90);
    if (!serve)
    {
        if (hasBracketCatalog)
            await JunesBracketCatalogChecks.Run(db);
        else
            Console.WriteLine("SKIP Junes bracket catalog v1 (private migration 008 unavailable).");
        await RequestSchedulerChecks.Run(connection);
        await PostgresPoolChecks.Run(connection);
        await CatalogIntakeChecks.Run(connection);
        await PlayerIntakeOutboxChecks.Run(connection);
        await PlayerWriteChecks.Run(connection);
        await PlayerReceiptChecks.Run(connection);
    }
}

using var rsa = RSA.Create(2048);
var certificateRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback);
certificateRequest.CertificateExtensions.Add(san.Build());
certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
using var generatedCertificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(2));
// Schannel requires an imported key handle; do not install a trusted certificate or weaken HTTPS cookies.
using var certificate = X509CertificateLoader.LoadPkcs12(generatedCertificate.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
var external = new ExternalServices();
var vip = new VipSessionChecks();
var graphQlEndpoint = liveToken == null ? "https://startgg.local.test/graphql" : "https://api.start.gg/gql/alpha";
var liveFailureFile = Path.Combine(runtime, "startgg-unavailable");
var bus = new MemoryBus();
const string serviceKey = "local-only-dispatcher-key-12345678901234567890";
string? artworkHost = null;

WebApplicationBuilder Builder(bool dispatcher, int port)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", Args = [],
        WebRootPath = dispatcher ? null : Path.Combine(root.FullName, "SengokuProvider.API", "wwwroot") });
    // Do not inherit the developer's appsettings, environment credentials or user secrets.
    builder.Configuration.Sources.Clear();
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
        ["ConnectionStrings:AlexandriaConnectionString"] = connection,
        ["Dispatcher:ApiKey"] = serviceKey,
        ["Junes:VipAdmin:BaseUrl"] = "https://junes.example.test",
        ["Junes:VipAdmin:GatewayKey"] = VipSessionChecks.GatewayKey,
        ["Dispatcher:ServiceBusEnabled"] = "true", ["Dispatcher:SchedulingEnabled"] = "false", ["Dispatcher:DiscordEnabled"] = "false",
        ["LeagueScoring:RefreshEnabled"] = "false",
        ["EventFeeds:DeliveryEnabled"] = "true", ["EventFeeds:CommsDeliverablesEnabled"] = "true",
        ["EventFeeds:AssetsBaseUrl"] = artworkHost,
        ["Authentication:DataProtectionKeyPath"] = Path.Combine(runtime, "keys", dispatcher ? "dispatcher" : "provider"),
        ["StartggOAuth:ClientId"] = "local-only", ["StartggOAuth:ClientSecret"] = "local-only",
        ["StartggOAuth:RedirectUri"] = "https://localhost:4200/api/user/Startgg/Callback",
        ["GraphQLSettings:Endpoint"] = graphQlEndpoint, ["GraphQLSettings:EventBearer"] = liveToken ?? "local-only",
        ["GraphQLSettings:PlayerBearer"] = liveToken ?? "local-only", ["GraphQLSettings:Bearer:0"] = liveToken ?? "local-only",
        ["Authentication:AllowedOrigins:0"] = "https://localhost:4200",
        ["ServiceBusSettings:AzureWebJobsServiceBus"] = "Endpoint=sb://unused/;SharedAccessKeyName=unused;SharedAccessKey=dGVzdA==",
        ["ServiceBusSettings:CommsDeliverablesConnection"] = "Endpoint=sb://unused/;SharedAccessKeyName=unused;SharedAccessKey=dGVzdA==",
        ["ServiceBusSettings:EventReceivedQueue"] = "events", ["ServiceBusSettings:PlayerReceivedQueue"] = "players", ["ServiceBusSettings:LegendReceivedQueue"] = "legends"
    });
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port, listen => { if (!dispatcher) listen.UseHttps(certificate); }));
    return builder;
}
void ExternalOverrides(IServiceCollection services)
{
    services.AddHttpClient<JunesVipClient>().ConfigurePrimaryHttpMessageHandler(() => vip);
    services.AddSingleton<ServiceBusClient>(bus);
    services.AddKeyedSingleton<ServiceBusClient>("comms", bus);
    services.AddHttpClient("StartggOAuth").ConfigurePrimaryHttpMessageHandler(external.Handler).RemoveAllLoggers();
    services.AddHttpClient("DiscordFeedOAuth").ConfigurePrimaryHttpMessageHandler(external.Handler);
    services.AddHttpClient<IEventFeedOutlet, DiscordEventFeedOutlet>().ConfigurePrimaryHttpMessageHandler(external.Handler).RemoveAllLoggers();
    services.AddHttpClient<IDiscordWebhookHandler, DiscordWebhookHandler>().ConfigurePrimaryHttpMessageHandler(external.Handler).RemoveAllLoggers();
    services.AddScoped(_ => new GraphQLHttpClient(new GraphQLHttpClientOptions { EndPoint = new Uri(graphQlEndpoint), EnableAutomaticPersistedQueries = _ => false },
        new NewtonsoftJsonSerializer(), new HttpClient(liveToken == null ? external.Handler() : new LiveStartggTransport(liveFailureFile))));
}
static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
var dispatcher = DispatcherApplication.Build(Builder(true, serve ? 7081 : 0), ExternalOverrides);
await dispatcher.StartAsync();
var dispatcherUrl = Address(dispatcher);
var providerBuilder = Builder(false, serve ? 7028 : 0);
providerBuilder.Configuration["Dispatcher:BaseUrl"] = dispatcherUrl;
localOperator?.Configure(providerBuilder.Configuration);
if (localOperator != null && args.Contains("--test-live-networks"))
    providerBuilder.Configuration["Junes:Operations:LiveNetworksEnabled"] = "true";
await using var provider = ProviderApplication.Build(providerBuilder, services =>
{
    ExternalOverrides(services);
    // Only this disposable loopback host serves the local Angular proxy and the
    // pinned CLI (no Origin). Session, Admin identity and CSRF still run normally.
    const string localSite = "https://localhost:4200";
    const string policyName = AccountAuthenticationConfiguration.OperatorOriginPolicy;
    services.AddAuthorization(options => options.AddPolicy(policyName, policy => policy
        .RequireAuthenticatedUser()
        .RequireAssertion(context => context.Resource is HttpContext http &&
            http.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer) &&
            (http.Request.Headers.Origin.Count == 0 ||
                http.Request.Headers.Origin is { Count: 1 } origin && origin[0] == localSite))));
    services.AddCors(options => options.AddPolicy(policyName, policy =>
        policy.WithOrigins(localSite).AllowAnyHeader().WithMethods("GET", "POST").AllowCredentials()));
    localOperator?.PinTransport(services);
});
provider.MapGet("/_local/messages", () => Results.Ok(external.Digests.ToArray()));
provider.MapGet("/_local/environment", () => Results.Ok(new {
    startgg = liveToken == null ? "synthetic" : "live", database = "isolated", deliveries = "captured",
    dataset = snapshot ? provenance.GetProperty("DatasetKind").GetString() : "synthetic-fixtures",
    datasetVersion = snapshot ? provenance.GetProperty("PackageVersion").GetString() : null
}));
await provider.StartAsync();
artworkHost = Address(provider);
dispatcher.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DiscordFeedPresentationOptions>>().Value.AssetsBaseUrl = artworkHost;
// This route and all mock transports exist only in the test executable, never in either deployment.
Console.WriteLine($"Local Provider: {Address(provider)}; Dispatcher: {dispatcherUrl}");
if (localOperator == null)
    Console.WriteLine(snapshot ? "Use the synthetic account supplied by the snapshot policy; Discord and Service Bus remain captured locally."
        : "Synthetic login: admin@local.test / LocalOnly-12345!; Discord and Service Bus remain captured locally.");
Console.WriteLine(liveToken == null ? "Start.gg transport: synthetic." : "Start.gg transport: LIVE read-only GraphQL; OAuth remains synthetic.");

try
{
    if (!snapshot)
    using (var leagueClient = new HttpClient(new HttpClientHandler {
        ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
    }) { BaseAddress = new Uri(Address(provider)) })
        await LeagueReadChecks.Run(leagueClient);
    if (serve)
    {
        if (localOperator != null)
        {
            await LocalOperatorConnection.ServeAsync(provider, dispatcher, Address(provider), certificate);
            return;
        }
        Console.WriteLine(snapshot
            ? "Use the Local Postman environment. Ctrl+C stops the hosts; the snapshot database persists. Use LocalDatabase.ps1 -Action Stop to stop it."
            : "Use the Local Postman environment. Stop with Ctrl+C; the launcher shuts down its database.");
        await Task.WhenAll(provider.WaitForShutdownAsync(), dispatcher.WaitForShutdownAsync());
        return;
    }
    void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    async Task WaitFor(Func<Task<bool>> condition, string message)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(90);
        do { if (await condition()) return; await Task.Delay(1000); } while (DateTimeOffset.UtcNow < until);
        throw new Exception(message);
    }
    await vip.Run(new Uri(Address(provider)), certificate);
    var cookies = new CookieContainer();
    using var client = new HttpClient(new HttpClientHandler {
        CookieContainer = cookies,
        ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
    }) { BaseAddress = new Uri(Address(provider)) };
    async Task Csrf()
    {
        using var response = await client.GetAsync("/api/user/Csrf"); response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", body.RootElement.GetProperty("requestToken").GetString());
    }
    async Task RejectCoOpPayloads(string identityState)
    {
        foreach (var payload in new[] { "", "null", "{", "{}", JsonSerializer.Serialize(new {
            userId = 7, userName = "test", operationName = "test", fundingGoal = 1, currentItems = Array.Empty<int>(), collabUserIds = Array.Empty<int>()
        }) })
        {
            using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/orgs/CreateTravelCoOp", content);
            Check(response.StatusCode == HttpStatusCode.Unauthorized, identityState + " co-op request must be rejected regardless of payload");
        }
    }
    Check((await client.GetAsync("/api/user/Session")).StatusCode == HttpStatusCode.Unauthorized, "Anonymous session accepted");
    await RejectCoOpPayloads("Anonymous");
    Check((await client.PostAsJsonAsync("/api/user/Login", new { email = "admin@local.test", password = "LocalOnly-12345!" })).StatusCode == HttpStatusCode.BadRequest, "Login accepted without CSRF");
    await Csrf();
    (await client.PostAsJsonAsync("/api/user/Login", new { email = "admin@local.test", password = "LocalOnly-12345!" })).EnsureSuccessStatusCode();
    Check(cookies.GetCookies(client.BaseAddress)[SessionAuthenticationHandler.CookieName]?.Secure == true, "Secure session cookie missing");
    var sessionForReplay = cookies.GetCookies(client.BaseAddress)[SessionAuthenticationHandler.CookieName]!.Value;
    (await client.GetAsync("/api/user/Session")).EnsureSuccessStatusCode();
    await Csrf(); // Antiforgery token changes when the anonymous client becomes authenticated.
    using (var membership = await client.GetAsync("/api/leagues/900021/registration"))
    {
        membership.EnsureSuccessStatusCode();
        var body = await membership.Content.ReadFromJsonAsync<JsonElement>();
        Check(body.GetProperty("leagueId").GetInt32() == 900021 && !body.GetProperty("registered").GetBoolean(),
            "Registration service did not resolve through the production Provider bootstrap");
    }
    using var created = await client.PostAsJsonAsync("/api/event-feeds/create", new {
        name = "Local E2E Feed", enabled = true, providers = new[] { "Discord" }, schedule = new { mode = "OnInsert" },
        filter = new { gameIds = new[] { 33945, 48548 }, regionIds = new[] { "southeast" }, maxEvents = 5 }
    });
    created.EnsureSuccessStatusCode();
    using var definition = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
    var feedId = definition.RootElement.GetProperty("id").GetGuid();
    using var connected = await client.PostAsJsonAsync("/api/event-feeds/discord/webhook", new { feedId, webhookUrl = ExternalServices.Webhook });
    connected.EnsureSuccessStatusCode();
    using var subscriptionBody = JsonDocument.Parse(await connected.Content.ReadAsStringAsync());
    var subscriptionId = subscriptionBody.RootElement.GetProperty("id").GetGuid();
    Check(external.Acknowledgements == 1, "Connection acknowledgement did not use the local Discord stub");
    using var intake = await client.PostAsJsonAsync("/api/events/LinkTournamentByEventIdCommand", new { eventLinkId = 900001, topic = 0 });
    intake.EnsureSuccessStatusCode();
    await WaitFor(async () => await db.ExecuteScalarAsync<bool>("""
        SELECT count(*)=3 AND count(DISTINCT tournament_link)=3 AND bool_and(
            sent_at IS NOT NULL AND completed_at IS NOT NULL AND attempts=1 AND blocked_at IS NULL)
        FROM public.player_intake_outbox WHERE event_link=900001
        """), "Expected durable player receipts for all three catalog brackets");
    Check(external.PlayerIntakes.Order().SequenceEqual([900002, 900003, 900004]),
        "The hosted outbox must deliver each real player bracket once");
    Check(await db.ExecuteScalarAsync<bool>("""
        SELECT EXISTS (
            SELECT FROM standings s JOIN players p ON p.id = s.player_id
            WHERE s.entrant_id = 1950700011 AND s.tournament_link = 900002
              AND p.startgg_link = 1950700013 AND p.user_link = 1950700014
              AND s.placement = 1 AND s.gained_points > 0 AND s.last_updated = p.last_updated
        )
        """), "A completed player receipt must preserve the entrant, owner and standing from the same capture");
    Console.WriteLine("PASS hosted player intake persists singles and completes valid empty brackets");
    await WaitFor(async () => await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM event_feed_deliveries WHERE subscription_id=@subscriptionId AND status='Sent')", new { subscriptionId }), "No confirmed local delivery");
    Check(external.GraphQlCalls > 0 && external.Digests.Count == 1, "Real intake-to-digest workflow did not reach the mock external services exactly once");
    var message = external.Digests.Single();
    var timeline = message.ToString();
    Check(message.GetProperty("flags").GetInt32() == 32768 && timeline.Contains("Guilty Gear Strive") && timeline.Contains("Granblue Fantasy Versus Rising")
        && !timeline.Contains("Street Fighter 6"), "Timeline did not respect selected games");
    Check(message.GetProperty("components")[0].GetProperty("components")[1].GetProperty("items")[0].GetProperty("media")
        .GetProperty("url").GetString() == artworkHost + "/assets/game-headers/33945.jpg", "Local delivery did not use the actual artwork host");
    Check(timeline.Contains(external.BracketStart.ToUnixTimeSeconds().ToString()) && timeline.Contains(external.BracketStart.AddHours(2).ToUnixTimeSeconds().ToString()),
        "Bracket start times were lost between GraphQL intake and notification");
    Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM event_feed_edition_history WHERE subscription_id=@subscriptionId", new { subscriptionId }) == 1,
        "Multi-game tournament consumed more than one edition");
    await ControllerBoundaryChecks.CheckFeedHistoryAccess(client, certificate, db, feedId, subscriptionId);
    foreach (var art in new[] { "33945.jpg", "1386.jpg", "43868.jpg", "49783.png", "17.jpg", "4985.png", "48548.jpg", "610.jpg", "36963.jpg", "5582.jpg", "48599.jpg", "287.jpg", "1.jpg" })
        Check((await client.GetAsync("/assets/game-headers/" + art)).IsSuccessStatusCode, "Public game artwork unavailable: " + art);
    Check(bus.Published > 0 && bus.Completed > 0 && bus.DeadLetters.IsEmpty, "Change outbox/broker settlement failed");
    await WaitFor(async () => (await client.GetAsync("/health/ready")).IsSuccessStatusCode, "Readiness did not become healthy");
    using var internalClient = new HttpClient { BaseAddress = new Uri(dispatcherUrl) };
    Check((await internalClient.GetAsync("/internal/health/ready")).StatusCode == HttpStatusCode.Unauthorized, "Readiness leaked internal details anonymously");
    using (var scope = dispatcher.Services.CreateScope())
    {
        var wrongKeys = new DispatcherReadiness(dispatcher.Configuration, new EphemeralDataProtectionProvider(),
            scope.ServiceProvider.GetRequiredService<WorkerActivity>(), scope.ServiceProvider);
        Check(!(await wrongKeys.Check(default)).Checks["destinationKeys"], "Readiness missed the QA missing-key failure");
        var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
        var staleWorkers = new DispatcherReadiness(dispatcher.Configuration, protection, new WorkerActivity(), scope.ServiceProvider);
        Check((await staleWorkers.Check(default)).Status == "unready", "Readiness accepted workers that have never completed a cycle");
        try
        {
            bus.Available = false;
            Check(!(await scope.ServiceProvider.GetRequiredService<DispatcherReadiness>().Check(default)).Checks["queues"], "Readiness missed a broker failure");
        }
        finally { bus.Available = true; }
    }
    var guardConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
        ["ConnectionStrings:AlexandriaConnectionString"] = "Host=alexandia-qa.postgres.database.azure.com;Database=qa;Username=unused"
    }).Build();
    try { DispatcherEnvironmentGuard.Validate(guardConfig); throw new Exception("Local QA guard failed"); }
    catch (InvalidOperationException ex) when (ex.Message.StartsWith("Only the sengoku-dispatcher")) { }

    // Restart the actual Dispatcher host using the same persistent local ring and HTTP address.
    await dispatcher.StopAsync(); await dispatcher.DisposeAsync();
    dispatcher = DispatcherApplication.Build(Builder(true, new Uri(dispatcherUrl).Port), ExternalOverrides);
    await dispatcher.StartAsync();
    await WaitFor(async () => (await client.GetAsync("/health/ready")).IsSuccessStatusCode, "Keys or worker readiness did not survive restart");
    (await client.GetAsync("/api/user/Session")).EnsureSuccessStatusCode();
    Check(external.Digests.Count == 1, "Restart duplicated a previously delivered edition");
    Check(external.PlayerIntakes.Count == 3, "Restart repeated completed player work");
    // BracketRunner: analyst identity, public reads, cooldown, and the real automatic worker.
    using (var publicClient=new HttpClient(new HttpClientHandler {
        ServerCertificateCustomValidationCallback=(_,presented,_,_)=>presented?.Thumbprint==certificate.Thumbprint
    }) {BaseAddress=client.BaseAddress})
    {
        var body=new {eventSlug="tournament/local-anime/event/strive",startggPlayerId=900502,forceRefresh=false};
        Check((await publicClient.PostAsJsonAsync("/api/players/BracketRunner/Snapshots",body)).StatusCode==HttpStatusCode.Unauthorized,
            "anonymous snapshot generation accepted");
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Check((await client.PostAsJsonAsync("/api/players/BracketRunner/Snapshots",body)).StatusCode==HttpStatusCode.BadRequest,
            "snapshot generation accepted without CSRF");
        await Csrf();
        using var events=await client.PostAsJsonAsync("/api/players/BracketRunner/Lookup",new {tournamentSlug="tournament/local-anime"});
        events.EnsureSuccessStatusCode();
        using var eventChoices=JsonDocument.Parse(await events.Content.ReadAsStringAsync());
        Check(eventChoices.RootElement.GetProperty("events").GetArrayLength()==2,"multi-event tournament was not returned for explicit selection");
        foreach (var (slug, expectedStatus, expectedCalls, expectedMessage) in new[] {
            ("tournament/invalid-missing", HttpStatusCode.BadRequest, 1, "Tournament not found or its events are not public."),
            ("tournament/invalid-doubles/event/doubles", HttpStatusCode.BadRequest, 1, "A public singles event is required."),
            ("tournament/invalid-download/event/singles", HttpStatusCode.ServiceUnavailable, 3, "Start.gg lookup is temporarily unavailable.") })
        {
            var before = external.BracketValidationQueries.GetValueOrDefault(slug);
            using var lookup = await client.PostAsJsonAsync("/api/players/BracketRunner/Lookup", new { tournamentSlug = slug, playerName = "Mirror" });
            var error = await lookup.Content.ReadFromJsonAsync<JsonElement>();
            Check(lookup.StatusCode == expectedStatus && error.GetProperty("response").GetString() == expectedMessage,
                "lookup must preserve validation HTTP status/message and distinguish download failures");
            Check(external.BracketValidationQueries[slug] - before == expectedCalls, "lookup retry count must match its error classification");
        }
        foreach (var (slug, terminal, expectedCalls) in new[] {
            ("tournament/invalid-doubles/event/doubles", true, 1), ("tournament/invalid-download/event/singles", false, 3) })
        {
            var before = external.BracketValidationQueries.GetValueOrDefault(slug);
            using var failedSnapshot = await client.PostAsJsonAsync("/api/players/BracketRunner/Snapshots", new { eventSlug = slug, startggPlayerId = 900502 });
            var failed = (await failedSnapshot.Content.ReadFromJsonAsync<SengokuProvider.Library.Models.Players.BracketWatchResult>())!;
            Check(failedSnapshot.StatusCode == HttpStatusCode.ServiceUnavailable && failed.Snapshot == null &&
                failed.LastError == (terminal ? "The player and a public singles event are required." : "Refresh unavailable; the previous snapshot is retained."),
                "capture must retain original validation text and distinguish incomplete downloads");
            Check((failed.NextCheckAt == null) == terminal &&
                await db.ExecuteScalarAsync<bool>("SELECT NOT enabled FROM bracket_runner_watches WHERE id=@id", new { id = failed.WatchId }) == terminal,
                "validation permanently stops automatic capture; transient failures remain scheduled");
            Check(external.BracketValidationQueries[slug] - before == expectedCalls, "capture retry count must match its error classification");
        }
        Console.WriteLine("PASS HTTPS bracket validation returns actionable 400 after one query; incomplete downloads retain 503/retries; invalid captures stop scheduling");
        using var choices=await client.PostAsJsonAsync("/api/players/BracketRunner/Lookup",new {tournamentSlug=body.eventSlug,playerName="Mirror"});
        choices.EnsureSuccessStatusCode();
        using var playerChoices=JsonDocument.Parse(await choices.Content.ReadAsStringAsync());
        Check(playerChoices.RootElement.GetProperty("players").GetArrayLength()==2,"duplicate gamerTags were silently merged");
        using var snapshotResponse=await client.PostAsJsonAsync("/api/players/BracketRunner/Snapshots",body);
        snapshotResponse.EnsureSuccessStatusCode();
        using var initial=JsonDocument.Parse(await snapshotResponse.Content.ReadAsStringAsync());
        var watch=initial.RootElement.GetProperty("watchId").GetGuid();
        Check(initial.RootElement.GetProperty("snapshot").GetProperty("players").GetArrayLength()==2,"snapshot omitted player cards");
        using var cooldown=await client.PostAsJsonAsync("/api/players/BracketRunner/Snapshots",new {body.eventSlug,body.startggPlayerId,forceRefresh=true});
        Check(cooldown.StatusCode==HttpStatusCode.TooManyRequests && cooldown.Headers.RetryAfter!=null,"manual cooldown not enforced");
        using var shared=await publicClient.GetAsync($"/api/players/BracketRunner/Snapshots/{watch}");shared.EnsureSuccessStatusCode();
        external.BracketPhase=1;
        await db.ExecuteAsync("UPDATE bracket_runner_watches SET next_check_at=now()-interval '1 second' WHERE id=@watch",new {watch});
        await WaitFor(async ()=>await db.ExecuteScalarAsync<string>("SELECT payload->>'State' FROM bracket_runner_snapshots s JOIN bracket_runner_watches w ON w.current_snapshot_id=s.id WHERE w.id=@watch",new {watch})=="AwaitingNextRound",
            "automatic worker did not recognize finished player in unfinished pool");
        external.BracketPhase=2;
        await db.ExecuteAsync("UPDATE bracket_runner_watches SET next_check_at=now()-interval '1 second' WHERE id=@watch",new {watch});
        await WaitFor(async ()=>await db.ExecuteScalarAsync<int>("SELECT phase_group_id FROM bracket_runner_snapshots s JOIN bracket_runner_watches w ON w.current_snapshot_id=s.id WHERE w.id=@watch",new {watch})==900011,
            "automatic worker did not follow confirmed next pool assignment");
        Check(external.BracketHistoryQueries==2,"automatic refresh bypassed shared history cache");
        Console.WriteLine("PASS BracketRunner HTTPS analyst generation, event/player ambiguity, auth/CSRF, anonymous reads, cooldown and automatic pool advancement with cached cards");
    }
    await Csrf();
    (await client.DeleteAsync($"/api/event-feeds/{feedId}")).EnsureSuccessStatusCode();
    (await client.PostAsync("/api/user/Logout", null)).EnsureSuccessStatusCode();
    Check((await client.GetAsync("/api/user/Session")).StatusCode == HttpStatusCode.Unauthorized, "Logout did not revoke the session");
    cookies.Add(client.BaseAddress, new Cookie(SessionAuthenticationHandler.CookieName, sessionForReplay, "/") { Secure = true, HttpOnly = true });
    await RejectCoOpPayloads("Revoked session replay");
    using (var revokedHistory = await client.GetAsync($"/api/event-feeds/subscriptions/{subscriptionId}/deliveries"))
        Check(revokedHistory.StatusCode == HttpStatusCode.Unauthorized, "Revoked Admin session cannot read history, including a deleted subscription");
    cookies.Add(client.BaseAddress, new Cookie(SessionAuthenticationHandler.CookieName, "fabricated-session", "/") { Secure = true, HttpOnly = true });
    await RejectCoOpPayloads("Forged session");
    Console.WriteLine("PASS production HTTPS co-op authorization rejects anonymous, revoked and forged sessions for empty/null/malformed/valid bodies");
    Console.WriteLine("PASS local HTTPS login/CSRF/session, Provider -> Dispatcher connection, start.gg intake, PostgreSQL outbox -> broker -> worker -> Discord digest, readiness, QA guard, key persistence, restart deduplication and logout.");
}
finally
{
    await provider.StopAsync();
    await dispatcher.StopAsync(); await dispatcher.DisposeAsync();
}
