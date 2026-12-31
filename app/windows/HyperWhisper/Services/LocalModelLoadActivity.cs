// LOCAL MODEL LOAD ACTIVITY
// Which local speech models are cold-loading right now, so the recording overlay
// can say "Loading model…" instead of "Transcribing…" while a dictation waits on one.
// Mirrors macOS LocalModelLoadActivity (#3151).
//
// A Parakeet cold load (daemon spawn + ~700 MB model) can take many seconds, e.g.
// after an idle unload. A dictation that ends before the load finishes queues
// behind it; without this the overlay reads "Transcribing…" for the whole wait,
// which looks like a hung transcription.
//
// Synchronous and lock-guarded on purpose, so a load path can record its start
// without an await. Opt-in per engine: call Begin right before a cold load and
// End exactly once when it finishes (success, failure or cancellation).
// Parakeet is the only caller today, as on macOS.

namespace HyperWhisper.Services;

public sealed class LocalModelLoadActivity
{
    public static LocalModelLoadActivity Shared { get; } = new();

    /// <summary>Names one cold load, so its End cannot close somebody else's.</summary>
    public readonly record struct Token(string ModelId, ulong Serial);

    private readonly object _lock = new();
    private readonly HashSet<Token> _inFlight = new();
    private ulong _nextSerial = 1;

    /// <summary>
    /// Raised (outside the lock, on the caller's thread) after every Begin and every
    /// matched End. Handlers re-read <see cref="IsLoading"/> rather than trust order.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>True while at least one cold load is in flight.</summary>
    public bool IsLoading
    {
        get { lock (_lock) return _inFlight.Count > 0; }
    }

    /// <summary>Record that a cold load of <paramref name="modelId"/> is starting.</summary>
    public Token Begin(string modelId)
    {
        Token token;
        lock (_lock)
        {
            token = new Token(modelId, _nextSerial);
            _nextSerial = unchecked(_nextSerial + 1);
            _inFlight.Add(token);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return token;
    }

    /// <summary>
    /// Record that the load <paramref name="token"/> names has finished. A token that
    /// is not in flight (a duplicated End) is ignored.
    /// </summary>
    public void End(Token token)
    {
        bool removed;
        lock (_lock) removed = _inFlight.Remove(token);
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// What the recording overlay's spinner row says on the non-streaming path.
/// Pure, so the precedence is testable without a window. Mirrors macOS
/// RecordingDialogLoadingStatus.
/// </summary>
public enum RecordingOverlayLoadingStatus
{
    Transcribing,
    LoadingModel,
}

public static class RecordingOverlayLoadingStatusResolver
{
    /// <summary>
    /// The overlay's transcribing row reads "Loading model…" while a local model cold
    /// load is in flight, then "Transcribing…". Retrying and enhancing are custom
    /// statuses on Windows (ShowStatus) and already outrank this, as on macOS.
    /// </summary>
    public static RecordingOverlayLoadingStatus Resolve(bool isModelLoading) =>
        isModelLoading ? RecordingOverlayLoadingStatus.LoadingModel : RecordingOverlayLoadingStatus.Transcribing;

    public static string LocalizationKey(RecordingOverlayLoadingStatus status) => status switch
    {
        RecordingOverlayLoadingStatus.LoadingModel => "recording.state.loadingModel",
        _ => "recording.state.transcribing",
    };
}
