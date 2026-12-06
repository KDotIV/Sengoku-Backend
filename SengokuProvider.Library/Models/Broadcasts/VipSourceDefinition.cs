using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SengokuProvider.Library.Models.Broadcasts;

// PUT replaces a complete document. Missing false/zero-valued members must not silently alter it.
public sealed record VipWeeklyWindow(
    [property: JsonRequired] int DayOfWeek,
    [property: JsonRequired] string StartsAt,
    [property: JsonRequired] int DurationMinutes,
    int? GameId);
public sealed record VipSourceDefinition(
    [property: JsonRequired] string Key,
    [property: JsonRequired] string Name,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string ExternalId,
    [property: JsonRequired] string TimeZone,
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] VipWeeklyWindow[] Windows,
    [property: JsonRequired] int Version);

public static partial class VipSourceValidation
{
    [GeneratedRegex("^[a-z0-9-]{1,80}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
    [GeneratedRegex("^[a-z0-9_]{1,25}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TwitchPattern();
    [GeneratedRegex("^[A-Za-z0-9_-]{11}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex VideoPattern();
    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelPattern();

    public static bool ValidKey(string? key) => key is not null && KeyPattern().IsMatch(key);
    public static void Validate(VipSourceDefinition? source)
    {
        if (source is null || !ValidKey(source.Key) || source.Name is not { Length: >= 1 and <= 200 } ||
            source.ExternalId is null || source.Version < 0 || source.Windows is null || source.Windows.Length > 21)
            throw new ArgumentException("Provide a source key, name, provider identity, nonnegative version and at most 21 weekly windows.");
        var validIdentity = source.Kind switch
        {
            "twitch" => TwitchPattern().IsMatch(source.ExternalId),
            "youtube_video" => VideoPattern().IsMatch(source.ExternalId),
            "youtube_channel" => ChannelPattern().IsMatch(source.ExternalId),
            _ => false
        };
        if (!validIdentity) throw new ArgumentException("Use a canonical Twitch login or YouTube channel/video ID, not a URL.");
        if (source.TimeZone is null || (source.TimeZone != "UTC" && !TimeZoneInfo.TryConvertIanaIdToWindowsId(source.TimeZone, out _)))
            throw new ArgumentException("Use an IANA timezone such as America/New_York.");
        if (source.Windows.Any(window => window is null || window.DayOfWeek is < 0 or > 6 || window.DurationMinutes is < 1 or > 1440 ||
            window.GameId is <= 0 || !TimeOnly.TryParseExact(window.StartsAt, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            throw new ArgumentException("Weekly windows require Sunday=0 through Saturday=6, HH:mm, duration 1–1440 minutes and an optional positive game ID.");
    }
}
