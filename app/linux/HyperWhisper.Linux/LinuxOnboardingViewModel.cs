using System.Collections.ObjectModel;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;

namespace HyperWhisper.Linux;

internal enum LinuxOnboardingStep { Welcome, Capabilities, Provider, Microphone, Test }

internal sealed record LinuxOnboardingCapabilities(
    bool AudioCapture,
    bool Clipboard,
    bool UInput,
    bool GlobalShortcuts,
    bool DesktopPortal,
    bool LocalWhisper,
    bool LocalParakeet);

internal sealed class LinuxOnboardingViewModel : ViewModelBase
{
    private readonly Func<bool, bool> _persistDecision;
    private readonly Action<Mode?> _selectMode;
    private readonly Action<AudioInputDevice?> _selectDevice;
    private readonly Func<string, string> _text;
    private LinuxOnboardingStep _step;
    private bool _isVisible;
    private bool _testSucceeded;
    private bool _selectedModeAvailable;
    private string _testStatus;
    private Mode? _selectedMode;
    private AudioInputDevice? _selectedDevice;

    public LinuxOnboardingViewModel(
        LinuxOnboardingCapabilities capabilities,
        IEnumerable<Mode> modes,
        Mode? selectedMode,
        IEnumerable<AudioInputDevice> devices,
        AudioInputDevice? selectedDevice,
        bool selectedModeAvailable,
        Func<bool, bool> persistDecision,
        Action<Mode?> selectMode,
        Action<AudioInputDevice?> selectDevice,
        Func<string, string> text)
    {
        Capabilities = capabilities;
        Modes = new(modes);
        Devices = new(devices);
        _selectedMode = selectedMode ?? Modes.FirstOrDefault();
        // #2408: with nothing selected yet, the automatic pick, never a virtual OS default.
        _selectedDevice = selectedDevice ?? MicrophoneSelection.AutomaticPick(Devices);
        _selectedModeAvailable = selectedModeAvailable;
        _persistDecision = persistDecision;
        _selectMode = selectMode;
        _selectDevice = selectDevice;
        _text = text;
        // The resting state of the status line, and the only place the not-started string is named.
        // Not string.Empty: with the gate open and no test yet run this seed IS what the user reads,
        // so an empty seed leaves the Test step's only explanation blank.
        _testStatus = text("linux.onboarding.test.not_started");
    }

    public LinuxOnboardingCapabilities Capabilities { get; }
    public ObservableCollection<Mode> Modes { get; }
    public ObservableCollection<AudioInputDevice> Devices { get; }
    public bool IsVisible { get => _isVisible; private set => Set(ref _isVisible, value); }
    public LinuxOnboardingStep Step { get => _step; private set { if (Set(ref _step, value)) NotifyStep(); } }
    public bool IsWelcome => Step == LinuxOnboardingStep.Welcome;
    public bool IsCapabilities => Step == LinuxOnboardingStep.Capabilities;
    public bool IsProvider => Step == LinuxOnboardingStep.Provider;
    public bool IsMicrophone => Step == LinuxOnboardingStep.Microphone;
    public bool IsTest => Step == LinuxOnboardingStep.Test;
    public bool CanGoBack => Step != LinuxOnboardingStep.Welcome;
    // Warning: onboarding must never be a dead end.
    //
    // Every seeded mode is a HyperWhisper Cloud mode, and none of them has a credential on a fresh
    // install, so `IsSelectedModeAvailable` was false for all 6 and the Provider step disabled its
    // own Continue for good. The step offers no way to enter a key, so the only exit from the flow
    // was "Skip setup". Gating the Test step on a test that cannot run moved the same dead end one
    // step later.
    //
    // A step now blocks only on a choice the step itself can make. Readiness is reported by the
    // warning under the mode picker and by the test status line; it does not lock the door.
    public bool CanGoNext => Step switch
    {
        LinuxOnboardingStep.Provider => SelectedMode is not null,
        // An empty device list is the same dead end one step later: a desktop where the input
        // service exposes no source has nothing to choose, and there is no picker entry to make
        // one. The warning under the picker already says so.
        LinuxOnboardingStep.Microphone => SelectedDevice is not null || Devices.Count == 0,
        _ => true,
    };
    public bool IsTestReady => Capabilities.AudioCapture && SelectedMode is not null && SelectedDevice is not null && IsSelectedModeAvailable;
    public bool IsSelectedModeAvailable => SelectedMode is not null && _selectedModeAvailable;

    /// <summary>
    /// "Continue" on every step but the last, "Finish" on the last. One key read "Continue /
    /// Finish" on all 5, which is developer shorthand on the first screen a Linux user sees.
    /// </summary>
    public string ContinueLabel => _text(IsTest ? "linux.onboarding.finish" : "linux.onboarding.continue");

    /// <summary>
    /// The blocker depends on the provider type: a cloud mode needs a key, a local mode needs a
    /// downloaded engine. One string named the local engine for both, so a cloud mode — which is
    /// every seeded mode — was told to fix a subsystem it does not use.
    /// </summary>
    /// <summary>
    /// The microphone warning was gated on the capability probe alone, so a desktop whose input
    /// service is running but exposes no source showed an empty picker and no explanation at all.
    /// </summary>
    public bool HasNoMicrophone => !Capabilities.AudioCapture || Devices.Count == 0;

    public string UnavailableMessage => _text(
        string.Equals(SelectedMode?.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)
            ? "linux.onboarding.provider.unavailable.cloud"
            : "linux.onboarding.provider.unavailable");
    /// <summary>
    /// Warning: nothing reads this. Its last reader was <c>CanGoNext</c>'s
    /// <c>Test =&gt; IsTestReady &amp;&amp; TestSucceeded</c> arm, removed in 7a24b379 (#482) when the Test
    /// step stopped being a gate — so a wrong value here has no symptom and fails no test.
    ///
    /// Retiring it is a SMALL change, and this doc used to claim otherwise. It reaches the five
    /// writes below, the <c>succeeded</c> parameter of <see cref="SetTestStatus"/>, and exactly ONE
    /// caller that passes that argument: MainWindow.axaml.cs:797, the saved-transcript handler. The
    /// other three <c>SetTestStatus</c> calls there (:783 transcribing, :789 recording, :793 failed)
    /// pass no <c>succeeded:</c> at all. It is left standing only because deleting state is not what
    /// issue #671 asked for — #671 is about the status LINE. Retire it under its own issue, and do
    /// not give it a reader in the meantime.
    /// </summary>
    public bool TestSucceeded { get => _testSucceeded; private set => Set(ref _testSucceeded, value); }
    /// <summary>
    /// The status line follows the gate, not the click. The Test step's only button binds
    /// <see cref="IsTestReady"/>, so on a fresh install — every seeded mode is a cloud mode with no
    /// credential — it is disabled while this line still read "Ready for a test dictation." The
    /// string that explains the block was written only inside that disabled button's own Click
    /// handler, so it could never run. The gate owns that string now; no caller writes it.
    /// </summary>
    /// <remarks>
    /// Warning: exactly TWO inputs decide this line — the gate, and the last message the app stored.
    /// Keep it at two. "The gate" is the whole of <see cref="IsTestReady"/>: while it is shut the line
    /// names which of its conjuncts is false (<see cref="TestBlocker"/>), and every one of those
    /// conjuncts — <see cref="SelectedMode"/>, <see cref="SelectedDevice"/>, the stored availability
    /// flag, and <see cref="Capabilities"/>, which never changes — moves only through
    /// <see cref="NotifyReadiness"/>. The gate's own state is one input, not four.
    ///
    /// Notification rides on <c>Set</c>, which is silent when the stored string is unchanged. That
    /// is only sound because an unchanged store cannot change what is rendered: the stored message
    /// is rendered verbatim while the gate is open, and is not rendered at all while it is shut.
    /// Every move of the gate — including a move from one false conjunct to another — goes through
    /// <see cref="NotifyReadiness"/>, which raises this property beside <see cref="IsTestReady"/>.
    /// A THIRD input — an "a test was attempted" flag, say — would change the rendered line while the stored string stood still, and the line would go stale
    /// with no PropertyChanged at all; add one and the notification must stop riding on <c>Set</c>.
    ///
    /// The stored message therefore outlives a gate that shuts and reopens. That is deliberate: the
    /// transcription-saved handler is wired for the whole app, so a test that really ran can land
    /// while an awaited readiness lookup has the gate momentarily shut, and its result must not be
    /// thrown away.
    ///
    /// A selection change leaves the message alone for the same reason, and that choice has a real
    /// cost. Warning: do not read the old justification here — "the recorder is still running" — as
    /// a statement of fact. It is only SOMETIMES true, and this view model cannot tell which time it
    /// is in: it never observes recorder state. Nothing on the selection path stops the recorder
    /// (<c>TranscriptionWorkflow.SelectDevice</c> only reassigns the device id), so clearing the
    /// message would relabel a live recording "Ready for a test dictation." and would also discard a
    /// result that landed while the gate was shut. Keeping it puts the opposite fault on screen:
    /// after a test that COMPLETED, the line can still read "Test dictation succeeded and was saved
    /// to History." for a microphone that was never tested. Keeping it is the lesser fault, not a
    /// correct one — a relabelled recording invites a click that stops the test the user just
    /// started, while a stale result misreports and nothing more. Telling the two cases apart needs
    /// this view model to follow recorder state, which is larger than issue #671 and wants its own
    /// issue.
    /// </remarks>
    public string TestStatus
    {
        get => IsTestReady ? _testStatus : TestBlocker;
        private set => Set(ref _testStatus, value);
    }
    /// <summary>
    /// The line a shut gate renders: the FIRST conjunct of <see cref="IsTestReady"/> that is false,
    /// read in the gate's own order. One string used to cover all four, so a fresh install with a
    /// mode and a microphone chosen was told to choose a mode and a microphone, while the real
    /// blocker — the missing cloud credential — went unnamed (issue #924).
    /// </summary>
    private string TestBlocker =>
        !Capabilities.AudioCapture ? _text("linux.onboarding.test.blocked.capture")
        : SelectedMode is null ? _text("linux.onboarding.test.blocked.mode")
        : SelectedDevice is null ? _text("linux.onboarding.test.blocked.device")
        : UnavailableMessage;
    public Mode? SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (!Set(ref _selectedMode, value)) return;
            _selectedModeAvailable = false;
            TestSucceeded = false;
            _selectMode(value);
            NotifyReadiness();
        }
    }
    public AudioInputDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value)) return;
            TestSucceeded = false;
            _selectDevice(value);
            NotifyReadiness();
        }
    }

    public void Show() { Step = LinuxOnboardingStep.Welcome; IsVisible = true; }
    public void Back() { if (Step > LinuxOnboardingStep.Welcome) Step--; }
    public void Next()
    {
        if (!CanGoNext) return;
        if (Step < LinuxOnboardingStep.Test) { Step++; return; }
        Complete(skipped: false);
    }
    public void Skip() => Complete(skipped: true);
    public void SetTestStatus(string status, bool succeeded = false)
    {
        TestStatus = status;
        TestSucceeded = succeeded;
        Notify(nameof(CanGoNext));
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
        if (!keep && Set(ref _selectedDevice, selectedDevice ?? MicrophoneSelection.AutomaticPick(Devices), nameof(SelectedDevice)))
            TestSucceeded = false;
        Notify(nameof(HasNoMicrophone));
        NotifyReadiness();
    }

    public void SetSelectedModeAvailable(bool available)
    {
        _selectedModeAvailable = available;
        if (!available) TestSucceeded = false;
        NotifyReadiness();
    }

    private void Complete(bool skipped)
    {
        if (_persistDecision(skipped)) IsVisible = false;
    }
    private void NotifyStep()
    {
        Notify(nameof(IsWelcome)); Notify(nameof(IsCapabilities)); Notify(nameof(IsProvider));
        Notify(nameof(IsMicrophone)); Notify(nameof(IsTest)); Notify(nameof(CanGoBack)); Notify(nameof(CanGoNext));
        Notify(nameof(ContinueLabel));
    }
    private void NotifyReadiness()
    {
        Notify(nameof(IsSelectedModeAvailable)); Notify(nameof(IsTestReady)); Notify(nameof(CanGoNext));
        Notify(nameof(UnavailableMessage)); Notify(nameof(TestStatus));
    }
}

internal sealed class LinuxOnboardingModeReadiness(
    IProviderCredentialSource credentials,
    ILocalModelReadinessSource localModels,
    IReadOnlyList<ModelCapability>? capabilities = null)
{
    private readonly IProviderCredentialSource _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    private readonly ILocalModelReadinessSource _localModels = localModels ?? throw new ArgumentNullException(nameof(localModels));
    private readonly IReadOnlyList<ModelCapability> _capabilities = capabilities ?? UnifiedModelCatalog.LoadBundled();

    public async ValueTask<bool> IsReadyAsync(Mode mode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mode);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(mode.ProviderType, "local", StringComparison.OrdinalIgnoreCase))
        {
            var parakeet = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);
            var modelId = parakeet
                ? mode.LocalParakeetModel ?? mode.Model ?? "parakeet-v3"
                : mode.ModelType ?? mode.Model ?? "base";
            var provider = parakeet ? "parakeet" : "localWhisper";
            var capability = _capabilities.FirstOrDefault(item =>
                item.Deployment == ModelDeployment.Local
                && item.Workload == ModelWorkload.Voice
                && item.Surface == ModelSurface.BatchTranscription
                && string.Equals(item.ProviderId, provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.ModelId, modelId, StringComparison.Ordinal));
            return capability is not null
                && await _localModels.IsInstalledAsync(capability, cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return false;
        // A cloud mode with no stored provider runs on HyperWhisper Cloud (issue #1709), so it is
        // ready exactly when an explicit "hyperwhisper" mode would be.
        var providerId = NormalizeCloudProvider(SharedCoreBridge.EffectiveModeCloudProvider(mode.CloudProvider));
        // A retired id (whisper-1, gemini-2.5-flash-lite, gemini-3.5-transcribe, ...) is no catalog
        // row, but the mode still dictates: the core sends its successor. Judge the successor.
        var storedModel = mode.CloudTranscriptionModel;
        var resolvedModel = string.IsNullOrWhiteSpace(storedModel)
            ? storedModel
            : SharedCoreBridge.ResolveCloudSttModelAlias(storedModel, mode.CloudProvider);
        var knownProvider = string.Equals(providerId, "hyperwhisper", StringComparison.Ordinal)
            || _capabilities.Any(item => item.Deployment == ModelDeployment.Cloud
                && item.Workload == ModelWorkload.Voice
                && item.Surface == ModelSurface.BatchTranscription
                && string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(storedModel)
                    || string.Equals(item.ModelId, storedModel, StringComparison.Ordinal)
                    || string.Equals(item.ModelId, resolvedModel, StringComparison.Ordinal)));
        if (!knownProvider) return false;
        var credential = await _credentials.GetCredentialAsync(
            UnifiedModelCatalog.CredentialAccountFor(providerId), cancellationToken).ConfigureAwait(false);
        return credential?.IsPresent == true;
    }

    /// <summary>
    /// The provider id a cloud mode's readiness is judged on. The legacy standalone aliases go
    /// through the shared storage fold (issue #601), the same call the Local API, the startup
    /// pass and the Mode editor make, so <c>googlespeech</c> / <c>microsoftazurespeech</c> read
    /// as HyperWhisper Cloud here too; this used to map them to <c>google-chirp</c> /
    /// <c>azure-mai</c>, which no capability matched after catalog v8. The macOS spelling
    /// <c>xai</c> is not a legacy alias in the catalog, so its fold onto <c>grok</c> stays.
    /// </summary>
    internal static string NormalizeCloudProvider(string provider)
    {
        var folded = (SharedCoreBridge.NormalizeCloudProvider(provider.Trim()).Provider ?? string.Empty)
            .Trim().ToLowerInvariant();
        return folded == "xai" ? "grok" : folded;
    }
}
