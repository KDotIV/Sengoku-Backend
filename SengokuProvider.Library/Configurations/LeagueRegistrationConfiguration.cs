using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SengokuProvider.Library.Services.Leagues;

namespace SengokuProvider.Library.Configurations;

public static class LeagueRegistrationConfiguration
{
    public static void AddLeagueRegistration(this WebApplicationBuilder builder, string connectionString)
    {
        builder.Services.AddScoped<ILeagueRegistrationService>(_ => new LeagueRegistrationService(connectionString));
    }
}
