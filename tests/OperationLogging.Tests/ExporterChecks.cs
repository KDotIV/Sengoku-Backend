using System.IO.Compression;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sengoku.Observability;
using SengokuDispatcher.Library.Services.Diagnostics;
using SengokuProvider.Library.Models.Broadcasts;
using SengokuProvider.Library.Services.Broadcasts;

internal static class ExporterChecks
{
    internal static async Task Run()
    {
        VerifyVipAuditDataPolicy();
        using var diagnostics = new ExportDiagnostics();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var envelopes = new ConcurrentQueue<JsonElement>();
        app.MapPost("/{**path}", async (HttpRequest request) =>
        {
            Stream body = request.Body;
            if (request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
                body = new GZipStream(body, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(body);
            var batch = ReadEnvelopes(await reader.ReadToEndAsync());
            foreach (var item in batch) envelopes.Enqueue(item);
            if (envelopes.Any(item => Title(item) == "Exporter.Contract") && envelopes.Any(item => Title(item) == "VipSourceSaved") &&
                envelopes.Any(item => Title(item) == "Database.Pool"))
                received.TrySetResult();
            return Results.Json(new { itemsReceived = batch.Length, itemsAccepted = batch.Length, errors = Array.Empty<object>() });
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = "InstrumentationKey=00000000-0000-0000-0000-000000000001;IngestionEndpoint=" + address,
            ["OperationLogging:ServiceName"] = "Sengoku.OperationLogging.Tests"
        }).Build();
        using (var sink = new AzureOperationSink(config))
        {
            var logger = new OperationLogger(sink, new OperationDataPolicy());
            const string gateway = "DO-NOT-EXPORT-SYNTHETIC-GATEWAY-CREDENTIAL";
            const string privateName = "DO-NOT-EXPORT-SOURCE-DISPLAY-NAME";
            const string privateMetadata = "DO-NOT-EXPORT-UNREVIEWED-METADATA";
            using var upstream = new HttpClient(new AcceptedVipTransport());
            var client = new JunesVipClient(upstream, Options.Create(new JunesVipOptions
            {
                BaseUrl = "https://junes.example.test", GatewayKey = gateway
            }), NullLogger<JunesVipClient>.Instance);
            var service = new VipAdminService(client, NullLogger<VipAdminService>.Instance, logger);
            var administrator = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "93"), new Claim(ClaimTypes.Role, "Admin")
            ], "SyntheticExporterCheck"));
            using (var root = logger.Begin("Exporter.Contract", OperationFields.Of(("GatewayKey", gateway),
                ("Cookie", privateMetadata), ("X-CSRF-TOKEN", privateMetadata), ("Unknown", privateMetadata))))
            {
                OperationLog.Event("Database.Committed", ("Committed", true));
                await service.SaveAsync(administrator, "synthetic-exporter",
                    new VipSourceDefinition("synthetic-exporter", privateName, "twitch", "syntheticlocal", "UTC", false, [], 6),
                    "request\r\nexporter\u2028check", default);
                root.Complete();
            }
            using (var monitor = new PostgresPoolMonitor(config, sink))
            using (var meter = new Meter("Sengoku.PostgreSQL"))
            {
                await monitor.StartAsync(default);
                var checkout = meter.CreateHistogram<double>("sengoku.checkout.duration", "s");
                foreach (var outcome in new[] { "53300", "57P03", privateMetadata })
                    checkout.Record(0.0125, new KeyValuePair<string, object?>("pool", privateMetadata),
                        new KeyValuePair<string, object?>("outcome", outcome));
                monitor.Collect(true);
                await monitor.StopAsync(default);
            }
            // Exercise the real exporter/serializer and its normal batching against a local fake ingestion endpoint.
            try { await received.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (TimeoutException) { throw new InvalidOperationException("Exporter diagnostics: " + string.Join(" | ", diagnostics.Events) + "; failed writes=" + TelemetryHealth.FailedWrites); }
            var rootEnvelope = envelopes.Single(item => Title(item) == "Exporter.Contract");
            var poolProperties = Properties(envelopes.Single(item => Title(item) == "Database.Pool"));
            using var poolFields = JsonDocument.Parse(poolProperties.GetProperty("Data").GetString()!);
            using var poolStages = JsonDocument.Parse(poolProperties.GetProperty("Stages").GetString()!);
            var pool = poolFields.RootElement;
            var stage = poolStages.RootElement.EnumerateArray().Single();
            if (pool.GetProperty("Pool").GetString() != "unknown" || pool.TryGetProperty("Used", out _) ||
                pool.GetProperty("TooMany").GetString() != "1" || pool.GetProperty("Unavailable").GetString() != "1" ||
                pool.GetProperty("OtherFailures").GetString() != "1" || pool.GetProperty("Polls").GetString() != "0" ||
                stage.GetProperty("Title").GetString() != "Pool.Checkout" ||
                stage.GetProperty("Data").GetProperty("Samples").GetString() != "3" ||
                stage.GetProperty("Data").GetProperty("P99Us").GetString() != "12500")
                throw new InvalidOperationException("Azure exporter lost pool fields or supplied an unobserved gauge.");
            var auditEnvelope = envelopes.Single(item => Title(item) == "VipSourceSaved");
            var rootProperties = Properties(rootEnvelope);
            var auditProperties = Properties(auditEnvelope);
            using var stages = JsonDocument.Parse(rootProperties.GetProperty("Stages").GetString()!);
            using var fields = JsonDocument.Parse(auditProperties.GetProperty("Data").GetString()!);
            var data = fields.RootElement;
            if (rootEnvelope.GetProperty("data").GetProperty("baseType").GetString() != "EventData" ||
                auditEnvelope.GetProperty("data").GetProperty("baseData").GetProperty("name").GetString() != "Sengoku.Operation" ||
                !stages.RootElement.EnumerateArray().Any(stage => stage.GetProperty("Title").GetString() == "Database.Committed") ||
                auditProperties.GetProperty("Status").ToString() != "Succeeded" ||
                !string.Equals(auditProperties.GetProperty("IsFinal").ToString(), "true", StringComparison.OrdinalIgnoreCase) ||
                data.GetProperty("AdministratorUserId").GetString() != "93" || data.GetProperty("SourceKey").GetString() != "synthetic-exporter" ||
                data.GetProperty("Version").GetString() != "7" || data.GetProperty("EventCode").GetString() != "8401" ||
                data.GetProperty("RequestId").GetString() != "requestexportercheck" ||
                auditProperties.GetProperty("TraceId").ToString() != rootProperties.GetProperty("TraceId").ToString() ||
                auditProperties.GetProperty("ParentSpanId").ToString() != rootProperties.GetProperty("SpanId").ToString() ||
                auditProperties.GetProperty("OperationId").ToString() == rootProperties.GetProperty("OperationId").ToString())
                throw new InvalidOperationException("Azure exporter did not preserve the accepted VIP audit fields and request correlation.");
            var serialized = JsonSerializer.Serialize(envelopes.ToArray());
            if (serialized.Contains(gateway) || serialized.Contains(privateName) || serialized.Contains(privateMetadata) ||
                serialized.Contains("syntheticlocal"))
                throw new InvalidOperationException("Azure exporter exposed a credential, unreviewed value or source document.");
        }
        await app.StopAsync();
        Console.WriteLine("PASS real Azure Monitor exporter pool/operation/VIP audit fields, correlation and redaction against local ingestion.");
    }
    private static void VerifyVipAuditDataPolicy()
    {
        var policy = new OperationDataPolicy();
        var accepted = policy.Sanitize(OperationFields.Of(("AdministratorUserId", 1), ("Version", int.MaxValue),
            ("SourceKey", new string('a', 80)), ("RequestId", new string('r', 100))));
        if (accepted.Count != 4 || accepted["AdministratorUserId"] != "1" || accepted["Version"] != "2147483647" ||
            accepted["SourceKey"].Length != 80 || accepted["RequestId"].Length != 100)
            throw new InvalidOperationException("VIP audit policy rejected valid bounded identifiers.");
        foreach (var field in new[] { "AdministratorUserId", "Version" })
        foreach (var invalid in new object[] { 0, -1, "93", 93L, 93m, true, new { Value = 93 } })
            if (policy.Sanitize(OperationFields.Of((field, invalid))).Count != 0)
                throw new InvalidOperationException("VIP audit numeric fields must be positive typed account IDs and versions.");
        foreach (var invalid in new object[] { "", "Uppercase", "source_key", "source key", "source\n", "source\u2028", new string('a', 81), 93 })
            if (policy.Sanitize(OperationFields.Of(("SourceKey", invalid))).Count != 0)
                throw new InvalidOperationException("VIP audit policy allowed an invalid source key.");
        foreach (var invalid in new object[] { "", "request id", "request\n", "request\u2028", new string('r', 101), 93 })
            if (policy.Sanitize(OperationFields.Of(("RequestId", invalid))).Count != 0)
                throw new InvalidOperationException("VIP audit policy allowed an invalid request ID.");
    }
    private static JsonElement Properties(JsonElement envelope) => envelope.GetProperty("data").GetProperty("baseData").GetProperty("properties");
    private static string? Title(JsonElement envelope) => Properties(envelope).GetProperty("Title").GetString();
    private static JsonElement[] ReadEnvelopes(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray() : [document.RootElement.Clone()];
        }
        catch (JsonException)
        {
            // The ingestion protocol also accepts newline-delimited telemetry envelopes.
            var lines = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) throw;
            return lines.SelectMany(ReadEnvelopes).ToArray();
        }
    }
    private sealed class AcceptedVipTransport : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Put || request.RequestUri?.AbsoluteUri != "https://junes.example.test/internal/v1/vip-sources/synthetic-exporter")
                throw new InvalidOperationException("Unexpected synthetic VIP transport request.");
            var source = await request.Content!.ReadFromJsonAsync<VipSourceDefinition>(cancellationToken: ct);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(source! with { Version = source!.Version + 1 }) };
        }
    }
    private sealed class ExportDiagnostics : EventListener
    {
        internal ConcurrentQueue<string> Events { get; } = new();
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name.Contains("OpenTelemetry", StringComparison.Ordinal)) EnableEvents(source, EventLevel.Warning);
        }
        protected override void OnEventWritten(EventWrittenEventArgs args) => Events?.Enqueue(args.EventName + ": " + string.Join(";", args.Payload?.Select(value => value?.ToString()) ?? []));
    }
}
