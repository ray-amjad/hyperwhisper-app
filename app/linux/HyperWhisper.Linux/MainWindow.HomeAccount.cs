using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HyperWhisper.Diagnostics;
using HyperWhisper.ModelReadiness;
using HyperWhisper.PortableApplication.ModelLibrary;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Releases;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

// What the Mac app does around Home and the account, in one place: the page the app opens on, the
// Settings key, release notes, the missing-key banner, update checks, the offer after a restore and
// the readable log.
public partial class MainWindow
{
    internal const string LastPageKey = "linux.lastPage";
    /// <summary>The only page an update opens. A URL out of the feed is never opened.</summary>
    private static readonly Uri DownloadPageUri = new("https://www.hyperwhisper.com/download");
    private static readonly TimeSpan FirstUpdateCheckDelay = TimeSpan.FromSeconds(10);

    private ReleaseFeedClient? _releaseFeed;
    private UpdateChecker? _updates;
    private DispatcherTimer? _updateTimer;
    private DateTime? _lastUpdateCheckUtc;
    private Version? _updateToShow;
    private bool _homeAccountStarted;

    /// <summary>From the constructor, before the page templates read their data.</summary>
    private void AttachHomeAccount()
    {
        _releaseFeed = new ReleaseFeedClient(LinuxDesktopServices.ReleaseTransport);
        _updates = new UpdateChecker(_releaseFeed, _settings, AppVersion);
        _viewModel.Home.Releases = new RecentReleasesViewModel(_releaseFeed, lifetime: _lifetime.Token);
        _viewModel.Backup.Imported += OnBackupImportedOfferModels;
        AddHandler(KeyDownEvent, OnSettingsKey);
        Activated += (_, _) => ShowUpdateWhenFree();
        Closed += (_, _) => { _updateTimer?.Stop(); _releaseFeed.Dispose(); };
        AttachFailureLog();
    }

    /// <summary>Once, when the settings and the modes have been read.</summary>
    private void StartHomeAccount()
    {
        if (_homeAccountStarted || Program.IsSmokeTest) return;
        _homeAccountStarted = true;
        _platformServices.TextLog.Write(DiagnosticSeverity.Information, "Application", $"HyperWhisper {AppVersion} started");
        // A page the user opened while the app was starting stays.
        if (_currentPageId == "home" && _settings.Get<string>(LastPageKey) is { } last && last != "home" && IsRememberedPage(last))
            GoTo(last);
        else OnPageShown(_currentPageId);
        _updateTimer = new DispatcherTimer(FirstUpdateCheckDelay, DispatcherPriority.Background, OnUpdateTimer);
        _updateTimer.Start();
    }

    // ---- the page the app opens on -------------------------------------------------------

    private static bool IsRememberedPage(string pageId) =>
        pageId is "home" or "modes" or "vocabulary" or "models" or "history"
        // The API key page is reached from other pages, and is no place to start.
        || (pageId != "credentials" && Array.IndexOf(SettingsFamily, pageId) >= 0);

    private void OnPageShown(string pageId)
    {
        if (!_homeAccountStarted) return;
        if (pageId == "home")
        {
            _ = _viewModel.Home.Releases?.EnsureLoadedAsync();
            // A key may have been added on another page.
            _ = _viewModel.Home.KeyPrompt?.RefreshAsync();
        }
        if (!IsRememberedPage(pageId) || _settings.Get(LastPageKey, "home") == pageId) return;
        _settings.Set(LastPageKey, pageId);
        Dispatcher.UIThread.Post(() => _ = _settings.Save(), DispatcherPriority.Background);
    }

    /// <summary>Ctrl+, opens Settings, the Linux form of the Mac's Command+comma.</summary>
    private void OnSettingsKey(object? sender, KeyEventArgs e)
    {
        // A shortcut recorder that took the keys has marked them handled.
        if (e.Handled || e.KeyModifiers != KeyModifiers.Control || (e.Key != Key.OemComma && e.KeySymbol != ",")) return;
        if (_onboarding?.IsVisible == true) return;
        e.Handled = true;
        GoTo("settings");
    }

    // ---- the missing-key banner ----------------------------------------------------------

    private async void OnAddModeKey(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Home.KeyPrompt is not { Provider: { } provider, CredentialAccount: { } account } prompt
            || _viewModel.Credentials is not { } credentials) return;
        var name = new OptionLabelConverter(_localization)
            .Convert(provider, typeof(string), "provider.", System.Globalization.CultureInfo.CurrentUICulture) as string ?? provider;
        await new ProviderApiKeyWindow(credentials, account, name, ApiKeyConsoleUrl(account)).ShowDialog(this);
        await prompt.RefreshAsync();
    }

    // ---- updates -------------------------------------------------------------------------

    private async void OnUpdateTimer(object? sender, EventArgs e)
    {
        // The next looks are cheap: a clock read, unless a day has gone by.
        _updateTimer!.Interval = TimeSpan.FromMinutes(_updateToShow is null ? 60 : 1);
        ShowUpdateWhenFree();
        if (!_viewModel.Settings.AutoUpdateEnabled
            || DateTime.UtcNow - _lastUpdateCheckUtc < UpdateChecker.Interval) return;
        try
        {
            var check = await _updates!.CheckAsync(onDemand: false, _lifetime.Token);
            // A failed look says nothing to the user and is tried again in an hour.
            if (check.Outcome == UpdateCheckOutcome.Failed)
            {
                _platformServices.TextLog.Write(DiagnosticSeverity.Warning, "Updates", "The latest version could not be read");
                return;
            }
            _lastUpdateCheckUtc = DateTime.UtcNow;
            if (check.Outcome != UpdateCheckOutcome.Available) return;
            _platformServices.TextLog.Write(DiagnosticSeverity.Information, "Updates", $"Version {check.Latest} is available");
            _updateToShow = check.Latest;
            _updateTimer.Interval = TimeSpan.FromMinutes(1);
            ShowUpdateWhenFree();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// The window must be in front and idle: news about a version must not open over a dictation,
    /// another dialog, or somebody else's app. Until then it waits.
    /// </summary>
    private async void ShowUpdateWhenFree()
    {
        if (_updateToShow is null || !IsFreeForUpdate) return;
        // Reading the notes can take seconds, so look again afterwards.
        await _viewModel.Home.Releases!.EnsureLoadedAsync();
        if (_updateToShow is not { } version || !IsFreeForUpdate) return;
        _updateToShow = null;
        await ShowUpdateAsync(version);
    }

    private bool IsFreeForUpdate => !_closing && IsVisible && IsActive && WindowState != WindowState.Minimized
        && OwnedWindows.Count == 0 && _onboarding?.IsVisible != true
        && !IsRecordingInFlight(_recordingSession, _viewModel.Recording);

    private async Task ShowUpdateAsync(Version version)
    {
        var releases = _viewModel.Home.Releases!;
        await releases.EnsureLoadedAsync();
        var notes = releases.Items.FirstOrDefault(item => item.Version == version.ToString())?.Bullets ?? [];
        var window = new UpdateWindow(LF("linux.home.updates.version", version),
            LF("update.available.currentVersion", AppVersion), notes);
        await window.ShowDialog(this);
        if (window.Choice == UpdateChoice.Skip) _updates!.Skip(version);
        else if (window.Choice == UpdateChoice.Download) OpenSafeUri(DownloadPageUri);
    }

    private async void OnCheckForUpdates(object? sender, RoutedEventArgs e)
    {
        UpdateCheck check;
        try
        {
            using (BeginButtonWork("AboutUpdateRefreshButton", "settings.about.checkingForUpdates"))
                check = await _updates!.CheckAsync(onDemand: true, _lifetime.Token);
        }
        catch (OperationCanceledException) { return; }
        if (check.Outcome == UpdateCheckOutcome.Available)
        {
            _updateToShow = null;
            await ShowUpdateAsync(check.Latest!);
        }
        else if (check.Outcome == UpdateCheckOutcome.UpToDate)
            await ConfirmWindow.ShowNoticeAsync(this, L("update.upToDate.title"), LF("update.upToDate.message", AppVersion));
        else
            await ConfirmWindow.ShowNoticeAsync(this, L("settings.about.updateCheckFailed.title"), L("update.error.appcast"));
    }

    // ---- the models a restored mode needs ------------------------------------------------

    private async void OnBackupImportedOfferModels(object? sender, EventArgs e)
    {
        if (_viewModel.Models is not { } models || _viewModel.Backup.RestoredModeIds is not { Count: > 0 } ids) return;
        try
        {
            var modes = await new ModeRepository(_database).ListAsync(_lifetime.Token);
            var missing = await Task.Run(() => RestoredLocalModels.Missing(
                modes.Where(mode => ids.Contains(mode.Id)), _modelManager.IsInstalled));
            if (missing.Models.Count == 0) return;
            if (!await ConfirmWindow.ShowAsync(this, L("linux.backup.localDownload.title"),
                    LF("linux.backup.localDownload.message", missing.ModeCount)
                        + "\n\n" + string.Join("\n", missing.Models.Select(model => model.DisplayName)),
                    L("linux.backup.localDownload.downloadAll"), L("linux.backup.localDownload.dismiss"))) return;
            GoTo("models");
            await models.DownloadAsync(missing.Models);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { _platformServices.TextLog.Write("Backup", "The restored modes' models could not be checked", exception); }
    }

    // ---- the readable log ----------------------------------------------------------------

    private void AttachFailureLog()
    {
        Log("Application", _viewModel.Status);
        Log("Settings", _viewModel.Settings.Status);
        Log("Modes", _viewModel.Modes.Status);
        Log("History", _viewModel.History.Status);
        Log("Vocabulary", _viewModel.Vocabulary.Status);
        Log("Backup", _viewModel.Backup.Status);
        if (_viewModel.Models is { } models) Log("Models", models.Status);
        if (_viewModel.Account is { } account) Log("Account", account.Status);
        if (_viewModel.Credentials is { } credentials) Log("Credentials", credentials.Status);

        // Its message can name the user's file, so only the code is kept.
        if (_viewModel.Recording is { } recording)
            recording.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(recording.ErrorCode) && recording.HasError)
                    _platformServices.TextLog.Write(DiagnosticSeverity.Error, "Recording", recording.ErrorCode!);
            };

        void Log(string area, UiStatus status) => status.FailureWritten += (_, _) =>
            _platformServices.TextLog.Write(DiagnosticSeverity.Error, area, $"{status.ErrorCode}: {status.FailureMessage}");
    }
}
