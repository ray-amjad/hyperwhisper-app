using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SpeechOutput;
using HyperWhisper.SharedCore;

// Quick Capture (macOS parity, Linux side of #3157): the shortcut records like the toggle, but the
// transcript is saved to a NEW text file instead of being pasted. The real LinuxInteractionRecordingSession
// drives a real TranscriptionWorkflow and the real shell view model; only the microphone, the
// transcriber, the clipboard and the overlay are stand-ins.
static class QuickCaptureSessionTests
{
    private const string Transcript = "hello from the status test";
    private static readonly DateTime Now = new(2026, 12, 7, 10, 4, 5, DateTimeKind.Local);

    public static Task SavesToANewFileWithoutPasting() => RunAsync(async context =>
    {
        var started = await context.Session.StartQuickCaptureAsync();
        Check(started.IsSuccess, $"the Quick Capture did not start: {started.Error?.Code}");
        Check(context.Session.IsQuickCapture, "a Quick Capture start did not route to a file");
        var stopped = await context.Session.StopAsync();
        Check(stopped.Result.IsSuccess, $"the Quick Capture stop failed: {stopped.Result.Error?.Code} {stopped.Result.Error?.Message}");
        Check(!stopped.RestoreClipboard, "a Quick Capture asked for a clipboard restore it never needed");
        Check(context.WorkflowInjection.InjectedText is null && context.WorkflowInjection.CopiedText is null,
            "the workflow pasted or copied a Quick Capture transcript");
        Check(context.Clipboard.CopiedText is null, "a saved Quick Capture was also copied");
        var file = Path.Combine(context.Folder, "HyperWhisper 2026-12-07 10-04-05.txt");
        Check(File.Exists(file), "no 'HyperWhisper 2026-12-07 10-04-05.txt' in the Quick Capture folder");
        Check(File.ReadAllText(file) == Transcript, $"the file holds '{File.ReadAllText(file)}'");
        Check(context.Overlay.Completion == LinuxRecordingOverlayCompletion.SavedToFile,
            $"the overlay showed {context.Overlay.Completion?.ToString() ?? "nothing"}, not Saved to file");
        Check(context.Shell.Status.Message == LinuxInteractionRecordingSession.QuickCaptureSavedStatus,
            $"the status bar read '{context.Shell.Status.Message}'");
        Check(!context.Session.IsQuickCapture, "the Quick Capture routing outlived its recording");

        // The next ordinary recording pastes again and writes no file.
        Check((await context.Session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the ordinary start failed");
        Check(!context.Session.IsQuickCapture, "an ordinary start inherited the Quick Capture routing");
        var ordinary = await context.Session.StopAsync();
        Check(ordinary.Result.IsSuccess, "the ordinary stop failed");
        Check(context.WorkflowInjection.InjectedText is not null, "the ordinary recording after a Quick Capture was not pasted");
        Check(Directory.GetFiles(context.Folder).Length == 1, "the ordinary recording wrote a Quick Capture file");
    });

    // macOS: Quick Capture pressed during an ordinary recording stops it and saves it to Notes.
    public static Task OrdinaryRecordingRoutedIntoAFile() => RunAsync(async context =>
    {
        Check((await context.Session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the ordinary start failed");
        context.Session.RouteToQuickCapture();
        Check(context.Session.IsQuickCapture, "RouteToQuickCapture did not route the open recording");
        var stopped = await context.Session.StopAsync();
        Check(stopped.Result.IsSuccess, "the routed stop failed");
        Check(context.WorkflowInjection.InjectedText is null, "the routed recording was pasted");
        Check(Directory.GetFiles(context.Folder).Length == 1, "the routed recording wrote no file");
        Check(context.Overlay.Completion == LinuxRecordingOverlayCompletion.SavedToFile, "the overlay did not show Saved to file");

        // Nothing open: routing is a no-op, and the next start is ordinary.
        context.Session.RouteToQuickCapture();
        Check(!context.Session.IsQuickCapture, "routing with no open recording was remembered");
    });

    // A failed save must not lose the text: it goes to the clipboard, the restore is skipped so the
    // copy is kept, the overlay says Copied, and the toast reads errors.quickCaptureSaveFailed.
    public static Task FailedSaveCopiesTheTextAndKeepsIt() => RunAsync(async context =>
    {
        var blocker = Path.Combine(context.Root, "not-a-folder");
        File.WriteAllText(blocker, "x");
        context.Shell.Settings.QuickCaptureFolder = blocker;
        Check((await context.Session.StartQuickCaptureAsync()).IsSuccess, "the Quick Capture did not start");
        var stopped = await context.Session.StopAsync();
        Check(stopped.Result.IsFailure && stopped.Result.Error!.Code == LinuxInteractionRecordingSession.QuickCaptureSaveFailedCode,
            $"a failed save returned {stopped.Result.Error?.Code ?? "success"}");
        Check(stopped.Result.Error!.Message.StartsWith("Couldn't save the Quick Capture file", StringComparison.Ordinal),
            $"the toast would read '{stopped.Result.Error.Message}'");
        Check(!stopped.RestoreClipboard, "a failed save scheduled a restore that would take the copied text back");
        Check(context.Clipboard.CopiedText == Transcript, $"the clipboard got '{context.Clipboard.CopiedText}'");
        Check(context.WorkflowInjection.InjectedText is null, "a failed Quick Capture was pasted");
        Check(context.Overlay.Completion == LinuxRecordingOverlayCompletion.Copied,
            $"the overlay showed {context.Overlay.Completion?.ToString() ?? "nothing"}, not Copied");
    });

    // A transcript that processing leaves empty ("." with Remove trailing period) is no speech, as on
    // macOS: no file, no empty clipboard copy, and no "couldn't save" toast.
    public static Task EmptyAfterProcessingIsNoSpeech() => RunAsync(async context =>
    {
        context.Shell.Modes.Selected!.RemoveTrailingPeriod = true;
        Check((await context.Session.StartQuickCaptureAsync()).IsSuccess, "the Quick Capture did not start");
        var stopped = await context.Session.StopAsync();
        Check(stopped.Result.IsFailure && stopped.Result.Error!.Code == "workflow.no_speech",
            $"an empty capture returned {stopped.Result.Error?.Code ?? "success"}");
        Check(!stopped.RestoreClipboard, "an empty capture asked for a clipboard restore");
        Check(context.Clipboard.CopiedText is null, $"an empty capture copied '{context.Clipboard.CopiedText}'");
        Check(!Directory.Exists(context.Folder) || Directory.GetFiles(context.Folder).Length == 0, "an empty capture wrote a file");
        Check(context.Overlay.Error == LinuxRecordingOverlayError.NoSpeechDetected,
            $"the overlay showed {context.Overlay.Error?.ToString() ?? "no error"}, not No speech");
    }, transcript: ".");

    // Pinned mode: the capture records with it while it exists, and with the selected mode once deleted.
    public static Task PinnedModeIsUsedWhileItExists() => RunAsync(async context =>
    {
        var pinned = new Mode { Id = Guid.NewGuid(), Name = "Pinned capture mode", SortOrder = 99 };
        await new ModeRepository(context.Database).UpsertAsync(pinned);
        await context.Shell.Modes.RefreshAsync();
        Check(context.Shell.Modes.Selected is { } selected && selected.Id != pinned.Id, "the pinned mode became the selection");
        context.Shell.Settings.QuickCaptureModeId = pinned.Id.ToString("D");

        Check((await context.Session.StartQuickCaptureAsync()).IsSuccess, "the pinned Quick Capture did not start");
        Check(context.Overlay.LastMode == pinned.Name, $"the capture recorded with '{context.Overlay.LastMode}'");
        Check((await context.Session.StopAsync()).Result.IsSuccess, "the pinned stop failed");

        // An ordinary start never uses the pin.
        Check((await context.Session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the ordinary start failed");
        Check(context.Overlay.LastMode == context.Shell.Modes.Selected!.Name, $"an ordinary start used '{context.Overlay.LastMode}'");
        await context.Session.CancelAsync();

        context.Shell.Settings.QuickCaptureModeId = Guid.NewGuid().ToString("D");
        Check((await context.Session.StartQuickCaptureAsync()).IsSuccess, "the Quick Capture with a deleted pin did not start");
        Check(context.Overlay.LastMode == context.Shell.Modes.Selected!.Name,
            $"a deleted pin recorded with '{context.Overlay.LastMode}', not the selected mode");
        await context.Session.CancelAsync();
    });

    // The text is macOS's Notes snapshot: Remove trailing period applies; autocapitalize and the
    // trailing paste space do not.
    public static Task FileTextIsTheNotesSnapshot()
    {
        var removing = new TranscriptionWorkflowRequest(SelectedMode: new Mode { RemoveTrailingPeriod = true });
        Check(LinuxInteractionRecordingSession.QuickCaptureText(" Hello there. ", removing) == "Hello there",
            "Remove trailing period was not applied to the file text");
        var keeping = new TranscriptionWorkflowRequest(SelectedMode: new Mode { RemoveTrailingPeriod = false });
        Check(LinuxInteractionRecordingSession.QuickCaptureText("Hello there.", keeping) == "Hello there.",
            "the file text lost its period with Remove trailing period off");
        var options = new TranscriptionWorkflowRequest(
            SelectedMode: new Mode { RemoveTrailingPeriod = false },
            OutputOptions: new SpeechOutputProcessingOptions(RemoveTrailingPeriod: true, AppendTrailingSpace: true, AutocapitalizeInsert: true),
            CursorContext: PortableCursorContext.MidSentence);
        Check(LinuxInteractionRecordingSession.QuickCaptureText("Hello there.", options) == "Hello there",
            "the file text did not follow the request's output options, or took the paste adjustments");
        return Task.CompletedTask;
    }

    private sealed record Context(
        string Root, string Folder, ApplicationDb Database, ApplicationShellViewModel Shell,
        LinuxInteractionRecordingSession Session, QuickCaptureTestOverlay Overlay,
        FakeTextInjection WorkflowInjection, FakeTextInjection Clipboard);

    private static async Task RunAsync(Func<Context, Task> body, string transcript = Transcript)
    {
        var root = Path.Combine(Path.GetTempPath(), $"hw-quick-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var saved = new Dictionary<string, string?>();
        foreach (var name in new[] { "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME" })
        {
            saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, Path.Combine(root, name));
        }
        try
        {
            var paths = new StaticPaths(root);
            var database = new ApplicationDb(paths);
            var history = new HistoryRepository(database, paths);
            var workflowInjection = new FakeTextInjection();
            var clipboard = new FakeTextInjection();
            using var recorder = new StatusTestRecorder(root);
            using var devices = new StatusTestDevices();
            using var workflow = new TranscriptionWorkflow(
                recorder, devices, new StatusTestTranscriber { Text = transcript }, history, textInjection: workflowInjection);
            var settings = new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json"));
            using var shell = new ApplicationShellViewModel(database, settings, workflow, paths: paths);
            await shell.InitializeAsync();
            shell.Settings.EnableSoundEffects = false;
            var folder = Path.Combine(root, "Documents", "HyperWhisper", "Quick Capture");
            shell.Settings.QuickCaptureFolder = folder;
            workflow.RefreshDevices();
            using var services = new LinuxDesktopServices();
            var overlay = new QuickCaptureTestOverlay();
            var session = new LinuxInteractionRecordingSession(
                shell, workflow, services,
                new LinuxContextCaptureCoordinator(new FakeContextProvider(), new FakeOcr()),
                new CapturingPostProcessor(), history, overlay,
                localNow: () => Now, quickCaptureClipboard: clipboard);
            await body(new Context(root, folder, database, shell, session, overlay, workflowInjection, clipboard));
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

sealed class QuickCaptureTestOverlay : ILinuxRecordingOverlayFeedback
{
    public LinuxRecordingOverlayCompletion? Completion { get; private set; }
    public string? LastMode { get; private set; }
    public void RecordingStarted(LinuxOverlayModeLabel mode) => LastMode = mode.Value;
    public void StreamingStarted(LinuxOverlayModeLabel mode) => LastMode = mode.Value;
    public void StreamingConnectionChanged(LinuxStreamingOverlayConnectionState state) { }
    public void AudioLevelChanged(float level) { }
    public void Transcribing() { }
    public void Completed(LinuxRecordingOverlayCompletion completion) => Completion = completion;
    public void CancelConfirmationRequested() { }
    public void CancelConfirmationDismissed() { }
    public void Cancelled() { }
    public LinuxRecordingOverlayError? Error { get; private set; }
    public void Failed(LinuxRecordingOverlayError error) => Error = error;
    public void ModeChanged(LinuxOverlayModeLabel mode) { }
    public void MicSilenceChanged(LinuxOverlayMicrophoneLabel? microphone) { }
    public void Dispose() { }
}
