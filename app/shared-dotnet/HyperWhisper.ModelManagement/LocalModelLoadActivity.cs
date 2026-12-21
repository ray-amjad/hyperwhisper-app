// LOCAL MODEL LOAD ACTIVITY
// Which local speech models are cold-loading right now, so the recording overlay can
// say "Loading model…" instead of "Transcribing…" while a dictation waits on one.
// Mirrors macOS LocalModelLoadActivity (#3151) and the Windows port (#3153).
//
// A Parakeet cold load (daemon spawn + model load, ~700 MB) can take many seconds:
// the first dictation of a session, a mode or language switch, or a restart after the
// daemon died. A dictation that ends meanwhile queues behind the load; without this
// the overlay reads "Transcribing…" for the whole wait, which looks hung.
//
// Synchronous and lock-guarded on purpose, so a load path records its start before
// its first await. Opt-in per engine: call Begin right before a cold load and End
// exactly once when it finishes (success, failure or cancellation), from a finally.
// Parakeet is the only caller today, as on macOS and Windows.
//
// Lives in shared-dotnet, not the Linux head: the code that cold-loads Parakeet on
// Linux (HyperWhisper.TranscriptionRouting.ParakeetDaemonTranscriber) is shared, and
// this project is the lightest one both it and the Linux overlay already reach.

namespace HyperWhisper.ModelManagement;

public sealed class LocalModelLoadActivity
{
    /// <summary>The running app's ledger. Tests build their own.</summary>
    public static LocalModelLoadActivity Shared { get; } = new();

    /// <summary>Names one cold load, so its End cannot close somebody else's.</summary>
    public readonly record struct Token(string ModelId, ulong Serial);

    private readonly object _lock = new();
    private readonly HashSet<Token> _inFlight = new();
    private ulong _nextSerial = 1;

    /// <summary>
    /// Raised outside the lock, on the caller's thread, after every Begin and every
    /// matched End. Changes from two threads can arrive out of order, so a handler
    /// re-reads <see cref="IsLoading"/> rather than trusting the order. A handler that
    /// throws is ignored: a status display must never break a model load.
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
        RaiseChanged();
        return token;
    }

    /// <summary>
    /// Record that the load <paramref name="token"/> names has finished. A token that
    /// is not in flight (a repeated End) is ignored and raises nothing.
    /// </summary>
    public void End(Token token)
    {
        bool removed;
        lock (_lock) removed = _inFlight.Remove(token);
        if (removed) RaiseChanged();
    }

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((EventHandler)handler)(this, EventArgs.Empty); }
            catch { /* See Changed: a listener cannot fail a load. */ }
        }
    }
}
