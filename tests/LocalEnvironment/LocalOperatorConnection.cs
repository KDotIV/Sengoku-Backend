using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using SengokuProvider.Library.Services.Broadcasts;

namespace LocalEnvironment;

// Only the disposable fixture host uses the sibling Junes handoff. No certificate is installed.
internal sealed class LocalOperatorConnection
{
    private readonly Uri origin;
    private readonly string gatewayKey;
    private readonly string fingerprint;

    private LocalOperatorConnection(Uri origin, string gatewayKey, string fingerprint)
    {
        this.origin = origin;
        this.gatewayKey = gatewayKey;
        this.fingerprint = fingerprint;
    }

    public static bool TryLoad(string path, out LocalOperatorConnection? connection)
    {
        connection = null;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 65536) return false;
            using var document = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            var url = root.GetProperty("baseUrl").GetString();
            var key = root.GetProperty("gatewayKey").GetString();
            var pin = root.GetProperty("certificateSha256").GetString();
            if (root.GetProperty("syntheticHeartbeat").ValueKind != JsonValueKind.True ||
                !root.GetProperty("expiresAt").TryGetDateTimeOffset(out var expires) || expires <= DateTimeOffset.UtcNow ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "127.0.0.1" || uri.Port <= 0 ||
                key == null || !new JunesVipOptions { BaseUrl = url, GatewayKey = key }.IsValid() ||
                pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit))
                return false;
            connection = new(uri, key, pin);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            // A handoff contains temporary credentials. Even a parse failure must not print its contents.
            return false;
        }
    }

    public void Configure(IConfiguration configuration)
    {
        configuration["Junes:VipAdmin:BaseUrl"] = origin.AbsoluteUri;
        configuration["Junes:VipAdmin:GatewayKey"] = gatewayKey;
        configuration["Junes:Operations:Enabled"] = "true";
        configuration["Junes:Operations:OperatorAliasKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    }

    public void PinTransport(IServiceCollection services)
    {
        services.AddHttpClient("JunesOperations").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                request.RequestUri?.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority) &&
                certificate != null && certificate.NotBefore <= DateTime.Now && DateTime.Now < certificate.NotAfter &&
                certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(fingerprint, StringComparison.OrdinalIgnoreCase)
        });
    }

    public static async Task ServeAsync(WebApplication provider, WebApplication dispatcher, string baseUrl,
        X509Certificate2 certificate)
    {
        var directory = Directory.CreateDirectory(Path.Combine(".local-e2e", "tv-operator"));
        var path = Path.Combine(directory.FullName, "provider.json");
        var temporary = Path.Combine(directory.FullName, $"provider-{Environment.ProcessId}.tmp");
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
        {
            baseUrl, certificateSha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256), pid = Environment.ProcessId
        }));
        File.Move(temporary, path, overwrite: true);
        Console.WriteLine("Local TV operator ready. Press Ctrl+C or remove .local-e2e/tv-operator/provider.json to stop.");
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(
            provider.Lifetime.ApplicationStopping, dispatcher.Lifetime.ApplicationStopping);
        try
        {
            while (File.Exists(path)) await Task.Delay(1000, stopping.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { File.Delete(path); }
    }
}
