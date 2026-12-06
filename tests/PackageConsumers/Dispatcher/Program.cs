using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SengokuDispatcher.Library.Services.Feeds;
using SengokuProvider.Library.Models.Feeds;

// Ephemeral keys are TEST ONLY. A real destination store needs the existing persistent
// application identity/key ring; this fixture never reads or writes destinations.
using var host = new HostBuilder().UseDefaultServiceProvider(options => {
    options.ValidateScopes = true; options.ValidateOnBuild = true;
}).ConfigureServices(services => {
    services.AddSingleton<IDataProtectionProvider>(_ => new EphemeralDataProtectionProvider());
    services.AddScoped<IEventFeedStore>(provider => new EventFeedStore(
        "Host=127.0.0.1;Port=1;Database=sengoku_local_package;Username=unused;Timeout=1",
        provider.GetRequiredService<IDataProtectionProvider>()));
}).Build();
if (host.Services.GetServices<IHostedService>().Any()) throw new Exception("Unrelated worker registered.");
if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS")))
    throw new Exception("Runtime inherited package credentials.");
await host.StartAsync();
using (var scope = host.Services.CreateScope())
    _ = scope.ServiceProvider.GetRequiredService<IEventFeedStore>();
if (GameHeaderCatalog.ShortName(43868) != "SF6") throw new Exception("Dispatcher assembly did not execute.");
_ = new EventFeedFilter(); // Provider is resolved transitively, with no ProjectReference.
await host.StopAsync();
Console.WriteLine("PASS Dispatcher package: transitive Provider, explicit store resolution, startup/shutdown, no hosted workers or feed credentials.");
