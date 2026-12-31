using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Persistence;

/// <summary>How a dictation ends without a result: a cancel of its transcription, and a tap.</summary>
static class RecordingEndTests
{
    public static Task CancelDuringTranscription()
    {
        var transcribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = new StatusTestOverlay();
        return RecordingStatusAfterStopTests.RunWithApiAsync(async (shell, session, interaction, _, injection, database) =>
        {
            PlatformErrorSeen? failure = null;
            interaction.OperationFailed += (_, error) => failure = new(error.Code);
            Check(!session.CancelProcessing(), "a cancel found something to end before any recording");
            await interaction.StartRecordingAsync();
            Check(!session.CancelProcessing(), "a cancel of the transcription ended a live recording");
            var stop = interaction.StopRecordingAsync();
            await transcribing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await interaction.CancelRecordingAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            Check(failure is null && overlay.RecordingCancelled && !overlay.ShowedError && !overlay.Completed,
                $"the cancelled transcription reported a result or a failure: {failure?.Code}");
            Check(injection.InjectedText is null && !(await new HistoryRepository(database).ListAsync()).Any(),
                "the cancelled transcription was pasted or saved");
            Check(shell.Status.Message == "Recording cancelled", $"the status bar read '{shell.Status.Message}'");
            Check(!session.CancelProcessing() && !session.IsRecordingOrFinishing, "the session did not end");
        }, transcribing: transcribing, overlay: overlay);
    }

    private sealed record PlatformErrorSeen(string Code);

    public static async Task TapIsDropped()
    {
        StatusTestRecorder.RecordedLength = TimeSpan.FromSeconds(0.4);
        try
        {
            var overlay = new StatusTestOverlay();
            await RecordingStatusAfterStopTests.RunWithApiAsync(async (shell, session, interaction, api, injection, database) =>
            {
                var history = new HistoryRepository(database);
                var failures = 0;
                interaction.OperationFailed += (_, _) => failures++;
                await interaction.StartRecordingAsync();
                await interaction.StopRecordingAsync();
                Check(overlay is { WasDismissed: true, RecordingCancelled: false, ShowedError: false, Completed: false },
                    "a tap showed something");
                Check(failures == 0 && injection.InjectedText is null && !(await history.ListAsync()).Any(), "a tap left a result");
                Check(shell.Status.Message == "Ready" && !session.HasPreparedAudio, $"after a tap the status bar read '{shell.Status.Message}'");
                Check(StatusTestRecorder.LastPath is { } path && !File.Exists(path), "a tap left its file");

                // A program that asked for a transcript gets one, or an answer why not.
                await interaction.StartRecordingAsync();
                await api.ToggleRecordingAsync(default);
                Check((await history.ListAsync()).Count() == 1, "a short Local API recording was dropped");

                // One second passed and the microphone gave less: that is worth a look, not a tap.
                await interaction.StartRecordingAsync();
                await Task.Delay(1100);
                await interaction.StopRecordingAsync();
                Check((await history.ListAsync()).Count() == 2, "a recording longer than a second was dropped");
            }, overlay: overlay);
        }
        finally { StatusTestRecorder.RecordedLength = TimeSpan.FromSeconds(1); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
