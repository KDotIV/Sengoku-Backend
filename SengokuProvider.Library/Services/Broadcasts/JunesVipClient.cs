using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SengokuProvider.Library.Models.Broadcasts;

namespace SengokuProvider.Library.Services.Broadcasts;

public sealed class JunesVipOptions
{
    public string? BaseUrl { get; set; }
    public string? GatewayKey { get; set; }
    public bool IsValid() => (string.IsNullOrEmpty(BaseUrl) && string.IsNullOrEmpty(GatewayKey)) ||
        (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.AbsolutePath == "/" &&
         uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
         GatewayKey is { Length: >= 32 and <= 512 } && GatewayKey.All(c => c is >= '!' and <= '~'));
}
public sealed class JunesVipException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
public sealed class JunesVipClient(HttpClient http, IOptions<JunesVipOptions> options, ILogger<JunesVipClient> logger)
{
    private const int MaximumResponseBytes = 1024 * 1024;
    private const string Path = "internal/v1/vip-sources/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };

    public async Task<IReadOnlyList<VipSourceDefinition>> ListAsync(CancellationToken ct)
    {
        var result = await SendAsync<VipSourceDefinition[]>(HttpMethod.Get, Path, null, ct);
        if (result.Length > 100 || result.Select(item => item?.Key).Distinct().Count() != result.Length) throw InvalidResponse();
        ValidateResponse(result);
        return result;
    }
    public async Task<VipSourceDefinition> SaveAsync(string key, VipSourceDefinition source, CancellationToken ct)
    {
        if (!VipSourceValidation.ValidKey(key) || source.Key != key || source.Version == int.MaxValue)
            throw new ArgumentException("Invalid VIP source key or version.");
        var result = await SendAsync<VipSourceDefinition>(HttpMethod.Put, Path + Uri.EscapeDataString(key), source, ct);
        ValidateResponse([result]);
        if (result.Key != key || result.Version != source.Version + 1) throw InvalidResponse();
        return result;
    }
    private async Task<T> SendAsync<T>(HttpMethod method, string path, VipSourceDefinition? source, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.IsValid() || string.IsNullOrEmpty(settings.BaseUrl) || string.IsNullOrEmpty(settings.GatewayKey))
            throw new JunesVipException(503, "VIP administration is not configured.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(method, new Uri(new Uri(settings.BaseUrl), path));
        request.Headers.Add("X-Junes-Admin-Key", settings.GatewayKey);
        if (source is not null) request.Content = JsonContent.Create(source, options: Json);
        try
        {
            // Exactly one send: reconcile a lost write acknowledgement by reading the current version.
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.BadRequest) throw new JunesVipException(400, "Junes rejected the source. Check its provider identity, schedule and enabled game IDs.");
            if (response.StatusCode == HttpStatusCode.Conflict) throw new JunesVipException(409, "The VIP source changed or its key is reserved. Reload the list before editing.");
            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Junes VIP request failed with HTTP {Status}; the request was not retried.", (int)response.StatusCode);
                throw new JunesVipException(503, "VIP administration is temporarily unavailable. Reload the list before retrying a change.");
            }
            if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw InvalidResponse();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (body.Length + read > MaximumResponseBytes) throw InvalidResponse();
                await body.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
            }
            return JsonSerializer.Deserialize<T>(body.ToArray(), Json) ?? throw InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Junes VIP request timed out; its outcome may be unknown. No retry was sent.");
            throw new JunesVipException(504, "Junes did not respond in time. Reload the list to check whether the change was saved.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            logger.LogWarning("Junes VIP transport failed; its outcome may be unknown. No retry was sent.");
            throw new JunesVipException(503, "Junes is unavailable. Reload the list to check whether the change was saved.");
        }
        catch (JsonException) { throw InvalidResponse(); }
    }
    private static void ValidateResponse(IEnumerable<VipSourceDefinition> sources)
    {
        foreach (var source in sources)
        {
            try { VipSourceValidation.Validate(source); }
            catch (ArgumentException) { throw InvalidResponse(); }
            if (source.Version < 1) throw InvalidResponse();
        }
    }
    private static JunesVipException InvalidResponse() => new(502, "Junes returned an invalid response. Reload the list before retrying a change.");
}
