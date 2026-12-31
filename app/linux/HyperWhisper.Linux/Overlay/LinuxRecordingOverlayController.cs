using System.Globalization;
using HyperWhisper.ModelManagement;

namespace HyperWhisper.Linux.Overlay;

/// <summary>
/// Content-free overlay state controller. Its public event methods accept only
/// named states, bounded mode labels, and normalized error categories.
/// Rendering is best-effort and never allowed to fail the speech workflow.
/// </summary>
public sealed class LinuxRecordingOverlayController : IDisposable
{
    private static readonly TimeSpan ModeToastDuration = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ErrorDuration = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CancelledDuration = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CompletionDuration = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan CopiedLabelDuration = TimeSpan.FromMilliseconds(1500);
    private readonly object _gate = new();
    private readonly ILinuxOverlayDispatcher _dispatcher;
    private readonly ILinuxRecordingOverlaySurface _surface;
    private readonly ILinuxOverlayDelay _delay;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, string> _text;
    private readonly Timer? _durationTimer;
    private readonly LocalModelLoadActivity _modelLoads;
    private CancellationTokenSource? _transient;
    private DateTimeOffset? _recordingStarted;
    private LinuxOverlayModeLabel _recordingMode = LinuxOverlayModeLabel.Create(null);
    private double _audioLevel;
    // "No sound from {mic}" (#2411): the microphone the recording hears nothing from, else null.
    // It replaces the live face's status line; the levels, stop target and duration stay.
    private LinuxOverlayMicrophoneLabel? _micSilence;
    // What an active recording is showing, owned here under _gate (#1245). Ticks repaint only Live.
    private RecordingFace _face;
    private bool _cleaningUp;
    // A face that stays until the user closes it or records again: Copy and Close, or Retry and Close.
    // A mode toast covers it for a moment, then it comes back.
    private LinuxRecordingOverlaySnapshot? _stays;
    private long _generation;
    private bool _disposed;

    internal LinuxRecordingOverlayController(
        LinuxRecordingOverlayViewModel viewModel,
        ILinuxOverlayDispatcher dispatcher,
        ILinuxRecordingOverlaySurface surface,
        Func<string, string> text,
        LocalModelLoadActivity? modelLoads = null)
        : this(viewModel, dispatcher, surface, new SystemLinuxOverlayDelay(),
            () => DateTimeOffset.UtcNow, startDurationTimer: true, text, modelLoads) { }

    internal LinuxRecordingOverlayController(
        LinuxRecordingOverlayViewModel viewModel,
        ILinuxOverlayDispatcher dispatcher,
        ILinuxRecordingOverlaySurface surface,
        ILinuxOverlayDelay delay,
        Func<DateTimeOffset> clock,
        bool startDurationTimer,
        Func<string, string> text,
        LocalModelLoadActivity? modelLoads = null)
    {
        ViewModel = viewModel;
        _dispatcher = dispatcher;
        _surface = surface;
        _delay = delay;
        _clock = clock;
        _text = text ?? throw new ArgumentNullException(nameof(text));
        if (startDurationTimer)
            _durationTimer = new Timer(_ => TickDuration(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        // "Loading model…" while a dictation waits on a local model cold load (macOS #3151).
        _modelLoads = modelLoads ?? LocalModelLoadActivity.Shared;
        _modelLoads.Changed += OnModelLoadsChanged;
    }

    public LinuxRecordingOverlayViewModel ViewModel { get; }
    internal ILinuxRecordingOverlaySurface Surface => _surface;

    public void ShowRecording(LinuxOverlayModeLabel mode)
    {
        lock (_gate)
        {
            if (_disposed) return;
            CancelTransientLocked();
            _stays = null;
            _recordingMode = mode;
            _recordingStarted = _clock();
            _micSilence = null;
            _face = RecordingFace.Live;
            _audioLevel = 0;
            ApplyLocked(RecordingSnapshotLocked());
        }
    }

    public void UpdateAudioLevel(float level)
    {
        lock (_gate)
        {
            if (_disposed || _recordingStarted is null) return;
            _audioLevel = WaveformLevel(level);
            // A level tick repaints only the live pill, never a cancel confirmation or a mode toast (#1245).
            if (_face == RecordingFace.Live) ApplyLocked(RecordingSnapshotLocked());
        }
    }

    /// <summary>The waveform's 0-1 level for a capture level (the chunk's mean |sample| over full scale).</summary>
    /// <remarks>
    /// macOS maps the mic's average power in dBFS linearly from -60 dB (0) to 0 dB (1) (SimpleRecorder's
    /// minDb/maxDb). This does the same, so the same voice
    /// gives the same wave: normal speech near -22 dBFS reads about 0.6, a mid-to-tall wave, where the old
    /// linear gain (level x 3.25) gave about 0.2, a flat one. The mean |sample| runs about 1-2 dB under
    /// the RMS for speech, which is small against the 60 dB span.
    /// </remarks>
    internal static double WaveformLevel(float level)
    {
        if (!float.IsFinite(level) || level <= 0) return 0;
        var decibels = 20 * Math.Log10(level);
        return Math.Clamp((decibels - MinimumDecibels) / -MinimumDecibels, 0, 1);
    }

    private const double MinimumDecibels = -60;

    /// <summary>The recording has heard nothing from <paramref name="microphone"/> for 2 s (#2411).</summary>
    public void ShowMicSilence(LinuxOverlayMicrophoneLabel microphone)
    {
        lock (_gate)
        {
            if (_disposed || _recordingStarted is null || _micSilence == microphone) return;
            _micSilence = microphone;
            // A cancel prompt or mode toast keeps its face; the warning shows when the live face resumes.
            if (_face == RecordingFace.Live) ApplyLocked(RecordingSnapshotLocked());
        }
    }

    /// <summary>The microphone was heard, or the recording ended: the live face's own status returns.</summary>
    public void HideMicSilence()
    {
        lock (_gate)
        {
            if (_disposed || _micSilence is null) return;
            _micSilence = null;
            if (_recordingStarted is not null && _face == RecordingFace.Live) ApplyLocked(RecordingSnapshotLocked());
        }
    }

    public void ShowTranscribing()
    {
        lock (_gate)
        {
            if (_disposed) return;
            CancelTransientLocked();
            _recordingStarted = null;
            _micSilence = null;
            // A dictation may wait on a local model cold load: "Loading model…" (macOS #3151).
            _face = RecordingFace.Transcribing;
            _cleaningUp = false;
            _stays = null;
            ApplyLocked(TranscribingSnapshotLocked());
        }
    }

    /// <summary>"Enhancing…": the words are there and the mode's clean-up runs.</summary>
    public void ShowCleaningUp()
    {
        lock (_gate)
        {
            if (_disposed || _face != RecordingFace.Transcribing || _cleaningUp) return;
            _cleaningUp = true;
            ApplyLocked(TranscribingSnapshotLocked());
        }
    }

    /// <summary>The recording could not be read. It is kept, and the bar stays with Retry and Close.</summary>
    public void ShowRetry() => ShowStaying(LinuxRecordingOverlayState.Retry, _text("recording.retry.pending"), string.Empty);

    /// <summary>"Copied!" on the Copy button for 1.5 s, as on macOS.</summary>
    public void ConfirmCopied()
    {
        lock (_gate)
        {
            if (_disposed || _face != RecordingFace.Staying || _stays is not { State: not LinuxRecordingOverlayState.Retry } stays) return;
            ApplyLocked(stays with { CopyText = _text("recording.copy.copied") });
            StartTransientLocked(CopiedLabelDuration, () => ApplyLocked(stays));
        }
    }

    private void ShowStaying(LinuxRecordingOverlayState state, string status, string copyText)
    {
        lock (_gate)
        {
            if (_disposed) return;
            CancelTransientLocked();
            _recordingStarted = null;
            _micSilence = null;
            _audioLevel = 0;
            _face = RecordingFace.Staying;
            _stays = new(state, true, status, string.Empty, ViewModel.DurationText, CopyText: copyText);
            ApplyLocked(_stays);
        }
    }

    /// <summary>
    /// A local model load started or ended, on the loading thread. Repaints only the batch
    /// transcribing face; every other face (an error, a completion, a mode toast, a live
    /// recording) is a status a model load never overwrites. The paint is posted to the UI
    /// thread by <see cref="ApplyLocked"/>, and <see cref="LocalModelLoadActivity.IsLoading"/> is
    /// re-read under the gate, so the last change to run paints the current truth.
    /// </summary>
    private void OnModelLoadsChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || _face != RecordingFace.Transcribing) return;
            ApplyLocked(TranscribingSnapshotLocked());
        }
    }

    private LinuxRecordingOverlaySnapshot TranscribingSnapshotLocked()
    {
        var key = LinuxTranscribingStatus.LocalizationKey(
            _face == RecordingFace.Transcribing && _modelLoads.IsLoading, _cleaningUp);
        return new(LinuxRecordingOverlayState.Transcribing, true, _text(key), string.Empty, ViewModel.DurationText);
    }

    public void ShowError(LinuxRecordingOverlayError error, double? creditsCharged = null)
    {
        var message = error switch
        {
            LinuxRecordingOverlayError.MicrophoneUnavailable => _text("linux.overlay.error.microphone"),
            LinuxRecordingOverlayError.RecordingFailed => _text("linux.overlay.error.recording"),
            LinuxRecordingOverlayError.TranscriptionFailed => _text("linux.overlay.error.transcription"),
            LinuxRecordingOverlayError.NoSpeechDetected when creditsCharged is > 0 =>
                string.Format(CultureInfo.CurrentCulture, _text("linux.overlay.error.no_speech_charged"), creditsCharged),
            LinuxRecordingOverlayError.NoSpeechDetected => _text("linux.overlay.error.no_speech"),
            LinuxRecordingOverlayError.ProviderUnavailable => _text("linux.overlay.error.provider"),
            LinuxRecordingOverlayError.PermissionDenied => _text("linux.overlay.error.permission"),
            _ => _text("linux.overlay.error.unknown"),
        };
        lock (_gate)
        {
            if (_disposed) return;
            CancelTransientLocked();
            _recordingStarted = null;
            _micSilence = null;
            _face = RecordingFace.None;
            _stays = null;
            ApplyLocked(new(LinuxRecordingOverlayState.Error, true, message, string.Empty, ViewModel.DurationText));
            StartTransientLocked(ErrorDuration, HideLocked);
        }
    }

    public void ShowModeChanged(LinuxOverlayModeLabel mode)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _recordingMode = mode;
            // A pending cancel confirmation stays up: the toast would hide its Yes/No buttons while the
            // session still holds the prompt open. The new mode shows when the recording resumes.
            if (_face == RecordingFace.CancelConfirmation) return;
            CancelTransientLocked();
            // Not recording (e.g. transcribing): the toast is not a face a model load may repaint.
            _face = _recordingStarted is not null ? RecordingFace.ModeToast : RecordingFace.None;
            ApplyLocked(new(LinuxRecordingOverlayState.ModeChanged, true, _text("linux.overlay.mode_changed"),
                mode.Value, _recordingStarted is null ? LinuxRecordingOverlayViewModel.HiddenSnapshot.DurationText
                    : RecordingSnapshotLocked().DurationText));
            StartTransientLocked(ModeToastDuration, ResumeAfterModeToastLocked);
        }
    }

    public void Cancel() => Cancel(fileTranscription: false);

    internal void Cancel(bool fileTranscription)
    {
        lock (_gate)
        {
            if (_disposed) return;
            CancelTransientLocked();
            _recordingStarted = null;
            _micSilence = null;
            _face = RecordingFace.None;
            _stays = null;
            ApplyLocked(new(LinuxRecordingOverlayState.Cancelled, true,
                _text(fileTranscription ? "status.fileTranscriptionCancelled" : "status.recordingCancelled"),
                string.Empty, ViewModel.DurationText));
            StartTransientLocked(CancelledDuration, HideLocked);
        }
    }

    public void ShowCancelConfirmation()
    {
        lock (_gate)
        {
            if (_disposed || _recordingStarted is null) return;
            CancelTransientLocked();
            _face = RecordingFace.CancelConfirmation;
            ApplyLocked(new(LinuxRecordingOverlayState.CancelConfirmation, true, _text("recording.cancel.prompt"),
                string.Empty, RecordingSnapshotLocked().DurationText));
        }
    }

    public void DismissCancelConfirmation()
    {
        lock (_gate)
        {
            if (_disposed || _recordingStarted is null || _face != RecordingFace.CancelConfirmation) return;
            CancelTransientLocked();
            _face = RecordingFace.Live;
            ApplyLocked(RecordingSnapshotLocked());
        }
    }

    public void ShowCompletion(LinuxRecordingOverlayCompletion completion)
    {
        // Every completion card says where the text went. A trial's went nowhere.
        if (completion == LinuxRecordingOverlayCompletion.ShownInApp)
        {
            Hide();
            return;
        }
        // The text is on the clipboard and nowhere else. The bar says so on its Copy button, then
        // stays with Copy and Close (macOS transcriptionPasteFailed).
        if (completion is LinuxRecordingOverlayCompletion.Copied or LinuxRecordingOverlayCompletion.SecureField)
        {
            var secure = completion == LinuxRecordingOverlayCompletion.SecureField;
            ShowStaying(secure ? LinuxRecordingOverlayState.SecureField : LinuxRecordingOverlayState.Copied,
                _text(secure ? "linux.overlay.secure_field" : "recording.copy.copied"), _text("common.copy"));
            ConfirmCopied();
            return;
        }
        var (state, text) = completion == LinuxRecordingOverlayCompletion.Pasted
            ? (LinuxRecordingOverlayState.Pasted, _text("recording.success.pasted"))
            : (LinuxRecordingOverlayState.Error, _text("linux.overlay.error.copy"));
        // A failed delivery stays up as long as any other error, so it is not missed (#1703).
        var duration = completion == LinuxRecordingOverlayCompletion.CopyFailed ? ErrorDuration : CompletionDuration;
        lock (_gate)
        {
            if (_disposed) return;
            CancelTransientLocked();
            _recordingStarted = null;
            _micSilence = null;
            _face = RecordingFace.None;
            _stays = null;
            _audioLevel = 0;
            ApplyLocked(new(state, true, text, string.Empty, ViewModel.DurationText));
            StartTransientLocked(duration, HideLocked);
        }
    }

    public void Hide()
    {
        lock (_gate)
        {
            if (_disposed) return;
            HideLocked();
        }
    }

    /// <summary>UI thread only. The next state shows the surface again (#3349).</summary>
    internal bool ReleaseFocus()
    {
        lock (_gate) return !_disposed && _surface.ReleaseFocusBestEffort();
    }

    internal void TickDuration()
    {
        lock (_gate)
        {
            // Controller state, not ViewModel.State: the view model lags behind posts still queued for the UI thread.
            if (!_disposed && _recordingStarted is not null && _face == RecordingFace.Live)
                ApplyLocked(RecordingSnapshotLocked());
        }
    }

    private void HideLocked()
    {
        CancelTransientLocked();
        _recordingStarted = null;
        _micSilence = null;
        _face = RecordingFace.None;
        _stays = null;
        ApplyLocked(LinuxRecordingOverlayViewModel.HiddenSnapshot);
    }

    /// <summary>Resumes from the CURRENT state when the toast expires, never from a snapshot cached at toast time.</summary>
    private void ResumeAfterModeToastLocked()
    {
        if (_recordingStarted is null)
        {
            if (_stays is { } stays)
            {
                _face = RecordingFace.Staying;
                ApplyLocked(stays);
            }
            else HideLocked();
            return;
        }
        if (_face != RecordingFace.ModeToast) return;
        _face = RecordingFace.Live;
        ApplyLocked(RecordingSnapshotLocked());
    }

    private LinuxRecordingOverlaySnapshot RecordingSnapshotLocked()
    {
        var elapsed = _recordingStarted is null ? TimeSpan.Zero : _clock() - _recordingStarted.Value;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var totalHours = Math.Min(99, (int)elapsed.TotalHours);
        var duration = totalHours > 0
            ? $"{totalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        var status = _text("linux.overlay.recording");
        if (_micSilence is { } microphone)
        {
            var name = microphone.Value.Length > 0 ? microphone.Value : _text("menu.microphone");
            status = string.Format(CultureInfo.CurrentCulture, _text("recording.warning.micSilent"), name);
        }
        return new(LinuxRecordingOverlayState.Recording,
            true, status, _recordingMode.Value, duration, _audioLevel,
            MicSilent: _micSilence is not null);
    }

    private void StartTransientLocked(TimeSpan duration, Action completionLocked)
    {
        CancelTransientLocked();
        var cancellation = _transient = new CancellationTokenSource();
        _ = CompleteTransientAsync(duration, completionLocked, cancellation);
    }

    private async Task CompleteTransientAsync(TimeSpan duration, Action completionLocked,
        CancellationTokenSource cancellation)
    {
        try
        {
            await _delay.WaitAsync(duration, cancellation.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || _transient != cancellation) return;
                _transient = null;
                // Under the gate, so no state change can land between this check and the repaint.
                completionLocked();
            }
        }
        catch (OperationCanceledException) { }
        catch { /* Overlay timing cannot fail transcription. */ }
        finally { cancellation.Dispose(); }
    }

    /// <summary>
    /// Call with <c>_gate</c> held. Each paint takes a generation number; a post that reaches the UI thread after a
    /// newer one was issued is dropped, so a threadpool tick queued before a UI-thread paint cannot land on top of it.
    /// </summary>
    private void ApplyLocked(LinuxRecordingOverlaySnapshot snapshot)
    {
        var generation = ++_generation;
        try
        {
            _dispatcher.Post(() =>
            {
                try
                {
                    lock (_gate)
                    {
                        if (_disposed || generation != _generation) return;
                        ViewModel.Apply(snapshot);
                        if (snapshot.IsVisible) _surface.ShowBestEffort();
                        else _surface.HideBestEffort();
                    }
                }
                catch { /* Rendering is best-effort. */ }
            });
        }
        catch { /* Dispatch is best-effort. */ }
    }

    private void CancelTransientLocked()
    {
        var transient = _transient;
        _transient = null;
        try { transient?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CancelTransientLocked();
            _recordingStarted = null;
            _micSilence = null;
            _face = RecordingFace.None;
        }
        _modelLoads.Changed -= OnModelLoadsChanged;
        _durationTimer?.Dispose();
        try { _dispatcher.Post(() => { try { _surface.HideBestEffort(); _surface.Dispose(); } catch { } }); }
        catch { try { _surface.Dispose(); } catch { } }
    }

    // Transcribing is the batch "Transcribing…"/"Loading model…" face: the only one a model load repaints.
    private enum RecordingFace { None, Live, CancelConfirmation, ModeToast, Transcribing, Staying }
}
