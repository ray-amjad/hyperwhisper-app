using HyperWhisper.Linux.Platform.Desktop;

namespace HyperWhisper.Linux;

/// <summary>The screen text of one recording, read while the user speaks.</summary>
internal sealed class LinuxScreenTextRead
{
    /// <summary>How long the clean-up waits for a read that is not done, which is only so for a short dictation.</summary>
    internal static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task<LinuxScreenTextOutcome> _read;

    private LinuxScreenTextRead(LinuxContextCaptureCoordinator capture, IReadOnlyList<string?> languages) =>
        _read = Task.Run(() => capture.ReadScreenTextAsync(languages, _cancellation.Token));

    public static LinuxScreenTextRead Start(LinuxContextCaptureCoordinator capture, string? modeLanguage, string? settingsLanguage)
    {
        var speech = Known(modeLanguage) ?? Known(settingsLanguage);
        // With automatic speech language the best guess is the language the user reads the desktop in.
        return new(capture, [speech ?? System.Globalization.CultureInfo.CurrentUICulture.Name]);

        static string? Known(string? code) =>
            string.IsNullOrWhiteSpace(code) || code.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : code;
    }

    /// <summary>The text, or null when it is not ready in time. Then the dictation goes on without it.</summary>
    public async Task<LinuxScreenTextOutcome?> FinishAsync(CancellationToken cancellationToken)
    {
        try { return await _read.WaitAsync(WaitLimit, cancellationToken); }
        catch (TimeoutException)
        {
            Cancel();
            return null;
        }
    }

    public void Cancel() => _cancellation.Cancel();
}
