using System.Net;
using System.Net.Http.Json;
using System.Text;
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
using Microsoft.Extensions.Logging;
using Sengoku.Observability;
using SengokuProvider.API;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Configurations;
using SengokuProvider.Library.Services.Broadcasts;

static class JunesOperationsChecks
{
    private const string OperatorOrigin = "https://battleledger.io";
    private const string AccountOrigin = "https://account.example.test";
    private const string OperationsPath = "/api/admin/junes/operations/";
    private const string NetworksPath = "active-networks";
    private const string SampleV4 = "192.0.2.25";
    private const string SampleV6 = "2001:db8::1";
    private const string Gateway = "synthetic-server-only-operations-credential";
    private const string RequestId = "731dcc18-cab1-4310-98ff-b11dc5a20ce0";
    private const string ReceiptPath = "receipts/" + RequestId;
    private const string Reason = "Private synthetic decision";
    private const string Start = "2026-12-19T22:00:00.123456Z";
    private const string End = "2026-12-19T23:00:00Z";
    private const string Now = "2026-12-19T22:06:00Z";
    private static readonly Guid Airing = Guid.NewGuid();
    private static readonly Guid ProgramId = Guid.NewGuid();
    private static readonly string Delayed = JsonSerializer.Serialize(new {
        requestId = RequestId, expectedVersion = 0, action = "markDelayed", reason = Reason, confirm = true,
        gameId = 43868, airingId = Airing, programId = ProgramId, expectedScheduleRevision = 12,
        originalStartsAt = Start, originalEndsAt = End
    });
    private static readonly string Receipt = JsonSerializer.Serialize(new {
        requestId = RequestId, version = 1, action = "markDelayed", halted = false, refreshVersion = 0, serverTime = Now
    });

    public static async Task Run()
    {
        await Verify(enabled: false);
        await Verify(enabled: true, liveNetworks: false);
        await Verify(enabled: true, allowOperatorOrigin: false);
        await Verify(enabled: true);
        Console.WriteLine("PASS Junes operations HTTP Admin and origin policies, credentialed CORS, CSRF, private forwarding, expiring networks, strict schedules, receipt recovery and no automatic retries");
    }

    private static async Task Verify(bool enabled, bool allowOperatorOrigin = true, bool liveNetworks = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["Authentication:AllowedOrigins:0"] = AccountOrigin;
        if (allowOperatorOrigin)
            builder.Configuration["Authentication:AllowedOrigins:1"] = OperatorOrigin;
        builder.Configuration["Junes:VipAdmin:BaseUrl"] = "https://junes.example.test";
        builder.Configuration["Junes:VipAdmin:GatewayKey"] = Gateway;
        // A working VIP integration must not turn on operator commands.
        if (enabled)
        {
            builder.Configuration["Junes:Operations:Enabled"] = "true";
            builder.Configuration["Junes:Operations:OperatorAliasKey"] = new string('a', 64);
        }
        if (liveNetworks)
            builder.Configuration["Junes:Operations:LiveNetworksEnabled"] = "true";
        builder.Logging.ClearProviders();
        var audit = new AdminAuditCapture(typeof(JunesOperationsService), 8402);
        builder.Logging.AddProvider(audit);
        var decisions = new VipOperationCapture();
        builder.Services.AddSingleton<IOperationSink>(decisions);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddAccountAuthentication("Host=localhost;Database=unused;Username=unused");
        builder.AddJunesVipAdmin();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("BoundaryTest")
            .AddScheme<AuthenticationSchemeOptions, BoundaryAuthentication>("BoundaryTest", _ => { });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(JunesOperationsController).Assembly);
        var transport = new GatewayHandler();
        builder.Services.AddHttpClient("JunesOperations").ConfigurePrimaryHttpMessageHandler(() => transport);
        await using var app = builder.Build();
        app.Use((context, next) => { context.Request.Scheme = "https"; return next(context); });
        app.UseRouting();
        app.UseMiddleware<OperationMiddleware>();
        app.UseCors("AccountFrontend");
        app.UseOperatorNoStore();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
        };

        async Task<(string Cookie, string Token)> Csrf(string role)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/user/Csrf");
            request.Headers.Add("X-Test-Role", role);
            request.Headers.Add("Origin", AccountOrigin);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            CheckCors(response, AccountOrigin);
            return (response.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith("__Host-sengoku-csrf=")).Split(';')[0],
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestToken").GetString()!);
        }

        async Task Preflight(string route, HttpMethod method, string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, OperationsPath + route);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", method.Method);
            if (method == HttpMethod.Post)
                request.Headers.Add("Access-Control-Request-Headers", "content-type,x-csrf-token");
            using var response = await client.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NoContent, $"Unexpected {method} preflight result for {route}");
            bool allowed = allowOperatorOrigin && origin == OperatorOrigin;
            CheckCors(response, allowed ? origin : null);
            if (allowed)
            {
                Check(Allows(response, "Access-Control-Allow-Methods", method.Method), $"Missing {method} preflight permission for {route}");
                if (method == HttpMethod.Post)
                    Check(Allows(response, "Access-Control-Allow-Headers", "content-type") &&
                        Allows(response, "Access-Control-Allow-Headers", "x-csrf-token"), $"Missing JSON or CSRF preflight permission for {route}");
            }
        }

        async Task<string> Expect(HttpStatusCode expected, string route, string? body = null, string? role = "Admin",
            (string Cookie, string Token)? csrf = null, bool forwarded = false, string contentType = "application/json",
            bool chunked = false, string[]? origins = null)
        {
            int before = transport.Calls;
            bool networks = route == NetworksPath || route.StartsWith(NetworksPath + "?", StringComparison.Ordinal);
            var method = route.StartsWith("receipts/") || route == "status" || networks ? HttpMethod.Get : HttpMethod.Post;
            using var request = new HttpRequestMessage(method, OperationsPath + route);
            origins ??= [OperatorOrigin];
            if (origins.Length > 0)
                Check(request.Headers.TryAddWithoutValidation("Origin", origins), "Expected Origin request headers");
            if (role != null) request.Headers.Add("X-Test-Role", role);
            request.Headers.Add("X-Junes-Operator-Id", "forged_actor");
            request.Headers.Add("X-Junes-Admin-Key", "forged_key");
            request.Headers.Add("X-Role", "Admin");
            request.Headers.Add("Authorization", "Bearer forged");
            if (csrf is { } pair)
            {
                request.Headers.Add("Cookie", pair.Cookie);
                request.Headers.Add("X-CSRF-TOKEN", pair.Token);
            }
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
            if (chunked) request.Headers.TransferEncodingChunked = true;
            using var response = await client.SendAsync(request);
            Check(response.StatusCode == expected, $"{route} ({role ?? "anonymous"}) expected {expected}, got {response.StatusCode}");
            CheckCors(response, allowOperatorOrigin && origins is [OperatorOrigin] ? OperatorOrigin : null);
            if (expected == HttpStatusCode.RequestEntityTooLarge)
                Check(response.Version == HttpVersion.Version11 && response.Headers.ConnectionClose == true,
                    "An HTTP/1.1 size rejection must tell the client the connection cannot be reused");
            Check(transport.Calls == before + (forwarded ? 1 : 0), $"{route} forwarded an unexpected number of times");
            if (forwarded)
                Check(transport.Path == "/internal/v1/operations/" + route && transport.Method == method, "Unexpected Junes destination or method");
            if (response.IsSuccessStatusCode || networks)
                Check(response.Headers.CacheControl?.NoStore == true, "Operator data must never be cached");
            var raw = await response.Content.ReadAsStringAsync();
            if (networks && !response.IsSuccessStatusCode)
                Check(!raw.Contains(SampleV4) && !raw.Contains(SampleV6), "Network errors must never contain addresses");
            Check(!raw.Contains(Gateway) && !raw.Contains(Reason) && !raw.Contains("private-gateway-detail") &&
                !raw.Contains("forged_actor") && !raw.Contains("forged_key"), "Private data leaked in a Provider response");
            return raw;
        }

        var admin = await Csrf("Admin");
        if (!enabled || !liveNetworks)
            await Expect(HttpStatusCode.ServiceUnavailable, NetworksPath);
        if (!enabled)
        {
            await Expect(HttpStatusCode.ServiceUnavailable, "status");
            await Expect(HttpStatusCode.ServiceUnavailable, "commands", Delayed, csrf: admin);
            await app.StopAsync();
            return;
        }

        const string token = "sample-preview-opaque-token-for-local-fixtures-12345";
        const string later = "2026-12-19T23:30:00Z";
        var change = new { gameId = 43868, airingId = Airing, programId = ProgramId, expectedScheduleRevision = 12,
            originalStartsAt = Start, originalEndsAt = End, startsAt = Start, endsAt = later };
        var other = new { gameId = 49783, airingId = Guid.NewGuid(), programId = Guid.NewGuid(), expectedScheduleRevision = 8,
            originalStartsAt = "2026-12-20T22:00:00Z", originalEndsAt = "2026-12-20T23:00:00Z",
            startsAt = "2026-12-20T22:00:00Z", endsAt = "2026-12-20T23:30:00Z" };
        var changes = new[] { change, other };
        var proposal = JsonSerializer.Serialize(new { expectedVersion = 0, changes });
        var commitId = Guid.NewGuid();
        var commit = JsonSerializer.Serialize(new { requestId = commitId, expectedVersion = 0, changes, previewToken = token, reason = Reason, confirm = true });
        var posts = new[] { ("commands", Delayed), ("adjustments/preview", proposal), ("adjustments/commit", commit) };
        foreach (var origin in new[] { OperatorOrigin, AccountOrigin })
        {
            await Preflight("status", HttpMethod.Get, origin);
            await Preflight(NetworksPath, HttpMethod.Get, origin);
            await Preflight(ReceiptPath, HttpMethod.Get, origin);
            foreach (var (route, _) in posts)
                await Preflight(route, HttpMethod.Post, origin);
        }

        // Send valid Admin requests directly. CORS restrictions alone cannot prevent a write.
        string[][] deniedOrigins = [
            [], ["null"], [OperatorOrigin, OperatorOrigin], [OperatorOrigin, AccountOrigin],
            ["https://www.battleledger.io"], ["https://battleledger.io.example.test"],
            ["https://battleledger.io:443"], ["https://battleledger.io:8443"],
            ["http://battleledger.io"], ["https://battleledger.io/"], [AccountOrigin]
        ];
        if (!allowOperatorOrigin) deniedOrigins = [.. deniedOrigins, [OperatorOrigin]];
        foreach (var origins in deniedOrigins)
        {
            await Expect(HttpStatusCode.Forbidden, "status", origins: origins);
            await Expect(HttpStatusCode.Forbidden, NetworksPath, origins: origins);
            await Expect(HttpStatusCode.Forbidden, ReceiptPath, origins: origins);
            foreach (var (route, valid) in posts)
                await Expect(HttpStatusCode.Forbidden, route, valid, csrf: admin, origins: origins);
        }
        Check(transport.Calls == 0 && audit.Entries.Count == 0 && !decisions.Items.Any(item => item.Title == "JunesOperatorDecision"),
            "Preflight and denied origins cannot reach Junes or record a decision");
        if (!allowOperatorOrigin)
        {
            await app.StopAsync();
            return;
        }

        var member = await Csrf("User");
        foreach (var role in new string?[] { null, "Revoked", "User", "AdminMissingId", "AdminMalformedId", "AdminZeroId",
            "AdminNegativeId", "AdminOverflowId", "AdminDuplicateId" })
        {
            var denied = role is null or "Revoked" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            await Expect(denied, "status", role: role);
            await Expect(denied, NetworksPath, role: role);
            await Expect(denied, NetworksPath + "?filter=forged", "{}", role: role);
            await Expect(denied, ReceiptPath, role: role);
            await Expect(denied, "receipts/invalid", role: role);
            foreach (var (route, valid) in posts)
                foreach (var body in new[] { null, "{", valid })
                    await Expect(denied, route, body, role, admin);
        }
        foreach (var (route, valid) in posts)
            foreach (var invalidCsrf in new (string Cookie, string Token)?[] { null, member, (admin.Cookie, "invalid") })
                await Expect(HttpStatusCode.BadRequest, route, valid, csrf: invalidCsrf);

        await Expect(HttpStatusCode.BadRequest, "receipts/invalid");
        await Expect(HttpStatusCode.BadRequest, $"receipts/{Guid.Empty}");
        await Expect(HttpStatusCode.UnsupportedMediaType, "commands", Delayed, csrf: admin, contentType: "text/plain");
        foreach (var (route, valid) in posts)
        {
            // Exercise both an early Content-Length rejection and Kestrel's streaming limit.
            foreach (var chunked in new[] { false, true })
            {
                await Expect(HttpStatusCode.RequestEntityTooLarge, route, valid + new string(' ', 32768),
                    csrf: admin, chunked: chunked);
                await Expect(HttpStatusCode.BadRequest, route, "{}", csrf: admin);
            }
        }
        foreach (var field in JsonNode.Parse(Delayed)!.AsObject().Select(pair => pair.Key))
        {
            var incomplete = JsonNode.Parse(Delayed)!.AsObject();
            incomplete.Remove(field);
            await Expect(HttpStatusCode.BadRequest, "commands", incomplete.ToJsonString(), csrf: admin);
        }
        foreach (var body in new[] {
            "null", "{", "{}", Delayed.Replace(RequestId, Guid.Empty.ToString()), Delayed.Replace("true", "false"),
            Delayed.Replace(Reason, "  "), Delayed.Replace(Reason, "line\\nbreak"), Delayed.Replace(Reason, new string('x', 301)),
            Delayed.Replace("markDelayed", "halt"), Delayed.Replace(":43868,", ":\"43868\","), Delayed.Replace("gameId", "GameId"),
            Delayed.Replace(Start, End), Delayed.Replace(Start, Start[..^1]), Delayed.Replace(Start, Start[..^1] + "+01:00"),
            Delayed.Replace(Start, Start[..^1] + "1Z"), Delayed.Replace(Start, Start[..^1] + "01Z"),
            Delayed[..^1] + ",\"expectedVersion\":0}", Delayed[..^1] + ",\"actor\":\"forged_actor\"}",
            Delayed[..^1] + $",\"startsAt\":\"{Start}\"}}"
        }) await Expect(HttpStatusCode.BadRequest, "commands", body, csrf: admin);

        var window = new { airingId = Airing, programId = ProgramId, title = "Test airing", startsAt = Start, endsAt = End };
        var game = new { gameId = 43868, guideVersion = 3, scheduleRevision = 12, state = "reserved",
            current = window, next = (object?)null, windows = new[] { window }, scheduleObservedAt = Now, scheduleUpdatedAt = Now, canMarkDelayed = true };
        var status = JsonSerializer.Serialize(new {
            version = 0, halted = false, refreshVersion = 0, completedRefresh = 0, appliedVersion = 0, draining = false, heartbeatAt = Now,
            serverTime = Now, games = new[] { game }, latest = (object?)null, apiReady = true, workerFresh = true, synchronized = true
        });
        transport.Body = status;
        var read = JsonNode.Parse(await Expect(HttpStatusCode.OK, "status", forwarded: true))!;
        Check(read["version"]!.GetValue<long>() == 0 && !read["halted"]!.GetValue<bool>() &&
            read["games"]![0]!["canMarkDelayed"]!.GetValue<bool>(), "Status must preserve legitimate zero, false and eligibility");
        var actor = transport.Actor;
        if (!liveNetworks)
        {
            await app.StopAsync();
            return;
        }

        await Expect(HttpStatusCode.BadRequest, NetworksPath + "?filter=forged");
        await Expect(HttpStatusCode.BadRequest, NetworksPath, "{}");
        await Expect(HttpStatusCode.BadRequest, NetworksPath, "{}", chunked: true);
        await VerifyNetworkResponses(transport, expected => Expect(expected, NetworksPath, forwarded: true));
        Check(transport.Actor == actor && transport.Forwarded == null, "Network reads use the trusted alias and forward no body");
        Check(audit.Entries.Count == 0 && !decisions.Items.Any(item => item.Title == "JunesOperatorDecision"),
            "A network read cannot record an operator decision");
        var networkEvents = decisions.Items.Where(item => item.Title == "JunesOperations.ActiveNetworks").ToArray();
        Check(networkEvents.Any(item => item.IsFinal && item.Status == "Succeeded") &&
            networkEvents.Any(item => item.IsFinal && item.Status == "Failed"), "Network HTTP results must reach operation telemetry");
        var telemetry = JsonSerializer.Serialize(decisions.Items);
        Check(!new[] { SampleV4, SampleV6, Gateway, actor!, "private-gateway-detail" }.Any(telemetry.Contains),
            "Operation telemetry must omit addresses, gateway details and operator aliases");

        var global = JsonNode.Parse(status)!.AsObject();
        global["latest"] = JsonNode.Parse(Receipt);
        transport.Body = global.ToJsonString();
        foreach (var role in new[] { "Admin", "AdminOther" })
        {
            var withoutReceipt = await Expect(HttpStatusCode.OK, "status", role: role, forwarded: true);
            Check(!JsonNode.Parse(withoutReceipt)!.AsObject().ContainsKey("latest") && !withoutReceipt.Contains(RequestId),
                "Global status must never disclose another administrator's latest receipt or request ID");
        }
        Check(transport.Actor != actor, "A second authorized administrator is isolated on status");
        transport.Body = status.Replace("\"canMarkDelayed\":true", "\"canMarkDelayed\":null");
        await Expect(HttpStatusCode.BadGateway, "status", forwarded: true);

        transport.Body = Receipt;
        var saved = JsonNode.Parse(await Expect(HttpStatusCode.OK, "commands", Delayed, csrf: admin, forwarded: true))!;
        var accepted = audit.Entries.Single();
        var first = decisions.Items.Single(item => item.Title == "JunesOperatorDecision");
        Check(first.IsFinal && first.Data["AdministratorUserId"] == "9" && first.Data["RequestId"] == RequestId &&
            first.Data["Category"] == "markDelayed" && first.Data["Outcome"] == "acknowledged" &&
            first.Data["EventCode"] == "8402", "The private operation retains the trusted actor and decision ID");
        Check(Equals(accepted["AdministratorUserId"], 9) && Equals(accepted["RequestId"], Guid.Parse(RequestId)) &&
            Equals(accepted["Action"], "markDelayed") && Equals(accepted["Outcome"], "acknowledged"),
            "Only an acknowledged decision has a trusted human audit record at this point");
        var command = transport.Forwarded!;
        Check(saved["requestId"]!.GetValue<string>() == RequestId && !saved["halted"]!.GetValue<bool>() &&
            command["expectedVersion"]!.GetValue<long>() == 0 && command["expectedScheduleRevision"]!.GetValue<long>() == 12 &&
            command["reason"]!.GetValue<string>() == Reason && command["originalStartsAt"]!.GetValue<DateTimeOffset>() == DateTimeOffset.Parse(Start) &&
            command["action"]!.GetValue<string>() == "markDelayed" && command["startsAt"] == null && command["endsAt"] == null &&
            command["actor"] == null && transport.Actor == actor, "Forward exact target and opaque account identity only");
        var found = await Expect(HttpStatusCode.OK, ReceiptPath, forwarded: true);
        Check(JsonNode.DeepEquals(saved, JsonNode.Parse(found)) && transport.Actor == actor && audit.Entries.Count == 1,
            "Recover the same operator receipt without a write");
        transport.Status = HttpStatusCode.NotFound;
        await Expect(HttpStatusCode.NotFound, ReceiptPath, role: "AdminOther", forwarded: true);
        Check(transport.Actor != actor, "A different authenticated account has a different alias");
        transport.Status = HttpStatusCode.OK;
        transport.Body = Receipt.Replace(RequestId, Guid.NewGuid().ToString());
        await Expect(HttpStatusCode.BadGateway, ReceiptPath, forwarded: true);

        var edit = JsonNode.Parse(Delayed)!.AsObject();
        edit["action"] = "editSlot";
        edit["startsAt"] = Start;
        edit["endsAt"] = End;
        await Expect(HttpStatusCode.BadRequest, "commands", edit.ToJsonString(), csrf: admin);
        edit["endsAt"] = "2026-12-19T23:30:00Z";
        await Expect(HttpStatusCode.BadRequest, "commands", edit.ToJsonString(), csrf: admin);
        edit["endsAt"] = "2026-12-19T22:45:00Z";
        edit["requestId"] = Guid.NewGuid().ToString();
        transport.Body = Receipt.Replace("markDelayed", "editSlot").Replace(RequestId, edit["requestId"]!.GetValue<string>())
            .Replace(Now, "2026-12-19T21:50:00Z");
        await Expect(HttpStatusCode.OK, "commands", edit.ToJsonString(), csrf: admin, forwarded: true);

        foreach (var bad in new[] {
            commit, proposal.Replace("gameId", "actor"), proposal.Replace("\"gameId\":", "\"gameId\":9,\"gameId\":"),
            JsonSerializer.Serialize(new { expectedVersion = 0, changes = Array.Empty<object>() }),
            JsonSerializer.Serialize(new { expectedVersion = 0, changes = new[] { change, change } }),
            JsonSerializer.Serialize(new { expectedVersion = 0, changes = Enumerable.Range(1, 33).Select(_ => change with { airingId = Guid.NewGuid() }) })
        }) await Expect(HttpStatusCode.BadRequest, "adjustments/preview", bad, csrf: admin);
        foreach (var bad in new[] { proposal, commit.Replace("true", "false"), commit.Replace(token, ""),
            commit.Replace(token, "bad/token"), commit.Replace(token, "bad.token"), commit.Replace(token, new string('a', 1025)) })
            await Expect(HttpStatusCode.BadRequest, "adjustments/commit", bad, csrf: admin);
        var impact = new { gameId = 43868, programmingDate = "2026-12-19", startsAt = End, endsAt = later,
            before = new { kind = "gap", airingId = (Guid?)null, programId = (Guid?)null, title = (string?)null },
            after = new { kind = "plannedLive", airingId = Airing, programId = ProgramId, title = "Test airing" } };
        var secondImpact = impact with { gameId = other.gameId, programmingDate = "2026-12-20", startsAt = other.originalEndsAt,
            endsAt = other.endsAt, after = impact.after with { airingId = other.airingId, programId = other.programId } };
        var preview = JsonSerializer.Serialize(new { serverTime = Now, expiresAt = "2026-12-19T22:07:00Z",
            previewToken = token, expectedVersion = 0, changes, impacts = new[] { impact, secondImpact } });
        transport.Body = preview.Replace("\"expectedScheduleRevision\":8", "\"expectedScheduleRevision\":7");
        await Expect(HttpStatusCode.BadGateway, "adjustments/preview", proposal, csrf: admin, forwarded: true);
        transport.Body = preview;
        var reviewed = JsonNode.Parse(await Expect(HttpStatusCode.OK, "adjustments/preview", proposal, csrf: admin, forwarded: true))!;
        Check(reviewed["impacts"]![0]!["before"]!["kind"]!.GetValue<string>() == "gap" && reviewed["previewToken"]!.GetValue<string>() == token &&
            reviewed["impacts"]![1]!["programmingDate"]!.GetValue<string>() == "2026-12-20" && transport.Actor == actor,
            "Read-only review preserves affected intervals and confirmation token");
        transport.Body = Receipt.Replace("markDelayed", "adjustSchedule").Replace(RequestId, commitId.ToString());
        await Expect(HttpStatusCode.OK, "adjustments/commit", commit, csrf: admin, forwarded: true);
        Check(transport.Forwarded!["previewToken"]!.GetValue<string>() == token && transport.Actor == actor &&
            JsonNode.DeepEquals(transport.Forwarded["changes"], reviewed["changes"]), "Commit is bound to the reviewed preview and actor");
        transport.Status = HttpStatusCode.Conflict;
        await Expect(HttpStatusCode.Conflict, "adjustments/commit", commit, csrf: admin, forwarded: true);
        Check(Equals(audit.Entries.Last()["Outcome"], "rejected"), "A conflict cannot be recorded as a successful change");

        foreach (var statusCode in new[] { HttpStatusCode.Conflict, HttpStatusCode.BadRequest, HttpStatusCode.Forbidden,
            HttpStatusCode.Unauthorized, HttpStatusCode.Redirect, HttpStatusCode.ServiceUnavailable })
        {
            transport.Status = statusCode;
            var expected = statusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest ? statusCode : HttpStatusCode.ServiceUnavailable;
            await Expect(expected, "commands", Delayed, csrf: admin, forwarded: true);
        }
        transport.Status = HttpStatusCode.OK;
        foreach (var bad in new[] { "{", "{}", Receipt.Replace(RequestId, Guid.NewGuid().ToString()), Receipt.Replace("markDelayed", "editSlot"),
            Receipt.Replace("\"version\":1", "\"version\":2"), Receipt.Replace("\"halted\":false,", ""), Receipt + new string(' ', 1024 * 1024) })
        {
            transport.Body = bad;
            await Expect(HttpStatusCode.BadGateway, "commands", Delayed, csrf: admin, forwarded: true);
        }
        transport.Timeout = true;
        await Expect(HttpStatusCode.GatewayTimeout, "commands", Delayed, csrf: admin, forwarded: true);
        var packages = decisions.Items.Where(item => item.Title == "JunesOperatorDecision").ToArray();
        Check(packages.Length == audit.Entries.Count && packages.Last().Data["Outcome"] == "unknown",
            "Only forwarded decisions generate an outcome, including lost acknowledgements");
        var logged = JsonSerializer.Serialize(audit.Entries) + JsonSerializer.Serialize(packages);
        Check(Equals(audit.Entries.Last()["Outcome"], "unknown") &&
            audit.Entries.Count(entry => Equals(entry["Outcome"], "acknowledged")) == 3,
            "A timeout is uncertain. Only the accepted mark, edit and commit are acknowledged");
        Check(!new[] { Gateway, Reason, token, admin.Cookie, admin.Token, actor!, "private-gateway-detail" }.Any(logged.Contains),
            "Operator audit excludes upstream data, private decisions and credentials");
        await app.StopAsync();
    }

    private static async Task VerifyNetworkResponses(GatewayHandler transport, Func<HttpStatusCode, Task<string>> read)
    {
        static string Snapshot(DateTimeOffset serverTime, params object?[] networks) =>
            JsonSerializer.Serialize(new { serverTime, networks });

        var stamp = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).AddSeconds(-2);
        var v4 = new { address = SampleV4, expiresAt = stamp.AddMinutes(5) };
        var v6 = new { address = SampleV6, expiresAt = stamp.AddMinutes(3) };
        var elapsed = new { address = "192.0.2.10", expiresAt = stamp.AddSeconds(1) };
        transport.Body = Snapshot(stamp, elapsed, v4, v6);
        var result = JsonNode.Parse(await read(HttpStatusCode.OK))!.AsObject();
        var rows = result["networks"]!.AsArray();
        Check(result.Count == 2 && result["serverTime"] != null && rows.Count == 2 &&
            rows[0]!.AsObject().Count == 2 && rows[0]!["address"]!.GetValue<string>() == SampleV4 &&
            rows[0]!["expiresAt"]!.GetValue<DateTimeOffset>() == v4.expiresAt &&
            rows[1]!["address"]!.GetValue<string>() == SampleV6 &&
            rows[1]!["expiresAt"]!.GetValue<DateTimeOffset>() == v6.expiresAt,
            "Return only unexpired, canonical addresses with their original deadlines");
        transport.Body = Snapshot(stamp);
        Check(JsonNode.Parse(await read(HttpStatusCode.OK))!["networks"]!.AsArray().Count == 0,
            "A fresh empty result cannot reuse previously returned addresses");

        var batch = Enumerable.Range(1, 2049).Select(index => v6 with { address = $"2001:db8::{index:x}" })
            .OrderBy(row => row.address, StringComparer.Ordinal).ToArray();
        transport.Body = Snapshot(stamp, batch[..2048]);
        Check(JsonNode.Parse(await read(HttpStatusCode.OK))!["networks"]!.AsArray().Count == 2048,
            "The maximum bounded result cannot be truncated");
        foreach (var invalid in new[]
        {
            Snapshot(stamp, batch), Snapshot(stamp, v4, v4), Snapshot(stamp, v6, v4), Snapshot(stamp, v4, null),
            Snapshot(stamp, v4 with { expiresAt = stamp }), Snapshot(stamp, v4 with { expiresAt = stamp.AddMilliseconds(300001) }),
            Snapshot(stamp.AddMinutes(-1), v6), Snapshot(stamp.AddMinutes(1), v6),
            Snapshot(stamp, new { v4.address }), Snapshot(stamp, new { v4.address, v4.expiresAt, label = "private-gateway-detail" }),
            Snapshot(stamp, v4).Replace("\"address\":", "\"address\":\"192.0.2.1\",\"address\":"),
            Snapshot(stamp, v4 with { expiresAt = v4.expiresAt.ToOffset(TimeSpan.FromHours(1)) }),
            Snapshot(stamp, v4) + new string(' ', 256 * 1024)
        })
        {
            transport.Body = invalid;
            await read(HttpStatusCode.BadGateway);
        }
        foreach (var address in new[] { "private-gateway-detail", "192.0.2.25:443", "192.0.2.025", "3221226009",
            "::ffff:192.0.2.25", "2001:0DB8::1", "2001:db8::1%3", "[2001:db8::1]",
            "127.0.0.1", "10.0.0.1", "192.168.1.1", "0.0.0.0", "::", "::1", "fd00::1", "fe80::1" })
        {
            transport.Body = Snapshot(stamp, v4 with { address = address });
            await read(HttpStatusCode.BadGateway);
        }
        transport.Body = Snapshot(stamp, v4);
        transport.StreamedBody = new StreamedReply(Encoding.UTF8.GetBytes(transport.Body + new string(' ', 256 * 1024)));
        await read(HttpStatusCode.BadGateway);
        transport.StreamedBody = new StreamedReply(null);
        await read(HttpStatusCode.GatewayTimeout);
        transport.StreamedBody = null;
        transport.NoStore = false;
        await read(HttpStatusCode.BadGateway);
        transport.NoStore = true;
        foreach (var code in new[] { HttpStatusCode.NotFound, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden,
            HttpStatusCode.Redirect, HttpStatusCode.ServiceUnavailable })
        {
            transport.Status = code;
            await read(HttpStatusCode.ServiceUnavailable);
        }
        transport.Status = HttpStatusCode.OK;
        transport.Timeout = true;
        await read(HttpStatusCode.GatewayTimeout);
        transport.Timeout = false;
    }

    private static void CheckCors(HttpResponseMessage response, string? allowedOrigin)
    {
        var headers = response.Headers;
        if (allowedOrigin is null)
        {
            Check(!headers.Contains("Access-Control-Allow-Origin") && !headers.Contains("Access-Control-Allow-Credentials"),
                "Denied origins must not receive credentialed CORS headers");
            return;
        }
        Check(headers.TryGetValues("Access-Control-Allow-Origin", out var origins) && origins.Single() == allowedOrigin &&
            headers.TryGetValues("Access-Control-Allow-Credentials", out var credentials) && credentials.Single() == "true",
            $"Expected credentialed CORS for {allowedOrigin}");
    }

    private static bool Allows(HttpResponseMessage response, string header, string value) =>
        response.Headers.TryGetValues(header, out var values) &&
        values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries)).Contains(value, StringComparer.OrdinalIgnoreCase);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // Exercise the byte limit and timeout after headers, without a declared Content-Length.
    private sealed class StreamedReply(byte[]? payload) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            payload is null ? Task.FromCanceled(new CancellationToken(true)) : stream.WriteAsync(payload).AsTask();
    }

    private sealed class GatewayHandler : HttpMessageHandler
    {
        public int Calls;
        public string? Actor, Path;
        public HttpMethod? Method;
        public JsonNode? Forwarded;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "{}";
        public bool Timeout;
        public bool NoStore = true;
        public HttpContent? StreamedBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Path = request.RequestUri!.AbsolutePath;
            Method = request.Method;
            Actor = request.Headers.GetValues("X-Junes-Operator-Id").Single();
            Check(request.RequestUri.GetLeftPart(UriPartial.Authority) == "https://junes.example.test" && request.RequestUri.Query == "" &&
                request.Headers.GetValues("X-Junes-Admin-Key").Single() == Gateway && Actor.StartsWith("op_", StringComparison.Ordinal) &&
                Actor.Length <= 128 && Actor[3..].All(char.IsAsciiHexDigit) && Actor.Length >= 35, "Untrusted gateway or operator alias");
            Check(!new[] { "Origin", "Cookie", "Authorization", "X-CSRF-TOKEN", "X-Role", "X-Test-Role" }.Any(request.Headers.Contains),
                "Unexpected browser header forwarded to Junes");
            if (request.Method == HttpMethod.Get)
                Check(request.Content == null, "Read-only operator requests cannot forward a body");
            Forwarded = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
            if (Timeout) throw new TaskCanceledException("private-gateway-detail");
            var response = new HttpResponseMessage(Status)
            {
                Content = StreamedBody ?? new StringContent(Status == HttpStatusCode.OK ? Body : "private-gateway-detail", Encoding.UTF8, "application/json")
            };
            if (StreamedBody != null) response.Content.Headers.ContentType = new("application/json");
            if (NoStore && Path.EndsWith("/" + NetworksPath, StringComparison.Ordinal))
                response.Headers.CacheControl = new() { NoStore = true };
            return response;
        }
    }
}
