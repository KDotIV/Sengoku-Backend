using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SengokuDispatcher.Library.Models.Feeds;
using SengokuDispatcher.Library.Models.Messaging;

namespace SengokuDispatcher.Library.Services.Remote;

/// <summary>Private service-to-service transport. It deliberately does not retry ambiguous sends.</summary>
public sealed class DispatcherClient(HttpClient client, IConfiguration configuration, IHostEnvironment environment)
{
    public async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        string? address = configuration["Dispatcher:BaseUrl"];
        string? key = configuration["Dispatcher:ApiKey"];
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            key is not { Length: >= 32 })
        {
            throw new InvalidOperationException("Configure a private HTTPS Dispatcher:BaseUrl and a Dispatcher:ApiKey of at least 32 characters.");
        }
        if (!path.StartsWith("internal/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Only internal Dispatcher routes are supported.");

        using var request = new HttpRequestMessage(method, new Uri(address!.TrimEnd('/') + "/" + path));
        if (Activity.Current?.Id is { } traceParent)
            request.Headers.TryAddWithoutValidation("traceparent", traceParent);
        request.Headers.Add("X-Dispatcher-Key", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (body != null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, ct);
    }

    public async Task<T?> Post<T>(string path, object body, CancellationToken ct = default)
    {
        using var response = await Send(HttpMethod.Post, path, body, ct);
        ct.ThrowIfCancellationRequested();
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<T>(ct);

        // A gateway can return HTML or no body at all. Only business errors carry a caller-facing message.
        throw response.StatusCode switch
        {
            HttpStatusCode.Conflict => new FeedConflictException(await ReadBusinessMessage(response.Content, ct)),
            HttpStatusCode.BadRequest => new ArgumentException(await ReadBusinessMessage(response.Content, ct)),
            HttpStatusCode.Forbidden => new UnauthorizedAccessException(await ReadBusinessMessage(response.Content, ct)),
            _ => new HttpRequestException("Dispatcher could not complete the communication request.", null, response.StatusCode)
        };
    }

    private static async Task<string> ReadBusinessMessage(HttpContent content, CancellationToken ct)
    {
        const string fallback = "The background communication request failed.";
        var mediaType = content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
            mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) != true)
            return fallback;

        try
        {
            var error = await content.ReadFromJsonAsync<DispatcherError>(ct);
            return string.IsNullOrWhiteSpace(error?.Message) ? fallback : error.Message;
        }
        catch (JsonException) { return fallback; }
        catch (InvalidOperationException ex) when (ex.InnerException is ArgumentException) { return fallback; } // invalid charset
    }
}
