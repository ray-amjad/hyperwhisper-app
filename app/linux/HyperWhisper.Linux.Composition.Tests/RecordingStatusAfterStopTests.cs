using System.Reflection;
using System.Text;
using HyperWhisper.Diagnostics;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.LocalApi;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

// Issue #958: a finished in-app dictation left the status bar reading "Recording… - Press Ctrl+Alt to
// record" until a page change. The real LinuxInteractionRecordingSession drives a real
// TranscriptionWorkflow and the real shell view model here; only the microphone, the transcriber and
// the injection target are stand-ins. Every stop path (button, hotkey, push-to-talk, tray, onboarding)
// reaches this StopAsync through LinuxInteractionCoordinator.StopCoreAsync.
static class RecordingStatusAfterStopTests
{
    public static Task ApiStopsDictation() => RunWithApiAsync(async (shell, _, interaction, api, injection, database) =>
    {
        var second = new HyperWhisper.Data.Entities.Mode { Name = "Second", Language = "fr" };
        await new ModeRepository(database).UpsertAsync(second);
        shell.Settings.PasteResultText = true;
        await interaction.StartRecordingAsync();
        shell.Modes.Selected = second;
        var stopped = await api.ToggleRecordingAsync(default);
        var saved = (await new HistoryRepository(database).ListAsync()).Single();
        Check(!stopped.IsRecording && saved.ModeId == second.Id, "the API stop used the mode the recording began with");
        Check(!string.IsNullOrEmpty(injection.InjectedText), "the API stop did not paste the dictation");
        Check(injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-scheduled"]),
            "the API stop left the paste session open");
        Check(shell.Status.Message == "Ready", "the API stop left the recording status behind");
    });

    public static Task ApiCancelsDictation() => RunWithApiAsync(async (shell, _, interaction, api, injection, database) =>
    {
        var next = new HyperWhisper.Data.Entities.Mode { Name = "Next", Language = "fr" };
        await new ModeRepository(database).UpsertAsync(next);
        shell.Settings.PasteResultText = true;
        await interaction.StartRecordingAsync();
        Check(!(await api.CancelRecordingAsync(default)).IsRecording, "the API did not cancel dictation");
        Check(injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-now"]),
            "the API cancel left the paste target open");
        shell.Modes.Selected = next;
        Check((await api.ToggleRecordingAsync(default)).IsRecording, "the new API recording did not start");
        await api.ToggleRecordingAsync(default);
        var saved = (await new HistoryRepository(database).ListAsync()).Single();
        Check(saved.ModeId == next.Id, "the API recording inherited the cancelled mode");
        Check(injection.Events.Count == 4, "the API recording reused the cancelled paste session");
    });

    public static async Task ApiCancelsDuringContextCapture()
    {
        await CancelDuringContextCapture(afterRecording: false);
        await CancelDuringContextCapture(afterRecording: true);
    }

    private static Task CancelDuringContextCapture(bool afterRecording)
    {
        var context = new GatedContextProvider();
        return RunWithApiAsync(async (_, session, interaction, api, injection, _) =>
        {
            if (afterRecording)
            {
                await api.ToggleRecordingAsync(default);
                await api.ToggleRecordingAsync(default);
            }
            var start = interaction.StartRecordingAsync();
            await context.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!session.IsActive && injection.Events.SequenceEqual(["capture", "session-start"]),
                "context capture did not hold startup before recording");
            var state = await api.CancelRecordingAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!session.IsActive && state.State == "cancelled", "recording started after API cancel");
            Check(!session.HasPreparedAudio && injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-now"]),
                "API cancel during startup left audio or the paste session open");
        }, contextProvider: context);
    }

    private sealed class GatedContextProvider : IApplicationContextProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<PlatformResult<ApplicationContextSnapshot?>> GatherAsync(CancellationToken cancellationToken = default)
        {
            Entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return PlatformResult<ApplicationContextSnapshot?>.Success(null);
        }
        public void Dispose() { }
    }

    public static Task ApiCancelsQueuedStop()
    {
        var dispatcher = new GatedDispatcher();
        return RunWithApiAsync(async (shell, session, interaction, api, injection, database) =>
        {
            shell.Settings.PasteResultText = true;
            await interaction.StartRecordingAsync();
            var stop = api.ToggleRecordingAsync(default).AsTask();
            Check(!stop.IsCompleted && session.IsActive && !session.IsProcessing, "stop did not wait for dispatch");
            var cancel = api.CancelRecordingAsync(default).AsTask();
            dispatcher.Release();

            var state = await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            Check(injection.InjectedText is null, "the queued stop pasted after cancellation");
            Check(state.State == "cancelled" && !(await new HistoryRepository(database).ListAsync()).Any(),
                "the queued stop completed transcription after cancellation");
            Check(!session.HasPreparedAudio && injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-now"]),
                "cancelling the queued stop did not release audio and the paste target");
            try { await stop; throw new InvalidOperationException("the cancelled stop reported success"); }
            catch (LocalApiFailureException) { }
        }, dispatcher);
    }

    public static Task ApiCancelsDuringStopDiagnostic() => CancelDuringStopDiagnostic(apiStop: true);

    public static Task ApiCancelsDuringHotkeyStopDiagnostic() => CancelDuringStopDiagnostic(apiStop: false);

    private static Task CancelDuringStopDiagnostic(bool apiStop)
    {
        var overlay = new StatusTestOverlay();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnostics = new LinuxLifecycleDiagnostics(() => true, async (value, _) =>
        {
            if (value is { Component: DiagnosticComponent.Transcription, Outcome: DiagnosticOutcome.Started })
            {
                entered.SetResult();
                await release.Task;
            }
            return DiagnosticWriteResult.Ok;
        });
        return RunWithApiAsync(async (shell, session, interaction, api, injection, database) =>
        {
            shell.Settings.PasteResultText = true;
            await interaction.StartRecordingAsync();
            Task stop = apiStop ? api.ToggleRecordingAsync(default).AsTask() : interaction.StopRecordingAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Check(session.IsActive && !session.IsProcessing, "diagnostics did not hold stop before transcription");
                var state = await api.CancelRecordingAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Check(!session.IsActive && state.State == "cancelled", "API cancel left the microphone recording");
            }
            finally { release.SetResult(); }
            try
            {
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!apiStop, "the cancelled API stop succeeded");
            }
            catch (LocalApiFailureException e) when (apiStop && e.Code == LocalApiErrorCodes.Timeout) { }
            Check(overlay.RecordingCancelled && !overlay.ShowedError, "the stop reported a failure after cancellation");
            Check(injection.InjectedText is null && !(await new HistoryRepository(database).ListAsync()).Any(),
                "the cancelled stop pasted or saved a transcription");
            Check(!session.HasPreparedAudio && injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-now"]),
                "the cancelled stop did not release audio and the paste target");
        }, diagnostics: diagnostics, overlay: overlay);
    }

    public static Task ApiCancelsDuringTranscription()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = new StatusTestOverlay();
        return RunWithApiAsync(async (_, session, interaction, api, injection, database) =>
        {
            PlatformError? failure = null;
            interaction.OperationFailed += (_, error) => failure = error;
            await interaction.StartRecordingAsync();
            var stop = api.ToggleRecordingAsync(default).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var state = await api.CancelRecordingAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            try { await stop.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("the cancelled stop succeeded"); }
            catch (LocalApiFailureException e) when (e.Code == LocalApiErrorCodes.Timeout) { }
            Check(state.State == "cancelled" && failure is null && overlay.RecordingCancelled && !overlay.ShowedError,
                "API cancellation during transcription showed a failure instead of cancellation");
            Check(!session.HasPreparedAudio && injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-now"]),
                "the cancelled transcription did not release audio and the paste target");
            Check(injection.InjectedText is null && !(await new HistoryRepository(database).ListAsync()).Any(),
                "the cancelled transcription was pasted or saved");
        }, transcribing: entered, overlay: overlay);
    }

    private sealed class GatedDispatcher : IUiDispatcher
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _tail;
        public bool CheckAccess() => false;
        public void Post(Action action) => _ = InvokeAsync(() => { action(); return ValueTask.CompletedTask; });
        public ValueTask InvokeAsync(Func<ValueTask> action, CancellationToken cancellationToken = default)
        {
            var previous = _tail ?? _gate.Task;
            return new ValueTask(_tail = RunAsync());

            async Task RunAsync()
            {
                await previous;
                cancellationToken.ThrowIfCancellationRequested();
                await action();
            }
        }
        public void Release() => _gate.SetResult();
    }

    public static Task ApiRecordingStatus() => RunWithApiAsync(async (shell, session, _, api, injection, _) =>
    {
        var line = "";
        using var watch = WatchLine(shell, session, value => line = value);
        shell.ShowReadyStatus();
        foreach (var cancel in new[] { false, true })
        {
            Check((await api.ToggleRecordingAsync(default)).IsRecording, "the API did not start recording");
            Check(line == "Recording…", $"the status bar read '{line}' during API capture");
            if (cancel) await api.CancelRecordingAsync(default);
            else await api.ToggleRecordingAsync(default);
            Check(line == "Ready - Press Ctrl+Alt to record", $"the status bar read '{line}' after API capture");
        }
        shell.Status.Failure("screen_ocr_failed", "Screen recognition could not be completed.");
        Check((await api.ToggleRecordingAsync(default)).IsRecording, "the API did not start after an error");
        Check(line == "Recording… - Screen recognition could not be completed.", $"during capture the status bar read '{line}'");
        await api.CancelRecordingAsync(default);
        Check(line == "Screen recognition could not be completed.", "cancel lost the original error");
        Check(injection.Events.Count == 0, "an API start opened an in-app paste session");
    });

    public static Task CancelFile() => RunCoreAsync(new FakeTextInjection(), async (shell, session, overlay, _, workflow, paths) =>
    {
        var path = Path.Combine(paths.TemporaryDirectory, "input.wav");
        await File.WriteAllBytesAsync(path, [0]);
        Task? cancellation = null;
        workflow.Changed += (_, _) =>
        {
            if (workflow.Snapshot.State == TranscriptionWorkflowState.Transcribing)
                cancellation = session.CancelAsync().AsTask();
        };
        await workflow.TranscribeFileAsync(path, new TranscriptionWorkflowRequest());
        await (cancellation ?? throw new InvalidOperationException("file transcription did not start"));
        Check(overlay.FileCancelled && shell.Status.Message == "File transcription cancelled",
            "file cancellation was reported as a recording");
    });

    public static Task BatchStopLeavesReady() => RunAsync(new FakeTextInjection(), async (shell, session, overlay) =>
    {
        var started = await session.StartAsync(InteractionRecordingKind.Batch);
        Check(started.IsSuccess, $"the batch recording did not start: {started.Error?.Code} {started.Error?.Message}");
        Check(shell.Status.Message == "Recording…", $"start wrote '{shell.Status.Message}', not 'Recording…'");

        var stopped = await session.StopAsync();
        Check(stopped.Result.IsSuccess, $"the batch stop failed: {stopped.Result.Error?.Code} {stopped.Result.Error?.Message}");
        Check(overlay.Completed, "the overlay never showed the completed dictation");
        Check(shell.Status.Message == "Ready" && !shell.Status.HasError,
            $"after a completed dictation the status bar read '{shell.Status.Message}', not 'Ready' (#958)");

        // A cancel that follows a second start keeps its own line, and is not reset to Ready.
        Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the second start failed");
        await session.CancelAsync();
        Check(shell.Status.Message == "Recording cancelled",
            $"a cancel read '{shell.Status.Message}', not 'Recording cancelled'");
    });

    // First setup's trial shows its text in the window, and touches neither an app nor the clipboard.
    public static Task TrialKeepsItsText()
    {
        var injection = new FakeTextInjection();
        return RunCoreAsync(injection, async (_, session, overlay, database, _, _) =>
        {
            var trial = true;
            PortableTranscriptionResult? answer = null;
            session.IsTrial = () => trial;
            session.TrialCompleted = result => answer = result;
            Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the trial did not start");
            // The step may close before the text comes; it is still the trial's text.
            trial = false;
            var stopped = await session.StopAsync();
            Check(stopped is { Result.IsSuccess: true, RestoreClipboard: false }, "the trial failed, or put a clipboard back");
            Check(answer is { IsSuccess: true, Text: "hello from the status test" }, "the trial's text did not reach setup");
            Check(injection.InjectedText is null && injection.CopiedText is null, "the trial's text left the window");
            Check(overlay.Completion == LinuxRecordingOverlayCompletion.ShownInApp, $"the overlay said {overlay.Completion}");
            Check((await new HistoryRepository(database).ListAsync()).Count == 1, "the trial is not in History");

            answer = null;
            Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the next recording did not start");
            await session.StopAsync();
            Check(answer is null && injection.InjectedText?.Trim() == "hello from the status test", "a normal dictation was kept as a trial");
        });
    }

    public static Task ChargedSilenceReachesOverlay() => RunAsync(new FakeTextInjection(), async (_, session, overlay) =>
    {
        Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the batch recording did not start");
        var stopped = await session.StopAsync();
        Check(stopped.Result.Error?.Code == "workflow.no_speech", "the session did not report silence");
        Check(overlay.Failure == (LinuxRecordingOverlayError.NoSpeechDetected, 9.1),
            "the overlay did not receive the silent request's charge");
    }, transcription: PortableTranscriptionResult.Success("", "HyperWhisper Cloud") with { CreditsCharged = 9.1 });

    // Issue #1703: a transcript whose paste and clipboard write both failed showed "Copied!" on the overlay.
    public static Task FailedCopyShowsCopyFailed() => RunAsync(new FailingTextInjection(), async (shell, session, overlay) =>
    {
        Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the batch recording did not start");
        var stopped = await session.StopAsync();
        Check(stopped.Result.IsSuccess, $"the batch stop failed: {stopped.Result.Error?.Code} {stopped.Result.Error?.Message}");
        Check(overlay.Completion == LinuxRecordingOverlayCompletion.CopyFailed,
            $"a failed clipboard write showed {overlay.Completion?.ToString() ?? "nothing"} on the overlay, not CopyFailed (#1703)");
        // Issue #1402: the status bar read "Ready" with no word about the failed paste.
        Check(shell.Status.Message == LinuxInteractionRecordingSession.BatchInjectionFailedStatus,
            $"after a batch dictation whose paste failed the status bar read '{shell.Status.Message}', not the paste-failed line (#1402)");

        Check(LinuxInteractionRecordingSession.MapCompletion(TextInjectionOutcome.Failed) == LinuxRecordingOverlayCompletion.CopyFailed
            && LinuxInteractionRecordingSession.MapCompletion(TextInjectionOutcome.CopiedToClipboard) == LinuxRecordingOverlayCompletion.Copied
            && LinuxInteractionRecordingSession.MapCompletion(TextInjectionOutcome.Pasted) == LinuxRecordingOverlayCompletion.Pasted
            && LinuxInteractionRecordingSession.MapCompletion(TextInjectionOutcome.SecureFieldSkipped) == LinuxRecordingOverlayCompletion.SecureField,
            "the overlay completion mapping changed");
    });

    // A Wayland paste made with the "paste without a focus check" opt-in must read apart from a verified one in
    // the diagnostics log; every other mapping stays as it was.
    public static Task UnverifiedPasteHasItsOwnDiagnostic()
    {
        Check(LinuxInteractionRecordingSession.MapInjectionDiagnostic(TextInjectionOutcome.Pasted, true) == DiagnosticOutcome.Unverified,
            "an unverified paste did not log Unverified");
        Check(LinuxInteractionRecordingSession.MapInjectionDiagnostic(TextInjectionOutcome.Pasted, false) == DiagnosticOutcome.Succeeded
            && LinuxInteractionRecordingSession.MapInjectionDiagnostic(TextInjectionOutcome.CopiedToClipboard, true) == DiagnosticOutcome.Degraded
            && LinuxInteractionRecordingSession.MapInjectionDiagnostic(TextInjectionOutcome.SecureFieldSkipped, true) == DiagnosticOutcome.Unavailable
            && LinuxInteractionRecordingSession.MapInjectionDiagnostic(TextInjectionOutcome.Failed, false) == DiagnosticOutcome.Failed,
            "the clipboard diagnostic mapping changed");
        return Task.CompletedTask;
    }

    // Issue #2599: the status bar appended "Press Ctrl+Alt to record" to every line, so a recording read
    // "Recording… - Press Ctrl+Alt to record" while Ctrl+Alt would stop it. The rule now (the issue's
    // Proposed fix): no hint while anything is in flight or on an error line; every other line keeps it.
    // The line is composed by MainWindow.StatusBarLine from the real session and the real Home recorder
    // of a real batch dictation, and re-composed through MainWindow.WatchStatusBarInputs, the same watch
    // the window uses, so the line read here is the one the window would show after each change.
    public static Task StatusHintDroppedWhileInFlightOrOnError() => RunAsync(new FakeTextInjection(), async (shell, session, _) =>
    {
        var line = "";
        using var watch = WatchLine(shell, session, value => line = value);

        shell.ShowReadyStatus();
        Check(line == "Ready - Press Ctrl+Alt to record", $"at rest the status bar read '{line}'");

        Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the batch recording did not start");
        Check(line == "Recording…", $"while recording the status bar read '{line}', not 'Recording…' (#2599)");
        shell.Status.Failure("screen_ocr_failed", "Screen recognition could not be completed.");
        Check(line == shell.Status.Message, $"the status bar hid the capture error behind '{line}'");
        shell.ShowReadyStatus();
        Check(line == "Recording…", $"after the error cleared the status bar read '{line}'");

        var stopped = await session.StopAsync();
        Check(stopped.Result.IsSuccess, $"the batch stop failed: {stopped.Result.Error?.Code} {stopped.Result.Error?.Message}");
        Check(line == "Ready - Press Ctrl+Alt to record", $"after the recording ended the status bar read '{line}'");

        // A shell Busy line is in flight too: "Importing universal backup…" must not invite a recording.
        shell.Status.Busy("Importing universal backup…");
        Check(line == "Importing universal backup…", $"a Busy line read '{line}' (#2599)");
        shell.Status.Success("Backup imported");
        Check(line == "Backup imported - Press Ctrl+Alt to record", $"after the Busy line ended the status bar read '{line}'");

        // Windows' status.failed carries no hint.
        shell.Status.Failure("provider.credential_rejected", "The provider rejected the supplied credential.");
        Check(line == "The provider rejected the supplied credential.", $"after a failure the status bar read '{line}' (#2599)");
        // A failure with no message still names its code, and still no hint.
        Check(MainWindow.ComposeStatusLine(null, true, "workflow.start_failed", "Ctrl+Alt", Hint, withHint: false) == "workflow.start_failed",
            "an error with no message lost its code");
        // No shortcut set: the line is the message alone.
        Check(MainWindow.ComposeStatusLine("Ready", false, null, "", Hint, withHint: true) == "Ready", "an empty shortcut still added a hint");
    });

    // #2599: a stop that writes its own line while it is still finishing ("Transcription saved, but text
    // injection failed") changes nothing after it, so only the
    // session's ActivityChanged at the end of StopAsync brings the hint back with that resting line.
    public static Task HintReturnsAfterAStopThatWroteItsOwnLine() => RunAsync(new FailingTextInjection(), async (shell, session, _) =>
    {
        var line = "";
        var lines = new List<string>();
        using var watch = WatchLine(shell, session, value => { line = value; lines.Add(value); });

        Check((await session.StartAsync(InteractionRecordingKind.Batch)).IsSuccess, "the batch recording did not start");
        var stopped = await session.StopAsync();
        Check(stopped.Result.IsSuccess, $"the batch stop failed: {stopped.Result.Error?.Code} {stopped.Result.Error?.Message}");
        var expected = $"{LinuxInteractionRecordingSession.BatchInjectionFailedStatus} - Press Ctrl+Alt to record";
        Check(lines.Contains(LinuxInteractionRecordingSession.BatchInjectionFailedStatus),
            $"the stop's own line was never shown without the hint while it finished: {string.Join(" | ", lines)}");
        Check(line == expected, $"after the stop finished the status bar read '{line}', not '{expected}' (#2599)");
    });

    private const string Hint = "Press {0} to record";

    private static IDisposable WatchLine(ApplicationShellViewModel shell, LinuxInteractionRecordingSession session, Action<string> show)
    {
        void Compose() => show(MainWindow.StatusBarLine(shell.Status, "Ctrl+Alt", Hint, session, shell.Recording));
        Compose();
        return MainWindow.WatchStatusBarInputs(shell.Status, shell.Recording, session, Compose);
    }

    internal static Task RunAsync(ITextInjectionService textInjection,
        Func<ApplicationShellViewModel, LinuxInteractionRecordingSession, StatusTestOverlay, Task> body,
        HyperWhisper.PortableApplication.Audio.MicSilenceWatcher? micSilence = null,
        Action? onCaptureStarted = null, PortableTranscriptionResult? transcription = null) =>
        RunCoreAsync(textInjection, (shell, session, overlay, _, _, _) => body(shell, session, overlay), micSilence, onCaptureStarted, transcription: transcription);

    internal static Task RunWithStoreAsync(ITextInjectionService textInjection, Func<string, CancellationToken, Task<bool>> readable,
        Func<ApplicationShellViewModel, LinuxInteractionRecordingSession, StatusTestOverlay, ApplicationDb, TranscriptionWorkflow, Task> body) =>
        RunCoreAsync(textInjection, (shell, session, overlay, database, workflow, _) => body(shell, session, overlay, database, workflow),
            readable: readable);

    internal static Task RunWithApiAsync(Func<ApplicationShellViewModel, LinuxInteractionRecordingSession, LinuxInteractionCoordinator,
        ApplicationLocalApiBackend, FakeTextInjection, ApplicationDb, Task> body, IUiDispatcher? dispatcher = null,
        IApplicationContextProvider? contextProvider = null, LinuxLifecycleDiagnostics? diagnostics = null,
        TaskCompletionSource? transcribing = null, StatusTestOverlay? overlay = null)
    {
        var injection = new FakeTextInjection();
        return RunCoreAsync(injection, async (shell, session, _, database, workflow, paths) =>
        {
            using var interaction = new LinuxInteractionCoordinator(
                new FakeShortcuts(), new FakePushToTalk(), injection, session, dispatcher ?? new InlineDispatcher());
            var api = new ApplicationLocalApiBackend(new ModeRepository(database), new HistoryRepository(database),
                workflow, new EmptyCatalog(), new MissingPrivateFiles(), paths, "1.0",
                selectedModeId: () => shell.Modes.Selected?.Id,
                stopAppRecording: token => session.TryStopFromApiAsync(interaction, token),
                cancelAppRecording: interaction.TryCancelDictationAsync);
            await body(shell, session, interaction, api, injection, database);
        }, contextProvider: contextProvider, diagnostics: diagnostics, transcribing: transcribing, overlay: overlay);
    }

    private sealed class EmptyCatalog : ILocalApiCapabilityCatalog
    {
        public IReadOnlyList<ModelEntry> Models => [];
        public IReadOnlyList<ProviderStatus> TranscriptionProviders => [];
        public IReadOnlyList<ProviderStatus> PostProcessingProviders => [];
        public object LocalModels { get; } = new { };
    }

    private static async Task RunCoreAsync(ITextInjectionService textInjection,
        Func<ApplicationShellViewModel, LinuxInteractionRecordingSession, StatusTestOverlay,
            ApplicationDb, TranscriptionWorkflow, IAppPaths, Task> body,
        HyperWhisper.PortableApplication.Audio.MicSilenceWatcher? micSilence = null,
        Action? onCaptureStarted = null, IApplicationContextProvider? contextProvider = null,
        LinuxLifecycleDiagnostics? diagnostics = null, TaskCompletionSource? transcribing = null, StatusTestOverlay? overlay = null,
        PortableTranscriptionResult? transcription = null, Func<string, CancellationToken, Task<bool>>? readable = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"hw-958-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        // LinuxDesktopServices builds LinuxAppPaths from XDG_*; keep it out of the real home directory.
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
            using var recorder = new StatusTestRecorder(root, onCaptureStarted);
            using var devices = new StatusTestDevices();
            using var workflow = new TranscriptionWorkflow(
                recorder, devices, new StatusTestTranscriber(transcription, transcribing), history, textInjection: textInjection)
            { RecordingReadable = readable };
            var settings = new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json"));
            using var shell = new ApplicationShellViewModel(database, settings, workflow, paths: paths);
            await shell.InitializeAsync();
            shell.Settings.EnableSoundEffects = false;
            workflow.RefreshDevices();
            using var services = new LinuxDesktopServices();
            overlay ??= new StatusTestOverlay();
            var session = new LinuxInteractionRecordingSession(
                shell, workflow, services,
                new LinuxContextCaptureCoordinator(contextProvider ?? new FakeContextProvider(), new FakeOcr()),
                overlay, diagnostics, micSilence);
            await body(shell, session, overlay, database, workflow, paths);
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

/// <param name="onCaptureStarted">Runs when capture opens, inside the workflow's start and before it
/// returns: where a real recorder's first blocks arrive (#2411).</param>
sealed class StatusTestRecorder(string root, Action? onCaptureStarted = null) : IAudioRecorder
{
    private string? _path;
    public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
    public bool IsRecording { get; private set; }
    public static TimeSpan RecordedLength { get; set; } = TimeSpan.FromSeconds(1);
    public static string? LastPath { get; private set; }
    public TimeSpan Duration => RecordedLength;
    public PlatformResult Start(AudioRecordingOptions options)
    {
        LastPath = _path = Path.Combine(root, $"capture-{Guid.NewGuid():N}.wav");
        var pcm = new byte[32000];
        using (var stream = File.Create(_path))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + pcm.Length);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1);
            writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(pcm.Length); writer.Write(pcm);
        }
        IsRecording = true;
        onCaptureStarted?.Invoke();
        return PlatformResult.Success();
    }
    public PlatformResult<string> Stop()
    {
        IsRecording = false;
        return _path is null
            ? PlatformResult<string>.Failure("test.not_started", "The recorder was not started.")
            : PlatformResult<string>.Success(_path);
    }
    public void Dispose() { }
}

sealed class StatusTestDevices : IAudioInputDeviceService
{
    public static bool Connected { get; set; } = true;
    public event EventHandler? DevicesChanged { add { } remove { } }
    public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() =>
        PlatformResult<IReadOnlyList<AudioInputDevice>>.Success(Connected ? [new AudioInputDevice("mic.status-test", "Test microphone", true)] : []);
    public void Dispose() { }
}

sealed class StatusTestTranscriber(PortableTranscriptionResult? result = null, TaskCompletionSource? transcribing = null) : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "Status test transcriber");
    public async Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language,
        CancellationToken cancellationToken = default)
    {
        if (transcribing is not null)
        {
            transcribing.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        return result ?? PortableTranscriptionResult.Success("hello from the status test", Capability.DisplayName);
    }
}

sealed class StatusTestOverlay : ILinuxRecordingOverlayFeedback
{
    public bool Completed => Completion is not null;
    public LinuxRecordingOverlayCompletion? Completion { get; private set; }
    public void RecordingStarted(LinuxOverlayModeLabel mode) { }
    public void AudioLevelChanged(float level) { }
    public Action? TranscribingHook { get; set; }
    public void Transcribing() => TranscribingHook?.Invoke();
    public int CleanUps { get; private set; }
    public int RetryOffers { get; private set; }
    public int CopyConfirmations { get; private set; }
    public void CleaningUp() => CleanUps++;
    public void RetryOffered() => RetryOffers++;
    public void CopyConfirmed() => CopyConfirmations++;
    void ILinuxRecordingOverlayFeedback.Completed(LinuxRecordingOverlayCompletion completion) => Completion = completion;
    public void CancelConfirmationRequested() { }
    public void CancelConfirmationDismissed() { }
    public bool FileCancelled { get; private set; }
    public bool RecordingCancelled { get; private set; }
    public bool ShowedError { get; private set; }
    public bool WasDismissed { get; private set; }
    public void Dismissed() => WasDismissed = true;
    public void Cancelled(bool fileTranscription = false) => (FileCancelled, RecordingCancelled) = (fileTranscription, !fileTranscription);
    public (LinuxRecordingOverlayError Error, double? Credits)? Failure { get; private set; }
    public void Failed(LinuxRecordingOverlayError error, double? creditsCharged = null) =>
        (ShowedError, Failure) = (true, (error, creditsCharged));
    public void ModeChanged(LinuxOverlayModeLabel mode) { }
    /// <summary>Every "No sound from {mic}" change, in order: the device label, or null for hidden (#2411).</summary>
    public List<LinuxOverlayMicrophoneLabel?> MicSilence { get; } = [];
    public void MicSilenceChanged(LinuxOverlayMicrophoneLabel? microphone) { lock (MicSilence) MicSilence.Add(microphone); }
    public void Dispose() { }
}

/// <summary>The clipboard helper is missing or times out: neither the paste nor the copy lands.</summary>
sealed class FailingTextInjection : ITextInjectionService
{
    public bool IsCapturedTargetAvailable => true;
    public void CaptureTarget() { }
    public void StartSession() { }
    public void EndSession() { }
    public void CancelPendingClipboardRestore() { }
    public void ScheduleClipboardRestore(TimeSpan delay) { }
    public ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlatformResult.Success());
    public ValueTask<PlatformResult> CopyToClipboardAsync(string text, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlatformResult.Failure("clipboard.write_failed", "The clipboard helper failed."));
    public ValueTask<TextInjectionOutcome> InjectTranscriptAsync(string text, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(TextInjectionOutcome.Failed);
    public void Dispose() { }
}
