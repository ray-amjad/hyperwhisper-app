using System.Diagnostics;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Linux.Platform.SystemIntegration;
using HyperWhisper.Platform.Abstractions;

static class RecordingStartPlatformTests
{
    public static async Task KeepsAwakeWithoutAGap()
    {
        var directory = Directory.CreateTempSubdirectory("hw-awake-").FullName;
        try
        {
            // It writes its arguments, then runs its command, as systemd-inhibit does.
            var log = Path.Combine(directory, "log");
            var tool = Path.Combine(directory, "systemd-inhibit");
            File.WriteAllText(tool, $"#!/bin/sh\necho \"start $*\" >> '{log}'\ncat\necho end >> '{log}'\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var awake = new LinuxSleepInhibitor(new LinuxChildProcessLauncher(),
                name => name == "systemd-inhibit" ? tool : null);
            string[] Lines() => File.Exists(log) ? File.ReadAllLines(log) : [];
            awake.Update(false);
            awake.Update(true);
            await WaitAsync(() => Lines().Length == 1, "nothing asked the computer to stay awake");
            Assert.True(Lines()[0].Contains("--what=idle") && !Lines()[0].Contains("sleep"),
                "more than the idle timer was stopped: " + Lines()[0]);
            awake.Update(true);
            await Task.Delay(300);
            Assert.Equal(1, Lines().Length);
            awake.Update(false);
            await WaitAsync(() => Lines().Length == 2, "the computer was kept awake after the end");
            awake.Update(true);
            await WaitAsync(() => Lines().Length == 3, "the second recording did not keep it awake");
            awake.Dispose();
            await WaitAsync(() => Lines().Length == 4, "the closed app kept the computer awake");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static Task RecordingFolderChangesAndFallsBack()
    {
        var directory = Directory.CreateTempSubdirectory("hw-folder-").FullName;
        var locked = Path.Combine(directory, "drive");
        try
        {
            var paths = new LinuxAppPaths(new FakeEnvironment(directory, new Dictionary<string, string>
            {
                ["XDG_DATA_HOME"] = Path.Combine(directory, "data"),
            }), new FakeUser(9));
            var folder = new LinuxRecordingFolder(paths);
            var own = paths.RecordingsDirectory;
            Assert.True(folder.FallBackWhenUnavailable() is null);

            var chosen = Path.Combine(directory, "voice");
            folder.Use(chosen);
            Assert.Equal(chosen, paths.RecordingsDirectory);
            Assert.True(!Directory.Exists(chosen) && folder.FallBackWhenUnavailable() == own && !Directory.Exists(chosen),
                "the folder of an absent drive was made on this disk");
            Directory.CreateDirectory(chosen);
            folder.Use(chosen);
            Assert.True(folder.FallBackWhenUnavailable() is null);
            var kept = Path.Combine(chosen, "kept.wav");
            File.WriteAllText(kept, "audio");
            foreach (var unsafePath in new[] { "", "relative", "/" }) folder.Use(unsafePath);
            Assert.Equal(chosen, paths.RecordingsDirectory);

            // The drive is not connected: its folder cannot be made.
            Directory.CreateDirectory(locked);
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            folder.Use(Path.Combine(locked, "voice"));
            Assert.Equal(own, folder.FallBackWhenUnavailable());
            Assert.Equal(own, paths.RecordingsDirectory);
            Assert.True(folder.FallBackWhenUnavailable() is null);
            Assert.Equal("audio", File.ReadAllText(kept));
            Assert.True(!Directory.EnumerateFileSystemEntries(own).Any());
        }
        finally
        {
            if (Directory.Exists(locked)) File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(directory, recursive: true);
        }
        return Task.CompletedTask;
    }

    public static async Task EnterConfirmsTheCancel()
    {
        foreach (var grabs in new[] { true, false })
        {
            var shortcuts = new GrabbingShortcuts { GrabsKeys = grabs };
            var recording = new ConfirmingSession();
            using var coordinator = new LinuxInteractionCoordinator(shortcuts, new FakeInteractionPushToTalk(),
                new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
            Assert.Success(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default));
            bool Armed() => shortcuts.Current.Any(item => item.Shortcut.Key.Value == "Enter");
            await coordinator.StartRecordingAsync();
            Assert.True(!Armed(), "Enter was taken from the app in front before the question");
            shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName);
            Assert.True(recording.IsConfirmingCancel);
            // Where the app in front gets the key too, Enter would send a half-written message.
            Assert.Equal(grabs, Armed());
            if (!grabs) continue;

            // "No": the recording goes on, and Enter belongs to the app again.
            coordinator.DismissCancelConfirmation();
            Assert.True(!Armed() && recording.IsActive);
            shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName);
            Assert.True(Armed());
            shortcuts.Emit(LinuxInteractionCoordinator.ConfirmCancelActionName);
            Assert.True(recording.Cancelled && !recording.IsActive && !Armed());

            // A stop while the question shows gives Enter back too.
            await coordinator.StartRecordingAsync();
            shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName);
            await coordinator.StopRecordingAsync();
            Assert.True(!Armed());

            // Enter belongs to another app: Escape must keep working.
            await coordinator.StartRecordingAsync();
            shortcuts.RefuseEnter = true;
            shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName);
            Assert.True(!Armed() && shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.SessionCancelActionName));
        }
    }

    /// <summary>The start waits for a microphone when the push-to-talk key goes up.</summary>
    public static async Task ReleaseDuringTheStartEndsIt()
    {
        var recording = new ConfirmingSession { StartGate = new TaskCompletionSource() };
        var pushToTalk = new FakeInteractionPushToTalk();
        using var coordinator = new LinuxInteractionCoordinator(new GrabbingShortcuts(), pushToTalk,
            new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
        Assert.Success(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default));
        pushToTalk.Press();
        pushToTalk.Release();
        Assert.True(!recording.IsActive && recording.Stops == 0);
        recording.StartGate.SetResult();
        await WaitAsync(() => recording.Stops == 1, "the recording ran on with nobody holding the key");

        // The same for a second press of the shortcut.
        var again = new ConfirmingSession { StartGate = new TaskCompletionSource() };
        var shortcuts = new GrabbingShortcuts();
        using var second = new LinuxInteractionCoordinator(shortcuts, new FakeInteractionPushToTalk(),
            new FakeInteractionTextInjection(), again, new ImmediateUiDispatcher());
        Assert.Success(second.ConfigureAndStart(LinuxInteractionConfiguration.Default));
        shortcuts.Emit(LinuxInteractionCoordinator.ToggleActionName);
        shortcuts.Emit(LinuxInteractionCoordinator.ToggleActionName);
        again.StartGate.SetResult();
        await WaitAsync(() => again.Stops == 1, "the second press was lost");
        Assert.True(!again.IsActive);

        // And when the tray began the recording.
        var tray = new ConfirmingSession { StartGate = new TaskCompletionSource() };
        var keys = new GrabbingShortcuts();
        using var third = new LinuxInteractionCoordinator(keys, new FakeInteractionPushToTalk(),
            new FakeInteractionTextInjection(), tray, new ImmediateUiDispatcher());
        Assert.Success(third.ConfigureAndStart(LinuxInteractionConfiguration.Default));
        var started = third.StartRecordingAsync();
        keys.Emit(LinuxInteractionCoordinator.ToggleActionName);
        tray.StartGate.SetResult();
        await started;
        await WaitAsync(() => tray.Stops == 1, "a press during a start from the tray was lost");
    }

    private static async Task WaitAsync(Func<bool> condition, string failure)
    {
        for (var waited = Stopwatch.StartNew(); !condition(); await Task.Delay(20))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), failure);
    }

    private sealed class GrabbingShortcuts : IGlobalShortcutService, IGrabbingShortcutService
    {
        public bool GrabsKeys { get; init; } = true;
        public bool RefuseEnter { get; set; }
        public IReadOnlyList<NamedShortcut> Current { get; private set; } = [];
        public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutPressed;
        public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutReleased;
        public PlatformResult Start() => PlatformResult.Success();
        // All or nothing, like the X11 service.
        public IReadOnlyDictionary<string, PlatformResult> RegisterShortcuts(IReadOnlyCollection<NamedShortcut> shortcuts)
        {
            var refused = RefuseEnter && shortcuts.Any(item => item.Shortcut.Key.Value == "Enter");
            Current = refused ? [] : [.. shortcuts];
            return shortcuts.ToDictionary(item => item.Name,
                _ => refused ? PlatformResult.Failure("shortcut.conflict", "expected") : PlatformResult.Success());
        }
        public void Emit(string name)
        {
            if (Current.FirstOrDefault(item => item.Name == name) is not { } item) return;
            ShortcutPressed?.Invoke(this, new(item.Name, item.Shortcut));
            ShortcutReleased?.Invoke(this, new(item.Name, item.Shortcut));
        }
        public void Clear() => Current = [];
        public void ResetKeyboardState() { }
        public void Dispose() { }
    }

    private sealed class ConfirmingSession : IInteractionRecordingSession
    {
        public TaskCompletionSource? StartGate { get; init; }
        public int Stops { get; private set; }
        public bool Cancelled { get; private set; }
        public bool IsActive { get; private set; }
        public bool IsConfirmingCancel { get; private set; }
        public async ValueTask<PlatformResult> StartAsync(InteractionRecordingKind kind, CancellationToken cancellationToken = default)
        {
            if (StartGate is { } gate) await gate.Task;
            IsActive = true;
            return PlatformResult.Success();
        }
        public ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            IsActive = IsConfirmingCancel = false;
            return ValueTask.FromResult(new InteractionStopOutcome(PlatformResult.Success()));
        }
        public ValueTask CancelAsync(CancellationToken cancellationToken = default)
        {
            Cancelled = true;
            IsActive = IsConfirmingCancel = false;
            return ValueTask.CompletedTask;
        }
        public ValueTask<bool> RequestCancelAsync(CancellationToken cancellationToken = default)
        {
            IsConfirmingCancel = true;
            return ValueTask.FromResult(false);
        }
        public void DismissCancelConfirmation() => IsConfirmingCancel = false;
    }
}
