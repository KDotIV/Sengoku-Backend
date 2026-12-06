using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SengokuProvider.Library.Services.Broadcasts;

namespace SengokuProvider.Library.Configurations;

public static class JunesVipConfiguration
{
    public static void AddJunesVipAdmin(this WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<JunesVipOptions>().BindConfiguration("Junes:VipAdmin")
            .Validate(options => options.IsValid(), "Junes VIP configuration requires an HTTPS origin and a 32–512 character server credential, or both settings absent.")
            .ValidateOnStart();
        builder.Services.AddAuthorization(options => options.AddPolicy("JunesVipAdmin", policy => policy
            .RequireAuthenticatedUser().RequireRole("Admin").RequireAssertion(context => VipAdministrator.TryResolve(context.User, out _))));
        builder.Services.AddHttpClient<JunesVipClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }).RemoveAllLoggers();
        builder.Services.AddScoped<VipAdminService>();
    }
}
