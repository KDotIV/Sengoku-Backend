using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SengokuProvider.Library.Models.Broadcasts;

public sealed record OperatorWindow(Guid AiringId, Guid ProgramId, string Title, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
public sealed record OperatorGame(int GameId, int GuideVersion, long ScheduleRevision, string State,
    bool CanMarkDelayed, OperatorWindow[] Windows, OperatorWindow? Current = null, OperatorWindow? Next = null,
    DateTimeOffset? ScheduleObservedAt = null, DateTimeOffset? ScheduleUpdatedAt = null);
public sealed record OperatorReceipt(Guid RequestId, long Version, string Action, bool Halted,
    long RefreshVersion, DateTimeOffset ServerTime);
public sealed record ActiveNetwork(string Address, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(ActiveNetwork);
}
public sealed record ActiveNetworkSnapshot(DateTimeOffset ServerTime, ActiveNetwork[] Networks);

public sealed record OperatorStatus(long Version, bool Halted, long RefreshVersion, long CompletedRefresh,
    bool Draining, DateTimeOffset ServerTime, OperatorGame[] Games, bool ApiReady, bool WorkerFresh,
    bool Synchronized, long? AppliedVersion = null, DateTimeOffset? HeartbeatAt = null)
{
    // Older gateways returned a global value. Always use the actor-scoped receipt route for recovery.
    [JsonIgnore] public OperatorReceipt? Latest => null;
}

public sealed record OperatorCommand(Guid RequestId, long ExpectedVersion, string Action, string Reason, bool Confirm,
    int GameId, Guid AiringId, Guid ProgramId, long ExpectedScheduleRevision,
    DateTimeOffset OriginalStartsAt, DateTimeOffset OriginalEndsAt,
    DateTimeOffset? StartsAt = null, DateTimeOffset? EndsAt = null);

public sealed record ScheduleChange(int GameId, Guid AiringId, Guid ProgramId, long ExpectedScheduleRevision,
    DateTimeOffset OriginalStartsAt, DateTimeOffset OriginalEndsAt, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
public sealed record ScheduleProposal(long ExpectedVersion, ScheduleChange[] Changes);
public sealed record ScheduleCommit(long ExpectedVersion, ScheduleChange[] Changes, string PreviewToken,
    Guid RequestId, string Reason, bool Confirm);
public sealed record ScheduleSegment(string Kind, Guid? AiringId = null, Guid? ProgramId = null, string? Title = null);
public sealed record ScheduleImpact(int GameId, DateOnly ProgrammingDate, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    ScheduleSegment Before, ScheduleSegment After);
public sealed record SchedulePreview(DateTimeOffset ServerTime, DateTimeOffset ExpiresAt, string PreviewToken,
    long ExpectedVersion, ScheduleChange[] Changes, ScheduleImpact[] Impacts);

public static class OperatorContracts
{
    private const long MaxVersion = 9_007_199_254_740_991;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 8,
        Converters = { new UtcInstantConverter() }
    };

    // Do not let MVC's permissive number/case handling or a defaulted version change a decision.
    public static async ValueTask<T> ReadAsync<T>(Stream input, CancellationToken ct) where T : class =>
        await JsonSerializer.DeserializeAsync<T>(input, Json, ct) ?? throw new JsonException();

    internal static bool Valid(OperatorCommand command)
    {
        if (!Confirmed(command.RequestId, command.Reason, command.Confirm) ||
            command.ExpectedVersion is < 0 or >= MaxVersion ||
            !Target(command.GameId, command.AiringId, command.ProgramId, command.ExpectedScheduleRevision,
                command.OriginalStartsAt, command.OriginalEndsAt)) return false;

        return command.Action switch
        {
            "markDelayed" => command.StartsAt is null && command.EndsAt is null,
            "editSlot" => command.StartsAt is { } start && command.EndsAt is { } end &&
                Interval(start, end) && command.OriginalStartsAt <= start && end <= command.OriginalEndsAt &&
                (command.OriginalStartsAt < start || end < command.OriginalEndsAt),
            _ => false
        };
    }

    internal static bool Valid(ScheduleCommit commit) =>
        Confirmed(commit.RequestId, commit.Reason, commit.Confirm) && Token(commit.PreviewToken) &&
        Valid(new ScheduleProposal(commit.ExpectedVersion, commit.Changes));

    internal static bool Valid(ScheduleProposal proposal)
    {
        if (proposal.ExpectedVersion is < 0 or >= MaxVersion || proposal.Changes is not { Length: >= 1 and <= 32 })
            return false;
        var targets = new HashSet<(int, Guid)>();
        foreach (var change in proposal.Changes)
        {
            if (change is null || !Target(change.GameId, change.AiringId, change.ProgramId,
                    change.ExpectedScheduleRevision, change.OriginalStartsAt, change.OriginalEndsAt) ||
                !targets.Add((change.GameId, change.AiringId)) || !Interval(change.StartsAt, change.EndsAt) ||
                (change.StartsAt == change.OriginalStartsAt && change.EndsAt == change.OriginalEndsAt)) return false;
        }
        return true;
    }

    internal static bool Matches(ScheduleProposal proposal, SchedulePreview preview) =>
        preview.ExpectedVersion == proposal.ExpectedVersion && preview.Changes.SequenceEqual(proposal.Changes) &&
        preview.ServerTime != default && preview.ExpiresAt > preview.ServerTime && Token(preview.PreviewToken) &&
        preview.Impacts.Length > 0 && preview.Impacts.All(i => i is not null && i.GameId > 0 &&
            i.ProgrammingDate != default && i.StartsAt != default && i.StartsAt < i.EndsAt &&
            Segment(i.Before) && Segment(i.After)) &&
        proposal.Changes.All(c => preview.Impacts.Any(i => i.GameId == c.GameId));

    internal static bool Valid(OperatorStatus status) =>
        status.Version is >= 0 and <= MaxVersion && status.ServerTime != default &&
        status.RefreshVersion >= 0 && status.CompletedRefresh >= 0 && status.AppliedVersion is not < 0 &&
        status.Games.All(g => g is not null && g.GameId > 0 && g.ScheduleRevision >= 0 &&
            g.GuideVersion >= 0 && !string.IsNullOrWhiteSpace(g.State) && g.Windows.Length <= 64 &&
            g.Windows.All(Window) && (g.Current is null || Window(g.Current)) && (g.Next is null || Window(g.Next))) &&
        status.Games.Select(g => g.GameId).Distinct().Count() == status.Games.Length;

    internal static bool Valid(OperatorReceipt receipt) =>
        receipt.RequestId != Guid.Empty && receipt.Version is > 0 and <= MaxVersion && receipt.RefreshVersion >= 0 &&
        receipt.ServerTime != default && receipt.Action is "markDelayed" or "editSlot" or "adjustSchedule"
            or "refresh" or "halt" or "resume";

    internal static bool Valid(ActiveNetworkSnapshot snapshot)
    {
        if (snapshot.ServerTime == default || snapshot.Networks is not { Length: <= 2048 }) return false;
        string? previous = null;
        foreach (var network in snapshot.Networks)
        {
            // Validate the whole snapshot before dropping rows that expired in transit.
            // Strict ordinal order also rejects duplicates without a second address set.
            if (network is null || network.ExpiresAt <= snapshot.ServerTime ||
                network.ExpiresAt - snapshot.ServerTime > TimeSpan.FromMinutes(5) ||
                string.CompareOrdinal(previous, network.Address) >= 0 || !ValidAddress(network.Address))
                return false;
            previous = network.Address;
        }
        return true;
    }

    private static bool ValidAddress(string address)
    {
        if (address is not { Length: > 0 and <= 45 } || address.Contains('%') ||
            !IPAddress.TryParse(address, out var ip) || ip.ToString() != address ||
            ip.IsIPv4MappedToIPv6 || IPAddress.IsLoopback(ip)) return false;

        // Junes owns ingress classification. Refuse accidental internal addresses here too.
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return !ip.Equals(IPAddress.IPv6Any) && !ip.IsIPv6LinkLocal && !ip.IsIPv6UniqueLocal &&
                !ip.IsIPv6Multicast && !ip.IsIPv6SiteLocal;
        return ip.GetAddressBytes() is not ([0 or 10 or >= 224, ..] or [169, 254, ..] or
            [172, >= 16 and <= 31, ..] or [192, 168, ..] or [100, >= 64 and <= 127, ..]);
    }

    private static bool Window(OperatorWindow window) => window is not null && window.AiringId != Guid.Empty &&
        window.ProgramId != Guid.Empty && window.StartsAt != default && window.StartsAt < window.EndsAt;

    private static bool Segment(ScheduleSegment segment) =>
        segment.Kind is "plannedLive" or "replay" or "reserved" or "gap";

    private static bool Token(string value) => value is { Length: > 0 and <= 1024 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool Confirmed(Guid id, string reason, bool confirmed) => id != Guid.Empty && confirmed &&
        !string.IsNullOrWhiteSpace(reason) && reason.Length <= 300 && !reason.Any(char.IsControl);

    private static bool Target(int game, Guid airing, Guid program, long revision, DateTimeOffset start, DateTimeOffset end) =>
        game > 0 && airing != Guid.Empty && program != Guid.Empty && revision is > 0 and < MaxVersion && Interval(start, end);

    private static bool Interval(DateTimeOffset start, DateTimeOffset end) =>
        start != default && start < end && end - start <= TimeSpan.FromHours(24) &&
        start.Offset == TimeSpan.Zero && end.Offset == TimeSpan.Zero && start.Ticks % 10 == 0 && end.Ticks % 10 == 0;

    // Preserve PostgreSQL microseconds. A missing offset must never depend on the host time zone.
    private sealed class UtcInstantConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } raw ||
                !(raw.EndsWith('Z') || raw.EndsWith("+00:00", StringComparison.Ordinal)) ||
                !reader.TryGetDateTimeOffset(out var value) || value.Ticks % 10 != 0)
                throw new JsonException();
            var point = raw.IndexOf('.');
            if (point >= 0 && raw.Length - point - 1 - (raw.EndsWith('Z') ? 1 : 6) > 7) throw new JsonException();
            return value;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}
