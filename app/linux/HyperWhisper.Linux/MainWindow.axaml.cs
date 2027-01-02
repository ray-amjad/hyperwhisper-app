using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.PortableApplication.Transcription;
using Avalonia.Platform.Storage;
using HyperWhisper.LocalApi;
using HyperWhisper.ModelManagement;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.CloudPostProcessing;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.FileTranscription;
using HyperWhisper.TranscriptionRouting;
using HyperWhisper.CloudAccount;
using System.Diagnostics;
using HyperWhisper.Storage;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.ModelLibrary;
using HyperWhisper.Diagnostics;
using System.Reflection;
using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.Linux.Platform.SystemIntegration;
using HyperWhisper.Linux.Platform.Audio;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.PortableApplication;

namespace HyperWhisper.Linux;

public partial class MainWindow : Window
{
    private readonly AvaloniaLocalizationBridge _localization;
    private readonly LinuxDesktopServices _platformServices;
    private readonly ApplicationDb _database;
    private readonly ApplicationShellViewModel _viewModel;
    private readonly LinuxLocalPostProcessor _postProcessor;
    private readonly LinuxPostProcessingRouter _postProcessingRouter;
    private readonly PortableSettingsService _settings;
    private readonly PortableModelManager _modelManager;
    private readonly LinuxOnboardingModeReadiness _onboardingReadiness;
    private readonly HttpClient _modelHttp = new();
    private readonly PortableCloudAccountService _cloudAccount;
    private readonly PortableStorageLifecycleService _storageLifecycle;
    private readonly TranscriptStorageCoordinator _storageCoordinator;
    private readonly PrivacySafeRotatingLogger _diagnosticLogger;
    private readonly LinuxLifecycleDiagnostics _lifecycleDiagnostics;
    private readonly LinuxFileRevealService _fileReveal = new();
    private readonly bool _isFreshProfile;
    private LinuxOnboardingViewModel? _onboarding;
    private readonly TranscriptionWorkflow _workflow;
    // Every recording of this run is newer.
    private readonly DateTime _createdUtc = DateTime.UtcNow;
    private readonly LinuxInteractionRecordingSession _recordingSession;
    /// <summary>Home's record row shows Stop + Cancel while the recorder can stop (#1187).</summary>
    public static readonly StyledProperty<bool> IsHomeRecordingActiveProperty =
        AvaloniaProperty.Register<MainWindow, bool>(nameof(IsHomeRecordingActive));
    public bool IsHomeRecordingActive { get => GetValue(IsHomeRecordingActiveProperty); private set => SetValue(IsHomeRecordingActiveProperty, value); }
    /// <summary>Home's "State: {0}" caption: the workflow state.</summary>
    public static readonly StyledProperty<string?> HomeRecordingStateProperty =
        AvaloniaProperty.Register<MainWindow, string?>(nameof(HomeRecordingState));
    public string? HomeRecordingState { get => GetValue(HomeRecordingStateProperty); private set => SetValue(HomeRecordingStateProperty, value); }
    private readonly LinuxInteractionCoordinator _interaction;
    private readonly LinuxTrayActionHandler _trayActions;
    private readonly LazyLinuxRecordingOverlayFeedback _overlay;
    private PortableLocalApiHost? _localApiHost;
    private Task? _initialization;
    private readonly SemaphoreSlim _localApiSettingsGate = new(1, 1);
    private readonly SemaphoreSlim _storageMaintenanceGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly PeriodicTimer _storageTimer = new(TimeSpan.FromHours(1));
    private readonly LinuxStorageMaintenanceLoop _storageLoop;
    private bool _storageErrorIsMaintenance;
    private readonly LinuxWindowStartupGate _startup = new();
    private bool _allowClose;
    /// <summary>Set once OnClosing has passed the minimize-to-tray branch, so nothing started
    /// from a settings save on the way out can race the shutdown (#692).</summary>
    private bool _closing;
    private bool _trayAvailable;
    private bool _localApiTokenRevealed;
    private static readonly TimeSpan HistorySearchDebounce = TimeSpan.FromMilliseconds(250);
    private CancellationTokenSource? _historySearchDebounce;

    public MainWindow() : this(new LinuxDesktopServices())
    {
        Closed += (_, _) => _platformServices.Dispose();
    }

    internal MainWindow(LinuxDesktopServices platformServices)
    {
        _localization = (Avalonia.Application.Current as App)?.Localization
            ?? throw new InvalidOperationException("The application localization service is unavailable.");
        _platformServices = platformServices ?? throw new ArgumentNullException(nameof(platformServices));
        _storageLoop = new(_storageTimer, RunStorageMaintenanceAsync, ReportStorageMaintenanceFailureAsync);
        var priorSettings = _platformServices.PrivateFiles.ReadAllText(
            Path.Combine(_platformServices.Paths.ConfigDirectory, "settings.json"));
        _isFreshProfile = priorSettings.IsSuccess && priorSettings.Value is null;
        _database = LinuxApplicationDatabase.Open(_platformServices.Paths);
        _settings = new PortableSettingsService(_platformServices.PrivateFiles, _platformServices.Paths);
        _modelManager = new PortableModelManager(_platformServices.Paths, _modelHttp);
        // Off the UI thread: a leftover can be several gigabytes.
        var startedAt = DateTime.UtcNow;
        // Disk work off the UI thread. RemoveLeftovers handles its own file errors, and a leftover is tried again at the next start.
        // ast-grep-ignore: no-discarded-task-run
        _ = Task.Run(() => _modelManager.RemoveLeftovers(startedAt));
        _onboardingReadiness = new LinuxOnboardingModeReadiness(
            new SecureStoreProviderCredentialSource(_platformServices.CredentialStore),
            new PortableLocalModelReadinessSource(_modelManager));
        // The account key stays in the keyring; the cached verdict, its
        // timestamp and the remote trial-limit override go beside the other
        // state, where the hw-license core reads and writes them (issue #290).
        _cloudAccount = new PortableCloudAccountService(
            _platformServices.CredentialStore,
            PortableLicenseStateStore.For(
                _platformServices.CredentialStore,
                _platformServices.PrivateFiles,
                _platformServices.Paths));
        _storageLifecycle = new PortableStorageLifecycleService(
            _platformServices.Paths, _platformServices.PrivateFiles);
        _storageCoordinator = new TranscriptStorageCoordinator(_database, _storageLifecycle);
        var diagnosticDirectory = Path.Combine(_platformServices.Paths.LogsDirectory, "diagnostics");
        _diagnosticLogger = new PrivacySafeRotatingLogger(diagnosticDirectory);
        _lifecycleDiagnostics = new LinuxLifecycleDiagnostics(
            _diagnosticLogger, () => _settings.Get("general.enableErrorLogging", true),
            _platformServices.TextLog);
        // Muffle Audio could not start (no parec/pacat, the null sink was refused), so that recording ducked instead.
        if (_platformServices.AudioEnvironment is LinuxAudioEnvironmentService audioEnvironment)
        {
            audioEnvironment.MuffleFellBack += (_, _) => _ = _lifecycleDiagnostics.ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Degraded);
            audioEnvironment.MuffleDiagnostic += (_, message) => _lifecycleDiagnostics.Note(DiagnosticSeverity.Information, "Audio", $"muffle: {message}");
            // On stderr too, like the head's other notices.
            audioEnvironment.MuffleDiagnostic += (_, message) => { try { Console.Error.WriteLine($"HyperWhisper muffle: {message}"); } catch { } };
        }
        _postProcessor = new LinuxLocalPostProcessor(
            _platformServices.Paths.ModelsDirectory, _settings, _database);
        _postProcessingRouter = new LinuxPostProcessingRouter(
            _postProcessor,
            new CloudPostProcessingService(new CredentialStorePostProcessingCredentialSource(
                _platformServices.CredentialStore, _platformServices.DeviceIdentity)),
            _settings,
            _database);
        _workflow = new TranscriptionWorkflow(
            _platformServices.AudioRecorder,
            _platformServices.AudioDevices,
            _platformServices.AudioTranscriber,
            new HistoryRepository(_database, _platformServices.Paths),
            _postProcessingRouter,
            _platformServices.TextInjection,
            audioRetention: new CompletedAudioRetention(
                () => _settings.Get("storage.keepAudioFiles", true), _storageLifecycle,
                new FfmpegM4aAudioTransformer(
                    () => _settings.Get("storage.storeAsM4A", false))),
            audioPreprocessor: _platformServices.AudioPreprocessor,
            // A retry of a non-WAV row in a Parakeet mode is converted to WAV
            // first, as Transcribe File and the Local API are (#1572, #1675).
            retryAudioImport: new DurableAudioImportService(_platformServices.PrivateFiles, _platformServices.Paths))
        {
            RecordingReadable = RecordingFileCheck.BecomesReadableAsync,
        };
        // Files and History retries run beside a dictation, as on macOS.
        var fileLane = _workflow.CreateFileLane();
        _viewModel = new ApplicationShellViewModel(
            _database, _settings, _workflow, LinuxLocalPostProcessor.RuntimeStatus,
            _modelManager, _platformServices.AudioPlayback,
            new DurableAudioImportService(_platformServices.PrivateFiles, _platformServices.Paths),
            _platformServices.Paths, _platformServices.CredentialStore,
            _platformServices.AudioTranscriber.Capability.DisplayName,
            new PortableFileTranscriptionPreflight(
                new StreamingFileAudioMetadataSource(),
                new LinuxFileTranscriptionReadiness(_modelManager, engine => engine switch
                {
                    LocalTranscriptionEngine.Whisper => _platformServices.LocalWhisperCapability.IsAvailable,
                    LocalTranscriptionEngine.Parakeet => _platformServices.LocalParakeetCapability.IsAvailable,
                    _ => false,
                }),
                new CredentialStoreCloudCredentialSource(
                    _platformServices.CredentialStore, _platformServices.DeviceIdentity)),
            _cloudAccount,
            _platformServices.DeviceIdentity,
            Environment.MachineName,
            OpenCloudAccountUri,
            _platformServices.TextInjection,
            ModelReadinessComposition.Create(
                _modelManager,
                _platformServices.CredentialStore,
            new LinuxMetadataOnlyHealthProbe()),
            CreateAboutViewModel(diagnosticDirectory),
            L,
            // Read at each navigation; the session is built below, after the shell it writes to.
            () => _recordingSession?.IsRecordingOrFinishing == true,
            // Settings → Sound's Test opens the chosen microphone on the live-capture path (parec
            // or pw-record), and only while the test runs.
            () => new PulseStreamingAudioCapture(),
            describeFileFailure: failure => LinuxFileFailureText.Describe(failure, _localization),
            fileLane: fileLane);
        if (_viewModel.FileJobs is { } fileJobs) fileJobs.ConfirmReplace = ConfirmReplaceFileJobAsync;
        _viewModel.Backup.Status.Localize = _localization.StatusMessage;
        _viewModel.Settings.Status.Localize = _localization.StatusMessage;
        _viewModel.Modes.Status.Localize = _localization.StatusMessage;
        if (_viewModel.Credentials is { } credentials) credentials.Status.Localize = _localization.StatusMessage;
        var history = new HistoryRepository(_database, _platformServices.Paths);
        var contextCapture = new LinuxContextCaptureCoordinator(
            _platformServices.ApplicationContext, _platformServices.ScreenOcr);
        _overlay = new LazyLinuxRecordingOverlayFeedback(
            new AvaloniaLinuxOverlayDispatcher(),
            () => _viewModel.Settings.ShowRecordingWindow,
            L,
            () => _ = StopFromOverlayAsync(),
            () => _ = ConfirmCancelFromOverlayAsync(),
            DismissCancelFromOverlay,
            new(() => _ = _recordingSession?.Bar.CopyAsync(), () => _ = RetryFromOverlayAsync(), () => _recordingSession?.Bar.Clear()));
        if (_platformServices.TextInjection is LinuxTextInjectionService pasteService)
            pasteService.ReleaseOwnFocus = _overlay.ReleaseFocusAsync;
        _recordingSession = new LinuxInteractionRecordingSession(
            _viewModel, _workflow, _platformServices, contextCapture, _overlay, _lifecycleDiagnostics);
        AttachRecordingStart(fileLane);
        _recordingSession.Bar.PickMode = modes => Dispatcher.UIThread.Post(() => _overlay.PickMode(
            modes, L("recording.retry.modeDeleted"), mode => _ = RetryFromOverlayAsync(mode)));
        // Files and History retries run in their own lane. A Local API request answers its own caller.
        fileLane.PostProcessingFailed += OnPostProcessingFailed;
        _recordingSession.PostProcessingFailed = OnPostProcessingFailed;
        _interaction = new LinuxInteractionCoordinator(
            _platformServices.GlobalShortcuts, _platformServices.PushToTalk,
            _platformServices.TextInjection, _recordingSession, new AvaloniaUiDispatcher());
        _trayActions = new LinuxTrayActionHandler(
            () => _recordingSession.HasOpenSession,
            _interaction.StartRecordingAsync,
            _interaction.StopRecordingAsync,
            (mode, token) => WhilePickingAudioFileAsync(() => TranscribeFileFromTrayAsync(mode, token)),
            row => _viewModel.Microphone is { } microphone && LinuxTrayMicrophones.TryPick(microphone, row),
            SelectModeFromTray,
            () => _onboarding?.IsVisible == true,
            () => NavigateFromTray("modes"),
            () => NavigateFromTray("history"),
            () => NavigateFromTray("settings"),
            () => OpenTrayUri(TrayHelpUri),
            () => OpenTrayUri(TraySupportUri),
            () => OpenTrayUri(TrayFeedbackUri),
            ShowFromTray,
            HideFromTray,
            Quit,
            L);
        Resources["ModePostProcessingConverter"] = new ModePostProcessingConverter(_viewModel.CustomEndpoints, _localization);
        InitializeComponent();
        InitializeWindowChrome();
        ComboWheelGuard.Attach(this);
        AttachVocabularyKeyHandlers();
        AttachAutoDeleteDaysTextFilter();
        AttachHomeAccount();
        DataContext = _viewModel;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ApplicationShellViewModel.CurrentPage)) return;
            ShowCurrentPage();
            CountDownToStorageCheck(_viewModel.CurrentPage == _viewModel.Storage);
        };
        ShowCurrentPage();
        // The library count under the title moves with the filters, so it follows the view.
        if (_viewModel.Models is { } models)
            models.PropertyChanged += (_, _) => UpdateModelLibrarySubtitle();
        GoTo("home");
        UpdateShortcutHint();
        ShowPlatformStatus(LF("linux.platform.connected", _platformServices.Paths.DataDirectory), false);
        Opened += OnOpened;
        // A user told to open History may find it open already, so no page change follows.
        Opened += (_, _) => ReopenHistoryIfShown();
        Navigation.AddHandler(PointerPressedEvent, OnNavigationPressed, RoutingStrategies.Tunnel);
        Activated += (_, _) => _onboarding?.WindowActivated();
        Closing += OnClosing;
        Closed += OnClosed;
        PropertyChanged += OnWindowPropertyChanged;
        // The Model Library's Whisper line names a missing hyperwhisper-cuda package and the
        // backend used instead; it re-reads the picker each time the picker changes (#1002).
        _viewModel.Settings.LocalWhisperBackendNotice = new LinuxWhisperRuntimePreferenceSource(
            _platformServices.PrivateFiles, _platformServices.Paths, new LinuxGpuInfoProvider()).DescribeChoice;
        _viewModel.Settings.LocalApiSettingsChanged += OnLocalApiSettingsChanged;
        _viewModel.Settings.PropertyChanged += OnLocalApiEnabledChanged;
        _viewModel.Settings.DesktopSettingsChanged += OnDesktopSettingsChanged;
        _viewModel.Settings.TelemetrySettingsChanged += OnTelemetrySettingsChanged;
        _viewModel.Settings.StorageSettingsChanged += OnStorageSettingsChanged;
        _viewModel.Status.FailureWritten += OnShellFailure;
        _viewModel.Backup.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BackupViewModel.HasSuccessMessage) && _viewModel.Backup.HasSuccessMessage)
                BringIntoViewOnceDrawn("BackupSuccessText");
        };
        _viewModel.Backup.Status.FailureWritten += (_, _) => BringIntoViewOnceDrawn("BackupErrorBanner");
        if (Avalonia.Application.Current?.PlatformSettings is { } platform) platform.ColorValuesChanged += OnPlatformColorsChanged;
        _statusBarWatch = WatchStatusBarInputs(_viewModel.Status, _viewModel.Recording, _recordingSession, () =>
        {
            if (Dispatcher.UIThread.CheckAccess()) UpdateShortcutHint();
            else Dispatcher.UIThread.Post(UpdateShortcutHint);
        });
        _interaction.OperationFailed += OnInteractionFailed;
        _interaction.DurationLimitReached += OnInteractionDurationLimitReached;
        _recordingSession.ActivityChanged += OnRecordingActivityChanged;
        _interaction.ChangeModeRequested += OnChangeModeRequested;
        _platformServices.Tray.ActionRequested += OnTrayActionRequested;
        _platformServices.Tray.Unavailable += OnTrayUnavailable;
        _viewModel.Modes.PropertyChanged += OnModesChangedForParakeetPrewarm;
        _viewModel.Modes.Items.CollectionChanged += OnModeItemsChangedForParakeetPrewarm;
        _viewModel.Modes.PropertyChanged += OnModesChangedForTray;
        _viewModel.Modes.Items.CollectionChanged += OnModeItemsChangedForTray;
        if (_viewModel.Microphone is { } trayMicrophone) trayMicrophone.PropertyChanged += OnMicrophoneChangedForTray;
        if (_viewModel.Recording is { } trayRecording) trayRecording.DevicesChanged += OnDevicesEnumeratedForTray;
        if (_viewModel.Recording is not null)
        {
            _viewModel.Recording.FileTranscribed += OnFileTranscribed;
            _viewModel.History.PropertyChanged += OnHistoryPropertyChanged;
            _viewModel.Recording.PropertyChanged += OnRecordingStatusChanged;
        }
        UpdateHomeRecordingState();
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        // Avalonia raises Opened again on every Show() after Hide() (tray, minimize to tray,
        // LaunchMinimized), so a later Opened only retries what has not yet succeeded (#833).
        var work = _startup.Next(_trayAvailable);
        if (work == LinuxWindowOpenedWork.None) return;
        var succeeded = false;
        try
        {
            if (work == LinuxWindowOpenedWork.RestartTray)
            {
                await StartTrayAsync(launching: false);
                return;
            }
            var initializesHere = _initialization is null;
            await EnsureInitializedAsync();
            StartHomeAccount();
            StartDeviceWatch();
            PrewarmSelectedParakeetMode();
            var recovery = await new CrashAudioRecoveryService(
                _platformServices.Paths,
                new HistoryRepository(_database, _platformServices.Paths),
                () => _platformServices.AudioRecorder.RecordingPath,
                recordedBeforeUtc: _createdUtc)
                .RecoverAsync(_lifetime.Token);
            // A crash while muffling leaves its null sink loaded: put those streams back on a real sink and remove it.
            if (_platformServices.AudioEnvironment is LinuxAudioEnvironmentService muffledAudio)
                await muffledAudio.RecoverStaleMuffleAsync(_lifetime.Token);
            // A successful InitializeAsync has just loaded History, so a second load at startup only
            // repeats it (#997). Load again when recovery added rows, when startup failed anywhere
            // (the shell status then holds the failure), or on a later Opened that did not run
            // InitializeAsync (#833).
            if (!initializesHere || recovery.Recovered > 0 || _viewModel.Status.HasError
                || _viewModel.History.Status.HasError)
                await _viewModel.History.RefreshAsync(_lifetime.Token);
            await InitializeOnboardingAsync();
            await WriteDiagnosticAsync(DiagnosticSeverity.Information, DiagnosticComponent.Application, DiagnosticOutcome.Started);
            await ApplyLocalApiSettingsAsync(_lifetime.Token);
            ApplyTelemetrySettings();
            ApplyDesktopSettings();
            await RunStorageMaintenanceAsync(_lifetime.Token);
            _storageLoop.Schedule(_viewModel.Settings.AutoDeleteUnit);
            _ = _storageLoop.EnsureStarted(_lifetime.Token);
            await StartTrayAsync(launching: work == LinuxWindowOpenedWork.Launch);
            await WriteDiagnosticAsync(DiagnosticSeverity.Information, DiagnosticComponent.Application, DiagnosticOutcome.Succeeded);
            succeeded = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch
        {
            await WriteDiagnosticAsync(DiagnosticSeverity.Error, DiagnosticComponent.Application, DiagnosticOutcome.Failed);
            _viewModel.Status.Failure("app.desktop_start_failed", L("linux.error.desktop_start_failed"));
        }
        finally { _startup.Finish(succeeded); }
    }

    /// <summary>Starts the tray helper, or restarts it once its process has exited. Only the launch
    /// honours LaunchMinimized; a restart that hid the window again was the other half of #833. A
    /// later start first puts back the status ApplyDesktopSettings left, as main's re-run did, so the
    /// tray clauses are replaced rather than appended.</summary>
    private async Task StartTrayAsync(bool launching)
    {
        PublishTrayStatus();
        PublishTrayModeMenu();
        PublishTrayMicrophoneMenu();
        var tray = await _platformServices.Tray.StartAsync(_lifetime.Token);
        if (!launching)
        {
            var conflict = _viewModel.Home.HasShortcutConflicts;
            ShowPlatformStatus(conflict
                ? LF("linux.platform.warning", _viewModel.Home.ShortcutConflictMessage)
                : LF("linux.platform.connected", _platformServices.Paths.DataDirectory), conflict);
        }
        if (tray.IsFailure)
            ShowPlatformStatus(PlatformStatusText.Text + LF("linux.platform.tray_unavailable", tray.Error!.Message), true);
        else
        {
            _trayAvailable = true;
            if (launching && _viewModel.Settings.LaunchMinimized) Hide();
        }
    }

    private bool MinimizeToTray => _trayAvailable && _viewModel.Settings.MinimizeToTray;

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        if (MinimizeToTray)
        {
            e.Cancel = true;
            HideFromTray();
            return;
        }
        // Past the tray branch the app really is going away, so a settings edit still sitting in a
        // focused field is about to be lost with it (#692). Commit it and flush the debounced save
        // BEFORE the lifetime is cancelled, while the settings store is still usable.
        _closing = true;
        _viewModel.FileJobs?.Stop();
        CommitPendingSettingsEdits();
        StopOpenedFiles();
        _lifetime.Cancel();
        // Before the open session is cancelled below: an import waiting for it would start then.
        if (_viewModel.Recording is { IsFileJobRunning: true } files) _ = files.CancelFileAsync();
        if (!_recordingSession.HasOpenSession && !_recordingSession.HasAudioToRestore && _localApiHost is null
            && _storageLoop.Running is not { IsCompleted: false }) return;
        e.Cancel = true;
        try
        {
            // Restore the sink and the mic first, and whether or not IsActive: a start that is still
            // capturing context has already muted and boosted them. A transcription in flight holds the
            // coordinator lock and only restores when it ends (#1038).
            await _recordingSession.RestoreAudioEnvironmentForShutdownAsync();
            if (_recordingSession.HasOpenSession)
            {
                // Confirm, not Cancel: a batch recording past 15 s would only SHOW the cancel prompt.
                // Unbounded, so the cancel still restores the clipboard and ends the session; the audio
                // is already back, and the signal watchdog bounds a signal-driven quit.
                await _interaction.ConfirmCancelRecordingAsync();
            }
            await ShutdownLocalApiAsync();
            if (_storageLoop.Running is not null) await _storageLoop.Running;
        }
        catch { _viewModel.Status.Failure("interaction.close_cancel_failed", L("linux.error.close_cancel_failed")); }
        finally
        {
            _allowClose = true;
            Dispatcher.UIThread.Post(Close);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Opened -= OnOpened;
        Closing -= OnClosing;
        _keyboardFocus?.Dispose();
        Closed -= OnClosed;
        PropertyChanged -= OnWindowPropertyChanged;
        _shuttingDown = true;
        _lifetime.Cancel();
        if (_viewModel.Recording is { } recording) recording.DevicesChanged -= OnRecordingDevicesChanged;
        _platformServices.AudioDeviceWatcher.DevicesMayHaveChanged -= OnAudioDevicesMayHaveChanged;
        if (_viewModel.Microphone is { } microphone) microphone.ResolvedDeviceChanged -= OnMicrophoneResolvedDeviceChanged;
        _viewModel.Settings.LocalApiSettingsChanged -= OnLocalApiSettingsChanged;
        _viewModel.Settings.PropertyChanged -= OnLocalApiEnabledChanged;
        _viewModel.Settings.DesktopSettingsChanged -= OnDesktopSettingsChanged;
        _viewModel.Settings.TelemetrySettingsChanged -= OnTelemetrySettingsChanged;
        _viewModel.Settings.StorageSettingsChanged -= OnStorageSettingsChanged;
        _interaction.OperationFailed -= OnInteractionFailed;
        _interaction.DurationLimitReached -= OnInteractionDurationLimitReached;
        _recordingSession.ActivityChanged -= OnRecordingActivityChanged;
        if (Avalonia.Application.Current?.PlatformSettings is { } platform) platform.ColorValuesChanged -= OnPlatformColorsChanged;
        _statusBarWatch?.Dispose();
        _interaction.ChangeModeRequested -= OnChangeModeRequested;
        _platformServices.Tray.ActionRequested -= OnTrayActionRequested;
        _platformServices.Tray.Unavailable -= OnTrayUnavailable;
        StopWarmth();
        _viewModel.Modes.PropertyChanged -= OnModesChangedForParakeetPrewarm;
        _viewModel.Modes.Items.CollectionChanged -= OnModeItemsChangedForParakeetPrewarm;
        _viewModel.Modes.PropertyChanged -= OnModesChangedForTray;
        _viewModel.Modes.Items.CollectionChanged -= OnModeItemsChangedForTray;
        if (_viewModel.Microphone is { } trayMicrophone) trayMicrophone.PropertyChanged -= OnMicrophoneChangedForTray;
        if (_viewModel.Recording is { } trayRecording) trayRecording.DevicesChanged -= OnDevicesEnumeratedForTray;
        if (_onboarding is not null) _onboarding.PropertyChanged -= OnOnboardingChangedForTray;
        if (_viewModel.Recording is not null)
        {
            _viewModel.Recording.FileTranscribed -= OnFileTranscribed;
            _viewModel.History.PropertyChanged -= OnHistoryPropertyChanged;
            _viewModel.Recording.PropertyChanged -= OnRecordingStatusChanged;
        }
        if (_modeToast is not null)
        {
            try { _modeToast.Close(); } catch { }
            _modeToast = null;
        }
        if (_fileProgress is not null)
        {
            _fileProgress.CancelRequested -= OnFileProgressCancelRequested;
            try { _fileProgress.Close(); } catch { }
            _fileProgress = null;
        }
        if (_errorToast is not null)
        {
            _errorToast.SettingsRequested -= OnErrorToastSettingsRequested;
            try { _errorToast.Close(); } catch { }
            _errorToast = null;
        }
        _trayActions.Dispose();
        _interaction.Dispose();
        _overlay.Dispose();
        _viewModel.Dispose();
        _postProcessor.Dispose();
        _postProcessingRouter.Dispose();
        _cloudAccount.Dispose();
        _diagnosticLogger.Dispose();
        _modelHttp.Dispose();
        CountDownToStorageCheck(shown: false);
        _storageTimer.Dispose();
    }

    private Task EnsureInitializedAsync() => _initialization ??= InitializeAndArmAutoSaveAsync();

    // The model + language the batch Parakeet daemon was last asked to load (#1791).
    private string? _parakeetPrewarmKey;

    private void OnModesChangedForParakeetPrewarm(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModesViewModel.Selected)) PrewarmSelectedParakeetMode();
    }

    // A saved edit to the selected mode keeps the same Mode instance, so Selected does not
    // change; Save replaces the row in Items, which is the signal for a new model or language.
    private void OnModeItemsChangedForParakeetPrewarm(
        object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        PrewarmSelectedParakeetMode();

    /// <summary>
    /// Loads the batch Parakeet daemon for the mode the next dictation will use, so the first
    /// dictation after launch does not wait for the model load (#1791), as Windows loads
    /// Parakeet on mode select. Fire and forget: a failure is logged, never shown, and the
    /// dictation then starts the daemon itself as before. WarmMode does the rest of the mode.
    /// </summary>
    private void PrewarmSelectedParakeetMode()
    {
        if (_closing || _shuttingDown || _initialization is not { IsCompletedSuccessfully: true }) return;
        // The same pick LinuxInteractionRecordingSession.StartCoreAsync makes.
        var mode = _viewModel.Modes.Selected ?? _viewModel.Modes.Items.FirstOrDefault(item => item.IsDefault)
            ?? _viewModel.Modes.Items.FirstOrDefault();
        WarmMode(mode);
        if (mode is null
            || string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(mode.LocalParakeetModel))
        {
            _parakeetPrewarmKey = null;
            return;
        }
        // The request language CreateTranscriptionRequest sends for this mode.
        var language = mode.Language ?? _viewModel.Settings.Language;
        var key = mode.LocalParakeetModel.Trim() + "\n" + language;
        if (key == _parakeetPrewarmKey) return;
        _parakeetPrewarmKey = key;
        _ = PrewarmParakeetAsync(mode, language, key);
    }

    private async Task PrewarmParakeetAsync(Mode mode, string? language, string key)
    {
        bool loaded;
        try { loaded = await _platformServices.PrewarmLocalParakeetAsync(mode, language, _lifetime.Token); }
        catch (Exception) { loaded = false; }
        if (loaded || _lifetime.IsCancellationRequested) return;
        // Not loaded (model not downloaded, daemon missing or failed to start): forget the key so
        // the next change tries again, and the first dictation starts the daemon as before.
        if (_parakeetPrewarmKey == key) _parakeetPrewarmKey = null;
        try { await WriteDiagnosticAsync(DiagnosticSeverity.Warning, DiagnosticComponent.Transcription, DiagnosticOutcome.Degraded); }
        catch (Exception) { }
    }

    private async Task InitializeAndArmAutoSaveAsync()
    {
        await _viewModel.InitializeAsync();
        // The Storage page prints the folder recordings actually go to, the way Windows does, and
        // an unset preference is an empty string. Seeding it here, BEFORE the listener is armed,
        // shows the real path without writing a value the user never chose.
        if (_viewModel.Settings.RecordingsDirectory.Length == 0)
            _viewModel.Settings.RecordingsDirectory = _platformServices.Paths.RecordingsDirectory;
        // Windows applies each settings change the moment it is made and has no Save button
        // anywhere. Arming only AFTER the first load matters: Load() writes every property, and
        // an armed listener would answer that with a save of the values it just read.
        _viewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    /// <summary>
    /// Debounced so a typed field (the recordings directory, the language) is written once the
    /// user stops, not once per keystroke — a half-typed path fails Save()'s own validation.
    /// </summary>
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.ClipboardHistoryPrivacyStatus)
            or nameof(SettingsViewModel.DesktopContextStatus)
            or nameof(SettingsViewModel.WaylandPasteWithoutFocusCheckAvailable)) return;
        // Chosen, restored from a backup, or the fallback itself: new recordings go there from now on.
        if (e.PropertyName == nameof(SettingsViewModel.RecordingsDirectory))
            _platformServices.RecordingFolder.Use(_viewModel.Settings.RecordingsDirectory);
        _settingsAutoSave ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, OnSettingsAutoSaveTick);
        _settingsAutoSave.Stop();
        _settingsAutoSave.Start();
    }

    private void OnSettingsAutoSaveTick(object? sender, EventArgs e)
    {
        _settingsAutoSave?.Stop();
        if (_viewModel.Settings.SaveCommand.CanExecute(null)) _viewModel.Settings.SaveCommand.Execute(null);
    }

    private DispatcherTimer? _settingsAutoSave;

    /// <summary>
    /// The build's own version. The informational version carries the source revision after a
    /// '+'; every consumer here wants the number a person would quote in a support mail, so only
    /// what precedes it is kept. The Local API reports this as <c>app_version</c>, so a literal
    /// here makes every client believe an out-of-date build is running.
    /// </summary>
    private static string AppVersion
    {
        get
        {
            var informational = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(MainWindow).Assembly.GetName().Version?.ToString()
                ?? "unknown";
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }
    }

    private AboutViewModel CreateAboutViewModel(string diagnosticDirectory)
    {
        var version = AppVersion;
        var packageVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? version;
        var capabilities = LinuxDiagnosticCapabilityProbe.Detect(_platformServices);
        return new AboutViewModel(
            version,
            packageVersion,
            new DiagnosticArchiveExporter(diagnosticDirectory),
            DiagnosticSystemInfo.Detect(version),
            capabilities);
    }

    private Task<DiagnosticWriteResult> WriteDiagnosticAsync(
        DiagnosticSeverity severity,
        DiagnosticComponent component,
        DiagnosticOutcome outcome)
    {
        _lifecycleDiagnostics.Note(severity, component.ToString(), outcome.ToString());
        return !_viewModel.Settings.EnableErrorLogging
            ? Task.FromResult(DiagnosticWriteResult.Ok)
            : _diagnosticLogger.WriteAsync(new(DateTimeOffset.UtcNow, severity, component, outcome), _lifetime.Token);
    }

    private async void OnChooseBackup(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L("linux.picker.backup.open"),
            AllowMultiple = false,
            FileTypeFilter = [CreateUniversalBackupFileType()],
        });
        if (files.Count != 1) return;
        _viewModel.Backup.Path = files[0].Path.LocalPath;
        // Windows inspects the archive inside this handler and opens its selection panel with the
        // result (BackupExportSettingsPage.xaml.cs:128); there is no separate Inspect control on
        // that page. Linux used to leave the user to press a Linux-only Inspect button.
        await _viewModel.Backup.InspectAsync(_lifetime.Token);
    }

    // The result of an export or import is drawn under both cards, and an open Import card is taller
    // than the default window (#2507). Posted below layout, because the line has no size before it.
    private void BringIntoViewOnceDrawn(string name) =>
        Dispatcher.UIThread.Post(() => FindNamed<Control>(name)?.BringIntoView(), DispatcherPriority.Background);

    private async void OnExportBackup(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L("settings.backup.export.dialogTitle"),
            SuggestedFileName = $"hyperwhisper-{DateTime.UtcNow:yyyy-MM-dd}.hwbackup",
            DefaultExtension = "hwbackup",
            FileTypeChoices = [CreateUniversalBackupFileType()],
            ShowOverwritePrompt = true,
        });
        if (file is null) return;
        _viewModel.Backup.Path = file.Path.LocalPath;
        await _viewModel.Backup.ExportAsync(_lifetime.Token);
    }

    /// <summary>
    /// Windows opens a 760x760 modal holding its whole API-keys page over the Model Library, and
    /// rebuilds the library when it closes (ModelsSettingsPage.xaml.cs:880-890). Linux used to
    /// navigate the app to the credentials page, so the library was gone and the user had to
    /// find their own way back through the sidebar. The credentials page is still reachable from
    /// the sidebar; this is only what the library's own buttons do.
    /// </summary>
    private async void OnModelCredentialAction(object? sender, RoutedEventArgs e)
    {
        var action = _viewModel.Models?.Selected?.CredentialNavigationActionId;
        if (action == "navigate.account")
        {
            // A HyperWhisper Cloud row is an account concern, not an API key; Windows sends it
            // to the account surface rather than the key modal.
            NavigateFromModel("account");
            return;
        }
        if (_viewModel.Credentials is not { } credentials) { NavigateFromModel("credentials"); return; }

        const string prefix = "navigate.credentials:";
        if (action?.StartsWith(prefix, StringComparison.Ordinal) == true)
        {
            // A specific provider needs a key: Windows shows the small 460x360
            // ProviderApiKeyWindow for exactly that provider, not the whole key page.
            var account = action[prefix.Length..];
            var row = _viewModel.Models?.Selected;
            await new ProviderApiKeyWindow(credentials, account,
                    row?.ProviderName ?? account, ApiKeyConsoleUrl(account))
                .ShowDialog(this);
        }
        else
        {
            await new CredentialsWindow(credentials).ShowDialog(this);
        }
        // A saved or removed key was checked as it changed; this asks again about an old answer.
        _ = _viewModel.Models?.CheckKeysAsync(_lifetime.Token);
    }

    /// <summary>
    /// Where a provider hands out API keys, for the modal's "Get key" button. Windows reads the
    /// same list off ApiKeyType.GetApiKeyUrl(); an unknown provider simply hides the button.
    /// The keys are the credential-store account ids from CredentialManagementViewModel.Accounts
    /// ("DeepgramApiKey", not "deepgram"), which is what the row's navigation action carries.
    /// </summary>
    private static string ApiKeyConsoleUrl(string account) => account switch
    {
        "OpenAIApiKey" => "https://platform.openai.com/api-keys",
        "AnthropicApiKey" => "https://console.anthropic.com/settings/keys",
        "GroqApiKey" => "https://console.groq.com/keys",
        "DeepgramApiKey" => "https://console.deepgram.com/",
        "AssemblyAIApiKey" => "https://www.assemblyai.com/app/account",
        "ElevenLabsApiKey" => "https://elevenlabs.io/app/settings/api-keys",
        "MistralApiKey" => "https://console.mistral.ai/api-keys/",
        "SonioxApiKey" => "https://console.soniox.com/",
        "GeminiApiKey" or "GeminiTranscribeApiKey" => "https://aistudio.google.com/apikey",
        "GrokApiKey" => "https://console.x.ai/",
        "CerebrasApiKey" => "https://cloud.cerebras.ai/platform/",
        "MetaApiKey" => "https://llama.developer.meta.com/",
        _ => string.Empty,
    };

    // A table row carries its own action button. Every command on the view model works on the
    // selected model, so a row action selects its row first and then runs the command.
    private ManagedModelViewModel? SelectModelRow(object? sender)
    {
        if (_viewModel.Models is null
            || sender is not Control { DataContext: ManagedModelViewModel row }) return null;
        _viewModel.Models.Selected = row;
        return row;
    }

    /// <summary>
    /// Windows guards a model delete twice: a mode still pointing at the model blocks it
    /// outright, and otherwise a YesNo MessageBox confirms
    /// (Views/Pages/Settings/ModelsSettingsPage.xaml.cs:802-803, 843-850). Linux deleted on the
    /// first click with neither check.
    /// </summary>
    private async void OnModelRowDelete(object? sender, RoutedEventArgs e)
    {
        if (SelectModelRow(sender) is not { } row || _viewModel.Models is not { } models) return;
        // A damaged model works for no mode, so it may always go.
        if (!row.IsDamaged && ModeUsingModel(row) is { } modeName)
        {
            await ConfirmWindow.ShowNoticeAsync(this,
                L("linux.models.delete.inUse.title"),
                LF("linux.models.delete.inUse.message", row.DisplayName, modeName));
            return;
        }
        var confirmed = await ConfirmWindow.ShowAsync(this,
            L("settings.models.delete.confirm.title"),
            LF("settings.models.delete.confirm.message", row.DisplayName));
        if (!confirmed) return;
        if (models.DeleteCommand.CanExecute(null)) models.DeleteCommand.Execute(null);
    }

    /// <summary>The name of the first mode whose transcription model is this row, if any.</summary>
    private string? ModeUsingModel(ManagedModelViewModel row)
    {
        // ModelId, not Id: Id is Capability.Key, a composite library key that never equals the
        // catalog id a mode stores, so the guard silently matched nothing.
        var id = string.IsNullOrEmpty(row.ModelId) ? row.Model?.Id : row.ModelId;
        if (string.IsNullOrEmpty(id)) return null;
        foreach (var mode in _viewModel.Modes.Items)
        {
            var used = mode.ProviderType == "cloud"
                ? mode.CloudTranscriptionModel
                : mode.LocalEngine == "parakeet" ? mode.LocalParakeetModel : mode.ModelType ?? mode.Model;
            if (string.Equals(used, id, StringComparison.OrdinalIgnoreCase)) return mode.Name;
            if (string.Equals(mode.LocalPostProcessingModel, id, StringComparison.OrdinalIgnoreCase)) return mode.Name;
        }
        return null;
    }

    private void OnStatusModelDownload(object? sender, RoutedEventArgs e) => NavigateFromModel("models");

    private void NavigateFromModel(string page)
    {
        try
        {
            GoTo(page);
        }
        catch (ArgumentException) { _viewModel.Status.Failure("models.navigation_unavailable", L("linux.error.navigation_unavailable")); }
    }

    /// <summary>
    /// Windows disables the button, relabels it "Exporting...", and then reports the outcome in a
    /// MessageBox rather than leaving it in a status line at the foot of the page. Cancelling the
    /// picker returns before any relabel, which is why the swap happens after the picker and not
    /// before it.
    /// </summary>
    private async void OnExportDiagnostics(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.About is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L("settings.about.exportDiagnostics.dialogTitle"),
            SuggestedFileName = $"hyperwhisper-diagnostics-{DateTime.UtcNow:yyyy-MM-dd}.zip",
            DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType(L("linux.picker.zip_archive")) { Patterns = ["*.zip"], MimeTypes = ["application/zip"] }],
            ShowOverwritePrompt = true,
        });
        if (file is null) return;

        using (BeginButtonWork("AboutExportDiagnosticsButton", "settings.about.exportDiagnostics.exporting"))
            await _viewModel.About.ExportDiagnosticsAsync(file.Path.LocalPath, _lifetime.Token);

        if (Program.IsSmokeTest) return;
        var failed = _viewModel.About.Status.HasError;
        await ConfirmWindow.ShowNoticeAsync(this,
            L(failed ? "settings.about.exportDiagnostics.failed.title"
                     : "settings.about.exportDiagnostics.success.title"),
            failed
                ? _localization.Format("settings.about.exportDiagnostics.failed.message",
                    _viewModel.About.Status.Message)
                : L("settings.about.exportDiagnostics.success.message"));
    }

    /// <summary>
    /// Disable a button and swap its label for the duration of a piece of work, then put both
    /// back. Windows writes this as a captured originalContent plus a try/finally on every such
    /// button; the disposable is the same shape, so a failure cannot leave a button reading
    /// "Exporting..." forever.
    /// </summary>
    private IDisposable BeginButtonWork(string buttonName, string busyLabelKey)
    {
        var button = FindNamed<Button>(buttonName);
        if (button is null) return new ButtonWork(null, null);
        var original = button.Content;
        button.Content = L(busyLabelKey);
        button.IsEnabled = false;
        return new ButtonWork(button, original);
    }

    private sealed class ButtonWork(Button? button, object? original) : IDisposable
    {
        public void Dispose()
        {
            if (button is null) return;
            button.Content = original;
            button.IsEnabled = true;
        }
    }

    private void OnOpenLogs(object? sender, RoutedEventArgs e) => OpenFixedLocation(_platformServices.Paths.LogsDirectory);
    private void OnOpenSupport(object? sender, RoutedEventArgs e) => OpenSafeUri(TraySupportUri);
    private void OnOpenSpeedComparison(object? sender, RoutedEventArgs e) => OpenSafeUri(SpeedComparisonUri);

    /// <summary>
    /// Windows closes its General page with settings.version.detail. The section view model only
    /// re-presents SettingsViewModel, so the two version strings come from the About view model
    /// the same shell owns, and the line is written once the page is on screen.
    /// </summary>
    private void UpdateGeneralVersionText()
    {
        if (FindNamed<TextBlock>("SettingsVersionText") is not { } version || _viewModel.About is null) return;
        version.Text = _localization.Format(
            "settings.version.detail", _viewModel.About.AppVersion, _viewModel.About.PackageVersion);
    }

    private async Task InitializeOnboardingAsync()
    {
        // The app writes settings.json soon after it starts, so a setup the user quit half way is not
        // a fresh profile on the next start. The pending mark offers it again (Windows does the same).
        if (Program.IsSmokeTest || (!_isFreshProfile && !_settings.Get("onboarding.pending", false))
                            || _settings.Get("onboarding.completed", false) || _settings.Get("onboarding.skipped", false))
        {
            // No view model is assigned on this path, so the overlay keeps whatever IsVisible
            // the binding could not supply. Close it here as well as in XAML, because a
            // visible overlay covers every page and blocks all input.
            OnboardingOverlay.IsVisible = false;
            return;
        }
        var soundSettings = LinuxSoundSettings.Find();
        var permissions = new LinuxOnboardingPermissionsViewModel(
            ReadOnboardingCapabilities(),
            new(
                () => { _viewModel.Recording?.RefreshDevices(); return ReadOnboardingCapabilities(); },
                async command => (await _platformServices.TextInjection.CopyToClipboardAsync(command, _lifetime.Token)).IsSuccess,
                soundSettings is null ? null : () => _ = Process.Start(soundSettings)),
            _viewModel.Settings.ToggleShortcutDisplay,
            L);
        var probe = new LinuxMetadataOnlyHealthProbe();
        var providerLabels = new OptionLabelConverter(_localization);
        var backend = new LiveLinuxOnboardingBackend(
            _viewModel, new ModeRepository(_database), _platformServices.CredentialStore, _modelManager,
            _onboardingReadiness, probe,
            _platformServices.LocalWhisperCapability.IsAvailable,
            _platformServices.LocalParakeetCapability.IsAvailable,
            id => providerLabels.Convert(id, typeof(string), "provider.", _localization.Culture) as string ?? id,
            L,
            account => OpenOnboardingUri(ApiKeyConsoleUrl(account)),
            () => QueueErrorToast(() => ("onboarding.restore_failed", L("onboarding.restore.mode.failed"))));
        _onboarding = new LinuxOnboardingViewModel(
            permissions,
            backend,
            _viewModel.Recording?.AudioDevices ?? [],
            _viewModel.Recording?.SelectedAudioDevice,
            PersistOnboardingDecision,
            // Onboarding's pick is the saved choice too, so Home and Settings show it at once.
            device =>
            {
                if (_viewModel.Microphone is { } microphone) microphone.ChooseDevice(device);
                else if (_viewModel.Recording is not null) _viewModel.Recording.SelectedAudioDevice = device;
            },
            L,
            _viewModel.Microphone is { } meterMicrophone
                ? new LinuxOnboardingMeter(meterMicrophone.LevelTest,
                    () => IsVisible && WindowState != WindowState.Minimized
                        && !_recordingSession.HasPreparedAudio && !_recordingSession.IsRecordingOrFinishing,
                    action => Dispatcher.UIThread.Post(action))
                : null,
            // A step the user has left asks nothing, however long the recording is.
            () => _ = _interaction.ConfirmCancelRecordingAsync(),
            () => _trayAvailable);
        _recordingSession.IsTrial = () => _onboarding?.IsTrialOpen == true;
        _recordingSession.TrialCompleted = result => Dispatcher.UIThread.Post(() => _onboarding?.CompleteTrial(result));
        // The list above is a snapshot, and it is normally taken before the first enumeration
        // lands — the shell enumerates on a background thread and posts the result here. Track
        // every later refill, or the microphone step shows an empty picker for the whole flow
        // on a desktop with a working microphone (issue #626).
        if (_viewModel.Recording is { } recording)
        {
            recording.DevicesChanged += OnRecordingDevicesChanged;
            _onboarding.SetDevices(recording.AudioDevices, recording.SelectedAudioDevice);
        }
        OnboardingOverlay.DataContext = _onboarding;
        _onboarding.PropertyChanged += OnOnboardingChangedForTray;
        _settings.Set("onboarding.pending", true);
        _ = _settings.Save();
        _onboarding.Show();
    }

    private void OnRecordingDevicesChanged(object? sender, EventArgs e)
    {
        if (sender is not TranscriptionWorkflowViewModel recording) return;
        _onboarding?.SetDevices(recording.AudioDevices, recording.SelectedAudioDevice);
    }

    private LinuxOnboardingCapabilities ReadOnboardingCapabilities()
    {
        var audio = (_platformServices.AudioRecorder as PulseAudioRecorder)?.GetCapabilities();
        var injection = (_platformServices.TextInjection as LinuxTextInjectionService)?.GetCapabilities();
        var shortcuts = (_platformServices.GlobalShortcuts as LinuxGlobalShortcutService)?.GetCapabilities();
        // Only the evdev backend reads the keyboard devices; X11 shortcuts need no group.
        var needsInput = injection?.UInputAvailable == false || shortcuts is { Available: false, Backend: "evdev" };
        return new(audio?.Available == true, injection?.ClipboardAvailable == true, injection?.UInputAvailable == true,
            shortcuts?.Available == true, needsInput ? LinuxInputAccess.MissingStep() : null);
    }

    private void OpenOnboardingUri(string address)
    {
        if (TryOpenInBrowser(new Uri(address))) return;
        QueueErrorToast(() => ("link.open_failed", $"{L("linux.error.tray_link_failed")} {address}"));
    }

    private bool PersistOnboardingDecision(bool skipped)
    {
        _settings.Set("onboarding.completed", !skipped);
        _settings.Set("onboarding.skipped", skipped);
        _settings.Remove("onboarding.pending");
        var saved = _settings.Save();
        if (saved.IsSuccess) return true;
        _viewModel.Status.Failure(saved.Error!.Code, L("linux.onboarding.save_failed"));
        return false;
    }

    private async void OnOnboardingTestDictation(object? sender, EventArgs e)
    {
        if (_onboarding is not { IsTestReady: true } onboarding) return;
        try
        {
            if (_recordingSession.HasOpenSession) await _interaction.StopRecordingAsync(_lifetime.Token);
            else
            {
                await _interaction.StartRecordingAsync(_lifetime.Token);
                // The toast names the reason; the step must not go on saying that nothing happened.
                if (!_recordingSession.HasOpenSession) onboarding.Trial.Fail();
                // The user left the step while the microphone was still opening.
                else if (!onboarding.IsTrialOpen) await _interaction.ConfirmCancelRecordingAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch { onboarding.Trial.Fail(); }
    }

    /// <summary>
    /// Settings -> About -> Open logs. About.Status is bound nowhere, so a failure is a toast,
    /// raised per click as in OpenSafeUri (#1262).
    /// </summary>
    private void OpenFixedLocation(string path)
    {
        try
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var start = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(path);
            _ = Process.Start(start);
        }
        catch
        {
            var message = L("linux.error.open_logs_failed");
            QueueErrorToast(() => ("about.open_logs_failed", message));
        }
    }

    private static readonly Uri SpeedComparisonUri = new("https://www.hyperwhisper.com/en/latency");
    private static readonly Uri LocalApiDocsUri = new("https://hyperwhisper.com/docs/api-reference/local-api/overview");
    private static readonly Uri LocalApiMcpGuideUri = new("https://hyperwhisper.com/docs/api-reference/local-api/mcp-setup");

    /// <summary>
    /// The About and Local API page links. They have their own allow-list: routing them through
    /// OpenAccountUri, which accepts only the 2 Cloud account links, rejected every click (#1259).
    /// About.Status is bound nowhere, so a failure is a toast, raised per click as in OpenCloudAccountUri.
    /// </summary>
    private void OpenSafeUri(Uri uri)
    {
        var allowed = uri == TraySupportUri || uri == SpeedComparisonUri
            || uri == LocalApiDocsUri || uri == LocalApiMcpGuideUri || uri == DownloadPageUri;
        if (allowed && TryOpenInBrowser(uri)) return;
        var message = $"{L("linux.error.tray_link_failed")} {uri.AbsoluteUri}";
        QueueErrorToast(() => ("link.open_failed", message));
    }

    private static bool TryOpenInBrowser(Uri uri)
    {
        try
        {
            _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    private async void OnLocalApiSettingsChanged(object? sender, EventArgs e)
    {
        // The close path flushes a pending settings save (#692), and Save() raises this event.
        // Starting a fresh host there would race the ShutdownLocalApiAsync() a few statements
        // later and could leave a socket bound after the window has gone.
        if (_closing) return;
        try { await ApplyLocalApiSettingsAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch { _viewModel.Settings.Status.Failure("local_api.apply_failed", L("linux.error.local_api_apply_failed")); }
    }

    private void OnDesktopSettingsChanged(object? sender, EventArgs e)
    {
        try { ApplyDesktopSettings(); }
        catch { _viewModel.Settings.Status.Failure("desktop_settings.apply_failed", L("linux.error.desktop_settings_apply_failed")); }
    }

    private void OnTelemetrySettingsChanged(object? sender, EventArgs e) => ApplyTelemetrySettings();

    private async void OnStorageSettingsChanged(object? sender, EventArgs e)
    {
        // As on macOS, a new unit takes effect at the next check. A wrong one can be put right before
        // anything is deleted. With minutes or hours the next check is near, so no other change needs one.
        if (_storageLoop.Schedule(_viewModel.Settings.AutoDeleteUnit))
        {
            ShowNextStorageCheck();
            return;
        }
        if (_viewModel.Settings.AutoDeleteUnit != StorageRetentionUnit.Days) return;
        try { await RunStorageMaintenanceAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch { SetStorageError(L("linux.storage.maintenance_failed"), maintenance: true); }
    }

    private async Task ReportStorageMaintenanceFailureAsync(Exception exception)
    {
        await Dispatcher.UIThread.InvokeAsync(() => SetStorageError(
            L(exception is StorageCleanupPersistenceException ? "linux.storage.cleanup_failed" : "linux.storage.maintenance_failed"),
            maintenance: true));
        _platformServices.Telemetry.Capture(exception);
        await WriteDiagnosticAsync(DiagnosticSeverity.Error, DiagnosticComponent.Storage, DiagnosticOutcome.Failed)
            .ConfigureAwait(false);
    }

    private async Task<TranscriptStorageCleanupResult> RunStorageMaintenanceAsync(CancellationToken cancellationToken)
    {
        await _storageMaintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _viewModel.Settings;
            TranscriptStorageCleanupResult cleanup;
            try
            {
                cleanup = await _storageCoordinator.CleanupAsync(
                    new StorageRetentionPolicy(settings.KeepAudioFiles, settings.AutoDeleteEnabled, settings.AutoDeleteValue, settings.AutoDeleteUnit),
                    DateTimeOffset.UtcNow,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The row delete commits before the audio files go, so rows may be gone after a throw.
                _viewModel.History.MarkStale();
                throw;
            }
            // Cleanup deletes rows and audio in its own context and does not reload History, and
            // a History visit no longer re-queries on its own (#2099), so say the rows may be gone.
            if (cleanup.TranscriptsDeleted > 0 || cleanup.AudioFilesDeleted > 0)
                _viewModel.History.MarkStale();
            // PersistenceFailure is a delete SQLite refused: nothing was removed. Keep the last
            // real sweep on the status line rather than a 0-row "cleanup" stamped now (#974).
            if (cleanup.Status == StorageLifecycleStatus.PersistenceFailure)
            {
                await ReportStorageMaintenanceFailureAsync(new StorageCleanupPersistenceException()).ConfigureAwait(false);
                return cleanup;
            }
            var inventory = await _storageCoordinator.InventoryAsync(cancellationToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => UpdateStorageStatus(inventory, cleanup));
            return cleanup;
        }
        finally
        {
            _storageMaintenanceGate.Release();
        }
    }

    private void UpdateStorageStatus(RecordingInventoryResult inventory, TranscriptStorageCleanupResult cleanup)
    {
        var size = inventory.TotalBytes < 1024 * 1024
            ? $"{inventory.TotalBytes / 1024d:0.0} KiB"
            : $"{inventory.TotalBytes / (1024d * 1024d):0.0} MiB";
        var cleanupText = cleanup.Status == StorageLifecycleStatus.Disabled
            ? L("linux.storage.no_cleanup")
            : _localization.FormatLastCleanup(cleanup.CompletedAtUtc.LocalDateTime,
                cleanup.TranscriptsDeleted, cleanup.AudioFilesDeleted);
        // Windows reports no disk usage on this page, so the inventory line has no home here any
        // more; what it fed was the Linux-only card. The last-cleanup line stays, because Windows
        // draws that one too (LastCleanupInfoPanel). It goes through the page's view model: the
        // Storage page is a template that exists only while shown, so a sweep before the first
        // visit, or a revisit, found no control to write into (#1371).
        _viewModel.Storage.LastCleanupText = cleanupText;
        if (cleanup.Status == StorageLifecycleStatus.Completed)
            SetStorageError(null, maintenance: true);
    }

    /// <summary>
    /// Windows confirms, swaps the button label to "Deleting...", then reports the count in a
    /// second box (Views/Pages/Settings/StorageSettingsPage.xaml.cs:164-205). Linux ran the
    /// cleanup straight off the first click with no prompt and no result.
    /// </summary>
    private async void OnDeleteStoredAudioNow(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmWindow.ShowAsync(this,
            L("settings.storage.autoDelete.confirmDelete.title"),
            L("settings.storage.autoDelete.confirmDelete.message"));
        if (!confirmed) return;
        var button = sender as Button;
        var restore = button?.Content;
        if (button is not null)
        {
            button.IsEnabled = false;
            button.Content = L("settings.storage.autoDelete.deleting");
        }
        try
        {
            var cleanup = await RunStorageMaintenanceAsync(_lifetime.Token);
            // CleanupAsync reports a refused delete as a status, not an exception, so without
            // this check Delete Now said "Deleted 0" while every row stayed (#974).
            if (cleanup.Status == StorageLifecycleStatus.PersistenceFailure)
            {
                await ConfirmWindow.ShowNoticeAsync(this,
                    L("settings.storage.autoDelete.deleteFailed.title"),
                    LF("settings.storage.autoDelete.deleteFailed.message", L("linux.storage.cleanup_failed")));
                return;
            }
            await ConfirmWindow.ShowNoticeAsync(this,
                L("settings.storage.autoDelete.deleteComplete.title"),
                LF("settings.storage.autoDelete.deleteComplete.message",
                   cleanup.AudioFilesDeleted));
        }
        catch (Exception exception)
        {
            SetStorageError(L("linux.storage.cleanup_failed"), maintenance: true);
            await ConfirmWindow.ShowNoticeAsync(this,
                L("settings.storage.autoDelete.deleteFailed.title"),
                LF("settings.storage.autoDelete.deleteFailed.message", exception.Message));
        }
        finally
        {
            if (button is not null)
            {
                button.Content = restore;
                button.IsEnabled = true;
            }
        }
    }

    private void OnOpenRecordingsFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_platformServices.Paths.RecordingsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var start = new ProcessStartInfo("xdg-open")
            {
                UseShellExecute = false,
            };
            start.ArgumentList.Add(_platformServices.Paths.RecordingsDirectory);
            _ = Process.Start(start);
        }
        catch { SetStorageError(L("linux.storage.open_failed")); }
    }

    // Telemetry keeps the exception type and strips the message. The coordinator returns
    // only a status for a refused commit, so give that failure a distinct type.
    private sealed class StorageCleanupPersistenceException : Exception { }

    private void SetStorageError(string? text, bool maintenance = false)
    {
        // A successful sweep says nothing about a folder error, and vice versa.
        if (text is null && maintenance != _storageErrorIsMaintenance) return;
        _storageErrorIsMaintenance = maintenance;
        _viewModel.Storage.ErrorText = text;
    }

    private void ApplyTelemetrySettings()
    {
        if (_viewModel.Settings.EnableErrorLogging) _ = _platformServices.Telemetry.Initialize();
        else _platformServices.Telemetry.Shutdown();
    }

    private void ApplyDesktopSettings()
    {
        UpdateShortcutHint();
        var settings = _viewModel.Settings;
        // First, so a shortcut fault that returns early below can never leave a stale cap in force.
        // The coordinator reads it when the next recording starts; one already running keeps its own.
        _interaction.MaximumRecordingDuration = settings.MaxRecordingDuration;
        ApplyTheme();
        _overlay.ApplyPreference();
        var soundVolume = _platformServices.SoundEffects.ConfigureVolume(settings.SoundEffectsVolume);
        if (soundVolume.IsFailure)
            settings.Status.Failure(soundVolume.Error!.Code, soundVolume.Error.Message);
        _platformServices.TextInjection.SetClipboardHistoryPrivacyPolicy(
            settings.HideFromClipboardHistory
                ? ClipboardHistoryPrivacyPolicy.BestEffort
                : ClipboardHistoryPrivacyPolicy.Disabled);
        // Wayland only: the AT-SPI focus check is what this switch may skip. X11 keeps its own
        // xprop/wmctrl check, so the row is hidden there and the opt-in is never applied.
        if (_platformServices.TextInjection is LinuxTextInjectionService linuxInjection)
        {
            settings.WaylandPasteWithoutFocusCheckAvailable = linuxInjection.SupportsPasteWithoutFocusCheck;
            linuxInjection.SetPasteWithoutFocusCheck(
                linuxInjection.SupportsPasteWithoutFocusCheck && settings.WaylandPasteWithoutFocusCheck);
        }
        settings.ClipboardHistoryPrivacyStatus = settings.HideFromClipboardHistory
            ? _platformServices.TextInjection.ClipboardHistoryPrivacyCapability == ClipboardHistoryPrivacyCapability.BestEffortAvailable
                ? L("linux.clipboard.privacy_enabled")
                : L("linux.clipboard.privacy_unavailable")
            : L("linux.clipboard.privacy_disabled");
        if (_platformServices.ApplicationContext is LinuxApplicationContextProvider contextProvider)
        {
            var capability = contextProvider.GetCapabilities();
            settings.DesktopContextStatus = capability.Backend.StartsWith("gnome-", StringComparison.Ordinal)
                ? LF("linux.desktop.context_gnome", capability.Detail)
                : LF("linux.desktop.context", capability.Detail);
        }
        // Applies whether or not the shortcuts below can be parsed and started (#3340).
        var clipboardRestoreDelay = TimeSpan.FromSeconds(settings.ClipboardRestoreDelaySeconds);
        _interaction.SetClipboardRestoreDelay(clipboardRestoreDelay);
        var toggle = ParseShortcut(settings.ToggleShortcutModifiers, settings.ToggleShortcutKey);
        var cancel = ParseShortcut(settings.CancelShortcutModifiers, settings.CancelShortcutKey);
        var changeMode = ParseShortcut(settings.ChangeModeShortcutModifiers, settings.ChangeModeShortcutKey);
        var shortcutFailure = new[] { toggle, cancel, changeMode }.FirstOrDefault(item => item.IsFailure);
        var pttMode = Enum.TryParse<PushToTalkMode>(settings.PushToTalkMode, true, out var parsedMode)
            ? parsedMode : PushToTalkMode.Disabled;
        var modifier = Enum.TryParse<ModifierSide>(settings.PushToTalkModifier, true, out var parsedModifier)
            ? parsedModifier : ModifierSide.LeftAlt;
        var custom = SettingsViewModel.ParseShortcut(settings.PushToTalkShortcutModifiers, settings.PushToTalkShortcutKey);
        var result = shortcutFailure?.Error is { } shortcutError
            ? PlatformResult.Failure(shortcutError.Code, shortcutError.Message)
            : _interaction.ConfigureAndStart(new LinuxInteractionConfiguration(
                toggle.Value,
                new PushToTalkConfiguration(pttMode, modifier, custom.Value, settings.PushToTalkDoublePressLock),
                clipboardRestoreDelay,
                ChangeModeShortcut: changeMode.Value)
            {
                SessionCancelShortcut = cancel.Value,
            });
        if (result.IsFailure)
        {
            // Only the shortcuts are held back: the last working set stays live, and everything
            // saved next to it still applies, here and below (#2934).
            _interaction.KeepShortcuts(clipboardRestoreDelay, settings.PushToTalkDoublePressLock);
            if (shortcutFailure is not null) settings.Status.Failure(result.Error!.Code, result.Error.Message);
            // A keyboard-permission failure names its fix (usermod, or log out and back in).
            var message = LinuxShortcutStartMessages.Describe(result.Error!, L);
            ShowPlatformStatus(LF("linux.platform.warning", message), true);
            // Windows carries the same fault as an inline banner at the top of Home, not only
            // as a settings error, so the user sees it where recording is explained.
            ReportShortcutConflict(message);
        }
        else
        {
            ShowPlatformStatus(LF("linux.platform.connected", _platformServices.Paths.DataDirectory), false);
            _viewModel.Home.ClearShortcutConflict();
        }

        var wantedAutostart = settings.AutostartEnabled;
        var autostart = wantedAutostart ? _platformServices.Autostart.Enable() : _platformServices.Autostart.Disable();
        // Windows reverts the checkbox and puts the failure in front of the user rather than
        // leaving a switch on that did not take: settings.general.startup.enableFailed /
        // .disableFailed in an OK box titled common.error. Only the enable path reported anything
        // here, into a status line at the foot of the page, and the checkbox stayed where the
        // click left it, so the UI claimed a setting the desktop file does not have.
        if (autostart.IsFailure)
        {
            _viewModel.Settings.AutostartEnabled = !wantedAutostart;
            if (FindNamed<CheckBox>("SettingsAutostart") is { } box) box.IsChecked = !wantedAutostart;
            _viewModel.Settings.Status.Failure(autostart.Error!.Code, autostart.Error.Message);
            var messageKey = wantedAutostart
                ? "settings.general.startup.enableFailed"
                : "settings.general.startup.disableFailed";
            _ = ConfirmWindow.ShowNoticeAsync(this, L("common.error"), L(messageKey));
        }
        _platformServices.MicrophoneKeepWarm.Configure(
            settings.KeepMicrophoneWarm, _viewModel.Recording?.SelectedAudioDevice?.Id);
    }

    /// <summary>
    /// "system" names the desktop's variant instead of asking for Default: going back to Default from
    /// Light or Dark, Avalonia leaves ActualThemeVariant null, so no theme brush resolves and the
    /// window goes blank (#2517). <see cref="OnPlatformColorsChanged"/> keeps it following the desktop.
    /// </summary>
    private void ApplyTheme(PlatformColorValues? desktop = null)
    {
        if (Avalonia.Application.Current is not { } application) return;
        application.RequestedThemeVariant = _viewModel.Settings.ThemeMode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => (desktop ?? application.PlatformSettings?.GetColorValues())?.ThemeVariant == PlatformThemeVariant.Dark
                ? ThemeVariant.Dark : ThemeVariant.Light,
        };
    }

    private void OnPlatformColorsChanged(object? sender, PlatformColorValues values) => ApplyTheme(values);

    private PlatformResult<GlobalShortcut?> ParseShortcut(string? modifiersText, string? keyText)
    {
        var normalizedModifiers = string.IsNullOrWhiteSpace(modifiersText) ? "None" : modifiersText.Trim();
        if (!Enum.TryParse<ShortcutModifiers>(normalizedModifiers, true, out var modifiers)
            || (modifiers & ~(ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift | ShortcutModifiers.Meta)) != 0)
            return PlatformResult<GlobalShortcut?>.Failure(
                "interaction.shortcut_modifiers_invalid",
                L("linux.error.shortcut_modifiers_invalid"));
        var key = keyText?.Trim() ?? string.Empty;
        if (modifiers == ShortcutModifiers.None && key.Length == 0)
            return PlatformResult<GlobalShortcut?>.Success(null);
        if (key.Length == 0 && modifiers is ShortcutModifiers.Control or ShortcutModifiers.Alt
            or ShortcutModifiers.Shift or ShortcutModifiers.Meta)
            return PlatformResult<GlobalShortcut?>.Failure(
                "interaction.shortcut_bare_modifier",
                L("linux.error.shortcut_bare_modifier"));
        return PlatformResult<GlobalShortcut?>.Success(key.Length == 0
            ? new GlobalShortcut(modifiers)
            : new GlobalShortcut(modifiers, new ShortcutKeyCode(key)));
    }

    private Task StopFromOverlayAsync() => _interaction.StopRecordingAsync();

    private Task RetryFromOverlayAsync(HyperWhisper.Data.Entities.Mode? mode = null) =>
        _interaction.RetryRecordingAsync(token => _recordingSession.Bar.RetryAsync(mode, token));

    private Task ConfirmCancelFromOverlayAsync() => _interaction.ConfirmCancelRecordingAsync();

    private void DismissCancelFromOverlay() => _interaction.DismissCancelConfirmation();

    private void OnInteractionFailed(object? sender, PlatformError error)
    {
        _viewModel.Status.Failure(error.Code, error.Code switch
        {
            TranscriptionWorkflow.RecordingUnreadableErrorCode => L("audio.error.readFile"),
            TranscriptionWorkflow.RetryAudioMissingErrorCode => L("recording.retry.failed.missing"),
            _ => LinuxRecordingFailureText.KeyFor(error.Code) is { } key ? L(key) : error.Message,
        });
    }

    private void OnPostProcessingFailed(PostProcessingFailure failure)
    {
        _lifecycleDiagnostics?.Note(DiagnosticSeverity.Warning, "Transcription",
            $"clean-up {failure.Code} ({failure.Mode.PostProcessingProvider}): {failure.Message}");
        Dispatcher.UIThread.Post(() => QueueErrorToast(() => LinuxPostProcessingFailureText.Describe(failure, _localization)));
    }

    /// <summary>
    /// macOS shows <c>recording.maxDuration.reachedToast</c> as a warning toast
    /// and then stops and transcribes. The Linux toast is the same warning pill every interaction
    /// failure uses, and the status line carries the same sentence, as it did for the fixed cap.
    /// </summary>
    private void OnInteractionDurationLimitReached(object? sender, InteractionDurationLimitReachedEventArgs args)
    {
        // The shell failure toasts by itself, each time (#1272).
        _viewModel.Status.Failure("interaction.recording_duration_limit_reached",
            LF("recording.maxDuration.reachedToast", args.LimitMinutes));
    }

    // =====================================================================================
    // THE ERROR TOAST
    //
    // Windows raises ErrorToastWindow from ~25 sites. Every one of them is a failure the user
    // needs to see while they are typing into ANOTHER application, which is why it is a floating
    // pill above the recording overlay and not a line in the main window.
    //
    // Linux funnels the same failures through two observable surfaces -- the shell UiStatus (what
    // the 11px status bar renders) and the transcription workflow's own error state. Routing the
    // toast off those two covers the whole set at once, rather than by transcribing 25 call sites
    // that would then drift. The status line is left exactly as it was: the toast is additive.
    // =====================================================================================

    private LinuxErrorToastWindow? _errorToast;
    private (Func<(string? Code, string Message)> Read, Func<string?>? Title)? _queuedErrorToast;
    private bool _shuttingDown;

    /// <summary>
    /// The recording workflow writes ErrorCode and THEN Message, so the first notification arrives with a
    /// stale message. Coalescing both notifications into one dispatcher turn means the toast always
    /// reads the settled pair, and a single failure never raises two toasts.
    /// </summary>
    private void QueueErrorToast(Func<(string? Code, string Message)> read, Func<string?>? title = null)
    {
        var queued = _queuedErrorToast is not null;
        _queuedErrorToast = (read, title); // the newest failure is the one shown
        if (queued) return;
        Dispatcher.UIThread.Post(() =>
        {
            var (newest, newestTitle) = _queuedErrorToast!.Value;
            _queuedErrorToast = null;
            try
            {
                var (code, message) = newest();
                if (code is null || string.IsNullOrWhiteSpace(message)) return;
                ShowErrorToast(message, ClassifyErrorToastAction(code), newestTitle?.Invoke());
            }
            catch { /* Error feedback must never become a second failure. */ }
        }, DispatcherPriority.Background);
    }

    private void ShowErrorToast(string message, LinuxErrorToastAction action, string? title)
    {
        // The smoke test is a headless self-check that tears the app down as soon as it has walked
        // the tree; opening a second top-level window on the way out raced its shutdown and threw
        // "Dispatcher shut down". Every other transient surface here is guarded the same way.
        if (Program.IsSmokeTest || _shuttingDown) return;
        // Windows dismisses the previous toast before showing the next, so two failures in a row
        // never stack into two overlapping pills.
        _errorToast ??= CreateErrorToast();
        _errorToast.DismissImmediately();
        _errorToast.ShowError(message, action, title: title, actionLabel: L(ErrorToastActionLabelKey(action)));
    }

    private LinuxErrorToastWindow CreateErrorToast()
    {
        var toast = new LinuxErrorToastWindow();
        toast.SettingsRequested += OnErrorToastSettingsRequested;
        return toast;
    }

    /// <summary>
    /// Windows decides the button's destination from the exception type: a missing or rejected API
    /// key opens the API-keys surface, a cloud-account problem goes to the Cloud settings section,
    /// and a missing local post-processing model goes to the Model Library. Linux carries the same
    /// distinctions in the error CODE, so the mapping is made from that rather than from the text.
    /// </summary>
    internal static LinuxErrorToastAction ClassifyErrorToastAction(string code)
    {
        var value = code.ToLowerInvariant();
        // An account page did not open (#2632). The Cloud settings page is where the user clicked Get
        // Credits or Manage account, and nothing there fixes either case, so the toast offers no button.
        // link_failed: the browser could not open the page; its message ends with the URL to copy.
        // link_rejected: the URL was not one of the two known account pages, so OpenAccountUri never
        // opened it and its message carries no URL.
        if (value is "account.link_failed" or "account.link_rejected")
            return LinuxErrorToastAction.None;
        if (value.Contains("credential", StringComparison.Ordinal)
            || value.Contains("api_key", StringComparison.Ordinal)
            || value.Contains("apikey", StringComparison.Ordinal)
            || value.Contains("unauthorized", StringComparison.Ordinal))
            return LinuxErrorToastAction.ApiKeys;
        if (value.StartsWith("account.", StringComparison.Ordinal)
            || value.Contains("cloud_account", StringComparison.Ordinal))
            return LinuxErrorToastAction.CloudSettings;
        if (value.StartsWith("models.", StringComparison.Ordinal)
            || value.Contains("model_not_downloaded", StringComparison.Ordinal)
            || value.Contains("model_missing", StringComparison.Ordinal)
            || value.Contains("model_not_installed", StringComparison.Ordinal))
            return LinuxErrorToastAction.ModelLibrary;
        return LinuxErrorToastAction.None;
    }

    /// <summary>The button says where it goes when that is the Model Library, as on macOS (#2035).</summary>
    internal static string ErrorToastActionLabelKey(LinuxErrorToastAction action) =>
        action == LinuxErrorToastAction.ModelLibrary
            ? "mode.editor.localLlm.openModelsSettings" : "common.open.settings";

    private void OnErrorToastSettingsRequested(object? sender, LinuxErrorToastAction action)
    {
        try
        {
            // Windows shows and activates the main window first: the toast is the only thing on
            // screen when the app is minimised to tray.
            if (!IsVisible) Show();
            Activate();
            switch (action)
            {
                case LinuxErrorToastAction.ApiKeys:
                    NavigateFromModel("models");
                    // Windows auto-opens the API-keys modal over the Model Library.
                    Dispatcher.UIThread.Post(() => OnModelCredentialAction(this, new RoutedEventArgs()),
                        DispatcherPriority.Background);
                    break;
                case LinuxErrorToastAction.ModelLibrary:
                    NavigateFromModel("models");
                    break;
                case LinuxErrorToastAction.CloudSettings:
                    NavigateFromModel("account");
                    break;
            }
        }
        catch { }
    }

    private void OnChangeModeRequested(object? sender, EventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) CycleMode();
        else Dispatcher.UIThread.Post(CycleMode);
    }

    private void CycleMode()
    {
        try
        {
            var next = LinuxModeCycler.Next(_viewModel.Modes.Items, _viewModel.Modes.Selected, LinuxCloudStartGate.IsOnline());
            if (next is null) return;
            _viewModel.Modes.Selected = next;
            _overlay.ModeChanged(LinuxOverlayModeLabel.Create(next.Name));
            ShowModeChangeToast(next.Name);
        }
        catch { /* Mode feedback and cycling must not interrupt recording. */ }
    }

    private LinuxModeChangeToastWindow? _modeToast;

    /// <summary>
    /// The tray's Select Mode row. The id comes from the list this window published
    /// (LinuxStatusNotifierItemService resolves the helper's index against it), and the
    /// mode may have been deleted since, so it is looked up again. False refuses the pick.
    /// </summary>
    private bool SelectModeFromTray(Guid id)
    {
        var mode = _viewModel.Modes.Items.FirstOrDefault(item => item.Id == id);
        if (mode is null) return false;
        if (ReferenceEquals(mode, _viewModel.Modes.Selected)) return true;
        _viewModel.Modes.Selected = mode;
        try
        {
            _overlay.ModeChanged(LinuxOverlayModeLabel.Create(mode.Name));
            ShowModeChangeToast(mode.Name);
        }
        catch { /* Feedback must not undo a selection that already happened. */ }
        return true;
    }

    private bool _trayModeMenuQueued;

    private void OnModesChangedForTray(object? sender, PropertyChangedEventArgs e)
    {
        // IsRefreshing dropping is the end of a reload: the one publish it was holding back.
        if (e.PropertyName is nameof(ModesViewModel.Selected) or nameof(ModesViewModel.IsRefreshing))
            ScheduleTrayModeMenu();
    }

    // Add, delete, reload, and a saved rename (Save replaces the row) all land here.
    private void OnModeItemsChangedForTray(
        object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        ScheduleTrayModeMenu();

    private void OnOnboardingChangedForTray(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LinuxOnboardingViewModel.IsVisible)) return;
        ScheduleTrayModeMenu();
        ScheduleTrayMicrophoneMenu();
    }

    /// <summary>A mode list reload raises one change per row; publish once, after the burst.</summary>
    private void ScheduleTrayModeMenu()
    {
        if (_shuttingDown || _trayModeMenuQueued) return;
        _trayModeMenuQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _trayModeMenuQueued = false;
            PublishTrayModeMenu();
        }, DispatcherPriority.Background);
    }

    /// <summary>Windows' RefreshModeMenu: every mode in list order, the active one checked,
    /// rows disabled while onboarding owns the active mode.</summary>
    private void PublishTrayStatus()
    {
        if (_shuttingDown || _workflow is null) return;
        try
        {
            _platformServices.Tray.PublishStatus((_trayStatus ??= new(L)).Create(_workflow.Snapshot.State,
                _viewModel.Recording?.IsFileJobRunning == true, _viewModel.Settings.ToggleShortcutDisplay, AppVersion,
                _localization.FlowDirection == Avalonia.Media.FlowDirection.RightToLeft));
        }
        catch { /* The tray mirrors state; it must never break the window. */ }
    }

    private LinuxTrayStatusSource? _trayStatus;

    private void PublishTrayModeMenu()
    {
        if (_shuttingDown) return;
        try
        {
            var modes = _viewModel.Modes;
            // A reload clears the list before it awaits the database; publishing then would
            // flash "No modes available" and drop a click on the open menu. The reload's end
            // (IsRefreshing -> false) schedules the publish instead.
            if (modes.IsRefreshing) return;
            _platformServices.Tray.PublishModeMenu(TrayModeMenu.Create(
                modes.Items.Select(mode => new TrayModeEntry(mode.Id, TrayModeName(mode))).ToList(),
                modes.Selected?.Id,
                enabled: _onboarding?.IsVisible != true));
        }
        catch { /* The tray mirrors state; it must never break the window. */ }
    }

    private bool _trayMicrophoneMenuQueued;
    private bool _trayDevicesEnumerated;

    // The picker notifies SelectedChoice whenever a row, a label or the check changed: a pick in
    // Home, Settings or onboarding, a plug or unplug, a new OS default, a settings reload.
    private void OnMicrophoneChangedForTray(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MicrophonePickerViewModel.SelectedChoice)) ScheduleTrayMicrophoneMenu();
    }

    private void OnDevicesEnumeratedForTray(object? sender, EventArgs e)
    {
        if (_trayDevicesEnumerated) return;
        _trayDevicesEnumerated = true;
        ScheduleTrayMicrophoneMenu();
    }

    private void ScheduleTrayMicrophoneMenu()
    {
        if (_shuttingDown || _trayMicrophoneMenuQueued) return;
        _trayMicrophoneMenuQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _trayMicrophoneMenuQueued = false;
            PublishTrayMicrophoneMenu();
        }, DispatcherPriority.Background);
    }

    /// <summary>The picker's rows, disabled while onboarding's own microphone step owns the choice.</summary>
    private void PublishTrayMicrophoneMenu()
    {
        if (_shuttingDown || _viewModel.Microphone is not { } microphone) return;
        // Before the first enumeration the picker has no devices, so a saved one would read
        // "(not connected)". The helper hides the submenu until the first list.
        if (!_trayDevicesEnumerated && _viewModel.Recording?.HasAudioDevices != true) return;
        try
        {
            if (LinuxTrayMicrophones.CreateMenu(microphone, enabled: _onboarding?.IsVisible != true) is { } menu)
                _platformServices.Tray.PublishMicrophoneMenu(menu);
        }
        catch { /* The tray mirrors state; it must never break the window. */ }
    }

    /// <summary>
    /// A tray row: the mode name, then the model it runs and where (option A). The tray menu is a
    /// text-only StatusNotifierItem, so the logo and badge become words here.
    /// </summary>
    private static string TrayModeName(HyperWhisper.Data.Entities.Mode mode)
    {
        try { return TranscriptionLabelText.TrayLine(mode.Name, TranscriptionLabelView.ForMode(mode)); }
        catch (Exception) { return mode.Name; }
    }

    /// <summary>
    /// Windows raises ModeChangeToastWindow on every mode change, on top of whatever the recording
    /// overlay is showing (MainWindow.xaml.cs ShowModeChangeToast). Linux only annotated the
    /// overlay, so a mode cycled with the window hidden and no recording in progress — the case
    /// the hotkey exists for — confirmed nothing at all.
    /// </summary>
    private void ShowModeChangeToast(string modeName)
    {
        // Same guard the error toast uses: a headless smoke run has no compositor to place a
        // window against, and a shutting-down dispatcher cannot service one.
        if (Program.IsSmokeTest || _shuttingDown) return;
        try
        {
            _modeToast ??= new LinuxModeChangeToastWindow();
            _modeToast.DismissImmediately();
            _modeToast.ShowMode(LF("mode.change.toast", modeName));
        }
        catch { }
    }

    private void OnTrayActionRequested(object? sender, StatusNotifierActionEventArgs e)
        => Dispatcher.UIThread.Post(async () =>
        {
            var result = await _trayActions.HandleAsync(e, _lifetime.Token);
            if (result.IsFailure && result.Error?.Code is not "tray.busy" and not "tray.unsafe_state"
                and not "tray.cancelled" and not "tray.disposed")
                _viewModel.Status.Failure(result.Error!.Code, result.Error.Message);
        });

    private (WindowState State, long Started)? _pendingTrayShow;

    /// <summary>The tray, and a second launch of the app, bring the window forward with this.</summary>
    internal void ShowFromTray()
    {
        var wasVisible = IsVisible;
        // KWin may already have minimised a still-visible window without telling Avalonia.
        // Keep Show in force until the next state notification; activation can come first (#3252).
        _pendingTrayShow = wasVisible && MinimizeToTray && WindowState != WindowState.Minimized
            ? (WindowState, Stopwatch.GetTimestamp()) : null;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        // Showing a hidden window raises Opened, which does this already.
        if (wasVisible) ReopenHistoryIfShown();
    }

    private void HideFromTray()
    {
        if (!_trayAvailable) return;
        _viewModel.Microphone?.LevelTest.Stop();
        Hide();
    }

    /// <summary>
    /// Plug and unplug follow the pickers without "Refresh devices" (spec: mic picker in Settings).
    /// The watcher raises on a pool thread and the refresh stays there, because enumerating runs
    /// pactl; the workflow view model posts the new list to the UI thread itself.
    /// </summary>
    private void StartDeviceWatch()
    {
        if (_deviceWatchStarted) return;
        _deviceWatchStarted = true;
        _platformServices.AudioDeviceWatcher.DevicesMayHaveChanged += OnAudioDevicesMayHaveChanged;
        if (_viewModel.Microphone is { } microphone) microphone.ResolvedDeviceChanged += OnMicrophoneResolvedDeviceChanged;
        _platformServices.AudioDeviceWatcher.Start();
    }

    private bool _deviceWatchStarted;

    private void OnAudioDevicesMayHaveChanged(object? sender, EventArgs e)
    {
        if (_closing || _shuttingDown) return;
        try { _viewModel.Recording?.RefreshDevices(); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>Keep-warm holds the device the next recording opens, so it moves with a fallback
    /// or a reconnect too, not only with a pick.</summary>
    private void OnMicrophoneResolvedDeviceChanged(object? sender, EventArgs e)
    {
        // #2408. No device name: the head's logs never carry one (see PrivacySafeRotatingLogger).
        if (sender is MicrophonePickerViewModel { SkippedVirtualDefault: true })
            try { Console.Error.WriteLine("HyperWhisper audio: the OS default input is a virtual device; recording from the first non-virtual input instead."); } catch { }
        if (_closing || _shuttingDown || !_viewModel.Settings.KeepMicrophoneWarm) return;
        _platformServices.MicrophoneKeepWarm.Configure(true, _viewModel.Recording?.SelectedAudioDevice?.Id);
    }

    /// <summary>The tray's Quit, and a SIGTERM/SIGINT/SIGQUIT (#1038). A second request while OnClosing
    /// is already unwinding must not start a second close.</summary>
    internal void Quit()
    {
        if (_closing) return;
        _trayAvailable = false;
        Close();
    }

    private void NavigateFromTray(string page)
    {
        ShowFromTray();
        GoTo(page);
    }

    private static readonly Uri TrayHelpUri = new("https://hyperwhisper.com/docs");
    private static readonly Uri TraySupportUri = new("https://hyperwhisper.com/support");
    private static readonly Uri TrayFeedbackUri = new("https://hyperwhisper.userjot.com");

    private void OpenTrayUri(Uri uri)
    {
        if (uri != TrayHelpUri && uri != TraySupportUri && uri != TrayFeedbackUri) return;
        if (TryOpenInBrowser(uri)) return;
        _viewModel.Status.Failure("tray.link_failed", L("linux.error.tray_link_failed"));
    }
    private void OnTrayUnavailable(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        _trayAvailable = false;
        if (!IsVisible)
        {
            Show();
            WindowState = WindowState.Normal;
        }
        ShowPlatformStatus(PlatformStatusText.Text + L("linux.platform.tray_disconnected"), true);
    });

    private void OnWindowPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        // One native minimise can raise Normal -> Minimized and then Minimized -> Minimized:
        // the second is no change, and must not end the pending Show.
        if (e.Property != WindowStateProperty || Equals(e.OldValue, e.NewValue)) return;
        var show = _pendingTrayShow;
        _pendingTrayShow = null;
        if (WindowState != WindowState.Minimized || !MinimizeToTray) return;
        // A WM can decline activation. Don't consume a later, deliberate minimise in that case.
        var restore = show is { } pending && Stopwatch.GetElapsedTime(pending.Started) < TimeSpan.FromMilliseconds(500)
            ? pending.State : (WindowState?)null;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible || WindowState != WindowState.Minimized || !MinimizeToTray) return;
            if (restore is { } state)
            {
                WindowState = state;
                Activate();
            }
            else HideFromTray();
        });
    }

    internal ApplicationLocalApiBackend CreateLocalApiBackend()
    {
        var modes = new ModeRepository(_database);
        return new ApplicationLocalApiBackend(
            modes,
            new HistoryRepository(_database, _platformServices.Paths),
            _workflow,
            new LinuxLocalApiCapabilityCatalog(
                _modelManager, _platformServices.AudioTranscriber, _platformServices.CredentialStore,
                _platformServices.DeviceIdentity, _settings),
            _platformServices.PrivateFiles,
            _platformServices.Paths,
            AppVersion,
            new LinuxLocalApiPostProcessor(_postProcessingRouter, modes),
            vocabulary: new VocabularyRepository(_database),
            // The same projection dictation runs under, so /transcribe
            // honours "Remove filler words" instead of the workflow's
            // hard-coded default (issue #530).
            outputOptions: _viewModel.CreateOutputOptions,
            // A non-WAV upload to a Parakeet mode is converted to WAV with
            // the same ffmpeg import Transcribe File uses, so the daemon can
            // read it and its reply wait scales with the length (#1572).
            audioImport: new DurableAudioImportService(_platformServices.PrivateFiles, _platformServices.Paths),
            // /recording/toggle records with the mode picked in the app (#2406).
            selectedModeId: () => _viewModel.Modes.Selected?.Id,
            stopAppRecording: token => _recordingSession.TryStopFromApiAsync(_interaction, token),
            cancelAppRecording: _interaction.TryCancelDictationAsync,
            modesChanged: () => Dispatcher.UIThread.Post(() => _ = _viewModel.ReloadModesAsync()));
    }

    private async Task ApplyLocalApiSettingsAsync(CancellationToken cancellationToken)
    {
        await _localApiSettingsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_localApiHost is not null)
            {
                await _localApiHost.DisposeAsync().ConfigureAwait(false);
                _localApiHost = null;
            }
            if (!_viewModel.Settings.LocalApiEnabled)
            {
                await Dispatcher.UIThread.InvokeAsync(UpdateLocalApiConnectionUi);
                return;
            }
            var backend = CreateLocalApiBackend();
            _localApiHost = new PortableLocalApiHost(
                _platformServices.PrivateFiles, _platformServices.Paths, backend, AppVersion,
                _viewModel.Settings.LocalApiPort);
            var state = await _localApiHost.StartAsync(cancellationToken).ConfigureAwait(false);
            if (!state.IsRunning)
                _viewModel.Settings.Status.Failure(state.Failure?.Code ?? "local_api.start_failed",
                    state.Failure?.Message ?? L("linux.error.local_api_start_failed"));
            await Dispatcher.UIThread.InvokeAsync(UpdateLocalApiConnectionUi);
        }
        finally { _localApiSettingsGate.Release(); }
    }

    private async Task ShutdownLocalApiAsync()
    {
        await _localApiSettingsGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_localApiHost is not null)
            {
                await _localApiHost.DisposeAsync().ConfigureAwait(false);
                _localApiHost = null;
            }
        }
        finally { _localApiSettingsGate.Release(); }
    }

    // =====================================================================================
    // SHORTCUT RECORDERS
    // Windows uses a ShortcutRecorderBox: a read-only field that captures the next chord
    // pressed into it. Two raw text fields could not honour the row's own description
    // ("Click and press the keys you want to use"), so the Linux boxes capture too. The
    // page template is rebuilt on navigation, so the boxes are filled from the view model
    // each time the page loads rather than bound.
    // =====================================================================================
    private static readonly (string Tag, string Modifiers, string Key, string Box)[] ShortcutRoles =
    [
        ("toggle", nameof(SettingsViewModel.ToggleShortcutModifiers), nameof(SettingsViewModel.ToggleShortcutKey), "SettingsToggleKey"),
        ("cancel", nameof(SettingsViewModel.CancelShortcutModifiers), nameof(SettingsViewModel.CancelShortcutKey), "SettingsCancelKey"),
        ("changeMode", nameof(SettingsViewModel.ChangeModeShortcutModifiers), nameof(SettingsViewModel.ChangeModeShortcutKey), "SettingsChangeModeKey"),
        ("pushToTalk", nameof(SettingsViewModel.PushToTalkShortcutModifiers), nameof(SettingsViewModel.PushToTalkShortcutKey), "SettingsPushToTalkCustomKey"),
    ];

    private void UpdateShortcutsUi()
    {
        var settings = _viewModel.Settings;
        foreach (var role in ShortcutRoles)
        {
            if (FindNamed<TextBox>(role.Box) is not { } box) continue;
            box.Text = FormatChord(
                ReadSetting(settings, role.Modifiers), ReadSetting(settings, role.Key));
            // A verdict about the last chord cannot outlive the value it was about. Windows
            // clears through the same hook a reset or a re-seed goes through.
            ClearShortcutError(box);
        }
        SelectByTag("SettingsPushToTalkMode", settings.PushToTalkMode);
        SelectByTag("SettingsPushToTalkModifier", settings.PushToTalkModifier);
    }

    private static string ReadSetting(SettingsViewModel settings, string property)
        => settings.GetType().GetProperty(property)?.GetValue(settings) as string ?? string.Empty;

    private static void WriteSetting(SettingsViewModel settings, string property, string value)
        => settings.GetType().GetProperty(property)?.SetValue(settings, value);

    /// <summary>
    /// The recorder boxes spell a chord exactly as the status bar and the Home chips do, which is
    /// the Windows spelling: "Ctrl+Alt", "Esc", "Ctrl+Shift+.". This used to be a second local
    /// copy of the formatter and the two drifted.
    /// </summary>
    private static string FormatChord(string? modifiers, string? key)
        => ShortcutDisplay.Format(modifiers, key);

    private void SelectByTag(string comboName, string? value)
    {
        if (FindNamed<ComboBox>(comboName) is not { } combo) return;
        var match = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), value, StringComparison.Ordinal));
        combo.SelectedItem = match ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private void OnShortcutBoxKeyDown(object? sender, KeyEventArgs e)
    {
        // Every key press belongs to the recorder while it has focus, including Tab and Escape.
        e.Handled = true;
        if (sender is not TextBox box) return;

        // Windows reads the LIVE modifier state and folds in the pressed key when that key is
        // itself a modifier (ShortcutRecorderBox.BuildShortcutFromKeyEvent). That is the whole
        // reason "Ctrl+Alt" -- the product default toggle chord -- can be typed at all. Reading
        // only e.KeyModifiers dropped the very press that completes a modifier-only chord, so a
        // user who reset or re-recorded could never get the default back through the UI.
        var modifiers = new List<string>();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Key is Key.LeftCtrl or Key.RightCtrl) modifiers.Add("Control");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) || e.Key is Key.LeftAlt or Key.RightAlt) modifiers.Add("Alt");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.Key is Key.LeftShift or Key.RightShift) modifiers.Add("Shift");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.Key is Key.LWin or Key.RWin) modifiers.Add("Meta");

        if (IsModifierKey(e.Key))
        {
            // Maybe the start of a longer chord: Ctrl+Shift on the way to Ctrl+Shift+F9. Like Windows,
            // a modifier-only chord counts once its last key comes up (#3297).
            _recorderHeldKeys.Add(RecorderKey(e));
            _recorderModifiers = [.. _recorderModifiers.Union(modifiers)];
            return;
        }
        ForgetRecorderKeys();
        // Neither X11GlobalShortcutService nor EvdevShortcutFilter can grab an unmapped key,
        // so it is discarded rather than stored as something that would never fire.
        if (MapShortcutKey(e.Key) is { } key) CommitShortcut(box, modifiers, key);
    }

    // The modifiers of a chord still being pressed; the same key reports a new Key on release when
    // another modifier changed its meaning (Shift+Alt is Meta), so keys are matched by position.
    private readonly HashSet<object> _recorderHeldKeys = [];
    private string[] _recorderModifiers = [];

    private static object RecorderKey(KeyEventArgs e) => e.PhysicalKey == PhysicalKey.None ? e.Key : e.PhysicalKey;

    private void ForgetRecorderKeys()
    {
        _recorderHeldKeys.Clear();
        _recorderModifiers = [];
    }

    private void CommitShortcut(TextBox box, IReadOnlyCollection<string> modifiers, string key)
    {
        var role = ShortcutRoles.First(item => item.Tag == box.Tag?.ToString());
        // One spelling per chord, whatever order the keys went down in.
        var modifierText = string.Join(", ", new[] { "Control", "Alt", "Shift", "Meta" }.Where(modifiers.Contains));

        // Fails CLOSED, and deliberately has no per-verdict arm to forget: anything that is not an
        // explicit Accept stops here, before WriteSetting, so a verdict added to the enum later
        // cannot fall through and be armed globally. Ignore is the one silent refusal -- nothing
        // held yet is not a capture -- and ErrorMessageKey returns null only for that and Accept;
        // the "shortcut recorder verdicts all carry a catalogued message" test enumerates the enum
        // and fails if any other verdict has no message.
        var verdict = LinuxShortcutRecorderRules.Evaluate(modifiers.Count, key);
        if (verdict != ShortcutRecorderVerdict.Accept)
        {
            if (LinuxShortcutRecorderRules.ErrorMessageKey(verdict) is { } errorKey)
                ShowShortcutError(box, L(errorKey));
            return;
        }

        if (LinuxShortcutRecorderRules.FindDuplicate(_viewModel.Settings, role.Tag, modifierText, key) is { } duplicate)
        {
            ShowShortcutError(box, LF("linux.shortcuts.error.duplicate", L(duplicate.LabelKey), duplicate.Chord));
            return;
        }

        ClearShortcutError(box);
        WriteSetting(_viewModel.Settings, role.Modifiers, modifierText);
        WriteSetting(_viewModel.Settings, role.Key, key);
        // Never stamp a local value over a binding: in Avalonia, as in WPF, a local assignment
        // outranks the binding and the field would stop following the view model afterwards.
        if (!box.Classes.Contains("boundText")) box.Text = FormatChord(modifierText, key);
    }

    private static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    /// <summary>
    /// Windows draws the reason and the red 2px border as ONE thing; splitting them once left a
    /// field red with nothing saying why. Both are set and cleared together here for that reason.
    /// </summary>
    private void ShowShortcutError(TextBox box, string message)
    {
        if (FindNamed<TextBlock>(box.Name + "Error") is { } line)
        {
            line.Text = message;
            line.IsVisible = true;
        }
        if (!box.Classes.Contains("error")) box.Classes.Add("error");
    }

    private void ClearShortcutError(TextBox box)
    {
        if (FindNamed<TextBlock>(box.Name + "Error") is { } line)
        {
            line.Text = string.Empty;
            line.IsVisible = false;
        }
        box.Classes.Remove("error");
    }

    // Focusing a recorder starts a fresh attempt, so the last attempt's verdict goes with it.
    // Windows clears on GotKeyboardFocus for exactly this reason.
    private void OnShortcutBoxGotFocus(object? sender, RoutedEventArgs e)
    {
        ForgetRecorderKeys();
        if (_keyboardFocus is null && TryGetPlatformHandle() is { } handle)
        {
            _keyboardFocus = new X11KeyboardFocusWatcher(handle.Handle);
            _keyboardFocus.Changed += (_, _) => Dispatcher.UIThread.Post(OnKeyboardFocusChanged);
        }
        PauseShortcutsForRecorder();
        if (sender is TextBox box) ClearShortcutError(box);
    }

    // Posted, so that moving straight to the next recorder box does not put the shortcuts on between.
    private void OnShortcutBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        ForgetRecorderKeys();
        if (sender is TextBox box) ClearShortcutError(box);
        Dispatcher.UIThread.Post(PauseShortcutsForRecorder);
    }

    // Our own shortcuts must reach a recorder box as keys, not fire (#3297), but only while it really
    // has the keyboard: Avalonia keeps the box focused while another window has it.
    private void PauseShortcutsForRecorder() => _interaction.SetPaused(
        _keyboardFocus is { HasFocus: true }
        && FocusManager?.GetFocusedElement() is TextBox box && box.Classes.Contains("shortcutBox"));

    // Not the window's Activated and Deactivated: Avalonia can miss the first of each.
    private X11KeyboardFocusWatcher? _keyboardFocus;

    private void OnKeyboardFocusChanged()
    {
        if (_shuttingDown) return;
        ForgetRecorderKeys();
        PauseShortcutsForRecorder();
    }

    // A Meta release must never reach text input while the global hook is live, so the box
    // swallows KeyUp as well, exactly as the Windows recorder does.
    private void OnShortcutBoxKeyUp(object? sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not TextBox box || !_recorderHeldKeys.Remove(RecorderKey(e)) || _recorderHeldKeys.Count > 0) return;
        var modifiers = _recorderModifiers;
        ForgetRecorderKeys();
        CommitShortcut(box, modifiers, string.Empty);
    }

    /// <summary>
    /// Avalonia key names are not the names the shortcut services grab by: those follow the web
    /// naming X11GlobalShortcutService and EvdevShortcutFilter both map. An unmapped key is
    /// rejected rather than stored, which is what the Windows validator does.
    /// </summary>
    private static string? MapShortcutKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => "Digit" + (char)('0' + (key - Key.D0)),
        >= Key.F1 and <= Key.F24 => key.ToString(),
        Key.Escape => "Escape",
        Key.Space => "Space",
        Key.Return or Key.Enter => "Enter",
        Key.Tab => "Tab",
        Key.Back => "Backspace",
        Key.Delete => "Delete",
        Key.Insert => "Insert",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Up => "ArrowUp",
        Key.Down => "ArrowDown",
        Key.Left => "ArrowLeft",
        Key.Right => "ArrowRight",
        Key.OemPeriod => "Period",
        Key.OemComma => "Comma",
        Key.OemMinus => "Minus",
        Key.OemPlus => "Equal",
        Key.OemQuestion => "Slash",
        Key.OemPipe or Key.OemBackslash => "Backslash",
        Key.OemSemicolon => "Semicolon",
        Key.OemQuotes => "Quote",
        Key.OemOpenBrackets => "LeftBracket",
        Key.OemCloseBrackets => "RightBracket",
        Key.OemTilde => "Grave",
        _ => null,
    };

    private void OnPushToTalkModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem item }) return;
        var value = item.Tag?.ToString();
        if (value is not null) _viewModel.Settings.PushToTalkMode = value;
    }

    private void OnPushToTalkModifierChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem item }) return;
        var value = item.Tag?.ToString();
        if (value is not null) _viewModel.Settings.PushToTalkModifier = value;
    }

    // The reset command runs on the view model; the recorder boxes are not bound to it, so they
    // are redrawn once it has written the defaults back.
    private void OnShortcutsReset(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(UpdateShortcutsUi);

    /// <summary>
    /// Windows makes the whole theme tile the hit target, not just the radio inside it, so a
    /// press anywhere on the Border checks the one radio it contains.
    /// </summary>
    private void OnThemeTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border tile) return;
        var radio = tile.GetLogicalDescendants().OfType<RadioButton>().FirstOrDefault();
        if (radio is not null) radio.IsChecked = true;
    }

    // The Windows restore-delay control is a minus/plus pair around its own read-out and steps
    // in whole seconds. The view model clamps to 0..60, so the buttons only have to move by one.
    private void OnClipboardRestoreDelayDecrease(object? sender, RoutedEventArgs e)
        => _viewModel.Settings.ClipboardRestoreDelaySeconds
            = Math.Floor(_viewModel.Settings.ClipboardRestoreDelaySeconds) - 1;

    private void OnClipboardRestoreDelayIncrease(object? sender, RoutedEventArgs e)
        => _viewModel.Settings.ClipboardRestoreDelaySeconds
            = Math.Floor(_viewModel.Settings.ClipboardRestoreDelaySeconds) + 1;

    /// <summary>
    /// The Linux half of Windows' UIA self-test. Windows reads AutomationElement.FocusedElement
    /// once on enable and, if that throws, shows an OK + Information box titled
    /// settings.output.autocapitalizeInsert.title carrying
    /// settings.output.autocapitalizeInsert.permissionMessage; it does NOT revert the toggle,
    /// because the failure is per-application rather than a system permission. AT-SPI is the same
    /// capability here: if the caret context cannot be read at all, the insert will pass text
    /// through unchanged in exactly the apps the message names.
    /// </summary>
    private async void OnAutocapitalizeInsertChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsChecked: true }) return;
        if (_autocapitalizeProbeRan) return;
        _autocapitalizeProbeRan = true;
        var reachable = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _platformServices.InsertionContext.GetCursorContextAsync(timeout.Token);
        }
        catch
        {
            // The diagnostic log is structured and privacy-safe, so the exception text stays out
            // of it; the notice below is the whole of what Windows does with this failure anyway.
            reachable = false;
        }
        if (reachable) return;
        await ConfirmWindow.ShowNoticeAsync(
            this,
            L("settings.output.autocapitalizeInsert.title"),
            L("settings.output.autocapitalizeInsert.permissionMessage"));
    }

    // Windows probes on every check; once per session is enough to say the same thing, and it
    // keeps a broken AT-SPI from putting a box in front of the user on every toggle.
    private bool _autocapitalizeProbeRan;

    // Windows' NumericOnly_PreviewTextInput swallows anything that is not an integer, so a letter
    // never reaches the box (StorageSettingsPage.xaml.cs:159-162). It has to run on the tunnel, the
    // PreviewTextInput of Avalonia, and so sit on the window like AttachVocabularyKeyHandlers: a
    // bubbling handler on the box runs after TextBox's own class handler has inserted the letter
    // (#2199, where "abc" reached the box and showed a raw InvalidCastException under it).
    private void AttachAutoDeleteDaysTextFilter() =>
        AddHandler(TextInputEvent, OnAutoDeleteDaysTextInput, RoutingStrategies.Tunnel);

    private void OnAutoDeleteDaysTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Source is not TextBox { Name: "SettingsAutoDeleteDays" }) return;
        if (!string.IsNullOrEmpty(e.Text) && !e.Text.All(char.IsAsciiDigit)) e.Handled = true;
    }

    // ...and DaysOld_LostFocus clamps (here to a year in the chosen unit) and writes the clamped figure back, or restores the
    // stored one when the text will not parse at all. This is the ONLY place the box writes the
    // setting: its binding is OneWay (#2199), because every write saves and runs a cleanup.
    private void OnAutoDeleteDaysLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) CommitAutoDeleteDays(box);
    }

    // SetCurrentValue, as CommitLocalApiPort writes the port box: it changes the text and leaves the
    // OneWay binding in place, so a later import or reset still reaches the box.
    private void CommitAutoDeleteDays(TextBox box)
    {
        if (int.TryParse(box.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out var value))
            _viewModel.Settings.AutoDeleteValue = value;
        box.SetCurrentValue(TextBox.TextProperty, _viewModel.Settings.AutoDeleteValue.ToString(System.Globalization.CultureInfo.CurrentCulture));
    }

    private async void OnChooseRecordingsDirectory(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Windows titles this dialog settings.storage.folderBrowser.description, "Choose a
            // folder for new recordings", and seeds it with the folder in use
            // (StorageSettingsPage.xaml.cs:95-100). This used the section heading, "Recordings
            // Folder", which names the setting rather than asking for anything, and it opened
            // wherever the picker last was instead of at the current folder.
            var current = _viewModel.Settings.RecordingsDirectory;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = _localization.GetRequired("settings.storage.folderBrowser.description"),
                AllowMultiple = false,
                SuggestedStartLocation = string.IsNullOrWhiteSpace(current) || !Directory.Exists(current)
                    ? null
                    : await StorageProvider.TryGetFolderFromPathAsync(current),
            });
            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            var validated = LinuxRecordingDirectoryValidator.ValidateAndPrepare(path);
            if (validated.IsFailure)
            {
                _viewModel.Settings.Status.Failure(validated.Error!.Code, validated.Error.Message);
                SetStorageError(validated.Error.Message);
                return;
            }
            _viewModel.Settings.RecordingsDirectory = validated.Value!;
            SetStorageError(null);
        }
        catch
        {
            _viewModel.Settings.Status.Failure("storage.folder_picker_failed", L("linux.error.file_picker_failed"));
            SetStorageError(L("linux.error.file_picker_failed"));
        }
    }

    private void OnRevealLocalApiToken(object? sender, RoutedEventArgs e)
    {
        _localApiTokenRevealed = !_localApiTokenRevealed;
        UpdateLocalApiConnectionUi();
    }

    private async void OnCopyLocalApiToken(object? sender, RoutedEventArgs e) =>
        await CopyLocalApiTextAsync(TryReadLocalApiToken(), "settings.localApi.action.tokenUnavailable");

    private async void OnCopyLocalApiPort(object? sender, RoutedEventArgs e) =>
        await CopyLocalApiTextAsync(_localApiHost?.State.Port > 0
            ? _localApiHost.State.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null, "settings.localApi.action.portUnavailable");

    /// <summary>
    /// Windows' ShowActionStatus: the message stays until the next action replaces it or the
    /// server is turned off or on (OnLocalApiEnabledChanged), and an error is orange-red where a
    /// normal report is secondary text.
    /// </summary>
    private void ShowLocalApiActionStatus(string message, bool isError)
    {
        if (FindNamed<TextBlock>("LocalApiActionStatus") is not { } line) return;
        line.Text = message;
        line.Foreground = isError
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x00))
            : this.FindResource("HwTextSecondaryBrush") as IBrush
              ?? new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
        line.IsVisible = true;
    }

    /// <summary>
    /// Issue #653: the line reports what one of the panel's own buttons did, and turning the server
    /// off hides every one of those buttons. So an enabled-state change, either way, starts the page
    /// on a clean line; the next Copy or Regenerate shows its report again.
    /// </summary>
    private void OnLocalApiEnabledChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.LocalApiEnabled)) return;
        if (FindNamed<TextBlock>("LocalApiActionStatus") is not { } line) return;
        line.Text = string.Empty;
        line.IsVisible = false;
    }

    private async void OnCopyLocalApiMcpSnippet(object? sender, RoutedEventArgs e) =>
        await CopyLocalApiTextAsync(LocalApiMcpSnippet);

    private async void OnCopyLocalApiCurlSnippet(object? sender, RoutedEventArgs e) =>
        await CopyLocalApiTextAsync(LocalApiCurlSnippet);

    private async void OnRegenerateLocalApiToken(object? sender, RoutedEventArgs e)
    {
        if (_localApiHost is null) return;
        var state = await _localApiHost.RegenerateBearerTokenAsync(_lifetime.Token);
        _localApiTokenRevealed = false;
        if (state.Failure is not null)
            _viewModel.Settings.Status.Failure(state.Failure.Code, state.Failure.Message);
        else
            // Windows confirms this in the same action line: the token is masked, so without it
            // there is nothing at all to show that the press did anything.
            ShowLocalApiActionStatus(L("settings.localApi.action.tokenRegenerated"), false);
        UpdateLocalApiConnectionUi();
    }

    private async Task CopyLocalApiTextAsync(string? value, string? unavailableKey = null)
    {
        if (string.IsNullOrEmpty(value))
        {
            // Windows explains WHY nothing was copied -- "Port is not available until the server
            // is running." -- rather than doing nothing at all, which is what Linux did.
            if (unavailableKey is not null) ShowLocalApiActionStatus(L(unavailableKey), true);
            return;
        }
        var copied = await _platformServices.TextInjection.CopyToClipboardAsync(value, _lifetime.Token);
        if (copied.IsFailure)
        {
            _viewModel.Settings.Status.Failure(copied.Error!.Code, copied.Error.Message);
            ShowLocalApiActionStatus(
                _localization.Format("settings.localApi.action.copyFailed", copied.Error.Message), true);
            return;
        }
        ShowLocalApiActionStatus(L("settings.localApi.action.copied"), false);
    }

    private string? TryReadLocalApiToken()
    {
        try { return _localApiHost?.RevealBearerToken(); }
        catch { return null; }
    }

    /// <summary>
    /// Windows shows one of three tab bodies at a time under a strip whose active label is
    /// primary over a 2px accent rule. The page template is rebuilt on every navigation, so the
    /// choice lives here rather than on the control, and is re-applied whenever the page loads.
    /// </summary>
    private string _localApiTab = "connection";

    private void OnLocalApiTab(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        _localApiTab = button.Tag?.ToString() ?? "connection";
        ApplyLocalApiTabSelection();
    }

    private void ApplyLocalApiTabSelection()
    {
        foreach (var (tab, body, label, rule) in new[]
                 {
                     ("connection", "LocalApiConnectionTab", "LocalApiTabConnectionLabel", "LocalApiTabConnectionRule"),
                     ("mcp", "LocalApiMcpTab", "LocalApiTabMcpLabel", "LocalApiTabMcpRule"),
                     ("curl", "LocalApiCurlTab", "LocalApiTabCurlLabel", "LocalApiTabCurlRule"),
                 })
        {
            var active = string.Equals(tab, _localApiTab, StringComparison.Ordinal);
            if (FindNamed<Border>(body) is { } panel) panel.IsVisible = active;
            if (FindNamed<TextBlock>(label) is { } text)
                text.Foreground = active
                    ? this.FindResource("HwTextPrimaryBrush") as IBrush
                    : this.FindResource("HwTextSecondaryBrush") as IBrush;
            if (FindNamed<Avalonia.Controls.Shapes.Rectangle>(rule) is { } line)
                line.Fill = active ? this.FindResource("HwAccentBrush") as IBrush : Brushes.Transparent;
        }
    }

    // =====================================================================================
    // LOCAL API PREFERRED PORT (#692)
    // The field binds OneWay, so nothing the user types reaches Settings.LocalApiPort until an
    // edit is FINISHED. There are four ways to finish one and all four land here:
    //   Enter and blur  -> the templated PART_TextBox, wired below
    //   the spinner     -> Spinned, in markup
    //   quitting        -> OnClosing, which also flushes the debounced save
    // Enter, the spinner and the close path are exactly what UpdateSourceTrigger=LostFocus cannot
    // reach, which is why the commit is a method and not a binding trigger.
    // =====================================================================================

    /// <summary>The preferred-port field and its templated text box, or null while the Local API
    /// page is not built — the page is a DataTemplate, so both are replaced on every navigation.</summary>
    private NumericUpDown? _localApiPortField;
    private TextBox? _localApiPortBox;

    /// <summary>
    /// The raw entry the control has NOT accepted, held from the last moment it exists until the
    /// next commit consumes it.
    ///
    /// NumericUpDown refuses an out-of-range entry silently — ConvertTextToValue throws through
    /// ValidateMinMax into a swallowing catch — so after "70000" its Value is still the last
    /// in-range prefix, 7000, and its text is rewritten to "7000" the instant focus leaves the box
    /// for the spinner buttons. Both of those are #692's own number. Whatever the user actually
    /// typed has to outlive them, or a spin commits the prefix.
    /// </summary>
    private string? _localApiPortEntry;

    /// <summary>
    /// How many times CommitLocalApiPort has run. Read only by the xvfb smoke probe, which pins
    /// ONE commit per finished edit: two handlers see the same bubbling LostFocus, and an equal
    /// second commit is invisible to a counter on Settings.LocalApiPort (ViewModelBase.Set raises
    /// nothing for a value that did not move). Without this the commit would be silently required
    /// to stay idempotent forever, and the first status message or restart added inside it would
    /// fire twice on every blur with every gate still green.
    /// </summary>
    private int _localApiPortCommits;

    /// <summary>
    /// Wires Enter and blur onto the templated text box rather than onto the NumericUpDown.
    /// It has to be the inner box: NumericUpDown's own class handlers (OnKeyDown -> CommitInput,
    /// OnLostFocus -> CommitInput(forceTextUpdate: true)) run as the event bubbles UP to the
    /// NumericUpDown, and they rewrite the text from Value before a handler on the NumericUpDown
    /// itself ever sees it. "-1" would already read "51671" and "70000" would already read "7000"
    /// — the two entries this field has to tell apart. From the inner box the RAW text is still
    /// there. Enter is taken in the tunnel phase with handledEventsToo so an out-of-range entry,
    /// which NumericUpDown marks handled, still commits.
    /// </summary>
    private void OnLocalApiPortTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (sender is not NumericUpDown port) return;
        if (_localApiPortBox is { } previous)
        {
            previous.RemoveHandler(InputElement.LostFocusEvent, OnLocalApiPortBoxLostFocus);
            previous.RemoveHandler(InputElement.KeyDownEvent, OnLocalApiPortBoxKeyDown);
        }
        _localApiPortField = port;
        _localApiPortBox = e.NameScope.Find<TextBox>("PART_TextBox");
        _localApiPortEntry = null;
        if (_localApiPortBox is not { } box) return;
        box.AddHandler(InputElement.LostFocusEvent, OnLocalApiPortBoxLostFocus,
            RoutingStrategies.Bubble, handledEventsToo: true);
        box.AddHandler(InputElement.KeyDownEvent, OnLocalApiPortBoxKeyDown,
            RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// Blur commits — but only when focus has left the WHOLE field. LostFocus is raised on the
    /// text box and bubbles, so it also fires when focus moves to the spinner buttons a few pixels
    /// away, which is a click the user made to keep editing. Committing there wrote the stored
    /// port back over a box the user had just cleared.
    ///
    /// An entry the control REFUSED is the exception, and it commits here. The very next thing to
    /// run is NumericUpDown.OnLostFocus -> CommitInput(forceTextUpdate: true), which rewrites the
    /// box from the prefix the control kept — and the click cannot even spin, because refusing UI
    /// text also disables the spinner buttons (ButtonSpinner.SetButtonUsage). Measured on a real
    /// screen at e137b474: typing 70000 and clicking the up arrow left the field reading "7000"
    /// over a server still bound to 51671, committed nowhere. This is the last moment the user's
    /// own number exists. The raw entry is kept as well, for a spin that does NOT come through
    /// those buttons: ButtonSpinner also raises OnSpin straight from the mouse wheel, ungated by
    /// ValidSpinDirection. Measured on this window, the wheel never gets that far today, because
    /// ComboWheelGuard suppresses it over a NumericUpDown — so the disabled button is the live
    /// route and the held entry is what keeps the other one shut.
    /// </summary>
    private void OnLocalApiPortBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_localApiPortField is { IsKeyboardFocusWithin: true })
        {
            CaptureLocalApiPortEntry();
            if (_localApiPortEntry is { } pending) CommitLocalApiPort(ParseLocalApiPort(pending));
            return;
        }
        CommitLocalApiPort(ParseLocalApiPort((sender as TextBox)?.Text));
    }

    private void OnLocalApiPortBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Return or Key.Enter)
            CommitLocalApiPort(ParseLocalApiPort((sender as TextBox)?.Text));
    }

    /// <summary>
    /// The other way out of the field: focus can leave from the SPINNER buttons rather than from
    /// the text box — click the up arrow, then click away — and then the text box's own LostFocus
    /// never fires and the edit would commit nowhere. Measured: without this, clearing the box,
    /// clicking the spinner and clicking away left the field blank over a live port.
    ///
    /// A blur that came FROM the text box is not this case and is skipped: the same bubbling
    /// event has already reached the handler above, which committed it, and running again here
    /// committed every ordinary blur twice. Idempotence made that invisible rather than harmless.
    /// </summary>
    private void OnLocalApiPortLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not NumericUpDown port || port.IsKeyboardFocusWithin) return;
        if (ReferenceEquals(e.Source, _localApiPortBox)) return;
        CommitLocalApiPort(_localApiPortEntry is { } pending ? ParseLocalApiPort(pending) : port.Value);
    }

    /// <summary>
    /// A spinner click is a finished edit of its own: it moves Value without ever touching the
    /// text, so the text path above never sees it — and it is the path #692 survived through.
    /// NumericUpDown swallows an out-of-range entry, so after "70000" its Value is still 7000 and
    /// committing Value here bound the prefix the issue reported. Whatever the user typed wins
    /// whenever it is still pending.
    ///
    /// Reading the box at this point is not enough on its own. When the spin came after a focus
    /// move, NumericUpDown.OnLostFocus has already rewritten the box from Value; when it came
    /// without one — the wheel, or any caller that raises the spin directly, neither of which the
    /// disabled buttons gate — the box still holds the raw entry and nothing captured it. So both
    /// are tried, in that order.
    /// </summary>
    private void OnLocalApiPortSpinned(object? sender, SpinEventArgs e)
    {
        if (sender is not NumericUpDown port) return;
        if (_localApiPortEntry is null) CaptureLocalApiPortEntry();
        CommitLocalApiPort(_localApiPortEntry is { } pending ? ParseLocalApiPort(pending) : port.Value);
    }

    /// <summary>
    /// Holds the box's text when the control has not accepted it — when it differs from the text
    /// the control's own Value would produce — and drops anything held when it has. Set-or-clear,
    /// so an entry taken on the way to the spinner cannot outlive the edit it belongs to.
    /// </summary>
    private void CaptureLocalApiPortEntry()
    {
        if (_localApiPortField is not { } port || _localApiPortBox is not { } box) return;
        var typed = box.Text ?? string.Empty;
        _localApiPortEntry = string.Equals(typed, LocalApiPortValueText(port), StringComparison.Ordinal)
            ? null
            : typed;
    }

    /// <summary>What the control itself would put in the box for the value it currently holds.</summary>
    private static string LocalApiPortValueText(NumericUpDown port)
        => port.Value is { } value ? value.ToString(port.FormatString, port.NumberFormat) : string.Empty;

    /// <summary>
    /// Reads an entry the way the CONTROL reads it, through the field's own NumberFormat. A
    /// narrower parse refuses text the field accepted before #692 — "8.080" is 8080 on a German
    /// locale — and the entry would then be silently reverted to the stored port.
    /// </summary>
    private decimal? ParseLocalApiPort(string? text)
        => LocalApiPortEntry.Parse(text, _localApiPortField?.NumberFormat);

    /// <summary>
    /// The single commit path for the preferred port. Which entries are clamped, which are
    /// refused, and why 0 is neither, are all in LocalApiPortEntry.Committed.
    ///
    /// Both the value and the text are written back with SetCurrentValue, which changes the
    /// property without tearing down the OneWay binding, and unconditionally: SettingsViewModel's
    /// setter raises no PropertyChanged when the clamp lands on the port already stored, so
    /// nothing would come back down the binding to correct the box. Two writes and no more — the
    /// control copies NumericUpDown.Text into the templated box synchronously, so a third write
    /// straight onto PART_TextBox never had anything to do.
    /// </summary>
    private void CommitLocalApiPort(decimal? entered)
    {
        if (_localApiPortField is not { } port) return;
        _localApiPortEntry = null;
        _localApiPortCommits++;
        var settings = _viewModel.Settings;
        if (LocalApiPortEntry.Committed(entered) is { } accepted) settings.LocalApiPort = accepted;
        var committed = settings.LocalApiPort;
        port.SetCurrentValue(NumericUpDown.ValueProperty, (decimal)committed);
        port.SetCurrentValue(NumericUpDown.TextProperty, committed.ToString(port.FormatString, port.NumberFormat));
    }

    /// <summary>
    /// The close path's share of the commit. A port or a number of auto-delete days typed and left
    /// focused has not reached the view model yet, and the 500ms settings auto-save it then arms would never tick, so the
    /// window has to both commit it and flush the save before it goes. Called from OnClosing for
    /// the X button and for tray Quit, which closes the window the same way.
    /// </summary>
    private void CommitPendingSettingsEdits()
    {
        if (_localApiPortField is { IsKeyboardFocusWithin: true })
            CommitLocalApiPort(ParseLocalApiPort(_localApiPortBox?.Text));
        if (FocusManager?.GetFocusedElement() is TextBox { Name: "SettingsAutoDeleteDays" } days) CommitAutoDeleteDays(days);
        if (_settingsAutoSave is not { IsEnabled: true }) return;
        _settingsAutoSave.Stop();
        if (_viewModel.Settings.SaveCommand.CanExecute(null)) _viewModel.Settings.SaveCommand.Execute(null);
    }

    private void OnOpenLocalApiDocs(object? sender, RoutedEventArgs e)
        => OpenSafeUri(LocalApiDocsUri);

    private void OnOpenLocalApiMcpGuide(object? sender, RoutedEventArgs e)
        => OpenSafeUri(LocalApiMcpGuideUri);

    /// <summary>Opens the folder holding the discovery file, as the Windows Show button does.</summary>
    private void OnShowLocalApiPortFile(object? sender, RoutedEventArgs e)
    {
        var file = _localApiHost?.DiscoveryPath
            ?? Path.Combine(_platformServices.Paths.DataDirectory, "local-api.json");
        var folder = Path.GetDirectoryName(file);
        if (folder is null || !Directory.Exists(folder)) return;
        try
        {
            var start = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(folder);
            _ = Process.Start(start);
        }
        catch { /* No file manager is installed; the path itself is already on screen. */ }
    }

    private void UpdateLocalApiConnectionUi()
    {
        var state = _localApiHost?.State ?? LocalApiHostState.Stopped;
        SetNamedText("SettingsLocalApiEnabledLabel", _localization.GetRequired(
            _viewModel.Settings.LocalApiEnabled
                ? "settings.localApi.toggle.enabled"
                : "settings.localApi.toggle.disabled"));
        SetNamedText("SettingsLocalApiStatus", state.IsRunning
            ? $"127.0.0.1:{state.Port}"
            : state.Failure?.Message ?? _localization.GetRequired("settings.localApi.status.idle"));
        // The reveal button says what the next press will do, not what the last one did.
        if (FindNamed<Button>("SettingsLocalApiReveal") is { } reveal)
            reveal.Content = _localization.GetRequired(
                _localApiTokenRevealed ? "settings.localApi.hide" : "settings.localApi.reveal");
        ApplyLocalApiTabSelection();
        SetNamedText("SettingsLocalApiBoundPort", state.Port > 0
            ? state.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—");
        SetNamedText("SettingsLocalApiDiscoveryPath", _localApiHost?.DiscoveryPath ??
            Path.Combine(_platformServices.Paths.DataDirectory, "local-api.json"));
        var token = TryReadLocalApiToken();
        SetNamedText("SettingsLocalApiToken", token is null ? "—" : _localApiTokenRevealed
            ? token : new string('•', Math.Max(0, token.Length - 4)) + token[^Math.Min(4, token.Length)..]);
        // #643: a revealed token wraps onto as many lines as it needs, so all of it can be read.
        // The masked value keeps the row's one trimmed line.
        if (FindNamed<TextBlock>("SettingsLocalApiToken") is { } tokenText)
        {
            tokenText.TextWrapping = _localApiTokenRevealed ? TextWrapping.Wrap : TextWrapping.NoWrap;
            tokenText.TextTrimming = _localApiTokenRevealed ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        }
        SetNamedText("SettingsLocalApiMcpSnippet", LocalApiMcpSnippet);
        SetNamedText("SettingsLocalApiCurlSnippet", LocalApiCurlSnippet);
    }

    private void SetNamedText(string name, string text)
    {
        var descendant = this.GetLogicalDescendants().OfType<Control>()
            .FirstOrDefault(candidate => candidate.Name == name);
        if (descendant is TextBlock block) block.Text = text;
        else if (descendant is TextBox box) box.Text = text;
    }

    private const string LocalApiMcpSnippet = "{\n  \"mcpServers\": {\n    \"hyperwhisper\": {\n      \"command\": \"npx\",\n      \"args\": [\"-y\", \"@hyperwhisper/mcp\"]\n    }\n  }\n}";
    private const string LocalApiCurlSnippet = "DISCOVERY=\"${XDG_DATA_HOME:-$HOME/.local/share}/hyperwhisper/local-api.json\"\nPORT=\"$(jq -r .port \"$DISCOVERY\")\"\nTOKEN=\"$(jq -r .token \"$DISCOVERY\")\"\ncurl \"http://127.0.0.1:$PORT/health\"\ncurl -H \"Authorization: Bearer $TOKEN\" \"http://127.0.0.1:$PORT/models\"";

    // Backup, the cloud account, provider credentials and About are their own pages here, but
    // the Windows app reaches all four through Settings. The sidebar shows one Settings row and
    // a second column lists the family, so both apps navigate the same way.
    private static readonly string[] SettingsFamily =
        ["settings", "sound", "account", "storage", "output", "localapi", "shortcuts", "backup",
         "appearance", "about", "credentials"];
    private bool _navigationSyncing;
    private string _currentPageId = "home";

    /// <summary>
    /// Windows filters history by one period list, not by two date pickers. The dates still drive
    /// the query; this only turns the chosen period into a start and an end date.
    /// </summary>
    /// <remarks>
    /// The page template is rebuilt on every History visit, and its SelectedIndex="0" lands here
    /// as "All" each time. SelectPeriod skips the query when the rows shown were loaded for that
    /// same filter and nothing has written a transcript since: a full-table load on the UI thread
    /// per click (#2099).
    /// </remarks>
    private void OnHistoryPeriodChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string period } }) return;
        var today = DateTimeOffset.Now.Date;
        DateTimeOffset? start = period switch
        {
            "Today" => new DateTimeOffset(today),
            "ThisWeek" => new DateTimeOffset(today.AddDays(-(int)today.DayOfWeek)),
            "ThisMonth" => new DateTimeOffset(new DateTime(today.Year, today.Month, 1)),
            _ => null
        };
        if (_viewModel.History.SelectPeriod(start)) RunHistorySearch();
    }

    /// <summary>
    /// The search box only wrote <c>SearchText</c>, which nothing reads until a query runs, so
    /// typing filtered nothing. Every keystroke would be one database query, so the query is
    /// delayed until the user stops typing; each new keystroke cancels the previous timer.
    /// </summary>
    /// <remarks>
    /// The box also raises TextChanged when the History template is torn down and rebuilt, so
    /// every visit ran this query too, after the period combo's. It skips the query the same way
    /// when the rows shown already answer it (#2099).
    /// </remarks>
    private void OnHistorySearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _historySearchDebounce?.Cancel();
        _historySearchDebounce?.Dispose();
        var cts = new CancellationTokenSource();
        _historySearchDebounce = cts;
        _ = Task.Delay(HistorySearchDebounce, cts.Token).ContinueWith(
            _ => Dispatcher.UIThread.Post(() =>
            {
                if (!_viewModel.History.TryReuseLoadedRows()) RunHistorySearch();
            }),
            cts.Token,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
    }

    private void RunHistorySearch()
    {
        if (_viewModel.History.SearchCommand.CanExecute(null)) _viewModel.History.SearchCommand.Execute(null);
    }

    // Keep the library and its realized rows attached after the first visit. The other
    // pages still release their templates when navigation replaces their content.
    private void ShowCurrentPage()
    {
        var page = _viewModel.CurrentPage;
        var library = page is ModelLibraryViewModel;
        PageContent.Content = library ? null : page;
        PageContent.IsVisible = !library;
        if (library) ModelLibraryContent.Content ??= page;
        ModelLibraryContent.IsVisible = library;
    }

    private void OnNavigationChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Navigation.SelectedItem is ListBoxItem { Tag: string pageId }) GoTo(pageId);
    }

    /// <summary>
    /// A click on the page that is already open changes no selection, so <see cref="GoTo"/> never runs.
    /// This runs before the list selects, so a click that does open History is left to the page.
    /// </summary>
    private void OnNavigationPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { Tag: "history" })
            ReopenHistoryIfShown();
    }

    private void ReopenHistoryIfShown()
    {
        if (ReferenceEquals(_viewModel.CurrentPage, _viewModel.History)) _ = _viewModel.History.ReopenAsync();
    }

    private void OnSettingsNavigationChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SettingsNav.SelectedItem is ListBoxItem { Tag: string pageId }) GoTo(pageId);
    }

    /// <summary>
    /// Single entry point for navigation. Selecting a list item raises the same event the user
    /// click raises, so every path guards against re-entering itself.
    /// </summary>
    private void GoTo(string pageId)
    {
        if (_navigationSyncing) return;
        _navigationSyncing = true;
        try
        {
            _viewModel.Navigate(pageId);
            // Leaving Vocabulary ends an unsaved edit the way Cancel does. The edit used to
            // survive the round trip with the row still hidden and still Selected while the pill
            // showed "Add word" again, so the next add silently overwrote that row (#2323).
            if (_currentPageId == "vocabulary" && pageId != "vocabulary" && _vocabularyEditingItem is not null)
                OnVocabularyCancelEdit(this, new RoutedEventArgs());
            // Back on Home: a mode, a word or a shortcut may have been made meanwhile (#638).
            if (pageId == "home" && _currentPageId != "home")
                _ = _viewModel.Home.RefreshGettingStartedAsync(_lifetime.Token);
            _currentPageId = pageId;
            OnPageShown(pageId);
            UpdatePlatformNotice();
            var inSettings = Array.IndexOf(SettingsFamily, pageId) >= 0;
            Select(Navigation, inSettings ? "settings" : pageId);
            // The sidebar list raises its first selection while the rest of the tree is still
            // being built, so every control below it in the markup can still be null here.
            if (SettingsNavPane is not null) SettingsNavPane.IsVisible = inSettings;
            if (inSettings && SettingsNav is not null) Select(SettingsNav, pageId);
            if (PageSubtitle is not null) PageSubtitle.Text = PageSubtitleKey(pageId) is { } subtitleKey
                ? _localization[subtitleKey]
                : string.Empty;
            // The header band and the body share one centred column, so the title always sits
            // over the content it belongs to.
            if (PageHeaderContent is not null) PageHeaderContent.MaxWidth = 720;
            // Create Mode belongs on the header band beside the title, as on Windows.
            if (ModeNewButton is not null) ModeNewButton.IsVisible = pageId == "modes";
            if (pageId == "models") Dispatcher.UIThread.Post(UpdateModelLibrarySubtitle);
            if (pageId is "models" or "credentials") _ = _viewModel.Models?.CheckKeysAsync(_lifetime.Token);
            if (pageId == "sound") Dispatcher.UIThread.Post(UpdateSoundUi);
            if (pageId == "settings") Dispatcher.UIThread.Post(UpdateGeneralVersionText);
            // Windows draws no page heading on Home, on History or on any settings section: each
            // of those carries its own title, and History runs edge to edge.
            var ownsItsHeader = pageId is "home" or "history" || inSettings;
            if (PageHeader is not null) PageHeader.IsVisible = !ownsItsHeader;
            // Windows uses PagePadding = 24,24 on every page, and it applies that padding INSIDE
            // the scroll area: its 17px scroll bar sits hard against the window edge and the 24px
            // gap is between the bar and the card. The padding therefore belongs to
            // ScrollViewer.page, not to a margin out here. A margin would push the whole scroll
            // area, and its bar, 24px off the window edge and shorten it top and bottom.
            if (PageContent is not null) PageContent.Margin = new Thickness(0);
            if (pageId == "localapi") Dispatcher.UIThread.Post(UpdateLocalApiConnectionUi);
            if (pageId == "shortcuts") Dispatcher.UIThread.Post(UpdateShortcutsUi);
            // Each visit rebuilds the page from its DataTemplate, and the old page's localized
            // bindings stay behind as dead entries in the app-wide bridge's weak-event table until
            // the bridge raises PropertyChanged. Raise it once the old page has been detached, so
            // Avalonia purges them instead of keeping them for the life of the process (#2100).
            Dispatcher.UIThread.Post(_localization.CompactSubscriptions, DispatcherPriority.Background);
        }
        finally { _navigationSyncing = false; }
    }

    /// <summary>
    /// The base-catalog key for a page's subtitle, or null for a page Windows gives no subtitle.
    /// Windows draws one on exactly two pages — Modes (ModesPage.xaml:27) and Vocabulary
    /// (VocabularyPage.xaml:59). Model Library
    /// replaces the line with its live summary, and every other page carries its own heading with
    /// no subtitle at all. This used to read linux.page.subtitle.{pageId} for every page, which
    /// invented subtitles Windows does not have and kept three Linux-only copies of strings the
    /// base catalog already owns and translates.
    /// </summary>
    private static string? PageSubtitleKey(string pageId) => pageId switch
    {
        "modes" => "modes.header.subtitle",
        "vocabulary" => "vocabulary.description",
        _ => null,
    };

    /// <summary>
    /// The platform integration message used to sit in the sidebar, where a long warning
    /// pushed the rest of the column off screen. It now shows as a notice over the page, and
    /// only when something is actually wrong.
    /// </summary>
    private bool _platformStatusIsWarning;

    /// <summary>
    /// Set by the pixel-parity capture harness only. Under Xvfb there is no readable device in
    /// /dev/input, so the evdev probe always fails and the shortcut-conflict banner covers the top
    /// of Home and Shortcuts, pushing their content down by up to 172px against the
    /// Windows reference. Windows carries the same banner from the same view model; it simply is
    /// not triggered on that box. This flag silences the two warning surfaces for a screenshot run
    /// so the pages underneath can be compared. It changes nothing else, and it is off unless
    /// HYPERWHISPER_UI_CAPTURE is set to 1.
    /// </summary>
    private static readonly bool SuppressPlatformWarningsForCapture = string.Equals(
        Environment.GetEnvironmentVariable("HYPERWHISPER_UI_CAPTURE"), "1", StringComparison.Ordinal);

    private void ShowPlatformStatus(string text, bool isWarning)
    {
        PlatformStatusText.Text = text;
        _platformStatusIsWarning = isWarning && !SuppressPlatformWarningsForCapture;
        UpdatePlatformNotice();
    }

    /// <summary>
    /// The one place that raises the shortcut-conflict banner, so the capture flag has a single
    /// gate rather than three call sites that can drift apart.
    /// </summary>
    private void ReportShortcutConflict(string message)
    {
        if (SuppressPlatformWarningsForCapture) return;
        _viewModel.Home.ReportShortcutConflict(message);
    }

    /// <summary>
    /// Windows shows no banner over its pages. The Linux integration warning is real, so it stays,
    /// but it shows on Home only. Every other page then lays out at the same height Windows does.
    /// </summary>
    private void UpdatePlatformNotice()
    {
        if (PlatformNotice is null) return;
        PlatformNotice.IsVisible = _platformStatusIsWarning && _currentPageId == "home";
    }

    private void OnGoToShortcuts(object? sender, RoutedEventArgs e) => GoTo("shortcuts");

    /// <summary>Reveal or re-mask the stored Account Key, the way the Windows RedEye button does.</summary>
    private void OnToggleAccountKeyReveal(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Account is not { } account) return;
        account.IsAccountKeyRevealed = !account.IsAccountKeyRevealed;
        if (FindNamed<Button>("AccountKeyRevealButton") is { } button)
            ToolTip.SetTip(button, L(account.IsAccountKeyRevealed
                ? "settings.cloud.key.hide" : "settings.cloud.key.reveal"));
    }

    /// <summary>
    /// Windows swaps the copy glyph to a checkmark for 1500 ms and back. It is the only sign the
    /// key reached the clipboard: the field is masked, so nothing else on the row changes.
    /// A failed copy does NOT show the checkmark, exactly as on Windows.
    /// </summary>
    private async void OnCopyAccountKey(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Account?.StoredAccountKey is not { Length: > 0 } key) return;
        var copied = await _platformServices.TextInjection.CopyToClipboardAsync(key, _lifetime.Token);
        if (copied.IsFailure)
        {
            _viewModel.Account.Status.Failure(copied.Error!.Code, copied.Error.Message);
            // The Cloud page binds no Account.Status, so toast per click, as OpenCloudAccountUri does (#1260).
            QueueErrorToast(() => (copied.Error.Code, copied.Error.Message));
            return;
        }
        ShowCopiedGlyph("AccountKeyCopyGlyph");
    }

    /// <summary>
    /// Swap an icon button's glyph to a checkmark, then put the original back after 1500 ms.
    /// The token guards against a second click landing while the first restore is pending: the
    /// Windows version is a bare await Task.Delay and does stack, which is a bug worth not
    /// copying -- a rapid double click there restores the copy glyph while the second tick is
    /// still counting.
    /// </summary>
    private readonly Dictionary<string, int> _copiedGlyphTokens = new(StringComparer.Ordinal);

    private void ShowCopiedGlyph(string glyphName)
    {
        if (FindNamed<Avalonia.Controls.Shapes.Path>(glyphName) is not { } glyph) return;
        if (Application.Current?.FindResource("HwIconCheck") is not Geometry check) return;
        var original = glyph.Data;
        var token = _copiedGlyphTokens.TryGetValue(glyphName, out var current) ? current + 1 : 1;
        _copiedGlyphTokens[glyphName] = token;
        glyph.Data = check;
        DispatcherTimer.RunOnce(() =>
        {
            if (_copiedGlyphTokens.TryGetValue(glyphName, out var latest) && latest != token) return;
            if (FindNamed<Avalonia.Controls.Shapes.Path>(glyphName) is { } restore) restore.Data = original;
        }, TimeSpan.FromMilliseconds(1500));
    }
    private void OnGoToModes(object? sender, RoutedEventArgs e) => GoTo("modes");
    private void OnGoToVocabulary(object? sender, RoutedEventArgs e) => GoTo("vocabulary");
    private void OnGoToSound(object? sender, RoutedEventArgs e) => GoTo("sound");

    /// <summary>The sidebar Cloud call to action opens the Cloud account section, as on Windows.</summary>
    private void OnGoToCloud(object? sender, RoutedEventArgs e) => GoTo("account");

    private void OnDismissLowMicVolume(object? sender, RoutedEventArgs e) => _viewModel.Home.DismissLowMicVolume();

    /// <summary>
    /// The assumed typing speed, behind the gear on the "Saved this week" cell. Windows offers
    /// the same six values from a context menu on the same 14px button.
    /// </summary>
    private void OnTypingSpeedMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = new ContextMenu();
        // Windows makes every entry IsCheckable and ticks the active one (HomePage.xaml.cs
        // TypingSpeedGear_Click), so the menu says which speed the saved figure is using. These
        // were plain MenuItems, so nothing marked the current value. Checkable is the same helper
        // the model filter menus use. Picking the checked one keeps it: the WPM is a choice, not
        // a toggle, and Windows leaves the value alone when you reselect it.
        foreach (var choice in _viewModel.Home.TypingSpeedChoices)
        {
            var speed = choice;
            menu.Items.Add(Checkable(
                $"{speed} WPM",
                speed == _viewModel.Home.TypingSpeedWordsPerMinute,
                _ => _viewModel.Home.TypingSpeedWordsPerMinute = speed));
        }
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.Open(button);
    }

    // The title row's handlers (minimise, maximise/restore, close, move, resize) live in
    // MainWindow.Chrome.cs (#3236).

    private static void Select(ListBox list, string tag)
    {
        foreach (var item in list.Items.OfType<ListBoxItem>())
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            { list.SelectedItem = item; return; }
    }

    /// <summary>
    /// Windows keeps the status bar's left column to a single TextBlock and folds everything
    /// into one string: "Ready - Press Ctrl+Alt to record". The message, the error code and the
    /// shortcut hint are composed here rather than laid out as three separate blocks.
    /// </summary>
    private void UpdateShortcutHint()
    {
        PublishTrayStatus();
        if (StatusText is null) return;
        var shortcut = _viewModel.Settings.ToggleShortcutDisplay;
        var hintFormat = _localization["linux.status.record_hint"];
        StatusText.Text = StatusBarLine(_viewModel.Status, shortcut, hintFormat, _recordingSession, _viewModel.Recording);
        // Windows prints the same composed line a second time, under "No recordings yet" in the
        // History empty state. Nothing was assigning it, so the Linux empty state showed the
        // title alone where Windows shows two lines. That line keeps its hint in every state: the
        // #2599 rule is for the status bar only, and the History empty state is out of its scope.
        var status = _viewModel.Status;
        _viewModel.History.HotkeyInstruction = ComposeStatusLine(
            status.Message, status.HasError, status.ErrorCode, shortcut, hintFormat, withHint: true);
    }

    /// <summary>The status bar's line for the shell status and what is in flight (#2599): no record hint
    /// while anything is in flight (a recording, a stop still finishing, a transcription, an
    /// import, or a shell Busy line such as "Importing universal backup…"), where the shortcut would stop
    /// rather than record or the app is busy, and none on an error line, as Windows' status.failed has none.
    /// Every other line, the resting "Ready" among them, keeps it.</summary>
    internal static string StatusBarLine(UiStatus status, string? shortcut, string hintFormat,
        LinuxInteractionRecordingSession? session, TranscriptionWorkflowViewModel? recording)
    {
        var line = ComposeStatusLine(status.Message, status.HasError, status.ErrorCode, shortcut, hintFormat,
            withHint: !status.HasError && !status.IsBusy && !IsRecordingInFlight(session, recording));
        if (recording is not { CanStop: true }) return line;
        if (!status.HasError) return LinuxInteractionRecordingSession.RecordingStatus;
        // API capture has no in-app overlay to indicate that the microphone is live.
        return session is { HasPreparedAudio: true } ? line : $"{LinuxInteractionRecordingSession.RecordingStatus} - {line}";
    }

    private IDisposable? _statusBarWatch;

    /// <summary>Calls <paramref name="changed"/> whenever an input of <see cref="StatusBarLine"/> changes, on
    /// whatever thread changed it: any shell status property (message, error, Busy), the Home recorder's
    /// CanStop, CanCancel or IsFileJobRunning, and the session's ActivityChanged. The last is what brings the hint back
    /// after a stop that wrote its own line while still finishing, such as "Transcription saved, but text
    /// injection failed": nothing else changes after it (#2599).</summary>
    internal static IDisposable WatchStatusBarInputs(UiStatus status, TranscriptionWorkflowViewModel? recording,
        LinuxInteractionRecordingSession session, Action changed)
    {
        PropertyChangedEventHandler onStatus = (_, _) => changed();
        PropertyChangedEventHandler onRecording = (_, e) =>
        {
            if (e.PropertyName is nameof(TranscriptionWorkflowViewModel.CanStop)
                or nameof(TranscriptionWorkflowViewModel.CanCancel)
                or nameof(TranscriptionWorkflowViewModel.IsFileJobRunning))
                changed();
        };
        EventHandler onActivity = (_, _) => changed();
        status.PropertyChanged += onStatus;
        if (recording is not null) recording.PropertyChanged += onRecording;
        session.ActivityChanged += onActivity;
        return new StatusBarWatch(() =>
        {
            status.PropertyChanged -= onStatus;
            if (recording is not null) recording.PropertyChanged -= onRecording;
            session.ActivityChanged -= onActivity;
        });
    }

    private sealed class StatusBarWatch(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;
        public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
    }

    /// <summary>The message (or, for an error with no message, its code), then the record hint when
    /// <paramref name="withHint"/> and a shortcut is set, joined with " - ".</summary>
    internal static string ComposeStatusLine(string? message, bool hasError, string? errorCode,
        string? shortcut, string hintFormat, bool withHint)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(message)) parts.Add(message);
        // The raw error code used to be appended next to the message, so the status bar read
        // "No audio input device is available. - workflow.start_failed - Press Ctrl+Alt to record".
        // The code is an internal identifier and reads as a crash. Windows shows only the message.
        // It is still shown when there is no message, so an error is never silent, and it is always
        // in the diagnostic log.
        else if (hasError && !string.IsNullOrWhiteSpace(errorCode))
            parts.Add(errorCode!);
        if (withHint && !string.IsNullOrEmpty(shortcut))
            parts.Add(string.Format(hintFormat, shortcut));
        return string.Join(" - ", parts);
    }

    /// <summary>A recording is running or still finishing (the #1190 predicate), or the Home recorder is
    /// stopping, transcribing or importing (#2599).</summary>
    internal static bool IsRecordingInFlight(LinuxInteractionRecordingSession? session, TranscriptionWorkflowViewModel? recording) =>
        session is { IsRecordingOrFinishing: true }
        || recording is { CanCancel: true } or { IsFileJobRunning: true };

    // Raised for a repeat of the same failure too, so every shell failure toasts each time (#1272).
    // The pair is taken now: a page change clears the status before the queued toast is shown.
    private void OnShellFailure(object? sender, EventArgs e)
    {
        var failure = (_viewModel.Status.ErrorCode, _viewModel.Status.Message);
        QueueErrorToast(() => failure);
    }

    /// <summary>
    /// The transcription workflow carries its own error pair rather than writing to the shell
    /// status, and it is the source of the failures Windows toasts most often: no microphone, no
    /// mode, a model that is not downloaded, a provider that rejected the key.
    /// </summary>
    private void OnRecordingStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_viewModel.Recording is not { } recording) return;
        if (e.PropertyName is nameof(recording.ErrorCode) or nameof(recording.Message)
            && recording.HasError)
            // Read when it settled: what the user cancelled, or a tap that was dropped, needs no warning.
            QueueErrorToast(() => (recording.ErrorCode == "workflow.cancelled" ? null : recording.ErrorCode, recording.Message),
                () => recording.ErrorTitle);
        if (e.PropertyName is nameof(recording.IsImporting) or nameof(recording.ImportProgress)
            or nameof(recording.IsImportWaiting) or nameof(recording.IsImportTranscribing))
            UpdateFileTranscriptionProgressWindow();
        if (e.PropertyName is nameof(recording.CanStop)) Dispatcher.UIThread.Post(UpdateHomeRecordingActive);
        if (e.PropertyName is nameof(recording.State)) Dispatcher.UIThread.Post(UpdateHomeRecordingState);
    }

    private LinuxFileTranscriptionProgressWindow? _fileProgress;

    /// <summary>
    /// Windows shows FileTranscriptionProgressWindow for the whole life of an import, modeless and
    /// always on top, so progress and Cancel stay reachable from any application. Linux drew them
    /// inline on Home, where a user who navigated away or hid the window could neither see the
    /// progress nor stop the job.
    /// </summary>
    private void UpdateFileTranscriptionProgressWindow()
    {
        if (Program.IsSmokeTest || _shuttingDown) return;
        if (_viewModel.Recording is not { } recording) return;
        try
        {
            if (!recording.IsImporting)
            {
                _fileProgress?.HideProgress();
                return;
            }
            if (_fileProgress is null)
            {
                _fileProgress = new LinuxFileTranscriptionProgressWindow();
                _fileProgress.CancelRequested += OnFileProgressCancelRequested;
            }
            if (!_fileProgress.IsVisible)
                _fileProgress.ShowForFile(recording.ImportFileName);
            if (recording.IsImportTranscribing)
            {
                _fileProgress.ShowTranscribing(recording.ImportFileName);
                return;
            }
            _fileProgress.SetProgress(recording.ImportProgress);
            if (recording.IsImportWaiting) _fileProgress.ShowWaiting(recording.Message);
        }
        catch { }
    }

    /// <summary>A second file, from the tray, Home or History. The question also shows when the window is hidden.</summary>
    private Task<bool> ConfirmReplaceFileJobAsync()
    {
        if (_closing || Program.IsSmokeTest) return Task.FromResult(false);
        if (!IsVisible || WindowState == WindowState.Minimized) ShowFromTray();
        return ConfirmWindow.ShowReplaceFileJobAsync(this, _localization);
    }

    private void OnFileProgressCancelRequested(object? sender, EventArgs e)
    {
        if (_viewModel.Recording is not { } recording) return;
        if (!recording.CancelFileCommand.CanExecute(null)) return;
        recording.CancelFileCommand.Execute(null);
        _viewModel.ShowCancellationStatus(fileTranscription: true);
    }

    private void OnHistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox list || list.DataContext is not HistoryViewModel history) return;
        // The list is grouped, so it also holds day headers. They cannot be clicked, but a Cast
        // would still throw the moment one arrived, and OfType costs nothing.
        history.UpdateSelection(list.SelectedItems?.OfType<Transcript>() ?? []);
    }

    /// <summary>
    /// The page can show another row than the one that was clicked, such as the new row of Retry With, and a
    /// reload drops the mark of the list. The row that is shown is the one that is marked.
    /// </summary>
    private void OnHistoryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HistoryViewModel.Selected)) Dispatcher.UIThread.Post(MarkShownHistoryRow);
    }

    // The page is made anew each time it opens, after its row was chosen.
    private void OnHistoryListLoaded(object? sender, RoutedEventArgs e) => MarkShownHistoryRow();

    private void MarkShownHistoryRow()
    {
        if (_viewModel.History.Selected is { } row && FindNamed<ListBox>("HistoryList") is { } list
            && (list.SelectedItem as Transcript)?.Id != row.Id)
            list.SelectedItem = row;
    }

    /// <summary>
    /// Marks a day header's container so the style can take it out of hover and selection.
    /// Avalonia has no grouped ItemsSource, so the headers travel in the same flat list as the
    /// rows and the container is what tells them apart.
    /// </summary>
    private void OnHistoryContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ListBoxItem item) return;
        var isHeader = e.Container.DataContext is HistoryDateGroup;
        item.Classes.Set("groupHeader", isHeader);
    }

    /// <summary>
    /// Fills "Retry With…" from the modes the view model offers. A MenuItem builds its children
    /// in its own popup name scope, so a per-item Command cannot be bound from the page markup.
    /// </summary>
    private void OnHistoryContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // A name inside a DataTemplate generates no field, so the submenu is found on the menu
        // that raised the event rather than through a compiler-generated member.
        if (sender is not ContextMenu menu) return;
        var retryWith = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(item => item.Name == "HistoryRetryMode");
        if (retryWith is null) return;
        var history = _viewModel.History;
        var items = new List<MenuItem>();
        foreach (var mode in history.AvailableRetryModes)
        {
            var captured = mode;
            var item = new MenuItem { Header = RetryModeMenuLabel(captured.Name) };
            // A MenuItem's automation peer takes its name from the header ONLY when that header
            // is a string; with a Control header it has nothing to read and reports an empty
            // name, so a screen reader would announce every entry here identically. The visible
            // label is now ellipsised anyway, so the accessible name is set explicitly and to
            // the WHOLE name — display is bounded, the name a reader speaks is not. The smoke
            // case below asserts this through the real peer, so the regression cannot come back.
            AutomationProperties.SetName(item, captured.Name);
            item.Click += (_, _) =>
            {
                if (history.RetryWithCommand.CanExecute(captured)) history.RetryWithCommand.Execute(captured);
            };
            items.Add(item);
        }
        retryWith.ItemsSource = items;
        retryWith.IsEnabled = items.Count > 0 && history.CanRetryWith;
    }

    /// <summary>
    /// The bounded label for one "Retry With…" item (#560). A mode name is free user text with
    /// no cap anywhere, and a menu popup sizes itself to its widest item, so a plain
    /// <c>Header = name</c> spends the whole submenu on one entry.
    ///
    /// Measured, because the issue's guess about what that looks like is wrong on this head: a
    /// Fluent flyout presenter carries a theme maximum of its own, so the popup stops at 454px
    /// rather than running off the desktop the way the Win32 tray menu does. It hangs off the
    /// right of the window, every other entry is stretched out to meet it, and the name is
    /// HARD-CLIPPED mid-word with no ellipsis — the #526 mode-card defect, not the #525 one.
    ///
    /// The header is a real <see cref="TextBlock"/> rather than the string, because a string
    /// header is drawn by the MenuItem template's own ContentPresenter and there is nothing
    /// there to trim or to cap. Same treatment and the same numbers as the Windows twin of this
    /// exact menu (the Retry With ItemTemplate in <c>HistoryPage.xaml</c>, #557): Avalonia is a
    /// XAML layout system like WPF, so the intent ports directly and the string itself is never
    /// truncated. That is the difference from the Win32 tray menu, where #557 had to cut the
    /// STRING because a <c>ToolStripDropDownMenu</c> cannot ellipsise at all.
    ///
    /// The tip is an explicit wrapping TextBlock, not the raw string: a plain string tip is a
    /// single line, so a 300-character name would only move the same overflow onto the tooltip.
    /// </summary>
    private static TextBlock RetryModeMenuLabel(string name)
    {
        var label = new TextBlock
        {
            Text = name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = RetryModeLabelMaxWidth,
        };
        ToolTip.SetTip(label, new TextBlock
        {
            Text = name,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 360,
            // A wrapping tip with no height bound is not bounded either: a name of a few
            // thousand characters is a block taller than the screen. #557's review put the
            // same MaxHeight on every WPF mode-name tip.
            MaxHeight = 126,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        return label;
    }

    /// <summary>The cap on a Retry With… label, matching the Windows ItemTemplate's MaxWidth.</summary>
    private const double RetryModeLabelMaxWidth = 260;

    /// <summary>The Mac's Edit button, which reads Done while the text is edited.</summary>
    private async void OnHistoryEditOrDone(object? sender, RoutedEventArgs e)
    {
        var history = _viewModel.History;
        if (!history.IsEditing)
        {
            history.BeginEdit();
            Dispatcher.UIThread.Post(() => FindNamed<TextBox>("HistoryEditText")?.Focus(), DispatcherPriority.Background);
            return;
        }
        await history.SaveEditAsync(_lifetime.Token);
        // The saved row took the old one's place, and the list let go of its selection.
        if (!history.IsEditing && FindNamed<ListBox>("HistoryList") is { } list) list.SelectedItem = history.Selected;
    }

    /// <summary>Windows swaps one outlined button's label rather than showing a check box.</summary>
    private void OnHistoryToggleRawTranscript(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.History is not { } history) return;
        history.ShowRawTranscript = !history.ShowRawTranscript;
    }

    /// <summary>
    /// The Mac's Show in Finder. Off the UI thread, because the call may first start a file manager.
    /// </summary>
    private async void OnHistoryShowInFolder(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.History.PlaybackPath is not { } path) return;
        try
        {
            var token = _lifetime.Token;
            var result = await Task.Run(() => _fileReveal.RevealAsync(path, token), token);
            if (result.IsSuccess) return;
            var code = result.Error!.Code;
            var message = code == LinuxFileRevealService.MissingFileCode
                ? L("history.audio.notAvailable")
                : LF("settings.storage.error.openFolder", Path.GetDirectoryName(path) ?? path);
            QueueErrorToast(() => (code, message));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    /// <summary>
    /// The delete confirmation. Windows deletes straight from the footer button; Linux keeps a
    /// confirmation because the same button also decides whether the audio file goes with it.
    /// </summary>
    /// <summary>
    /// Windows confirms both shapes of a history delete with a YesNo MessageBox and always takes
    /// the audio file with it (ViewModels/HistoryViewModel.cs:651-655, :685-686). Linux confirmed
    /// only the single-row case, in a flyout with its own wording, and made the audio deletion an
    /// opt-in checkbox that defaulted to off.
    /// </summary>
    /// <summary>
    /// The page level Delete key. Windows binds DeleteCommand from all four routes (the two
    /// buttons, the context menu and Page.InputBindings) and still prompts every time, because the
    /// confirmation is inside <c>HistoryViewModel</c>. Linux owns the prompt in the view, so this
    /// key had to stop invoking the command directly or it would delete a transcript, and its
    /// audio file, with no prompt at all.
    /// </summary>
    private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        // An already handled Delete belongs to whatever handled it - in practice the detail pane's
        // transcript TextBox, where Delete has to keep editing text.
        if (e.Handled || e.Key != Key.Delete) return;
        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        if (_viewModel.History.SelectionCount <= 0) return;
        e.Handled = true;
        OnHistoryConfirmDelete(sender, e);
    }

    private async void OnHistoryConfirmDelete(object? sender, RoutedEventArgs e)
    {
        var history = _viewModel.History;
        var count = history.SelectionCount;
        var confirmed = count > 1
            ? await ConfirmWindow.ShowAsync(this,
                LF("transcripts.delete.multiple.title", count),
                LF("transcripts.delete.multiple.message", count))
            : await ConfirmWindow.ShowAsync(this,
                L("transcripts.delete.single.title"),
                L("transcripts.delete.single.message"));
        if (!confirmed) return;
        // Both Windows messages promise the audio file goes too, so the flag is not optional.
        history.DeleteAudio = true;
        if (history.DeleteCommand.CanExecute(null)) history.DeleteCommand.Execute(null);
    }

    /// <summary>
    /// Windows confirms a device deactivation
    /// (Views/Pages/Settings/CloudAccountSettingsPage.xaml.cs:435-436); Linux fired the command
    /// straight off the button binding.
    /// </summary>
    private async void OnDeactivateLicense(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Account is not { } account) return;
        var confirmed = await ConfirmWindow.ShowAsync(this,
            L("settings.license.deactivate.confirm.title"),
            L("settings.license.deactivate.confirm.message"));
        if (!confirmed) return;
        // Not through DeactivateCommand: it is off while an operation runs, and the confirmed
        // removal was dropped without a word (#2931). This waits its turn.
        await account.DeactivateAsync();
    }

    /// <summary>
    /// The "Start Recording" card. The global hotkey frequently cannot register on Linux (which is
    /// what the shortcut-conflict banner above this card is about), and this button is the ONLY way
    /// to start a recording from the UI. It never ticks its step: a saved transcript does (#638).
    /// </summary>
    private async void OnStartRecording(object? sender, RoutedEventArgs e) =>
        await _interaction.StartRecordingAsync();

    private void UpdateHomeRecordingActive() =>
        IsHomeRecordingActive = _viewModel.Recording?.CanStop == true;

    // Raised from a worker thread as well as the UI thread.
    private void OnRecordingActivityChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess()) UpdateHomeRecordingState();
        else Dispatcher.UIThread.Post(UpdateHomeRecordingState);
    }

    private void UpdateHomeRecordingState()
    {
        HomeRecordingState = _viewModel.Recording?.State;
        _onboarding?.RecorderChanged(HomeRecordingState);
    }

    private async void OnStopRecording(object? sender, RoutedEventArgs e) => await _interaction.StopRecordingAsync();
    private async void OnCancelRecording(object? sender, RoutedEventArgs e) => await _interaction.CancelRecordingAsync();

    private async void OnBrowseAudioFile(object? sender, RoutedEventArgs e)
    {
        await WhilePickingAudioFileAsync(ChooseAudioFileAsync);
    }

    private async Task TranscribeFileFromTrayAsync(Guid modeId, CancellationToken cancellationToken)
    {
        ShowFromTray();
        if (!await ChooseAudioFileAsync()) return;
        // The mode can be deleted while the file picker is open. The one in use does not change.
        if (_viewModel.Recording is not { } recording
            || _viewModel.Modes.Items.FirstOrDefault(mode => mode.Id == modeId) is not { } mode) return;
        // Not awaited: the tray must be able to start a dictation beside it. The import reports its own end.
        _ = recording.TranscribeFileAsync(cancellationToken, _viewModel.CreateTranscriptionRequest(mode));
    }

    private async Task<bool> ChooseAudioFileAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L("file.transcribe.dialogTitle"),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(L("linux.picker.supported_audio"))
                    {
                        Patterns = AudioNormalization.SupportedAudioFiles.Patterns,
                        MimeTypes = AudioNormalization.SupportedAudioFiles.MimeTypes
                    },
                    FilePickerFileTypes.All,
                ],
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path is not null && _viewModel.Recording is not null)
            {
                _viewModel.Recording.FilePath = path;
                return true;
            }
        }
        catch (Exception)
        {
            _viewModel.Recording?.ReportInputFailure(
                "workflow.file_picker_failed",
                L("linux.error.file_picker_failed"));
        }
        return false;
    }


    // ---- MODES ------------------------------------------------------------------------------
    // Windows opens the mode editor as a modal dialog from the header's Create Mode and from the
    // gear on a card. The page itself is only the card grid.

    private void OnCreateMode(object? sender, RoutedEventArgs e) => ShowModeEditor(null);

    private void OnEditMode(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: Mode mode }) ShowModeEditor(mode);
    }

    private async void ShowModeEditor(Mode? target)
    {
        if (Program.IsSmokeTest) return;
        var modes = _viewModel.Modes.CreateEditor(target);
        var editor = new ModeEditorWindow(modes, target is null, snapshot: null);
        if (await editor.ShowDialog<bool>(this)) await _viewModel.ReloadModesAsync();
        if (editor.OpenModelLibrary) NavigateFromModel("models");
        if (editor.ManageKeysProvider is not { } provider) return;
        // macOS navigateToModelLibraryAPIKeys: the Model Library with its API keys manager open.
        NavigateFromModel("models");
        if (_viewModel.Credentials is not { } credentials) return;
        // The manager edits one selected account, so it opens on the provider the notice named.
        credentials.SelectAccount(UnifiedModelCatalog.CredentialAccountFor(provider));
        _ = _viewModel.Models?.CheckKeysAsync(_lifetime.Token);
        await new CredentialsWindow(credentials).ShowDialog(this);
    }

    // ---- VOCABULARY -------------------------------------------------------------------------
    // One field, two inline chip actions, and a replacement panel that only appears once the
    // user asks for it — the shape the Windows page has.

    private bool _vocabularySaving;

    private async void OnVocabularyAdd(object? sender, RoutedEventArgs e)
    {
        if (_vocabularySaving) return;
        _vocabularySaving = true;
        try { await _viewModel.Vocabulary.SaveAsync(); }
        finally { _vocabularySaving = false; }
        // A refused save keeps the pill as it was, edit mode included, as Windows does
        // (VocabularyPage.xaml.cs AddVocabularyItem). Leaving edit mode here while the row stayed
        // selected made the next "Add word" overwrite that row (#634).
        if (_viewModel.Vocabulary.Status.HasError) return;
        SetVocabularyEditingItem(null);
        HideVocabularyReplacement();
    }

    private void OnVocabularyRevealReplacement(object? sender, RoutedEventArgs e) => ShowVocabularyReplacement();

    // Import / Export (#2409): the Backup page's picker idiom, with CSV and TXT filters. The
    // extension picks the format; the view model reads, merges and writes through the shared
    // VocabularyTransfer and reports on its result or error line.
    private bool _vocabularyTransferring;

    private FilePickerFileType VocabularyCsvFileType() => new(L("vocabulary.transfer.fileType.csv"))
    {
        Patterns = ["*.csv"],
        MimeTypes = ["text/csv"],
    };

    private FilePickerFileType VocabularyTxtFileType() => new(L("vocabulary.transfer.fileType.txt"))
    {
        Patterns = ["*.txt"],
        MimeTypes = ["text/plain"],
    };

    private async void OnVocabularyImport(object? sender, RoutedEventArgs e)
    {
        if (_vocabularyTransferring) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L("vocabulary.transfer.import.dialogTitle"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L("vocabulary.transfer.fileType.any"))
                {
                    Patterns = ["*.csv", "*.txt"],
                    MimeTypes = ["text/csv", "text/plain"],
                },
                VocabularyCsvFileType(),
                VocabularyTxtFileType(),
            ],
        });
        if (files.Count != 1) return;
        var path = files[0].TryGetLocalPath() ?? files[0].Path.LocalPath;
        _vocabularyTransferring = true;
        try { await _viewModel.Vocabulary.ImportAsync(path, _lifetime.Token); }
        finally { _vocabularyTransferring = false; }
    }

    private async void OnVocabularyExport(object? sender, RoutedEventArgs e)
    {
        if (_vocabularyTransferring) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L("vocabulary.transfer.export.dialogTitle"),
            SuggestedFileName = VocabularyTransfer.DefaultFileName,
            DefaultExtension = "csv",
            FileTypeChoices = [VocabularyCsvFileType(), VocabularyTxtFileType()],
            ShowOverwritePrompt = true,
        });
        if (file is null) return;
        var path = file.TryGetLocalPath() ?? file.Path.LocalPath;
        _vocabularyTransferring = true;
        try { await _viewModel.Vocabulary.ExportAsync(path, _lifetime.Token); }
        finally { _vocabularyTransferring = false; }
    }

    private void OnVocabularyCancelEdit(object? sender, RoutedEventArgs e)
    {
        _viewModel.Vocabulary.Selected = null;
        _viewModel.Vocabulary.Word = string.Empty;
        _viewModel.Vocabulary.Replacement = string.Empty;
        SetVocabularyEditingItem(null);
        HideVocabularyReplacement();
    }

    /// <summary>
    /// Both vocabulary boxes accept returns, so a pasted list keeps all its lines and a snippet
    /// keeps its line breaks (#1777). A multi-line TextBox turns Enter into a line break in its
    /// own key handler, which runs before a bubbling KeyDown handler; the tunnel route runs first,
    /// as WPF's PreviewKeyDown does on Windows. The handler sits on the window because the
    /// vocabulary page is not in the logical tree yet when the constructor runs.
    /// </summary>
    private void AttachVocabularyKeyHandlers() =>
        AddHandler(KeyDownEvent, OnVocabularyTunnelKeyDown, RoutingStrategies.Tunnel);

    private void OnVocabularyTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Source)
        {
            case TextBox { Name: "VocabularyWordInput" } word: OnVocabularyWordKeyDown(word, e); break;
            case TextBox { Name: "VocabularyReplacementInput" } replacement: OnVocabularyReplacementKeyDown(replacement, e); break;
        }
    }

    private void OnVocabularyWordKeyDown(object? sender, KeyEventArgs e)
    {
        // Windows closes the replacement field on Esc from either box
        // (VocabularyPage.xaml.cs WordBox_PreviewKeyDown / ReplacementBox_PreviewKeyDown); the
        // Cancel button was the only way out of it here.
        if (e.Key == Key.Escape) { OnVocabularyCancelEdit(sender, e); e.Handled = true; return; }
        if (e.Key != Key.Enter && e.Key != Key.Return) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) ShowVocabularyReplacement();
        else OnVocabularyAdd(sender, e);
        e.Handled = true;
    }

    private void OnVocabularyReplacementKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { OnVocabularyCancelEdit(sender, e); e.Handled = true; return; }
        if ((e.Key != Key.Enter && e.Key != Key.Return) || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        OnVocabularyAdd(sender, e);
        e.Handled = true;
    }

    private void OnVocabularyEditRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: VocabularyItem item }) return;
        _viewModel.Vocabulary.Selected = item;
        if (!string.IsNullOrEmpty(item.Replacement)) ShowVocabularyReplacement();
        SetVocabularyCancelVisible(true);
        // Windows loads the row into the pill, takes it out of the table so the entry is not
        // shown twice, relabels the add chip to "Update", and scrolls the pill into view with
        // focus in it (VocabularyPage.xaml.cs EditWord_Click). Only the Cancel button appeared
        // here, so the pill could be off screen and the chip still read "Add word".
        SetVocabularyEditingItem(item);
        FindNamed<StackPanel>("VocabularyInputSection")?.BringIntoView();
        FindNamed<TextBox>("VocabularyWordInput")?.Focus();
    }

    /// <summary>
    /// The row currently loaded into the input pill, which the table hides while it is edited.
    /// </summary>
    private VocabularyItem? _vocabularyEditingItem;

    private void SetVocabularyEditingItem(VocabularyItem? item)
    {
        _vocabularyEditingItem = item;
        if (FindNamed<TextBlock>("VocabularyAddChipLabel") is { } label)
            label.Text = _localization[item is null ? "vocabulary.action.addWord" : "common.update"];
        ApplyVocabularyEditingRowVisibility();
    }

    private void ApplyVocabularyEditingRowVisibility()
    {
        if (FindNamed<ListBox>("VocabularyList") is not { } list) return;
        var items = _viewModel.Vocabulary.Items;
        for (var i = 0; i < items.Count; i++)
            if (list.ContainerFromIndex(i) is { } container)
                container.IsVisible = !ReferenceEquals(items[i], _vocabularyEditingItem);
    }

    // Containers are recycled as the list scrolls and rebuilt after every refresh, so the hidden
    // row has to be reapplied per container rather than set once.
    private void OnVocabularyContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        var items = _viewModel.Vocabulary.Items;
        if (e.Index < 0 || e.Index >= items.Count) return;
        e.Container.IsVisible = !ReferenceEquals(items[e.Index], _vocabularyEditingItem);
    }

    private void OnVocabularyDeleteRow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: VocabularyItem item }) return;
        if (_viewModel.Vocabulary.DeleteCommand.CanExecute(item)) _viewModel.Vocabulary.DeleteCommand.Execute(item);
    }

    private void ShowVocabularyReplacement()
    {
        if (FindNamed<Border>("VocabularyReplacementPanel") is { } panel) panel.IsVisible = true;
        SetVocabularyCancelVisible(true);
        FindNamed<TextBox>("VocabularyReplacementInput")?.Focus();
    }

    private void HideVocabularyReplacement()
    {
        if (FindNamed<Border>("VocabularyReplacementPanel") is { } panel) panel.IsVisible = false;
        SetVocabularyCancelVisible(false);
    }

    private void SetVocabularyCancelVisible(bool visible)
    {
        if (FindNamed<Button>("VocabularyCancelButton") is { } cancel) cancel.IsVisible = visible;
    }

    // ---- MODEL LIBRARY ----------------------------------------------------------------------
    // Sorting lives on the column headers and filtering lives in two menus, as on Windows, so
    // there is no sort combo box and no filter combo row.

    private void OnModelSortByName(object? sender, RoutedEventArgs e) => _viewModel.Models?.ToggleSort(ModelLibrarySort.Name);
    private void OnModelSortByType(object? sender, RoutedEventArgs e) => _viewModel.Models?.ToggleSort(ModelLibrarySort.Type);
    private void OnModelSortByRating(object? sender, RoutedEventArgs e) => _viewModel.Models?.ToggleSort(ModelLibrarySort.Readiness);
    private void OnModelSortByLocation(object? sender, RoutedEventArgs e) => _viewModel.Models?.ToggleSort(ModelLibrarySort.Location);

    private void OnModelClearWorkloadFilter(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Models is { } models) models.WorkloadFilter = null;
    }

    private void OnModelClearDeploymentFilter(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Models is { } models) models.DeploymentFilter = null;
    }

    private void OnModelClearVocabularyFilter(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Models is { } models) models.VocabularyFilter = false;
    }

    private void OnModelClearCloudFilter(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Models is { } models) models.CloudAvailableFilter = false;
    }

    private void OnModelClearLanguageFilter(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Models is { } models) models.LanguageFilter = null;
    }

    private void OnModelClearFilters(object? sender, RoutedEventArgs e) => _viewModel.Models?.ClearFilters();

    /// <summary>
    /// Windows puts the live count under the page title rather than in the table, and it tracks
    /// the filters, so it is refreshed here instead of bound to the static navigation subtitle.
    /// </summary>
    private void UpdateModelLibrarySubtitle()
    {
        if (_currentPageId != "models" || _viewModel.Models is not { } models) return;
        if (PageSubtitle is not null) PageSubtitle.Text = models.LibrarySummary;
    }

    /// <summary>The funnel menu: checkable Type, Location and Features groups, as on Windows.</summary>
    private void OnModelFilterMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _viewModel.Models is not { } models) return;
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = L("linux.models.filter.type"), IsEnabled = false });
        menu.Items.Add(Checkable(L("linux.models.filter.type.voice"),
            models.WorkloadFilter == ModelWorkload.Voice,
            @checked => models.WorkloadFilter = @checked ? ModelWorkload.Voice : null));
        menu.Items.Add(Checkable(L("linux.models.filter.type.language"),
            models.WorkloadFilter == ModelWorkload.Text,
            @checked => models.WorkloadFilter = @checked ? ModelWorkload.Text : null));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = L("linux.models.filter.location"), IsEnabled = false });
        menu.Items.Add(Checkable(L("linux.models.filter.location.cloud"),
            models.DeploymentFilter == ModelDeployment.Cloud,
            @checked => models.DeploymentFilter = @checked ? ModelDeployment.Cloud : null));
        menu.Items.Add(Checkable(L("linux.models.filter.location.offline"),
            models.DeploymentFilter == ModelDeployment.Local,
            @checked => models.DeploymentFilter = @checked ? ModelDeployment.Local : null));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = L("linux.models.filter.features"), IsEnabled = false });
        menu.Items.Add(Checkable(L("linux.models.filter.features.vocabulary"),
            models.VocabularyFilter, @checked => models.VocabularyFilter = @checked));
        menu.Items.Add(Checkable(L("linux.models.filter.features.cloud"),
            models.CloudAvailableFilter, @checked => models.CloudAvailableFilter = @checked));
        Open(menu, button);
    }

    private void OnModelProviderMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _viewModel.Models is not { } models) return;
        var menu = new ContextMenu();
        foreach (var option in models.ProviderOptions)
        {
            var value = option;
            menu.Items.Add(Checkable(value, string.Equals(models.ProviderFilter, value, StringComparison.Ordinal),
                _ => models.ProviderFilter = value));
        }
        Open(menu, button);
    }

    /// <summary>
    /// The language menu is built from the codes the visible rows actually declare, so it never
    /// offers a language no model in the library supports.
    /// </summary>
    private void OnModelLanguageMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _viewModel.Models is not { } models) return;
        var menu = new ContextMenu();
        menu.Items.Add(Checkable(L("linux.models.language.any"), !models.HasLanguageFilter,
            _ => models.LanguageFilter = null));
        menu.Items.Add(new Separator());
        foreach (var language in ModelLanguageFilter.Languages)
            menu.Items.Add(Checkable(language.DisplayName ?? language.Code,
                models.LanguageFilter == language.Code, _ => models.LanguageFilter = language.Code));
        Open(menu, button);
    }

    /// <summary>
    /// One row action, as on Windows: the button downloads, deletes or opens the credential page
    /// depending on what the row actually needs. Right-clicking it offers the two extras Windows
    /// keeps in a context menu.
    /// </summary>
    private void OnModelRowPrimaryAction(object? sender, RoutedEventArgs e)
    {
        if (SelectModelRow(sender) is not { } row || _viewModel.Models is not { } models) return;
        if (row.CanDownload) { _ = models.DownloadAsync(row); return; }
        if (row.IsDownloading) return;
        if (row.NeedsCredential) { OnModelCredentialAction(sender, e); return; }
        if (models.RefreshReadinessCommand.CanExecute(null)) models.RefreshReadinessCommand.Execute(null);
    }

    private void OnModelRowCancel(object? sender, RoutedEventArgs e)
    {
        if (SelectModelRow(sender) is { } row) _viewModel.Models?.CancelDownload(row);
    }

    /// <summary>
    /// Windows opens its 500x560 CustomEndpointWindow here. Linux used to navigate to the Modes
    /// page and open the MODE EDITOR, which is a different screen answering a different question.
    /// </summary>
    private async void OnModelAddEndpoint(object? sender, RoutedEventArgs e)
    {
        if (Program.IsSmokeTest) return;
        if (_viewModel.CustomEndpoints is not { } store) return;
        await new CustomEndpointWindow((name, url, model, apiKey, tested) =>
            Task.FromResult(EndpointSaveFailure(store.Add(name, url, model, apiKey, tested).Error,
                L("linux.endpoint.validation.saveFailed.keyLeft")))).ShowDialog(this);
    }

    /// <summary>What to tell the user, or null when there is no error. The store could not undo a partial failure.</summary>
    private string? EndpointSaveFailure(PlatformError? error, string partial) => error is null ? null
        : error.Code == CustomEndpointStore.PartialCode ? partial : L("linux.endpoint.validation.saveFailed");

    private async void OnModelRowEditEndpoint(object? sender, RoutedEventArgs e)
    {
        if (SelectModelRow(sender)?.CustomEndpoint is not { } endpoint
            || _viewModel.CustomEndpoints is not { } store) return;
        await new CustomEndpointWindow(endpoint, store.ReadApiKey(endpoint.Id), (name, url, model, apiKey, tested) =>
            Task.FromResult(EndpointSaveFailure(store.Update(endpoint.Id, name, url, model, apiKey, tested).Error,
                L("linux.endpoint.validation.saveFailed.keyChanged")))).ShowDialog(this);
        FocusEndpointRow(endpoint.Id, "ModelRowEditEndpoint");
    }

    private async void OnModelRowDuplicateEndpoint(object? sender, RoutedEventArgs e)
    {
        if (SelectModelRow(sender)?.CustomEndpoint is not { } endpoint
            || _viewModel.CustomEndpoints is not { } store) return;
        // macOS keeps a copy whose key could not be stored and only logs it. Here, as on Windows, the
        // copy is refused and the user is told: without its key it looks identical and fails later.
        if (EndpointSaveFailure(store.Duplicate(endpoint.Id).Error,
                L("linux.endpoint.validation.saveFailed.keyLeft")) is { } failure)
            await ConfirmWindow.ShowNoticeAsync(this, L("common.error"), failure);
        FocusEndpointRow(endpoint.Id, "ModelRowDuplicateEndpoint");
    }

    /// <summary>
    /// macOS deletes on the first click and Windows asks first. This follows Windows: the stored key
    /// goes with the endpoint and cannot be brought back, and every other delete on this head asks.
    /// </summary>
    private async void OnModelRowDeleteEndpoint(object? sender, RoutedEventArgs e)
    {
        if (SelectModelRow(sender)?.CustomEndpoint is not { } endpoint
            || _viewModel.CustomEndpoints is not { } store) return;
        var confirmed = await ConfirmWindow.ShowAsync(this,
            L("linux.models.endpoints.delete.confirm.title"),
            LF("linux.models.endpoints.delete.confirm.message", endpoint.Name));
        if (confirmed && store.Delete(endpoint.Id).Error is { } error)
        {
            if (error.Code == CustomEndpointStore.PartialCode)
                await ConfirmWindow.ShowNoticeAsync(this, L("common.error"), L("linux.models.endpoints.delete.keyLeft"));
            else
                await ConfirmWindow.ShowNoticeAsync(this,
                    L("settings.models.deleteFailed.title"), L("linux.models.endpoints.delete.failed"));
        }
        FocusEndpointRow(endpoint.Id, "ModelRowDeleteEndpoint");
    }

    /// <summary>
    /// A row action rebuilds the table, which drops the keyboard focus with the old row. Puts it back on
    /// the button that was used, or on Add Endpoint once the row is gone.
    /// </summary>
    private void FocusEndpointRow(Guid id, string buttonName) => Dispatcher.UIThread.Post(() =>
    {
        var button = this.GetVisualDescendants().OfType<Button>().FirstOrDefault(candidate =>
            candidate.Name == buttonName
            && candidate.DataContext is ManagedModelViewModel { CustomEndpoint: { } endpoint } && endpoint.Id == id)
            ?? this.GetVisualDescendants().OfType<Button>().FirstOrDefault(candidate =>
                candidate.Name == "ModelAddEndpointButton");
        button?.Focus();
    }, DispatcherPriority.Background);

    private static MenuItem Checkable(string header, bool isChecked, Action<bool> apply)
    {
        var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = isChecked };
        item.Click += (_, _) => apply(!isChecked);
        return item;
    }

    private static void Open(ContextMenu menu, Control target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.Open(target);
    }

    /// <summary>
    /// The Windows media-control picker writes its Tag straight onto the setting. "duck" has no
    /// Windows item, so a profile already carrying it lands on the first row without being
    /// rewritten until the user actually picks something.
    /// </summary>
    private void OnAudioEnvironmentPolicyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_soundSyncing || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string policy } }) return;
        _viewModel.Settings.AudioEnvironmentPolicy = policy;
    }

    private bool _soundSyncing;

    private void UpdateSoundUi()
    {
        _soundSyncing = true;
        try
        {
            var box = FindNamed<ComboBox>("SettingsAudioEnvironmentPolicy");
            if (box is null) return;
            SelectByTag(box, _viewModel.Settings.AudioEnvironmentPolicy);
            if (box.SelectedItem is null) box.SelectedIndex = 0;
        }
        finally { _soundSyncing = false; }
    }

    private static void SelectByTag(ComboBox? box, string? tag)
    {
        if (box is null || tag is null) return;
        foreach (var item in box.Items.OfType<ComboBoxItem>())
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            { box.SelectedItem = item; return; }
    }

    private T? FindNamed<T>(string name) where T : Control
        => this.GetLogicalDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);

    /// <summary>
    /// Get Credits and Manage account report a failure only through Account.Status, which nothing
    /// on the Cloud page binds, so the button looked dead (#1188). The toast is raised here, per
    /// click, rather than from Account.Status.PropertyChanged: UiStatus.Set drops a write equal to
    /// the current value, so a second identical failure would raise no notification and no toast.
    /// </summary>
    private PlatformResult OpenCloudAccountUri(Uri uri)
    {
        var result = OpenAccountUri(uri);
        if (result.IsFailure) QueueErrorToast(() => (result.Error!.Code, result.Error.Message));
        return result;
    }

    private PlatformResult OpenAccountUri(Uri uri)
    {
        if (uri != CloudAccountLinks.Purchase && uri != CloudAccountLinks.ManageAccount)
            return PlatformResult.Failure("account.link_rejected", L("linux.error.account_link_rejected"));

        if (TryOpenInBrowser(uri)) return PlatformResult.Success();
        // The URL follows the localized sentence so the user can still reach the page (#1188).
        return PlatformResult.Failure("account.link_failed", $"{L("linux.error.account_link_failed")} {uri.AbsoluteUri}");
    }

    private FilePickerFileType CreateUniversalBackupFileType() => new(L("linux.picker.universal_backup"))
    {
        Patterns = ["*.hwbackup", "*.json"],
        MimeTypes = ["application/json"],
    };

    private string L(string key) => _localization.GetRequired(key);
    private string LF(string key, params object?[] arguments) => _localization.Format(key, arguments);
}
