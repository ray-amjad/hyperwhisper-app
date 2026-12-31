using System.Diagnostics;
using System.Globalization;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

static class OnboardingFlowTests
{
    private static readonly AudioInputDevice Microphone = new("mic-1", "Test microphone", true);
    private static readonly AudioInputDevice Second = new("mic-2", "Second microphone", false);

    private static LinuxOnboardingViewModel Create(FakeOnboardingBackend backend, List<bool>? decisions = null,
        AudioInputDevice[]? devices = null, Action<AudioInputDevice?>? select = null, bool capture = true,
        Func<string, string>? text = null, Action? cancelTrial = null) => new(
            Permissions(new(capture, true, true, true)), backend, devices ?? [Microphone], (devices ?? [Microphone]).FirstOrDefault(),
            skipped => { decisions?.Add(skipped); return true; }, select ?? (_ => { }), text ?? (key => key),
            cancelTrial: cancelTrial);

    private static LinuxOnboardingPermissionsViewModel Permissions(LinuxOnboardingCapabilities now,
        Func<LinuxOnboardingCapabilities>? check = null, List<string>? copied = null, Action? sound = null,
        Func<string, string>? text = null) => new(now, new(check ?? (() => now),
            command => { copied?.Add(command); return Task.FromResult(copied is not null); }, sound), "Ctrl + Space", text ?? (key => key));

    public static async Task PermissionsCanBeFixed()
    {
        using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        var now = new LinuxOnboardingCapabilities(false, true, false, false, EvdevErrorCodes.PermissionDenied);
        List<string> copied = [];
        var opened = 0;
        var permissions = Permissions(now, () => now, copied, () => opened++, key => strings.GetRequired(key));
        var onboarding = new LinuxOnboardingViewModel(permissions, new FakeOnboardingBackend(), [Microphone], Microphone,
            _ => true, _ => { }, key => key);
        onboarding.Show();
        await onboarding.NextAsync();
        Check(onboarding.IsPermissions && onboarding.CanGoNext, "a missing permission locked the step");
        permissions.OpenSoundSettingsCommand.Execute(null);
        Check(permissions.ShowsSoundSettings && opened == 1, "the sound settings button did nothing");
        Check(permissions.ShortcutState == "Shortcut not registered" && permissions.DeliveryState == "Copied to clipboard",
            "a missing permission read as present");

        // The command shown alone is the one the sentence names, for each step that has one.
        foreach (var step in (string[])[EvdevErrorCodes.PermissionRules, EvdevErrorCodes.PermissionDenied])
        {
            now = now with { MissingInputStep = step };
            permissions.CheckAgain();
            Check(permissions.FixCommand is { } command && permissions.FixText!.Contains(command), $"{step} shows another command");
        }
        await permissions.CopyFixAsync();
        Check(permissions.IsCopied && copied.SequenceEqual(["sudo usermod -aG hyperwhisper-input $USER"]), "the command was not copied");

        now = now with { MissingInputStep = EvdevErrorCodes.PermissionRelogin };
        onboarding.WindowActivated();
        Check(permissions.HasFix && !permissions.HasFixCommand && !permissions.IsCopied, "logging in again was given a command");
        // A paste goes through the clipboard too, so the input group alone delivers nothing.
        now = new(true, false, true, true);
        onboarding.WindowActivated();
        Check(permissions is { IsPasteReady: false, IsClipboardOnly: false, AllReady: false }
            && permissions.DeliveryState == "Could not copy to the clipboard.", $"with no clipboard the text delivery reads {permissions.DeliveryState}");
        now = new(true, true, true, true);
        onboarding.WindowActivated();
        Check(permissions is { AllReady: true, HasFix: false, ShowsSoundSettings: false } && !onboarding.HasNoMicrophone,
            "a fixed permission still reads as missing");

        ProcessStartInfo? Sound(string? desktop, params string[] installed) =>
            LinuxSoundSettings.Choose(desktop, name => installed.Contains(name) ? "/usr/bin/" + name : null);
        Check(Sound("ubuntu:GNOME", "gnome-control-center", "pavucontrol") is { FileName: "/usr/bin/gnome-control-center" } gnome
            && gnome.ArgumentList.SequenceEqual(["sound"]), "GNOME does not open its sound page");
        Check(Sound("KDE", "systemsettings")?.ArgumentList.Single() == "kcm_pulseaudio", "KDE does not open its sound page");
        Check(Sound("Hyprland", "pavucontrol")?.FileName == "/usr/bin/pavucontrol" && Sound("Hyprland") is null && Sound(null) is null,
            "a desktop with no sound page has no mixer, or a dead button");
    }

    private static async Task GoTo(LinuxOnboardingViewModel onboarding, LinuxOnboardingStep step)
    {
        for (var tries = 0; onboarding.Step != step && tries < 10; tries++) await onboarding.NextAsync();
        Check(onboarding.Step == step, $"setup stopped at {onboarding.Step} on the way to {step}");
    }

    public static async Task StepsAndDecision()
    {
        var backend = new FakeOnboardingBackend();
        var decisions = new List<bool>();
        AudioInputDevice? selected = Microphone;
        var onboarding = Create(backend, decisions, [Microphone, Second], value => selected = value);
        onboarding.Show();
        Check(onboarding.IsVisible && onboarding.IsWelcome && !onboarding.CanGoBack, "setup did not start at welcome");
        await GoTo(onboarding, LinuxOnboardingStep.Source);
        Check(!onboarding.CanGoNext, "setup went on with no source chosen");
        await onboarding.NextAsync();
        Check(onboarding.IsSource, "Continue ran while it was off");

        onboarding.Setup.IsCloud = true;
        await GoTo(onboarding, LinuxOnboardingStep.Setup);
        Check(!onboarding.CanGoNext, "setup went on with no working source");
        onboarding.Setup.AccountKey = "HW-1234-5678";
        await onboarding.Setup.ActivateAsync();
        Check(onboarding.CanGoNext, "an active account did not open Continue");

        // A write that failed keeps the step, says so, and does not claim the source is set.
        backend.ApplyResult = LinuxOnboardingApplyResult.SaveFailed;
        await onboarding.NextAsync();
        Check(onboarding.IsSetup && onboarding.SourceError == "onboarding.apply.mode.failed", "a failed save went on");
        backend.ApplyResult = LinuxOnboardingApplyResult.NotReady;
        await onboarding.NextAsync();
        Check(onboarding.IsSetup && onboarding.SourceError == "linux.onboarding.provider.unavailable.cloud",
            "a source that stopped working went on");
        backend.ApplyResult = LinuxOnboardingApplyResult.Applied;
        await onboarding.NextAsync();
        Check(onboarding.IsMicrophone && !onboarding.HasSourceError, "a saved source did not go on");

        // Back and on again with the same source writes nothing; another source is written.
        backend.Calls.Clear();
        onboarding.Back();
        await onboarding.NextAsync();
        Check(!backend.Calls.Contains("apply Cloud"), "an unchanged source was written again");
        onboarding.Back(); onboarding.Back();
        backend.Installed.Add("base");
        onboarding.Setup.IsOnDevice = true;
        Check(!onboarding.IsSourceReady, "a new source counted as set before it was written");
        await GoTo(onboarding, LinuxOnboardingStep.Microphone);
        Check(backend.Calls.Contains("apply OnDevice"), "the changed source was not written");

        onboarding.SelectedDevice = Second;
        await GoTo(onboarding, LinuxOnboardingStep.Test);
        Check(onboarding.IsTestReady && onboarding.ContinueLabel == "linux.onboarding.continue", "the trial step is not ready");
        await onboarding.NextAsync();
        Check(onboarding.IsVisible && onboarding.IsDone && decisions.Count == 0
            && onboarding.ContinueLabel == "linux.onboarding.finish", "setup closed without its summary");
        await onboarding.NextAsync();
        Check(!onboarding.IsVisible && decisions.SequenceEqual([false]), "Finish was not saved");
        Check(selected?.Id == "mic-2" && !backend.Calls.Contains("roll back"), "Finish lost a choice");

        // Skip undoes first, then saves the decision, from any step.
        backend = new FakeOnboardingBackend();
        var skipping = Create(backend, decisions);
        skipping.Show();
        await GoTo(skipping, LinuxOnboardingStep.Source);
        await skipping.SkipAsync();
        Check(!skipping.IsVisible && decisions.SequenceEqual([false, true]), "Skip was not saved");
        Check(backend.Calls.SequenceEqual(["cancel download", "roll back"]), "Skip did not put things back");
    }

    public static async Task TestLineFollowsTheGate()
    {
        using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        var cloudBlocked = strings.GetRequired("linux.onboarding.provider.unavailable.cloud");
        var localBlocked = strings.GetRequired("linux.onboarding.provider.unavailable");
        var captureBlocked = strings.GetRequired("linux.onboarding.test.blocked.capture");
        var deviceBlocked = strings.GetRequired("linux.onboarding.test.blocked.device");
        var backend = new FakeOnboardingBackend();
        backend.SetCloud(true, null);
        var onboarding = Create(backend, devices: [], text: key => strings.GetRequired(key));
        // Nothing here re-reads a property when PropertyChanged fires, so stand in for the binding.
        var painted = onboarding.TestBlocker;
        onboarding.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LinuxOnboardingViewModel.TestBlocker)) painted = onboarding.TestBlocker;
        };
        onboarding.Show();
        Check(painted == cloudBlocked, "with no source the line did not name the source first");
        onboarding.Setup.IsOnDevice = true;
        Check(painted == localBlocked, "a local source was told to add a key");
        onboarding.Setup.IsCloud = true;
        await GoTo(onboarding, LinuxOnboardingStep.Test);
        Check(!onboarding.IsTestReady && painted == deviceBlocked, "with no microphone the line did not name it");
        onboarding.SetDevices([Microphone], Microphone);
        Check(onboarding.IsTestReady && painted is null, "an open gate still showed a blocker");

        // The answer of a real trial outlives a gate that shuts and opens again.
        onboarding.CompleteTrial(PortableTranscriptionResult.Success("it works", "Test"));
        backend.SetCloud(false, null);
        Check(!onboarding.IsTestReady && painted == cloudBlocked, "a shut gate did not name its reason");
        backend.SetCloud(true, null);
        onboarding.SelectedDevice = Second;
        Check(painted is null && onboarding.Trial.Body == "it works", "the answer of the last trial was lost");

        var noCapture = Create(new FakeOnboardingBackend(), devices: [], capture: false, text: key => strings.GetRequired(key));
        Check(noCapture.TestBlocker == captureBlocked && noCapture.HasNoMicrophone, "missing capture was not named first");
    }

    public static async Task SummaryNamesTheChoices()
    {
        using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        var backend = new FakeOnboardingBackend();
        backend.SetCloud(true, "120.0");
        backend.Installed.Add("base");
        backend.Keys["openai"] = "saved";
        var tray = false;
        var onboarding = new LinuxOnboardingViewModel(Permissions(new(true, true, true, true)), backend, [], null,
            _ => true, _ => { }, key => strings.GetRequired(key), hasTray: () => tray);
        // A bound row reads its value again only when it is told to, so stand in for the binding.
        string? source = null, microphone = null;
        onboarding.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LinuxOnboardingViewModel.SourceSummary)) source = onboarding.SourceSummary;
            if (args.PropertyName == nameof(LinuxOnboardingViewModel.MicrophoneSummary)) microphone = onboarding.MicrophoneSummary;
        };
        onboarding.Show();
        onboarding.Setup.IsCloud = true;
        await GoTo(onboarding, LinuxOnboardingStep.Done);
        Check(source == "HyperWhisper Cloud · 120.0 credits", $"the account row reads {source}");
        Check(microphone == "None connected" && !onboarding.HasTray, $"with no microphone and no tray: {microphone}");

        tray = true;
        onboarding.SetDevices([Microphone], Microphone);
        while (!onboarding.IsSource) onboarding.Back();
        onboarding.Setup.IsOnDevice = true;
        await GoTo(onboarding, LinuxOnboardingStep.Done);
        Check(source == "Base · on this PC" && microphone == "Test microphone" && onboarding.HasTray, $"the model row reads {source}, {microphone}");
        while (!onboarding.IsSource) onboarding.Back();
        onboarding.Setup.IsOwnKey = true;
        await GoTo(onboarding, LinuxOnboardingStep.Done);
        Check(source == "OpenAI · your own key", $"the own-key row reads {source}");
        backend.SetCloud(true, null);
        while (!onboarding.IsSource) onboarding.Back();
        onboarding.Setup.IsCloud = true;
        await GoTo(onboarding, LinuxOnboardingStep.Done);
        Check(source == "HyperWhisper Cloud", $"an unknown balance reads {source}");
    }

    public static async Task TrialShowsItsText()
    {
        using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        var backend = new FakeOnboardingBackend();
        backend.SetCloud(true, null);
        var cancelled = 0;
        var onboarding = Create(backend, text: key => strings.GetRequired(key), cancelTrial: () => cancelled++);
        var trial = onboarding.Trial;
        onboarding.Show();
        onboarding.Setup.IsCloud = true;
        await GoTo(onboarding, LinuxOnboardingStep.Microphone);
        // The shortcut works on every step; only the trial step shows its text.
        onboarding.RecorderChanged("Recording");
        onboarding.CompleteTrial(PortableTranscriptionResult.Success("elsewhere", "Test"));
        Check(!onboarding.IsTrialOpen && !trial.IsRecording && !trial.HasResult, "a recording of another step became the trial");
        await onboarding.NextAsync();
        Check(onboarding.IsTrialOpen && trial.ButtonLabel == "Record" && trial.Body.StartsWith("Nothing yet."), "the trial does not start empty");

        onboarding.RecorderChanged("Recording");
        Check(trial.ButtonLabel == "Stop Recording" && trial.Heading == "Speak now..." && trial.Body == "Listening", "a recording does not show");
        onboarding.RecorderChanged("Stopping");
        onboarding.RecorderChanged("Transcribing");
        Check(trial.IsTranscribing && trial.Body == "Transcribing the test recording…", "the wait does not show");
        onboarding.CompleteTrial(PortableTranscriptionResult.Success(" One two\n three. ", "Test"));
        onboarding.RecorderChanged("Completed");
        Check(trial.HasResult && trial.Body == "One two\n three." && trial.Meta == "Words: 3 · Test microphone"
            && trial.Heading == "What came back" && trial.ButtonLabel == "Record again", $"the text is not shown: {trial.Body} / {trial.Meta}");

        onboarding.RecorderChanged("Recording");
        onboarding.RecorderChanged("Transcribing");
        Check(!trial.HasResult, "the old text stayed beside a new recording");
        onboarding.CompleteTrial(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "raw")
            with { WorkflowErrorCode = "workflow.no_speech" });
        onboarding.RecorderChanged("Failed");
        Check(trial is { HasError: true, HasResult: false, Meta: null } && trial.Body == "No speech detected in the recording."
            && trial.Heading == "Error", "silence is not named");
        onboarding.CompleteTrial(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "The key was refused."));
        Check(trial.Body == "The key was refused.", "the reason of a failure is not shown");

        // A cancelled trial is neither an answer nor an error.
        onboarding.RecorderChanged("Recording");
        onboarding.CompleteTrial(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.Cancelled, "x"));
        onboarding.RecorderChanged("Cancelled");
        Check(!trial.HasError && !trial.HasResult && cancelled == 0, "a cancel reads as a fault");

        // Leaving the step stops its recording and forgets its text, whichever way the user leaves.
        onboarding.RecorderChanged("Recording");
        onboarding.Back();
        Check(cancelled == 1 && !trial.IsRecording, "Back left the trial recording");
        await onboarding.NextAsync();
        onboarding.CompleteTrial(PortableTranscriptionResult.Success("again", "Test"));
        onboarding.Back();
        await onboarding.NextAsync();
        Check(cancelled == 1 && !trial.HasResult, "an old text is back on the step, or nothing was cancelled twice");
        onboarding.RecorderChanged("Transcribing");
        await onboarding.SkipAsync();
        Check(cancelled == 2 && !onboarding.IsTrialOpen, "Skip left the trial running");
    }

    public static Task LateMicrophones()
    {
        AudioInputDevice? picked = null;
        var onboarding = Create(new FakeOnboardingBackend(), devices: [], select: value => picked = value);
        var changed = new List<string?>();
        onboarding.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        Check(onboarding.HasNoMicrophone, "an empty list did not report a missing microphone");
        onboarding.SetDevices([Microphone], Microphone);
        Check(onboarding.Devices.Count == 1 && !onboarding.HasNoMicrophone && onboarding.SelectedDevice?.Id == "mic-1",
            "a late microphone never reached the picker");
        Check(changed.Contains(nameof(LinuxOnboardingViewModel.HasNoMicrophone)), "the warning stays beside a filled picker");

        onboarding.SelectedDevice = Second;
        picked = null;
        onboarding.SetDevices([Microphone, Second], Microphone);
        Check(onboarding.SelectedDevice?.Id == "mic-2" && picked is null, "a refill overwrote the user's choice");
        onboarding.SetDevices([], null);
        Check(onboarding.HasNoMicrophone && onboarding.SelectedDevice is null, "an unplugged microphone stayed selected");
        return Task.CompletedTask;
    }

    public static async Task MeterFollowsTheStep()
    {
        var time = new ManualTime();
        var captures = new List<FakeCapture>();
        var device = "mic-1";
        var later = new Queue<Action>();
        var free = true;
        using var test = new MicrophoneLevelTestViewModel(
            () => { captures.Add(new()); return captures[^1]; }, () => device, time);
        var backend = new FakeOnboardingBackend();
        backend.SetCloud(true, null);
        var onboarding = new LinuxOnboardingViewModel(Permissions(new(true, true, true, true)), backend, [Microphone, Second],
            Microphone, _ => true, value => device = value!.Id, key => key, new(test, () => free, later.Enqueue));
        onboarding.Show();
        onboarding.Setup.IsCloud = true;
        await GoTo(onboarding, LinuxOnboardingStep.Setup);
        Check(captures.Count == 0, "the microphone opened before its step");
        await onboarding.NextAsync();
        Check(captures is [{ Device: "mic-1", IsCapturing: true }] && test.IsTesting, "the microphone step does not listen");
        captures[0].Raise(0.1f);
        Check(onboarding.Meter!.Test.Level > 0.5, "speech does not move the level");

        // The test ends itself after ten seconds; the step is still open, so it goes on.
        time.Fire();
        RunLater();
        Check(captures.Count == 2 && captures[1].IsCapturing && !captures[0].IsCapturing, "the level stopped after ten seconds");
        // Not beside a recording, and again once that has ended.
        free = false;
        time.Fire();
        RunLater();
        Check(captures.Count == 2 && !test.IsTesting, "the level opened the microphone beside a recording");
        free = true;
        onboarding.WindowActivated();
        Check(captures.Count == 3, "the level did not come back");
        // A microphone that went away says so and is not opened again and again.
        captures[2].End();
        RunLater();
        Check(captures.Count == 3 && test.HasError, "a lost microphone was opened again, or was not named");
        onboarding.SelectedDevice = Second;
        Check(captures.Count == 4 && captures[3].Device == "mic-2" && !test.HasError, "another microphone is not listened to");

        await onboarding.NextAsync();
        RunLater();
        Check(!captures[3].IsCapturing && captures.Count == 4, "the microphone stayed open after its step");
        onboarding.Back();
        await onboarding.SkipAsync();
        RunLater();
        Check(captures.Count == 5 && !captures[4].IsCapturing, "the microphone stayed open after setup closed");

        void RunLater() { while (later.TryDequeue(out var action)) action(); }
    }

    private sealed class ManualTime : TimeProvider
    {
        private TimerCallback? _callback;
        public void Fire() => _callback?.Invoke(null);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return new Timer();
        }
        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeCapture : IStreamingAudioCapture
    {
        public event EventHandler<ReadOnlyMemory<byte>>? AudioChunkAvailable { add { } remove { } }
        public event EventHandler<float>? AudioLevelChanged;
        public event EventHandler<PlatformError?>? CaptureStopped;
        public string? Device { get; private set; }
        public bool IsCapturing { get; private set; }
        public TimeSpan Duration => TimeSpan.Zero;
        public PlatformResult Start(AudioRecordingOptions options)
        {
            (Device, IsCapturing) = (options.DeviceId, true);
            return PlatformResult.Success();
        }
        public void Raise(float level) => AudioLevelChanged?.Invoke(this, level);
        public void End() => CaptureStopped?.Invoke(this, null);
        public void Stop() => IsCapturing = false;
        public void Dispose() => IsCapturing = false;
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
