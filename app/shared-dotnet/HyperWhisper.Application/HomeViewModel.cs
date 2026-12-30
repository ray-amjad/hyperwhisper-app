using System.Windows.Input;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.Statistics;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed class HomeViewModel : ViewModelBase
{
    private readonly HistoryRepository _history;
    private readonly VocabularyRepository _vocabulary;
    private readonly ModeRepository _modes;
    private readonly HomeStatisticsService _statistics;
    private readonly PortableSettingsService _settings;
    private readonly Func<bool>? _hasCustomShortcut;
    private int _historyCount;
    private int _vocabularyCount;
    private int _modeCount;
    private int _typingSpeedWordsPerMinute = 40;
    private bool _hasShortcutConflicts;
    private string _shortcutConflictMessage = string.Empty;
    private bool _hasLowMicVolume;
    private string _lowMicVolumeMessage = string.Empty;
    private bool _lowMicVolumeDismissed;
    private HomeStatisticsSnapshot _statisticsSnapshot = HomeStatisticsCalculator.Calculate(
        [], 40, DateTimeOffset.UtcNow, TimeZoneInfo.Utc);

    public HomeViewModel(
        HistoryRepository history,
        VocabularyRepository vocabulary,
        ModeRepository modes,
        HomeStatisticsService statistics,
        PortableSettingsService settings,
        TranscriptionWorkflowViewModel? recording = null,
        Func<bool>? hasCustomShortcut = null)
    {
        _history = history; _vocabulary = vocabulary; _modes = modes;
        _statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _typingSpeedWordsPerMinute = NormalizeTypingSpeed(_settings.Get("advanced.typingSpeedWPM", 40));
        Recording = recording;
        _hasCustomShortcut = hasCustomShortcut;
        RefreshCommand = new AsyncCommand(_ => RefreshAsync());
    }

    // GETTING STARTED (#638): as on Windows, each tick is a fact about the user's real data, never a
    // record of a click. The old GettingStartedCompletedSteps setting recorded clicks and is not read.
    private readonly record struct GettingStartedSteps(bool Recording, bool Shortcuts, bool Mode, bool Vocabulary);

    /// <summary>Null until the first read, so the section does not flash up for a user who is done.</summary>
    private GettingStartedSteps? _gettingStarted;
    private int _gettingStartedReads;
    private int _refreshVersion;

    public bool ShowGettingStarted => _gettingStarted is { } steps && steps != new GettingStartedSteps(true, true, true, true);
    public bool IsRecordingStepComplete => _gettingStarted is { Recording: true };
    public bool IsShortcutsStepComplete => _gettingStarted is { Shortcuts: true };
    public bool IsModeStepComplete => _gettingStarted is { Mode: true };
    public bool IsVocabularyStepComplete => _gettingStarted is { Vocabulary: true };

    /// <summary>Reads the four ticks again. Never throws: a failed read leaves them as they were.</summary>
    public async Task RefreshGettingStartedAsync(CancellationToken cancellationToken = default)
    {
        var read = ++_gettingStartedReads;
        GettingStartedSteps steps;
        try
        {
            var hasCustomShortcut = _hasCustomShortcut?.Invoke() ?? false;
            // SQLite answers on the calling thread, and this runs on every visit to Home.
            steps = await Task.Run(async () => new GettingStartedSteps(
                await _history.AnyCompletedAsync(cancellationToken),
                hasCustomShortcut,
                (await _modes.ListAsync(cancellationToken)).Any(mode =>
                    !mode.IsSystemProvided && mode.Id != PortableModeDefaults.HyperModeId),
                (await _vocabulary.ListAsync(cancellationToken)).Any(item => item.Word.Length > 0)), cancellationToken);
        }
        catch (Exception) { return; }
        if (read != _gettingStartedReads) return; // a newer read is on its way

        _gettingStarted = steps;
        Notify(nameof(ShowGettingStarted));
        Notify(nameof(IsRecordingStepComplete));
        Notify(nameof(IsShortcutsStepComplete));
        Notify(nameof(IsModeStepComplete));
        Notify(nameof(IsVocabularyStepComplete));
    }

    public UiStatus Status { get; } = new();
    public TranscriptionWorkflowViewModel? Recording { get; }
    public int HistoryCount { get => _historyCount; private set => Set(ref _historyCount, value); }
    public int VocabularyCount { get => _vocabularyCount; private set => Set(ref _vocabularyCount, value); }
    public int ModeCount { get => _modeCount; private set => Set(ref _modeCount, value); }
    /// <summary>
    /// The appcast failure message, or null when there is nothing to report. Windows shows the
    /// Recent Updates error card only while this is non-null (HomePage.xaml:217-227) and shows
    /// release cards otherwise. Nothing reads an appcast on Linux yet, so this stays null and the
    /// card stays hidden; the card used to be unconditional there, which told every Linux user on
    /// every launch that release notes had failed to load when nothing had been attempted.
    /// </summary>
    public string? ReleasesError
    {
        get => _releasesError;
        set { if (Set(ref _releasesError, value)) Notify(nameof(HasReleasesError)); }
    }
    private string? _releasesError;
    public bool HasReleasesError => !string.IsNullOrEmpty(ReleasesError);

    public IReadOnlyList<int> TypingSpeedChoices { get; } = [30, 40, 50, 60, 80, 100];
    public int TypingSpeedWordsPerMinute
    {
        get => _typingSpeedWordsPerMinute;
        set
        {
            var normalized = NormalizeTypingSpeed(value);
            if (!Set(ref _typingSpeedWordsPerMinute, normalized)) return;
            _settings.Set("advanced.typingSpeedWPM", normalized);
            var saved = _settings.Save();
            if (saved.IsFailure) Status.Failure(saved.Error!.Code, saved.Error.Message);
            else _ = RefreshAsync();
        }
    }
    public PeriodStatistics ThisWeek => _statisticsSnapshot.ThisWeek;
    public PeriodStatistics ThisMonth => _statisticsSnapshot.ThisMonth;
    public PeriodStatistics AllTime => _statisticsSnapshot.AllTime;
    public int SavedThisWeekMinutes => _statisticsSnapshot.SavedThisWeekMinutes;
    public ICommand RefreshCommand { get; }

    /// <summary>
    /// The two inline Home banners the Windows page carries. Both are hidden until the shell
    /// reports the fault, so the page opens on the stats bar exactly as Windows does.
    /// </summary>
    public bool HasShortcutConflicts
    {
        get => _hasShortcutConflicts;
        private set => Set(ref _hasShortcutConflicts, value);
    }

    public string ShortcutConflictMessage
    {
        get => _shortcutConflictMessage;
        private set => Set(ref _shortcutConflictMessage, value);
    }

    /// <summary>
    /// Raised by the shell when a global shortcut fails to register, which on Linux usually
    /// means another application or the desktop portal already holds the combination.
    /// </summary>
    public void ReportShortcutConflict(string? message)
    {
        ShortcutConflictMessage = message ?? string.Empty;
        HasShortcutConflicts = !string.IsNullOrWhiteSpace(ShortcutConflictMessage);
    }

    public void ClearShortcutConflict() => ReportShortcutConflict(null);

    public bool HasLowMicVolume
    {
        get => _hasLowMicVolume;
        private set => Set(ref _hasLowMicVolume, value);
    }

    public string LowMicVolumeMessage
    {
        get => _lowMicVolumeMessage;
        private set => Set(ref _lowMicVolumeMessage, value);
    }

    /// <summary>
    /// Reports the measured input level as too low. Nothing on Linux calls this yet: the
    /// platform layer exposes no input-level probe, so the banner stays hidden the way the
    /// Windows one does on a healthy machine. It is the seam a probe would report through.
    /// </summary>
    public void ReportLowMicVolume(string? message)
    {
        if (_lowMicVolumeDismissed) return;
        LowMicVolumeMessage = message ?? string.Empty;
        HasLowMicVolume = !string.IsNullOrWhiteSpace(LowMicVolumeMessage);
    }

    public void DismissLowMicVolume()
    {
        _lowMicVolumeDismissed = true;
        HasLowMicVolume = false;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var version = ++_refreshVersion;
        Status.Busy("Refreshing library…");
        try
        {
            await RefreshGettingStartedAsync(cancellationToken);
            if (version != _refreshVersion) return;
            var persistedTypingSpeed = NormalizeTypingSpeed(_settings.Get("advanced.typingSpeedWPM", 40));
            Set(ref _typingSpeedWordsPerMinute, persistedTypingSpeed, nameof(TypingSpeedWordsPerMinute));
            HistoryCount = await _history.CountAsync(cancellationToken);
            VocabularyCount = (await _vocabulary.ListAsync(cancellationToken)).Count;
            ModeCount = (await _modes.ListAsync(cancellationToken)).Count;
            // SQLite reads synchronously. Keep both the full statistics read and the calculation
            // off the UI thread, then publish only the newest refresh on the calling context.
            var snapshot = await Task.Run(async () => await _statistics.GetAsync(
                persistedTypingSpeed, DateTimeOffset.UtcNow, TimeZoneInfo.Local, cancellationToken), cancellationToken);
            if (version != _refreshVersion) return;
            _statisticsSnapshot = snapshot;
            Notify(nameof(ThisWeek));
            Notify(nameof(ThisMonth));
            Notify(nameof(AllTime));
            Notify(nameof(SavedThisWeekMinutes));
            Recording?.RefreshDevices();
            Status.Success("Library ready");
        }
        catch (OperationCanceledException)
        {
            if (version == _refreshVersion) Status.Failure("home.cancelled", "Refresh cancelled");
        }
        catch (Exception)
        {
            if (version == _refreshVersion) Status.Failure("home.refresh_failed", "Could not load the local library.");
        }
    }

    private static int NormalizeTypingSpeed(int value) => Math.Clamp(value, 1, 300);
}
