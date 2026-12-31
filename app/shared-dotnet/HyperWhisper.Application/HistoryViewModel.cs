using System.Collections.ObjectModel;
using System.Windows.Input;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// A day header in the history list. Windows groups the rows by day and draws the header from
/// <c>TranscriptViewModel.GroupHeader</c>: "Today", "Yesterday", or the formatted date. The two
/// relative headers are catalogue keys rather than text, because this assembly holds no
/// localizer; the shell resolves <see cref="LocalizationKey"/> and falls back to
/// <see cref="Text"/> for a dated header, which needs no translation.
/// </summary>
public sealed record HistoryDateGroup(string? LocalizationKey, string Text);

public sealed class HistoryViewModel : ViewModelBase, IDisposable
{
    private readonly HistoryRepository _repository;
    private readonly IAudioPlaybackService? _playback;
    private readonly Func<Transcript, CancellationToken, Task<PortableTranscriptionResult>>? _retry;
    private readonly Func<Transcript, Mode?, CancellationToken, Task<PortableTranscriptionResult>>? _retryWithMode;
    private readonly Func<Transcript, Mode, Action<Guid>, CancellationToken, Task<PortableTranscriptionResult>>? _retryInNewRow;
    private readonly ITextInjectionService? _textInjection;
    private readonly TranscriptionWorkflow? _workflow;
    private readonly SynchronizationContext? _synchronizationContext = SynchronizationContext.Current;
    private Transcript? _selected;
    private string _searchText = string.Empty;
    private DateTimeOffset? _startDate;
    private DateTimeOffset? _endDate;
    private bool _showRawTranscript;
    private bool _deleteAudio;
    private bool _isRetrying;
    private bool _isPlaying;
    private bool _playbackLoadFailed;
    private double _playbackPositionSeconds;
    private double _playbackDurationSeconds;
    private bool _isCopiedRecently;
    private CancellationTokenSource? _copyFeedback;
    private bool _isEditing;
    private bool _reloadingRows;
    private Guid? _retryingRow;
    private string _editText = string.Empty;
    private bool _playTrimmed = true;
    private bool _hasTrimmedAudio;
    private bool _disposed;
    private bool _lastQueryWasFiltered;
    private string _hotkeyInstruction = string.Empty;
    // True while a load adds its rows. Each Items.Add would otherwise rebuild every group (and
    // call ToLocalTime on every row), so a load of n rows cost O(n²) (#997).
    private bool _suspendGroupRebuild;
    private DateTime _groupedToday;
    // The filter the rows in Items were loaded for, and the write generation read before that
    // query ran. Null until a load succeeds and after any load fails, so a failed or cancelled
    // load is always retried (#2099).
    private (string SearchText, DateTimeOffset? StartDate, DateTimeOffset? EndDate, (long Writes, long StaleMarks) Generation)? _loadedFor;
    private long _staleMarks;
    public HistoryViewModel(
        HistoryRepository repository,
        IAudioPlaybackService? playback = null,
        Func<Transcript, CancellationToken, Task<PortableTranscriptionResult>>? retry = null,
        Func<Transcript, Mode?, CancellationToken, Task<PortableTranscriptionResult>>? retryWithMode = null,
        IEnumerable<Mode>? retryModes = null,
        ITextInjectionService? textInjection = null,
        TranscriptionWorkflow? workflow = null,
        Func<Transcript, Mode, Action<Guid>, CancellationToken, Task<PortableTranscriptionResult>>? retryInNewRow = null)
    {
        _retryInNewRow = retryInNewRow;
        _repository = repository;
        _workflow = workflow;
        _playback = playback;
        _retry = retry;
        _retryWithMode = retryWithMode;
        _textInjection = textInjection;
        if (retryModes is not null)
            foreach (var mode in retryModes) AvailableRetryModes.Add(mode);
        RefreshCommand = new AsyncCommand(_ => RefreshAsync());
        DeleteCommand = new AsyncCommand(_ => DeleteSelectedAsync(), _ => SelectedItems.Count > 0);
        SearchCommand = new AsyncCommand(_ => SearchAsync());
        ClearFiltersCommand = new AsyncCommand(_ => ClearFiltersAsync());
        PlayCommand = new AsyncCommand(_ => TogglePlaybackAsync(), _ => IsPlaybackAvailable);
        StopPlaybackCommand = new AsyncCommand(_ => { StopPlayback(); return Task.CompletedTask; }, _ => _playback?.IsLoaded == true);
        CopyCommand = new AsyncCommand(_ => CopyAsync(), _ => Selected is not null && _textInjection is not null);
        RetryCommand = new AsyncCommand(_ => RetryAsync(), _ => CanRetry);
        RetryWithCommand = new AsyncCommand(mode => RetryWithAsync((Mode)mode!), mode => mode is Mode && CanRetryWith);
        if (_playback is not null)
        {
            _playback.PlaybackEnded += OnPlaybackEnded;
            _playback.PositionChanged += OnPlaybackPositionChanged;
            _playback.DurationReady += OnPlaybackDurationReady;
            _playback.PlaybackFailed += OnPlaybackFailed;
        }
        Items.CollectionChanged += (_, _) => { if (!_suspendGroupRebuild) RebuildGroups(); };
    }
    /// <summary>The head's resource lookup; without one, English.</summary>
    public Func<string, string?>? Localize { get; init; }
    public ObservableCollection<Transcript> Items { get; } = new();
    /// <summary>
    /// <see cref="Items"/> with a <see cref="HistoryDateGroup"/> inserted before each new day, so
    /// one list control can draw the day headers Windows gets from an ICollectionView group.
    /// </summary>
    public ObservableCollection<object> GroupedItems { get; } = new();
    public ObservableCollection<Transcript> SelectedItems { get; } = new();
    public ObservableCollection<Mode> AvailableRetryModes { get; } = new();
    public Mode? SelectedRetryMode { get; set; }
    public Transcript? Selected
    {
        get => _selected;
        set
        {
            var sameRow = _selected is not null && _selected.Id == value?.Id;
            if (!Set(ref _selected, value)) return;
            // As on macOS, moving to another row drops a text that was not saved.
            if (!sameRow || !CanEdit) IsEditing = false;
            // The error line is about the last action; it goes when the user moves to another row (#3064).
            if (Status.HasError) Status.Clear();
            ResetCopyFeedback();
            // As on macOS, each row starts with the sound without its silences.
            if (!sameRow) { _playTrimmed = true; Notify(nameof(PlayTrimmed)); }
            LoadSelectedPlayback();
            if (!HasRawTranscript) _showRawTranscript = false;
            Notify(nameof(ShowRawTranscript));
            NotifyDetail();
            Notify(nameof(CanRetry));
            Notify(nameof(SelectedStatusLabel));
            Notify(nameof(SelectedFailureReason));
            Notify(nameof(IsSelectedFailed));
            Notify(nameof(IsSelectedRetrying));
            Notify(nameof(HasRetryInfo));
            Notify(nameof(SelectedFormattedDate));
            Notify(nameof(ShowAudioUnavailableMessage));
            Notify(nameof(ShowFailureReason));
            ((AsyncCommand)RetryCommand).RaiseCanExecuteChanged();
        }
    }
    public string SearchText { get => _searchText; set => Set(ref _searchText, value); }
    public DateTimeOffset? StartDate { get => _startDate; set => Set(ref _startDate, value); }
    public DateTimeOffset? EndDate { get => _endDate; set => Set(ref _endDate, value); }
    public bool ShowRawTranscript
    {
        get => _showRawTranscript;
        set
        {
            var next = value && HasRawTranscript && !IsEditing;
            if (Set(ref _showRawTranscript, next)) NotifyDetail();
        }
    }
    public bool HasRawTranscript => !string.IsNullOrWhiteSpace(Selected?.TranscribedText);
    /// <summary>
    /// The user can correct the text, but not the original transcription, nor a text a running
    /// transcription is about to replace.
    /// </summary>
    public bool CanEdit => Selected is { Status: not TranscriptStatus.Processing } selected && selected.Id != _retryingRow && !ShowRawTranscript;
    public bool IsEditing
    {
        get => _isEditing;
        private set
        {
            if (!Set(ref _isEditing, value)) return;
            Notify(nameof(CanShowRawTranscript));
        }
    }
    public string EditText { get => _editText; set => Set(ref _editText, value); }
    /// <summary>The toggle for the original transcription, which waits while the text is edited.</summary>
    public bool CanShowRawTranscript => HasRawTranscript && !IsEditing;
    public string DetailText => ShowRawTranscript && HasRawTranscript
        ? Selected!.TranscribedText!
        : !string.IsNullOrWhiteSpace(Selected?.PostProcessedText)
            ? Selected!.PostProcessedText!
            : Selected?.Text ?? string.Empty;
    public string DetailLabel => ShowRawTranscript && HasRawTranscript
        ? "Raw transcription"
        : !string.IsNullOrWhiteSpace(Selected?.PostProcessedText)
            ? "Post-processed transcript"
            : "Final transcript";
    public bool DeleteAudio { get => _deleteAudio; set => Set(ref _deleteAudio, value); }
    public bool IsPlaying { get => _isPlaying; private set { if (Set(ref _isPlaying, value)) Notify(nameof(PlayPauseLabel)); } }
    /// <summary>A copy without the silences was made for this recording, and both files are on disk.</summary>
    public bool HasTrimmedAudio { get => _hasTrimmedAudio; private set => Set(ref _hasTrimmedAudio, value); }
    /// <summary>Plays the copy without the silences, not the original recording. Only while there is one.</summary>
    public bool PlayTrimmed
    {
        get => _playTrimmed;
        set { if (Set(ref _playTrimmed, value)) LoadSelectedPlayback(); }
    }
    /// <summary>The file the transport plays and Show in Folder shows.</summary>
    public string? PlaybackPath => PlayTrimmed && HasTrimmedAudio ? Selected?.TrimmedAudioFilePath : Selected?.AudioFilePath;
    public string PlayPauseLabel => IsPlaying ? "Pause" : "Play";
    public bool PlaybackLoadFailed { get => _playbackLoadFailed; private set { if (Set(ref _playbackLoadFailed, value)) Notify(nameof(IsPlaybackAvailable)); } }
    public bool IsPlaybackAvailable => Selected?.AudioFilePath is not null && _playback?.IsLoaded == true && !PlaybackLoadFailed;
    public double PlaybackDurationSeconds { get => _playbackDurationSeconds; private set => Set(ref _playbackDurationSeconds, value); }
    public double PlaybackPositionSeconds
    {
        get => _playbackPositionSeconds;
        set
        {
            var clamped = Math.Clamp(value, 0, PlaybackDurationSeconds);
            if (!Set(ref _playbackPositionSeconds, clamped)) return;
            _playback?.Seek(TimeSpan.FromSeconds(clamped));
        }
    }
    public string FormattedPlaybackPosition => FormatTime(PlaybackPositionSeconds);
    public string FormattedPlaybackDuration => FormatTime(PlaybackDurationSeconds);
    /// <summary>Windows draws one "position / duration" run, not two separate chips.</summary>
    public string FormattedPlayback => $"{FormattedPlaybackPosition} / {FormattedPlaybackDuration}";
    /// <summary>
    /// A transcript is selected but its audio will not play — it was never kept, or the file has
    /// gone. Windows swaps the whole playback band for a one-line warning in that case.
    /// </summary>
    public bool ShowAudioUnavailableMessage => Selected is not null && !IsPlaybackAvailable && !IsSelectedFailedWithoutAudio;
    /// <summary>
    /// A failed row that never had audio takes the reason it failed in that band instead (#2040).
    /// Blank text aside, the workflow already writes the reason into the transcript, so it is not repeated.
    /// </summary>
    public bool ShowFailureReason => IsSelectedFailedWithoutAudio
        && !DetailText.Contains(SelectedFailureReason, StringComparison.Ordinal);
    private bool IsSelectedFailedWithoutAudio => IsSelectedFailed && string.IsNullOrWhiteSpace(Selected?.AudioFilePath);
    /// <summary>The full date at the top of the detail pane, at 20px SemiBold on Windows.</summary>
    public string SelectedFormattedDate => Selected is null
        ? string.Empty
        : Selected.Date.ToLocalTime().ToString("f", System.Globalization.CultureInfo.CurrentCulture);
    /// <summary>
    /// The "press {shortcut} to record" line under the empty state. The shell owns the shortcut
    /// text, so it assigns the finished sentence here.
    /// </summary>
    public string HotkeyInstruction { get => _hotkeyInstruction; set => Set(ref _hotkeyInstruction, value); }
    /// <summary>No transcripts at all, with no search or date filter applied.</summary>
    public bool IsEmpty => Items.Count == 0 && !_lastQueryWasFiltered;
    /// <summary>A filter is applied and it matched nothing. Windows shows a different panel.</summary>
    public bool IsFilteredEmpty => Items.Count == 0 && _lastQueryWasFiltered;
    public bool HasSelection => SelectedItems.Count > 0;
    public bool HasMultipleSelection => SelectedItems.Count > 1;
    public int SelectionCount => SelectedItems.Count;
    public bool IsCopiedRecently { get => _isCopiedRecently; private set => Set(ref _isCopiedRecently, value); }
    public string CopyLabel => IsCopiedRecently ? "Copied!" : "Copy";
    public string SelectedStatusLabel => Selected?.Status switch
    {
        TranscriptStatus.Completed => "Completed",
        TranscriptStatus.Failed => "Failed",
        TranscriptStatus.Processing when Selected.RetryCount > 0 => "Retrying",
        TranscriptStatus.Processing => "Processing",
        _ => "Unknown",
    };
    public bool IsSelectedFailed => Selected?.Status == TranscriptStatus.Failed;
    public bool IsSelectedRetrying => Selected is { Status: TranscriptStatus.Processing, RetryCount: > 0 };
    /// <summary>
    /// True once this transcript has been retried at least once. Windows swaps the detail Retry
    /// button between history.context.retry and history.context.retryAgain on it
    /// (TranscriptViewModel.cs:331, HistoryPage.xaml:492).
    /// </summary>
    public bool HasRetryInfo => Selected is { RetryCount: > 0 };
    public string SelectedFailureReason => !IsSelectedFailed ? string.Empty
        : string.IsNullOrWhiteSpace(Selected?.FailedReason) ? "Transcription failed" : Selected.FailedReason;
    public bool IsRetrying
    {
        get => _isRetrying;
        private set
        {
            if (!Set(ref _isRetrying, value)) return;
            Notify(nameof(CanRetry));
            ((AsyncCommand)RetryCommand).RaiseCanExecuteChanged();
        }
    }
    public bool CanRetry => !IsRetrying && (_retry is not null || _retryWithMode is not null) && Selected is
        { Status: TranscriptStatus.Failed, AudioFilePath: not null };
    /// <summary>Any finished recording with audio can be transcribed again in another mode, into a new row.</summary>
    public bool CanRetryWith => !IsRetrying && _retryInNewRow is not null && Selected is
        { Status: not TranscriptStatus.Processing, AudioFilePath: not null };
    public UiStatus Status { get; } = new();
    public ICommand RefreshCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand ClearFiltersCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand StopPlaybackCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand RetryCommand { get; }
    /// <summary>Its parameter is the <see cref="Mode"/>.</summary>
    public ICommand RetryWithCommand { get; }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Status.Busy("Loading history…");
        try
        {
            _lastQueryWasFiltered = false;
            await SaveUnsavedRowsAsync();
            // Read before the query, so a write that lands while it runs leaves the rows stale.
            var generation = Generation;
            ReplaceItems(await _repository.ListAsync(cancellationToken));
            // A refresh ignores the filter fields, so its rows are the unfiltered list.
            _loadedFor = (string.Empty, null, null, generation);
            SelectAfterLoad();
            Status.Success(Items.Count == 0 ? "No transcripts yet" : Plural.Count(Items.Count, "transcript", "transcripts"));
        }
        catch (OperationCanceledException)
        {
            ClearAfterFailedLoad();
            Status.Failure("history.cancelled", "History load cancelled");
        }
        catch (Exception)
        {
            ClearAfterFailedLoad();
            Status.Failure("history.load_failed", "Could not load transcript history.");
        }
    }

    internal async Task ApplySavedAsync(Guid id, CancellationToken cancellationToken)
    {
        if (_lastQueryWasFiltered || !string.IsNullOrWhiteSpace(SearchText) || StartDate != null || EndDate != null)
        {
            MarkStale();
            return;
        }

        // Snapshot before the read so later writes and explicit invalidations still force a reload.
        var loaded = _loadedFor;
        var writes = loaded is { } query ? HistoryRepository.GenerationForRow(id, query.Generation.Writes) : null;
        var row = await _repository.GetAsync(id, cancellationToken);
        if (row is null || _disposed) return;
        var today = LocalNow().Date;
        if (Items.Count > 0 && today != _groupedToday) RefreshRelativeHeaders(today);
        _groupedToday = today;

        // Walk only the rows ahead of this save, skipping their headers in the grouped list.
        var index = 0;
        var groupedIndex = 0;
        while (index < Items.Count && Items[index].Date >= row.Date && Items[index].Id != id)
        {
            if (GroupedItems[groupedIndex] is HistoryDateGroup) groupedIndex++;
            groupedIndex++;
            index++;
        }

        var day = row.Date.ToLocalTime().Date;
        if (index == 0 || Items[index - 1].Date.ToLocalTime().Date != day)
        {
            // First row of its day. The next row may already have the header we need.
            if (index == Items.Count || Items[index].Date.ToLocalTime().Date != day)
                GroupedItems.Insert(groupedIndex, DayHeader(day, today));
            groupedIndex++;
        }

        _suspendGroupRebuild = true;
        try
        {
            if (index < Items.Count && Items[index].Id == id)
            {
                // A retry or a Processing row already loaded while the job was running.
                Items[index] = row;
                GroupedItems[groupedIndex] = row;
            }
            else
            {
                Items.Insert(index, row);
                GroupedItems.Insert(groupedIndex, row);
            }
        }
        finally { _suspendGroupRebuild = false; }
        if (writes is { } generation && loaded is { } current && _loadedFor == loaded)
        {
            current.Generation.Writes = generation;
            _loadedFor = current;
        }
        Notify(nameof(IsEmpty));
        Notify(nameof(IsFilteredEmpty));
        SelectAfterLoad();
        Status.Success(Plural.Count(Items.Count, "transcript", "transcripts"));
    }

    /// <summary>The newest row, unless the user is correcting another one, which a finished job must not take away.</summary>
    private void SelectAfterLoad()
    {
        if (IsEditing && Items.FirstOrDefault(item => item.Id == Selected?.Id) is { } edited) UpdateSelection([edited]);
        else UpdateSelection(Items.Take(1));
    }

    public void BeginEdit()
    {
        if (!CanEdit) return;
        EditText = DetailText;
        IsEditing = true;
    }

    public async Task SaveEditAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEditing || Selected is not { } edited) return;
        var text = EditText;
        // Nothing to save. A failed row keeps its text apart from what the user wrote.
        if (string.Equals(text, DetailText, StringComparison.Ordinal)) { IsEditing = false; return; }
        try
        {
            if (!await _repository.UpdateTextAsync(edited.Id, text, cancellationToken))
            {
                Status.Failure("history.edit_failed", "The transcript could not be saved.");
                return;
            }
            var saved = await _repository.GetAsync(edited.Id, cancellationToken);
            // Another row was selected while it was saved.
            if (saved is null || Selected?.Id != edited.Id) { MarkStale(); return; }
            IsEditing = false;
            ReplaceRow(saved);
            Status.Success("Transcript saved");
        }
        // The text stays in the box, so nothing the user wrote is lost.
        catch (Exception) { Status.Failure("history.edit_failed", "The transcript could not be saved."); }
    }

    /// <summary>Shows a row that was changed here, in its place and still selected.</summary>
    private void ReplaceRow(Transcript row)
    {
        var index = Items.ToList().FindIndex(item => item.Id == row.Id);
        var grouped = GroupedItems.ToList().FindIndex(item => item is Transcript shown && shown.Id == row.Id);
        _suspendGroupRebuild = true;
        try
        {
            if (index >= 0) Items[index] = row;
            if (grouped >= 0) GroupedItems[grouped] = row;
        }
        finally { _suspendGroupRebuild = false; }
        UpdateSelection([row]);
    }

    private void RefreshRelativeHeaders(DateTime today)
    {
        var yesterday = today.AddDays(-1);
        var previousYesterday = _groupedToday.AddDays(-1);
        for (var i = 0; i < GroupedItems.Count; i++)
        {
            if (GroupedItems[i] is not HistoryDateGroup header) continue;
            var day = ((Transcript)GroupedItems[i + 1]).Date.ToLocalTime().Date;
            if (day < yesterday && day < previousYesterday) break;
            if (header.LocalizationKey != null || day == today || day == yesterday)
                GroupedItems[i] = DayHeader(day, today);
        }
    }

    public async Task SearchAsync(CancellationToken cancellationToken = default)
    {
        if (StartDate is { } start && EndDate is { } end && start.Date > end.Date)
        {
            Status.Failure("history.date_range_invalid", "The start date must not be after the end date.");
            return;
        }
        try
        {
            _lastQueryWasFiltered = !string.IsNullOrWhiteSpace(SearchText)
                || StartDate is not null || EndDate is not null;
            await SaveUnsavedRowsAsync();
            var fromUtc = StartDate is { } from ? LocalDateStartUtc(from) : (DateTime?)null;
            var toUtcExclusive = EndDate is { } to ? LocalDateStartUtc(to, dayOffset: 1) : (DateTime?)null;
            var loading = (SearchText ?? string.Empty, StartDate, EndDate, Generation);
            ReplaceItems(await _repository.SearchAsync(
                SearchText, fromUtc, toUtcExclusive, cancellationToken));
            _loadedFor = loading;
            SelectAfterLoad();
            Status.Success(Plural.Count(Items.Count, "matching transcript", "matching transcripts"));
        }
        catch (Exception)
        {
            ClearAfterFailedLoad();
            Status.Failure("history.search_failed", "Could not search transcript history.");
        }
    }

    /// <summary>
    /// What opening History does, for a page that is already open: saves the rows the store refused
    /// earlier, then loads again if anything was written since the rows shown were loaded. One selected
    /// row stays selected, so a retry whose end could not be saved offers Retry again. Several do not:
    /// the list shows none of them selected after a load, and Delete would still remove them.
    /// </summary>
    public async Task ReopenAsync()
    {
        await SaveUnsavedRowsAsync();
        if (_loadedFor is { } loaded && loaded.Generation == Generation) return;
        var selected = Selected?.Id;
        await SearchAsync();
        if (selected is not null && Items.FirstOrDefault(item => item.Id == selected) is { } row) UpdateSelection([row]);
    }

    /// <summary>
    /// Sets the period the History page's combo picked, and returns whether the list still has to
    /// be queried for it; see <see cref="TryReuseLoadedRows"/>.
    /// </summary>
    public bool SelectPeriod(DateTimeOffset? startDate)
    {
        StartDate = startDate;
        EndDate = null;
        return !TryReuseLoadedRows();
    }

    /// <summary>
    /// True when the rows shown already answer a search for the current search text and dates:
    /// they were loaded for exactly that filter, and no unapplied writes or calls to
    /// <see cref="MarkStale"/> followed that query. It then does what the search's success
    /// would have done on screen (select the newest row, report the count), and the caller skips
    /// the query. The Linux History template is rebuilt on every visit, and both its period combo
    /// and its search box ask for a search while it is built, so every click on History re-ran a
    /// full-table query on the UI thread even when nothing had changed: about 0.5 s at 20,000
    /// transcripts (#2099). A real filter change, a failed load or an unaccounted write still queries.
    /// </summary>
    public bool TryReuseLoadedRows()
    {
        if (_workflow?.HasUnsavedRows == true
            || _loadedFor is not { } loaded || loaded.Generation != Generation
            || !string.Equals(loaded.SearchText, SearchText ?? string.Empty, StringComparison.Ordinal)
            || loaded.StartDate != StartDate || loaded.EndDate != EndDate)
            return false;
        SelectAfterLoad();
        Status.Success(Plural.Count(Items.Count, "matching transcript", "matching transcripts"));
        return true;
    }

    /// <summary>
    /// Says the rows may no longer match the table, for a writer that goes around
    /// <see cref="HistoryRepository"/> and does not reload History itself: storage cleanup deletes
    /// old rows and their audio in its own context. The next <see cref="TryReuseLoadedRows"/> then
    /// queries again, as every visit did before #2099. Safe to call from any thread.
    /// </summary>
    public void MarkStale() => Interlocked.Increment(ref _staleMarks);

    /// <summary>
    /// A recording made while the disk was full has no row yet; opening History is where the user looks
    /// for it. Off this thread, as a locked database can hold a write for seconds.
    /// </summary>
    private Task SaveUnsavedRowsAsync() =>
        _workflow is { HasUnsavedRows: true } workflow ? Task.Run(workflow.SaveUnsavedRowsAsync) : Task.CompletedTask;

    private (long Writes, long StaleMarks) Generation => (HistoryRepository.WriteGeneration, Interlocked.Read(ref _staleMarks));

    public async Task ClearFiltersAsync(CancellationToken cancellationToken = default)
    {
        SearchText = string.Empty;
        StartDate = null;
        EndDate = null;
        await RefreshAsync(cancellationToken);
    }

    public void UpdateSelection(IEnumerable<Transcript> transcripts)
    {
        var rows = transcripts.DistinctBy(item => item.Id).ToArray();
        // The list drops its selection while its rows are replaced. That is not the user leaving the row.
        if (rows.Length == 0 && _reloadingRows && IsEditing) return;
        SelectedItems.Clear();
        foreach (var transcript in rows) SelectedItems.Add(transcript);
        Selected = SelectedItems.Count == 1 ? SelectedItems[0] : null;
        Notify(nameof(HasSelection));
        Notify(nameof(HasMultipleSelection));
        Notify(nameof(SelectionCount));
        ((AsyncCommand)DeleteCommand).RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Replaces <see cref="Items"/> with a whole query result and rebuilds the groups exactly once,
    /// not once per row (#997). The caller awaits the query first, so the clear and the adds run
    /// together on one thread: the old rows stay on screen while the query runs, and two loads
    /// that overlap cannot interleave their rows.
    /// </summary>
    internal void ReplaceItems(IEnumerable<Transcript> rows)
    {
        // The caller records what the new rows were loaded for once they are all in (#2099).
        _loadedFor = null;
        _suspendGroupRebuild = _reloadingRows = true;
        try
        {
            Items.Clear();
            foreach (var item in rows) Items.Add(item);
        }
        finally
        {
            _suspendGroupRebuild = false;
            RebuildGroups();
            _reloadingRows = false;
        }
    }

    /// <summary>
    /// Removes the deleted rows and rebuilds the groups once, not once per row (#1353): a Remove
    /// per row rebuilt every day group each time, which was O(n²) on a large bulk delete. Only the
    /// deleted rows are removed, so a partial delete never empties <see cref="Items"/> on the way
    /// (the list's visibility binds to its count). Walking backwards keeps each index valid.
    /// </summary>
    private void RemoveItems(IReadOnlySet<Guid> ids)
    {
        _suspendGroupRebuild = true;
        try
        {
            for (var index = Items.Count - 1; index >= 0; index--)
                if (ids.Contains(Items[index].Id)) Items.RemoveAt(index);
        }
        finally
        {
            _suspendGroupRebuild = false;
            RebuildGroups();
        }
    }

    /// <summary>
    /// A failed or cancelled load leaves the list empty, as it did when the clear ran before the
    /// query. Clear raises a reset, which rebuilds the groups, so no stale group is left behind.
    /// </summary>
    private void ClearAfterFailedLoad()
    {
        _loadedFor = null;
        Items.Clear();
        // Delete works on the selection, and no row is left on screen to say what it holds.
        UpdateSelection([]);
    }

    /// <summary>How many times <see cref="GroupedItems"/> was rebuilt; the tests pin one per load.</summary>
    internal int GroupRebuildCount { get; private set; }

    /// <summary>
    /// The local clock that decides Today and Yesterday. Tests pin it so a run near local
    /// midnight, or one that crosses it, groups the same way the test expects (#1354).
    /// </summary>
    internal Func<DateTime> LocalNow { get; set; } = () => DateTime.Now;

    /// <summary>
    /// Rebuilds <see cref="GroupedItems"/> from <see cref="Items"/>, inserting one
    /// <see cref="HistoryDateGroup"/> ahead of every new local day. The repository already
    /// returns newest first, so a single pass is enough.
    /// </summary>
    private void RebuildGroups()
    {
        GroupRebuildCount++;
        GroupedItems.Clear();
        _groupedToday = LocalNow().Date;
        DateTime? currentDay = null;
        foreach (var item in Items)
        {
            var day = item.Date.ToLocalTime().Date;
            if (currentDay != day)
            {
                currentDay = day;
                GroupedItems.Add(DayHeader(day, _groupedToday));
            }
            GroupedItems.Add(item);
        }
        Notify(nameof(IsEmpty));
        Notify(nameof(IsFilteredEmpty));
    }

    private static HistoryDateGroup DayHeader(DateTime day, DateTime today) =>
        day == today ? new("history.section.today", "Today")
        : day == today.AddDays(-1) ? new("history.section.yesterday", "Yesterday")
        : new(null, day.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture));

    public void SetRetryModes(IEnumerable<Mode> modes)
    {
        var selectedId = SelectedRetryMode?.Id;
        AvailableRetryModes.Clear();
        foreach (var mode in modes.OrderBy(item => item.SortOrder)) AvailableRetryModes.Add(mode);
        SelectedRetryMode = selectedId is null
            ? null
            : AvailableRetryModes.FirstOrDefault(item => item.Id == selectedId);
        Notify(nameof(SelectedRetryMode));
    }

    public async Task DeleteAsync(Transcript? transcript, CancellationToken cancellationToken = default)
    {
        UpdateSelection(transcript is null ? [] : [transcript]);
        await DeleteSelectedAsync(cancellationToken);
    }

    public async Task DeleteSelectedAsync(CancellationToken cancellationToken = default)
    {
        var selected = SelectedItems.ToArray();
        if (selected.Length == 0) { Status.Failure("history.no_selection", "Select one or more transcripts to delete."); return; }
        try
        {
            StopPlayback();
            var ids = selected.Select(item => item.Id).ToArray();
            var deletion = await _repository.DeleteManyAsync(ids, DeleteAudio, cancellationToken);
            if (deletion.TranscriptsDeleted == 0)
            {
                // Issue #2749: none of the selected rows is in the table any more, so another
                // writer removed them. Drop them as a delete would, and mark the rows stale so the
                // next visit queries again for anything else that writer changed. Then report, so
                // "no longer exists" is what the user reads.
                RemoveItems(ids.ToHashSet());
                UpdateSelection([]);
                MarkStale();
                Status.Failure("history.not_found", "The transcript no longer exists.");
                return;
            }
            RemoveItems(ids.ToHashSet());
            UpdateSelection([]);
            if (deletion.Warnings.Count == 0)
                Status.Success(DeleteAudio
                    ? $"{Plural.Count(deletion.TranscriptsDeleted, "transcript", "transcripts")} and {Plural.Count(deletion.AudioFilesDeleted, "audio file", "audio files")} deleted"
                    : $"{Plural.Count(deletion.TranscriptsDeleted, "transcript", "transcripts")} deleted; audio retained");
            else Status.Failure("history.audio_delete_failed", string.Join(" ", deletion.Warnings.Distinct()));
        }
        catch (OperationCanceledException) { Status.Failure("history.cancelled", "Delete cancelled"); }
        catch (Exception) { Status.Failure("history.delete_failed", "Could not delete the transcript."); }
    }

    public Task PlayAsync() => TogglePlaybackAsync();

    public Task TogglePlaybackAsync()
    {
        if (!IsPlaybackAvailable) { Status.Failure("history.audio_unavailable", "This transcript has no playable audio."); return Task.CompletedTask; }
        if (IsPlaying)
        {
            _playback!.Pause();
            IsPlaying = false;
            Status.Success("Playback paused");
        }
        else
        {
            if (PlaybackPositionSeconds >= PlaybackDurationSeconds && PlaybackDurationSeconds > 0)
                SetPlaybackPosition(0);
            _playback!.Play();
            IsPlaying = _playback.IsPlaying;
            Status.Success(IsPlaying ? "Playing recording" : "Playback could not start");
        }
        return Task.CompletedTask;
    }

    public async Task CopyAsync(CancellationToken cancellationToken = default)
    {
        if (_textInjection is null || Selected is null)
        { Status.Failure("history.copy_unavailable", "Select a transcript to copy."); return; }
        var copied = await _textInjection.CopyToClipboardAsync(IsEditing ? EditText : DetailText, cancellationToken);
        if (copied.IsFailure) { Status.Failure(copied.Error!.Code, copied.Error.Message); return; }
        ResetCopyFeedback();
        IsCopiedRecently = true;
        Notify(nameof(CopyLabel));
        _copyFeedback = new CancellationTokenSource();
        _ = ResetCopyFeedbackAfterDelayAsync(_copyFeedback.Token);
        Status.Success("Transcript copied");
    }

    public async Task RetryAsync(CancellationToken cancellationToken = default)
    {
        if ((_retry is null && _retryWithMode is null) || Selected is not { Status: TranscriptStatus.Failed } selected)
        {
            Status.Failure("history.retry_unavailable", "Only a failed transcription with retained audio can be retried.");
            return;
        }

        var selectedId = selected.Id;
        IsEditing = false;
        // The list still shows the row as failed while it runs.
        _retryingRow = selectedId;
        Notify(nameof(CanEdit));
        IsRetrying = true;
        try
        {
            var result = _retryWithMode is not null
                ? await _retryWithMode(selected, SelectedRetryMode, cancellationToken)
                : await _retry!(selected, cancellationToken);
            // The user kept the file job that runs: nothing was started, so nothing is said.
            if (TranscriptionWorkflow.IsBusyRefusal(result) && string.IsNullOrEmpty(result.Failure?.Message)) return;
            await RefreshAsync(CancellationToken.None);
            var refreshedSelection = Items.FirstOrDefault(item => item.Id == selectedId) ?? Items.FirstOrDefault();
            UpdateSelection(refreshedSelection is null ? [] : [refreshedSelection]);
            if (result.IsSuccess) Status.Success("Transcription retry completed");
            else if (result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled)
                Status.Failure("history.retry_cancelled", "Transcription retry cancelled");
            else Status.Failure("history.retry_failed", result.Failure?.Message ?? "The transcription retry failed.");
        }
        catch (OperationCanceledException)
        {
            await RefreshAsync(CancellationToken.None);
            var refreshedSelection = Items.FirstOrDefault(item => item.Id == selectedId) ?? Items.FirstOrDefault();
            UpdateSelection(refreshedSelection is null ? [] : [refreshedSelection]);
            Status.Failure("history.retry_cancelled", "Transcription retry cancelled");
        }
        catch (FileNotFoundException)
        {
            // The row's recording is gone (#3064). The same words as the detail pane's audio line.
            Status.Failure("history.retry_failed", LocalizedText.Format(
                Localize, "history.audio.notAvailable", "Audio file not available"));
        }
        catch (Exception) { Status.Failure("history.retry_failed", "The transcription retry failed."); }
        finally
        {
            _retryingRow = null;
            Notify(nameof(CanEdit));
            IsRetrying = false;
        }
    }

    public async Task RetryWithAsync(Mode mode, CancellationToken cancellationToken = default)
    {
        if (!CanRetryWith || Selected is not { } source) return;
        if (!File.Exists(source.AudioFilePath))
        {
            Status.Failure("history.retry_failed", LocalizedText.Format(
                Localize, "linux.history.retry.audio_missing", "Cannot retry: Audio file not found"));
            return;
        }
        IsRetrying = true;
        try
        {
            // The new row is the newest, so it comes first and is selected while it is transcribed.
            var result = await _retryInNewRow!(source, mode, id => Dispatch(() => _ = ShowNewRowAsync(id)), cancellationToken);
            if (TranscriptionWorkflow.IsBusyRefusal(result) && string.IsNullOrEmpty(result.Failure?.Message)) return;
            var shown = Selected?.Id;
            await SearchAsync(CancellationToken.None);
            if (Items.FirstOrDefault(item => item.Id == shown) is { } row) UpdateSelection([row]);
            if (result.IsSuccess) Status.Success("Transcription retry completed");
            else if (result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled)
                Status.Failure("history.retry_cancelled", "Transcription retry cancelled");
            else Status.Failure("history.retry_failed", result.Failure?.Message ?? "The transcription retry failed.");
        }
        catch (Exception) { Status.Failure("history.retry_failed", "The transcription retry failed."); }
        finally { IsRetrying = false; }
    }

    private async Task ShowNewRowAsync(Guid id)
    {
        // Without it the row shows at the end.
        try { await ApplySavedAsync(id, CancellationToken.None); }
        catch (Exception) { MarkStale(); }
    }

    private void NotifyDetail()
    {
        Notify(nameof(HasRawTranscript));
        Notify(nameof(CanShowRawTranscript));
        Notify(nameof(CanEdit));
        Notify(nameof(DetailText));
        Notify(nameof(DetailLabel));
        Notify(nameof(ShowFailureReason));
    }

    private void LoadSelectedPlayback()
    {
        StopPlayback();
        PlaybackLoadFailed = false;
        SetPlaybackPosition(0);
        PlaybackDurationSeconds = 0;
        Notify(nameof(FormattedPlaybackDuration));
        Notify(nameof(FormattedPlayback));
        HasTrimmedAudio = Selected is { AudioFilePath: { } original, TrimmedAudioFilePath: { } trimmed }
            && File.Exists(original) && File.Exists(trimmed);
        Notify(nameof(PlaybackPath));
        if (_playback is null || PlaybackPath is not { } path) { RefreshPlaybackCommands(); return; }
        var loaded = _playback.Load(path);
        // The detail pane's audio line reports this, so it stays out of Status, the page's error line.
        if (loaded.IsFailure) PlaybackLoadFailed = File.Exists(path);
        else
        {
            PlaybackDurationSeconds = _playback.TotalDuration.TotalSeconds;
            Notify(nameof(FormattedPlaybackDuration));
        Notify(nameof(FormattedPlayback));
        }
        RefreshPlaybackCommands();
    }

    private void StopPlayback()
    {
        _playback?.Stop();
        IsPlaying = false;
        SetPlaybackPosition(0);
        RefreshPlaybackCommands();
    }

    private void SetPlaybackPosition(double seconds)
    {
        if (Math.Abs(_playbackPositionSeconds - seconds) > 0.0001)
        {
            _playbackPositionSeconds = seconds;
            Notify(nameof(PlaybackPositionSeconds));
            Notify(nameof(FormattedPlaybackPosition));
            Notify(nameof(FormattedPlayback));
        }
    }

    private void OnPlaybackPositionChanged(object? sender, TimeSpan position) => Dispatch(() => SetPlaybackPosition(position.TotalSeconds));
    private void OnPlaybackDurationReady(object? sender, TimeSpan duration) => Dispatch(() =>
    {
        PlaybackDurationSeconds = duration.TotalSeconds;
        Notify(nameof(FormattedPlaybackDuration));
        Notify(nameof(FormattedPlayback));
    });
    private void OnPlaybackEnded(object? sender, EventArgs args) => Dispatch(() =>
    {
        IsPlaying = false;
        SetPlaybackPosition(0);
        Status.Success("Playback finished");
    });
    private void OnPlaybackFailed(object? sender, PlatformError error) => Dispatch(() =>
    {
        IsPlaying = false;
        PlaybackLoadFailed = true;
        SetPlaybackPosition(0);
        RefreshPlaybackCommands();
    });
    private void Dispatch(Action action)
    {
        if (_disposed) return;
        if (_synchronizationContext is null || SynchronizationContext.Current == _synchronizationContext) action();
        else _synchronizationContext.Post(_ => { if (!_disposed) action(); }, null);
    }
    private void RefreshPlaybackCommands()
    {
        Notify(nameof(IsPlaybackAvailable));
        Notify(nameof(ShowAudioUnavailableMessage));
        ((AsyncCommand)PlayCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)StopPlaybackCommand).RaiseCanExecuteChanged();
        ((AsyncCommand)CopyCommand).RaiseCanExecuteChanged();
    }
    private async Task ResetCopyFeedbackAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);
            Dispatch(() => { IsCopiedRecently = false; Notify(nameof(CopyLabel)); });
        }
        catch (OperationCanceledException) { }
    }
    private void ResetCopyFeedback()
    {
        _copyFeedback?.Cancel();
        _copyFeedback?.Dispose();
        _copyFeedback = null;
        IsCopiedRecently = false;
        Notify(nameof(CopyLabel));
    }
    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"m\:ss");

    private static DateTime LocalDateStartUtc(DateTimeOffset value, int dayOffset = 0)
    {
        var localDate = new DateTime(value.Year, value.Month, value.Day).AddDays(dayOffset);
        return new DateTimeOffset(localDate, TimeZoneInfo.Local.GetUtcOffset(localDate)).UtcDateTime;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetCopyFeedback();
        if (_playback is not null)
        {
            _playback.PlaybackEnded -= OnPlaybackEnded;
            _playback.PositionChanged -= OnPlaybackPositionChanged;
            _playback.DurationReady -= OnPlaybackDurationReady;
            _playback.PlaybackFailed -= OnPlaybackFailed;
            _playback.Stop();
        }
    }
}
