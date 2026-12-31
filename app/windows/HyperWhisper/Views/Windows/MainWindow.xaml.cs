using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.AppShell;
using HyperWhisper.Services.FileJobs;
using HyperWhisper.Services.Onboarding;
using HyperWhisper.Services.Platform;
using HyperWhisper.Utilities;
using HyperWhisper.ViewModels;
using HyperWhisper.Views.Pages;
using HyperWhisper.Views.Pages.Settings;
using WinForms = System.Windows.Forms;

namespace HyperWhisper.Views.Windows;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private RecordingOverlayWindow? _recordingOverlay;
    private FileTranscriptionProgressWindow? _fileProgressWindow;
    private ErrorToastWindow? _errorToast;
    private ModeChangeToastWindow? _modeToast;
    private System.Windows.Forms.NotifyIcon? _notifyIcon;
    private TrayStatusIcon? _trayStatusIcon;
    private System.Windows.Forms.ToolStripMenuItem? _recordingMenu;
    private System.Windows.Forms.ToolStripMenuItem? _microphoneMenu;
    private System.Windows.Forms.ToolStripMenuItem? _modeMenu;
    private System.Windows.Forms.ToolStripMenuItem? _fileTranscriptionMenu;
    private System.Windows.Forms.ToolStripMenuItem? _checkForUpdatesMenu;
    private System.Windows.Forms.ToolStripMenuItem? _runSetupAgainMenu;
    private bool _isCheckingForUpdatesFromTray;
    private bool _shutdownStarted;

    /// <summary>
    /// True for exactly as long as the onboarding window is up. The tray is built
    /// in this constructor, i.e. BEFORE the modal ever opens, so its recording
    /// items are clickable behind it; this is what keeps a competing recording
    /// from being started from there.
    ///
    /// It READS <see cref="OnboardingSession"/> rather than keeping a field of its
    /// own. The recording entry points in MainViewModel need the same fact, and a
    /// window-private copy of it is exactly how the global hotkey path came to
    /// have no guard at all.
    /// </summary>
    private static bool IsOnboardingOpen => OnboardingSession.IsActive;

    public MainWindow()
    {
        InitializeComponent();

        // 1000 x 680 does not fit a 1080p work area at 150% or 175%; the window is
        // shrunk to fit and the page scrolls (issue #1500).
        WindowWorkAreaFit.Attach(this);

        _viewModel = (MainViewModel)DataContext;
        _viewModel.RestoreLastPage();
        _viewModel.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(MainViewModel.CurrentPage)) NavigateToPage(_viewModel.CurrentPage, _viewModel.TakePendingSettingsSection()); };

        // The nav rail is its own control now (issue #570); it reports the credits
        // call to action rather than navigating, because navigation lives here.
        Sidebar.CloudCreditsRequested += CloudCreditsSidebar_Click;

        // No back UI, so the journal would only keep every visited page alive (issue #977).
        FrameJournal.KeepNoBackStack(ContentFrame);

        // RECORDING OVERLAY EVENTS
        // Show/hide overlay based on ViewModel state and ShowRecordingWindow setting
        _viewModel.ShowOverlayRequested += (s, e) => Dispatcher.Invoke(() =>
        {
            // Only show overlay if ShowRecordingWindow setting is enabled
            if (SettingsService.Instance.ShowRecordingWindow)
            {
                EnsureOverlayCreated();
                _recordingOverlay!.SetModeName(_viewModel.CurrentMode?.Name ?? "Default");
                _recordingOverlay.ShowRecording();
            }
        });
        _viewModel.HideOverlayRequested += (s, e) => Dispatcher.Invoke(() => _recordingOverlay?.Hide());
        _viewModel.HideOverlayAfterHoldRequested += (s, hold) => Dispatcher.Invoke(() => _recordingOverlay?.HideAfter(hold));
        _viewModel.ShowTranscribingRequested += (s, e) => Dispatcher.Invoke(() =>
        {
            // Show transcribing state even if recording window was hidden
            // (feedback is still useful during processing)
            if (SettingsService.Instance.ShowRecordingWindow)
            {
                _recordingOverlay?.ShowTranscribing();
            }
        });
        _viewModel.ShowSuccessRequested += (s, e) => Dispatcher.Invoke(() =>
        {
            if (SettingsService.Instance.ShowRecordingWindow)
            {
                _recordingOverlay?.ShowSuccess();
            }
        });
        _viewModel.ShowCopiedRequested += (s, e) => Dispatcher.Invoke(() =>
        {
            if (SettingsService.Instance.ShowRecordingWindow)
            {
                _recordingOverlay?.ShowCopied();
            }
        });
        _viewModel.ShowRetryRequested += (s, e) => Dispatcher.Invoke(() =>
        {
            if (SettingsService.Instance.ShowRecordingWindow)
            {
                _recordingOverlay?.ShowRetry();
            }
        });
        _viewModel.PickRetryModeRequested += (s, modes) => Dispatcher.Invoke(() =>
            _recordingOverlay?.PickRetryMode(modes, mode => _ = _viewModel.RetryPendingRecordingAsync(mode)));
        _viewModel.ShowStatusRequested += (s, msg) => Dispatcher.Invoke(() =>
        {
            if (SettingsService.Instance.ShowRecordingWindow)
            {
                _recordingOverlay?.ShowStatus(msg);
            }
        });
        _viewModel.AudioLevelChanged += (s, level) => Dispatcher.Invoke(() => _recordingOverlay?.UpdateAudioLevel(level));

        // "No sound from {mic}" (#2411). BeginInvoke, never Invoke: the watcher raises
        // this on a capture or timer thread while holding its publish order, and the
        // UI thread itself starts and stops the watcher, so a blocking hop could deadlock.
        _viewModel.MicSilenceWarningChanged += (s, text) =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() => _recordingOverlay?.SetMicSilenceWarning(text));
        };

        // CANCEL CONFIRMATION EVENTS
        // Wire up ViewModel cancel confirmation requests to overlay UI
        _viewModel.ShowCancelConfirmationRequested += (s, e) => Dispatcher.Invoke(() => _recordingOverlay?.ShowCancelConfirmation());
        _viewModel.HideCancelConfirmationRequested += (s, e) => Dispatcher.Invoke(() => _recordingOverlay?.HideCancelConfirmation());

        // ERROR TOAST EVENTS
        // Show error toast when recording/transcription errors occur (matches macOS InlineErrorToast)
        _viewModel.ShowErrorToastRequested += (s, args) => Dispatcher.Invoke(() => ShowErrorToast(args));

        // MODE CHANGE TOAST EVENTS
        // Show pill toast when user cycles modes via shortcut during recording (matches macOS ModeChangeToast)
        _viewModel.ShowModeToastRequested += (s, modeName) => Dispatcher.Invoke(() => ShowModeToast(modeName));

        // FILE TRANSCRIPTION PROGRESS EVENTS
        // Wire up ViewModel file progress requests to progress window
        _viewModel.ShowFileProgressRequested += (s, args) => Dispatcher.Invoke(() =>
        {
            EnsureFileProgressWindowCreated();
            _fileProgressWindow!.ShowProgress(args.FileName, args.OnCancel);
        });
        _viewModel.HideFileProgressRequested += (s, e) => Dispatcher.Invoke(() =>
        {
            _fileProgressWindow?.Dismiss();
        });
        _viewModel.UpdateFileProgressRequested += (s, progress) => Dispatcher.Invoke(() =>
        {
            // The window picks the duration: a slow ramp only while transcribing (#1911, #1924)
            _fileProgressWindow?.AnimateStep(progress);
        });
        FileJobGate.Shared.ConfirmReplace = FileJobBusyWindow.AskAsync;

        InitializeSystemTray();
        LicenseManager.Instance.LicenseStatusChanged += OnLicenseStatusChanged;

        // SINGLE-INSTANCE: Listen for broadcast from a second instance trying to launch
        SourceInitialized += (s, e) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(SingleInstanceWndProc);
            if (source?.CompositionTarget != null)
            {
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
            }

            ApplyMacStyleWindowBackdrop();
        };

        // STARTUP BEHAVIOR
        // If LaunchMinimized is enabled, hide the window after initialization
        Loaded += async (s, e) =>
        {
            try
            {
                await _viewModel.OnNavigatedToAsync();
            }
            finally
            {
                // Free idle local models when Windows reports low memory (macOS
                // memory-pressure parity). Stopped in CleanupAsync. Started even if
                // OnNavigatedToAsync throws, but never once shutdown has begun (the
                // window can be closed during that await, and CleanupAsync would
                // already have run its stop); StartLowMemoryMonitor also checks.
                if (!_shutdownStarted)
                {
                    _viewModel.StartLowMemoryMonitor();
                }
            }
            NavigateToPage(_viewModel.CurrentPage);

            UpdateSidebarLicenseState();
            ThemeService.Instance.ThemeChanged += OnThemeChanged;
            ApplyMacStyleWindowBackdrop();

            // FIRST RUN ONBOARDING
            // Resolved here, and deliberately in this position:
            //   * AFTER OnNavigatedToAsync, because that is what populates
            //     AudioDevices and registers the global hotkeys. The Microphone
            //     step reads the first and the Permissions step's shortcut row
            //     reads the second, and KeyboardShortcutService needs this window
            //     to own an HWND or the row reports Unknown forever.
            //   * BEFORE the LaunchMinimized hide, mirroring the macOS ordering
            //     comment at hyperwhisperApp.swift:845-847. Hiding first would
            //     leave a first run user with LaunchMinimized on staring at an
            //     ownerless modal over an empty desktop.
            if (App.ShouldShowOnboarding)
            {
                ShowOnboarding();
            }

            // Hide window if LaunchMinimized is enabled
            if (SettingsService.Instance.LaunchMinimized && !App.ShouldShowOnboarding)
            {
                Hide();
                _notifyIcon?.ShowBalloonTip(2000, "HyperWhisper", $"Running in background. Press {_viewModel.HotkeyText} to record.", System.Windows.Forms.ToolTipIcon.Info);
                LoggingService.Info("MainWindow: Started minimized to system tray");
            }

            // OPENED FILES (Open With, command line)
            // Last: the selected Mode is restored, and first run onboarding, which is
            // modal above, has closed.
            App.OpenedFiles.Configure(
                canStart: () => _viewModel.CanStartOpenedFile,
                transcribe: _viewModel.TranscribeOpenedFileAsync);
        };

        // FOREGROUND KEEPALIVE
        // Run a periodic /warmup ping while the app is the active window so
        // the pooled HTTP/2 connection to HyperWhisper Cloud stays warm
        // across long idle gaps. Pause when the app loses focus to avoid
        // background traffic. Note: WPF's Deactivated also fires when an
        // in-app sub-window (e.g., Settings) takes focus — acceptable, the
        // ticker just resumes on the next Activated.
        Activated += (s, e) => _viewModel.StartCloudKeepalive();
        Deactivated += (s, e) => _viewModel.StopCloudKeepalive();

        // WINDOW CLOSING BEHAVIOR
        // Respects MinimizeToTray setting:
        // - When enabled: Cancel close and hide to system tray
        // - When disabled: Allow window to close and exit the application
        Closing += async (s, e) =>
        {
            if (_shutdownStarted)
                return;

            if (SettingsService.Instance.MinimizeToTray && !UpdateService.IsUpdateShutdownRequested)
            {
                // Minimize to tray instead of closing
                e.Cancel = true;
                Hide();
                _notifyIcon?.ShowBalloonTip(2000, "HyperWhisper", $"Running in background. Press {_viewModel.HotkeyText} to record.", System.Windows.Forms.ToolTipIcon.Info);
                return;
            }

            e.Cancel = true;
            await ShutdownAsync();
        };
    }

    private async Task ShutdownAsync()
    {
        if (_shutdownStarted)
            return;

        _shutdownStarted = true;

        // Before CleanupAsync ends the running file job, or the next one would start.
        App.StopOpenedFiles();
        FileJobGate.Shared.Stop();

        try
        {
            // A model download the app exits under never deletes its partial
            // file (#1599): cancel it and give it a moment to clean up.
            await ModelDownloadService.Instance.CancelAllAsync(TimeSpan.FromSeconds(3));
            await _viewModel.CleanupAsync();
            _recordingOverlay?.Close();
            _fileProgressWindow?.Close();
            _modeToast?.Close();
            _notifyIcon?.Dispose();
            _trayStatusIcon?.Dispose();
            LicenseManager.Instance.LicenseStatusChanged -= OnLicenseStatusChanged;
            ThemeService.Instance.ThemeChanged -= OnThemeChanged;
        }
        catch (Exception ex)
        {
            LoggingService.Error("MainWindow: Shutdown cleanup failed", ex);
        }
        finally
        {
            WpfApplication.Current.Shutdown();
        }
    }

    private async void QuitFromTrayAsync(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            await ShutdownAsync();
            return;
        }

        var shutdownTask = await Dispatcher.InvokeAsync(ShutdownAsync);
        await shutdownTask;
    }

    private void ApplyMacStyleWindowBackdrop() => WindowBackdrop.ApplyMacStyle(this, nameof(MainWindow));

    private void OnThemeChanged(object? sender, bool isDarkMode) => Dispatcher.Invoke(ApplyMacStyleWindowBackdrop);

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void NavigateToPage(MainViewModel.NavigationPage page, string? settingsSection = null)
    {
        Page? p = page switch
        {
            MainViewModel.NavigationPage.Home => new HomePage(),
            MainViewModel.NavigationPage.Modes => new ModesPage(),
            MainViewModel.NavigationPage.Vocabulary => new VocabularyPage(),
            MainViewModel.NavigationPage.ModelLibrary => new ModelsSettingsPage(),
            MainViewModel.NavigationPage.History => new HistoryPage(),
            MainViewModel.NavigationPage.Settings => string.IsNullOrWhiteSpace(settingsSection) ? new SettingsPage() : new SettingsPage(settingsSection),
            _ => new HomePage()
        };
        if (p is HomePage) p.DataContext = _viewModel;
        ContentFrame.Navigate(p);
    }

    private void OnLicenseStatusChanged(object? sender, EventArgs e)
        => Dispatcher.Invoke(UpdateSidebarLicenseState);

    private void UpdateSidebarLicenseState()
    {
        var isLicensed = LicenseManager.Instance.LicenseStatus == LicenseStatus.Active;
        Sidebar.LicensedSidebarCard.Visibility = isLicensed ? Visibility.Visible : Visibility.Collapsed;
        Sidebar.CloudSidebarActions.Visibility = isLicensed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CloudCreditsSidebar_Click(object? sender, EventArgs e)
    {
        // Open the combined Cloud account / credits + license activation panel.
        NavigateToSettingsSection("License");
    }

    // One navigation, not two: the CurrentPage change carries the section (#637).
    public void NavigateToSettingsSection(string sectionTag) => _viewModel.OpenSettingsSection(sectionTag);

    /// <summary>
    /// Creates the recording overlay window if it doesn't exist and wires up all events.
    /// Consolidates overlay creation to ensure event handlers are only attached once.
    ///
    /// EVENT FLOW FOR CANCEL:
    /// 1. User presses Escape -> RecordingOverlayWindow.EscapePressed
    /// 2. MainWindow routes to ViewModel.HandleCancelRequestCommand
    /// 3. ViewModel checks duration:
    ///    - < 15s: Cancels immediately, fires HideOverlayRequested
    ///    - >= 15s: Shows confirmation, fires ShowCancelConfirmationRequested
    /// 4. If confirmation shown:
    ///    - User presses Escape/No: CancelDismissed -> ViewModel.HandleCancelRequest (dismisses)
    ///    - User presses Enter/Yes: CancelConfirmed -> ViewModel.ConfirmCancelRecordingCommand
    /// </summary>
    private void EnsureOverlayCreated()
    {
        if (_recordingOverlay != null) return;

        _recordingOverlay = new RecordingOverlayWindow();

        // STOP BUTTON: Stop recording and transcribe
        _recordingOverlay.StopClicked += async (s, e) =>
            await _viewModel.StopRecordingAndTranscribeCommand.ExecuteAsync(null);

        // ESCAPE KEY: Trigger cancel flow (may show confirmation if > 15s)
        _recordingOverlay.EscapePressed += async (s, e) =>
            await _viewModel.HandleCancelRequestCommand.ExecuteAsync(null);

        // COPY / CLOSE: the bar stays while its text was not pasted
        _recordingOverlay.CopyRequested += (s, e) =>
        {
            if (_viewModel.CopyUndeliveredText()) _recordingOverlay.ConfirmCopied();
        };
        _recordingOverlay.CloseRequested += (s, e) => _viewModel.CloseUndeliveredText();

        // RETRY / CLOSE: the recording could not be read
        _recordingOverlay.RetryRequested += async (s, e) => await _viewModel.RetryPendingRecordingAsync();
        _recordingOverlay.CloseRetryRequested += (s, e) => _viewModel.ClosePendingRetry();

        // CANCEL CONFIRMED: User clicked Yes or pressed Enter on confirmation
        _recordingOverlay.CancelConfirmed += async (s, e) =>
            await _viewModel.ConfirmCancelRecordingCommand.ExecuteAsync(null);

        // CANCEL DISMISSED: User clicked No or pressed Escape on confirmation
        // This triggers HandleCancelRequest again, which sees ShowingCancelConfirmation=true
        // and dismisses the confirmation (resumes recording)
        _recordingOverlay.CancelDismissed += async (s, e) =>
            await _viewModel.HandleCancelRequestCommand.ExecuteAsync(null);
    }

    private void EnsureFileProgressWindowCreated()
    {
        if (_fileProgressWindow != null) return;
        _fileProgressWindow = new FileTranscriptionProgressWindow();
    }

    /// <summary>
    /// Shows an error toast notification above the recording dialog.
    /// Matches macOS InlineErrorToast: pill-shaped, auto-dismissing with countdown.
    /// </summary>
    private void ShowErrorToast(ErrorToastEventArgs args)
    {
        // Dismiss any existing toast first
        _errorToast?.DismissImmediately();

        _errorToast = new ErrorToastWindow();
        _errorToast.SettingsRequested += (s, e) =>
        {
            if (args.OpenMicrophonePrivacy)
            {
                // Before Show(): raising the main window would cover the Settings page.
                MicrophonePrivacyService.OpenPrivacySettings();
                return;
            }

            Show();
            // Activate() leaves a minimized window in the taskbar. RestoreWindow, not
            // WindowState = Normal, so one minimized from maximized comes back maximized.
            if (WindowState == WindowState.Minimized)
            {
                SystemCommands.RestoreWindow(this);
            }
            Activate();

            // Credential errors route to the Model Library with the API keys modal auto-opened
            // (mirrors macOS AppState.navigateToModelLibraryAPIKeys).
            if (args.OpenApiKeysManager)
            {
                _viewModel.ShouldOpenModelLibraryApiKeys = true;
                _viewModel.CurrentPage = MainViewModel.NavigationPage.ModelLibrary;
                NavigateToPage(MainViewModel.NavigationPage.ModelLibrary);
                return;
            }

            if (args.SettingsSection == "Models")
            {
                _viewModel.CurrentPage = MainViewModel.NavigationPage.ModelLibrary;
                NavigateToPage(MainViewModel.NavigationPage.ModelLibrary);
                return;
            }

            // Show main window and navigate to settings
            NavigateToSettingsSection(args.SettingsSection ?? "General");
        };
        _errorToast.Dismissed += (s, e) =>
        {
            _errorToast = null;
        };

        _errorToast.ShowError(args.Message, args.ShowSettingsButton, guidanceText: args.GuidanceText, settingsButtonText: args.SettingsButtonText);
    }

    /// <summary>
    /// Shows a mode change toast notification above the recording dialog.
    /// Matches macOS ModeChangeToast: pill-shaped, auto-dismissing after 2 seconds.
    /// </summary>
    private void ShowModeToast(string modeName)
    {
        _modeToast?.DismissImmediately();
        _modeToast = new ModeChangeToastWindow();
        _modeToast.Dismissed += (s, e) => { _modeToast = null; };
        _modeToast.ShowMode(modeName);
    }

    // =========================================================================
    // FIRST RUN ONBOARDING
    // =========================================================================

    /// <summary>
    /// Builds the live flow, shows the onboarding window modally over this one,
    /// and releases everything it owns when it closes.
    ///
    /// Modal on purpose: the window is the port of a macOS sheet, and the flow
    /// stages writes against the same default Mode, credential store and input
    /// device the main window is showing. Two of them open at once would be two
    /// editors of one row.
    ///
    /// The delivery gate is raised for the whole lifetime of the window. The Try
    /// It step drives its own recorder and renders inline, so it never reaches a
    /// sink by itself; the gate is the backstop for the GLOBAL hotkey, which
    /// stays live behind the modal and would otherwise paste a test sentence into
    /// whatever the user had focused.
    /// </summary>
    private void ShowOnboarding()
    {
        if (IsOnboardingOpen)
            return;

        // NEVER OVER A DICTATION THAT IS ALREADY RUNNING.
        //
        // SetActive(true) below raises the text-delivery gate, and a
        // transcription that completes after that lands on
        // SmartPasteResult.Failed: SmartPasteService returns Failed before any
        // clipboard write, and the batch arm is an empty `case Failed: break;`. The user's
        // sentence reaches no application, no clipboard and no overlay, and the
        // tray's Stop item is disabled the moment the window appears, so the
        // hotkey is the only way out.
        //
        // The check belongs HERE rather than on the tray item, because it is the
        // gate-raising that does the damage: the startup path cannot hit it (no
        // dictation exists yet) and any future caller inherits it.
        if (_viewModel.HasDictationInFlight)
        {
            LoggingService.Info("MainWindow: Refused to open onboarding over an in-flight dictation");
            ShowErrorToast(new ErrorToastEventArgs(
                Loc.S("onboarding.menu.runAgain.busy"),
                showSettingsButton: false));
            return;
        }

        OnboardingLiveDependencies.LiveOnboarding? live = null;

        try
        {
            live = OnboardingLiveDependencies.CreateLive(
                // The Permissions step records a replacement shortcut inline and
                // hands it here. It used to deep-link the Shortcuts settings section
                // instead, which could not work: this window is application modal,
                // so the page it raised behind the modal could be looked at and not
                // typed into. Writing the setting re-registers every hotkey
                // synchronously through MainViewModel.OnSettingsChanged, so the
                // step's own status row is correct as soon as the user lets go.
                persistToggleShortcut: shortcut => Dispatcher.Invoke(() =>
                    SettingsService.Instance.ToggleShortcut = shortcut),
                returnToHome: () => Dispatcher.Invoke(() =>
                {
                    _viewModel.CurrentPage = MainViewModel.NavigationPage.Home;
                    NavigateToPage(MainViewModel.NavigationPage.Home);
                }));

            var window = new OnboardingWindow(live.Flow) { Owner = this };

            // One call raises BOTH the recording guard the entry points read and
            // the text delivery gate the paste sinks read.
            OnboardingSession.SetActive(true);
            RefreshRecordingMenu();
            RefreshFileTranscriptionMenu();

            LoggingService.Info("MainWindow: Showing the onboarding window");
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            // A first run flow that cannot open must never stop the app from
            // starting. The pending flag is left alone, so the next launch tries
            // again rather than silently skipping setup forever.
            LoggingService.Error("MainWindow: Failed to show the onboarding window", ex);
            SentryService.Capture(ex, "Failed to show the onboarding window");
        }
        finally
        {
            OnboardingSession.SetActive(false);

            // The flow model's own Cleanup() runs from the window's Closing; these
            // are the OS resources behind the seams (a COM device-notification
            // client, a capture stream, and event subscriptions on process
            // lifetime singletons) and outlive it if nobody disposes them.
            live?.DisposeResources();

            // Onboarding may have rewritten the default Mode and the selected
            // device, and it owns its own recorder, so re-read what the tray shows.
            RefreshRecordingMenu();
            RefreshMicrophoneMenu();
            RefreshModeMenu();
            RefreshFileTranscriptionMenu();
        }
    }

    /// <summary>
    /// The tray's "Run setup again". The main window is brought forward first:
    /// the onboarding window is shown with Owner = this, and a hidden owner would
    /// put a modal on screen with nothing behind it to return to.
    /// </summary>
    private void RunSetupAgainFromTray()
    {
        ShowMainWindow();
        ShowOnboarding();
    }

    private void InitializeSystemTray()
    {
        try
        {
            var iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "app.ico");
            _notifyIcon = new System.Windows.Forms.NotifyIcon { Text = "HyperWhisper", Visible = true };
            if (System.IO.File.Exists(iconPath)) _notifyIcon.Icon = new System.Drawing.Icon(iconPath);
            _trayStatusIcon = new TrayStatusIcon(_notifyIcon);
            var menu = new System.Windows.Forms.ContextMenuStrip();
            if (RightToLeftLayout.IsActive) menu.RightToLeft = System.Windows.Forms.RightToLeft.Yes;
            _recordingMenu = new System.Windows.Forms.ToolStripMenuItem();
            _recordingMenu.Click += (s, e) => Dispatcher.Invoke(ToggleRecordingFromTray);
            menu.Items.Add(_recordingMenu);
            menu.Items.Add("-");
            menu.Items.Add(Loc.S("menu.history"), null, (s, e) => Dispatcher.Invoke(() => ShowMainWindow(MainViewModel.NavigationPage.History)));
            menu.Items.Add(Loc.S("menu.settings"), null, (s, e) => Dispatcher.Invoke(() => ShowMainWindow(MainViewModel.NavigationPage.Settings)));

            // RUN SETUP AGAIN
            // macOS has no in-app re-run; Windows needs one because the only other
            // levers are a scratch HYPERWHISPER_WINDOWS_APPDATA_ROOT profile and
            // hand-editing settings.json with the app closed. A --onboarding switch
            // is NOT the answer: a second instance hands its arguments to the
            // running one as files to transcribe and exits, so the flag would be
            // dropped as "not an audio file" whenever the app was already running.
            _runSetupAgainMenu = new System.Windows.Forms.ToolStripMenuItem(Loc.S("onboarding.menu.runAgain"));
            _runSetupAgainMenu.Click += (s, e) => Dispatcher.Invoke(RunSetupAgainFromTray);
            menu.Items.Add(_runSetupAgainMenu);
            menu.Items.Add("-");

            // MICROPHONE SUBMENU
            // Allows users to quickly switch microphones without opening the main window
            // Similar to macOS menu bar microphone selection
            _microphoneMenu = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.microphone"));
            menu.Items.Add(_microphoneMenu);

            // MODE SUBMENU
            // Allows users to quickly switch transcription modes without opening the main window
            // Similar to macOS menu bar mode selection
            _modeMenu = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.select.mode"));
            menu.Items.Add(_modeMenu);

            _fileTranscriptionMenu = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.transcribe.file"));
            menu.Items.Add(_fileTranscriptionMenu);

            // Every submenu here lists text nothing caps — two of them MODE NAMES,
            // which are free user text of any length, and one of them driver-supplied
            // device names — so each bounds its labels with MenuItemText.Bound and
            // hands the whole string to a tooltip (issue #525). ShowItemToolTips is
            // set explicitly rather than relied on: it is the ToolStrip default, but
            // it is the entire reason the full name is still reachable.
            _microphoneMenu.DropDown.ShowItemToolTips = true;
            _modeMenu.DropDown.ShowItemToolTips = true;
            _fileTranscriptionMenu.DropDown.ShowItemToolTips = true;

            // Subscribe to audio device and mode changes to refresh the menus
            _viewModel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName is nameof(MainViewModel.IsRecording) or nameof(MainViewModel.IsTranscribing)
                    or nameof(MainViewModel.IsFileTranscribing))
                    Dispatcher.Invoke(RefreshTrayIcon);

                if ((e.PropertyName is { } changed && MainViewModel.TrayFileTranscriptionInputs.Contains(changed)) ||
                    e.PropertyName == nameof(MainViewModel.SelectedAudioDevice) ||
                    e.PropertyName == nameof(MainViewModel.SelectedMode))
                {
                    Dispatcher.Invoke(RefreshRecordingMenu);
                    Dispatcher.Invoke(RefreshFileTranscriptionMenu);
                }

                if (e.PropertyName == nameof(MainViewModel.AudioDevices) ||
                    e.PropertyName == nameof(MainViewModel.SelectedAudioDevice) ||
                    e.PropertyName == nameof(MainViewModel.MicrophoneResolution))
                {
                    Dispatcher.Invoke(RefreshMicrophoneMenu);
                }
                else if (e.PropertyName == nameof(MainViewModel.Modes) ||
                         e.PropertyName == nameof(MainViewModel.SelectedMode))
                {
                    Dispatcher.Invoke(RefreshModeMenu);
                    Dispatcher.Invoke(RefreshFileTranscriptionMenu);
                }
            };

            // Refresh menus when context menu opens to ensure they're up-to-date
            menu.Opening += (s, e) =>
            {
                RefreshRecordingMenu();
                RefreshMicrophoneMenu();
                RefreshModeMenu();
                RefreshFileTranscriptionMenu();

                // Re-entering setup while it is already on screen would build a
                // second flow model over the same Mode row; opening it OVER a
                // running dictation raises the delivery gate under a transcript
                // that has nowhere left to land.
                if (_runSetupAgainMenu != null)
                    _runSetupAgainMenu.Enabled = !IsOnboardingOpen && !_viewModel.HasDictationInFlight;
            };

            menu.Items.Add("-");
            menu.Items.Add(Loc.S("settings.resources.help.center"), null, (s, e) => OpenUrl("https://hyperwhisper.com/docs"));
            menu.Items.Add(Loc.S("settings.resources.contact.support"), null, (s, e) => OpenUrl("https://www.hyperwhisper.com/en/support"));
            menu.Items.Add(Loc.S("settings.resources.feedback"), null, (s, e) => OpenUrl("https://hyperwhisper.userjot.com"));
            menu.Items.Add("-");
            _checkForUpdatesMenu = new System.Windows.Forms.ToolStripMenuItem(Loc.S("settings.about.checkUpdates"));
            _checkForUpdatesMenu.Click += async (s, e) => await CheckForUpdatesFromTrayAsync();
            menu.Items.Add(_checkForUpdatesMenu);
            menu.Items.Add("-");
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "Unknown";
            menu.Items.Add(new WinForms.ToolStripLabel(Loc.S("menu.version.label", version)) { Enabled = false });
            menu.Items.Add("-");
            menu.Items.Add(Loc.S("common.quit"), null, QuitFromTrayAsync);
            _notifyIcon.ContextMenuStrip = menu;
            _notifyIcon.DoubleClick += (s, e) => Dispatcher.Invoke(() => ShowMainWindow());
        }
        catch (Exception ex) { LoggingService.Warn($"Failed to init tray: {ex.Message}"); }
    }

    private void RefreshTrayIcon() =>
        _trayStatusIcon?.Show(TrayActivityRules.Current(
            _viewModel.IsRecording, _viewModel.IsTranscribing || _viewModel.IsFileTranscribing));

    private void RefreshRecordingMenu()
    {
        if (_recordingMenu == null) return;

        _recordingMenu.Text = _viewModel.IsRecording
            ? Loc.S("menu.recording.stop")
            : Loc.S("menu.recording.toggle");
        ShowShortcut(_recordingMenu, _viewModel.HotkeyText);
        // While onboarding is open the tray sits behind a modal that owns its own
        // recorder and stages the Mode the tray would record with, so no recording
        // may be started (or stopped) from here.
        _recordingMenu.Enabled = !IsOnboardingOpen &&
            (_viewModel.IsRecording ||
            (!_viewModel.IsTranscribing &&
             !_viewModel.IsModelLoading &&
             _viewModel.SelectedAudioDevice != null &&
             _viewModel.SelectedMode != null));
    }

    /// <summary>
    /// The grey text at the end of a tray item. It shows the shortcut and never registers one:
    /// KeyboardShortcutService owns the real, system-wide shortcut.
    /// </summary>
    internal static void ShowShortcut(System.Windows.Forms.ToolStripMenuItem item, string shortcut)
    {
        item.ShortcutKeyDisplayString = MenuItemText.Bound(shortcut);
        item.ShowShortcutKeys = true;
    }

    private async void ToggleRecordingFromTray()
    {
        // Belt and braces with RefreshRecordingMenu: a menu already open when the
        // onboarding window appeared still holds an enabled item.
        if (IsOnboardingOpen)
            return;

        if (_viewModel.IsTranscribing || _viewModel.IsModelLoading)
            return;

        if (_recordingMenu != null)
            _recordingMenu.Enabled = false;

        try
        {
            if (_viewModel.IsRecording)
                await _viewModel.StopRecordingAndTranscribeAsync();
            else
                await _viewModel.StartRecordingAsync();
        }
        finally
        {
            RefreshRecordingMenu();
        }
    }

    private async Task CheckForUpdatesFromTrayAsync()
    {
        if (_isCheckingForUpdatesFromTray)
            return;

        _isCheckingForUpdatesFromTray = true;
        var originalText = _checkForUpdatesMenu?.Text;

        if (_checkForUpdatesMenu != null)
        {
            _checkForUpdatesMenu.Enabled = false;
            _checkForUpdatesMenu.Text = Loc.S("settings.about.checkingForUpdates");
        }

        try
        {
            await UpdateService.CheckForUpdatesNow();
        }
        catch (Exception ex)
        {
            LoggingService.Error("MainWindow: Tray manual update check failed", ex);

            WpfMessageBox.Show(
                Loc.S("settings.about.updateCheckFailed.message", ex.Message),
                Loc.S("settings.about.updateCheckFailed.title"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            if (_checkForUpdatesMenu != null)
            {
                _checkForUpdatesMenu.Enabled = true;
                _checkForUpdatesMenu.Text = originalText ?? Loc.S("settings.about.checkUpdates");
            }

            _isCheckingForUpdatesFromTray = false;
        }
    }

    private void ShowMainWindow(MainViewModel.NavigationPage? page = null)
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();

        if (page.HasValue)
        {
            _viewModel.CurrentPage = page.Value;
            NavigateToPage(page.Value);
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            LoggingService.Warn("Failed to open URL", ex);
            System.Windows.MessageBox.Show(
                Loc.S("settings.general.support.openFailed", ex.Message),
                Loc.S("common.error"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Handles the WM_SHOWME broadcast from a second instance.
    /// Brings this window to the foreground so the user sees the already-running app.
    /// </summary>
    private IntPtr SingleInstanceWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)SingleInstanceGuard.WM_SHOWME)
        {
            WindowsSingleInstanceCoordinator.Instance.NotifyActivationRequested();
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Refreshes the microphone submenu with current available devices.
    /// Shows a checkmark (✓) next to the currently selected device.
    /// </summary>
    private void RefreshMicrophoneMenu()
    {
        if (_microphoneMenu == null) return;

        _microphoneMenu.DropDownItems.Clear();

        var devices = _viewModel.AudioDevices;
        var selectedDevice = _viewModel.SelectedAudioDevice;

        if (devices.Count == 0)
        {
            var noDevicesItem = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.microphone.none"))
            {
                Enabled = false
            };
            _microphoneMenu.DropDownItems.Add(noDevicesItem);
            return;
        }

        // The same rows as Settings -> Sound, from the same saved choice: "Default ·
        // <Windows default>" first (checked when nothing is saved), then each
        // device (checked when it is the saved one and connected). A saved device
        // that is unplugged checks nothing here; Settings shows "(not connected)".
        var resolution = _viewModel.MicrophoneResolution;
        var followsDefault = resolution == null || resolution.Source == MicrophoneSource.SystemDefault;
        var defaultLabel = MicrophoneSelection.DefaultLabel(resolution?.DefaultDevice?.Name);
        var defaultItem = new System.Windows.Forms.ToolStripMenuItem(MenuItemText.Bound(defaultLabel))
        {
            ToolTipText = MenuItemText.Tooltip(defaultLabel),
            Checked = followsDefault,
            Enabled = !IsOnboardingOpen,
        };
        defaultItem.Click += (s, e) =>
        {
            if (!_viewModel.SelectMicrophone(null))
                return;

            LoggingService.Info("System tray: Microphone set to follow the Windows default");
        };
        _microphoneMenu.DropDownItems.Add(defaultItem);
        _microphoneMenu.DropDownItems.Add(new System.Windows.Forms.ToolStripSeparator());

        foreach (var device in devices)
        {
            bool isSelected = resolution?.Source == MicrophoneSource.Saved
                && selectedDevice != null
                && selectedDevice.DeviceNumber == device.DeviceNumber;

            // A device name comes from its driver, not from us, and nothing caps
            // it either — same submenu, same Win32 constraint, so it is bounded
            // the same way (issue #525).
            var deviceItem = new System.Windows.Forms.ToolStripMenuItem(MenuItemText.Bound(device.Name))
            {
                ToolTipText = MenuItemText.Tooltip(device.Name),
                Checked = isSelected,
                // The onboarding Microphone step captures the device it replaces
                // ONCE and restores it on "Set Up Later", so a pick made here
                // behind the modal is silently reverted — and the flow's level
                // meter stays open on its own device meanwhile.
                Enabled = !IsOnboardingOpen,
                Tag = device
            };

            deviceItem.Click += (s, e) =>
            {
                if (s is System.Windows.Forms.ToolStripMenuItem item && item.Tag is AudioDeviceService.AudioDevice dev)
                {
                    // Belt and braces with Enabled: a menu already open when the
                    // onboarding window appeared still holds an enabled item.
                    if (!_viewModel.TrySelectAudioDevice(dev))
                        return;

                    LoggingService.Info($"System tray: Selected microphone '{dev.Name}'");
                }
            };

            _microphoneMenu.DropDownItems.Add(deviceItem);
        }
    }

    /// <summary>
    /// How many modes each tray submenu lists before it ends in "More..." (issue #1593).
    /// A backup import has no mode cap, and both submenus are rebuilt on every
    /// Opening: 10,000 items hung the UI thread for minutes, and a menu that long
    /// cannot be used anyway. The Modes page lists every mode.
    /// </summary>
    internal const int TrayModeMenuLimit = 50;

    /// <summary>
    /// Refreshes the mode submenu with current available modes.
    /// Shows a checkmark next to the currently selected mode.
    /// </summary>
    private void RefreshModeMenu()
    {
        if (_modeMenu == null) return;

        _modeMenu.DropDownItems.Clear();

        var modes = _viewModel.Modes;
        var selectedMode = _viewModel.SelectedMode;

        if (modes.Count == 0)
        {
            var noModesItem = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.mode.none"))
            {
                Enabled = false
            };
            _modeMenu.DropDownItems.Add(noModesItem);
            return;
        }

        foreach (var mode in TrayModeMenuModes(modes, selectedMode))
        {
            bool isSelected = selectedMode != null && selectedMode.Id == mode.Id;

            var modeName = string.IsNullOrWhiteSpace(mode.Name) ? Loc.S("menu.mode.unnamed") : mode.Name;

            // A ToolStripDropDownMenu sizes to its widest item and does not
            // ellipsise, so the name is bounded here rather than at render time
            // (issue #525). The full name stays on the tooltip and in the log.
            var modeItem = new System.Windows.Forms.ToolStripMenuItem(MenuItemText.Bound(modeName))
            {
                ToolTipText = MenuItemText.Tooltip(modeName),
                Checked = isSelected,
                // The flow stages the default Mode row and snapshots the active
                // selection; a change made here is discarded by both Complete()
                // and Rollback(), and the Try It step would demonstrate a Mode
                // the flow never configured.
                Enabled = !IsOnboardingOpen,
                Tag = mode
            };

            // Option A in the tray: the mode's model and where it runs, right-aligned in the
            // grey shortcut column ("Grok Voice Transcribe 2 · Cloud"), and spelled out in
            // the tooltip. The image margin keeps the check mark; a logo there would replace it.
            if (WindowsTranscriptionLabelSafe(mode) is { } modelLabel)
            {
                modeItem.ShortcutKeyDisplayString = MenuItemText.Bound(WindowsTranscriptionLabels.MenuText(modelLabel));
                modeItem.ShowShortcutKeys = true;
                modeItem.ToolTipText = MenuItemText.Tooltip(modeName) + "\n"
                    + WindowsTranscriptionLabels.Tooltip(modelLabel);
            }

            modeItem.Click += (s, e) =>
            {
                if (s is System.Windows.Forms.ToolStripMenuItem item && item.Tag is Mode m)
                {
                    if (!_viewModel.TrySelectMode(m))
                        return;

                    LoggingService.Info($"System tray: Selected mode '{modeName}'");
                }
            };

            _modeMenu.DropDownItems.Add(modeItem);
        }

        AddMoreModesItem(_modeMenu, modes.Count);
    }

    private static HyperWhisper.PortableApplication.TranscriptionLabel? WindowsTranscriptionLabelSafe(Mode mode)
    {
        try { return WindowsTranscriptionLabels.ForMode(mode); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// The modes the tray Select Mode submenu lists: the first <see cref="TrayModeMenuLimit"/>,
    /// then the active mode as one extra item when it sits past them, so the menu
    /// still shows which mode is active (issue #1870; Ray, inbox #1293). The extra
    /// item goes after the first 50 and before "More...", and never replaces mode 50.
    /// </summary>
    internal static IEnumerable<Mode> TrayModeMenuModes(IReadOnlyList<Mode> modes, Mode? selectedMode)
    {
        foreach (var mode in modes.Take(TrayModeMenuLimit))
            yield return mode;

        if (selectedMode == null) yield break;

        var activePastLimit = modes.Skip(TrayModeMenuLimit).FirstOrDefault(m => m.Id == selectedMode.Id);
        if (activePastLimit != null)
            yield return activePastLimit;
    }

    /// <summary>
    /// Refreshes the file transcription submenu with all modes, matching the macOS menu bar.
    /// </summary>
    private void RefreshFileTranscriptionMenu()
    {
        if (_fileTranscriptionMenu == null) return;

        _fileTranscriptionMenu.DropDownItems.Clear();

        var modes = _viewModel.Modes;
        if (modes.Count == 0)
        {
            var noModesItem = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.mode.none"))
            {
                Enabled = false
            };
            _fileTranscriptionMenu.DropDownItems.Add(noModesItem);
            return;
        }

        foreach (var mode in modes.Take(TrayModeMenuLimit))
        {
            var modeName = string.IsNullOrWhiteSpace(mode.Name) ? Loc.S("menu.mode.unnamed") : mode.Name;

            // Bounded for the same reason as the Select Mode submenu above.
            var modeItem = new System.Windows.Forms.ToolStripMenuItem(MenuItemText.Bound(modeName))
            {
                ToolTipText = MenuItemText.Tooltip(modeName),
                Enabled = _viewModel.CanOfferTrayFileTranscription && !IsOnboardingOpen,
                Tag = mode
            };

            modeItem.Click += async (s, e) =>
            {
                if (s is System.Windows.Forms.ToolStripMenuItem item && item.Tag is Mode m)
                {
                    await _viewModel.TranscribeFileWithModeAsync(m);
                }
            };

            _fileTranscriptionMenu.DropDownItems.Add(modeItem);
        }

        AddMoreModesItem(_fileTranscriptionMenu, modes.Count);
    }

    /// <summary>
    /// Past <see cref="TrayModeMenuLimit"/> modes, ends a submenu with "More...",
    /// which opens the Modes page where every mode is listed.
    /// </summary>
    private void AddMoreModesItem(System.Windows.Forms.ToolStripMenuItem menu, int modeCount)
    {
        if (modeCount <= TrayModeMenuLimit) return;

        menu.DropDownItems.Add(new System.Windows.Forms.ToolStripSeparator());

        var moreItem = new System.Windows.Forms.ToolStripMenuItem(Loc.S("menu.mode.more"));
        moreItem.Click += (s, e) => Dispatcher.Invoke(() => ShowMainWindow(MainViewModel.NavigationPage.Modes));
        menu.DropDownItems.Add(moreItem);
    }
}
