namespace HyperWhisper.Services.AppShell;

/// <summary>A time left as a clock shows it, so it needs no words: "4:07", or "1:00:00".</summary>
public static class Countdown
{
    /// <summary>Null once the time has come, less than a second included, as on macOS.</summary>
    public static string? Text(TimeSpan left) =>
        left < TimeSpan.FromSeconds(1) ? null
        : left >= TimeSpan.FromHours(1) ? $"{(int)left.TotalHours}:{left.Minutes:00}:{left.Seconds:00}"
        : $"{left.Minutes}:{left.Seconds:00}";
}
