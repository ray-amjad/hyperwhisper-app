using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using HyperWhisper.Data;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.LocalApi;
using HyperWhisper.Services.Onboarding;
using HyperWhisper.Services.OpenedFiles;
using HyperWhisper.Services.Transcription;

namespace HyperWhisper;

public partial class App : WpfApplication
{
    /// <summary>
    /// Whether this launch owes the user the first run flow. Decided ONCE in
    /// OnStartup, after the database and settings are up and before anything
    /// UI affine has happened, and read by MainWindow.Loaded.
    ///
    /// It is a snapshot, not a live read: the flow's own completion clears
    /// SettingsService.OnboardingPending, and MainWindow still has to know that
    /// this launch was a first run so it can keep LaunchMinimized from hiding the
    /// window out from under the modal.
    /// </summary>
    public static bool ShouldShowOnboarding { get; private set; }

    /// <summary>
    /// True once Windows has told us the user is logging off, restarting or
    /// shutting down.
    ///
    /// The one thing that legitimately forbids a modal dialog during teardown: a
    /// message box raised while the OS is ending the session blocks shutdown
    /// behind a prompt nobody will answer. Every OTHER close - Alt+F4, the
    /// taskbar, tray Quit - leaves the process alive and running, so a report
    /// there is both feasible and owed.
    ///
    /// WPF raises SessionEnding before it closes windows, so a handler reading
    /// this from Window.Closing sees the right answer.
    /// </summary>
    public static bool IsSessionEnding { get; private set; }

    /// <summary>
    /// Files opened with Open With or a command line, by this process or handed over by
    /// a second one. MainWindow starts it once it has loaded.
    /// </summary>
    internal static OpenedFileQueue OpenedFiles { get; } = new(busyPollInterval: TimeSpan.FromMilliseconds(250));

    private static readonly CancellationTokenSource OpenedFilesListening = new();
    private static Task? _openedFilesListener;

    public App()
    {
        // A WPF class handler, not per-window state, so it belongs here and not in
        // OnStartup: it has to be in place before ANY window is built, and it must
        // hold for every host of this assembly - including the smoke suite, which
        // constructs the real App to get App.xaml's resources but never calls Run(),
        // so OnStartup would never run for it.
        Utilities.ComboBoxWheelGuard.Install();

        // Same reasoning: every window's title-bar icon at its own DPI (#1941).
        Utilities.WindowIconDpi.Install();

        // And every window's layout turned around in Arabic and Hebrew.
        Utilities.RightToLeftLayout.Install();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        SessionEnding += (_, args) =>
        {
            IsSessionEnding = true;
            LoggingService.Info($"App: the OS is ending the session ({args.ReasonSessionEnding})");
        };

        var openedFiles = OpenedFileArguments.Resolve(e.Args, Environment.CurrentDirectory);
        if (openedFiles.Count > 0)
        {
            // Explorer starts the app in the opened file's folder. Staying there would
            // keep that folder, or its USB drive, in use for as long as the app runs.
            Environment.CurrentDirectory = AppContext.BaseDirectory;
        }

        // SINGLE-INSTANCE CHECK: Prevent duplicate instances (e.g., installer + auto-restart)
        if (!SingleInstanceGuard.TryAcquire())
        {
            SingleInstanceGuard.SignalExistingInstance();

            // This process has no window, so waiting here blocks nothing the user sees.
            // 20 s outlasts an orderly quit of the running instance (about 15 s at worst).
            var delivery = openedFiles.Count == 0
                ? OpenedFileDelivery.HandedOver
                : OpenedFileHandoff.Deliver(
                    SingleInstanceGuard.OpenedFilesPipeName,
                    openedFiles,
                    timeout: TimeSpan.FromSeconds(20),
                    SingleInstanceGuard.IsUpdating,
                    SingleInstanceGuard.TryTakeOver);

            if (delivery == OpenedFileDelivery.Failed)
            {
                // Before the message: an open message box must not keep HyperWhisper
                // from starting.
                SingleInstanceGuard.Release();
                ReportFilesNotTranscribed(openedFiles);
                AbortStartup(1);
                return;
            }

            if (delivery == OpenedFileDelivery.HandedOver)
            {
                AbortStartup(0);
                return;
            }

            LoggingService.Info("App: the previous instance closed; this process takes its place");
        }

        // The mutex is per profile, so a scratch profile boots beside the user's
        // own app. Machine-global input is a separate question with a separate
        // answer; say which one this process got, once, in its own log.
        SingleInstanceGuard.LogGlobalInputDecision();

        // CRITICAL: Register exception handlers FIRST, before any initialization,
        // so that startup crashes are logged instead of silently terminating.
        // Without this, background thread crashes and native library failures
        // cause the app to show a white screen and close with no error info.
        //
        // An Application Control block (#933) is checked first in all three: it is
        // reported once with a fixed fingerprint instead of the raw, localized
        // exception, and the user is told what blocked the app.
        DispatcherUnhandledException += (s, args) =>
        {
            // A failed render thread (#2549) repeats on every repaint: recovered once
            // by software rendering and reported once, never a dialog per repeat.
            if (TryRecoverRenderThreadFailure(args.Exception, RenderThreadFailureRecovery.Shared))
            {
                args.Handled = true;
                return;
            }

            // MainWindow is not loaded yet: the block hit while WPF built it (the
            // MainViewModel in its DataContext), so there is no app to keep running.
            // An OnStartup exit never gets here from MainWindow: AbortStartup
            // cancels the StartupUri load, so WPF does not build it at all.
            var duringStartup = MainWindow is not { IsLoaded: true };
            if (HandleApplicationControlBlock(
                    args.Exception,
                    duringStartup ? "ui_startup" : "ui_running",
                    showNotice: true))
            {
                args.Handled = true;
                if (duringStartup)
                {
                    Shutdown(1);
                }
                return;
            }

            LoggingService.Error("Unhandled UI exception", args.Exception);
            SentryService.Capture(args.Exception, "Unhandled UI exception");
            WpfMessageBox.Show(Loc.S("errors.unhandled.message", args.Exception.Message), Loc.S("errors.unhandled.title"), MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // Clean up old log files (older than 7 days) on startup
        LoggingService.CleanupOldLogs(keepDays: 7);

        LoggingService.Info("========== APPLICATION STARTING ==========");
        LoggingService.LogSystemInfo();
        LoggingService.LogHangHypotheses();

        // OPENED FILES
        // Listen before the slow part of startup: a second process started meanwhile
        // waits for this pipe. The files stay queued until MainWindow has loaded.
        OpenedFiles.Add(openedFiles);
        ListenForOpenedFiles();

        // SENTRY INITIALIZATION
        // Initialize Sentry for error tracking if user has opted in (default: true).
        // It runs BEFORE the database: the database_init catch below reports an
        // Application Control block (#933), and a report made before Initialize()
        // is dropped. The opt-in lives in settings.json, which SettingsService reads
        // with no database, so nothing here waits on the migrator's assembly.
        StartErrorReporting(
            static () => SettingsService.Instance.EnableErrorLogging,
            SentryService.Initialize);

        // DATABASE INITIALIZATION
        // Initialize database with auto-migration before any services that use it
        try
        {
            DatabaseInitializer.InitializeAsync().Wait();
        }
        catch (Exception ex)
        {
            // The migrator lives in HyperWhisper.Application.dll, which Application
            // Control can block like any other file (#933).
            if (HandleApplicationControlBlock(ex, "database_init", showNotice: true))
            {
                AbortStartup(1);
                return;
            }

            LoggingService.Error("Failed to initialize database", ex);
            WpfMessageBox.Show(Loc.S("errors.database.initFailed", ex.Message), Loc.S("errors.database.title"), MessageBoxButton.OK, MessageBoxImage.Error);
            AbortStartup(1);
            return;
        }

        // PENDING HISTORY ROWS (#1589)
        // Rows the database refused while another program held its write lock were
        // kept in pending-history.json. Write them now, before the recovery below, so
        // one left Processing by the previous session is still flipped to Failed.
        try
        {
            int saved = HistoryService.Instance.FlushPendingTranscripts();
            if (saved > 0)
            {
                LoggingService.Info($"Saved {saved} pending History row(s) on startup");
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"Failed to save pending History rows: {ex.Message}");
        }

        // ORPHANED TRANSCRIPT RECOVERY
        // Any transcript still in Processing status at startup is from a previous
        // session whose worker is long dead (crash, kill, OS restart mid-transcription).
        // Flip them to Failed with a clear reason so they stop spinning in History
        // and become retryable. See tasks/windows/phils-feedback/05-processing-audio-stuck-state.md
        try
        {
            int recovered = HistoryService.Instance.RecoverOrphanedProcessingTranscripts();
            if (recovered > 0)
            {
                LoggingService.Info($"Recovered {recovered} orphaned Processing transcript(s) on startup");
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"Failed to recover orphaned Processing transcripts: {ex.Message}");
            // Continue — recovery failure shouldn't block app startup
        }

        // INTERRUPTED DICTATIONS
        // A crash, a kill or a quit mid-recording leaves a WAV that no History row
        // names. After the two steps above, so a row an earlier try left pending is
        // found. A recording this process starts is newer than the cutoff.
        var interruptedCutoffUtc = DateTime.UtcNow;
        // ast-grep-ignore: no-discarded-task-run -- start-up runs on the UI thread, and this copies audio and can wait for a locked database; Run logs every exception
        _ = Task.Run(() => InterruptedRecordingRecovery.Run(
            InterruptedRecordingFiles.Folder, interruptedCutoffUtc, new InterruptedRecordingHistory()));

        // Observe blocked loads before any application-context classifier code runs.
        // The handler records fixed assembly metadata only and does not change control flow.
        ApplicationControlDiagnostics.Register();

        // FIRST-LAUNCH DEFAULTS
        // On fresh install, automatically register the app to start with Windows.
        // Users can disable this later in Settings > General.
        if (SettingsService.Instance.IsFirstLaunch && !AppPaths.IsAppDataRootOverridden)
        {
            LoggingService.Info("First launch detected - enabling launch at startup");
            StartupService.Instance.Enable();
        }
        else if (SettingsService.Instance.IsFirstLaunch)
        {
            LoggingService.Info("First launch detected in isolated app-data profile - skipping launch at startup registration");
        }

        // FIRST RUN ONBOARDING
        // Decide here and stash the answer: the database is initialised, settings
        // are loaded, and nothing UI affine has happened yet. MainWindow.Loaded
        // does the showing, once its own navigation has populated the device list
        // and registered the hotkeys the flow reads.
        //
        // Unlike the block above, this is NOT gated on the app-data override: an
        // isolated profile is the mechanism that produces a fresh
        // OnboardingPending == true, and onboarding writes nothing outside
        // AppDataRoot. See OnboardingLaunchPolicy for the whole rule.
        ShouldShowOnboarding = OnboardingLaunchPolicy.ShouldShowOnboarding();
        if (ShouldShowOnboarding)
        {
            LoggingService.Info("Onboarding pending - the first run flow will be shown once the main window has loaded");
        }

        // THEME INITIALIZATION
        // Apply the user's preferred theme (or system theme if set to System mode)
        // Must be done after SettingsService is accessible but before UI is shown
        ThemeService.Instance.Initialize();

        // AUTO-UPDATE INITIALIZATION
        // Initialize NetSparkle update service after settings are loaded
        // Will only start background checking if user has enabled it
        UpdateService.Initialize();

        // AUTO-DELETE INITIALIZATION
        // Initialize auto-delete cleanup service after database is ready
        // Will periodically clean up old transcripts if user has enabled it
        try
        {
            AutoDeleteService.Instance.Initialize();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"Failed to initialize auto-delete service: {ex.Message}");
            // Continue - auto-delete failure shouldn't block app startup
        }

        // LICENSE INITIALIZATION
        // Load stored license from cache (validates against server if cache expired)
        // Fire-and-forget to avoid blocking UI thread - license will validate in background
        // Using Task.Run to avoid deadlock from .Wait() on UI thread
        // ast-grep-ignore: no-discarded-task-run -- the caller is on the UI thread, so a blocking wait here deadlocks (see the comment above)
        _ = Task.Run(async () =>
        {
            try
            {
                await LicenseManager.Instance.LoadStoredLicenseAsync();
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"Failed to load stored license: {ex.Message}");
                // Continue with trial mode - don't block app startup
            }
        });

        // MODEL DOWNLOAD LEFTOVERS
        // A kill, crash or power loss mid-download left that model's partial
        // file or folder in Models for good; remove it now (#1599).
        // A download awaits ModelDownloadLeftovers.WhenSwept, so it never races the
        // sweep. StartSweep runs off the UI thread and logs every exception.
        _ = ModelDownloadLeftovers.StartSweep(DateTime.UtcNow);

        // MUFFLE VOLUME RECOVERY
        // A crash or kill mid-muffle leaves other apps' volumes lowered, and Windows
        // remembers them per app. Put back what the restore journal still lists.
        // ast-grep-ignore: no-discarded-task-run -- device enumeration must stay off the UI thread; the method logs every exception
        _ = Task.Run(AudioEnvironmentService.Instance.RecoverMuffleVolumesFromEarlierRun);

        // LOCAL API SERVER
        // Off by default. When the user has enabled it via Settings → Local API,
        // bring up the loopback HTTP host so MCP/cURL scripts can talk to the
        // app immediately on launch.
        try
        {
            var whisperModels = new WhisperModelService();
            var parakeetModels = new ParakeetModelService();
            var localLlmModels = new LocalLlmModelService();
            var modelLibrary = new ModelLibraryManager(
                whisperModels,
                parakeetModels,
                localLlmModels,
                ApiKeyService.Instance,
                CloudProviderHealthService.Instance);

            // A Quit that outran a request, or a hard kill, left that request's
            // decoded upload or snapshot in %TEMP%; remove it now (#1476).
            var scratchSweepCutoffUtc = DateTime.UtcNow;
            // ast-grep-ignore: no-discarded-task-run -- start-up runs on the UI thread and %TEMP% can hold many files; the sweep catches its own IO errors and the catch inside the lambda logs anything else
            _ = Task.Run(() =>
            {
                try { LocalApiScratchFiles.SweepLeftovers(scratchSweepCutoffUtc); }
                catch (Exception ex) { LoggingService.Warn($"LocalAPI scratch sweep failed: {ex.Message}"); }
            });

            // Phase 3: hand the API server the same orchestrator + local
            // provider that `MainViewModel` consumes via
            // <see cref="TranscriptionRuntime"/>. The shared local provider
            // is the one the GUI calls `InitializeAsync(modelPath)` on, so
            // once the user opens HyperWhisper and a model loads, the API
            // server sees `IsAvailable == true` on the same instance and
            // `POST /transcribe` against a local Mode succeeds.
            LocalApiServer.Instance.Configure(
                modelLibrary,
                whisperModels,
                parakeetModels,
                localLlmModels,
                CloudProviderHealthService.Instance,
                ApiKeyService.Instance,
                TranscriptionRuntime.Orchestrator,
                TranscriptionRuntime.LocalProvider,
                TranscriptionRuntime.ParakeetProvider);

            if (SettingsService.Instance.LocalApiServerEnabled)
            {
                LocalApiServer.Instance.Start();
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"Failed to initialize Local API server: {ex.Message}");
            // Continue — Local API failures must not block app startup.
        }
    }

    private void ListenForOpenedFiles()
    {
        var pipeName = SingleInstanceGuard.OpenedFilesPipeName;
        _openedFilesListener = Task.Run(() => OpenedFileHandoff.ListenAsync(
            pipeName,
            receive: paths =>
            {
                // Kept here, not on the UI thread: startup can block that for seconds,
                // and a quit could come before it. Whatever is kept and never starts is
                // reported in OnExit.
                if (!OpenedFiles.Add(paths))
                    return false;

                Dispatcher.BeginInvoke(OpenedFiles.Start);
                return true;
            },
            clientTimeout: TimeSpan.FromSeconds(5),
            OpenedFilesListening.Token));
    }

    /// <summary>
    /// Takes no more opened files and drops the ones that have not started. Every quit
    /// path calls it before it ends the running job; calling it twice is harmless.
    /// </summary>
    internal static void StopOpenedFiles()
    {
        OpenedFilesListening.Cancel();
        OpenedFiles.Stop();
    }

    /// <summary>
    /// Tells the user which opened files HyperWhisper did not transcribe. Needs nothing
    /// from startup: the texts follow the Windows language.
    /// </summary>
    private static void ReportFilesNotTranscribed(IReadOnlyList<string> paths)
    {
        // A message box would hold up the shutdown. See IsSessionEnding.
        if (paths.Count == 0 || IsSessionEnding)
            return;

        WpfMessageBox.Show(
            BuildFilesNotTranscribedMessage(paths),
            Loc.S("errors.unhandled.title"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    /// <summary>The message, with the first ten file names.</summary>
    internal static string BuildFilesNotTranscribedMessage(IReadOnlyList<string> paths)
    {
        var names = paths.Take(10).Select(path => System.IO.Path.GetFileName(path));
        if (paths.Count > 10)
            names = names.Append("...");

        return $"{Loc.S("errors.openedFilesNotTranscribed")}\n\n{string.Join("\n", names)}";
    }

    /// <summary>
    /// Ends the launch from inside OnStartup with <paramref name="exitCode"/>, and
    /// keeps WPF from building MainWindow on the way out (#1588).
    /// </summary>
    /// <remarks>
    /// Shutdown alone does not stop the launch. It only queues the shutdown, and
    /// when OnStartup returns WPF goes on to load StartupUri (App.xaml) at once:
    /// MainWindow and the MainViewModel in its DataContext, against whatever made
    /// OnStartup give up (a broken database), which raised a second, raw error box.
    /// StartupUri cannot be cleared (its setter refuses null), but WPF raises
    /// Navigating for it first and honours Cancel, so cancelling that one
    /// navigation is the whole fix. A launch that does not abort is untouched.
    /// </remarks>
    private void AbortStartup(int exitCode)
    {
        CancelStartupUriNavigation();
        Shutdown(exitCode);
    }

    /// <summary>
    /// Cancels the next navigation this Application raises, which during
    /// OnStartup is the StartupUri load, then stops listening. Split from
    /// <see cref="AbortStartup"/> so the smoke suite can prove it without
    /// shutting its own Application down.
    /// </summary>
    internal void CancelStartupUriNavigation()
    {
        Navigating += CancelOnce;

        void CancelOnce(object sender, System.Windows.Navigation.NavigatingCancelEventArgs args)
        {
            Navigating -= CancelOnce;
            args.Cancel = true;
            LoggingService.Info($"App: startup aborted, so the StartupUri load ({args.Uri}) is cancelled");
        }
    }

    internal static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs args)
    {
        try
        {
            if (args.ExceptionObject is not Exception ex
                || HandleApplicationControlBlock(ex, "non_ui_unhandled", showNotice: args.IsTerminating))
            {
                return;
            }

            LoggingService.Error($"Unhandled non-UI exception (IsTerminating={args.IsTerminating})", ex);
            SentryService.Capture(ex, "Unhandled non-UI exception");
        }
        finally
        {
            // A terminating block also takes this path. ProcessExit need not run.
            if (args.IsTerminating) SentryService.FlushBeforeTermination();
            LoggingService.Flush();
        }
    }

    internal static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        // This fires on the finalizer thread. Never show a dialog here.
        if (!HandleApplicationControlBlock(args.Exception, "unobserved_task", showNotice: false))
        {
            LoggingService.Error("Unobserved task exception", args.Exception);
            SentryService.Capture(args.Exception, "Unobserved task exception");
        }
        args.SetObserved();
    }

    /// <summary>
    /// Starts Sentry when, and only when, the user has opted into error reporting.
    /// Returns whether <paramref name="initialize"/> was called.
    /// </summary>
    internal static bool StartErrorReporting(Func<bool> isOptedIn, Action initialize)
    {
        if (!isOptedIn())
        {
            LoggingService.Info("Sentry error logging disabled by user preference");
            return false;
        }

        initialize();
        LoggingService.Info("Sentry error logging enabled");
        return true;
    }

    private static int _applicationControlNoticeShown;

    /// <summary>
    /// The dispatcher handler's render thread branch (#2549), apart so the smoke
    /// tests can drive it: OnStartup, which subscribes the handler, never runs there.
    /// </summary>
    internal bool TryRecoverRenderThreadFailure(Exception? exception, RenderThreadFailureRecovery recovery) =>
        recovery.TryHandle(
            exception,
            MainWindow is not { IsLoaded: true } ? "ui_startup" : "ui_running",
            SwitchToSoftwareRendering,
            RenderThreadFailureRecovery.SendReport);

    /// <summary>
    /// Moves the whole process to software rendering after the GPU render thread
    /// failed: the process default covers windows and popups built from now on, and
    /// each open window's composition target is switched in place.
    /// </summary>
    private static void SwitchToSoftwareRendering()
    {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        foreach (Window window in Current.Windows)
        {
            try
            {
                // By handle, not FromVisual: a window whose handle exists but that
                // was never shown has no root visual yet, and still renders later.
                var handle = new WindowInteropHelper(window).Handle;
                if (handle != IntPtr.Zero
                    && HwndSource.FromHwnd(handle) is { CompositionTarget: { } target })
                {
                    target.RenderMode = RenderMode.SoftwareOnly;
                }
            }
            catch (Exception ex)
            {
                // One window that cannot switch must not keep the others on the GPU.
                LoggingService.Warn(
                    $"App: software rendering switch failed for a window (exception_type={ex.GetType().Name})");
            }
        }
    }

    /// <summary>
    /// Reports and explains an Application Control block (#933). Returns false, and
    /// does nothing, when <paramref name="exception"/> is not one.
    /// </summary>
    /// <remarks>
    /// Nothing on this path may need the blocked binary: it names no type from
    /// HyperWhisper.SharedCore or the native core, and the string lookup falls back
    /// to English when the catalog itself cannot be read.
    /// </remarks>
    private static bool HandleApplicationControlBlock(Exception? exception, string stage, bool showNotice)
    {
        try
        {
            if (!ApplicationControlDiagnostics.TryReportBlock(
                    exception, stage, ApplicationControlDiagnostics.SendBlockReport))
            {
                return false;
            }

            // One notice per process: a blocked file fails again on every attempt.
            if (!showNotice
                || IsSessionEnding
                || Interlocked.Exchange(ref _applicationControlNoticeShown, 1) != 0)
            {
                return true;
            }

            var (title, message) = ApplicationControlDiagnostics.BuildBlockedNotice(
                ApplicationControlDiagnostics.DescribeBlockedAssembly(exception!),
                static key => Loc.S(key));
            WpfMessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }
        catch (Exception handlerException)
        {
            // The handler must not become the next unhandled exception. Saying it was
            // handled keeps the generic path from reporting the raw exception again.
            LoggingService.Error(
                $"App: Application Control notice failed (exception_type={handlerException.GetType().Name})");
            return ApplicationControlDiagnostics.IsApplicationControlBlock(exception);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // For the quit paths that skip MainWindow.ShutdownAsync.
        StopOpenedFiles();

        // Stop the loopback HTTP host so the discovery file gets removed and
        // the port frees up cleanly. The shared orchestrator + local provider
        // owned by TranscriptionRuntime are disposed implicitly by process exit.
        try { LocalApiServer.Instance.Shutdown(); } catch { /* best-effort on shutdown */ }

        // The Whisper worker leaves with this process (stdin EOF); say so now,
        // while the log can still be written (#1932).
        try { TranscriptionRuntime.LocalProvider.LogWorkerAtAppExit(); } catch { /* best-effort on shutdown */ }

        // Quit paths that skip MainWindow.ShutdownAsync (an update restart, a
        // session end) still cancel running model downloads so each deletes its
        // partial if it gets the chance; start-up sweeps the rest (#1599). No wait:
        // a download's progress handler can need this UI thread.
        _ = ModelDownloadService.Instance.CancelAllAsync(TimeSpan.Zero);

        // A muffle still running on a quit path that skipped the view model's
        // restore must put the other apps' volumes back before the process ends.
        // The teardown runs on the thread pool, so this wait cannot deadlock.
        AudioEnvironmentService.Instance.ShutdownMuffle(TimeSpan.FromSeconds(3));

        // History rows the database refused this session (#1589) get one last try, so
        // a row whose pending-history.json write also failed is not lost with the
        // process. On the thread pool with a short wait: a still-held lock would block
        // the full 30 s busy timeout, and a killed write rolls back (the file keeps the rows).
        // A row whose insert is still waiting is not lost either: it was written ahead to
        // pending-history.json before the insert began, and the next launch saves it.
        try
        {
            var flush = Task.Run(() => HistoryService.Instance.FlushPendingTranscripts());
            if (!flush.Wait(TimeSpan.FromSeconds(5)))
                LoggingService.Warn("App: pending History rows not saved at exit (database still busy)");
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"App: pending History flush at exit failed: {ex.Message}");
        }

        // Opened files this instance had taken and never started. Everything is saved by
        // now, and the mutex is still held, so no other instance starts beside the message.
        ReportFilesNotTranscribed(OpenedFiles.Dropped);

        // Release single-instance mutex
        SingleInstanceGuard.Release();

        // Clean up theme service event subscriptions
        ThemeService.Instance.Shutdown();

        // Clean up update service
        UpdateService.Shutdown();

        // Clean up auto-delete service
        AutoDeleteService.Instance.Shutdown();

        // Clean up sound effects service
        SoundEffectsService.Shutdown();

        try { PostProcessingService.ShutdownLocalLlm(); }
        catch (Exception ex) { LoggingService.Warn($"App: Local LLM shutdown failed ({ex.GetType().Name})"); }

        // Mark any in-flight local-LLM GPU load as cleanly exited so a normal quit
        // mid-load is not misread as a native CUDA crash (which would needlessly
        // pin that model to CPU and emit a misattributing Sentry event) on the next
        // launch. Only a hard process death leaves the in-flight flag set.
        LocalLlmService.ClearInFlightGpuLoads();

        // base.OnExit raises the Exit event — the update path's exit-time
        // installer launch (UpdateService.StartInstallerProcess) runs there, so
        // it MUST precede the Sentry flush or anything that launch captures
        // (UAC decline, ShellExecute failure) is dropped. The flush (~2s) racing
        // the installer's multi-second Inno extraction is an accepted small
        // window, and only exists on the update path.
        base.OnExit(e);

        // Flush and shutdown Sentry to ensure all pending events are sent
        SentryService.Shutdown();

        LoggingService.Info("========== APPLICATION EXITING ==========");

        // The log is written by a background thread (#985); put its last lines on
        // disk now rather than trusting process exit to run its handler.
        LoggingService.Flush();
    }
}
