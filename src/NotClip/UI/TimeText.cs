namespace NotClip.UI;

internal static class TimeText
{
    private const int JUST_NOW_SECONDS = 10;

    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var elapsed = now - when;
        return elapsed.TotalSeconds < JUST_NOW_SECONDS ? "just now" : $"{Short(elapsed)} ago";
    }

    public static string Short(TimeSpan span) => span switch
    {
        { TotalMinutes: < 1 } => $"{Math.Max(0, (int)span.TotalSeconds)}s",
        { TotalHours: < 1 } => $"{(int)span.TotalMinutes}m",
        { TotalDays: < 1 } => $"{(int)span.TotalHours}h",
        _ => $"{(int)span.TotalDays}d",
    };
}
