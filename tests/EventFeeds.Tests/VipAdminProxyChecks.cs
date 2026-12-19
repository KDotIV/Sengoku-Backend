using System.Net;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sengoku.Observability;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Models.Broadcasts;
using SengokuProvider.Library.Services.Broadcasts;

static class VipAdminProxyChecks
{
    private const string Key = "synthetic-junes-gateway-credential-for-tests";
    private static readonly VipSourceDefinition Source = new("synthetic-weekly", "Synthetic local", "twitch", "syntheticlocal",
        "America/New_York", true, [new(3, "19:00", 240, 43868)], 0);

    public static async Task Run()
    {
        await VerifyDefaultRegistration();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Junes:VipAdmin:BaseUrl"] = "https://junes.example.test",
            ["Junes:VipAdmin:GatewayKey"] = Key
        });
        builder.Logging.ClearProviders();
        var audit = new AdminAuditCapture(typeof(VipAdminService), 8401);
        builder.Logging.AddProvider(audit);
        var exported = new VipOperationCapture();
        var policy = new OperationDataPolicy();
        policy.Allow("RegistrationProbe", value => value is int number ? number.ToString() : null);
        builder.Services.AddSingleton<IOperationSink>(exported).AddSingleton(policy);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
        builder.AddJunesVipAdmin();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("VipTest").AddScheme<AuthenticationSchemeOptions, VipTestAuthentication>("VipTest", _ => { });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(VipSourcesController).Assembly);
        var transport = new VipProxyTransport(Source, Key);
        builder.Services.AddHttpClient<JunesVipClient>().ConfigurePrimaryHttpMessageHandler(() => transport);
        await using var app = builder.Build();
        CheckMinimalRegistration(app.Services);
        Check(ReferenceEquals(app.Services.GetRequiredService<IOperationSink>(), exported) &&
            ReferenceEquals(app.Services.GetRequiredService<OperationDataPolicy>(), policy) &&
            app.Services.GetRequiredService<OperationDataPolicy>().Sanitize(OperationFields.Of(("RegistrationProbe", 7)))["RegistrationProbe"] == "7",
            "VIP registration preserves the host's custom sink and reviewed data policy");
        app.Use((context, next) => { context.Request.Scheme = "https"; return next(context); });
        app.UseRouting();
        app.UseMiddleware<OperationMiddleware>();
        app.UseAuthentication(); app.UseAuthorization(); app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };

        async Task<HttpResponseMessage> Send(HttpMethod method, string? role = null, (string Cookie, string Token)? csrf = null, string? body = null, string? route = null)
        {
            using var request = new HttpRequestMessage(method, route ?? "/api/admin/vip-sources/synthetic-weekly");
            if (role != null) request.Headers.Add("X-Vip-Test-Role", role);
            request.Headers.Add("X-Junes-Admin-Key", "browser-must-not-forward");
            request.Headers.Add("X-Role", "sengoku_admin");
            if (csrf is { } pair) { request.Headers.Add("Cookie", pair.Cookie); request.Headers.Add("X-CSRF-TOKEN", pair.Token); }
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return await client.SendAsync(request);
        }
        async Task<(string Cookie, string Token)> Csrf(string role)
        {
            using var response = await Send(HttpMethod.Get, role, route: "/api/user/Csrf");
            response.EnsureSuccessStatusCode();
            return (response.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith("__Host-sengoku-csrf=")).Split(';')[0],
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestToken").GetString()!);
        }
        var json = JsonSerializer.Serialize(Source, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var adminCsrf = await Csrf("Admin");
        var userCsrf = await Csrf("User");
        foreach (var role in new string?[] { null, "User", "AdminMissingId", "AdminInvalidId", "AdminZeroId", "AdminNegativeId", "AdminOverflowId", "AdminDuplicateId" })
        {
            foreach (var body in new[] { "", "null", "{", "{}", json })
            {
                using var response = await Send(HttpMethod.Put, role, adminCsrf, body);
                Check(response.StatusCode == (role == null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden), "Identity denied before body validation");
            }
            using var read = await Send(HttpMethod.Get, role, route: "/api/admin/vip-sources");
            Check(read.StatusCode == (role == null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden), "VIP reads require the administrator");
        }
        foreach (var csrf in new (string Cookie, string Token)?[] { null, (adminCsrf.Cookie, "invalid"), userCsrf })
        {
            using var response = await Send(HttpMethod.Put, "Admin", csrf, json);
            Check(response.StatusCode == HttpStatusCode.BadRequest, "CSRF required and bound to identity");
        }
        Check(transport.Calls == 0, "Denied requests cause zero upstream calls");
        foreach (var invalid in new[] { "null", "{", "{}", JsonSerializer.Serialize(Source with { ExternalId = "https://untrusted.invalid" }), JsonSerializer.Serialize(Source with { Key = "synthetic-weekly\n" }), JsonSerializer.Serialize(Source with { ExternalId = "syntheticlocal\n" }) })
        {
            using var response = await Send(HttpMethod.Put, "Admin", adminCsrf, invalid);
            Check(response.StatusCode == HttpStatusCode.BadRequest, "Authorized invalid input rejected");
        }
        foreach (var field in new[] { "key", "name", "kind", "externalId", "timeZone", "enabled", "windows", "version",
            "windows.dayOfWeek", "windows.startsAt", "windows.durationMinutes" })
        {
            var incomplete = JsonNode.Parse(json)!.AsObject();
            if (field.StartsWith("windows.")) incomplete["windows"]![0]!.AsObject().Remove(field[8..]);
            else incomplete.Remove(field);
            using var response = await Send(HttpMethod.Put, "Admin", adminCsrf, incomplete.ToJsonString());
            Check(response.StatusCode == HttpStatusCode.BadRequest, $"Missing {field} must not silently acquire a default");
        }
        Check(transport.Calls == 0, "Validation failures cause zero upstream calls");
        Check(audit.Entries.Count == 0, "Denied or invalid input cannot forge accepted audit entries");
        Check(exported.Accepted.Length == 0, "Denied authorization, CSRF and validation do not export accepted saves");
        using (var response = await Send(HttpMethod.Put, "Admin", adminCsrf, json))
        {
            Check(response.StatusCode == HttpStatusCode.OK, "Authorized write succeeds");
            Check((await response.Content.ReadFromJsonAsync<VipSourceDefinition>())!.Version == 1, "Accepted version returned");
            Check(response.Headers.CacheControl?.NoStore == true, "Admin responses cannot be cached");
        }
        using (var response = await Send(HttpMethod.Get, "Admin", route: "/api/admin/vip-sources?destination=https://untrusted.invalid"))
            Check((await response.Content.ReadFromJsonAsync<VipSourceDefinition[]>())!.Length == 1, "Registry read uses fixed remote route");
        Check(transport.Calls == 2 && transport.Writes == 1, "Exactly one send per accepted operation");
        var accepted = audit.Entries.Single();
        Check(Equals(accepted["AdministratorUserId"], 9) && Equals(accepted["SourceKey"], Source.Key) &&
            Equals(accepted["Version"], 1) && !string.IsNullOrWhiteSpace(accepted["RequestId"]?.ToString()) &&
            !string.IsNullOrWhiteSpace(accepted["TraceId"]?.ToString()), "Accepted write audits trusted identity, version and correlation");
        var acceptedPackage = exported.Accepted.Single();
        Check(acceptedPackage.IsFinal && acceptedPackage.Status == "Succeeded" && acceptedPackage.PartIndex == 0 &&
            acceptedPackage.Data["EventCode"] == "8401" && acceptedPackage.Data["AdministratorUserId"] == "9" &&
            acceptedPackage.Data["SourceKey"] == Source.Key && acceptedPackage.Data["Version"] == "1" &&
            acceptedPackage.Data["RequestId"] == accepted["RequestId"]?.ToString() &&
            acceptedPackage.TraceId == accepted["TraceId"]?.ToString(), "Confirmed save exports complete human audit fields");
        var requestPackage = exported.Items.Single(item => item.Title == "VipSources.Save" && item.Status == "Succeeded");
        Check(acceptedPackage.TraceId == requestPackage.TraceId && acceptedPackage.ParentSpanId == requestPackage.SpanId &&
            acceptedPackage.OperationId != requestPackage.OperationId, "Accepted audit is independent and shares its HTTP trace");
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Conflict, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable, HttpStatusCode.Redirect })
        {
            transport.Status = status;
            var before = transport.Calls;
            using var response = await Send(HttpMethod.Put, "Admin", adminCsrf, json);
            var expected = status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict ? status : HttpStatusCode.ServiceUnavailable;
            Check(response.StatusCode == expected && transport.Calls == before + 1, "Safe upstream mapping without retries");
            Check(!(await response.Content.ReadAsStringAsync()).Contains("private-upstream-detail"), "Upstream body is not exposed");
            Check(exported.Accepted.Length == 1 && audit.Entries.Count == 1, "Rejected or conflicted upstream write cannot export acceptance");
        }
        transport.Status = HttpStatusCode.OK;
        foreach (var acknowledgement in new[] { "not-json", "{}", JsonSerializer.Serialize(Source with { Version = 7 }),
            JsonSerializer.Serialize(Source with { Key = "another-source", Version = 1 }) })
        {
            transport.Raw = acknowledgement;
            var before = transport.Calls;
            using var response = await Send(HttpMethod.Put, "Admin", adminCsrf, json);
            Check(response.StatusCode == HttpStatusCode.BadGateway && transport.Calls == before + 1,
                "Malformed or mismatched save acknowledgement is not retried");
            Check(exported.Accepted.Length == 1 && audit.Entries.Count == 1, "Unconfirmed save cannot export accepted human audit");
        }
        transport.Raw = null;
        foreach (var field in new[] { "enabled", "version", "windows.dayOfWeek" })
        {
            var incomplete = JsonSerializer.SerializeToNode(Source with { Version = 1 }, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            if (field.StartsWith("windows.")) incomplete["windows"]![0]!.AsObject().Remove(field[8..]);
            else incomplete.AsObject().Remove(field);
            transport.Raw = new JsonArray(incomplete).ToJsonString();
            using var response = await Send(HttpMethod.Get, "Admin", route: "/api/admin/vip-sources");
            Check(response.StatusCode == HttpStatusCode.BadGateway, $"Incomplete upstream {field} must not become an editable definition");
        }
        transport.Raw = "not-json";
        using (var response = await Send(HttpMethod.Get, "Admin", route: "/api/admin/vip-sources"))
            Check(response.StatusCode == HttpStatusCode.BadGateway, "Malformed upstream response rejected");
        transport.Raw = new string('x', 1024 * 1024 + 1);
        using (var response = await Send(HttpMethod.Get, "Admin", route: "/api/admin/vip-sources"))
            Check(response.StatusCode == HttpStatusCode.BadGateway, "Oversized upstream response rejected");
        transport.Raw = null;
        var explicitDefaults = JsonSerializer.SerializeToNode(Source with { Enabled = false, Windows = [new(0, "00:00", 1, null)] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        explicitDefaults["windows"]![0]!.AsObject().Remove("gameId");
        using (var response = await Send(HttpMethod.Put, "Admin", adminCsrf, explicitDefaults.ToJsonString()))
        {
            Check(response.StatusCode == HttpStatusCode.OK, "Explicit false, zero version and Sunday remain valid; game ID is optional");
            var saved = (await response.Content.ReadFromJsonAsync<VipSourceDefinition>())!;
            Check(!saved.Enabled && saved.Windows is [{ DayOfWeek: 0, GameId: null }], "Legitimate default values round trip");
        }
        Check(exported.Accepted.Length == 2 && audit.Entries.Count == 2, "Confirmed disable exports one accepted audit");
        transport.ThrowTimeout = true;
        var timeoutBefore = transport.Calls;
        using (var response = await Send(HttpMethod.Put, "Admin", adminCsrf, json))
            Check(response.StatusCode == HttpStatusCode.GatewayTimeout && transport.Calls == timeoutBefore + 1, "Timeout is ambiguous and never retried");
        Check(exported.Accepted.Length == 2 && audit.Entries.Count == 2, "Ambiguous timeout does not invent accepted audit");
        transport.ThrowTimeout = false;
        transport.ThrowIo = true;
        var ioBefore = transport.Calls;
        using (var response = await Send(HttpMethod.Put, "Admin", adminCsrf, json))
            Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && transport.Calls == ioBefore + 1, "Interrupted transport is sanitized without retry");
        Check(exported.Accepted.Length == 2 && audit.Entries.Count == 2, "Ambiguous transport failure does not invent accepted audit");
        transport.ThrowIo = false;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<VipAdminService>();
            var before = transport.Calls;
            try { await service.SaveAsync(new ClaimsPrincipal(new ClaimsIdentity()), "bad", null, "test", default); throw new Exception("Service authorization bypass"); }
            catch (UnauthorizedAccessException) { }
            Check(transport.Calls == before, "Service checks authorization before even invalid input");
            Check(exported.Accepted.Length == 2, "Denied direct service call cannot export acceptance");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await scope.ServiceProvider.GetRequiredService<JunesVipClient>().ListAsync(cancelled.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { }
            var administrator = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "9"), new Claim(ClaimTypes.Role, "Admin")
            ], "SyntheticServiceCaller"));
            Check(OperationLog.Current == null, "Direct service test has no ambient operation");
            var previousActivity = Activity.Current;
            await service.SaveAsync(administrator, Source.Key, Source, "request\r\nforged\u0085next\u2028third\u2029fourth", default);
            Check(Equals(audit.Entries.Last()["RequestId"], "requestforgednextthirdfourth"),
                "Audit fields cannot introduce forged lines, including Unicode line separators");
            var direct = exported.Accepted.Last();
            Check(exported.Accepted.Length == 3 && direct.Data["RequestId"] == "requestforgednextthirdfourth" &&
                direct.Data["AdministratorUserId"] == "9" && direct.Data["SourceKey"] == Source.Key &&
                direct.Data["Version"] == "1" && direct.Status == "Succeeded" && direct.IsFinal &&
                direct.TraceId.Length == 32 && direct.TraceId == audit.Entries.Last()["TraceId"]?.ToString(),
                "Direct save exports one complete normalized human audit without middleware");
            Check(OperationLog.Current == null && ReferenceEquals(Activity.Current, previousActivity), "Accepted audit restores its ambient context");
        }
        Check(!new JunesVipOptions { BaseUrl = "http://unsafe.test", GatewayKey = Key }.IsValid(), "HTTPS required");
        Check(!new JunesVipOptions { BaseUrl = "https://host.test/path", GatewayKey = Key }.IsValid(), "Base URL must be an origin");
        using (var http = new HttpClient(transport))
        {
            var disabled = new JunesVipClient(http, Options.Create(new JunesVipOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<JunesVipClient>.Instance);
            var before = transport.Calls;
            try { await disabled.ListAsync(default); throw new Exception("Unconfigured proxy sent a request"); }
            catch (JunesVipException error) { Check(error.StatusCode == 503, "Unconfigured integration fails closed"); }
            Check(transport.Calls == before, "Unconfigured integration does not send");
        }
        var serializedAudit = JsonSerializer.Serialize(exported.Accepted);
        Check(!serializedAudit.Contains(Key) && !serializedAudit.Contains(adminCsrf.Token) &&
            !serializedAudit.Contains(adminCsrf.Cookie) && !serializedAudit.Contains("browser-must-not-forward") &&
            !serializedAudit.Contains(Source.Name) && !serializedAudit.Contains(Source.ExternalId),
            "Exported human audit excludes credentials, cookies, CSRF and source documents");
        await app.StopAsync();
        Console.WriteLine("PASS VIP HTTP admin/account-ID authorization, CSRF, no denied side effects, fixed forwarding, errors, bounds, cancellation and no retries");
    }
    private static async Task VerifyDefaultRegistration()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.AddJunesVipAdmin();
        var transport = new VipProxyTransport(Source, Key);
        builder.Services.AddHttpClient<JunesVipClient>().ConfigurePrimaryHttpMessageHandler(() => transport);
        await using var app = builder.Build();
        CheckMinimalRegistration(app.Services);
        Check(app.Services.GetRequiredService<IOperationSink>() is AzureOperationSink { Enabled: false },
            "VIP registration resolves its default export sink without Azure configuration");
        await using var scope = app.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<VipAdminService>();
        var administrator = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "9"), new Claim(ClaimTypes.Role, "Admin")
        ], "SyntheticRegistrationCaller"));
        try { await service.ListAsync(administrator, default); throw new Exception("Unconfigured registered proxy sent a request"); }
        catch (JunesVipException error) { Check(error.StatusCode == 503, "Default registered integration fails closed"); }
        Check(transport.Calls == 0, "Minimal VIP registration and disabled integration perform no upstream calls");
    }
    private static void CheckMinimalRegistration(IServiceProvider services)
    {
        Check(services.GetServices<IOperationSink>().Count() == 1 && services.GetServices<OperationDataPolicy>().Count() == 1 &&
            services.GetServices<OperationLogger>().Count() == 1, "VIP registration resolves one complete audit pipeline");
        Check(!services.GetServices<IHostedService>().OfType<OperationDiagnostics>().Any() &&
            !services.GetServices<ILoggerProvider>().OfType<OperationMarkerProvider>().Any(),
            "Selective VIP registration does not enable hosted diagnostics or general log markers");
    }
    private static void Check(bool value, string name) { if (!value) throw new Exception(name); }
}

sealed class VipOperationCapture : IOperationSink
{
    public readonly ConcurrentQueue<OperationPackage> Items = new();
    public OperationPackage[] Accepted => Items.Where(item => item.Title == "VipSourceSaved").ToArray();
    public void Write(OperationPackage package) => Items.Enqueue(package);
}

public sealed class VipTestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var role = Request.Headers["X-Vip-Test-Role"].ToString();
        if (!new[] { "Admin", "User", "AdminMissingId", "AdminInvalidId", "AdminZeroId", "AdminNegativeId", "AdminOverflowId", "AdminDuplicateId" }.Contains(role))
            return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ClaimTypes.Name, "synthetic-" + role), new(ClaimTypes.Role, role == "User" ? "User" : "Admin") };
        if (role != "AdminMissingId") claims.Add(new(ClaimTypes.NameIdentifier, role switch
        {
            "AdminInvalidId" => "invalid",
            "AdminZeroId" => "0",
            "AdminNegativeId" => "-1",
            "AdminOverflowId" => "2147483648",
            "User" => "8",
            _ => "9"
        }));
        if (role == "AdminDuplicateId") claims.Add(new(ClaimTypes.NameIdentifier, "10"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
    }
}

sealed class AdminAuditCapture(Type service, int auditId) : ILoggerProvider
{
    public readonly List<IReadOnlyDictionary<string, object?>> Entries = [];
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName == service.FullName, auditId);
    public void Dispose() { }
    private sealed class CaptureLogger(AdminAuditCapture owner, bool matchesCategory, int expectedId) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (matchesCategory && eventId.Id == expectedId &&
                state is IEnumerable<KeyValuePair<string, object?>> properties)
                owner.Entries.Add(properties.ToDictionary(pair => pair.Key, pair => pair.Value));
        }
    }
}

sealed class VipProxyTransport(VipSourceDefinition source, string expectedKey) : HttpMessageHandler
{
    public int Calls, Writes;
    public HttpStatusCode Status = HttpStatusCode.OK;
    public string? Raw;
    public bool ThrowTimeout, ThrowIo;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls++;
        if (ThrowTimeout) throw new TaskCanceledException("Synthetic timeout");
        if (ThrowIo) throw new IOException("private-upstream-detail");
        if (request.RequestUri!.Scheme != "https" || request.RequestUri.Host != "junes.example.test" || request.RequestUri.Query != "" ||
            request.Headers.GetValues("X-Junes-Admin-Key").Single() != expectedKey || request.Headers.Contains("Cookie") ||
            request.Headers.Contains("X-CSRF-TOKEN") || request.Headers.Contains("X-Role")) throw new Exception("Unsafe proxy forwarding");
        object result;
        if (request.Method == HttpMethod.Put)
        {
            Writes++;
            if (request.RequestUri.AbsolutePath != "/internal/v1/vip-sources/" + source.Key) throw new Exception("Incorrect write path");
            var item = (await request.Content!.ReadFromJsonAsync<VipSourceDefinition>(cancellationToken: ct))!;
            result = item with { Version = item.Version + 1 };
        }
        else
        {
            if (request.Method != HttpMethod.Get || request.RequestUri.AbsolutePath != "/internal/v1/vip-sources/") throw new Exception("Incorrect read path");
            result = new[] { source with { Version = 1 } };
        }
        return new HttpResponseMessage(Status)
        {
            Content = Raw != null ? new StringContent(Raw) :
            Status == HttpStatusCode.OK ? JsonContent.Create(result) : new StringContent("private-upstream-detail")
        };
    }
}
