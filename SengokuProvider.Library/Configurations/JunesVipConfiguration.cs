using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Sengoku.Observability;
using SengokuProvider.Library.Services.Broadcasts;

namespace SengokuProvider.Library.Configurations;

public static class JunesVipConfiguration
{
    public static void AddJunesVipAdmin(this WebApplicationBuilder builder)
    {
        // Include accepted-save export without enabling hosted diagnostics or general logging.
        // Hosts may register their own policy/sink first, or opt into full operation logging.
        builder.Services.TryAddSingleton<OperationDataPolicy>();
        builder.Services.TryAddSingleton<IOperationSink, AzureOperationSink>();
        builder.Services.TryAddSingleton<OperationLogger>();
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

        // The VIP editor can be enabled independently of schedule controls.
        builder.Services.AddOptions<JunesOperationsOptions>().BindConfiguration("Junes:Operations")
            .Validate<IOptions<JunesVipOptions>>((options, vip) => options.IsValid(vip.Value),
                "Junes operations require a configured gateway and a separate 32-byte hexadecimal operator alias key.")
            .ValidateOnStart();
        builder.Services.AddHttpClient("JunesOperations", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }).RemoveAllLoggers();
        builder.Services.AddScoped<JunesOperationsService>();
    }
}
