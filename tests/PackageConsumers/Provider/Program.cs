using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sengoku.Observability;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Common.Interfaces;
using SengokuProvider.Library.Services.Events;

// Deliberately no default appsettings/environment configuration or broad Backend startup.
const string unusedDatabase = "Host=127.0.0.1;Port=1;Database=sengoku_local_package;Username=unused;Timeout=1";
using var host = new HostBuilder().UseDefaultServiceProvider(options => {
    options.ValidateScopes = true; options.ValidateOnBuild = true;
}).ConfigureServices(services => {
    services.AddSingleton<IntakeValidator>();
    services.AddSingleton<RequestThrottler>();
    services.AddSingleton<ICommonDatabaseService>(_ => new CommonDatabaseService(unusedDatabase));
    services.AddSingleton(_ => new HttpClient(new RejectNetwork()));
    services.AddSingleton(provider => new GraphQLHttpClient(new GraphQLHttpClientOptions {
        EndPoint = new Uri("https://127.0.0.1:1/graphql")
    }, new NewtonsoftJsonSerializer(), provider.GetRequiredService<HttpClient>()));
    services.AddScoped<IEventQueryService>(provider => new EventQueryService(unusedDatabase,
        provider.GetRequiredService<GraphQLHttpClient>(), provider.GetRequiredService<IntakeValidator>(),
        provider.GetRequiredService<RequestThrottler>(), provider.GetRequiredService<ICommonDatabaseService>()));
    services.AddSingleton<RecordingSink>();
    services.AddSingleton<IOperationSink>(provider => provider.GetRequiredService<RecordingSink>());
    services.AddSingleton<OperationDataPolicy>();
    services.AddSingleton<OperationLogger>();
}).Build();
if (host.Services.GetServices<IHostedService>().Any()) throw new Exception("Unrelated worker registered.");
if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS")))
    throw new Exception("Runtime inherited package credentials.");
await host.StartAsync();
using (var scope = host.Services.CreateScope())
    _ = scope.ServiceProvider.GetRequiredService<IEventQueryService>();
using (var operation = host.Services.GetRequiredService<OperationLogger>().Begin("Package consumer startup")) operation.Complete();
if (host.Services.GetRequiredService<RecordingSink>().Count == 0) throw new Exception("Observability dependency did not execute.");
await host.StopAsync();
Console.WriteLine("PASS Provider and Observability packages: leaf service resolution, startup/shutdown, no hosted workers or feed credentials.");

sealed class RecordingSink : IOperationSink
{
    public int Count { get; private set; }
    public void Write(OperationPackage package) => Count++;
}
sealed class RejectNetwork : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        => throw new Exception("Package startup attempted external HTTP.");
}
