using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SengokuProvider.Library.Services.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using System.Threading.RateLimiting;
using SengokuProvider.Library.Services.Leagues;

namespace SengokuProvider.Library.Configurations;

public static class AccountAuthenticationConfiguration
{
    public const string OperatorOriginPolicy = "JunesOperatorOrigin";
    private const string OperatorOrigin = "https://battleledger.io";

    public static void AddAccountAuthentication(this WebApplicationBuilder builder, string connectionString)
    {
        builder.Services.AddScoped(_ => new AccountSessionStore(connectionString));
        builder.Services.AddHttpClient("StartggOAuth", client => client.Timeout = TimeSpan.FromSeconds(30)).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddScoped(sp => new StartggOAuthService(connectionString, builder.Configuration, sp.GetRequiredService<IHttpClientFactory>()));
        builder.Services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, _ => { });

        builder.Services.AddAuthorization(options => options.AddPolicy("LeagueScoringAdmin", policy => policy
            .RequireAuthenticatedUser().RequireRole("Admin")
            .RequireAssertion(context => LeagueScoringAdministrator.TryResolve(context.User, out _))));
        // Cookie-authenticated Provider requests must validate CSRF even when a new action
        // forgets its attribute. Dispatcher uses a separate header-authenticated boundary.
        builder.Services.Configure<MvcOptions>(options =>
            options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));
        var sameSite = CookieSameSite(builder.Configuration);

        builder.Services.AddAntiforgery(options => {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "__Host-sengoku-csrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = sameSite;
            options.Cookie.Path = "/";
        });

        var protection = builder.Services.AddDataProtection().SetApplicationName("Sengoku.Accounts");
        var keyPath = builder.Configuration["Authentication:DataProtectionKeyPath"];

        if (!string.IsNullOrWhiteSpace(keyPath)) protection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));

        builder.Services.AddRateLimiter(options => {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("account-entry", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
                }));
            options.AddPolicy("bracket-runner", context => RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? "anonymous:"+(context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                _ => new FixedWindowRateLimiterOptions { PermitLimit=20,Window=TimeSpan.FromMinutes(1),QueueLimit=0,AutoReplenishment=true }));
        });

        var origins = builder.Configuration.GetSection("Authentication:AllowedOrigins").Get<string[]>() ?? [];

        if (origins.Any(origin => !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Authority != uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port) ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || origin.EndsWith('/')))
            throw new InvalidOperationException("Authentication:AllowedOrigins must contain explicit HTTPS origins without trailing slashes.");

        // CORS controls browser access to responses. Reject the request itself before an
        // operator action can run, even when another account origin has a valid session.
        var allowOperator = origins.Contains(OperatorOrigin, StringComparer.Ordinal);
        builder.Services.AddAuthorization(options => options.AddPolicy(OperatorOriginPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => allowOperator && context.Resource is HttpContext http &&
                http.Request.Headers.Origin is { Count: 1 } origin && origin[0] == OperatorOrigin)));

        builder.Services.AddCors(options =>
        {
            options.AddPolicy("AccountFrontend", policy =>
            {
                if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials().WithExposedHeaders("Location");
            });
            options.AddPolicy(OperatorOriginPolicy, policy =>
            {
                if (allowOperator) policy.WithOrigins(OperatorOrigin).AllowAnyHeader().WithMethods("GET", "POST").AllowCredentials();
            });
        });
    }
    public static SameSiteMode CookieSameSite(IConfiguration configuration) => configuration["Authentication:CookieSameSite"] switch
    {
        null or "Lax" => SameSiteMode.Lax,
        "None" => SameSiteMode.None,
        _ => throw new InvalidOperationException("Authentication:CookieSameSite must be Lax or None.")
    };
    public static CookieOptions SessionCookie(IConfiguration configuration) => new() {
        HttpOnly = true, Secure = true, SameSite = CookieSameSite(configuration), Path = "/", IsEssential = true
    };
}

