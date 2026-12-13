using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Dapper;
using GraphQL;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using Npgsql;
using SengokuProvider.Library.Services.Common;

namespace LocalEnvironment;

internal static class RequestSchedulerChecks
{
    private sealed class Transport : HttpMessageHandler
    {
        public ConcurrentQueue<RequestPriority> Starts { get; } = new();
        public bool ThrottleNext { get; set; }
        public TaskCompletionSource Twenty { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Starts.Enqueue(RequestThrottler.CurrentPriority);
            if (Starts.Count == 20) Twenty.TrySetResult();
            var response = new HttpResponseMessage(ThrottleNext ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"ok":true}}""", Encoding.UTF8, "application/json")
            };
            if (ThrottleNext) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3));
            ThrottleNext = false;
            return Task.FromResult(response);
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task Run(string connection)
    {
        // Program checks the disposable local database and excludes persistent snapshots.
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        RequestThrottler Host(int rpm = 80)
        {
            var cs = new NpgsqlConnectionStringBuilder(connection)
            {
                ApplicationName = "synthetic-budget-" + Guid.NewGuid().ToString("N"),
                MaxPoolSize = 1, MinPoolSize = 0
            };
            return new RequestThrottler(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:AlexandriaConnectionString"] = cs.ConnectionString,
                    ["GraphQLSettings:SharedScheduler:Enabled"] = "true",
                    ["GraphQLSettings:RequestsPerMinute"] = rpm.ToString()
                }).Build());
        }

        using var provider = Host();
        using var dispatcher = Host();
        using var transport = new Transport();
        using var http = new HttpClient(transport);
        using var client = new GraphQLHttpClient(new GraphQLHttpClientOptions
        {
            EndPoint = new Uri("https://example.test/graphql"),
            EnableAutomaticPersistedQueries = _ => false
        }, new NewtonsoftJsonSerializer(), http);

        async Task Send(RequestThrottler host, RequestPriority priority, CancellationToken ct)
        {
            using var scope = RequestThrottler.UsePriority(priority);
            await host.CreateSession(client).SendQueryAsync<object>(new GraphQLRequest("query Synthetic { ok }"), ct);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        // Keep the first turn closed until all three FIFO heads are competing.
        await db.ExecuteAsync("SELECT public.request_scheduler_pause(2000)");
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var calls = Enumerable.Range(0, 12).SelectMany(_ => new[]
            {
                Send(provider, RequestPriority.High, waiting.Token),
                Send(dispatcher, RequestPriority.Normal, waiting.Token),
                Send(dispatcher, RequestPriority.Background, waiting.Token)
            }).ToArray();
            try
            {
                await transport.Twenty.Task.WaitAsync(ct);
            }
            finally
            {
                await waiting.CancelAsync();
                try { await Task.WhenAll(calls); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            Require(calls.All(t => t.IsCompletedSuccessfully || t.IsCanceled), "A competing host failed.");
        }
        var starts = transport.Starts.ToArray();
        Require(starts.Length == 20 && starts.Count(p => p == RequestPriority.High) == 8 &&
            starts.Count(p => p == RequestPriority.Normal) == 7 && starts.Count(p => p == RequestPriority.Background) == 5,
            "Expected 8/7/5 grants across two independent hosts under contention.");
        Require(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM public.request_scheduler_tickets") == 0,
            "Cancellation left pending requests.");

        using (var mismatched = Host(79))
        {
            try { await Send(mismatched, RequestPriority.High, ct); throw new Exception("Inconsistent rates accepted."); }
            catch (PostgresException ex) when (ex.SqlState == "22023") { }
            Require(transport.Starts.Count == 20, "A rejected database decision reached the HTTP client.");
        }
        transport.ThrottleNext = true;
        try { await Send(dispatcher, RequestPriority.Background, ct); throw new Exception("Missing HTTP 429."); }
        catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { }
        var timer = Stopwatch.StartNew();
        await Send(provider, RequestPriority.High, ct);
        Require(timer.Elapsed >= TimeSpan.FromSeconds(2.7), "A second host ignored the shared Retry-After.");
        timer.Restart();
        await Send(dispatcher, RequestPriority.Background, ct);
        await Send(dispatcher, RequestPriority.Background, ct);
        Require(transport.Starts.Count == 24 && timer.Elapsed >= TimeSpan.FromSeconds(1.3),
            "A lone priority must borrow idle capacity while preserving aggregate pacing.");

        // A local pause can race with an existing database ticket, for example
        // when a 429 arrives and the shared cooldown cannot be published.
        await db.ExecuteAsync("SELECT public.request_scheduler_pause(1500)");
        var pending = Send(provider, RequestPriority.High, ct);
        while (await db.ExecuteScalarAsync<int>("SELECT count(*) FROM public.request_scheduler_tickets") != 1)
            await Task.Delay(10, ct);
        timer.Restart();
        var localPause = provider.PauseRequests(client);
        await pending;
        Require(timer.Elapsed >= TimeSpan.FromSeconds(4.8) && transport.Starts.Count == 25,
            "An already queued request bypassed a newly established local pause.");
        await localPause;

        await db.ExecuteAsync("SELECT public.request_scheduler_pause(10000)");
        using (var burst = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var queued = Enumerable.Range(0, 33).Select(_ => Send(provider, RequestPriority.High, burst.Token)).ToArray();
            try
            {
                try { await Send(provider, RequestPriority.High, burst.Token); throw new Exception("Unbounded local queue."); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable) { }
                // A second process and another priority may wait, but this burst has just one database ticket.
                while (await db.ExecuteScalarAsync<int>("SELECT count(*) FROM public.request_scheduler_tickets") != 1)
                    await Task.Delay(10, ct);
            }
            finally
            {
                await burst.CancelAsync();
                try { await Task.WhenAll(queued); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            Require(queued.All(t => t.IsCanceled) && transport.Starts.Count == 25 &&
                await db.ExecuteScalarAsync<int>("SELECT count(*) FROM public.request_scheduler_tickets") == 0,
                "Burst cancellation must release the head and never send queued requests.");
        }
        Console.WriteLine("PASS PostgreSQL scheduler across two hosts, 8/7/5 split, cancellation, configuration fence, 429 cooldown, idle reuse and bounded bursts.");
    }
}
