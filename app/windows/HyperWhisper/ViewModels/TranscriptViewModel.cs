using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;

namespace HyperWhisper.ViewModels;

/// <summary>
/// TRANSCRIPT VIEW MODEL
///
/// Wraps a Transcript entity with UI-specific properties and computed values.
/// Used by HistoryViewModel for display in the list and detail views.
///
/// DESIGN NOTES:
/// - Mirrors all Transcript properties as observable
/// - Adds UI state properties (IsSelected, IsRetrying, IsDeleting)
/// - Provides computed properties for formatted display
/// - Immutable source ID for stable selection tracking
/// </summary>
public partial class TranscriptViewModel : ObservableObject
{
    // =========================================================================
    // SOURCE ENTITY
    // =========================================================================

    /// <summary>The underlying Transcript entity.</summary>
    private readonly Transcript _source;

    /// <summary>Stable ID for selection tracking (doesn't change).</summary>
    public Guid Id => _source.Id;

    // =========================================================================
    // OBSERVABLE PROPERTIES FROM ENTITY
    // =========================================================================

    [ObservableProperty]
    private string _text = "";

    /// <summary>
    /// Option A's label for this row (logo + model + route badge), from the model saved WITH the
    /// recording. Null for a row saved before December 2026: it keeps its
    /// <see cref="TranscriptionProvider"/> badge and nothing is guessed for it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranscriptionLabel))]
    private HyperWhisper.PortableApplication.TranscriptionLabel? _transcriptionLabel;

    /// <summary>True when the row saved its model; the legacy provider badge hides then.</summary>
    public bool HasTranscriptionLabel => TranscriptionLabel is not null;

    /// <summary>The legacy provider text, only when there is no saved model label.</summary>
    public string? LegacyTranscriptionProvider => HasTranscriptionLabel ? null : TranscriptionProvider;

    partial void OnTranscriptionProviderChanged(string? value) => OnPropertyChanged(nameof(LegacyTranscriptionProvider));

    partial void OnTranscriptionLabelChanged(HyperWhisper.PortableApplication.TranscriptionLabel? value) =>
        OnPropertyChanged(nameof(LegacyTranscriptionProvider));

    private static HyperWhisper.PortableApplication.TranscriptionLabel? SafeHistoryLabel(Transcript transcript)
    {
        try { return HyperWhisper.PortableApplication.TranscriptionLabels.ForHistory(transcript); }
        catch (Exception) { return null; }
    }

    [ObservableProperty]
    private string? _transcribedText;

    [ObservableProperty]
    private string? _postProcessedText;

    [ObservableProperty]
    private DateTime _date;

    [ObservableProperty]
    private double _duration;

    [ObservableProperty]
    private string? _mode;

    [ObservableProperty]
    private string? _audioFilePath;

    /// <summary>The recording without its silence, or null. Written by the history service only.</summary>
    public string? TrimmedAudioFilePath => _source.TrimmedAudioFilePath;

    [ObservableProperty]
    private TranscriptStatus _status;

    [ObservableProperty]
    private string? _failedReason;

    [ObservableProperty]
    private string? _transcriptionProvider;

    [ObservableProperty]
    private string? _postProcessingProvider;

    [ObservableProperty]
    private int _retryCount;

    [ObservableProperty]
    private DateTime? _lastRetryDate;

    // =========================================================================
    // UI STATE PROPERTIES
    // =========================================================================

    /// <summary>Whether this transcript is selected in the list.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Whether a retry operation is in progress.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryNow))]
    [NotifyPropertyChangedFor(nameof(CanTranscribeAgain))]
    private bool _isRetrying;

    /// <summary>Whether a delete operation is in progress.</summary>
    [ObservableProperty]
    private bool _isDeleting;

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    public TranscriptViewModel(Transcript source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        CopyFromSource();
    }

    /// <summary>
    /// Updates the view model from the source entity.
    /// Called when the transcript is updated in HistoryService.
    /// </summary>
    public void Refresh()
    {
        CopyFromSource();
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(FormattedTime));
        OnPropertyChanged(nameof(FormattedDuration));
        OnPropertyChanged(nameof(FormattedDate));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsProcessing));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(HasRawText));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanRetryNow));
        OnPropertyChanged(nameof(CanTranscribeAgain));
        OnPropertyChanged(nameof(HasAudio));
        OnPropertyChanged(nameof(HasTrimmedAudio));
        OnPropertyChanged(nameof(DisplayText));
    }

    private void CopyFromSource()
    {
        Text = _source.Text;
        TranscribedText = _source.TranscribedText;
        PostProcessedText = _source.PostProcessedText;
        Date = _source.Date;
        Duration = _source.Duration;
        Mode = _source.Mode;
        AudioFilePath = _source.AudioFilePath;
        Status = _source.Status;
        FailedReason = _source.FailedReason;
        TranscriptionProvider = _source.TranscriptionProvider;
        TranscriptionLabel = SafeHistoryLabel(_source);
        PostProcessingProvider = _source.PostProcessingProvider;
        RetryCount = _source.RetryCount;
        LastRetryDate = _source.LastRetryDate;
    }

    /// <summary>
    /// Absorbs a freshly-persisted entity for this transcript and refreshes.
    ///
    /// Callers handling <c>HistoryService.TranscriptUpdated</c> MUST
    /// use this instead of <see cref="ToEntity"/>. That event frequently carries the
    /// very instance <see cref="_source"/> already points at — <c>MainViewModel</c>
    /// passes its live transcript straight to <c>HistoryService.UpdateTranscript</c>,
    /// which forwards it to subscribers — and <see cref="ToEntity"/> is a save-back:
    /// it writes this view model's (stale) snapshot INTO the entity. On the aliased
    /// path that reverts the entity to whatever it looked like when this view model
    /// was constructed, i.e. Processing with no text.
    /// </summary>
    public void ApplyUpdate(Transcript updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        // Self-assignment when aliased; a genuine copy otherwise (e.g. an entity
        // re-read from the DB). Either way the source ends up holding the fresh
        // values, never this view model's stale ones.
        if (!ReferenceEquals(_source, updated))
        {
            _source.RecordingId = updated.RecordingId;
            _source.Text = updated.Text;
            _source.TranscribedText = updated.TranscribedText;
            _source.PostProcessedText = updated.PostProcessedText;
            // A background compression re-points a row at its M4A with a re-read row
            // (#1499). Without this, a later edit's ToEntity would write the deleted
            // WAV path back.
            _source.AudioFilePath = updated.AudioFilePath;
            _source.TrimmedAudioFilePath = updated.TrimmedAudioFilePath;
            _source.Status = updated.Status;
            _source.FailedReason = updated.FailedReason;
            _source.TranscriptionProvider = updated.TranscriptionProvider;
            _source.TranscriptionRoute = updated.TranscriptionRoute;
            _source.TranscriptionVendor = updated.TranscriptionVendor;
            _source.TranscriptionModelId = updated.TranscriptionModelId;
            _source.TranscriptionModelName = updated.TranscriptionModelName;
            _source.PostProcessingProvider = updated.PostProcessingProvider;
            _source.RetryCount = updated.RetryCount;
            _source.LastRetryDate = updated.LastRetryDate;
        }

        Refresh();
    }

    /// <summary>
    /// Flushes this view model's state INTO the underlying entity and returns it.
    /// Used when saving user edits back to HistoryService.
    ///
    /// WARNING: this is a write, not a getter. Never call it to obtain the entity
    /// for a refresh — see <see cref="ApplyUpdate"/>.
    /// </summary>
    public Transcript ToEntity()
    {
        _source.Text = Text;
        _source.TranscribedText = TranscribedText;
        _source.PostProcessedText = PostProcessedText;
        _source.Date = Date;
        _source.Duration = Duration;
        _source.Mode = Mode;
        _source.AudioFilePath = AudioFilePath;
        _source.Status = Status;
        _source.FailedReason = FailedReason;
        _source.TranscriptionProvider = TranscriptionProvider;
        _source.PostProcessingProvider = PostProcessingProvider;
        _source.RetryCount = RetryCount;
        _source.LastRetryDate = LastRetryDate;
        return _source;
    }

    // =========================================================================
    // COMPUTED PROPERTIES - DISPLAY
    // =========================================================================

    /// <summary>
    /// Truncated text preview for the list view (max 100 chars, 2 lines).
    /// </summary>
    public string PreviewText
    {
        get
        {
            if (string.IsNullOrEmpty(Text)) return "";

            // Remove newlines for preview and truncate
            var preview = Text.Replace('\n', ' ').Replace('\r', ' ');
            if (preview.Length > 100)
            {
                preview = preview[..100] + "...";
            }
            return preview;
        }
    }

    /// <summary>
    /// Time formatted for list display (e.g., "2:30 PM").
    /// </summary>
    public string FormattedTime => Date.ToLocalTime().ToString("h:mm tt");

    /// <summary>
    /// Duration formatted as "Xm Ys" (e.g., "2m 15s").
    /// </summary>
    public string FormattedDuration
    {
        get
        {
            var span = TimeSpan.FromSeconds(Duration);
            if (span.TotalMinutes >= 1)
            {
                return $"{(int)span.TotalMinutes}m {span.Seconds}s";
            }
            return $"{span.Seconds}s";
        }
    }

    /// <summary>
    /// Full date/time for detail view header.
    /// </summary>
    public string FormattedDate => Date.ToLocalTime().ToString("dddd, MMMM d, yyyy, h:mm tt");

    /// <summary>
    /// Group header for ICollectionView grouping.
    /// Returns "Today", "Yesterday", or a formatted date string.
    /// Used by the ListBox GroupStyle to display date section headers.
    /// </summary>
    public string GroupHeader
    {
        get
        {
            var localDate = Date.ToLocalTime().Date;
            var today = DateTime.Now.Date;
            var yesterday = today.AddDays(-1);

            if (localDate == today) return Loc.S("history.section.today");
            if (localDate == yesterday) return Loc.S("history.section.yesterday");
            return localDate.ToString("MMMM d, yyyy");
        }
    }

    /// <summary>
    /// Raises PropertyChanged for <see cref="GroupHeader"/>. Called by the
    /// midnight timer in HistoryViewModel so "Today" / "Yesterday" labels
    /// re-evaluate without the user reopening the app.
    /// </summary>
    public void RefreshGroupHeader() => OnPropertyChanged(nameof(GroupHeader));

    /// <summary>
    /// Text to display based on whether raw or processed is requested.
    /// </summary>
    public string DisplayText => Text;

    /// <summary>
    /// Gets the text to display when showing raw transcription.
    /// </summary>
    public string RawDisplayText => TranscribedText ?? Text;

    /// <summary>
    /// Gets the text to display when showing processed transcription.
    /// </summary>
    public string ProcessedDisplayText => PostProcessedText ?? Text;

    // =========================================================================
    // COMPUTED PROPERTIES - STATUS
    // =========================================================================

    /// <summary>Whether transcription failed.</summary>
    public bool IsFailed => Status == TranscriptStatus.Failed;

    /// <summary>Whether transcription is in progress.</summary>
    public bool IsProcessing => Status == TranscriptStatus.Processing;

    /// <summary>Whether transcription completed successfully.</summary>
    public bool IsCompleted => Status == TranscriptStatus.Completed;

    /// <summary>
    /// Whether the transcript has both raw and processed text available.
    /// Used to show/hide the raw/processed toggle button.
    /// </summary>
    public bool HasRawText =>
        !string.IsNullOrEmpty(TranscribedText) &&
        !string.IsNullOrEmpty(PostProcessedText) &&
        TranscribedText != PostProcessedText;

    /// <summary>
    /// Whether the transcript can be retried.
    /// Requires failed status and existing audio file.
    /// </summary>
    public bool CanRetry =>
        IsFailed &&
        !string.IsNullOrEmpty(AudioFilePath) &&
        File.Exists(AudioFilePath);

    /// <summary>Whether the menu's Retry does something now.</summary>
    public bool CanRetryNow => CanRetry && !IsRetrying;

    /// <summary>
    /// Whether "Retry With..." is offered: any row whose audio is still there, failed or not.
    /// </summary>
    public bool CanTranscribeAgain => HasAudio && !IsRetrying;

    /// <summary>
    /// Whether audio playback is available.
    /// Requires existing audio file path.
    /// </summary>
    public bool HasAudio =>
        !string.IsNullOrEmpty(AudioFilePath) &&
        File.Exists(AudioFilePath);

    /// <summary>Whether the recording can also be played without its silence.</summary>
    public bool HasTrimmedAudio =>
        !string.IsNullOrEmpty(TrimmedAudioFilePath) &&
        File.Exists(TrimmedAudioFilePath);

    /// <summary>
    /// Whether retry info should be displayed (retry count > 0).
    /// </summary>
    public bool HasRetryInfo => RetryCount > 0;

}
