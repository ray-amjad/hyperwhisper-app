// MAIN VIEW MODEL
// Central orchestrator for the HyperWhisper Windows application.
// Manages recording, transcription (local + cloud), and UI state.
//
// PROVIDER ROUTING:
// - Local modes: Use TranscriptionService (WhisperNet/GPU)
// - Cloud modes: Use OpenAIWhisperService (or other cloud providers)
//
// The mode.ProviderType field determines which provider is used:
// - "local": GPU-accelerated WhisperNet transcription
// - "cloud": Cloud API transcription (OpenAI, etc.)

using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Models;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.AppShell;
using HyperWhisper.Services.LocalApi;
using HyperWhisper.Services.Transcription;
using HyperWhisper.Utilities;
using HyperWhisper.ViewModels.Base;
using System.Collections.ObjectModel;
using System.Windows.Media;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly AudioDeviceService _deviceService;
    private readonly AudioRecorderService _recorderService;
    private readonly WhisperModelService _modelService;
    private readonly TranscriptionService _transcriptionService;
    private readonly ParakeetModelService _parakeetModelService;
    private readonly ParakeetTranscriptionService _parakeetTranscriptionService;
    private readonly LocalLlmModelService _localLlmModelService;
    private readonly TranscriptionOrchestrator _transcriptionOrchestrator;
    private readonly VocabularyService _vocabularyService;
    private readonly SettingsService _settingsService;
    private readonly StorageService _storageService;
    private readonly KeyboardShortcutService _shortcutService;
    private readonly PushToTalkMonitor _pushToTalkMonitor;
    private SmartPasteService? _pasteService;
    private System.Timers.Timer? _durationTimer;

    /// <summary>The live recording's cap; null once it is stopping. Set only on the UI thread.</summary>
    private volatile RecordingDurationGuard? _durationGuard;
    private CancellationTokenSource? _activeTranscriptionCts;

    private bool _toggleShortcutHeld;
    private bool _isStoppingRecording;
    private bool _isCancellingRecording;
    private Services.ApplicationContext? _capturedApplicationContext;

    // Set before the first await of a start, including context capture and model
    // loading. Notify the tray even when a failed start never sets IsRecording.
    private Mode? _activeRecordingMode;
    private Mode? ActiveRecordingMode
    {
        get => _activeRecordingMode;
        set => SetProperty(ref _activeRecordingMode, value);
    }

    /// <summary>
    /// A recording start that has not opened the microphone yet: it is still capturing
    /// the application context or loading a model (#3018). Null while none is. UI thread only.
    /// </summary>
    private PendingRecordingStart? _pendingRecordingStart;

    /// <summary>The user picked another mode during the running recording.</summary>
    private bool _recordingModeChanged;

    /// <summary>
    /// A dictation's hold on the shared Parakeet daemon (#2839), from the start's model
    /// check to the end of its transcription: a Local API or History Retry reload for
    /// another model waits for it. Null when no Parakeet dictation runs.
    /// </summary>
    private IDisposable? _parakeetRecordingLease;

    private void ReleaseParakeetRecordingLease()
    {
        Interlocked.Exchange(ref _parakeetRecordingLease, null)?.Dispose();
    }

    private sealed class PendingRecordingStart(bool fromPushToTalk)
    {
        /// <summary>Held by the push-to-talk key, so letting go of the key ends it.</summary>
        public bool FromPushToTalk { get; } = fromPushToTalk;

        /// <summary>The user stopped or cancelled before the microphone opened; it must stay closed.</summary>
        public bool Abandoned { get; set; }
    }

    private AudioEnvironmentService.AudioEnvironmentState? _audioEnvironmentState;

    // DEBOUNCE MECHANISM: Track last toggle time to prevent rapid shortcut presses
    // Problem: Users pressing shortcuts rapidly could trigger multiple recording
    // sessions before the first one initializes, causing immediate stop
    // Solution: Ignore toggle requests that come within 1 second of the previous one
    // (1 second is used because recordings shorter than that are unlikely to be useful)
    private DateTime? _lastToggleTime;
    private const int DebounceIntervalMs = 1000;

    // Event handler delegates stored for proper unsubscription in Cleanup()
    private readonly Action<float> _audioLevelHandler;
    private readonly EventHandler<Mode> _modeChangedHandler;
    private readonly EventHandler<Mode> _modeSelectedHandler;
    private readonly EventHandler<ErrorToastEventArgs> _orchestratorWarningHandler;

    public enum NavigationPage { Home, Modes, Vocabulary, ModelLibrary, History, Settings }

    [ObservableProperty] private NavigationPage _currentPage = NavigationPage.Home;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _isTranscribing;
    [ObservableProperty] private bool _isModelLoading;
    [ObservableProperty] private bool _isModelLoaded;
    [ObservableProperty] private TimeSpan _recordingDuration;
    [ObservableProperty] private float _audioLevel;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private Mode? _currentMode;
    [ObservableProperty] private string _modelStatus = "";
    /// <summary>The selected mode runs on a model that is not downloaded. Refreshed with <see cref="ModelStatus"/>.</summary>
    [ObservableProperty] private bool _isSelectedModelMissing;
    /// <summary>
    /// Option A's model label for the status bar: the selected mode's model maker's logo, the
    /// route badge and the hover text. Refreshed with <see cref="ModelStatus"/>.
    /// </summary>
    [ObservableProperty] private HyperWhisper.PortableApplication.TranscriptionLabel? _currentTranscriptionLabel;
    [ObservableProperty] private bool _hasLocalPostProcessingStatus;
    [ObservableProperty] private string _localPostProcessingStatus = "";
    [ObservableProperty] private string _hotkeyText = "Ctrl+Alt";
    [ObservableProperty] private List<AudioDeviceService.AudioDevice> _audioDevices = new();
    [ObservableProperty] private AudioDeviceService.AudioDevice? _selectedAudioDevice;

    // The ONE saved microphone choice (SettingsService.LastSelectedMicrophone)
    // and how it resolved against the connected devices. The tray, onboarding
    // and the Settings picker all read these, and all write through
    // SelectMicrophone, so a change in any shows in the others at once.
    [ObservableProperty] private string? _savedMicrophoneName;
    [ObservableProperty] private string? _defaultAudioDeviceName;
    [ObservableProperty] private bool _isSavedMicrophoneMissing;
    [ObservableProperty] private MicrophoneResolution? _microphoneResolution;

    /// <summary>
    /// Raised on the UI thread just before a recording
    /// opens the microphone, so the Settings "Test" meter can let go of it first.
    /// </summary>
    public event EventHandler? MicrophoneCaptureStarting;
    [ObservableProperty] private List<Mode> _modes = new();
    [ObservableProperty] private Mode? _selectedMode;

    // Getting Started
    [ObservableProperty] private bool _showGettingStarted = true;
    [ObservableProperty] private ObservableCollection<GettingStartedItem> _gettingStartedItems = new();

    // Shortcut Conflicts (inline banner instead of transient toast)
    [ObservableProperty] private bool _hasShortcutConflicts;
    [ObservableProperty] private string _shortcutConflictMessage = "";

    // Low Mic Volume Warning (inline banner on Home page)
    [ObservableProperty] private bool _hasLowMicVolume;
    [ObservableProperty] private string _lowMicVolumeMessage = "";

    // Recent Releases
    [ObservableProperty] private List<AppcastItem>? _recentReleases;
    [ObservableProperty] private bool _isLoadingReleases;
    [ObservableProperty] private string? _releasesError;

    // One-shot request flag observed by ModelLibrary page (mirrors macOS shouldOpenModelLibraryAPIKeys).
    // Set by MainWindow when a credential-error toast's action is clicked; cleared by ModelsSettingsPage.
    [ObservableProperty] private bool _shouldOpenModelLibraryApiKeys;

    private bool _hotkeyBlocked;
    private string _audioDeviceSelectionReason = AudioDeviceSelectionReason.NotSelected;

    // The exact WaveIn device the user last picked in the tray or Settings,
    // for this session only. What is saved is the NAME; this only decides
    // which of several same-named devices records (MicrophoneSelection.FindByName).
    private int? _pickedDeviceNumber;

    partial void OnSelectedAudioDeviceChanged(AudioDeviceService.AudioDevice? value)
    {
        // A direct property write has no known source. All production selection
        // paths use one of the named methods below and replace this value after
        // the generated setter completes, including equal-value assignments.
        _audioDeviceSelectionReason = AudioDeviceSelectionReason.Unknown;

        UpdateMicrophoneKeepWarm();
        CheckMicVolume();
    }

    private void ApplyAudioDeviceSelection(
        AudioDeviceService.AudioDevice? device,
        string reason)
    {
        SelectedAudioDevice = device;
        _audioDeviceSelectionReason = reason;

        var diagnostics = TranscriptionDiagnosticsService.DescribeAudioDeviceSelection(
            SelectedAudioDevice,
            AudioDevices,
            _audioDeviceSelectionReason);

        var message =
            "MainViewModel: Audio device selection " +
            $"(reason={diagnostics.Reason}, selected={SelectedAudioDevice != null}, " +
            $"list_position={diagnostics.SelectedListPosition?.ToString() ?? "unknown"}, " +
            $"device_count={AudioDevices.Count})";

        if (device == null)
            LoggingService.Warn(message);
        else
            LoggingService.Info(message);
    }

    /// <summary>
    /// Prevents concurrent model loads which crash the native whisper.cpp library.
    /// Both AutoLoadModelAsync (startup) and OnSelectedModeChanged (mode switch)
    /// can trigger LoadModelAsync; without this guard they race into
    /// WhisperFactory.FromPath simultaneously causing a native access violation.
    /// </summary>
    private readonly SemaphoreSlim _modelLoadLock = new(1, 1);

    public event EventHandler? ShowOverlayRequested;
    public event EventHandler? HideOverlayRequested;
    /// <summary>
    /// Hide the overlay once it has held its success/copied state this long,
    /// unless it shows something else first (#983).
    /// </summary>
    public event EventHandler<TimeSpan>? HideOverlayAfterHoldRequested;
    public event EventHandler? ShowTranscribingRequested;
    public event EventHandler? ShowSuccessRequested;
    public event EventHandler<string>? ShowStatusRequested;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<ErrorToastEventArgs>? ShowErrorToastRequested;
    public event EventHandler<string>? ShowModeToastRequested;
    public event EventHandler? ShowCopiedRequested;

    // =========================================================================
    // CANCEL RECORDING EVENTS
    // Supports the macOS-style cancel flow:
    // - Escape key pressed during recording triggers cancel
    // - If recording < 15 seconds: cancel immediately
    // - If recording >= 15 seconds: show confirmation dialog
    // =========================================================================
    public event EventHandler? ShowCancelConfirmationRequested;
    public event EventHandler? HideCancelConfirmationRequested;

    // =========================================================================
    // FILE TRANSCRIPTION PROGRESS EVENTS
    // Supports progress UI for file transcription:
    // - ShowFileProgressRequested: Show progress window with file name and cancel handler
    // - HideFileProgressRequested: Dismiss progress window
    // - UpdateFileProgressRequested: Update progress (0.0 to 1.0)
    // =========================================================================
    public event EventHandler<FileTranscriptionProgressEventArgs>? ShowFileProgressRequested;
    public event EventHandler? HideFileProgressRequested;
    public event EventHandler<float>? UpdateFileProgressRequested;

    public MainViewModel()
    {
        _deviceService = new AudioDeviceService();
        _recorderService = new AudioRecorderService(_deviceService)
        {
            SavedMicrophoneName = () => _settingsService.LastSelectedMicrophone
        };
        _modelService = new WhisperModelService();
        // Shared with LocalApiServer via TranscriptionRuntime so the API
        // server sees the same loaded model instance the GUI loads.
        _transcriptionService = TranscriptionRuntime.LocalProvider;
        _parakeetModelService = new ParakeetModelService();
        // Shared with LocalApiServer via TranscriptionRuntime so the API
        // server sees the same loaded model instance the GUI loads.
        _parakeetTranscriptionService = TranscriptionRuntime.ParakeetProvider;
        _localLlmModelService = new LocalLlmModelService();
        _transcriptionOrchestrator = TranscriptionRuntime.Orchestrator;
        _vocabularyService = VocabularyService.Instance;
        _settingsService = SettingsService.Instance;
        _storageService = StorageService.Instance;
        _shortcutService = new KeyboardShortcutService { CanCancel = CanCancelShortcut };
        _pushToTalkMonitor = new PushToTalkMonitor();

        // Initialize handler delegates for proper unsubscription
        _audioLevelHandler = level =>
        {
            AudioLevel = level;
            AudioLevelChanged?.Invoke(this, level);
        };
        _modeChangedHandler = (s, e) => OnModesChanged();
        _modeSelectedHandler = (s, mode) =>
        {
            SelectedMode = Modes.FirstOrDefault(m => m.Id == mode.Id) ?? mode;
            CurrentMode = SelectedMode;
        };
        _orchestratorWarningHandler = (s, args) =>
        {
            // The orchestrator is shared with the Local API server and with the
            // first-run onboarding window via TranscriptionRuntime. Warnings from
            // API-driven calls were returned in the HTTP response, and onboarding
            // renders its own inline — don't pop a toast on top of the user's GUI
            // for something they didn't trigger here.
            if (args is OrchestratorPostProcessingWarningEventArgs tagged
                && tagged.CallSite != TranscriptionCallSite.Gui)
            {
                return;
            }
            ShowErrorToastRequested?.Invoke(this, args);
        };

        _recorderService.AudioLevelChanged += _audioLevelHandler;
        AttachMicSilenceWatcher();
        _transcriptionOrchestrator.PostProcessingWarning += _orchestratorWarningHandler;

        _pushToTalkMonitor.Pressed += OnPushToTalkPressed;
        _pushToTalkMonitor.Released += OnPushToTalkReleased;
        _pushToTalkMonitor.Interfered += OnPushToTalkInterfered;

        ModeService.Instance.ModeChanged += _modeChangedHandler;
        ModeService.Instance.ModeSelected += _modeSelectedHandler;

        HotkeyText = _settingsService.ToggleShortcut.ToDisplayString();

        AttachModelStatusSources();
    }

    // =========================================================================
    // MODEL STATUS SOURCES (#649)
    // The cloud half of the status bar depends on the HyperWhisper Cloud licence
    // and on the BYOK keys, so it has to be recomputed when either changes, with
    // no restart.
    // =========================================================================

    /// <summary>
    /// Test seam: the smoke suite substitutes its own predicate. Null in the app,
    /// which reads <see cref="WindowsLocalApiBackend.CloudAccountKeyPresent"/>, the
    /// predicate the transcription path refuses on with MISSING_API_KEY.
    /// </summary>
    internal Func<bool>? CloudAccountKeyPresentOverride { get; set; }

    /// <summary>Test seam: null in the app, which uses <see cref="ApiKeyService.Instance"/>.</summary>
    internal ApiKeyService? ApiKeyServiceOverride { get; set; }

    private ApiKeyService? _subscribedApiKeyService;

    private ApiKeyService ModelStatusApiKeys => ApiKeyServiceOverride ?? ApiKeyService.Instance;

    /// <summary>Test seam: null in the app, which uses <see cref="CloudProviderHealthService.Instance"/>.</summary>
    internal CloudProviderHealthService? ProviderHealthOverride { get; set; }

    private CloudProviderHealthService? _subscribedProviderHealth;

    private CloudProviderHealthService ModelStatusProviderHealth =>
        ProviderHealthOverride ?? CloudProviderHealthService.Instance;

    private bool CloudAccountKeyPresent() =>
        (CloudAccountKeyPresentOverride ?? WindowsLocalApiBackend.CloudAccountKeyPresent)();

    // =========================================================================
    // DICTATION SEAMS (#2241)
    // The dictation start, stop and cancel path reaches the microphone, the
    // transcription and the paste target only through these, so the smoke suite
    // can drive that whole path with fakes. Its check pins the rule that a mode
    // switch mid-dictation (tray or hotkey) counts for the running recording.
    // All are null in the app.
    // =========================================================================

    internal Func<Mode, Task>? CaptureRecordingContextOverride { get; set; }

    /// <summary>Test seam: null in the app, which records with <see cref="_recorderService"/>.</summary>
    internal IDictationRecorder? DictationRecorderOverride { get; set; }

    /// <summary>
    /// Test seam: receives the audio path and the mode the recording is transcribed
    /// for. Null in the app, which transcribes through the orchestrator.
    /// </summary>
    internal Func<string, Mode, Task<TranscriptionResult>>? TranscribeRecordingOverride { get; set; }

    /// <summary>
    /// Test seam: receives the text auto-paste would deliver. Null in the app, which
    /// pastes through <see cref="DeliverAutoPasteAsync"/>.
    /// </summary>
    internal Func<string, Task<(SmartPasteResult Result, bool LostTranscript)>>? DeliverAutoPasteOverride { get; set; }

    /// <summary>Test seam: null in the app, which asks <see cref="CloudStartBlockFor"/>.</summary>
    internal Func<Mode, CloudStartBlock>? CloudStartBlockOverride { get; set; }

    /// <summary>Test seam: null in the app, which asks Windows for a network connection.</summary>
    internal Func<bool>? IsOnlineOverride { get; set; }

    /// <summary>Test seam: null in the app, which enumerates the input devices again.</summary>
    internal Action? RefreshMicrophonesOverride { get; set; }

    private IDictationRecorder DictationRecorder => DictationRecorderOverride ?? _recorderService;

    internal void AttachModelStatusSources()
    {
        DetachModelStatusSources();
        LicenseManager.Instance.LicenseStatusChanged += OnModelStatusSourceChanged;
        _subscribedApiKeyService = ModelStatusApiKeys;
        _subscribedApiKeyService.ApiKeysChanged += OnModelStatusSourceChanged;
        _subscribedProviderHealth = ModelStatusProviderHealth;
        _subscribedProviderHealth.TranscriptionProviderStatusChanged += OnTranscriptionProviderHealthChanged;
    }

    internal void DetachModelStatusSources()
    {
        LicenseManager.Instance.LicenseStatusChanged -= OnModelStatusSourceChanged;
        if (_subscribedApiKeyService != null)
        {
            _subscribedApiKeyService.ApiKeysChanged -= OnModelStatusSourceChanged;
            _subscribedApiKeyService = null;
        }
        if (_subscribedProviderHealth != null)
        {
            _subscribedProviderHealth.TranscriptionProviderStatusChanged -= OnTranscriptionProviderHealthChanged;
            _subscribedProviderHealth = null;
        }
    }

    /// <summary>
    /// A provider's cached health changed, e.g. the probe after a key save found the
    /// key rejected (#2547). Same UI-thread hop as a licence or key change. Only the
    /// selected mode's provider can change the bar. The last credential verdict
    /// stays available while a re-probe runs.
    /// </summary>
    private void OnTranscriptionProviderHealthChanged(object? sender, CloudTranscriptionProvider provider)
        => RunModelStatusRefreshOnUiThread(() =>
        {
            // On the UI thread, so SelectedMode is read where it is written.
            try
            {
                var mode = SelectedMode;
                if (mode == null || CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider) != provider) return;
            }
            catch (Exception ex)
            {
                LoggingService.Error("MainViewModel: Failed to read the provider health for the model status", ex);
                return;
            }
            RefreshModelStatusSafely();
        });

    /// <summary>
    /// A licence activation/deactivation or a BYOK key save/removal: refresh the
    /// model status on the UI thread. LicenseManager raises from whichever thread
    /// finished the validation, and a fault here must not escape into it.
    /// </summary>
    private void OnModelStatusSourceChanged(object? sender, EventArgs e)
        => RunModelStatusRefreshOnUiThread(RefreshModelStatusSafely);

    private static void RunModelStatusRefreshOnUiThread(Action refresh)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            refresh();
            return;
        }
        if (dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(refresh);
    }

    private void RefreshModelStatusSafely()
    {
        try
        {
            UpdateModelStatus();
        }
        catch (Exception ex)
        {
            LoggingService.Error("MainViewModel: Failed to refresh the model status after a licence or API key change", ex);
        }
    }

    /// <summary>
    /// The name a credential-missing state shows for an own-key mode (#3198): the catalog vendor
    /// display name ("SpaceXAI"), whose key is missing or rejected. Null for every other state and
    /// route, so HyperWhisper Cloud keeps "HyperWhisper Cloud (Not activated)" (#649).
    /// </summary>
    internal static string? OwnKeyCredentialHolder(string statusKey, HyperWhisper.PortableApplication.TranscriptionLabel? label) =>
        statusKey is "status.model.noApiKey" or "status.model.keyInvalid"
        && label is { IsOwnKey: true, VendorName.Length: > 0 }
            ? label.VendorName
            : null;

    /// <summary>
    /// The status-bar key for a cloud mode (#649). The HyperWhisper-Cloud-routed
    /// providers (HyperWhisper Cloud, and the Azure MAI / Google Chirp models it
    /// serves) need the account key the transcription path refuses on with
    /// MISSING_API_KEY; every other provider needs its own BYOK key. Only a
    /// provider that can transcribe right now reads "(Ready)": a BYOK key the
    /// provider rejected (cached health Unauthorized, the Model Library's "Key
    /// invalid") reads "(Key invalid)" (#2547). Every other health keeps the key
    /// check, so an offline or unprobed provider never turns Ready into an error.
    /// </summary>
    internal static string CloudModelStatusKey(
        CloudTranscriptionProvider provider, bool cloudAccountKeyPresent, bool hasApiKey,
        ProviderHealth health)
    {
        if (WindowsLocalApiBackend.UsesCloudAccountKey(provider))
            return cloudAccountKeyPresent ? "status.model.ready" : "status.model.notActivated";

        // None has no key slot; it is not a provider this can judge, so it keeps
        // the old wording rather than inventing a missing key.
        if (provider == CloudTranscriptionProvider.None)
            return "status.model.ready";

        if (!hasApiKey) return "status.model.noApiKey";
        return health == ProviderHealth.Unauthorized ? "status.model.keyInvalid" : "status.model.ready";
    }

    /// <summary>
    /// Starts the foreground HyperWhisper Cloud keepalive ticker. Wired from
    /// <c>MainWindow.Activated</c>; pair with <see cref="StopCloudKeepalive"/>
    /// on <c>MainWindow.Deactivated</c>.
    /// </summary>
    public void StartCloudKeepalive()
        => _transcriptionOrchestrator.StartKeepalive(() => SelectedMode);

    /// <summary>
    /// Stops the foreground HyperWhisper Cloud keepalive ticker.
    /// </summary>
    public void StopCloudKeepalive()
        => _transcriptionOrchestrator.StopKeepalive();

    private void UpdateModelIdleTimeout()
    {
        TimeSpan? timeout = _settingsService.UnloadIdleModels ? TimeSpan.FromMinutes(1) : null;
        _transcriptionService.SetIdleTimeout(timeout);
        _parakeetTranscriptionService.SetIdleTimeout(timeout);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        UpdateModelIdleTimeout();
        RegisterShortcutsFromSettings();
        // After, not before: RegisterShortcutsFromSettings is what refreshes HotkeyText,
        // and the Start Recording badge shows the same chord the status bar does.
        RefreshGettingStartedShortcuts();
        // A shortcut or Push to Talk change can tick the Customize Shortcuts row (#638).
        RefreshGettingStartedProgress();
        UpdateMicrophoneKeepWarm();
    }

    private void RegisterShortcutsFromSettings()
    {
        var shortcuts = new Dictionary<string, Models.KeyboardShortcut>
        {
            { "toggle", _settingsService.ToggleShortcut },
            { "cancel", _settingsService.CancelShortcut },
            { "changeMode", _settingsService.ChangeModeShortcut }
        };

        var pushToTalk = _settingsService.PushToTalk;
        if (pushToTalk is { Mode: PushToTalkMode.Custom, CustomShortcut: { IsMouseShortcut: true } button })
            shortcuts["pushToTalk"] = button;

        _shortcutService.AttachWindowIfNeeded();
        var results = _shortcutService.RegisterShortcuts(shortcuts);

        // Check for failures and set inline conflict banner (persistent, not a transient toast)
        var conflictMessages = new List<string>();
        foreach (var kvp in results)
        {
            if (kvp.Value.IsFailure)
            {
                int win32Error = ShortcutValidationService.ExtractWin32ErrorCode(kvp.Value.Error);
                var shortcut = shortcuts[kvp.Key];
                string userMessage = win32Error == 0 && _shortcutService.FindMouseShortcutOwner(shortcut) is { } owner
                    ? Loc.S("settings.shortcuts.error.duplicate", Loc.S($"settings.shortcuts.{owner}.label"), shortcut.ToDisplayString())
                    : ShortcutValidationService.GetRegistrationErrorMessage(win32Error, shortcut);
                conflictMessages.Add(userMessage);
                LoggingService.Warn($"Shortcut registration failed for '{kvp.Key}': {kvp.Value.Error}");
            }
        }
        HasShortcutConflicts = conflictMessages.Count > 0;
        ShortcutConflictMessage = string.Join("\n", conflictMessages);

        HotkeyText = shortcuts["toggle"].ToDisplayString();
        StatusText = Loc.S("status.ready.withHotkey", HotkeyText);

        _pushToTalkMonitor.Configure(pushToTalk);
        _pushToTalkMonitor.Start();
    }

    public override async Task OnNavigatedToAsync()
    {
        if (IsInitialized) return;
        IsLoading = true;
        try
        {
            RefreshAudioDevices();
            InitializeDeviceChangeMonitoring();
            CheckMicVolume();
            RefreshModes();
            UpdateModelStatus();
            InitializeShortcuts();
            InitializeLocalModelHealthMonitoring();
            _parakeetTranscriptionService.IdleUnloaded = OnModelIdleUnloaded;
            UpdateModelIdleTimeout();
            _pasteService = new SmartPasteService();
            await AutoLoadModelAsync();
            await InitializeGettingStartedAsync();
            _ = LoadRecentReleasesAsync();
            IsInitialized = true;
        }
        finally { IsLoading = false; }
    }

    // =========================================================================
    // AUDIO DEVICE HOT-PLUG MONITORING
    // Automatically refreshes the device list when microphones are
    // plugged in or unplugged. Uses Windows Core Audio API callbacks.
    // =========================================================================

    private void InitializeDeviceChangeMonitoring()
    {
        _deviceService.DevicesChanged += OnAudioDevicesChanged;
        LoggingService.Debug("MainViewModel: Audio device change monitoring initialized");
    }

    /// <summary>
    /// Called when audio devices are added, removed, or changed.
    /// Refreshes the device list and preserves selection if possible.
    ///
    /// THREAD SAFETY:
    /// Device change callbacks come from a COM thread, so we must
    /// dispatch to the UI thread to update observable properties.
    ///
    /// ERROR HANDLING:
    /// - Check if dispatcher is available and not shutting down
    /// - Wrap refresh in try-catch to prevent silent failures
    /// </summary>
    private void OnAudioDevicesChanged(object? sender, EventArgs e)
    {
        // Get dispatcher and verify it's available
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            LoggingService.Debug("MainViewModel: Dispatcher unavailable, skipping device refresh");
            return;
        }

        // Dispatch to UI thread since callback comes from COM thread
        dispatcher.BeginInvoke(() =>
        {
            try
            {
                RefreshAudioDevicesPreservingSelection();
                CheckMicVolume();
            }
            catch (Exception ex)
            {
                LoggingService.Error($"MainViewModel: Failed to refresh audio devices: {ex.Message}", ex);
            }
        });
    }

    /// <summary>
    /// Checks the current default capture device volume and shows a warning
    /// if it's below 25% (matching macOS lowInputVolumeWarningThreshold).
    /// </summary>
    public void CheckMicVolume()
    {
        try
        {
            var micInfo = _recorderService.ReadMicVolume(SelectedAudioDevice?.DeviceNumber ?? -1);
            if (micInfo == null)
            {
                HasLowMicVolume = false;
                return;
            }

            var (volume, deviceName) = micInfo.Value;
            int volumePercent = (int)(volume * 100);

            if (volume < 0.25f)
            {
                HasLowMicVolume = true;
                LowMicVolumeMessage = string.Format(
                    Loc.S("home.microphone.low.message"),
                    deviceName, volumePercent);
                LoggingService.Info($"MainViewModel: Low mic volume detected - {deviceName} at {volumePercent}%");
            }
            else
            {
                HasLowMicVolume = false;
            }
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"MainViewModel: CheckMicVolume failed - {ex.Message}");
            HasLowMicVolume = false;
        }
    }

    [RelayCommand]
    private void DismissLowMicVolume()
    {
        HasLowMicVolume = false;
        LoggingService.Debug("MainViewModel: Low mic volume warning dismissed");
    }

    [RelayCommand]
    private void OpenSoundSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"MainViewModel: Failed to open Sound Settings - {ex.Message}");
        }
    }

    /// <summary>
    /// The transcript reached NO sink: not the focused app, not the clipboard. Say
    /// so, and say where it did land.
    ///
    /// This exists because honouring CopyToClipboard's return value - correct, and
    /// the fix for a "Copied" overlay over text that reached nothing - made the
    /// pre-existing, non-onboarding clipboard failures map to SmartPasteResult
    /// .Failed, which had an empty arm in the batch switch. A wrong overlay became
    /// total silence.
    ///
    /// The batch switch's Failed arm calls it only when SmartPaste recorded
    /// ClipboardSetFailed (#905): Failed has other origins - empty text, and a
    /// TextDeliveryGate refusal that records no outcome - which stay silent, and a
    /// failed Ctrl+V is normalised to CopiedToClipboard before the switch. The
    /// auto-paste-disabled branch calls it for its own refused copy.
    ///
    /// One exception, and it is the round-1 rule this must not undo: while the
    /// onboarding window is up TextDeliveryGate refuses every delivery ON PURPOSE -
    /// the Try It panel shows the transcript itself, and a toast behind an
    /// application-modal window is unreachable anyway. A deliberate refusal is not
    /// a failure to report.
    /// </summary>
    /// <summary>
    /// The rule, split out so the smoke suite can pin it without building a whole
    /// MainViewModel: report a delivery failure unless the delivery was refused on
    /// purpose.
    /// </summary>
    internal static bool ShouldReportUndeliveredTranscript() => !TextDeliveryGate.IsSuppressed;

    /// <summary>
    /// The result the batch switch acts on after an auto-paste (#905). A failed
    /// Ctrl+V (KeystrokeFailed) returns Failed but left the text on the clipboard,
    /// so it is shown as CopiedToClipboard. SmartPaste itself keeps returning
    /// Failed for every other caller.
    /// </summary>
    internal static SmartPasteResult NormalizeAutoPasteResult(SmartPasteResult result, PasteOutcome? outcome) =>
        result == SmartPasteResult.Failed && outcome == PasteOutcome.KeystrokeFailed
            ? SmartPasteResult.CopiedToClipboard
            : result;

    /// <summary>
    /// Whether a batch auto-paste lost the transcript (#905). Only a refused
    /// clipboard write reached no sink. An empty transcript has nothing to lose,
    /// and a TextDeliveryGate refusal records no outcome (null).
    /// </summary>
    internal static bool AutoPasteLostTranscript(PasteOutcome? outcome) =>
        outcome == PasteOutcome.ClipboardSetFailed;

    /// <summary>
    /// The batch flow's auto-paste delivery (#905): one SmartPaste call, the
    /// outcome it recorded, the KeystrokeFailed normalisation, and whether the
    /// transcript reached no sink. Static so the smoke suite drives the same
    /// wiring with a real SmartPasteService. A null service is (Failed, false),
    /// as it was before: there is no outcome to read.
    ///
    /// Async since #1495: SmartPasteAsync first waits (bounded, never blocking
    /// the UI thread) for the stop chord's Shift/Alt/Win keys to come up, so a
    /// fast on-device transcription no longer pastes Ctrl+Alt+V.
    /// </summary>
    internal static async Task<(SmartPasteResult Result, bool LostTranscript)> DeliverAutoPasteAsync(SmartPasteService? paste, string text)
    {
        var result = paste == null ? SmartPasteResult.Failed : await paste.SmartPasteAsync(text);
        var outcome = paste?.LastSmartPasteOutcome;
        return (NormalizeAutoPasteResult(result, outcome), AutoPasteLostTranscript(outcome));
    }

    /// <summary>
    /// The status line a cancelled transcription leaves behind, split out for the
    /// same reason: one decision in one place, pinnable without a MainViewModel.
    ///
    /// A file import reads audio off disk and never opens the microphone, so
    /// cancelling one must not report that a recording was cancelled (issue #506).
    /// The microphone paths keep the string they always had.
    /// </summary>
    internal static string CancelledStatusText(bool cancelledFileTranscription) =>
        Loc.S(cancelledFileTranscription
            ? "status.fileTranscriptionCancelled"
            : "status.recordingCancelled");

    /// <summary>
    /// The error toast for a failed transcription (issue #1842). Dictation and
    /// Transcribe File all build their toast here, so a credential error routes to Settings
    /// the same way on every path: ApiKeyMissing/Unauthorized open the API-keys manager,
    /// a missing Cloud account or insufficient credits open the Cloud page.
    /// Any other failure shows its message with no button.
    /// </summary>
    internal static ErrorToastEventArgs TranscriptionFailureToast(Exception ex)
    {
        if (ex is not TranscriptionException txEx)
        {
            return new ErrorToastEventArgs(
                Loc.S("errors.transcriptionFailed", ex.Message),
                showSettingsButton: false);
        }

        var isCredentialError = txEx.Code is TranscriptionErrorCode.ApiKeyMissing or TranscriptionErrorCode.Unauthorized;
        var isCloudAccountError = txEx.Code == TranscriptionErrorCode.CloudAccountRequired
            || (txEx.Code == TranscriptionErrorCode.QuotaExceeded && txEx.IsInsufficientCredits);
        return new ErrorToastEventArgs(
            txEx.GetUserMessage(),
            showSettingsButton: isCredentialError || isCloudAccountError,
            settingsSection: isCloudAccountError ? "Cloud" : null,
            openApiKeysManager: isCredentialError);
    }

    /// <summary>
    /// The status-bar line for a failed transcription (issue #2830). It carries the same
    /// text as <see cref="TranscriptionFailureToast"/>: a TranscriptionException shows its
    /// GetUserMessage() (e.g. "Insufficient credits. Add more credits in Settings."), never
    /// the raw diagnostic Message that History stores as FailedReason. Any other exception
    /// keeps its Message.
    /// </summary>
    internal static string TranscriptionFailureStatusText(Exception ex) =>
        Loc.S("status.failed", ex is TranscriptionException txEx ? txEx.GetUserMessage() : ex.Message);

    /// <summary>
    /// The status line a job leaves when it ends (issue #1519). While a job runs the
    /// bar shows its busy line. If that line is still there at the end, nothing put a
    /// result up (a failure, a cancel, an undelivered transcript), so the bar goes back
    /// to Ready. A result stays. Split out so the rule is pinnable without a MainViewModel.
    /// </summary>
    internal static string StatusTextAfterJob(string current, string? busy, string ready) =>
        busy != null && current == busy ? ready : current;

    // The busy line the running dictation put on the status bar, or null.
    private string? _jobStatusText;

    /// <summary>Shows a job's busy line, over whatever the last job left (#1519).</summary>
    private void ShowJobStatus(string key)
    {
        _jobStatusText = Loc.S(key);
        StatusText = _jobStatusText;
    }

    /// <summary>Moves the busy line to the job's next stage, unless a result replaced it.</summary>
    private void AdvanceJobStatus(string key)
    {
        if (_jobStatusText != null && StatusText == _jobStatusText)
            ShowJobStatus(key);
    }

    /// <summary>
    /// Ends the job's busy line: back to Ready, unless a result replaced it.
    /// Returns true when a result stays, so a model load that follows must not overwrite it.
    /// </summary>
    private bool EndJobStatus()
    {
        // Back to the file job's line while one runs.
        var ready = _fileJobStatusText ?? Loc.S("status.ready.withHotkey", HotkeyText);
        StatusText = StatusTextAfterJob(StatusText, _jobStatusText, ready);
        _jobStatusText = null;
        return StatusText != ready;
    }

    private void ReportUndeliveredTranscript()
    {
        if (!ShouldReportUndeliveredTranscript())
            return;

        var message = Loc.S("errors.textNotDelivered");
        StatusText = message;
        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(message, showSettingsButton: false));
    }

    /// <summary>
    /// Re-enumerates after a plug, unplug or default-device change, then
    /// re-resolves the saved choice. A saved microphone that just came back is
    /// picked up here, so the next recording uses it without a restart.
    /// </summary>
    private void RefreshAudioDevicesPreservingSelection() =>
        RefreshAudioDevicesAndResolve(startup: false);

    /// <summary>Called once during initialization (OnNavigatedToAsync).</summary>
    private void RefreshAudioDevices() =>
        RefreshAudioDevicesAndResolve(startup: true);

    /// <summary>
    /// Enumerates the WaveIn devices and applies
    /// <see cref="MicrophoneSelection.Resolve"/>: the saved
    /// <see cref="SettingsService.LastSelectedMicrophone"/> if it is connected,
    /// else the automatic pick: the Windows default input (asked of Core Audio,
    /// not the first row), or the first non-virtual input when that default is
    /// a virtual device (#2408).
    ///
    /// RESULT PATTERN:
    /// Handles Result&lt;List&lt;AudioDevice&gt;&gt; to distinguish between:
    /// - Success with empty list: No devices found (normal state)
    /// - Success with devices: Update UI with new list
    /// - Failure: System error, clear devices and warn user
    /// </summary>
    private void RefreshAudioDevicesAndResolve(bool startup)
    {
        var result = _deviceService.GetAvailableDevices();

        if (result.IsFailure)
        {
            LoggingService.Error($"MainViewModel: Failed to enumerate audio devices: {result.Error}");
            AudioDevices = new List<AudioDeviceService.AudioDevice>();
            ApplyMicrophoneResolution(
                new MicrophoneResolution(null, MicrophoneSource.None, _settingsService.LastSelectedMicrophone, null),
                startup ? AudioDeviceSelectionReason.StartupFailed : AudioDeviceSelectionReason.RefreshFailed);
            StatusText = Loc.S("status.audio.enumerationFailed");
            return;
        }

        AudioDevices = result.Value!;

        LoggingService.Info($"MainViewModel: Found {AudioDevices.Count} audio device(s)");
        foreach (var device in AudioDevices)
        {
            LoggingService.Debug($"  Audio device: {device.Name} (#{device.DeviceNumber})");
        }

        ResolveSavedMicrophone(startup
            ? AudioDeviceSelectionReason.Phase.Startup
            : AudioDeviceSelectionReason.Phase.Refresh);
    }

    /// <summary>
    /// Re-reads the saved choice and the Windows default against the CURRENT
    /// device list and applies the answer. Cheap enough for every selection:
    /// one Core Audio default-endpoint read, no WaveIn enumeration.
    /// </summary>
    private void ResolveSavedMicrophone(AudioDeviceSelectionReason.Phase phase, string? reasonOverride = null)
    {
        var defaultEndpoint = AudioDevices.Count == 0 ? null : _deviceService.GetDefaultCaptureEndpoint();
        var defaultDevice = MicrophoneSelection.ResolveDefault(
            AudioDevices,
            defaultEndpoint?.FriendlyName,
            defaultEndpoint?.Ordinal ?? -1);

        // Among devices sharing the saved name: the one picked this session,
        // then the one already recording, else the first.
        var resolution = MicrophoneSelection.Resolve(
            AudioDevices,
            _settingsService.LastSelectedMicrophone,
            defaultDevice,
            _pickedDeviceNumber,
            SelectedAudioDevice?.DeviceNumber);

        if (resolution.SkippedVirtualDefault && resolution.Source != MicrophoneSource.Saved)
        {
            LoggingService.Info(
                $"MainViewModel: Windows default input '{resolution.SystemDefaultDevice?.Name}' is a virtual device; " +
                $"using '{resolution.DefaultDevice?.Name}' (#{resolution.DefaultDevice?.DeviceNumber}) instead");
        }

        if (resolution.Source == MicrophoneSource.SavedMissingNoDevice)
        {
            LoggingService.Info(
                $"MainViewModel: Saved microphone '{resolution.SavedName}' is not connected and no other input is; " +
                "keeping the choice until it is");
        }
        else if (resolution.IsSavedMissing)
        {
            LoggingService.Info(
                $"MainViewModel: Saved microphone '{resolution.SavedName}' is not connected; " +
                $"using '{resolution.Device?.Name ?? "(none)"}' until it is");
        }

        // A refresh that lands on the same saved device did not choose it: keep
        // the slug of the path that did (an explicit tray/Settings pick, say).
        var reason = reasonOverride ?? (phase == AudioDeviceSelectionReason.Phase.Refresh
            && resolution.Source == MicrophoneSource.Saved
            && resolution.Device?.Name == SelectedAudioDevice?.Name
                ? _audioDeviceSelectionReason
                : AudioDeviceSelectionReason.For(phase, resolution.Source));

        ApplyMicrophoneResolution(resolution, reason);
    }

    private void ApplyMicrophoneResolution(MicrophoneResolution resolution, string reason)
    {
        SavedMicrophoneName = resolution.SavedName;
        DefaultAudioDeviceName = resolution.DefaultDevice?.Name;
        IsSavedMicrophoneMissing = resolution.IsSavedMissing;
        MicrophoneResolution = resolution;
        ApplyAudioDeviceSelection(resolution.Device, reason);
    }

    // A backup import raises ModeChanged from its Task.Run thread (#1592), and a
    // SelectedMode change preloads a model and refreshes the status bar, so the
    // reload runs on the UI thread. A raise that is already on it stays inline.
    private void OnModesChanged()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            RefreshModes();
            return;
        }
        if (dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                RefreshModes();
            }
            catch (Exception ex)
            {
                LoggingService.Error("MainViewModel: Failed to reload modes after a change", ex);
            }
        });
    }

    private void RefreshModes()
    {
        Modes = ModeService.Instance.GetAllModes();
        LoggingService.Info($"MainViewModel: Found {Modes.Count} mode(s)");
        var selected = ModeService.Instance.GetSelectedMode();
        SelectedMode = selected != null ? Modes.FirstOrDefault(m => m.Id == selected.Id) : Modes.FirstOrDefault();
        CurrentMode = SelectedMode;
        LoggingService.Info(
            "MainViewModel: Selected mode " +
            $"(present={SelectedMode != null}, preset={SelectedMode?.Preset ?? "unknown"}, " +
            $"provider_type={SelectedMode?.ProviderType ?? "unknown"})");

        // A Mode the user made ticks the Create a Mode row (#638).
        RefreshGettingStartedProgress();
    }

    private void InitializeShortcuts()
    {
        _shortcutService.ShortcutPressed += OnShortcutPressed;
        _shortcutService.ShortcutReleased += OnShortcutReleased;
        _settingsService.SettingsChanged += OnSettingsChanged;
        RegisterShortcutsFromSettings();
    }

    private async Task AutoLoadModelAsync()
    {
        if (!PlatformHelper.SupportsLocalTranscription)
        {
            LoggingService.Debug("Skipping local model auto-load - not supported on this platform");
            return;
        }

        var mode = ModeService.Instance.GetSelectedMode();
        if (mode == null || mode.ProviderType == "cloud") return;

        // A missing, wrong-size or broken model is not loaded, and the status bar
        // must not say Ready for it (#1598): a ggml file cut to 96% used to load
        // "successfully" here and then fail every transcription.
        if (!IsLocalModelDownloaded(mode))
        {
            LoggingService.Warn($"AutoLoadModelAsync: Model not installed - {LocalModelLabel(mode)}; skipping the preload");
            StatusText = Loc.S("errors.modelNotDownloaded", LocalModelLabel(mode));
            return;
        }

        // A failed preload must not abort startup, so the error is reported and
        // dropped here. StartRecordingAsync retries the load and shows the toast.
        try
        {
            await LoadModelAsync(isPreload: true);
            if (mode.LocalEngine != "parakeet" && IsLocalProviderReady(mode))
                _transcriptionService.PrewarmSelectedModel();
        }
        catch (Exception ex) { ReportBackgroundModelLoadFailure("startup", mode, ex); }
    }

    // async void: the mode-switch preload runs fire-and-forget, so it must observe
    // its own exception. A discarded Task faulted into the finalizer instead, and
    // reached Sentry with no engine and no model (HYPERWHISPER-XG).
    private async void LoadModelInBackground(Mode mode)
    {
        try { await LoadModelAsync(isPreload: true); }
        catch (Exception ex) { ReportBackgroundModelLoadFailure("mode_switch", mode, ex); }
    }

    // Metadata only: no model path and no ex.Message, because Windows scrubs
    // Sentry extras by key name and a path or message can carry the user name.
    private static void ReportBackgroundModelLoadFailure(string trigger, Mode mode, Exception ex)
    {
        var engine = mode.LocalEngine == "parakeet" ? "parakeet" : "whisper";
        var model = engine == "parakeet" ? mode.LocalParakeetModel : mode.ModelType;
        LoggingService.Error($"MainViewModel: Background model load failed (trigger={trigger}, engine={engine}, model={model ?? "none"})", ex);

        if (!SettingsService.Instance.EnableErrorLogging) return;

        // Whisper.net caches a failed native load, so both startup triggers can throw
        // the same exception. The dedupe key keeps that to one report per session.
        var exceptionType = ex.GetType().FullName ?? "unknown";
        SentryService.CaptureDiagnosticEvent(
            message: "Background model load failed",
            extras: new(StringComparer.Ordinal)
            {
                ["model_load_trigger"] = trigger,
                ["model_load_engine"] = engine,
                ["model_load_model"] = model ?? "none",
                ["model_load_exception_type"] = exceptionType,
                ["runtime_identifier"] = RuntimeInformation.RuntimeIdentifier,
                ["is_arm64"] = RuntimeInformation.ProcessArchitecture == Architecture.Arm64,
            },
            tags: new(StringComparer.Ordinal)
            {
                ["component"] = "model_load",
                ["diagnostic_name"] = "background_model_load_failed",
                ["model_load_engine"] = engine,
            },
            fingerprint: ["model-load", "background", engine, exceptionType],
            dedupeKey: $"model-load:background:{engine}:{exceptionType}");
    }

    // =========================================================================
    // BROKEN LOCAL MODELS (#1598)
    // =========================================================================

    private void OnModelIdleUnloaded()
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(UpdateModelStatus);
    }

    private void InitializeLocalModelHealthMonitoring()
    {
        LocalModelHealth.Changed += OnLocalModelHealthChanged;
        ModelDownloadService.Instance.DownloadChanged += OnModelDownloadChanged;
    }

    /// <summary>The name StartRecordingAsync's "not downloaded" toast uses for a local mode's model.</summary>
    private static string LocalModelLabel(Mode mode) => mode.LocalEngine == "parakeet"
        ? mode.LocalParakeetModel ?? "Unknown"
        : mode.ModelType ?? "Unknown";

    /// <summary>The Model Library row id (ModelLibraryManager) of a local mode's model.</summary>
    internal static string? LocalLibraryModelId(Mode mode)
    {
        if (mode.ProviderType == "cloud") return null;
        return mode.LocalEngine == "parakeet"
            ? (mode.LocalParakeetModel is { } p ? $"parakeet-{p}" : null)
            : (mode.ModelType is { } w ? $"whisper-{w}" : null);
    }

    // Raised on the thread whose load failed, mid-transcription.
    private void OnLocalModelHealthChanged(object? sender, string modelPath)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() => { _ = ApplyLocalModelHealthAsync(); });
    }

    /// <summary>
    /// A model was marked broken (or the mark was cleared). Unload a broken
    /// Whisper model, then refresh the status bar so it no longer says Ready.
    ///
    /// The unload matters for the way back: LoadWhisperModelAsync skips a path
    /// that is already loaded, and Whisper.net keeps the failed lazy load, so a
    /// re-downloaded file at the same path would never be read. UnloadModelAsync
    /// waits for the failing transcription to leave, so this runs after it.
    /// </summary>
    private async Task ApplyLocalModelHealthAsync()
    {
        try
        {
            if (_transcriptionService.IsInitialized && LocalModelHealth.IsBroken(_transcriptionService.LoadedModelPath))
            {
                LoggingService.Info("MainViewModel: Unloading the Whisper model that failed to load");
                await _transcriptionService.UnloadModelAsync();
                IsModelLoaded = false;
            }

            UpdateModelStatus();

            var mode = SelectedMode;
            if (mode != null && mode.ProviderType != "cloud" && !IsLocalModelDownloaded(mode)
                && !IsRecording && !IsAnyTranscribing && !IsModelLoading)
            {
                StatusText = Loc.S("errors.modelNotDownloaded", LocalModelLabel(mode));
            }
        }
        catch (Exception ex)
        {
            LoggingService.Error("MainViewModel: Failed to apply a local model health change", ex);
        }
    }

    /// <summary>
    /// A finished download of the selected mode's model makes it Ready again
    /// (#1598): refresh the status bar and preload it, as a mode switch does.
    /// Before this, the status bar kept "Not downloaded" until the next mode
    /// switch or recording.
    /// </summary>
    private void OnModelDownloadChanged(object? sender, ModelDownloadChangedEventArgs e)
    {
        if (!e.IsCompleted || !e.IsSuccess) return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                UpdateModelStatus();
                PrepareLocalTextModel();

                var mode = SelectedMode;
                if (mode == null || LocalLibraryModelId(mode) != e.ModelId) return;
                if (!PlatformHelper.SupportsLocalTranscription || !IsLocalModelDownloaded(mode)) return;
                if (IsRecording || IsAnyTranscribing || IsModelLoading) return;

                StatusText = Loc.S("status.ready.withHotkey", HotkeyText);
                LoadModelInBackground(mode);
            }
            catch (Exception ex)
            {
                LoggingService.Error("MainViewModel: Failed to refresh after a model download", ex);
            }
        });
    }

    [RelayCommand] private void NavigateToHome() => CurrentPage = NavigationPage.Home;
    [RelayCommand] private void NavigateToModes() => CurrentPage = NavigationPage.Modes;
    [RelayCommand] private void NavigateToVocabulary() => CurrentPage = NavigationPage.Vocabulary;
    [RelayCommand] private void NavigateToModelLibrary() => CurrentPage = NavigationPage.ModelLibrary;
    [RelayCommand] private void NavigateToHistory() => CurrentPage = NavigationPage.History;
    [RelayCommand] private void NavigateToSettings() => CurrentPage = NavigationPage.Settings;

    /// <summary>
    /// Opens on the page used last, as macOS does. MainWindow calls it before it listens for
    /// page changes, so the window builds one page and not Home first.
    /// </summary>
    internal void RestoreLastPage() =>
        CurrentPage = LastPage.Restore(SettingsService.Instance.LastPage, NavigationPage.Home);

    private string? _pendingSettingsSection;

    /// <summary>
    /// Opens Settings on one section, in a single navigation.
    /// </summary>
    /// <remarks>
    /// #637. MainWindow navigates whenever CurrentPage changes, with no section, so
    /// setting CurrentPage and then navigating again with the section made two
    /// navigations, and from a page inside the Frame the section-less one won:
    /// Settings opened on General. The section now rides along with the one
    /// navigation the CurrentPage change raises; MainWindow takes it with
    /// TakePendingSettingsSection. Already on Settings, the setter would raise
    /// nothing, so the change is raised by hand to move to the section.
    /// </remarks>
    public void OpenSettingsSection(string sectionTag)
    {
        if (string.IsNullOrWhiteSpace(sectionTag))
            throw new ArgumentException("A Settings section tag is required.", nameof(sectionTag));

        _pendingSettingsSection = sectionTag;
        if (CurrentPage == NavigationPage.Settings)
            OnPropertyChanged(nameof(CurrentPage));
        else
            CurrentPage = NavigationPage.Settings;
    }

    /// <summary>
    /// The section OpenSettingsSection asked for, once; null for any other navigation.
    /// </summary>
    internal string? TakePendingSettingsSection()
    {
        var section = _pendingSettingsSection;
        _pendingSettingsSection = null;
        return CurrentPage == NavigationPage.Settings ? section : null;
    }

    // =========================================================================
    // RECENT RELEASES
    // =========================================================================

    private async Task LoadRecentReleasesAsync()
    {
        IsLoadingReleases = true;
        ReleasesError = null;

        var result = await AppcastService.Instance.GetRecentReleasesAsync();
        result.Match(
            onSuccess: releases =>
            {
                RecentReleases = releases;
                IsLoadingReleases = false;
            },
            onFailure: error =>
            {
                ReleasesError = error;
                IsLoadingReleases = false;
            });
    }

    [RelayCommand]
    private async Task RetryLoadReleases()
    {
        AppcastService.Instance.ClearCache();
        await LoadRecentReleasesAsync();
    }

    partial void OnSelectedModeChanged(Mode? value)
    {
        if (value == null)
        {
            CurrentMode = null;
            UpdateModelStatus();
            return;
        }

        if (value != null)
        {
            ModeService.Instance.SetSelectedMode(value.Id);
            CurrentMode = value;
            FollowSelectedModeWhileRecording(value);
            CancelWhisperUnloadIfNoLongerWanted(value);
            UpdateModelStatus();
            PrepareLocalTextModel();

            // If the newly selected mode does not use Parakeet, tear down the
            // background daemon as soon as the app is idle so it doesn't keep
            // running unnecessarily while the user stays on cloud/Whisper modes.
            if (!IsRecording && !IsAnyTranscribing)
            {
                DisposeParakeetIfNotNeededForSelectedMode();
            }

            // Eagerly load local model in background so it's ready when the user starts recording
            if (value.ProviderType != "cloud"
                && PlatformHelper.SupportsLocalTranscription
                && IsLocalModelDownloaded(value))
            {
                LoadModelInBackground(value);
            }
        }
    }

    /// <summary>
    /// A mode picked while the user still speaks counts for that recording, as on macOS.
    /// Once the recording stops, its mode is fixed: the request is already on its way.
    /// </summary>
    private void FollowSelectedModeWhileRecording(Mode mode)
    {
        if (!IsRecording || _isStoppingRecording || ActiveRecordingMode is not { } previous) return;

        // A file job beside this recording holds the one on-device model: the recording keeps its mode.
        if (previous.Id != mode.Id && RefuseDictationBesideFile(mode)) return;

        ActiveRecordingMode = mode;
        if (previous.Id == mode.Id) return;

        LoggingService.Info("MainViewModel: Mode changed while recording; this recording uses the new mode");
        _recordingModeChanged = true;
        DropScreenOcrTheModeDoesNotWant(mode);

        // The hold on the Parakeet engine follows, so a Whisper model can take its place.
        if (UsesLocalParakeet(mode))
            _parakeetRecordingLease ??= _parakeetTranscriptionService.ReserveForJob();
        else
            ReleaseParakeetRecordingLease();

        if (mode.ProviderType != "cloud" && mode.LocalEngine != "parakeet")
            _transcriptionService.NotifyWhisperRecordingStarted();
    }

    /// <summary>
    /// A mode picked mid-recording can need a local model that is not loaded: the preload
    /// leaves a Parakeet model out while a dictation runs. Loads it before the request.
    /// </summary>
    private async Task LoadModelForChangedModeAsync(Mode recordingMode)
    {
        if (!_recordingModeChanged) return;
        _recordingModeChanged = false;

        if (recordingMode.ProviderType == "cloud" || IsLocalProviderReady(recordingMode)) return;

        LoggingService.Info("TranscriptionFlow: Loading the model of the mode picked during the recording");
        await LoadModelAsync();
    }

    /// <summary>
    /// A Parakeet-family load replaces the one shared daemon and ends what runs on it, and
    /// every mode write re-selects the current mode (#3184). So the preload is left out
    /// while a dictation, a file job, the Local API or a History retry needs the daemon;
    /// the next recording start loads the model (<see cref="IsLocalProviderReady(Mode)"/>).
    /// Ask it holding <see cref="_modelLoadLock"/>: a preload queues behind the GUI's own
    /// load, it does not give way to it.
    /// </summary>
    private bool ParakeetPreloadWouldEndAJob() =>
        IsRecording
        || IsAnyTranscribing
        || _parakeetFileJobOwnsDaemon
        || _parakeetTranscriptionService.IsInUse;

    partial void OnIsRecordingChanged(bool value)
    {
        UpdateKeepAwake();
        UpdateMicSilenceWatcher(value);

        // Keep-warm for local Whisper (issue #1194): the worker process starts and
        // loads the model while the user speaks, and cannot idle out mid-recording.
        if (value)
        {
            var mode = ActiveRecordingMode;
            if (mode != null && mode.ProviderType != "cloud" && mode.LocalEngine != "parakeet")
            {
                _transcriptionService.NotifyWhisperRecordingStarted();
            }
        }
        else
        {
            _transcriptionService.NotifyWhisperRecordingEnded();
        }

        if (!value && !IsTranscribing) SettleModelAfterDictation();
    }

    /// <summary>The computer must not fall asleep between the first word and the pasted text.</summary>
    private void UpdateKeepAwake() => KeepAwakeService.Instance.Update(IsRecording || IsAnyTranscribing);

    partial void OnIsTranscribingChanged(bool value)
    {
        UpdateKeepAwake();
        if (!value && !IsRecording)
        {
            SettleModelAfterDictation();
            // The mode can change during a dictation that still needed the clean-up model. Posted:
            // this dictation still counts as running until the caller has finished ending it.
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(PrepareLocalTextModel);
        }
    }

    private void DisposeParakeetIfNotNeededForSelectedMode()
    {
        if (!_parakeetTranscriptionService.IsInitialized)
        {
            return;
        }

        if (SelectedModeUsesParakeet())
        {
            return;
        }

        // A Transcribe File job on Parakeet is loading or using this daemon
        // (#1609). IsTranscribing is not set yet while it loads, so a mode
        // switch then would dispose the daemon the job just started.
        if (_parakeetFileJobOwnsDaemon)
        {
            return;
        }

        // Housekeeping only (#1544): every mode write re-selects the current mode and
        // lands here, on the Local API request thread or the UI thread. A Local API job
        // may be on the daemon even though the GUI is idle; waiting it out held that
        // thread for the whole job, then forced a cold start. A busy daemon is unloaded
        // by the service once that job and its lease have left.
        // The deferred unload asks again when the job ends: the user may have switched
        // back to a Parakeet mode meanwhile, and that daemon must stay.
        if (!_parakeetTranscriptionService.TryDisposeModelIfIdle(() => !SelectedModeUsesParakeet()))
        {
            LoggingService.Info("MainViewModel: Keeping Parakeet daemon until the transcription using it finishes");
            return;
        }

        LoggingService.Info("MainViewModel: Disposed Parakeet daemon because selected mode does not use it");
        UpdateModelStatus();
    }

    private bool SelectedModeUsesParakeet()
    {
        var mode = SelectedMode;
        return mode != null
            && mode.ProviderType != "cloud"
            && mode.LocalEngine == "parakeet";
    }

    private bool CycleMode()
    {
        var online = IsOnline();
        if (!ModeCycle.TryNext(
                Modes,
                mode => online || HyperWhisper.Converters.ModeOfflineVisibilityConverter.IsOfflineCapable(mode),
                mode => mode.Id == SelectedMode?.Id,
                out var next))
        {
            LoggingService.Info($"MainViewModel: No mode to switch to (online={online})");
            return false;
        }

        return TrySelectMode(next);
    }

    /// <summary>
    /// The single funnel for a USER-INITIATED change of the active Mode: the
    /// changeMode global shortcut (through <see cref="CycleMode"/>) and the
    /// tray's Mode submenu.
    ///
    /// It exists so the onboarding guard is asked ONCE for the whole class of
    /// writer. Setting <see cref="SelectedMode"/> raises
    /// <c>ModeService.SetSelectedMode</c>, which is the exact row the first-run
    /// flow snapshots as <c>PreviousSelectedModeId</c> and blind-restores on
    /// "Set Up Later" — so a hotkey press behind the modal moved the selection
    /// to a Mode both Complete() and Rollback() then discarded, while the Try It
    /// step transcribed against a Mode the flow never configured.
    ///
    /// The guard is deliberately NOT on the property setter: the flow's own
    /// Apply() and Restore() reach <see cref="SelectedMode"/> through
    /// ModeService's ModeSelected event, and blocking that would stop onboarding
    /// putting the user's Mode back.
    /// </summary>
    /// <returns>False when the change was refused.</returns>
    public bool TrySelectMode(Mode? mode)
    {
        if (OnboardingSession.BlocksStateChange("change the active Mode"))
            return false;

        SelectedMode = mode;
        return true;
    }

    /// <summary>
    /// The same funnel for the input device, which the tray's Microphone submenu
    /// writes. Onboarding's Microphone step captures the device it replaces once
    /// and restores it on deferral, so a tray pick made behind the modal is
    /// reverted without the user ever being told.
    /// </summary>
    /// <returns>False when the change was refused.</returns>
    public bool TrySelectAudioDevice(AudioDeviceService.AudioDevice? device) =>
        SelectMicrophone(device?.Name, device?.DeviceNumber);

    /// <summary>
    /// The one write path for the saved microphone, shared by the tray and the
    /// Settings picker. <paramref name="name"/> null (the Default row) clears the
    /// saved choice and follows the Windows default input.
    /// <paramref name="deviceNumber"/> is the exact device picked: the NAME is
    /// saved, and for the rest of the session that device is the one used when
    /// several share the name.
    /// </summary>
    /// <returns>False when the change was refused.</returns>
    public bool SelectMicrophone(string? name, int? deviceNumber = null)
    {
        if (OnboardingSession.BlocksStateChange("change the input device"))
            return false;

        var saved = string.IsNullOrWhiteSpace(name) ? null : name;
        _pickedDeviceNumber = saved == null ? null : deviceNumber;
        _settingsService.LastSelectedMicrophone = saved;
        ResolveSavedMicrophone(AudioDeviceSelectionReason.Phase.Refresh, AudioDeviceSelectionReason.ExplicitSelection);
        return true;
    }

    /// <summary>
    /// Onboarding's Microphone step has already written (or restored)
    /// SettingsService.LastSelectedMicrophone; follow it. The onboarding window
    /// is a modal, so this deliberately skips the onboarding guard above.
    /// </summary>
    internal void ApplyOnboardingMicrophoneChoice() =>
        ResolveSavedMicrophone(AudioDeviceSelectionReason.Phase.Refresh, AudioDeviceSelectionReason.OnboardingSelection);

    /// <summary>
    /// The saved microphone's WaveIn name while it is connected, else null
    /// ("following the Windows default"). What onboarding shows as selected.
    /// </summary>
    internal string? ConnectedSavedMicrophoneName =>
        MicrophoneResolution?.Source == MicrophoneSource.Saved ? SelectedAudioDevice?.Name : null;

    private void RaiseMicrophoneCaptureStarting()
    {
        try
        {
            MicrophoneCaptureStarting?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"MainViewModel: A MicrophoneCaptureStarting handler failed: {ex.Message}");
        }
    }

    /// <summary>
    /// True while a dictation the user started is still going: capturing,
    /// loading a model for it, or transcribing it. A running file job counts too.
    ///
    /// Read by MainWindow before it opens the onboarding window. Raising the
    /// text-delivery gate over a transcription that is already in flight makes
    /// it land on SmartPasteResult.Failed, which pastes nothing, copies nothing
    /// and shows nothing — the transcript survives only in History.
    /// </summary>
    public bool HasDictationInFlight =>
        ActiveRecordingMode != null || IsRecording || IsAnyTranscribing || IsModelLoading;

    /// <param name="isPreload">
    /// Nobody waits for this load, so a Parakeet one gives way to a job on the daemon
    /// (<see cref="ParakeetPreloadWouldEndAJob"/>).
    /// </param>
    private async Task LoadModelAsync(bool isPreload = false)
    {
        if (!PlatformHelper.SupportsLocalTranscription)
        {
            LoggingService.Warn("LoadModelAsync: local transcription not supported on this platform");
            return;
        }

        if (SelectedMode == null) return;

        // Route to engine-specific loader
        if (SelectedMode.LocalEngine == "parakeet")
        {
            await LoadParakeetModelAsync(isPreload: isPreload);
        }
        else
        {
            await LoadWhisperModelAsync();
        }
    }

    /// <param name="keepStatusText">
    /// Leave the status bar's Loading and Ready lines out, so a file job's result stays
    /// up (#1519). A load failure still shows.
    /// </param>
    private async Task LoadWhisperModelAsync(bool keepStatusText = false)
    {
        if (!PlatformHelper.SupportsWhisperTranscription)
        {
            LoggingService.Warn("LoadWhisperModelAsync: Whisper not supported on this platform");
            return;
        }

        if (SelectedMode == null) return;
        var model = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == SelectedMode.ModelType);
        if (model == null) return;
        var modelPath = _modelService.GetModelPath(model);

        // Never load a file that is not the exact catalog size or that already
        // failed to load (#1598). Checked before the "already loaded" shortcut,
        // because Whisper.net loads lazily: a broken file looks loaded.
        if (!_modelService.IsModelDownloaded(model))
        {
            LoggingService.Warn($"LoadWhisperModelAsync: Model not installed - {model.Type}; not loading it");
            UpdateModelStatus();
            return;
        }

        // Not while an unload is pending (#1609): the model is about to go, so
        // queue on the lock behind the unload and load it again.
        if (_transcriptionService.IsLoadedAndStaying(modelPath)) return;
        if (ParakeetJobKeepsWhisperOut()) return;

        // Serialize model loads — concurrent WhisperFactory.FromPath calls cause
        // native access violations (0xC0000005) in the whisper.cpp library.
        await _modelLoadLock.WaitAsync();
        try
        {
            // Re-check after acquiring lock (another caller may have loaded it)
            if (_transcriptionService.IsLoadedAndStaying(modelPath)) return;
            if (ParakeetJobKeepsWhisperOut()) return;

            // Inside the lock (#1534): a Parakeet load can hold the lock while it
            // waits out a running Whisper job, and a Whisper load queued behind it
            // must dispose the daemon THAT load started, not the one (if any) that
            // was up before the wait.
            if (_parakeetTranscriptionService.IsInitialized)
            {
                LoggingService.Info("LoadWhisperModelAsync: Disposing Parakeet daemon before loading Whisper");
                _parakeetTranscriptionService.DisposeModel();
            }

            IsModelLoading = true;
            if (!keepStatusText) StatusText = Loc.S("status.model.loading", model.DisplayName);

            await _transcriptionService.InitializeAsync(modelPath, p => { }, CancellationToken.None);
            IsModelLoaded = true;
            ModelStatus = Loc.S("status.model.ready", model.DisplayName);
            if (!keepStatusText) StatusText = Loc.S("status.ready.withHotkey", HotkeyText);
        }
        catch (Exception ex)
        {
            ModelStatus = Loc.S("status.model.loadFailed");
            StatusText = Loc.S("status.failed", ex.Message);
            throw;
        }
        finally
        {
            IsModelLoading = false;
            _modelLoadLock.Release();
        }
    }

    /// <summary>
    /// Set while a Transcribe File job on a Parakeet mode loads its daemon and
    /// runs on it (#1609). The Whisper unload that load starts cannot be
    /// cancelled (the job asked for its mode), so a Whisper load that sees it
    /// pending must not queue behind it and then dispose the daemon the job
    /// just started.
    /// </summary>
    private volatile bool _parakeetFileJobOwnsDaemon;

    /// <summary>Run a deferred Whisper preload once the Parakeet job ends.</summary>
    private volatile bool _whisperLoadHeldForParakeetJob;

    private bool ParakeetJobKeepsWhisperOut()
    {
        // A dictation follows a mode switch until it stops; its mode is fixed from then on.
        var dictating = (IsRecording || IsTranscribing)
            && ActiveRecordingMode is { } mode && UsesLocalParakeet(mode);
        // A file job on another Whisper model needs the loaded one until it ends.
        if (!_parakeetFileJobOwnsDaemon && !dictating && !FileJobKeepsModelFrom(SelectedMode)) return false;

        LoggingService.Info("LoadWhisperModelAsync: Waiting for the job on the loaded model to finish");
        _whisperLoadHeldForParakeetJob = true;
        UpdateModelStatus();
        return true;
    }

    /// <summary>Recheck the selection when a deferred load can run.</summary>
    private void LoadWhisperHeldOutByParakeetJob(bool keepStatusText)
    {
        if (!_whisperLoadHeldForParakeetJob) return;
        _whisperLoadHeldForParakeetJob = false;

        var mode = SelectedMode;
        if (mode == null || mode.ProviderType == "cloud" || mode.LocalEngine == "parakeet") return;

        LoggingService.Info("MainViewModel: Parakeet job ended; loading the Whisper model it held out");
        LoadHeldWhisperModelInBackground(mode, keepStatusText);
    }

    // async void for the reason LoadModelInBackground gives. The mode is a Whisper
    // mode (checked above), so this goes straight to the Whisper loader.
    private async void LoadHeldWhisperModelInBackground(Mode mode, bool keepStatusText)
    {
        try { await LoadWhisperModelAsync(keepStatusText); }
        catch (Exception ex) { ReportBackgroundModelLoadFailure("mode_switch", mode, ex); }
    }

    /// <param name="keepStatusText">As for <see cref="LoadWhisperModelAsync"/>.</param>
    /// <param name="isPreload">As for <see cref="LoadModelAsync"/>.</param>
    private async Task LoadParakeetModelAsync(bool keepStatusText = false, bool isPreload = false)
    {
        var mode = SelectedMode;
        if (mode == null) return;
        var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == mode.LocalParakeetModel);
        if (model == null) return;
        // The file job's end loads the selected mode's model.
        if (FileJobKeepsModelFrom(mode)) return;

        string? language = mode.Language == "auto" ? null : mode.Language;

        // The daemon's startup language/join hint affects some Parakeet-family
        // engines; NeedsReload owns the per-engine reload rules.
        if (!_parakeetTranscriptionService.NeedsReload(model.Id, mode.Language))
        {
            return;
        }

        if (!_parakeetModelService.IsModelDownloaded(model)) return;

        // #1534: the work under the model lock lives in its own method, so a
        // `return` inside its try cannot skip the follow-up below. (It did: the
        // superseded reload sat after the finally and never ran.)
        var outcome = await LoadParakeetModelUnderLockAsync(mode, model, language, keepStatusText, isPreload);
        if (outcome != ParakeetLoadOutcome.SupersededAfterWhisperUnload)
        {
            return;
        }

        // The user switched away while the unload waited out a running job, and
        // this call has since unloaded Whisper. The newest selection's own load
        // may have returned early because Whisper was still loaded when it ran,
        // so: reset the status that still says "loading Parakeet" and describes
        // the unloaded model, then load for the selection as it stands now,
        // outside the lock (LoadModelAsync takes it again), under the same rules
        // as the mode-switch preload: local modes with a downloaded model only.
        LoggingService.Info("LoadParakeetModelAsync: Mode changed during the Whisper unload; skipped the Parakeet daemon, reloading for the current mode");
        IsModelLoaded = false;
        UpdateModelStatus();
        if (!keepStatusText) StatusText = Loc.S("status.ready.withHotkey", HotkeyText);
        var current = SelectedMode;
        if (current != null && current.ProviderType != "cloud" && IsLocalModelDownloaded(current))
        {
            await LoadModelAsync(isPreload);
        }
    }

    /// <summary>What <see cref="LoadParakeetModelUnderLockAsync"/> did (#1534).</summary>
    internal enum ParakeetLoadOutcome
    {
        /// <summary>The daemon was already up for this model, or this call started it.</summary>
        Ready,
        /// <summary>The user switched away before anything was unloaded. Nothing to undo.</summary>
        SupersededBeforeUnload,
        /// <summary>The user switched away while the Whisper unload waited; Whisper is now unloaded.</summary>
        SupersededAfterWhisperUnload,
    }

    /// <summary>
    /// The part of <see cref="LoadParakeetModelAsync"/> that holds
    /// <see cref="_modelLoadLock"/> (#1534). The Whisper unload can wait out a
    /// whole running job with the UI thread free, so the lock stops a second
    /// caller (a dictation start, another mode switch, Transcribe File) from
    /// starting a second parakeet-engine daemon and orphaning the first, or
    /// interleaving a Whisper load.
    ///
    /// Keep any follow-up work in the caller: a `return` here leaves through the
    /// finally only.
    /// </summary>
    private async Task<ParakeetLoadOutcome> LoadParakeetModelUnderLockAsync(
        Mode mode, ParakeetModelInfo model, string? language, bool keepStatusText = false, bool isPreload = false)
    {
        await _modelLoadLock.WaitAsync();
        try
        {
            // Re-check after acquiring the lock: a load queued ahead of this one
            // may already have started this daemon, or the user may have picked
            // another mode while this call waited.
            if (!_parakeetTranscriptionService.NeedsReload(model.Id, mode.Language))
            {
                return ParakeetLoadOutcome.Ready;
            }

            if (!IsParakeetLoadStillWanted(SelectedMode, model.Id, mode.Language))
            {
                // Nothing touched yet; the newest selection's own load handles it.
                LoggingService.Info("LoadParakeetModelAsync: Mode changed while waiting for the model lock; skipped the Parakeet daemon");
                return ParakeetLoadOutcome.SupersededBeforeUnload;
            }

            // Asked here so that a preload does not unload Whisper for a daemon it may not
            // start. TryLoadIfIdleAsync below decides again, in one step with the load (#3184).
            if (isPreload && ParakeetPreloadWouldEndAJob())
            {
                LoggingService.Info("LoadParakeetModelAsync: A job is using the Parakeet daemon; skipped the preload");
                return ParakeetLoadOutcome.SupersededBeforeUnload;
            }

            IsModelLoading = true;
            if (!keepStatusText) StatusText = Loc.S("status.model.parakeet.loading", model.DisplayName);

            // #1609: a switch away from this mode cancels the unload while it
            // waits, so the Whisper model the new mode may use stays loaded and a
            // dictation started on it does not queue behind a whole file job.
            bool unloaded;
            var unloadCts = new CancellationTokenSource();
            var pendingUnload = new PendingWhisperUnload(unloadCts, model.Id, mode.Language);
            _pendingWhisperUnload = pendingUnload;
            try
            {
                unloaded = await UnloadWhisperForParakeetIfLowMemoryAsync("LoadParakeetModelAsync", unloadCts.Token);
            }
            catch (OperationCanceledException) when (unloadCts.IsCancellationRequested)
            {
                LoggingService.Info("LoadParakeetModelAsync: Mode changed while the Whisper unload waited; kept Whisper loaded and skipped the Parakeet daemon");
                UpdateModelStatus();
                if (!keepStatusText) StatusText = Loc.S("status.ready.withHotkey", HotkeyText);
                return ParakeetLoadOutcome.SupersededBeforeUnload;
            }
            finally
            {
                Interlocked.CompareExchange(ref _pendingWhisperUnload, null, pendingUnload);
                unloadCts.Dispose();
            }

            if (unloaded && !IsParakeetLoadStillWanted(SelectedMode, model.Id, mode.Language))
            {
                // The unload waited out a running job, and the user switched away
                // during it. Do not start a daemon the newest selection does not
                // use; the caller resets the status and reloads.
                return ParakeetLoadOutcome.SupersededAfterWhisperUnload;
            }

            var modelDirectory = _parakeetModelService.GetModelDirectory(model);
            if (!isPreload)
            {
                await _parakeetTranscriptionService.InitializeAsync(modelDirectory, language);
            }
            else if (!await _parakeetTranscriptionService.TryLoadIfIdleAsync(modelDirectory, language))
            {
                LoggingService.Info("LoadParakeetModelAsync: Parakeet preload did not complete");
                if (unloaded) return ParakeetLoadOutcome.SupersededAfterWhisperUnload;
                UpdateModelStatus();
                if (!keepStatusText) StatusText = Loc.S("status.ready.withHotkey", HotkeyText);
                return ParakeetLoadOutcome.SupersededBeforeUnload;
            }

            IsModelLoaded = true;
            ModelStatus = Loc.S("status.model.parakeet.ready", model.DisplayName, _parakeetTranscriptionService.ActiveProvider ?? "CPU");
            if (!keepStatusText) StatusText = Loc.S("status.ready.withHotkey", HotkeyText);
            return ParakeetLoadOutcome.Ready;
        }
        catch (Exception ex)
        {
            ModelStatus = Loc.S("status.model.loadFailed");
            StatusText = Loc.S("status.failed", ex.Message);
            throw;
        }
        finally
        {
            IsModelLoading = false;
            _modelLoadLock.Release();
        }
    }

    /// <summary>
    /// The Whisper unload a mode-switch or dictation Parakeet load is waiting on
    /// (#1609), with the load it is for. Transcribe File's unload is not here:
    /// that job asked for its mode and keeps it.
    /// </summary>
    private sealed record PendingWhisperUnload(CancellationTokenSource Cts, string ModelId, string? Language);

    private PendingWhisperUnload? _pendingWhisperUnload;

    /// <summary>
    /// Cancels the pending Whisper unload when <paramref name="selected"/> no
    /// longer wants the Parakeet daemon it makes room for (#1609). Nothing has
    /// been disposed while the unload waits, so Whisper simply stays loaded.
    /// </summary>
    private void CancelWhisperUnloadIfNoLongerWanted(Mode? selected)
    {
        var pending = Volatile.Read(ref _pendingWhisperUnload);
        if (pending == null || IsParakeetLoadStillWanted(selected, pending.ModelId, pending.Language))
        {
            return;
        }

        LoggingService.Info("MainViewModel: Selected mode no longer uses the Parakeet daemon; cancelling the Whisper unload that waits for it");
        try { pending.Cts.Cancel(); }
        catch (ObjectDisposedException) { /* the unload already returned */ }
    }

    /// <summary>
    /// True when <paramref name="selected"/> still asks for the Parakeet model
    /// a queued load is about to start (#1534). The load waits on the model lock
    /// and on the Whisper unload, which can last a whole file job, so the user
    /// can change mode in between.
    /// </summary>
    internal static bool IsParakeetLoadStillWanted(Mode? selected, string modelId, string? language) =>
        selected != null
        && selected.ProviderType != "cloud"
        && selected.LocalEngine == "parakeet"
        && string.Equals(selected.LocalParakeetModel, modelId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(selected.Language, language, StringComparison.Ordinal);

    /// <summary>
    /// On systems with less than 32 GB RAM, releases the Whisper model before a
    /// Parakeet daemon starts. Call it holding <see cref="_modelLoadLock"/>.
    ///
    /// Awaited, never blocked on (#1534): the unload waits for every in-flight
    /// Whisper transcription, which on a long Transcribe File job is 1-2 minutes,
    /// and the old synchronous call froze the main window for all of it.
    ///
    /// Unload, not Dispose: the service is shared with the Local API server via
    /// TranscriptionRuntime, so disposing would leave the API with a dead factory
    /// pointer.
    /// </summary>
    /// <returns>True when a Whisper model was unloaded.</returns>
    private async Task<bool> UnloadWhisperForParakeetIfLowMemoryAsync(string caller, CancellationToken cancellationToken = default)
    {
        if (GetTotalSystemMemoryGB() >= 32 || !_transcriptionService.IsInitialized)
        {
            return false;
        }

        LoggingService.Info($"{caller}: Unloading Whisper model to free memory (<32GB RAM); waits for any running Whisper job");
        await _transcriptionService.UnloadModelAsync(cancellationToken);
        LoggingService.Info($"{caller}: Whisper model unloaded");
        return true;
    }

    private static double GetTotalSystemMemoryGB()
    {
        var memInfo = GC.GetGCMemoryInfo();
        return memInfo.TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0);
    }

    private void UpdateModelStatus()
    {
        UpdateLocalPostProcessingStatus();

        CurrentTranscriptionLabel = WindowsTranscriptionLabels.ForMode(SelectedMode);
        UpdateMissingApiKey();
        IsSelectedModelMissing = SelectedMode is { } selected && selected.ProviderType != "cloud"
            && !IsLocalModelDownloaded(selected);
        if (SelectedMode == null) { ModelStatus = Loc.S("status.mode.none"); return; }

        var computeMode = PlatformHelper.IsArm64 ? "CPU" :
                         PlatformHelper.SupportsGpuTranscription ? "GPU" : "CPU";

        if (SelectedMode.ProviderType == "cloud")
        {
            // For cloud modes, show which local model is loaded (if any)
            if (_transcriptionService.IsInitialized && !string.IsNullOrEmpty(_transcriptionService.LoadedModelPath))
            {
                var loadedModel = WhisperModelInfo.AllModels.FirstOrDefault(m =>
                    _modelService.GetModelPath(m) == _transcriptionService.LoadedModelPath);
                if (loadedModel != null)
                {
                    // The text names the loaded local model, not the mode's: no mode logo beside it.
                    CurrentTranscriptionLabel = null;
                    ModelStatus = Loc.S("status.model.localReady", loadedModel.DisplayName, computeMode);
                    return;
                }
            }
            if (_parakeetTranscriptionService.IsInitialized)
            {
                CurrentTranscriptionLabel = null;
                ModelStatus = Loc.S("status.model.parakeet.ready",
                    _parakeetTranscriptionService.LoadedModelId ?? "Parakeet",
                    _parakeetTranscriptionService.ActiveProvider ?? "CPU");
                return;
            }
            var provider = CloudTranscriptionProviderExtensions.FromModeCloudProvider(SelectedMode.CloudProvider);
            var providerName = provider.GetDisplayName();
            var model = CloudTranscriptionModels.GetById(SelectedMode.CloudTranscriptionModel, provider)
                        ?? CloudTranscriptionModels.GetDefault(provider);
            // Read only the credential this provider needs (#649).
            var usesAccountKey = WindowsLocalApiBackend.UsesCloudAccountKey(provider);
            var statusKey = CloudModelStatusKey(
                provider,
                cloudAccountKeyPresent: usesAccountKey && CloudAccountKeyPresent(),
                hasApiKey: !usesAccountKey
                    && provider != CloudTranscriptionProvider.None
                    && ModelStatusApiKeys.HasApiKey(provider),
                // A re-probe or TTL expiry must not hide a rejected key.
                health: ModelStatusProviderHealth.GetLastCredentialVerdict(provider));
            // Option A: when it is Ready, name the MODEL (the logo and route badge beside it say
            // who made it and where it runs). While a credential is missing or rejected, name what
            // holds that credential instead: "HyperWhisper Cloud (Not activated)", not
            // "Grok Voice Transcribe 2 (Not activated)", because it is the licence that is not
            // activated (or the provider's key that is missing), not the model (#649).
            var credentialHolder = provider == CloudTranscriptionProvider.HyperWhisperCloud || string.IsNullOrWhiteSpace(model?.DisplayName)
                ? providerName
                : $"{providerName} - {model.DisplayName}";
            // An own-key mode's missing or rejected key belongs to the company, named the way the
            // card, menu and History name it: the catalog vendor ("SpaceXAI (No API key)", not
            // "Grok - Grok Voice Transcribe 2 (No API key)").
            credentialHolder = OwnKeyCredentialHolder(statusKey, CurrentTranscriptionLabel) ?? credentialHolder;
            var cloudStatus = statusKey == "status.model.ready"
                && CurrentTranscriptionLabel?.ModelName is { Length: > 0 } labelModel
                ? labelModel
                : credentialHolder;
            ModelStatus = Loc.S(statusKey, cloudStatus);
            return;
        }

        // Local mode: show engine-specific status
        if (SelectedMode.LocalEngine == "parakeet")
        {
            var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == SelectedMode.LocalParakeetModel);
            if (model == null) { ModelStatus = Loc.S("status.model.unknown"); return; }
            bool isLoaded = _parakeetTranscriptionService.IsInitialized &&
                            _parakeetTranscriptionService.LoadedModelId == model.Id &&
                            !LocalModelHealth.IsBroken(_parakeetModelService.GetModelDirectory(model));
            ModelStatus = isLoaded
                ? Loc.S("status.model.parakeet.ready", model.DisplayName, _parakeetTranscriptionService.ActiveProvider ?? "CPU")
                : _parakeetModelService.IsModelDownloaded(model)
                    ? Loc.S("status.model.downloaded", model.DisplayName)
                    : Loc.S("status.model.parakeet.notDownloaded", model.DisplayName);
        }
        else
        {
            var model = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == SelectedMode.ModelType);
            if (model == null) { ModelStatus = Loc.S("status.model.unknown"); return; }
            var modelPath = _modelService.GetModelPath(model);
            bool isLoaded = _transcriptionService.IsInitialized && _transcriptionService.LoadedModelPath == modelPath &&
                            !LocalModelHealth.IsBroken(modelPath);
            ModelStatus = isLoaded ? Loc.S("status.model.computeReady", model.DisplayName, computeMode) :
                          _modelService.IsModelDownloaded(model) ? Loc.S("status.model.downloaded", model.DisplayName) :
                          Loc.S("status.model.notDownloaded", model.DisplayName);
        }
    }

    private void UpdateLocalPostProcessingStatus()
    {
        HasLocalPostProcessingStatus = false;
        LocalPostProcessingStatus = "";

        var mode = SelectedMode;
        if (mode == null || mode.PostProcessingMode == 0)
        {
            return;
        }

        var provider = PostProcessingProviderExtensions.FromString(mode.PostProcessingProvider);
        if (provider != PostProcessingProvider.LocalLlm)
        {
            return;
        }

        var modelId = mode.LocalPostProcessingModel ?? mode.LanguageModel;
        var model = LocalLlmModelInfo.GetById(modelId) ?? LocalLlmModelInfo.GetDefault();
        // Plan-aware: drops "(Recommended)" on machines whose local-LLM plan is CPU-only.
        var displayName = LocalLlmGpuHelper.DisplayNameFor(model);

        if (!_localLlmModelService.IsModelDownloaded(model))
        {
            displayName += Loc.S("settings.models.localLlm.notDownloadedSuffix");
        }

        LocalPostProcessingStatus = displayName;
        HasLocalPostProcessingStatus = true;
    }

    // async void event handler: an exception escaping the awaits below is rethrown
    // on the SynchronizationContext and crashes the process. That is how a blocked
    // optional assembly reached Sentry as an unhandled UI exception, from the
    // shortcut that starts a recording (HYPERWHISPER-Y5).
    //
    // The filter is deliberately narrow — only an assembly or type load failure.
    // Every other exception keeps escaping exactly as it does today, so this
    // handler cannot swallow an unrelated bug or hide it from Sentry. The guard
    // means a load failure should already be handled further in; this catch is the
    // backstop for a preparation failure on any OTHER method of this path, which
    // is thrown at the call instruction and is therefore catchable only here.
    private async void OnShortcutPressed(object? sender, KeyboardShortcutService.ShortcutEventArgs e)
    {
        try
        {
            await HandleShortcutPressedAsync(e);
        }
        catch (Exception ex) when (OptionalAssemblyGuard.IsLoadFailure(ex))
        {
            // Never `ex.Message`: a FileLoadException message carries the installed
            // path, and that path holds the user's Windows account name.
            OptionalAssemblyGuard.MarkUnavailable(
                OptionalAssemblyGuard.AppClassificationAssembly, ex, "shortcut_pressed");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.recordingStartFailed"),
                showSettingsButton: false));
        }
    }

    internal bool CanCancelShortcut() =>
        IsRecording || IsTranscribing || _pendingRecordingStart is { Abandoned: false };

    private async Task HandleShortcutPressedAsync(KeyboardShortcutService.ShortcutEventArgs e)
    {
        switch (e.Name)
        {
            case "pushToTalk":
                _pushToTalkMonitor.HandleMouseButton(down: true);
                break;
            case "toggle":
                _transcriptionOrchestrator.PrewarmCloudConnectionIfActive(SelectedMode);
                if (_hotkeyBlocked || IsTranscribing)
                {
                    _toggleShortcutHeld = true;
                    return;
                }

                // DEBOUNCE CHECK: Prevent race conditions from rapid key presses
                // When shortcuts are pressed faster than 1 second apart, subsequent presses
                // are ignored to allow the first operation to complete properly
                if (_lastToggleTime.HasValue)
                {
                    var timeSinceLastToggle = DateTime.Now - _lastToggleTime.Value;
                    if (timeSinceLastToggle.TotalMilliseconds < DebounceIntervalMs)
                    {
                        LoggingService.Debug($"Ignoring rapid toggle (pressed {timeSinceLastToggle.TotalMilliseconds:F0}ms after previous)");
                        return;
                    }
                }

                _toggleShortcutHeld = true;
                _lastToggleTime = DateTime.Now;

                if (IsRecording) await StopRecordingAndTranscribeAsync();
                else if (_pendingRecordingStart is { Abandoned: false }) AbandonPendingRecordingStart("toggle shortcut");
                else await StartRecordingAsync();
                break;
            case "cancel":
                if (IsRecording || IsTranscribing) await HandleCancelRequest();
                else AbandonPendingRecordingStart("cancel shortcut");
                break;
            case "changeMode":
                // CycleMode goes through TrySelectMode, which refuses while the
                // first-run window owns the Mode row. A toast for a change that
                // did not happen (and which would draw behind a modal anyway)
                // is worse than silence.
                if (CycleMode())
                    ShowModeToastRequested?.Invoke(this, SelectedMode?.Name ?? "Default");
                break;
        }
    }

    private void OnShortcutReleased(object? sender, KeyboardShortcutService.ShortcutEventArgs e)
    {
        if (e.Name == "pushToTalk") _pushToTalkMonitor.HandleMouseButton(down: false);
        if (e.Name == "toggle")
        {
            _toggleShortcutHeld = false;
        }
    }

    /// <summary>
    /// The toggle shortcut is held, so push-to-talk must not act. A modifier-only
    /// toggle (Ctrl+Alt) raises Pressed only on its release (#1497), so while it
    /// is still down the flag is not set yet; the service answers for that window.
    /// </summary>
    private bool IsToggleShortcutHeld =>
        _toggleShortcutHeld || _shortcutService.IsModifierOnlyChordHeld("toggle");

    private async void OnPushToTalkPressed(object? sender, EventArgs e)
    {
        // async void event handler: any exception escaping the awaits below would be
        // rethrown on the SynchronizationContext and crash the process. Catch here so a
        // device/OCR/audio failure becomes a logged error and the monitor returns to idle.
        try
        {
            _transcriptionOrchestrator.PrewarmCloudConnectionIfActive(SelectedMode);
            if (_hotkeyBlocked || IsToggleShortcutHeld) return;
            if (!IsRecording)
            {
                await StartRecordingAsync(fromPushToTalk: true);

                // If recording failed to start (early return in StartRecordingAsync),
                // reset the monitor so it doesn't carry stale PttActive/LatchActive state.
                // Not while a newer press's start is pending: the monitor is tracking that
                // key now, and a reset would lose its release (#3018).
                if (!IsRecording && _pendingRecordingStart?.FromPushToTalk != true) _pushToTalkMonitor.ResetToIdle();
            }
            else
            {
                // Already recording — reset monitor to prevent stale state
                // (matches macOS AudioRecordingManager behavior)
                _pushToTalkMonitor.ResetToIdle();
            }
        }
        catch (Exception ex)
        {
            LoggingService.Error($"OnPushToTalkPressed: unhandled error - {ex.Message}", ex);
            if (!IsRecording && _pendingRecordingStart?.FromPushToTalk != true) _pushToTalkMonitor.ResetToIdle();
        }
    }

    private async void OnPushToTalkReleased(object? sender, EventArgs e)
    {
        // async void event handler: catch so a failure in the stop/transcribe path is
        // logged instead of crashing the process via the SynchronizationContext.
        try
        {
            if (_hotkeyBlocked || IsToggleShortcutHeld) return;
            if (IsRecording) await StopRecordingAndTranscribeAsync();
            else if (_pendingRecordingStart?.FromPushToTalk == true) AbandonPendingRecordingStart("push-to-talk release");
        }
        catch (Exception ex)
        {
            LoggingService.Error($"OnPushToTalkReleased: unhandled error - {ex.Message}", ex);
            _pushToTalkMonitor.ResetToIdle();
        }
    }

    private async void OnPushToTalkInterfered(object? sender, EventArgs e)
    {
        // async void event handler: catch so a failure in the cancel path is logged
        // instead of crashing the process via the SynchronizationContext.
        try
        {
            if (_hotkeyBlocked || IsToggleShortcutHeld) return;
            if (IsRecording) await CancelRecordingAsync();
            else if (_pendingRecordingStart?.FromPushToTalk == true) AbandonPendingRecordingStart("push-to-talk interference");
        }
        catch (Exception ex)
        {
            LoggingService.Error($"OnPushToTalkInterfered: unhandled error - {ex.Message}", ex);
            _pushToTalkMonitor.ResetToIdle();
        }
    }

    /// <summary>
    /// Ends a start that is still waiting for its model (#3018): it finishes the load, so
    /// the model is warm for the next dictation, and then leaves the microphone closed.
    /// </summary>
    private void AbandonPendingRecordingStart(string reason)
    {
        if (_pendingRecordingStart is not { Abandoned: false } start) return;

        start.Abandoned = true;
        LoggingService.Info($"MainViewModel: Recording start abandoned before the microphone opened ({reason})");
    }

    /// <param name="fromPushToTalk">The push-to-talk key is held for this start, so its release abandons it.</param>
    public async Task StartRecordingAsync(bool fromPushToTalk = false)
    {
        // ONBOARDING EXCLUSIVITY. The global toggle shortcut is a process-wide
        // WH_KEYBOARD_LL hook, so WPF modality cannot reach it: without this guard
        // the hotkey opens a second recorder on the microphone the onboarding
        // level meter already has open, spends Cloud credits and writes a History
        // row against the half-staged Mode. The guard belongs HERE, at the single
        // entry point every caller funnels through (toggle, push to talk, the tray
        // item, a future hotkey variant), not on each caller.
        if (OnboardingSession.IsActive)
        {
            LoggingService.Info("StartRecordingAsync: Ignored while the onboarding window is open");
            return;
        }

        if (SelectedMode == null)
        {
            LoggingService.Warn($"StartRecordingAsync: No mode selected - ModeCount={Modes.Count}");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.noModeSelected"),
                showSettingsButton: false));
            return;
        }

        if (RefuseDictationBesideFile(SelectedMode)) return;

        // One start at a time (#3018): a second one would open the microphone twice.
        // An abandoned start does not count: a quick tap and then a real press must
        // record, so the new start replaces it and the old one only unwinds.
        if (_pendingRecordingStart is { Abandoned: false })
        {
            LoggingService.Info("StartRecordingAsync: Ignored while another recording start is pending");
            return;
        }

        if (RefuseCloudMode(SelectedMode)) return;

        var start = new PendingRecordingStart(fromPushToTalk);
        _pendingRecordingStart = start;

        var recordingMode = SelectedMode;
        IDisposable? parakeetLease = null;
        void UpdateParakeetLease(Mode mode)
        {
            if (UsesLocalParakeet(mode))
            {
                parakeetLease ??= _parakeetTranscriptionService.ReserveForJob();
            }
            else
            {
                parakeetLease?.Dispose();
                parakeetLease = null;
            }
        }

        try
        {
            DismissCancelConfirmation();
            ActiveRecordingMode = recordingMode;

            LoggingService.LogPerformanceMarker("Recording", "StartRecordingAsync invoked");

            // Capture the foreground window before any UI is shown.
            // The clipboard session starts later, after model readiness checks, so failed starts
            // do not cancel pending clipboard restoration from the previous recording.
            _pasteService?.CaptureForegroundWindow();

            if (SelectedAudioDevice == null
                && !await RecordingStartRules.WaitForMicrophoneAsync(LookForMicrophoneAgain, () => start.Abandoned))
            {
                if (start.Abandoned) return;

                LoggingService.Warn($"StartRecordingAsync: No audio device - DeviceCount={AudioDevices.Count}");
                CleanupFailedRecordingStart();
                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("errors.noMicrophone"),
                    showSettingsButton: false));
                return;
            }

            // Reserve before checking readiness so an idle reload cannot replace the model.
            UpdateParakeetLease(recordingMode);

            // After idle shutdown, overlap native loading with context capture
            // and microphone setup as well as the recording itself.
            if (recordingMode.ProviderType != "cloud" && recordingMode.LocalEngine != "parakeet"
                && IsLocalProviderReady(recordingMode))
                _transcriptionService.PrewarmSelectedModel();

            // Capture application context BEFORE showing overlay (overlay steals focus).
            // Guarded: see CaptureApplicationContextAsync (HYPERWHISPER-Y5).
            await (CaptureRecordingContextOverride?.Invoke(recordingMode)
                ?? TryCaptureApplicationContextAsync(recordingMode));
            if (start.Abandoned) return;

            if (recordingMode.ProviderType != "cloud" && !IsLocalProviderReady(recordingMode))
            {
                var readyMode = await LoadModelForRecordingAsync(recordingMode, start, UpdateParakeetLease);
                if (start.Abandoned) return;
                if (readyMode == null)
                {
                    CleanupFailedRecordingStart();
                    return;
                }

                if (!ReferenceEquals(readyMode, recordingMode))
                {
                    if (RefuseCloudMode(readyMode))
                    {
                        CleanupFailedRecordingStart();
                        return;
                    }

                    DropScreenOcrTheModeDoesNotWant(readyMode);
                }

                recordingMode = readyMode;
                ActiveRecordingMode = readyMode;
            }

            if (UsesLocalParakeet(recordingMode))
            {
                _parakeetRecordingLease = parakeetLease;
                parakeetLease = null;
            }
        }
        catch
        {
            // A newer press may already own the file gate.
            if (ReferenceEquals(_pendingRecordingStart, start)) ActiveRecordingMode = null;
            throw;
        }
        finally
        {
            parakeetLease?.Dispose();
            if (ReferenceEquals(_pendingRecordingStart, start))
            {
                _pendingRecordingStart = null;
                if (start.Abandoned)
                {
                    _capturedApplicationContext = null;
                    ActiveRecordingMode = null;
                }
            }
        }

        AudioEnvironmentService.AudioEnvironmentRestoreClaim? audioRestoreClaim = null;

        try
        {
            // CLIPBOARD PRESERVATION - STEP 1: Capture clipboard content only once
            // recording is ready to start.
            _pasteService?.StartRecordingSession();
            RaiseMicrophoneCaptureStarting();
            SuspendMicrophoneKeepWarm();

            if (SettingsService.Instance.AutoIncreaseMicVolume)
                DictationRecorder.BoostMicVolume(SelectedAudioDevice.DeviceNumber);

            audioRestoreClaim = AudioEnvironmentService.Instance.ClaimRestoreOwnershipForRecording();
            _audioEnvironmentState = audioRestoreClaim.InheritedRestoreState;
            DictationRecorder.CaptureLost -= OnCaptureLost;
            DictationRecorder.CaptureLost += OnCaptureLost;
            DictationRecorder.StartRecording(SelectedAudioDevice.DeviceNumber);
        }
        catch (Exception ex)
        {
            LoggingService.Error($"StartRecordingAsync: Recording start failed - {ex.Message}");
            CleanupFailedRecordingStart();

            ShowErrorToastRequested?.Invoke(this, MicrophoneFailureToast(
                Loc.S("errors.recordingStartFailed"),
                MicrophonePrivacyService.IsBlocked()));
            return;
        }

        _recordingModeChanged = false;
        _undeliveredText = null;
        _pendingRetry = null;
        IsRecording = true;
        ShowJobStatus("recording.state.recording");
        SoundEffectsService.Instance.PlayStartSound();
        _audioEnvironmentState = AudioEnvironmentService.Instance.PrepareForRecording(audioRestoreClaim!);
        ShowOverlayRequested?.Invoke(this, EventArgs.Empty);
        RecordingDuration = TimeSpan.Zero;
        // The cap is read here, once: changing it in Settings during this recording
        // applies from the next one, as on macOS.
        var durationGuard = new RecordingDurationGuard(_settingsService.MaxRecordingDurationSeconds);
        _durationGuard = durationGuard;
        _durationTimer?.Dispose();
        _durationTimer = new System.Timers.Timer(100);
        _durationTimer.Elapsed += (s, e) =>
        {
            // A queued tick can still run after its timer is stopped. Read the duration
            // first: if the guard is current after that, the duration is this recording's.
            var elapsed = DictationRecorder.Duration;
            if (!durationGuard.IsCurrent(_durationGuard))
            {
                return;
            }

            RecordingDuration = elapsed;
            CheckRecordingDurationLimit(durationGuard, elapsed);
        };
        _durationTimer.Start();
    }

    /// <summary>
    /// Run <paramref name="action"/> on the UI dispatcher: posted via BeginInvoke
    /// from background threads, invoked inline when already on the UI thread (or
    /// when no dispatcher exists).
    /// </summary>
    private static void DispatchToUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private void CheckRecordingDurationLimit(RecordingDurationGuard guard, TimeSpan elapsed)
    {
        if (!IsRecording || !guard.TryTrip(elapsed, _durationGuard))
        {
            return;
        }

        LoggingService.Warn($"Recording duration limit reached ({guard.LimitSeconds}s); auto-stopping session");
        SentryService.AddBreadcrumb("recording_duration_limit_reached", "audio.recording");

        // The async helper re-checks recording state once on the UI thread —
        // the session may have stopped, or a new one started, between this tick and the dispatch.
        DispatchToUi(() => _ = AutoStopRecordingAfterDurationLimitAsync(guard));
    }

    private async Task AutoStopRecordingAfterDurationLimitAsync(RecordingDurationGuard guard)
    {
        if (!guard.IsCurrent(_durationGuard) || !IsRecording || IsTranscribing)
        {
            return;
        }

        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
            Loc.S("errors.recordingDurationLimit", RecordingDurationLimit.WholeMinutes(guard.LimitSeconds)),
            showSettingsButton: false));
        await StopRecordingAndTranscribeAsync();
    }

    private void OnCaptureLost() => DispatchToUi(() => _ = StopAfterCaptureLostAsync());

    /// <summary>
    /// The microphone went away mid-recording and no other input could be opened. As on
    /// macOS (handleRecordingCaptureLost): say so, and transcribe the audio so far.
    /// </summary>
    private async Task StopAfterCaptureLostAsync()
    {
        // The recording may have ended, and a new one started, before this ran.
        if (!IsRecording || _isStoppingRecording || !DictationRecorder.IsCaptureLost)
        {
            return;
        }

        LoggingService.Error("Microphone lost mid-recording and no input could be reopened; ending the recording");
        SentryService.AddBreadcrumb("recording_capture_lost", "audio.recording");
        ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
            Loc.S("errors.noMicrophone"),
            showSettingsButton: false));
        await StopRecordingAndTranscribeAsync();
    }

    /// <summary>
    /// Refuses a cloud mode that cannot transcribe now, before the user speaks: no network,
    /// or no key or account for the mode's provider (macOS validateAPIKeys). A missing key
    /// for post-processing alone does not stop a recording. True when it was refused.
    /// </summary>
    private bool RefuseCloudMode(Mode mode)
    {
        var block = CloudStartBlockOverride?.Invoke(mode) ?? CloudStartBlockFor(mode);
        if (block == CloudStartBlock.None) return false;

        LoggingService.Warn($"StartRecordingAsync: Cloud mode refused before recording ({block})");
        var provider = CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider);
        ShowErrorToastRequested?.Invoke(this, block == CloudStartBlock.Offline
            ? new ErrorToastEventArgs(Loc.S("alerts.api.internet.offline"), showSettingsButton: false)
            : TranscriptionFailureToast(new TranscriptionException(
                WindowsLocalApiBackend.UsesCloudAccountKey(provider)
                    ? TranscriptionErrorCode.CloudAccountRequired
                    : TranscriptionErrorCode.ApiKeyMissing,
                "The mode's provider has no credential",
                provider.GetDisplayName())));
        return true;
    }

    private CloudStartBlock CloudStartBlockFor(Mode mode)
    {
        if (mode.ProviderType != "cloud") return CloudStartBlock.None;

        var provider = CloudTranscriptionProviderExtensions.FromModeCloudProvider(mode.CloudProvider);
        return RecordingStartRules.BlockFor(
            cloudMode: true,
            online: IsOnline(),
            // An unknown provider needs no key: the transcription names that problem itself.
            credentialPresent: WindowsLocalApiBackend.UsesCloudAccountKey(provider)
                ? CloudAccountKeyPresent()
                : !provider.RequiresApiKey() || ModelStatusApiKeys.HasApiKey(provider));
    }

    /// <summary>Whether any network is connected. A connected network without internet counts as online.</summary>
    private bool IsOnline() =>
        (IsOnlineOverride ?? System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable)();

    private bool LookForMicrophoneAgain()
    {
        (RefreshMicrophonesOverride ?? RefreshAudioDevicesPreservingSelection)();
        return SelectedAudioDevice != null;
    }

    /// <summary>How many loads a dictation start tries before it gives up (#1609).</summary>
    private const int MaxRecordingModelLoadAttempts = 3;

    /// <summary>
    /// Loads the local model a dictation start needs, and returns the mode the
    /// recording is for once that mode's engine is ready; null after a toast, or when
    /// the start was abandoned during the load.
    ///
    /// The load can wait out a whole Whisper file job (#1534), and the user can
    /// switch mode during it. <see cref="LoadModelAsync"/> loads for the mode
    /// selected NOW, so the recording follows the selection: nothing has been
    /// captured yet. The engine is then checked again, because a load can return
    /// without one (#1609): a Parakeet load the switch superseded starts no
    /// daemon, and recording anyway failed the transcription at stop. A switch
    /// back mid-load can leave the engine down again, so it loads again, a few
    /// times at most.
    /// </summary>
    private async Task<Mode?> LoadModelForRecordingAsync(
        Mode recordingMode, PendingRecordingStart start, Action<Mode> updateParakeetLease)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (!IsLocalModelDownloaded(recordingMode))
            {
                var modelName = LocalModelLabel(recordingMode);
                LoggingService.Warn($"StartRecordingAsync: Model not downloaded - {modelName}");
                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("errors.modelNotDownloaded", modelName),
                    showSettingsButton: false));
                return null;
            }

            try
            {
                // LoadModelAsync follows the selection, which can change during context capture.
                updateParakeetLease(SelectedMode ?? recordingMode);
                await LoadModelAsync();
            }
            catch (Exception ex)
            {
                LoggingService.Error($"StartRecordingAsync: Model load failed - {ex.Message}");
                if (start.Abandoned) return null;
                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("errors.modelLoadFailed"),
                    showSettingsButton: false));
                return null;
            }

            // The user stopped during the load: no further load, no toast (#3018).
            if (start.Abandoned) return null;

            var selected = SelectedMode;
            if (selected != null && !ReferenceEquals(selected, recordingMode))
            {
                LoggingService.Info("StartRecordingAsync: Mode changed while the model loaded; recording for the selected mode");
                recordingMode = selected;
            }

            // A switch during the load can land on an already warm daemon.
            updateParakeetLease(recordingMode);
            if (recordingMode.ProviderType == "cloud" || IsLocalProviderReady(recordingMode))
            {
                return recordingMode;
            }

            if (attempt >= MaxRecordingModelLoadAttempts)
            {
                LoggingService.Error($"StartRecordingAsync: Model still not ready after {attempt} loads - {LocalModelLabel(recordingMode)}");
                ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                    Loc.S("errors.modelLoadFailed"),
                    showSettingsButton: false));
                return null;
            }

            LoggingService.Info("StartRecordingAsync: Model not ready after the load; loading again");
        }
    }

    // =========================================================================
    // APPLICATION CONTEXT CAPTURE (HYPERWHISPER-Y5)
    //
    // Application context is an OPTIONAL enrichment for post-processing prompts.
    // It is backed by HyperWhisper.AppClassification, which Windows Application
    // Control can block on an individual machine. A blocked load used to take the
    // whole recording start with it: the CLR loads an assembly while it PREPARES a
    // method — before any `try` in it could run. The FileLoadException escaped the
    // async void shortcut handler and the user could not record at all.
    //
    // The two Capture* methods below are NoInlining and are called only after the
    // guard says the assembly loads. That alone was not enough (#960): while
    // ApplicationContext.AppType was an auto-property, its AppType backing field
    // put the assembly into the class LAYOUT, and every method that stored, passed
    // or tested an ApplicationContext — `_capturedApplicationContext = null` in
    // TryCaptureApplicationContextAsync included — failed to prepare. The property
    // is now backed by an int, so only a read of AppType itself needs the assembly.
    // See Services/OptionalAssemblyGuard.cs.
    // =========================================================================

    /// <summary>
    /// Captures the foreground application context and, when the mode asks for it,
    /// the screen OCR text. Leaves the context null when
    /// HyperWhisper.AppClassification cannot load on this machine.
    /// </summary>
    /// <remarks>
    /// The screen OCR text is parked on <c>ApplicationContext</c>, so it is
    /// captured only when that type can load. The stage slug says whether this
    /// recording asked for OCR, so a skipped OCR capture is visible in the log and
    /// in Sentry rather than silent.
    /// </remarks>
    private Task TryCaptureApplicationContextAsync(Mode recordingMode)
    {
        // The context belongs to THIS recording. Clear the previous one before the
        // guard decides anything: a skipped or failed capture must not forward the
        // last recording's application into this one's post-processing prompt.
        _capturedApplicationContext = null;

        var wantsScreenOcr = recordingMode.EnableScreenOCR && recordingMode.PostProcessingMode != 0;
        var stage = wantsScreenOcr ? "start_recording_with_screen_ocr" : "start_recording";

        return OptionalAssemblyGuard.TryRunAsync(
            OptionalAssemblyGuard.AppClassificationAssembly,
            stage,
            () => CaptureApplicationContextAsync(recordingMode));
    }

    /// <summary>
    /// The same guard for a flow that captures no screen OCR text.
    /// </summary>
    private void TryCaptureApplicationContext(string stage)
    {
        _capturedApplicationContext = null;

        OptionalAssemblyGuard.TryRun(
            OptionalAssemblyGuard.AppClassificationAssembly,
            stage,
            CaptureApplicationContext);
    }

    /// <summary>
    /// Warning: do not inline this method and do not name
    /// <c>ApplicationContext</c> in its callers. Both put the optional assembly
    /// back into a method that must stay preparable on a machine that blocks it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CaptureApplicationContext() =>
        // ast-grep-ignore: no-unguarded-optional-assembly-use -- this IS the guarded boundary, reached only through OptionalAssemblyGuard.TryRun.
        _capturedApplicationContext = ApplicationContextService.Instance.GatherContext();

    /// <summary>
    /// Warning: do not inline this method and do not name
    /// <c>ApplicationContext</c> in its callers. See
    /// <see cref="CaptureApplicationContext"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task CaptureApplicationContextAsync(Mode recordingMode)
    {
        CaptureApplicationContext();

        // Capture screen OCR text if enabled on this mode.
        if (recordingMode.EnableScreenOCR && recordingMode.PostProcessingMode != 0)
        {
            // ast-grep-ignore: no-unguarded-optional-assembly-use -- this IS the guarded boundary, reached only through OptionalAssemblyGuard.TryRunAsync.
            var context = _capturedApplicationContext ??= new HyperWhisper.Services.ApplicationContext();
            // Kept in a local across the wait: a newer start may own the field by the time
            // this start's screen has been read (#3018).
            var screenText = await ScreenOCRCaptureService.Instance.CaptureAndOcrAsync();
            context.ScreenOCRText = screenText;
            if (screenText != null)
            {
                LoggingService.Info($"Screen OCR captured: {screenText.Length} characters");
            }
        }
    }

    /// <summary>
    /// The context was captured for the mode selected at the hotkey, and the
    /// recording can move to another mode while its model loads (#1609). Screen
    /// OCR is the one part a mode gates, so a mode that did not ask for it must
    /// not send it in its prompt. A mode that asks for it and had none gets none:
    /// a capture now would read the window the user switched mode in.
    /// </summary>
    private void DropScreenOcrTheModeDoesNotWant(Mode recordingMode)
    {
        if (recordingMode.EnableScreenOCR && recordingMode.PostProcessingMode != 0) return;
        if (_capturedApplicationContext?.ScreenOCRText == null) return;

        LoggingService.Info("StartRecordingAsync: The selected mode does not use screen OCR; dropped the text captured for the previous mode");
        _capturedApplicationContext.ScreenOCRText = null;
    }

    private void CleanupFailedRecordingStart()
    {
        ReleaseParakeetRecordingLease();
        DictationRecorder.RestoreMicVolume();
        RestoreAudioEnvironment();
        ResumeMicrophoneKeepWarm();
        _pasteService?.EndRecordingSession();
        _capturedApplicationContext = null;
        ActiveRecordingMode = null;
    }


    /// <param name="immediate">Cancel paths: end a muffle at once instead of gliding it open.</param>
    private void RestoreAudioEnvironment(bool immediate = false)
    {
        var state = _audioEnvironmentState;
        if (state == null)
            return;

        _audioEnvironmentState = null;
        AudioEnvironmentService.Instance.ScheduleRestoreAfterRecording(state, immediate);
    }

    private Task RestoreAudioEnvironmentImmediatelyAsync()
    {
        var state = _audioEnvironmentState;
        _audioEnvironmentState = null;
        return AudioEnvironmentService.Instance.RestoreAfterRecordingImmediatelyAsync(state);
    }

    private void UpdateMicrophoneKeepWarm()
    {
        MicrophoneKeepWarmService.Instance.Configure(
            _settingsService.KeepMicrophoneWarm,
            SelectedAudioDevice?.DeviceNumber);
    }

    private void SuspendMicrophoneKeepWarm()
    {
        MicrophoneKeepWarmService.Instance.SuspendForRecording();
    }

    private void ResumeMicrophoneKeepWarm()
    {
        MicrophoneKeepWarmService.Instance.ResumeAfterRecording(SelectedAudioDevice?.DeviceNumber);
    }


    [RelayCommand]
    public async Task StopRecordingAndTranscribeAsync()
    {
        LoggingService.LogPerformanceMarker("TranscriptionFlow", "StopRecordingAndTranscribeAsync invoked");
        var recordingMode = ActiveRecordingMode ?? SelectedMode;
        if (recordingMode == null)
        {
            LoggingService.Warn("StopRecordingAndTranscribeAsync: No active recording mode");
            ShowErrorToastRequested?.Invoke(this, new ErrorToastEventArgs(
                Loc.S("errors.noModeSelected"),
                showSettingsButton: false));
            return;
        }

        if (_isStoppingRecording)
        {
            LoggingService.Debug("StopRecordingAndTranscribeAsync: stop already in progress; ignoring duplicate request");
            return;
        }

        _isStoppingRecording = true;
        DismissCancelConfirmation();

        _durationGuard = null;
        _durationTimer?.Stop();
        var hangWatch = Stopwatch.StartNew();
        var hangCts = new CancellationTokenSource();
        var transcriptionCts = new CancellationTokenSource();
        _activeTranscriptionCts = transcriptionCts;
        Transcript? transcript = null;
        string? permanentAudioPath = null;
        SilenceTrimOutcome? silenceTrim = null;
        var transcriptDeleted = false;
        _ = WarnOnSlowTranscriptionAsync(recordingMode, hangCts.Token);

        _hotkeyBlocked = true;
        LoggingService.LogPerformanceMarker("TranscriptionFlow", "Hotkey blocked");

        try
        {
            IsTranscribing = true;
            AdvanceJobStatus("recording.state.transcribing");
            LoggingService.LogPerformanceMarker("TranscriptionFlow", "Entered transcribing state");
            ShowTranscribingRequested?.Invoke(this, EventArgs.Empty);

            // STEP 1: Stop recording and get the audio file path
            // Uses Result<T> pattern to handle both success and failure cases explicitly
            var recordedFor = DictationRecorder.Duration;
            var stopResult = DictationRecorder.StopRecording();
            DictationRecorder.RestoreMicVolume();
            RestoreAudioEnvironment();
            ResumeMicrophoneKeepWarm();
            IsRecording = false;
            transcriptionCts.Token.ThrowIfCancellationRequested();

            // Play stop sound on successful recording stop (not on cancel)
            if (stopResult.IsSuccess) SoundEffectsService.Instance.PlayStopSound();

            // RESULT HANDLING: Check if recording stopped successfully
            if (stopResult.IsFailure)
            {
                LoggingService.Warn($"TranscriptionFlow: StopRecording failed - {stopResult.Error}");
                HideOverlayRequested?.Invoke(this, EventArgs.Empty);
                _hotkeyBlocked = false;
                IsTranscribing = false;
                _toggleShortcutHeld = false;
                _shortcutService.ResetKeyboardState();
                hangCts.Cancel();
                return;
            }

            var tempAudioPath = stopResult.Value!;

            // A tap under one second is a slip: no request, no History row and no message,
            // as on macOS. The finally below ends the session.
            if (RecordingDurationLimit.IsTooShort(recordedFor))
            {
                LoggingService.Info($"TranscriptionFlow: Recording too short ({recordedFor.TotalSeconds:F2}s); discarding it");
                HideOverlayRequested?.Invoke(this, EventArgs.Empty);
                DeleteDiscardedRecording(tempAudioPath);
                return;
            }

            // EMPTY CAPTURE GUARD (#750): the device sent no frames, so the file is a
            // bare WAV header. Uploading it spends a request and comes back as "No
            // speech detected", which blames the user for the device's fault.
            if (AudioRecorderService.IsEmptyCapture(DictationRecorder.CapturedAudioBytes))
            {
                try
                {
                    // No audio path: there is no audio to keep, and a saved header
                    // would offer a History Retry that uploads it after all.
                    transcript = await CreateProcessingTranscriptOffUiThreadAsync(
                        RecordingDuration.TotalSeconds,
                        recordingMode.Name,
                        audioFilePath: null);
                    FailEmptyCapture(transcript, tempAudioPath, recordingMode);
                }
                finally
                {
                    DeleteDiscardedRecording(tempAudioPath);
                }
                return;
            }

            // HISTORY INTEGRATION - STEP 1: Save audio to permanent location
            // Move audio from temp to %LOCALAPPDATA%\HyperWhisper\Audio\ for history and retry
            permanentAudioPath = HistoryService.Instance.SaveAudioFile(tempAudioPath);
            transcriptionCts.Token.ThrowIfCancellationRequested();
            try
            {
                var fileInfo = new FileInfo(permanentAudioPath);
                LoggingService.Info($"TranscriptionFlow: Audio saved to history ({LoggingService.DescribePath(permanentAudioPath)}, {fileInfo.Length:N0} bytes, {RecordingDuration.TotalSeconds:F2}s)");
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"TranscriptionFlow: Unable to log audio file info: {ex.Message}");
            }

            // HISTORY INTEGRATION - STEP 2: Create processing transcript immediately
            // This appears in History view with "Processing..." status right away.
            // Off the UI thread (#1589): a locked database makes the insert wait 30 s.
            transcript = await CreateProcessingTranscriptOffUiThreadAsync(
                RecordingDuration.TotalSeconds,
                recordingMode.Name,
                permanentAudioPath);
            transcriptionCts.Token.ThrowIfCancellationRequested();

            var readable = await RecordingBecomesReadableAsync(permanentAudioPath);
            transcriptionCts.Token.ThrowIfCancellationRequested();
            if (!readable)
            {
                OfferRetryOfUnreadableRecording(transcript, recordingMode);
                return;
            }

            await LoadModelForChangedModeAsync(recordingMode);
            transcriptionCts.Token.ThrowIfCancellationRequested();

            // VAD SILENCE TRIMMING (Remove silence before transcription), as macOS
            // RecordingTranscriptionFlow+StopRecording: recordings of 30 s or more are
            // transcribed from a copy with the silence removed. Any failure, or a trim
            // that does not pass the macOS checks, transcribes the original. The finally
            // below keeps the copy on the History row, beside the original.
            // After the row exists: a crash while a long recording is trimmed must not leave
            // its audio without one.
            silenceTrim = await SilenceTrimService.TrimForTranscriptionAsync(
                permanentAudioPath, RecordingDuration.TotalSeconds, "Recording", transcriptionCts.Token);
            transcriptionCts.Token.ThrowIfCancellationRequested();

            LoggingService.LogPerformanceMarker("TranscriptionFlow", "Transcription start");

            // STEP 3: Perform transcription via orchestrator
            // The orchestrator handles cloud/local routing, post-processing, and vocabulary replacements
            var vocabulary = _vocabularyService.GetVocabularyWords(100);
            var providerStopwatch = Stopwatch.StartNew();

            // Show enhancing status if post-processing is enabled
            if (recordingMode.PostProcessingMode != 0)
            {
                ShowStatusRequested?.Invoke(this, Loc.S("recording.state.enhancing"));
            }

            // Read before the request: an edit to the mode while it runs must not relabel the row.
            var modelLabel = WindowsTranscriptionLabels.CaptureForHistory(recordingMode);
            var result = TranscribeRecordingOverride != null
                ? await TranscribeRecordingOverride(silenceTrim.TranscriptionPath, recordingMode)
                : await _transcriptionOrchestrator.TranscribeAsync(
                    silenceTrim.TranscriptionPath,
                    recordingMode,
                    vocabulary,
                    localTranscriptionProvider: GetLocalProvider(recordingMode),
                    applicationContext: _capturedApplicationContext,
                    cancellationToken: transcriptionCts.Token,
                    // Already tracked above (logged a few lines earlier) for the
                    // same audio content — avoids AssemblyAIService re-reading the
                    // file a second time just for its sync-eligibility gate. This
                    // is the PRIMARY target of the sub-120s sync fast path (the
                    // most latency-sensitive flow), so it must forward the known
                    // duration the same way the file-import call site does.
                    knownDurationSeconds: silenceTrim.TranscriptionDurationSeconds,
                    recordingId: transcript.RecordingId);
            transcriptionCts.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(_activeTranscriptionCts, transcriptionCts))
            {
                _activeTranscriptionCts = null;
            }

            providerStopwatch.Stop();
            LoggingService.Info($"TranscriptionFlow: Transcription completed in {providerStopwatch.ElapsedMilliseconds}ms via {result.TranscriptionProvider}");

            ApplyTranscriptionResult(transcript, result);
            // Option A: save the model with the row so History can draw logo + model + badge.
            WindowsTranscriptionLabels.Stamp(transcript, modelLabel, result.Diagnostics?.BackendSttProvider);

            // STEP 6: Smart paste FIRST, then persist to DB (paste is latency-critical)
            string spacedText = PrepareInsertText(recordingMode, result);
            var (pasteResult, autoPasteLostTranscript) = await DeliverInsertTextAsync(spacedText);

            SettleClipboard(pasteResult, spacedText);

            // Persist the terminal transcript status after paste. If this write
            // fails, the finally safety net below will retry before the flow exits.
            try
            {
                HistoryService.Instance.UpdateTranscript(transcript);
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"History terminal update failed after paste; retrying from safety net: {ex.Message}");
            }

            // Compress audio in background after the terminal status is durable. The
            // finish step writes only the row's audio path, from the thread pool, and
            // never mutates `transcript`: the History page shares that instance (#1499).
            if (_storageService.StoreAsM4A)
            {
                // FinishRecordingCompressionAsync never throws, so nothing is left unobserved.
                _ = FinishRecordingCompressionAsync(
                    StartRecordingCompression(_storageService.TryConvertWavToM4A, permanentAudioPath),
                    transcript.Id,
                    HistoryService.Instance.UpdateAudioFilePath,
                    HistoryService.Instance.DeleteAudioFile);
            }
            LoggingService.LogPerformanceMarker("TranscriptionFlow", "Paste done, history save attempted");

            // The success state holds for its 400 ms on a deferred hide,
            // NOT on an await here: an await kept the hotkey blocked until the
            // animation ended and dropped a quick second dictation (#983). The
            // finally below now runs at once, and the overlay's next show cancels the hide.
            if (!ShowPasteEndState(pasteResult))
            {
                // A failed Ctrl+V was normalised to CopiedToClipboard above (#905).
                // Of what stays Failed, a refused clipboard write reached nothing
                // and is reported; a gate refusal or empty text stay silent.
                if (pasteResult == SmartPasteResult.Failed && autoPasteLostTranscript)
                    ReportUndeliveredTranscript();
                HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) when (transcriptionCts.IsCancellationRequested)
        {
            LoggingService.Info("TranscriptionFlow: Transcription cancelled by user");
            HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            StatusText = CancelledStatusText(cancelledFileTranscription: false);
            if (transcript != null)
            {
                // A delete SQLite refused (#974) keeps the row, as main did: the failed
                // Result leaves transcriptDeleted false, so the finally safety net marks the
                // row terminal. HistoryService already logged it.
                var deleteResult = HistoryService.Instance.DeleteTranscript(transcript.Id);
                transcriptDeleted = deleteResult.IsSuccess && deleteResult.Value;
            }
            else if (!string.IsNullOrEmpty(permanentAudioPath))
            {
                HistoryService.Instance.DeleteAudioFile(permanentAudioPath);
            }
        }
        catch (Exception ex)
        {
            HideOverlayRequested?.Invoke(this, EventArgs.Empty);

            // Show user-friendly error toast based on exception type
            if (ex is TranscriptionException txEx)
            {
                if (txEx.Code == TranscriptionErrorCode.NoSpeechDetected)
                {
                    // No transcript/audio path to guard against means nothing was
                    // suppressed, so the failure is treated as written and the user
                    // still sees it.
                    var failureWritten = transcript == null || string.IsNullOrEmpty(permanentAudioPath)
                        || MarkTranscriptAsNoSpeechFailure(transcript, txEx);

                    // Skip the diagnostic capture if the guard no-op'd because the
                    // transcript was already persisted as Completed by another path.
                    if (failureWritten && transcript != null && !string.IsNullOrEmpty(permanentAudioPath))
                    {
                        TranscriptionDiagnosticsService.CaptureNoSpeechDiagnostic(
                            transcriptId: transcript.Id,
                            audioPath: permanentAudioPath,
                            fallbackDurationSeconds: RecordingDuration.TotalSeconds,
                            mode: recordingMode,
                            diagnosticStage: "live_recording",
                            diagnosticSource: "provider_no_speech",
                            inputDeviceName: SelectedAudioDevice?.Name,
                            transcriptionProviderDisplayName: txEx.ProviderName,
                            providerDiagnostics: txEx.ProviderDiagnostics,
                            exception: txEx,
                            captureDeviceCount: AudioDevices.Count,
                            deviceSelection: TranscriptionDiagnosticsService.DescribeAudioDeviceSelection(
                                SelectedAudioDevice,
                                AudioDevices,
                                _audioDeviceSelectionReason));
                    }

                    if (failureWritten)
                    {
                        ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(txEx));
                        StatusText = Loc.S("status.failed", txEx.GetUserMessage());
                    }
                    return;
                }

                var failureWrittenForTxEx = transcript == null || MarkTranscriptAsGenericFailure(transcript, txEx);
                if (failureWrittenForTxEx)
                {
                    ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(txEx));
                    StatusText = TranscriptionFailureStatusText(txEx);
                }
            }
            else
            {
                var failureWritten = transcript == null || MarkTranscriptAsGenericFailure(transcript, ex);
                if (failureWritten)
                {
                    ShowErrorToastRequested?.Invoke(this, TranscriptionFailureToast(ex));
                    StatusText = TranscriptionFailureStatusText(ex);
                }
            }
        }
        finally
        {
            // SAFETY NET: Ensure the transcript is never left stuck in Processing.
            // If any code path above returned or threw without writing a terminal
            // status, flip it to Failed here so the History row doesn't spin forever.
            // See tasks/windows/phils-feedback/05-processing-audio-stuck-state.md
            if (!transcriptDeleted)
            {
                EnsureTranscriptTerminalStatus(transcript);
            }

            // After the last write to the row.
            SilenceTrimService.KeepTrimmedCopy(transcriptDeleted ? null : transcript?.Id, silenceTrim);

            _hotkeyBlocked = false;
            LoggingService.LogPerformanceMarker("TranscriptionFlow", "Hotkey unblocked");
            EndJobStatus();
            // Before IsTranscribing: its idle housekeeping may dispose the daemon now.
            ReleaseParakeetRecordingLease();
            IsTranscribing = false;
            LoggingService.LogPerformanceMarker("TranscriptionFlow", $"Exit transcribing state after {hangWatch.ElapsedMilliseconds}ms");
            hangCts.Cancel();
            hangCts.Dispose();
            _toggleShortcutHeld = false;
            _pushToTalkMonitor.Reset();
            _shortcutService.ResetKeyboardState();

            // CLIPBOARD PRESERVATION - STEP 3: End recording session
            // Mark the recording session as complete. This allows the clipboard
            // restoration to clear its saved data after restoration is complete.
            _pasteService?.EndRecordingSession();
            ActiveRecordingMode = null;
            if (ReferenceEquals(_activeTranscriptionCts, transcriptionCts))
            {
                _activeTranscriptionCts = null;
            }
            transcriptionCts.Dispose();
            _isStoppingRecording = false;

            // NOTE: Audio file is no longer deleted - kept for history and retry
        }
    }

    private static void ApplyTranscriptionResult(Transcript transcript, TranscriptionResult result)
    {
        // HISTORY INTEGRATION - STEP 5: Update transcript with success
        // This changes status from "processing" to "completed" in History view
        transcript.Text = result.FinalText;
        transcript.TranscribedText = result.RawText;
        transcript.PostProcessedText = result.PostProcessedText;
        transcript.Status = TranscriptStatus.Completed;
        transcript.TranscriptionProvider = result.TranscriptionProvider;
        transcript.PostProcessingProvider = result.PostProcessingProvider;

        // No local usage recording — local transcription is unlimited (open source).
    }

    private static string PrepareInsertText(Mode recordingMode, TranscriptionResult result)
    {
        string modeLanguage = recordingMode.Language ?? "auto";
        string textToProcess = result.FinalText;
        if (recordingMode.RemoveTrailingPeriod)
        {
            textToProcess = TranscriptionTextProcessing.RemoveTrailingPeriod(textToProcess);
        }

        // AUTOCAPITALIZE INSERT — mirrors macOS RecordingTranscriptionFlow+StopRecording.swift.
        if (SettingsService.Instance.AutocapitalizeInsert)
        {
            var ctx = TextFieldContextHelper.GetFocusedElementContext();
            textToProcess = TranscriptionTextProcessing.ApplyAutocapitalize(textToProcess, ctx);
        }

        return TranscriptionTextProcessing.AppendTrailingSpace(textToProcess, modeLanguage);
    }

    private async Task<(SmartPasteResult Result, bool LostTranscript)> DeliverInsertTextAsync(string spacedText)
    {
        SmartPasteResult pasteResult = SmartPasteResult.Failed;
        // Stays false on the auto-paste-disabled branch, which reports its
        // own refused copy below.
        var autoPasteLostTranscript = false;
        if (SettingsService.Instance.AutoPasteEnabled)
        {
            (pasteResult, autoPasteLostTranscript) = DeliverAutoPasteOverride != null
                ? await DeliverAutoPasteOverride(spacedText)
                : await DeliverAutoPasteAsync(_pasteService, spacedText);
        }
        else
        {
            // The return value decides the result. CopyToClipboard refuses
            // while TextDeliveryGate is up, and reporting "Copied" for text
            // that reached no sink at all is how a transcript gets lost with a
            // success overlay on top of it.
            var copied = _pasteService?.CopyToClipboard(spacedText) ?? false;
            pasteResult = copied ? SmartPasteResult.CopiedToClipboard : SmartPasteResult.Failed;
            LoggingService.Debug(copied
                ? "MainViewModel: Auto-paste disabled, text copied to clipboard only"
                : "MainViewModel: Auto-paste disabled and the clipboard copy was refused; text was not delivered");

            if (!copied)
                ReportUndeliveredTranscript();
        }

        return (pasteResult, autoPasteLostTranscript);
    }

    /// <summary>
    /// Shows the success/copied state <paramref name="pasteResult"/> ends in and
    /// asks the overlay to hide after its hold, without waiting for it (#983).
    /// Returns false when the result shows no end state; the caller hides the
    /// overlay itself.
    /// </summary>
    private bool ShowPasteEndState(SmartPasteResult pasteResult)
    {
        if (DeferredOverlayHide.EndStateFor(pasteResult) is not { } endState)
            return false;

        var show = endState.Kind == OverlayEndKind.Success ? ShowSuccessRequested : ShowCopiedRequested;
        show?.Invoke(this, EventArgs.Empty);
        if (endState.Hold is { } hold) HideOverlayAfterHoldRequested?.Invoke(this, hold);
        return true;
    }

    /// <summary>
    /// CLIPBOARD PRESERVATION - STEP 2: brings the user's clipboard back, but only after a
    /// real paste. Text that was not pasted stays for a manual Ctrl+V and the bar's Copy.
    /// </summary>
    private void SettleClipboard(SmartPasteResult pasteResult, string text)
    {
        _undeliveredText = DeliveryRules.BarStays(pasteResult) ? text : null;
        switch (DeliveryRules.ClipboardAfter(pasteResult))
        {
            case ClipboardAfterDelivery.RestoreUserContent:
                _pasteService?.ScheduleClipboardRestore();
                break;
            case ClipboardAfterDelivery.KeepTranscript:
                _pasteService?.KeepTranscriptOnClipboard();
                break;
        }
    }

    /// <summary>The text the recording bar's Copy button puts on the clipboard; null when it was pasted.</summary>
    private string? _undeliveredText;

    /// <summary>
    /// Copy on the recording bar: puts the text that was not pasted on the clipboard again,
    /// also after the user copied something else. False when Windows refused the copy.
    /// </summary>
    public bool CopyUndeliveredText()
    {
        if (_undeliveredText is not { } text || _pasteService?.CopyToClipboard(text) != true) return false;

        _pasteService.KeepTranscriptOnClipboard();
        return true;
    }

    /// <summary>Close on the recording bar. The text stays on the clipboard and in History.</summary>
    public void CloseUndeliveredText()
    {
        _undeliveredText = null;
        HideOverlayRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Logs a performance warning when transcription is still pending after 20s
    /// and again after 40s. Cancelled by <paramref name="token"/> once the
    /// transcription flow completes.
    /// </summary>
    private async Task WarnOnSlowTranscriptionAsync(Mode recordingMode, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            if (!token.IsCancellationRequested && IsTranscribing)
            {
                LoggingService.Warn($"[PERF] Transcribing still pending after 20s (mode={recordingMode.ProviderType}, lang={recordingMode.Language})");
            }
            await Task.Delay(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            if (!token.IsCancellationRequested && IsTranscribing)
            {
                LoggingService.Warn($"[PERF] Transcribing still pending after 40s (mode={recordingMode.ProviderType}, lang={recordingMode.Language})");
            }
        }
        catch (TaskCanceledException) { }
    }

    // =========================================================================
    // CANCEL RECORDING
    // Implements macOS-style cancel flow:
    // - Escape pressed during recording triggers HandleCancelRequest()
    // - Recording < 15 seconds: Cancel immediately without confirmation
    // - Recording >= 15 seconds: Show confirmation dialog
    // - Confirmation dialog: "Cancel?" with No (Escape) / Yes (Enter) buttons
    // =========================================================================

    /// <summary>
    /// Threshold in seconds before showing cancel confirmation.
    /// Matches macOS app behavior: short recordings cancel immediately,
    /// longer recordings require confirmation to prevent accidental data loss.
    /// </summary>
    private const double CANCEL_CONFIRMATION_THRESHOLD_SECONDS = 15.0;

    /// <summary>
    /// Tracks whether the cancel confirmation dialog is currently shown.
    /// Used to handle Escape/Enter key responses in the confirmation state.
    /// </summary>
    [ObservableProperty]
    private bool _showingCancelConfirmation;

    private void DismissCancelConfirmation()
    {
        if (!ShowingCancelConfirmation) return;

        ShowingCancelConfirmation = false;
        HideCancelConfirmationRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Called when user presses Escape during recording.
    /// Implements the same logic as macOS TranscriptionCoordinator.handleCancelShortcut():
    /// - If confirmation is visible: dismiss it (resume recording)
    /// - If transcribing: cancel immediately
    /// - If recording < 15s: cancel immediately
    /// - If recording >= 15s: show confirmation
    /// </summary>
    [RelayCommand]
    public async Task HandleCancelRequest()
    {
        // STATE 1: Cancel confirmation is visible
        // Escape dismisses confirmation and resumes recording
        if (ShowingCancelConfirmation)
        {
            DismissCancelConfirmation();
            LoggingService.Debug("Cancel confirmation dismissed, continuing recording");
            return;
        }

        // STATE 2: Currently transcribing or post-processing
        // Cancel immediately (no confirmation needed, user can retry)
        if (IsTranscribing)
        {
            if (CancelActiveTranscription())
            {
                LoggingService.Debug("Cancelled transcription via Escape");
                HideOverlayRequested?.Invoke(this, EventArgs.Empty);
                StatusText = CancelledStatusText(cancelledFileTranscription: false);
            }
            return;
        }

        // STATE 3: Not recording - nothing to cancel
        if (!IsRecording)
        {
            return;
        }

        // STATE 4: Recording in progress
        // Check duration threshold for confirmation
        double durationSeconds = RecordingDuration.TotalSeconds;

        if (durationSeconds >= CANCEL_CONFIRMATION_THRESHOLD_SECONDS)
        {
            // Long recording: show confirmation to prevent accidental data loss
            ShowingCancelConfirmation = true;
            ShowCancelConfirmationRequested?.Invoke(this, EventArgs.Empty);
            LoggingService.Debug($"Showing cancel confirmation (recording duration: {durationSeconds:F1}s)");
        }
        else
        {
            // Short recording: cancel immediately
            await CancelRecordingAsync();
        }
    }

    private bool CancelActiveTranscription()
    {
        var cts = _activeTranscriptionCts;
        if (cts == null || cts.IsCancellationRequested)
        {
            return false;
        }

        LoggingService.Info("MainViewModel: Cancelling active transcription");
        cts.Cancel();
        return true;
    }

    /// <summary>
    /// Called when user confirms cancellation (presses Enter on confirmation dialog).
    /// Stops recording and hides the overlay without transcribing.
    /// </summary>
    [RelayCommand]
    public Task ConfirmCancelRecordingAsync() => CancelRecordingAsync();

    /// <summary>
    /// Actually cancels the recording: stops recorder, cleans up, hides overlay.
    /// Does NOT transcribe the audio - it is discarded.
    /// </summary>
    private Task CancelRecordingAsync()
    {
        if (_isCancellingRecording)
        {
            return Task.CompletedTask;
        }

        _isCancellingRecording = true;

        try
        {
            // Cancellation discards the take, even if stopping the recorder fails.
            ReleaseParakeetRecordingLease();
            DismissCancelConfirmation();
            LoggingService.Debug($"Cancelling recording (duration: {RecordingDuration.TotalSeconds:F1}s)");

            _durationGuard = null;
            _durationTimer?.Stop();

            // Stop recording and discard the audio file
            // Uses Result<T> pattern to handle both success and failure cases
            var stopResult = DictationRecorder.StopRecording();
            DictationRecorder.RestoreMicVolume();
            RestoreAudioEnvironment(immediate: true);
            ResumeMicrophoneKeepWarm();
            IsRecording = false;

            // RESULT HANDLING: Process the result whether success or failure
            stopResult.Match(
                onSuccess: tempPath =>
                {
                    // SUCCESS: Clean up the temp audio file since we're not transcribing
                    if (File.Exists(tempPath))
                    {
                        try
                        {
                            File.Delete(tempPath);
                            LoggingService.Debug($"Deleted cancelled recording: {LoggingService.DescribePath(tempPath)}");
                        }
                        catch (Exception ex)
                        {
                            LoggingService.Warn($"Failed to delete cancelled recording: {ex.Message}");
                        }
                    }
                },
                onFailure: error =>
                {
                    // FAILURE: Log the error but continue cleanup
                    // The recording may not have been active, which is fine for cancellation
                    LoggingService.Debug($"CancelRecording: StopRecording failed (expected if not recording) - {error}");
                    if (stopResult.Exception != null) _recorderService.DiscardFailedStop();
                });

            HideOverlayRequested?.Invoke(this, EventArgs.Empty);
            StatusText = CancelledStatusText(cancelledFileTranscription: false);
            _toggleShortcutHeld = false;
            _pushToTalkMonitor.Reset();
            _shortcutService.ResetKeyboardState();
            _pasteService?.EndRecordingSession();
        }
        finally
        {
            ActiveRecordingMode = null;
            _isCancellingRecording = false;
        }

        return Task.CompletedTask;
    }

    // =========================================================================
    // CLEANUP
    // =========================================================================

    /// <summary>
    /// Returns the appropriate local transcription provider based on the selected mode's engine,
    /// or null for cloud modes.
    /// </summary>
    private ITranscriptionProvider? GetLocalProvider()
    {
        return SelectedMode == null ? null : GetLocalProvider(SelectedMode);
    }

    private ITranscriptionProvider? GetLocalProvider(Mode mode)
    {
        if (mode.ProviderType == "cloud") return null;
        return mode.LocalEngine == "parakeet"
            ? _parakeetTranscriptionService
            : _transcriptionService;
    }

    /// <summary>
    /// Checks if the current local provider is ready to transcribe.
    /// </summary>
    private bool IsLocalProviderReady()
    {
        return SelectedMode != null && IsLocalProviderReady(SelectedMode);
    }

    private bool IsLocalProviderReady(Mode mode)
    {
        // A loaded model that has since been marked broken (#1598) is not ready:
        // StartRecordingAsync then reports it as not downloaded instead of
        // recording into a load failure.
        if (!IsLocalModelDownloaded(mode)) return false;
        // The daemon can hold another Parakeet-family model, or this one started for a
        // language it must be restarted to change (#3184).
        if (mode.LocalEngine == "parakeet")
            return _parakeetTranscriptionService.IsAvailable
                && !_parakeetTranscriptionService.NeedsReload(mode.LocalParakeetModel!, mode.Language);
        // A model a pending unload is about to dispose is not ready (#1609), and
        // neither is another mode's model (#1809): a load for mode A that ends
        // after a switch to mode B must not let B record with A's model.
        var model = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == mode.ModelType);
        return model != null && _transcriptionService.IsLoadedAndStaying(_modelService.GetModelPath(model));
    }

    /// <summary>
    /// Checks if the local model for the selected mode is downloaded.
    /// </summary>
    private bool IsLocalModelDownloaded()
    {
        return SelectedMode != null && IsLocalModelDownloaded(SelectedMode);
    }

    private bool IsLocalModelDownloaded(Mode mode)
    {
        if (mode.LocalEngine == "parakeet")
        {
            var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == mode.LocalParakeetModel);
            return model != null && _parakeetModelService.IsModelDownloaded(model);
        }
        else
        {
            var model = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == mode.ModelType);
            return model != null && _modelService.IsModelDownloaded(model);
        }
    }

    /// <summary>
    /// Shared guard + persistence for the terminal-failure writers below: reloads
    /// the persisted transcript, no-ops if it is already terminal (some other path
    /// already wrote a result), otherwise applies the caller-supplied failure state
    /// and saves it. Returns whether a failure was actually persisted so callers can
    /// decide whether a "transcription failed" toast/status is still warranted.
    /// </summary>
    private static bool TryPersistTerminalFailure(Transcript transcript, Action<Transcript> applyFailureState, [CallerMemberName] string caller = "")
    {
        try
        {
            var persisted = HistoryService.Instance.GetTranscript(transcript.Id);
            if (persisted != null && persisted.Status != TranscriptStatus.Processing)
            {
                return false;
            }

            applyFailureState(transcript);
            HistoryService.Instance.UpdateTranscript(transcript);
            return true;
        }
        catch (Exception ex)
        {
            // A genuine failure to persist is not the same as the guard's no-op
            // above: here the write was attempted and blew up, so the caller
            // should still surface a "transcription failed" toast rather than
            // silently swallowing it as if nothing happened.
            LoggingService.Warn($"{caller}: Failed to mark transcript {transcript.Id} as failed: {ex.Message}");
            return true;
        }
    }

    internal static bool MarkTranscriptAsNoSpeechFailure(Transcript transcript, TranscriptionException error)
    {
        return TryPersistTerminalFailure(transcript, t =>
        {
            if (!string.IsNullOrWhiteSpace(error.ProviderName))
            {
                t.TranscriptionProvider = error.ProviderName;
            }

            t.Status = TranscriptStatus.Failed;
            t.Text = t.FailedReason = error.GetUserMessage();
        });
    }

    /// <summary>
    /// Ends a recording the input device sent no audio to (#750) without a
    /// provider call: History row Failed, the empty_recording diagnostic under a
    /// local source, and a message that names the device rather than the user.
    /// </summary>
    private void FailEmptyCapture(Transcript transcript, string audioPath, Mode recordingMode)
    {
        var toast = MicrophoneFailureToast(EmptyCaptureMessage, MicrophonePrivacyService.IsBlocked());
        var message = toast.Message;
        LoggingService.Warn($"TranscriptionFlow: the input device delivered no audio ({RecordingDuration.TotalSeconds:F2}s); not transcribing");

        TryPersistTerminalFailure(transcript, t =>
        {
            t.Status = TranscriptStatus.Failed;
            t.FailedReason = message;
            t.Text = message;
        });

        TranscriptionDiagnosticsService.CaptureNoSpeechDiagnostic(
            transcriptId: transcript.Id,
            audioPath: audioPath,
            fallbackDurationSeconds: RecordingDuration.TotalSeconds,
            mode: recordingMode,
            diagnosticStage: "live_recording",
            diagnosticSource: TranscriptionDiagnosticsService.LocalEmptyCaptureSource,
            inputDeviceName: SelectedAudioDevice?.Name,
            captureDeviceCount: AudioDevices.Count,
            deviceSelection: TranscriptionDiagnosticsService.DescribeAudioDeviceSelection(
                SelectedAudioDevice,
                AudioDevices,
                _audioDeviceSelectionReason));

        HideOverlayRequested?.Invoke(this, EventArgs.Empty);
        ShowErrorToastRequested?.Invoke(this, toast);
        StatusText = Loc.S("status.failed", message);
    }

    /// <summary>
    /// The toast for a microphone that would not open or sent no audio. When the
    /// Windows privacy page blocks it, say so and offer that page; otherwise the
    /// failure is something else and <paramref name="otherwise"/> stands. Asked only
    /// AFTER a failure: the consent store never stops a recording that would work.
    /// </summary>
    internal static ErrorToastEventArgs MicrophoneFailureToast(string otherwise, bool blockedByPrivacy) =>
        blockedByPrivacy
            ? new ErrorToastEventArgs(
                Loc.S("onboarding.error.microphone.denied"),
                showSettingsButton: true,
                openMicrophonePrivacy: true)
            : new ErrorToastEventArgs(otherwise, showSettingsButton: false);

    /// <summary>
    /// What the user is told when a recording captured no audio (#750). Never
    /// <c>errors.noSpeechDetected</c>: that says they were silent.
    /// </summary>
    internal static string EmptyCaptureMessage => Loc.S("errors.microphoneSentNoAudio");

    private static void DeleteDiscardedRecording(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"TranscriptionFlow: failed to delete discarded recording: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates the Processing History row on the thread pool and comes back on the
    /// caller's (dispatcher) context (#1589). The insert can wait SQLite's 30 s busy
    /// timeout while another program holds the database's write lock, which froze the
    /// window when it ran here. When the database still refuses the row, it is kept to
    /// be saved later, the user is told the recording was kept, and the job goes on to
    /// transcribe and paste as usual: the returned transcript is usable either way.
    /// </summary>
    private async Task<Transcript> CreateProcessingTranscriptOffUiThreadAsync(
        double durationSeconds, string? modeName, string? audioFilePath)
    {
        var insert = await HistoryService.Instance.CreateProcessingTranscriptAsync(
            durationSeconds, modeName, audioFilePath);
        if (HistorySavedLaterToast(insert) is { } toast)
        {
            ShowErrorToastRequested?.Invoke(this, toast);
        }
        return insert.Transcript;
    }

    /// <summary>
    /// The toast for a History row the database refused (#1589): it names the lock when
    /// that was the cause, and says the recording was kept. Null when the row was saved,
    /// or when there is no audio to keep (an empty capture): the text was
    /// still delivered and the row is saved later without a toast that would be untrue.
    /// Internal for HyperWhisper.SmokeTests.
    /// </summary>
    internal static ErrorToastEventArgs? HistorySavedLaterToast(HistoryInsertResult insert)
    {
        ArgumentNullException.ThrowIfNull(insert);
        if (!insert.SavedLater || string.IsNullOrEmpty(insert.Transcript.AudioFilePath))
        {
            return null;
        }

        return new ErrorToastEventArgs(
            Loc.S(insert.DatabaseLocked ? "history.savedLater.databaseLocked" : "history.savedLater.writeFailed"),
            showSettingsButton: false);
    }

    /// <summary>
    /// Safety net invoked from the <c>finally</c> block of every transcription flow.
    /// If a transcript is somehow still in <see cref="TranscriptStatus.Processing"/>
    /// when we exit the flow (early return, swallowed exception, task abort),
    /// flip it to Failed so the History row stops spinning forever.
    /// See tasks/windows/phils-feedback/05-processing-audio-stuck-state.md
    /// The in-memory copy can still name the WAV after a background compression deleted
    /// it and re-pointed the row at the M4A, so the write keeps the row's live audio
    /// path (#1603). Internal for HyperWhisper.SmokeTests.
    /// </summary>
    internal static void EnsureTranscriptTerminalStatus(Transcript? transcript)
    {
        if (transcript == null) return;

        try
        {
            var persisted = HistoryService.Instance.GetTranscript(transcript.Id);

            // A persisted terminal status means some path already wrote a result,
            // so there is nothing to repair — never downgrade it. The in-memory
            // copy is not trustworthy on its own: it is shared with the History
            // page's view model, which can revert it to Processing while the row
            // in the database is already Completed.
            if (persisted != null && persisted.Status != TranscriptStatus.Processing)
            {
                return;
            }

            if (persisted?.Status == TranscriptStatus.Processing &&
                transcript.Status != TranscriptStatus.Processing)
            {
                HistoryService.Instance.UpdateTranscript(transcript, keepLiveAudioPath: true);
                LoggingService.Warn($"EnsureTranscriptTerminalStatus: Repaired persisted Processing transcript {transcript.Id} with in-memory {transcript.Status} status");
                return;
            }

            if (transcript.Status != TranscriptStatus.Processing) return;

            const string reason = "Transcription did not finish";
            transcript.Status = TranscriptStatus.Failed;
            transcript.FailedReason = string.IsNullOrWhiteSpace(transcript.FailedReason)
                ? reason
                : transcript.FailedReason;
            transcript.Text = reason;
            HistoryService.Instance.UpdateTranscript(transcript, keepLiveAudioPath: true);
            LoggingService.Warn($"EnsureTranscriptTerminalStatus: Flipped orphaned transcript {transcript.Id} from Processing to Failed");
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"EnsureTranscriptTerminalStatus: Failed to enforce terminal status for transcript {transcript.Id}: {ex.Message}");
        }
    }

    private bool MarkTranscriptAsGenericFailure(Transcript transcript, Exception ex)
    {
        return TryPersistTerminalFailure(transcript, t =>
        {
            if (ex is TranscriptionException txEx && !string.IsNullOrWhiteSpace(txEx.ProviderName))
            {
                t.TranscriptionProvider = txEx.ProviderName;
            }

            t.Status = TranscriptStatus.Failed;
            t.FailedReason = ex.Message;
            t.Text = $"Transcription failed: {ex.Message}";
        });
    }

    public async Task CleanupAsync()
    {
        // First: the low-memory monitor must not start after this, and a reclaim
        // still running on its thread must stop touching services (see LowMemory.cs).
        _cleanupStarted = true;
        StopLowMemoryMonitor();

        // Unsubscribe from all events to prevent memory leaks
        AbandonPendingRecordingStart("window cleanup");
        CancelActiveTranscription();
        _activeTranscriptionCts?.Dispose();
        _activeTranscriptionCts = null;
        CancelFileTranscription();

        _recorderService.AudioLevelChanged -= _audioLevelHandler;
        DetachMicSilenceWatcher();
        _pushToTalkMonitor.Pressed -= OnPushToTalkPressed;
        _pushToTalkMonitor.Released -= OnPushToTalkReleased;
        _pushToTalkMonitor.Interfered -= OnPushToTalkInterfered;
        ModeService.Instance.ModeChanged -= _modeChangedHandler;
        ModeService.Instance.ModeSelected -= _modeSelectedHandler;
        _shortcutService.ShortcutPressed -= OnShortcutPressed;
        _shortcutService.ShortcutReleased -= OnShortcutReleased;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _parakeetTranscriptionService.IdleUnloaded = null;
        LocalModelHealth.Changed -= OnLocalModelHealthChanged;
        ModelDownloadService.Instance.DownloadChanged -= OnModelDownloadChanged;
        _transcriptionOrchestrator.PostProcessingWarning -= _orchestratorWarningHandler;
        DetachGettingStartedEvents();
        DetachModelStatusSources();

        // Use try-finally to ensure device service cleanup happens
        // even if other Dispose calls throw exceptions
        try
        {
            _durationGuard = null;
            _durationTimer?.Dispose();
            _recorderService.RestoreMicVolume();
            await RestoreAudioEnvironmentImmediatelyAsync();
            ResumeMicrophoneKeepWarm();
            ActiveRecordingMode = null;
            // The daemon outlives this window, so the hold on it must not.
            ReleaseParakeetRecordingLease();
            var shouldFlushPendingClipboardRestore = _pasteService?.HasPendingClipboardRestore == true;
            _pasteService?.EndRecordingSession();
            if (shouldFlushPendingClipboardRestore)
            {
                _pasteService?.RestoreClipboardImmediately();
            }
            _shortcutService?.Dispose();
            _pushToTalkMonitor?.Dispose();
            _recorderService?.Dispose();
            // _transcriptionService, _parakeetTranscriptionService, and
            // _transcriptionOrchestrator are owned by TranscriptionRuntime
            // (shared with LocalApiServer). They outlive the window — the OS
            // reclaims native handles at process exit. Disposing here would
            // leave the API with dead instances.
            MicrophoneKeepWarmService.Instance.Dispose();

            // Dispose smart paste service (CancellationTokenSource cleanup)
            _pasteService?.Dispose();
        }
        finally
        {
            // Always clean up device monitoring to prevent COM callback leaks
            try
            {
                _deviceService.DevicesChanged -= OnAudioDevicesChanged;
            }
            finally
            {
                _deviceService.Dispose();
            }
        }
    }
}
