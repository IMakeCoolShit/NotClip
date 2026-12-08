namespace NotClip.Core;

/// <summary>How long copied items are kept before they expire.</summary>
internal enum ClipboardRetention
{
    UntilExit = 0,
    ThirtySeconds = 1,
    OneMinute = 2,
    FiveMinutes = 3,
    ThirtyMinutes = 4,
    OneHour = 5,
    OneDay = 6,
}

internal static class ClipboardRetentionExtensions
{
    /// <summary>Null means items never expire while NotClip runs.</summary>
    public static TimeSpan? ToTimeSpan(this ClipboardRetention retention) => retention switch
    {
        ClipboardRetention.ThirtySeconds => TimeSpan.FromSeconds(30),
        ClipboardRetention.OneMinute => TimeSpan.FromMinutes(1),
        ClipboardRetention.FiveMinutes => TimeSpan.FromMinutes(5),
        ClipboardRetention.ThirtyMinutes => TimeSpan.FromMinutes(30),
        ClipboardRetention.OneHour => TimeSpan.FromHours(1),
        ClipboardRetention.OneDay => TimeSpan.FromDays(1),
        _ => null,
    };

    public static string ToLabel(this ClipboardRetention retention) => retention switch
    {
        ClipboardRetention.ThirtySeconds => "30 seconds",
        ClipboardRetention.OneMinute => "1 minute",
        ClipboardRetention.FiveMinutes => "5 minutes",
        ClipboardRetention.ThirtyMinutes => "30 minutes",
        ClipboardRetention.OneHour => "1 hour",
        ClipboardRetention.OneDay => "1 day",
        _ => "Until NotClip closes",
    };
}
