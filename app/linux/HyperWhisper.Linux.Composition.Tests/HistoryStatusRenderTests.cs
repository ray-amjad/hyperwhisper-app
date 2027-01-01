using Avalonia.Controls;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.Persistence;

// Issues #3064 and #2040, on the real History page. A failed action showed nothing at all, and a
// failed row that never had audio said "Audio file not available" instead of why it failed.
static class HistoryStatusRenderTests
{
    public const string ProbeArgument = "--probe-history-status";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #3064 and #2040 History status probe", "en", "1440x900");

    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        const string notFound = "The transcript no longer exists.";
        const string reason = "The provider did not answer.";
        const string noAudio = "Audio file not available";
        const string loadFailed = "Audio file could not be loaded";
        var writer = new HistoryRepository(new ApplicationDb(probe.Services.Paths), probe.Services.Paths);
        var now = DateTime.UtcNow;
        var gone = new Transcript { Text = "deleted elsewhere", Status = TranscriptStatus.Completed, Date = now };
        var kept = new Transcript { Text = "kept", Status = TranscriptStatus.Completed, Date = now.AddMinutes(-1) };
        // A failed live stream saved no text and no audio; a failed batch repeats the reason in its text.
        var stream = new Transcript { Text = "", FailedReason = reason, Status = TranscriptStatus.Failed, Date = now.AddMinutes(-2) };
        var batch = new Transcript { Text = $"Transcription failed: {reason}", FailedReason = reason, Status = TranscriptStatus.Failed, Date = now.AddMinutes(-3) };
        var missing = new Transcript { Text = "its file is gone", FailedReason = reason, Status = TranscriptStatus.Failed, Date = now.AddMinutes(-4),
            AudioFilePath = Path.Combine(probe.Services.Paths.RecordingsDirectory, "missing.wav") };
        foreach (var row in new[] { gone, kept, stream, batch, missing }) await writer.AddAsync(row);

        probe.Shell.Navigate("history");
        await probe.Shell.History.RefreshAsync();
        await MainWindowProbeContext.Settle();
        probe.Expect("on opening the page: error shown", Shows(notFound), false);

        // Another writer removes the row, then the user deletes it here.
        await writer.DeleteAsync(gone.Id);
        await probe.Shell.History.DeleteAsync(probe.Shell.History.Items.Single(item => item.Id == gone.Id));
        await MainWindowProbeContext.Settle();
        probe.Expect("after deleting a row that is gone: error shown", Shows(notFound), true);

        await Select(kept);
        probe.Expect("another row selected: old error shown", Shows(notFound), false);
        probe.Expect("a completed row without audio: audio line", Shows(noAudio), true);

        await Select(stream);
        probe.Expect("failed, never had audio: times the reason is shown", Count(reason), 1);
        probe.Expect("failed, never had audio: audio line", Shows(noAudio), false);
        probe.Expect("failed, never had audio: player", PlayerShown(), false);
        await Select(batch);
        probe.Expect("failed batch without audio: times the reason is shown", Count(reason), 1);
        probe.Expect("failed batch without audio: audio line", Shows(noAudio), false);

        await Select(missing);
        probe.Expect("audio file is gone: unavailable line", Shows(noAudio), true);
        probe.Expect("audio file is gone: page error", probe.Window.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Name == "HistoryStatusError" && text.IsEffectivelyVisible), false);
        await probe.Shell.History.RetryAsync();
        await MainWindowProbeContext.Settle();
        probe.Expect("audio file is gone, Retry: page error", probe.Named<TextBlock>("HistoryStatusError").Text, noAudio);

        probe.Expect("audio file is gone, Retry: conflicting load error", Shows(loadFailed), false);

        async Task Select(Transcript row)
        {
            probe.Shell.History.UpdateSelection([probe.Shell.History.Items.Single(item => item.Id == row.Id)]);
            await MainWindowProbeContext.Settle();
        }

        // The list shows every row's text too, so only the detail pane and the error line count.
        int Count(string text) => probe.Window.GetVisualDescendants().Count(control => control.IsEffectivelyVisible
            && !control.GetVisualAncestors().Any(parent => parent is ListBox { Name: "HistoryList" })
            && (control is TextBlock block && !block.GetVisualAncestors().Any(parent => parent is TextBox) && block.Text?.Contains(text, StringComparison.Ordinal) == true
                || control is TextBox box && box.Text?.Contains(text, StringComparison.Ordinal) == true));
        bool Shows(string text) => Count(text) > 0;
        bool PlayerShown() => probe.Named<Button>("HistoryPlayButton").IsEffectivelyVisible;
    });
}
