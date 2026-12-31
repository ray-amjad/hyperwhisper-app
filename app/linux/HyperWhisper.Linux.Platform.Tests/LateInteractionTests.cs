using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Platform.Abstractions;

/// <summary>
/// A Stop or Cancel that waited behind the one which ended its dictation runs when a waiting file import
/// has already started. It must not touch that import.
/// </summary>
static class LateInteractionTests
{
    public static async Task LateStopLeavesTheNextJob()
    {
        var rig = new Rig();
        using var coordinator = rig.Create();
        await coordinator.StartRecordingAsync();
        var stop = coordinator.StopRecordingAsync();
        var late = coordinator.StopRecordingAsync();
        rig.Recording.Release.SetResult();
        await Task.WhenAll(stop, late);

        Assert.True(rig.Recording.ImportRuns);
        Assert.Equal(1, rig.Recording.StopCalls);
        Assert.Equal(0, rig.Errors.Count);

        rig.Recording.ImportRuns = false;
        await coordinator.StartRecordingAsync();
        await coordinator.StopRecordingAsync();
        Assert.Equal(2, rig.Recording.StopCalls);
    }

    public static Task SecondEscapeLeavesTheNextJob() => LateCancel(
        rig => rig.Shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName, true),
        rig => rig.Shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName, false));

    public static Task SecondCancelShortcutLeavesTheNextJob() => LateCancel(
        rig => rig.Shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true),
        rig => rig.Shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, false));

    public static Task SecondCancelButtonLeavesTheNextJob() =>
        LateCancel(rig => _ = rig.Coordinator!.CancelRecordingAsync(), _ => { });

    public static Task SecondOverlayConfirmLeavesTheNextJob() =>
        LateCancel(rig => _ = rig.Coordinator!.ConfirmCancelRecordingAsync(), _ => { });

    private static async Task LateCancel(Action<Rig> press, Action<Rig> release)
    {
        var rig = new Rig();
        using var coordinator = rig.Create();
        await coordinator.StartRecordingAsync();
        press(rig);
        release(rig);
        // The dictation is gone and the import runs, but the first cancel still restores the audio.
        Assert.True(rig.Recording.ImportRuns);
        press(rig);
        release(rig);
        rig.Recording.Release.SetResult();
        await coordinator.StopRecordingAsync();

        Assert.True(rig.Recording.ImportRuns);
        Assert.Equal(1, rig.Recording.CancelCalls);
        Assert.True(rig.Shortcuts.Current.All(item => item.Name != LinuxInteractionCoordinator.SessionCancelActionName));

        // A cancel pressed for the import itself still ends it.
        rig.Shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
        Assert.True(!rig.Recording.ImportRuns);
        Assert.Equal(2, rig.Recording.CancelCalls);
    }

    /// <summary>No import: the next dictation was asked for while the first cancel still ran, then cancelled too.</summary>
    public static async Task CancelReachesTheNextDictation()
    {
        var rig = new Rig();
        using var coordinator = rig.Create();
        rig.Recording.ImportWaits = false;
        await coordinator.StartRecordingAsync();
        var first = coordinator.CancelRecordingAsync();
        var next = coordinator.StartRecordingAsync();
        var second = coordinator.CancelRecordingAsync();
        rig.Recording.Release.SetResult();
        await Task.WhenAll(first, next, second);
        Assert.Equal(2, rig.Recording.CancelCalls);
        Assert.True(!rig.Recording.IsActive);
    }

    /// <summary>The dictation ended without the coordinator (Local API), so Escape is still grabbed.</summary>
    public static async Task EscapeNeverCancelsAJobThatIsNoRecording()
    {
        var rig = new Rig();
        using var coordinator = rig.Create();
        await coordinator.StartRecordingAsync();
        rig.Recording.EndDictation();
        rig.Shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName, true);
        Assert.True(rig.Recording.ImportRuns);
        Assert.Equal(0, rig.Recording.CancelCalls);
    }

    public static async Task EscapeEndsTheTranscription()
    {
        var recording = new TranscribingSession();
        var shortcuts = new FakeInteractionShortcutService();
        var injection = new FakeInteractionTextInjection();
        using var coordinator = new LinuxInteractionCoordinator(shortcuts, new FakeInteractionPushToTalk(), injection,
            recording, new ImmediateUiDispatcher());
        Assert.Success(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default));
        await coordinator.StartRecordingAsync();
        var stop = coordinator.StopRecordingAsync();
        Assert.True(!stop.IsCompleted);
        shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName, true);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, recording.ProcessingCancels);
        Assert.True(shortcuts.Current.All(item => item.Name != LinuxInteractionCoordinator.SessionCancelActionName));
        shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName, true);
        Assert.Equal(1, recording.ProcessingCancels);
    }

    private sealed class TranscribingSession : IInteractionRecordingSession
    {
        private readonly TaskCompletionSource<InteractionStopOutcome> _stopped = new();
        public int ProcessingCancels { get; private set; }
        public bool IsActive { get; private set; }
        public bool IsProcessing { get; private set; }
        public ValueTask<PlatformResult> StartAsync(InteractionRecordingKind kind, CancellationToken cancellationToken = default)
        {
            IsActive = true;
            return ValueTask.FromResult(PlatformResult.Success());
        }
        public ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
        {
            IsProcessing = true;
            return new(_stopped.Task);
        }
        public bool CancelProcessing()
        {
            if (!IsProcessing) return false;
            ProcessingCancels++;
            IsActive = IsProcessing = false;
            _stopped.SetResult(new(PlatformResult.Success(), false) { Cancelled = true });
            return true;
        }
        public ValueTask CancelAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the recording was cancelled, not its transcription");
    }

    private sealed class Rig
    {
        public FakeInteractionShortcutService Shortcuts { get; } = new();
        public ImportBehindDictation Recording { get; } = new();
        public List<PlatformError> Errors { get; } = [];
        public LinuxInteractionCoordinator? Coordinator { get; private set; }

        public LinuxInteractionCoordinator Create()
        {
            Coordinator = new(Shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(),
                Recording, new ImmediateUiDispatcher());
            Coordinator.OperationFailed += (_, error) => Errors.Add(error);
            Assert.Success(Coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default with
            {
                CancelShortcut = new(ShortcutModifiers.Control, new("Escape")),
            }));
            return Coordinator;
        }
    }

    /// <summary>Like the real session: every job of the workflow makes it active, the import starts in the
    /// instant the dictation ends, and the stop or cancel returns later.</summary>
    private sealed class ImportBehindDictation : IInteractionRecordingSession
    {
        private bool _recording;
        public bool ImportWaits { get; set; } = true;
        public TaskCompletionSource Release { get; } = new();
        public bool ImportRuns { get; set; }
        public int StopCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public bool IsActive => _recording || ImportRuns;
        public bool IsProcessing => ImportRuns;

        public void EndDictation()
        {
            _recording = false;
            ImportRuns = ImportWaits;
            ImportWaits = false;
        }

        public ValueTask<PlatformResult> StartAsync(InteractionRecordingKind kind, CancellationToken cancellationToken = default)
        {
            _recording = true;
            return ValueTask.FromResult(PlatformResult.Success());
        }

        public async ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCalls++;
            if (!_recording) return new(PlatformResult.Failure("workflow.not_recording", "No recording is active."));
            await Release.Task;
            EndDictation();
            return new(PlatformResult.Success());
        }

        public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            if (_recording) EndDictation();
            else ImportRuns = false;
            await Release.Task;
        }
    }
}
