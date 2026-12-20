using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sengoku.Observability;
using SengokuProvider.Library.Models.Broadcasts;

namespace SengokuProvider.Library.Services.Broadcasts;

public sealed class JunesOperationsOptions
{
    public bool Enabled { get; set; }
    public bool LiveNetworksEnabled { get; set; }
    public string? OperatorAliasKey { get; set; }

    internal bool IsValid(JunesVipOptions gateway) => !Enabled ||
        (gateway.IsValid() && !string.IsNullOrEmpty(gateway.GatewayKey) &&
         OperatorAliasKey is { Length: 64 } && OperatorAliasKey.All(char.IsAsciiHexDigit) &&
         !OperatorAliasKey.Equals(gateway.GatewayKey, StringComparison.OrdinalIgnoreCase));
}

public sealed class JunesOperationsException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class JunesOperationsService(IHttpClientFactory clients, IOptions<JunesVipOptions> gateway,
    IOptions<JunesOperationsOptions> operations, ILogger<JunesOperationsService> logger, OperationLogger audit)
{
    private const int ResponseLimit = 1024 * 1024;
    private const int NetworkResponseLimit = 256 * 1024;
    private const string NetworksRoute = "active-networks";
    private const string Root = "internal/v1/operations/";
    private static readonly EventId Reviewed = new(8402, "JunesOperatorDecision");

    public async Task<OperatorStatus> StatusAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var actor = Resolve(user);
        var status = await SendAsync<OperatorStatus>(actor, "status", null, ct);
        return OperatorContracts.Valid(status) ? status : throw InvalidResponse();
    }

    public async Task<ActiveNetworkSnapshot> ActiveNetworksAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var actor = Resolve(user);
        if (!operations.Value.LiveNetworksEnabled)
            throw new JunesOperationsException(503, "Live network access is disabled.");

        var started = Stopwatch.GetTimestamp();
        var snapshot = await SendAsync<ActiveNetworkSnapshot>(actor, NetworksRoute, null, ct);
        var age = DateTimeOffset.UtcNow - snapshot.ServerTime;
        if (age > TimeSpan.FromSeconds(10) || age < TimeSpan.FromSeconds(-2) || !OperatorContracts.Valid(snapshot))
            throw new JunesOperationsException(502, "Invalid live network response.");

        // A slow hop or a small clock difference must never extend the source's expiry.
        var elapsed = Stopwatch.GetElapsedTime(started);
        var cutoff = age > elapsed ? age : elapsed;
        return snapshot with { Networks = snapshot.Networks.Where(n => n.ExpiresAt - snapshot.ServerTime > cutoff).ToArray() };
    }

    public async Task<OperatorReceipt> ReceiptAsync(ClaimsPrincipal user, string? requestId, CancellationToken ct)
    {
        var actor = Resolve(user);
        if (requestId is not { Length: 36 } || !Guid.TryParseExact(requestId, "D", out var id) || id == Guid.Empty)
            throw InvalidInput();
        var receipt = await SendAsync<OperatorReceipt>(actor, $"receipts/{id:D}", null, ct);
        return OperatorContracts.Valid(receipt) && receipt.RequestId == id ? receipt : throw InvalidResponse();
    }

    public Task<OperatorReceipt> CommandAsync(ClaimsPrincipal user, OperatorCommand command, CancellationToken ct)
    {
        var actor = Resolve(user);
        if (!OperatorContracts.Valid(command)) throw InvalidInput();
        return DecideAsync(actor, "commands", command, command.RequestId, command.Action, command.ExpectedVersion, ct);
    }

    public async Task<SchedulePreview> PreviewAsync(ClaimsPrincipal user, ScheduleProposal proposal, CancellationToken ct)
    {
        var actor = Resolve(user);
        if (!OperatorContracts.Valid(proposal)) throw InvalidInput();
        var preview = await SendAsync<SchedulePreview>(actor, "adjustments/preview", proposal, ct);
        return OperatorContracts.Matches(proposal, preview) ? preview : throw InvalidResponse();
    }

    public Task<OperatorReceipt> CommitAsync(ClaimsPrincipal user, ScheduleCommit commit, CancellationToken ct)
    {
        var actor = Resolve(user);
        if (!OperatorContracts.Valid(commit)) throw InvalidInput();
        return DecideAsync(actor, "adjustments/commit", commit, commit.RequestId, "adjustSchedule", commit.ExpectedVersion, ct);
    }

    private OperatorIdentity Resolve(ClaimsPrincipal user)
    {
        var account = VipAdministrator.Require(user);
        var options = operations.Value;
        if (!options.Enabled || !options.IsValid(gateway.Value))
            throw new JunesOperationsException(503, "TV operator controls are disabled.");
        var input = Encoding.ASCII.GetBytes("junes:operator:v1:" + account.ToString(CultureInfo.InvariantCulture));
        var digest = HMACSHA256.HashData(Convert.FromHexString(options.OperatorAliasKey!), input);
        return new OperatorIdentity(account, "op_" + Convert.ToHexStringLower(digest));
    }

    private async Task<OperatorReceipt> DecideAsync(OperatorIdentity actor, string route, object request,
        Guid id, string action, long expectedVersion, CancellationToken ct)
    {
        // A repeated request ID can return a prior receipt. Correlate acknowledgements by ID,
        // never count them as distinct schedule changes. Junes persists the reason and decision.
        var outcome = "unknown";
        try
        {
            var receipt = await SendAsync<OperatorReceipt>(actor, route, request, ct);
            if (!OperatorContracts.Valid(receipt) || receipt.RequestId != id || receipt.Action != action ||
                receipt.Version != expectedVersion + 1) throw InvalidResponse();
            outcome = "acknowledged";
            return receipt;
        }
        catch (JunesOperationsException error) when (error.Status is 400 or 409)
        {
            outcome = "rejected";
            throw;
        }
        finally
        {
            // Correlate with Junes by request ID even when the acknowledgement never returned.
            using var recorded = audit.Begin("JunesOperatorDecision", OperationFields.Of(
                ("EventCode", Reviewed.Id), ("AdministratorUserId", actor.Account), ("RequestId", id.ToString("D")),
                ("Category", action), ("Outcome", outcome)), forceNew: true);
            recorded.Complete();
            logger.LogInformation(Reviewed,
                "TV operator {AdministratorUserId} {Action} RequestId={RequestId} ExpectedVersion={Version} Outcome={Outcome}",
                actor.Account, action, id, expectedVersion, outcome);
        }
    }

    private async Task<T> SendAsync<T>(OperatorIdentity actor, string route, object? body, CancellationToken ct)
        where T : class
    {
        var config = gateway.Value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = clients.CreateClient("JunesOperations");
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(new Uri(config.BaseUrl!), Root + route));
        bool networks = route == NetworksRoute;
        int limit = networks ? NetworkResponseLimit : ResponseLimit;
        if (networks) request.Headers.CacheControl = new() { NoStore = true, NoCache = true };
        request.Headers.Add("X-Junes-Admin-Key", config.GatewayKey);
        request.Headers.Add("X-Junes-Operator-Id", actor.Alias);
        if (body != null) request.Content = JsonContent.Create(body, body.GetType(), options: OperatorContracts.Json);

        try
        {
            // One call, including for a lost acknowledgement. Recovery is always an explicit read.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (networks && response.StatusCode != HttpStatusCode.OK)
                throw new JunesOperationsException(503, "Live network data is unavailable.");
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    break;
                case HttpStatusCode.BadRequest:
                    throw InvalidInput();
                case HttpStatusCode.NotFound when route.StartsWith("receipts/", StringComparison.Ordinal):
                    throw new JunesOperationsException(404, "No receipt is available for this operator and request.");
                case HttpStatusCode.Conflict:
                    throw new JunesOperationsException(409, "Check the receipt and reload status before reviewing a new decision.");
                default:
                    logger.LogWarning("TV controls received upstream HTTP {Status}", (int)response.StatusCode);
                    throw Unavailable();
            }
            if ((networks && response.Headers.CacheControl?.NoStore != true) ||
                response.Content.Headers.ContentLength > limit ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw InvalidResponse();
            await response.Content.LoadIntoBufferAsync(limit, deadline.Token);
            using var json = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await OperatorContracts.ReadAsync<T>(json, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new JunesOperationsException(504, "TV controls timed out. Reconcile any change by its request ID.");
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw InvalidResponse();
        }
        catch (Exception e) when (e is HttpRequestException or IOException) { throw Unavailable(); }
        catch (JsonException) { throw InvalidResponse(); }
    }

    private static JunesOperationsException InvalidInput() => new(400, "Invalid TV operator request.");
    private static JunesOperationsException Unavailable() => new(503, "TV controls are unavailable. Reconcile any change by its request ID.");
    private static JunesOperationsException InvalidResponse() => new(502, "Invalid TV response. Reconcile any change by its request ID.");
    private readonly record struct OperatorIdentity(int Account, string Alias);
}
