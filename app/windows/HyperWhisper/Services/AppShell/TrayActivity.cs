namespace HyperWhisper.Services.AppShell;

/// <summary>What the tray icon says the app is doing.</summary>
public enum TrayActivity
{
    Idle,
    Recording,
    Processing,
}

/// <summary>
/// The tray icon's state, as macOS's MenuBarIconView: red while recording, the normal
/// icon otherwise, and a name for each state that the tooltip and a screen reader read.
/// </summary>
public static class TrayActivityRules
{
    // macOS systemRed.
    private const int RedR = 0xFF, RedG = 0x3B, RedB = 0x30;

    // app.ico is a dark tile with a grey rocket. At or below the first level a pixel is
    // tile, at or above the second it is rocket; between them it is an edge.
    private const int TileLevel = 24;
    private const int RocketLevel = 80;

    public static TrayActivity Current(bool isRecording, bool isTranscribing) =>
        isRecording ? TrayActivity.Recording
        : isTranscribing ? TrayActivity.Processing
        : TrayActivity.Idle;

    /// <summary>The state's localization key, or null when the app name alone says it.</summary>
    public static string? TextKey(TrayActivity activity) => activity switch
    {
        TrayActivity.Recording => "menu.bar.state.recording",
        TrayActivity.Processing => "menu.bar.state.processing",
        _ => null,
    };

    /// <summary>
    /// The app icon's pixels for recording: a red tile with a white rocket. Takes and returns
    /// 32-bit ARGB and keeps every pixel's transparency, so the icon keeps its shape.
    /// </summary>
    public static int[] RecordingPixels(ReadOnlySpan<int> argb)
    {
        var red = new int[argb.Length];
        for (var i = 0; i < argb.Length; i++)
        {
            var pixel = argb[i];
            var level = Math.Max((pixel >> 16) & 0xFF, Math.Max((pixel >> 8) & 0xFF, pixel & 0xFF));
            var white = Math.Clamp(level - TileLevel, 0, RocketLevel - TileLevel);
            red[i] = (pixel & unchecked((int)0xFF000000))
                | (Blend(RedR, white) << 16)
                | (Blend(RedG, white) << 8)
                | Blend(RedB, white);
        }

        return red;
    }

    private static int Blend(int channel, int white) =>
        channel + (255 - channel) * white / (RocketLevel - TileLevel);
}
