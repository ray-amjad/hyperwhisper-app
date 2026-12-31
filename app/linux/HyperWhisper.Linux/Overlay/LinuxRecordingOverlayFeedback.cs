namespace HyperWhisper.Linux.Overlay;

internal interface ILinuxRecordingOverlayFeedback : IDisposable
{
    void RecordingStarted(LinuxOverlayModeLabel mode);
    void AudioLevelChanged(float level);
    void Transcribing();
    /// <summary>The words are there and the mode's clean-up runs.</summary>
    void CleaningUp();
    /// <summary>The recording could not be read: the bar stays with Retry and Close.</summary>
    void RetryOffered();
    /// <summary>The bar's Copy worked.</summary>
    void CopyConfirmed();
    void Completed(LinuxRecordingOverlayCompletion completion);
    void CancelConfirmationRequested();
    void CancelConfirmationDismissed();
    void Cancelled(bool fileTranscription = false);
    /// <summary>Hides the overlay without a word.</summary>
    void Dismissed();
    void Failed(LinuxRecordingOverlayError error, double? creditsCharged = null);
    void ModeChanged(LinuxOverlayModeLabel mode);
    /// <summary>"No sound from {mic}" shows for <paramref name="microphone"/>, or hides with null (#2411).</summary>
    void MicSilenceChanged(LinuxOverlayMicrophoneLabel? microphone);
}

/// <summary>The buttons of a bar that stays after a dictation. Close also hides the bar.</summary>
internal sealed record LinuxRecordingOverlayActions(Action Copy, Action Retry, Action Close);

/// <summary>Creates and owns the Avalonia surface lazily on the UI dispatcher.</summary>
internal sealed class LazyLinuxRecordingOverlayFeedback : ILinuxRecordingOverlayFeedback
{
    private readonly ILinuxOverlayDispatcher _dispatcher;
    private readonly Func<bool> _isEnabled;
    private readonly Func<string, string> _text;
    private readonly Action? _stop;
    private readonly Action? _confirmCancel;
    private readonly Action? _dismissCancel;
    private readonly LinuxRecordingOverlayActions? _stayActions;
    private LinuxRecordingOverlayController? _controller;
    private bool _disposed;

    public LazyLinuxRecordingOverlayFeedback(
        ILinuxOverlayDispatcher dispatcher,
        Func<bool>? isEnabled,
        Func<string, string> text,
        Action? stop = null,
        Action? confirmCancel = null,
        Action? dismissCancel = null,
        LinuxRecordingOverlayActions? stayActions = null)
    {
        _dispatcher = dispatcher;
        _isEnabled = isEnabled ?? (() => true);
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _stop = stop;
        _confirmCancel = confirmCancel;
        _dismissCancel = dismissCancel;
        _stayActions = stayActions;
    }

    public void RecordingStarted(LinuxOverlayModeLabel mode) => Post(controller => controller.ShowRecording(mode));
    public void AudioLevelChanged(float level) => Post(controller => controller.UpdateAudioLevel(level));
    public void Transcribing() => Post(controller => controller.ShowTranscribing());
    public void CleaningUp() => Post(controller => controller.ShowCleaningUp());
    public void RetryOffered() => Post(controller => controller.ShowRetry());
    public void CopyConfirmed() => Post(controller => controller.ConfirmCopied());
    public void Completed(LinuxRecordingOverlayCompletion completion) =>
        Post(controller => controller.ShowCompletion(completion));
    public void CancelConfirmationRequested() => Post(controller => controller.ShowCancelConfirmation());
    public void CancelConfirmationDismissed() => Post(controller => controller.DismissCancelConfirmation());
    public void Cancelled(bool fileTranscription = false) => Post(controller => controller.Cancel(fileTranscription));
    public void Dismissed() => Post(controller => controller.Hide());
    public void Failed(LinuxRecordingOverlayError error, double? creditsCharged = null) =>
        Post(controller => controller.ShowError(error, creditsCharged));
    public void ModeChanged(LinuxOverlayModeLabel mode) => Post(controller => controller.ShowModeChanged(mode));
    public void MicSilenceChanged(LinuxOverlayMicrophoneLabel? microphone) => Post(controller =>
    {
        if (microphone is { } shown) controller.ShowMicSilence(shown);
        else controller.HideMicSilence();
    });
    /// <summary>
    /// Gives up the keyboard focus the pointer may have put on the overlay, just before a paste (#3349).
    /// False when the overlay cannot have it.
    /// </summary>
    public ValueTask<bool> ReleaseFocusAsync()
    {
        var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _dispatcher.Post(() =>
            {
                var result = false;
                try { result = !_disposed && _controller?.ReleaseFocus() == true; } catch { }
                released.SetResult(result);
            });
        }
        catch { released.TrySetResult(false); }
        return new(released.Task);
    }
    /// <summary>UI thread only.</summary>
    internal void PickMode(IReadOnlyList<HyperWhisper.Data.Entities.Mode> modes, string header,
        Action<HyperWhisper.Data.Entities.Mode> picked) => (_controller?.Surface as LinuxRecordingOverlayWindow)?.PickMode(modes, header, picked);
    internal LinuxRecordingOverlaySnapshot? Snapshot => _controller?.ViewModel.Snapshot;

    private void Post(Action<LinuxRecordingOverlayController> action)
    {
        if (!_isEnabled()) return;
        try
        {
            _dispatcher.Post(() =>
            {
                try
                {
                    if (_disposed) return;
                    _controller ??= LinuxRecordingOverlayFactory.Create(
                        _text, _stop, _confirmCancel, _dismissCancel, _stayActions);
                    action(_controller);
                }
                catch { /* Overlay creation/rendering cannot block speech. */ }
            });
        }
        catch { }
    }

    public void ApplyPreference()
    {
        if (_isEnabled()) return;
        try { _dispatcher.Post(() => { try { _controller?.Hide(); } catch { } }); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _dispatcher.Post(() => { try { _controller?.Dispose(); } catch { } _controller = null; }); }
        catch { try { _controller?.Dispose(); } catch { } _controller = null; }
    }
}

internal static class LinuxRecordingOverlayErrorMapper
{
    public static LinuxRecordingOverlayError FromCode(string? code, bool transcription)
    {
        var normalized = code?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Contains("permission", StringComparison.Ordinal)
            || normalized.Contains("denied", StringComparison.Ordinal))
            return LinuxRecordingOverlayError.PermissionDenied;
        if (normalized.Contains("microphone", StringComparison.Ordinal)
            || normalized.Contains("audio_device", StringComparison.Ordinal)
            || normalized.Contains("capture", StringComparison.Ordinal))
            return LinuxRecordingOverlayError.MicrophoneUnavailable;
        if (normalized.Contains("provider", StringComparison.Ordinal)
            || normalized.Contains("backend_unavailable", StringComparison.Ordinal))
            return LinuxRecordingOverlayError.ProviderUnavailable;
        if (normalized.Contains("no_speech", StringComparison.Ordinal))
            return LinuxRecordingOverlayError.NoSpeechDetected;
        return transcription
            ? LinuxRecordingOverlayError.TranscriptionFailed
            : LinuxRecordingOverlayError.RecordingFailed;
    }
}
