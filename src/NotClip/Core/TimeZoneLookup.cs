using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NotClip.Core;

/// <summary>Finds time zones for the Time zones folder type, and names them the way people know them (by city).</summary>
internal static partial class TimeZoneLookup
{
    private const string FIXED_OFFSET_PREFIX = "Etc/";
    private const int MIN_FIXED_OFFSET_HOURS = -12; // Etc/GMT+12
    private const int MAX_FIXED_OFFSET_HOURS = 14; // Etc/GMT-14
    private const int HALF_YEAR_MONTHS = 6;
    private const int MAX_NAME_LENGTH = 80;
    private static readonly char[] _placeSeparators = [',', '(', ')'];

    public static IReadOnlyList<TimeZoneInfo> All => TimeZoneInfo.GetSystemTimeZones();

    /// <summary>A zone saved in a folder: its id, exactly.</summary>
    public static bool TryFindStored(string? id, [NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        zone = null;
        var trimmed = id?.Trim();
        return !string.IsNullOrEmpty(trimmed) && trimmed.Length <= MAX_NAME_LENGTH && TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out zone);
    }

    /// <summary>
    /// Something pasted into a Time zones folder: a zone id (Asia/Tokyo), a city (Tokyo, New York) or a zone name
    /// (Eastern Standard Time).
    /// </summary>
    public static bool TryFind(string? text, [NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        // "GMT+8" / "UTC-5:30" mean what people write, east of Greenwich being plus. (The zone ids spelled that way,
        // Etc/GMT+8, mean the opposite, so they must not be looked up by name.)
        if (TryFindOffset(text, out zone))
        {
            return true;
        }

        if (TryFindStored(text, out zone))
        {
            return true;
        }

        var name = text?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MAX_NAME_LENGTH || name.Contains('\n'))
        {
            return false;
        }

        zone = All.FirstOrDefault(candidate =>
            string.Equals(City(candidate), name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.StandardName, name, StringComparison.OrdinalIgnoreCase)
            || Places(candidate).Any(place => string.Equals(place, name, StringComparison.OrdinalIgnoreCase)));
        return zone is not null;
    }

    /// <summary>The id to save: the IANA one (Asia/Tokyo) where there is one, so the folder works on Windows and Linux.</summary>
    public static string StorageId(TimeZoneInfo zone) =>
        !zone.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;

    /// <summary>"New York" for America/New_York; the places in the display name when there's no city in the id.</summary>
    public static string City(TimeZoneInfo zone)
    {
        var id = StorageId(zone);
        if (id.StartsWith(FIXED_OFFSET_PREFIX, StringComparison.Ordinal))
        {
            return OffsetName(zone.BaseUtcOffset); // Etc/GMT+8 is UTC−8: never show it as "GMT+8".
        }

        var slash = id.LastIndexOf('/');
        if (slash >= 0)
        {
            return id[(slash + 1)..].Replace('_', ' ');
        }

        var close = zone.DisplayName.IndexOf(')');
        return close >= 0 && close + 1 < zone.DisplayName.Length ? zone.DisplayName[(close + 1)..].Trim() : zone.DisplayName;
    }

    /// <summary>What the zone list shows and searches: city first, then the system's description.</summary>
    public static string Label(TimeZoneInfo zone) => $"{City(zone)} · {zone.DisplayName}";

    /// <summary>"UTC", "UTC+8", "UTC−5:30".</summary>
    private static string OffsetName(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
        {
            return "UTC";
        }

        var sign = offset < TimeSpan.Zero ? "−" : "+";
        var size = offset.Duration();
        return size.Minutes == 0
            ? $"UTC{sign}{size.Hours.ToString(CultureInfo.InvariantCulture)}"
            : $"UTC{sign}{size.Hours.ToString(CultureInfo.InvariantCulture)}:{size.Minutes.ToString("00", CultureInfo.InvariantCulture)}";
    }

    /// <summary>A fixed offset typed as GMT+8, UTC-5, UTC+05:30 or UTC: a zone always that far from UTC.</summary>
    private static bool TryFindOffset(string? text, [NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        zone = null;
        var match = OffsetPattern().Match(text?.Trim() ?? string.Empty);
        if (!match.Success)
        {
            return false;
        }

        var offset = TimeSpan.Zero;
        if (match.Groups["hours"].Success)
        {
            var hours = int.Parse(match.Groups["hours"].Value, CultureInfo.InvariantCulture);
            var minutes = match.Groups["minutes"].Success ? int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture) : 0;
            offset = new TimeSpan(hours, minutes, 0);
            if (match.Groups["sign"].Value is "-" or "−")
            {
                offset = -offset;
            }
        }

        // The fixed-offset zone itself where there is one. Asked for by id: Linux leaves Etc/ zones out of the list.
        zone = FixedOffsetZone(offset);
        if (zone is not null)
        {
            return true;
        }

        // Else prefer a zone with no daylight saving (a fixed offset is what was asked for). Linux says a zone has
        // daylight saving if it ever did, so then settle for one at that offset all year now.
        var now = DateTime.UtcNow;
        var candidates = All.Where(candidate => candidate.BaseUtcOffset == offset).ToList();
        zone = candidates.Find(candidate => !candidate.SupportsDaylightSavingTime)
            ?? candidates.Find(candidate => candidate.GetUtcOffset(now) == offset && candidate.GetUtcOffset(now.AddMonths(HALF_YEAR_MONTHS)) == offset);
        return zone is not null;
    }

    /// <summary>Etc/GMT-8 for UTC+8 (the Etc names have the sign the other way round); null for a part-hour offset.</summary>
    private static TimeZoneInfo? FixedOffsetZone(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
        {
            return TimeZoneInfo.Utc;
        }

        if (offset.Minutes != 0 || offset.TotalHours is < MIN_FIXED_OFFSET_HOURS or > MAX_FIXED_OFFSET_HOURS)
        {
            return null;
        }

        var id = $"{FIXED_OFFSET_PREFIX}GMT{(offset < TimeSpan.Zero ? '+' : '-')}{Math.Abs(offset.Hours)}";
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;
    }

    [GeneratedRegex(@"^(?:GMT|UTC)(?:\s*(?<sign>[+\-−])\s*(?<hours>\d{1,2})(?::?(?<minutes>[0-5]\d))?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetPattern();

    /// <summary>The place names in a display name like "(UTC+09:00) Osaka, Sapporo, Tokyo".</summary>
    private static IEnumerable<string> Places(TimeZoneInfo zone) =>
        zone.DisplayName.Split(_placeSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
