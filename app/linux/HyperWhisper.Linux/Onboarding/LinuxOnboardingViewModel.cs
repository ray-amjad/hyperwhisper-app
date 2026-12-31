using System.Collections.ObjectModel;
using System.Globalization;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

internal enum LinuxOnboardingStep { Welcome, Permissions, Source, Setup, Microphone, Test, Done }

/// <summary>The first-run setup: which step shows, what may continue, and what is kept or undone.</summary>
internal sealed class LinuxOnboardingViewModel : ViewModelBase
{
    private readonly ILinuxOnboardingBackend _backend;
    private readonly Func<bool, bool> _persistDecision;
    private readonly Action<AudioInputDevice?> _selectDevice;
    private readonly Func<string, string> _text;
    private readonly Action? _cancelTrial;
    private readonly Func<bool>? _hasTray;
    private LinuxOnboardingStep _step;
    private bool _isVisible;
    private bool _isBusy;
    private string? _sourceError;
    private LinuxOnboardingChoice? _applied;
    private AudioInputDevice? _selectedDevice;

    public LinuxOnboardingViewModel(
        LinuxOnboardingPermissionsViewModel permissions,
        ILinuxOnboardingBackend backend,
        IEnumerable<AudioInputDevice> devices,
        AudioInputDevice? selectedDevice,
        Func<bool, bool> persistDecision,
        Action<AudioInputDevice?> selectDevice,
        Func<string, string> text,
        LinuxOnboardingMeter? meter = null,
        Action? cancelTrial = null,
        Func<bool>? hasTray = null)
    {
        Meter = meter;
        _cancelTrial = cancelTrial;
        _hasTray = hasTray;
        Permissions = permissions;
        _backend = backend;
        Setup = new(backend, text);
        Devices = new(devices);
        // #2408: with nothing selected yet, the automatic pick, never a virtual OS default.
        _selectedDevice = selectedDevice ?? MicrophoneSelection.AutomaticPick(Devices);
        _persistDecision = persistDecision;
        _selectDevice = selectDevice;
        _text = text;
        Trial = new(text, () => SelectedDevice?.Name);
        Permissions.Changed += (_, _) => { NotifyMicrophone(); NotifyReadiness(); };
        Setup.Changed += (_, _) => { SourceError = null; NotifyReadiness(); };
    }

    public LinuxOnboardingPermissionsViewModel Permissions { get; }
    private LinuxOnboardingCapabilities Capabilities => Permissions.Capabilities;
    public LinuxOnboardingSetupViewModel Setup { get; }
    public LinuxOnboardingMeter? Meter { get; }
    public LinuxOnboardingTrialViewModel Trial { get; }
    public ObservableCollection<AudioInputDevice> Devices { get; }
    public bool IsVisible { get => _isVisible; private set { if (Set(ref _isVisible, value)) UpdateMeter(); } }
    public LinuxOnboardingStep Step { get => _step; private set { if (Set(ref _step, value)) { NotifyStep(); UpdateMeter(); } } }
    public bool IsWelcome => Step == LinuxOnboardingStep.Welcome;
    public bool IsPermissions => Step == LinuxOnboardingStep.Permissions;
    public bool IsSource => Step == LinuxOnboardingStep.Source;
    public bool IsSetup => Step == LinuxOnboardingStep.Setup;
    public bool IsMicrophone => Step == LinuxOnboardingStep.Microphone;
    public bool IsTest => Step == LinuxOnboardingStep.Test;
    public bool IsDone => Step == LinuxOnboardingStep.Done;
    /// <summary>The mode is being written or put back; no button may start a second change.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) { Notify(nameof(CanGoBack)); Notify(nameof(CanGoNext)); Notify(nameof(CanSkip)); } }
    }
    public bool CanGoBack => Step != LinuxOnboardingStep.Welcome && !IsBusy;
    public bool CanSkip => !IsBusy;

    // Warning: onboarding must never be a dead end.
    //
    // A step blocks only on a choice the step itself can make. The setup step may demand a source
    // that works, because it can enter the key or download the model that makes it work. A missing
    // microphone or desktop permission is reported and never locks the door.
    public bool CanGoNext => !IsBusy && Step switch
    {
        LinuxOnboardingStep.Source => Setup.Source is not null,
        LinuxOnboardingStep.Setup => Setup.IsReady,
        // An empty device list has nothing to choose, and there is no picker entry to make one.
        LinuxOnboardingStep.Microphone => SelectedDevice is not null || Devices.Count == 0,
        _ => true,
    };

    /// <summary>The default mode runs on the source the setup step shows, and that source works.</summary>
    public bool IsSourceReady => _applied is not null && _applied == Setup.Choice;
    public bool IsTestReady => Capabilities.AudioCapture && IsSourceReady && SelectedDevice is not null;

    /// <summary>"Continue" on every step but the last, "Finish" on the last.</summary>
    public string ContinueLabel => _text(IsDone ? "linux.onboarding.finish" : "linux.onboarding.continue");

    /// <summary>Why the setup step could not move on, or null.</summary>
    public string? SourceError { get => _sourceError; private set { if (Set(ref _sourceError, value)) Notify(nameof(HasSourceError)); } }
    public bool HasSourceError => SourceError is not null;

    /// <summary>
    /// True without a capture service and also on a desktop whose input service runs but exposes no
    /// source, which used to show an empty picker and no explanation.
    /// </summary>
    public bool HasNoMicrophone => !Capabilities.AudioCapture || Devices.Count == 0;

    public string MicrophoneTitle => _text(HasNoMicrophone ? "onboarding.mic.title.unavailable" : "onboarding.mic.title");

    /// <summary>A cloud source needs a key and a local one needs a model, so each has its own line.</summary>
    public string UnavailableMessage => _text(
        Setup.Source == LinuxOnboardingSource.OnDevice
            ? "linux.onboarding.provider.unavailable"
            : "linux.onboarding.provider.unavailable.cloud");

    /// <summary>
    /// While the trial cannot run, the first thing in the way (#671, #924); null when it can. Every
    /// move of the gate goes through <see cref="NotifyReadiness"/>, which raises this too.
    /// </summary>
    public string? TestBlocker => IsTestReady ? null : FirstBlocker;

    /// <summary>The FIRST conjunct of <see cref="IsTestReady"/> that is false, in the gate's own order.</summary>
    private string FirstBlocker =>
        !Capabilities.AudioCapture ? _text("linux.onboarding.test.blocked.capture")
        : !IsSourceReady ? UnavailableMessage
        : _text("linux.onboarding.test.blocked.device");

    public AudioInputDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value)) return;
            _selectDevice(value);
            Meter?.Listen();
            NotifyReadiness();
        }
    }

    // ---- the summary at the end -------------------------------------------------------------------

    /// <summary>What turns speech into text now: the model, the account with its balance, or the company.</summary>
    public string SourceSummary
    {
        get
        {
            var cloud = _text("onboarding.source.cloud.title");
            return Setup.Choice switch
            {
                { Source: LinuxOnboardingSource.Cloud } => _backend.CloudCredits is { Length: > 0 } credits
                    ? Format("onboarding.done.summary.cloud", cloud, credits) : cloud,
                { Model: { } model } => Format("onboarding.done.summary.onDevice", model.Name),
                { Provider: { } provider } => Format("onboarding.done.summary.provider", provider.Name),
                _ => string.Empty,
            };
        }
    }

    public string MicrophoneSummary => SelectedDevice?.Name ?? _text("onboarding.done.mic.noneConnected");
    /// <summary>The line about the tray is only true on a desktop that has one.</summary>
    public bool HasTray => _hasTray?.Invoke() == true;

    private string Format(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, _text(key), values);

    public void Show() { Step = LinuxOnboardingStep.Welcome; IsVisible = true; }

    public void Back()
    {
        if (!CanGoBack) return;
        LeaveTrial();
        Step--;
    }

    public async Task NextAsync()
    {
        if (!CanGoNext) return;
        LeaveTrial();
        // The mode is written on the way out of the setup step, so everything after it, the hotkey
        // included, records with the source the user just set up.
        if (IsSetup && !await ApplySourceAsync()) return;
        if (Step < LinuxOnboardingStep.Done)
        {
            Step++;
            if (IsSetup) await Setup.RefreshInstalledModelsAsync();
            return;
        }
        Complete(skipped: false);
    }

    /// <summary>Leaves setup and puts back what it changed (macOS: Set Up Later).</summary>
    public async Task SkipAsync()
    {
        if (!CanSkip) return;
        LeaveTrial();
        IsBusy = true;
        try
        {
            _backend.CancelDownload();
            await _backend.RollBackAsync();
            _applied = null;
            NotifyReadiness();
        }
        finally { IsBusy = false; }
        Complete(skipped: true);
    }

    /// <summary>The user is back, maybe from a terminal or the sound settings.</summary>
    public void WindowActivated()
    {
        if (IsVisible && IsPermissions) Permissions.CheckAgain();
        Meter?.Listen();
    }

    /// <summary>A recording that starts now belongs to the trial step.</summary>
    public bool IsTrialOpen => IsVisible && IsTest;

    /// <summary>The recorder moved. A step that is not the trial only needs its microphone back.</summary>
    public void RecorderChanged(string? workflowState)
    {
        if (IsTrialOpen) Trial.Follow(workflowState);
        Meter?.Listen();
    }

    public void CompleteTrial(PortableTranscriptionResult result)
    {
        if (IsTrialOpen) Trial.Complete(result);
    }

    // Nothing may record on behalf of a step that is gone, and its text is not shown again (macOS).
    private void LeaveTrial()
    {
        if (!IsTrialOpen) return;
        if (Trial.State != LinuxOnboardingTrialState.Idle) _cancelTrial?.Invoke();
        Trial.Clear();
    }

    /// <summary>
    /// Replaces the device list with the one the shell now holds.
    /// </summary>
    /// <remarks>
    /// Warning: the constructor copies the device list, so it is a snapshot of one instant.
    ///
    /// The shell enumerates microphones on a background thread and posts the result to the UI
    /// context, while onboarding is built on the UI context — so the copy is normally taken BEFORE
    /// the first result lands. The microphone step then showed an empty picker and "Microphone
    /// capture is unavailable" on a desktop with a working microphone, for the whole flow, with no
    /// way to recover (issue #626). The shell calls this on every refill.
    /// </remarks>
    public void SetDevices(IEnumerable<AudioInputDevice> devices, AudioInputDevice? selectedDevice)
    {
        ArgumentNullException.ThrowIfNull(devices);
        // Warning: reconcile in place, never Clear-then-refill. The shell calls this on every
        // device snapshot, and clearing would make this step's own picker drop its selection each
        // time. AudioInputDevice is a record, so an unchanged list costs a comparison per device.
        var incoming = devices as IReadOnlyList<AudioInputDevice> ?? [.. devices];
        for (var index = 0; index < incoming.Count; index++)
        {
            if (index >= Devices.Count) Devices.Add(incoming[index]);
            else if (!Equals(Devices[index], incoming[index])) Devices[index] = incoming[index];
        }
        while (Devices.Count > incoming.Count) Devices.RemoveAt(Devices.Count - 1);
        // Keep a choice the user already made. Replace it only when it is gone from the new list.
        var keep = _selectedDevice is not null
            && Devices.Any(item => string.Equals(item.Id, _selectedDevice.Id, StringComparison.Ordinal));
        if (!keep)
            Set(ref _selectedDevice, selectedDevice ?? MicrophoneSelection.AutomaticPick(Devices), nameof(SelectedDevice));
        NotifyMicrophone();
        // The first microphone can arrive while the step is already open.
        if (SelectedDevice is not null) Meter?.Listen();
        NotifyReadiness();
    }

    private async Task<bool> ApplySourceAsync()
    {
        if (Setup.Choice is not { } choice) return false;
        if (choice == _applied) return true;
        IsBusy = true;
        try
        {
            SourceError = null;
            var result = await _backend.ApplyAsync(choice);
            _applied = result == LinuxOnboardingApplyResult.Applied ? choice : null;
            NotifyReadiness();
            if (result == LinuxOnboardingApplyResult.NotReady) SourceError = UnavailableMessage;
            else if (result == LinuxOnboardingApplyResult.SaveFailed) SourceError = _text("onboarding.apply.mode.failed");
            return result == LinuxOnboardingApplyResult.Applied;
        }
        finally { IsBusy = false; }
    }

    private void Complete(bool skipped)
    {
        if (_persistDecision(skipped)) IsVisible = false;
    }

    // The microphone is open only while its step is on screen.
    private void UpdateMeter() => Meter?.SetActive(IsVisible && IsMicrophone);

    private void NotifyMicrophone() { Notify(nameof(HasNoMicrophone)); Notify(nameof(MicrophoneTitle)); }

    private void NotifyStep()
    {
        Notify(nameof(IsWelcome)); Notify(nameof(IsPermissions)); Notify(nameof(IsSource)); Notify(nameof(IsSetup));
        Notify(nameof(IsMicrophone)); Notify(nameof(IsTest)); Notify(nameof(IsDone)); Notify(nameof(CanGoBack)); Notify(nameof(CanGoNext));
        Notify(nameof(ContinueLabel));
        // Every row names a choice made on an earlier step, so arriving here is when they are read.
        Notify(nameof(SourceSummary)); Notify(nameof(MicrophoneSummary)); Notify(nameof(HasTray));
    }

    private void NotifyReadiness()
    {
        Notify(nameof(IsSourceReady)); Notify(nameof(IsTestReady)); Notify(nameof(CanGoNext));
        Notify(nameof(UnavailableMessage)); Notify(nameof(TestBlocker));
    }
}
