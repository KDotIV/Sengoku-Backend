using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SengokuProvider.Library.Models.Broadcasts;
using SengokuProvider.Library.Services.Users;

namespace LocalEnvironment;

internal sealed class VipSessionChecks : HttpMessageHandler
{
    private const string Route = "/api/admin/vip-sources";
    private const string OperatorRoute = "/api/admin/junes/operations/";
    public const string GatewayKey = "synthetic-junes-session-integration-credential";
    private static readonly VipSourceDefinition Initial = new("synthetic-weekly", "Synthetic weekly", "twitch",
        "syntheticlocal", "America/New_York", true, [new(3, "19:00", 120, null)], 0);
    private VipSourceDefinition? saved;
    private int calls;

    public async Task Run(Uri address, X509Certificate2 certificate)
    {
        var adminCookies = new CookieContainer();
        using var admin = Client(adminCookies);
        using var subscriber = Client(new CookieContainer());
        HttpClient Client(CookieContainer cookies) => new(new HttpClientHandler
        {
            CookieContainer = cookies,
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
        })
        { BaseAddress = address };

        async Task Denied(HttpClient client, HttpStatusCode expected)
        {
            var before = calls;
            client.DefaultRequestHeaders.Add("X-Role", "sengoku_admin");
            client.DefaultRequestHeaders.Add("X-Junes-Admin-Key", GatewayKey);
            try
            {
                foreach (var body in new[] { "", "null", "{", "{}", JsonSerializer.Serialize(Initial) })
                {
                    using var content = new StringContent(body, Encoding.UTF8, "application/json");
                    using var response = await client.PutAsync(Route + "/" + Initial.Key, content);
                    Check(response.StatusCode == expected, "Session authorization must precede every body variant");
                }
                using var read = await client.GetAsync(Route);
                Check(read.StatusCode == expected && calls == before, "Denied sessions must never reach Junes");
                foreach (var path in new[] { "status", "active-networks", "receipts/invalid", "commands", "adjustments/preview", "adjustments/commit" })
                {
                    using var result = path is "status" or "active-networks" or "receipts/invalid"
                        ? await client.GetAsync(OperatorRoute + path)
                        : await client.PostAsync(OperatorRoute + path, new StringContent("{", Encoding.UTF8, "application/json"));
                    Check(result.StatusCode == expected && result.Headers.CacheControl?.NoStore == true,
                        "TV controls must reject untrusted sessions before parsing input and prevent caching");
                }
            }
            finally
            {
                client.DefaultRequestHeaders.Remove("X-Role");
                client.DefaultRequestHeaders.Remove("X-Junes-Admin-Key");
            }
        }
        static async Task Csrf(HttpClient client)
        {
            using var response = await client.GetAsync("/api/user/Csrf");
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", body.GetProperty("requestToken").GetString());
        }
        static async Task Login(HttpClient client, string email)
        {
            await Csrf(client);
            using var response = await client.PostAsJsonAsync("/api/user/Login", new { email, password = "LocalOnly-12345!" });
            response.EnsureSuccessStatusCode();
            await Csrf(client);
        }
        await Denied(admin, HttpStatusCode.Unauthorized);
        await Login(subscriber, "subscriber@local.test");
        await Denied(subscriber, HttpStatusCode.Forbidden);
        await Login(admin, "admin@local.test");
        using (var status = await admin.GetAsync(OperatorRoute + "status"))
            Check(status.StatusCode == HttpStatusCode.ServiceUnavailable,
                "A real VIP administrator cannot activate unconfigured TV controls");
        using (var networks = await admin.GetAsync(OperatorRoute + "active-networks"))
            Check(networks.StatusCode == HttpStatusCode.ServiceUnavailable && networks.Headers.CacheControl?.NoStore == true,
                "A real Admin login alone cannot enable network access");
        var session = adminCookies.GetCookies(address)[SessionAuthenticationHandler.CookieName]!;
        Check(session.Secure && session.HttpOnly, "Real secure session cookie required");
        var replay = session.Value;
        admin.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        using (var response = await admin.PutAsJsonAsync(Route + "/" + Initial.Key, Initial))
            Check(response.StatusCode == HttpStatusCode.BadRequest && calls == 0, "Real session cannot bypass CSRF");
        admin.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
        using (var response = await admin.PutAsJsonAsync(Route + "/" + Initial.Key, Initial))
            Check(response.StatusCode == HttpStatusCode.BadRequest && calls == 0, "Invalid CSRF cannot reach Junes");
        await Csrf(admin);
        using (var response = await admin.PutAsJsonAsync(Route + "/" + Initial.Key, Initial))
        {
            response.EnsureSuccessStatusCode();
            Check((await response.Content.ReadFromJsonAsync<VipSourceDefinition>())?.Version == 1, "Create returns accepted version");
        }
        using (var response = await admin.GetAsync(Route))
        {
            response.EnsureSuccessStatusCode();
            var list = await response.Content.ReadFromJsonAsync<VipSourceDefinition[]>();
            Check(list is [{ Version: 1, Enabled: true }], "Read returns saved definition");
        }
        using (var response = await admin.PutAsJsonAsync(Route + "/" + Initial.Key, Initial))
            Check(response.StatusCode == HttpStatusCode.Conflict && saved?.Version == 1, "Stale edit cannot overwrite registry");
        using (var response = await admin.PutAsJsonAsync(Route + "/" + Initial.Key, Initial with { Version = 1, Enabled = false }))
        {
            response.EnsureSuccessStatusCode();
            Check((await response.Content.ReadFromJsonAsync<VipSourceDefinition>()) is { Version: 2, Enabled: false },
                "Disable uses versioned update and preserves source");
        }
        using (var logout = await admin.PostAsync("/api/user/Logout", null)) logout.EnsureSuccessStatusCode();
        adminCookies.Add(address, new Cookie(SessionAuthenticationHandler.CookieName, replay, "/") { Secure = true, HttpOnly = true });
        await Denied(admin, HttpStatusCode.Unauthorized);
        adminCookies.Add(address, new Cookie(SessionAuthenticationHandler.CookieName, "fabricated-session", "/") { Secure = true, HttpOnly = true });
        await Denied(admin, HttpStatusCode.Unauthorized);
        using (var logout = await subscriber.PostAsync("/api/user/Logout", null)) logout.EnsureSuccessStatusCode();
        Check(calls == 4, "One upstream call per authorized operation, no denied effects or retries");
        Console.WriteLine("PASS VIP production HTTPS admin/subscriber login, real session cookies, CSRF, anonymous/revoked/forged sessions, create/list/conflict/disable and zero denied upstream calls");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        calls++;
        var uri = request.RequestUri ?? throw new InvalidOperationException("Missing Junes URI");
        Check(uri.Scheme == "https" && uri.Host == "junes.example.test" &&
            request.Headers.GetValues("X-Junes-Admin-Key").Single() == GatewayKey &&
            !request.Headers.Contains("Cookie") && !request.Headers.Contains("X-CSRF-TOKEN"), "Fixed service boundary");
        if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/internal/v1/vip-sources/")
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(saved is null ? Array.Empty<VipSourceDefinition>() : [saved]) };
        Check(request.Method == HttpMethod.Put && uri.AbsolutePath == "/internal/v1/vip-sources/" + Initial.Key,
            "Only expected upstream routes");
        var source = (await request.Content!.ReadFromJsonAsync<VipSourceDefinition>(cancellationToken: ct))!;
        if (source.Version != (saved?.Version ?? 0)) return new(HttpStatusCode.Conflict);
        saved = source with { Version = source.Version + 1 };
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(saved) };
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
