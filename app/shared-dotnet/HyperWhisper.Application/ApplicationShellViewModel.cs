using HyperWhisper.FileTranscription;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.ModelManagement;
using HyperWhisper.SpeechOutput;
using HyperWhisper.SharedCore;
using HyperWhisper.CloudAccount;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Statistics;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed class ApplicationShellViewModel : ViewModelBase, IDisposable
{
    private readonly ApplicationDb _database;
    private readonly CancellationTokenSource _lifetime = new();
    private object? _currentPage;
    private string _pageTitle = "Home";
    private string _localPostProcessingStatus = string.Empty;
    private bool _initialized;
    private bool _disposed;
    private readonly Func<string, string>? _localize;
    private readonly Func<bool>? _isRecordingActive;
    private readonly PortableModelManager? _modelManager;
    private string? _restingStatus;

    public ApplicationShellViewModel(
        ApplicationDb database,
        PortableSettingsService settings,
        TranscriptionWorkflow? transcriptionWorkflow = null,
        string localLlmRuntimeStatus = "Local LLM runtime not connected",
        PortableModelManager? modelManager = null,
        IAudioPlaybackService? playback = null,
        DurableAudioImportService? audioImport = null,
        IAppPaths? paths = null,
        ICredentialStore? credentials = null,
        string localWhisperRuntimeStatus = "Local Whisper runtime not connected",
        PortableFileTranscriptionPreflight? filePreflight = null,
        PortableCloudAccountService? cloudAccount = null,
        IDeviceIdentityProvider? deviceIdentity = null,
        string deviceName = "Linux device",
        Func<Uri, PlatformResult>? openAccountUri = null,
        ITextInjectionService? historyTextInjection = null,
        ModelReadinessService? modelReadiness = null,
        AboutViewModel? about = null,
        Func<string, string>? localize = null,
        Func<bool>? isRecordingActive = null,
        Func<IStreamingAudioCapture>? microphoneTestCapture = null,
        TimeProvider? timeProvider = null,
        Func<FileInputFailure, FileInputFailureText?>? describeFileFailure = null,
        TranscriptionWorkflow? fileLane = null)
    {
        _database = database;
        _localize = localize;
        _isRecordingActive = isRecordingActive;
        _modelManager = modelManager;
        FileJobs = fileLane is null ? null : new FileJobGate();
        var historyRepository = new HistoryRepository(database, paths);
        var vocabularyRepository = new VocabularyRepository(database);
        var modeRepository = new ModeRepository(database);
        Vocabulary = new VocabularyViewModel(vocabularyRepository) { Localize = localize is null ? null : key => localize(key) };
        Modes = new ModesViewModel(modeRepository, settings, credentials, modelReadiness)
        {
            Environment = modelManager is null ? null : new ModeEditorEnvironment(
                modelManager.IsInstalled,
                () => ModeEditorEnvironment.GgufFiles(Path.GetDirectoryName(
                    modelManager.GetInstalledPath(PortableModelCatalog.LocalLlm[0]))),
                // A key the server has refused is as good as none; one still being checked counts.
                () => Account is null || Account.HasStoredAccountKey && !Account.HasLicenseProblem),
        };
        Settings = new SettingsViewModel(settings, localLlmRuntimeStatus, localWhisperRuntimeStatus);
        General = new GeneralSettingsViewModel(Settings);
        Sound = new SoundSettingsViewModel(Settings);
        Storage = new StorageSettingsViewModel(Settings);
        Output = new OutputSettingsViewModel(Settings);
        LocalApi = new LocalApiSettingsViewModel(Settings);
        Shortcuts = new ShortcutsSettingsViewModel(Settings);
        Appearance = new AppearanceSettingsViewModel(Settings);
        TranscriptionWorkflowRequest RetryRequest(Transcript item, Mode? retryMode) => new(
            Language: retryMode?.Language ?? Settings.Language,
            ModeName: retryMode?.Name ?? item.Mode,
            ModeId: retryMode?.Id ?? item.ModeId,
            SelectedMode: retryMode,
            Vocabulary: Vocabulary.Items.Select(term => term.Word).ToArray(),
            VocabularyReplacements: BuildVocabularyReplacements(),
            OutputOptions: BuildOutputOptions(retryMode),
            PasteResultText: Settings.PasteResultText,
            StoreWordTimestamps: Settings.StoreWordTimestamps);
        // Asked before a row changes or audio is copied.
        async Task<PortableTranscriptionResult> AsFileJob(
            Func<CancellationToken, Task<PortableTranscriptionResult>> run, CancellationToken token)
        {
            if (FileJobs is null) return await run(token);
            if (await FileJobs.BeginAsync() is not { } ticket)
                return PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.InvalidRequest, string.Empty)
                    with { WorkflowErrorCode = TranscriptionWorkflow.BusyErrorCode };
            using var job = CancellationTokenSource.CreateLinkedTokenSource(token, ticket.Token);
            try { return await run(job.Token); }
            finally { FileJobs.End(ticket); }
        }
        var retries = fileLane ?? transcriptionWorkflow;
        History = new HistoryViewModel(
            historyRepository,
            playback,
            retryWithMode: transcriptionWorkflow is null ? null : async (item, explicitMode, token) =>
        {
            var audioPath = item.AudioFilePath;
            if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath)) throw new FileNotFoundException();
            var retryMode = explicitMode
                ?? Modes.Items.FirstOrDefault(mode => item.ModeId is { } modeId && mode.Id == modeId)
                ?? Modes.Items.FirstOrDefault(mode => string.Equals(mode.Name, item.Mode, StringComparison.OrdinalIgnoreCase))
                ?? Modes.Items.FirstOrDefault(mode => mode.IsDefault)
                ?? Modes.Selected;
            return await AsFileJob(job => retries!.RetryTranscriptAsync(item.Id, RetryRequest(item, retryMode), job), token);
        }, retryModes: Modes.Items, textInjection: historyTextInjection, workflow: transcriptionWorkflow,
            retryInNewRow: retries is null ? null : (item, mode, rowAdded, token) =>
                AsFileJob(job => retries.TranscribeCopyAsync(item, RetryRequest(item, mode), rowAdded, job), token))
        { Localize = localize is null ? null : key => localize(key) };
        Models = modelManager is null ? null : new ModelLibraryViewModel(
            modelManager, modelReadiness)
        { Settings = settings, Localize = localize is null ? null : key => localize(key) ?? key };
        CustomEndpoints = credentials is null ? null : new CustomEndpointStore(settings, credentials);
        if (CustomEndpoints is not null) CustomEndpoints.Changed += OnCustomEndpointsChanged;
        Backup = new BackupViewModel(new ApplicationBackupService(
            database, settings, credentials, about?.AppVersion ?? "unknown"))
        { Localize = localize is null ? null : key => localize(key) };
        Credentials = credentials is null ? null : new CredentialManagementViewModel(credentials);
        if (Credentials is not null) Credentials.KeyChanged += account =>
        {
            modelReadiness?.NotifyCredentialChanged(account);
            _ = Models?.CheckKeysAsync(_lifetime.Token);
        };
        if (Credentials is not null && Models is not null)
        {
            Models.KeyStateChanged += Credentials.ApplyKeyState;
            if (modelReadiness is not null) Credentials.KeyTester = Models.TestKeyAsync;
        }
        Account = cloudAccount is not null && deviceIdentity is not null && openAccountUri is not null
            ? new CloudAccountViewModel(cloudAccount, deviceIdentity, deviceName, openAccountUri)
            : null;
        About = about;
        Recording = transcriptionWorkflow is null ? null : new TranscriptionWorkflowViewModel(
            transcriptionWorkflow,
            () => CreateTranscriptionRequest(Modes.Selected), audioImport, filePreflight, describeFileFailure, fileLane, FileJobs);
        // The ONE microphone choice: the Home "Audio input" box, Settings → Sound, onboarding
        // and the tray all read and write it through this view model.
        Microphone = Recording is null ? null : new MicrophonePickerViewModel(
            Recording, settings, microphoneTestCapture, timeProvider, localize, isRecordingActive);
        Sound.Microphone = Microphone;
        Home = new HomeViewModel(
            historyRepository,
            vocabularyRepository,
            modeRepository,
            new HomeStatisticsService(new StatisticsTranscriptProvider(database)),
            settings,
            Recording,
            () => Settings.HasCustomShortcut)
        { KeyPrompt = modelReadiness is null ? null : new ModeKeyPromptViewModel(Modes, modelReadiness) };
        if (Recording is not null) Recording.TranscriptionSaved += OnTranscriptionSaved;
        Backup.Imported += OnBackupImported;
        if (Models is not null) Models.InstalledModelsChanged += OnInstalledModelsChanged;
        Modes.PropertyChanged += OnModesPropertyChanged;
        _currentPage = Home;
        PageTitle = Text("sidebar.home", "Home");
        UpdateLocalPostProcessingStatus();
    }

    public HomeViewModel Home { get; }
    public HistoryViewModel History { get; }
    public VocabularyViewModel Vocabulary { get; }
    public ModesViewModel Modes { get; }
    public SettingsViewModel Settings { get; }
    public GeneralSettingsViewModel General { get; }
    public SoundSettingsViewModel Sound { get; }
    public StorageSettingsViewModel Storage { get; }
    public OutputSettingsViewModel Output { get; }
    public LocalApiSettingsViewModel LocalApi { get; }
    public ShortcutsSettingsViewModel Shortcuts { get; }
    public AppearanceSettingsViewModel Appearance { get; }
    public ModelLibraryViewModel? Models { get; }
    public CustomEndpointStore? CustomEndpoints { get; }
    public BackupViewModel Backup { get; }
    public CredentialManagementViewModel? Credentials { get; }
    public CloudAccountViewModel? Account { get; }

    /// <summary>The balance fetch startup starts after the account status loads (#2405).</summary>
    internal Task? AccountBalanceLoad { get; private set; }
    public AboutViewModel? About { get; }
    public TranscriptionWorkflowViewModel? Recording { get; }
    /// <summary>With a file lane: one file or History retry at a time, and the user picks which.</summary>
    public FileJobGate? FileJobs { get; }
    public MicrophonePickerViewModel? Microphone { get; }
    public UiStatus Status { get; } = new();
    public object? CurrentPage { get => _currentPage; private set => Set(ref _currentPage, value); }
    public string PageTitle { get => _pageTitle; private set => Set(ref _pageTitle, value); }

    /// <summary>
    /// The local post-processing model the selected mode will run, for the status bar.
    /// Windows shows the same indicator, and only while a mode actually post-processes
    /// through a local LLM: a cloud or a disabled mode leaves the group hidden.
    /// </summary>
    public string LocalPostProcessingStatus
    {
        get => _localPostProcessingStatus;
        private set
        {
            if (Set(ref _localPostProcessingStatus, value)) Notify(nameof(HasLocalPostProcessingStatus));
        }
    }

    public bool HasLocalPostProcessingStatus => !string.IsNullOrWhiteSpace(_localPostProcessingStatus);

    private void OnModesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(ModesViewModel.Selected) or null)) return;
        UpdateLocalPostProcessingStatus();
        RefreshRestingStatus();
    }

    private void RefreshCustomEndpointRows() => Models?.SetCustomEndpoints(CustomEndpoints?.List() ?? []);

    private void OnCustomEndpointsChanged(object? sender, EventArgs args)
    {
        RefreshCustomEndpointRows();
        Modes.ReloadCustomEndpoint();
    }

    private void OnInstalledModelsChanged(object? sender, EventArgs args)
    {
        RefreshRestingStatus();
        Modes.Environment?.NotifyInstalledModelsChanged();
    }

    /// <summary>
    /// Rewrites the resting line when the selected mode or the installed models change, so a
    /// download that lands turns "Model '…' not downloaded" back into "Ready" (#1632). Only the
    /// line ShowReadyStatus wrote is replaced: a toast-worthy message or a live recording keeps it.
    /// </summary>
    private void RefreshRestingStatus()
    {
        Notify(nameof(IsSelectedModelMissing));
        if (!_initialized || _restingStatus is null || Status.IsBusy || Status.HasError) return;
        if (!string.Equals(Status.Message, _restingStatus, StringComparison.Ordinal)) return;
        if (_isRecordingActive?.Invoke() == true) return;
        ShowReadyStatus();
    }

    /// <summary>The status bar offers "(Download)" beside such a model, as on macOS (ModelStatusBar).</summary>
    public bool IsSelectedModelMissing => MissingLocalModelName() is not null;

    /// <summary>
    /// The display name of the selected mode's local voice model when it is not installed, or null.
    /// A missing or truncated file is not installed (exact catalog sizes, #1632), and the status
    /// bar must not say Ready over it, as Windows does since #1598.
    /// </summary>
    private string? MissingLocalModelName()
    {
        var mode = Modes.Selected;
        if (_modelManager is null || mode is null
            || string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return null;
        var id = mode.Model?.Trim();
        var model = PortableModelCatalog.All.FirstOrDefault(item =>
            item.Kind is ManagedModelKind.Whisper or ManagedModelKind.Parakeet
            && string.Equals(item.Id, id, StringComparison.Ordinal));
        if (model is null || _modelManager.IsInstalled(model)) return null;
        return model.DisplayName;
    }

    private void UpdateLocalPostProcessingStatus()
    {
        // The same shape ModesViewModel reads a local post-processing mode with: mode 2 is
        // "local", and only the local_llm provider runs a model on this machine.
        var mode = Modes.Selected;
        if (mode is null || mode.PostProcessingMode != 2
            || !string.Equals(mode.PostProcessingProvider, "local_llm", StringComparison.OrdinalIgnoreCase))
        {
            LocalPostProcessingStatus = string.Empty;
            return;
        }

        var model = mode.LocalPostProcessingModel;
        if (string.IsNullOrWhiteSpace(model)) model = mode.LanguageModel;
        LocalPostProcessingStatus = string.IsNullOrWhiteSpace(model) ? string.Empty : model!;
    }

    public TranscriptionWorkflowRequest CreateTranscriptionRequest(
        Mode? mode,
        ApplicationContextSnapshot? applicationContext = null,
        PortableCursorContext cursorContext = PortableCursorContext.Unknown) => new(
        // A mode's language is authoritative; global settings only apply without a mode.
        Language: mode?.Language ?? Settings.Language,
        ModeName: mode?.Name,
        ModeId: mode?.Id,
        SelectedMode: mode,
        Vocabulary: Vocabulary.Items.Select(item => item.Word).ToArray(),
        ApplicationContext: applicationContext,
        VocabularyReplacements: BuildVocabularyReplacements(),
        // Mode.CustomVocabulary contains prompt hints only. Linux does not yet
        // have a persisted mode-level word/replacement pair model.
        ModeVocabularyReplacements: [],
        OutputOptions: BuildOutputOptions(mode),
        PasteResultText: Settings.PasteResultText,
        CursorContext: cursorContext,
        StoreWordTimestamps: Settings.StoreWordTimestamps);

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        Status.Busy("Preparing local database…");
        try
        {
            // EF Core's SQLite provider does its "async" work synchronously, so the model build and
            // the migration would run on the UI thread and freeze the window that just opened (#1000).
            // Only the database runs on the pool; the view models below load on the UI thread.
            var token = _lifetime.Token;
            await Task.Run(async () =>
            {
                await _database.InitializeAsync(token);
                await new HistoryRepository(_database).FailOrphanedProcessingAsync(token);
            }, token);
            Settings.Load();
            Models?.RestoreLanguageFilter();
            Microphone?.Reload();
            RefreshCustomEndpointRows();
            await Task.WhenAll(Home.RefreshAsync(_lifetime.Token), History.RefreshAsync(_lifetime.Token), Vocabulary.RefreshAsync(_lifetime.Token), Modes.RefreshAsync(_lifetime.Token));
            History.SetRetryModes(Modes.Items);
            if (Account is not null)
            {
                await Account.LoadAsync(_lifetime.Token);
                // #2405: the status load brings no balance. It is fetched without being awaited,
                // so an offline launch does not hold the window off Ready for the network
                // timeout; LoadBalanceAsync reports its own failures on the account page.
                AccountBalanceLoad = Account.LoadBalanceAsync(_lifetime.Token);
            }
            if (Settings.Status.HasError || Home.Status.HasError || History.Status.HasError
                || Vocabulary.Status.HasError || Modes.Status.HasError)
            {
                Status.Failure("app.data_load_failed", "Some local application data could not be loaded.");
                return;
            }
            _initialized = true;
            ShowReadyStatus();
        }
        catch (OperationCanceledException) { Status.Failure("app.cancelled", "Startup cancelled"); }
        catch (Exception) { Status.Failure("app.startup_failed", "Could not prepare local application data."); }
    }

    public void Navigate(string pageId)
    {
        // The mode editor and a backup import write endpoints too, so the table re-reads them here.
        if (pageId == "models") RefreshCustomEndpointRows();
        (string Title, object Page) selection = pageId switch
        {
            "home" => (Text("sidebar.home", "Home"), (object)Home),
            "history" => (Text("sidebar.history", "History"), History),
            "vocabulary" => (Text("sidebar.vocabulary", "Vocabulary"), Vocabulary),
            "modes" => (Text("sidebar.modes", "Modes"), Modes),
            "settings" => (Text("settings.nav.general", "General"), General),
            "sound" => (Text("settings.nav.sound", "Sound"), Sound),
            "storage" => (Text("settings.nav.storage", "Storage"), Storage),
            "output" => (Text("settings.nav.output", "Output"), Output),
            "localapi" => (Text("settings.nav.localApi", "Local API"), LocalApi),
            "shortcuts" => (Text("settings.nav.shortcuts", "Shortcuts"), Shortcuts),
            "appearance" => (Text("settings.nav.appearance", "Appearance"), Appearance),
            // Windows titles this page "Model Library", not "Models" — the sidebar row keeps
            // the short label, the page header carries the long one.
            "models" when Models is not null => (Text("linux.models.library.title", "Model Library"), Models),
            "backup" => (Text("settings.nav.backup", "Backup"), Backup),
            "credentials" when Credentials is not null => (Text("linux.ui.provider.credentials", "Credentials"), Credentials),
            "account" when Account is not null => (Text("linux.ui.cloud.account", "Cloud account"), Account),
            "about" when About is not null => (Text("settings.nav.about", "About"), About),
            _ => throw new ArgumentException("Unknown navigation page.", nameof(pageId))
        };
        PageTitle = selection.Title;
        // Spec: leaving Settings → Sound stops a running microphone test.
        if (!ReferenceEquals(selection.Page, Sound)) Microphone?.LevelTest.Stop();
        CurrentPage = selection.Page;
        // The status bar reads "Ready - Press Ctrl+Alt to record" on Windows, on every page.
        // Naming the page here made it "Storage ready - ...", which no other app does and which
        // changed on every click. The page name is already in the header above it.
        // A recording or its transcription owns the status line while it runs, so a
        // sidebar click must not say "Ready" under a live overlay (#1190).
        if (_isRecordingActive?.Invoke() == true) return;
        ShowReadyStatus();
    }

    /// <summary>The resting status line, "Ready", worded exactly as a page change writes it. A finished
    /// dictation writes it too, so "Recording…" does not outlive the recording (#958).
    /// A selected local model that is not installed says so instead (#1632).</summary>
    public void ShowReadyStatus()
    {
        Notify(nameof(IsSelectedModelMissing));
        _restingStatus = MissingLocalModelName() is { } missing
            ? FormatText("errors.modelNotDownloaded", "Model '{0}' not downloaded", missing)
            : Text("linux.status.ready", "Ready");
        Status.Success(_restingStatus);
    }

    private string FormatText(string key, string fallback, string argument)
    {
        try { return string.Format(System.Globalization.CultureInfo.CurrentCulture, Text(key, fallback), argument); }
        catch (FormatException) { return string.Format(System.Globalization.CultureInfo.InvariantCulture, fallback, argument); }
    }

    public void ShowCancellationStatus(bool fileTranscription) => Status.Success(fileTranscription
        ? Text("status.fileTranscriptionCancelled", "File transcription cancelled")
        : Text("status.recordingCancelled", "Recording cancelled"));

    private string Text(string key, string fallback) => _localize?.Invoke(key) ?? fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        if (Recording is not null) Recording.TranscriptionSaved -= OnTranscriptionSaved;
        Backup.Imported -= OnBackupImported;
        Modes.PropertyChanged -= OnModesPropertyChanged;
        if (Models is not null) Models.InstalledModelsChanged -= OnInstalledModelsChanged;
        if (CustomEndpoints is not null) CustomEndpoints.Changed -= OnCustomEndpointsChanged;
        Models?.Dispose();
        Microphone?.Dispose();
        History.Dispose();
        Recording?.Dispose();
        _lifetime.Dispose();
    }

    private async void OnBackupImported(object? sender, EventArgs e)
    {
        try
        {
            Settings.Load();
            Microphone?.Reload();
            RefreshCustomEndpointRows();
            await Task.WhenAll(Home.RefreshAsync(_lifetime.Token), History.RefreshAsync(_lifetime.Token), Vocabulary.RefreshAsync(_lifetime.Token), Modes.RefreshAsync(_lifetime.Token));
        }
        catch (Exception) { Status.Failure("backup.refresh_failed", "Backup imported, but the views could not be refreshed."); }
    }

    private bool _modesReloadRunning;
    private bool _modesReloadAgain;

    /// <summary>
    /// Refresh the page, active mode and retry choices after an editor or Local API write.
    /// Call on the UI thread. If another write arrives during a read, read once more at the end.
    /// </summary>
    public async Task ReloadModesAsync()
    {
        if (_disposed) return;
        if (_modesReloadRunning) { _modesReloadAgain = true; return; }
        _modesReloadRunning = true;
        try
        {
            do
            {
                _modesReloadAgain = false;
                await Modes.RefreshAsync(_lifetime.Token);
                if (_disposed) return;
                History.SetRetryModes(Modes.Items);
            }
            while (_modesReloadAgain);
        }
        finally { _modesReloadRunning = false; }
    }

    private async void OnTranscriptionSaved(object? sender, TranscriptionSavedEventArgs e)
    {
        try
        {
            if (_disposed) return;
            var cancellationToken = _lifetime.Token;
            await Task.WhenAll(History.ApplySavedAsync(e.TranscriptId, cancellationToken), Home.RefreshAsync(cancellationToken));
            if (Home.Status.HasError)
                Status.Failure("app.history_refresh_failed", "The transcription was saved, but the library view could not be refreshed.");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (Exception)
        {
            if (!_disposed) Status.Failure("app.history_refresh_failed", "The transcription was saved, but the library view could not be refreshed.");
        }
    }

    private PortableVocabularyReplacement[] BuildVocabularyReplacements() => Vocabulary.Items
        .Where(item => !string.IsNullOrWhiteSpace(item.Replacement))
        .Select(item => new PortableVocabularyReplacement(item.Word, item.Replacement!))
        .ToArray();

    /// <summary>
    /// The output-processing settings one transcription runs under: the user's
    /// global text-output switches plus the Mode's own flags.
    /// </summary>
    /// <remarks>
    /// Public because the Local API backend needs the SAME projection this
    /// shell's dictation path uses. It used to pass none, so the workflow fell
    /// back to <c>TranscriptionWorkflow.BuildDefaultOutputOptions</c>, which
    /// hard-codes <c>RemoveFillerWords: true</c> — /transcribe stripped filler
    /// words for a user who had turned that setting off (issue #530). Handing
    /// over this method rather than re-reading the settings keys keeps one
    /// answer per user rather than two that can drift.
    /// </remarks>
    public SpeechOutputProcessingOptions CreateOutputOptions(Mode? mode) => BuildOutputOptions(mode);

    private SpeechOutputProcessingOptions BuildOutputOptions(Mode? mode) => new(
        RemoveFillerWords: Settings.RemoveFillerWords,
        RemoveTrailingPeriod: mode?.RemoveTrailingPeriod == true,
        AppendTrailingSpace: true,
        AutocapitalizeInsert: Settings.AutocapitalizeInsert,
        Punctuation: mode?.Punctuation ?? true,
        Capitalization: mode?.Capitalization ?? true,
        ProfanityFilter: mode?.ProfanityFilter ?? false);
}
