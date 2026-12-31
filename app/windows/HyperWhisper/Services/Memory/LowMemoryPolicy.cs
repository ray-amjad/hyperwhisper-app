// LOW-MEMORY MODEL RECLAIM POLICY (macOS parity: ModelResidencyRegistry.evict)
//
// Pure decisions only: no Win32, no services, no logging, so the console test
// harness can compile this file on its own (it is linked into
// HyperWhisper.WhisperWorker.Tests). LowMemoryMonitor supplies the signal and
// MainViewModel.LowMemory.cs carries the decisions out.

namespace HyperWhisper.Services.Memory;

/// <summary>The heavy local models the app can hold resident.</summary>
public enum LocalModelKind
{
    /// <summary>The Parakeet daemon (a child process).</summary>
    Parakeet,

    /// <summary>The Whisper model, held by the Whisper worker process.</summary>
    Whisper,

    /// <summary>The local post-processing LLM (LLamaSharp weights, in process).</summary>
    LocalLlm,

    /// <summary>The Local API's own copy of that LLM, kept between requests.</summary>
    LocalApiLlm,
}

/// <summary>What to do with one model when Windows signals low memory.</summary>
public enum LowMemoryAction
{
    /// <summary>Not resident: nothing to free.</summary>
    NotLoaded,

    /// <summary>Resident and idle: free it. The owner frees it only if it is STILL idle.</summary>
    Free,

    /// <summary>Resident and in use: leave it alone.</summary>
    SkipBusy,
}

/// <summary>How a free attempt ended, as reported by the model's owner.</summary>
public enum ModelFreeOutcome
{
    /// <summary>The model was freed.</summary>
    Freed,

    /// <summary>Nothing was resident by the time the owner looked.</summary>
    NotLoaded,

    /// <summary>The owner found it in use (a race with the snapshot) and kept it.</summary>
    Busy,

    /// <summary>
    /// The owner found it in use and will free it when that use ends, if memory is
    /// still low then (the Parakeet daemon's deferred unload, #1544).
    /// </summary>
    Deferred,
}

/// <summary>A snapshot of one model's residency, taken when the signal fires.</summary>
/// <param name="Kind">Which model.</param>
/// <param name="Loaded">True when it is resident (holding memory) right now.</param>
/// <param name="Busy">
/// True when it is known to be in use and must not be touched: a transcription,
/// a load, a generation, or a recording that is about to use it.
/// </param>
public readonly record struct LocalModelResidency(LocalModelKind Kind, bool Loaded, bool Busy);

/// <summary>
/// A snapshot of the GUI dictation, for the models it pins. A GUI dictation holds
/// no lease on the services between its steps (recording ends, the worker hold is
/// released, the history row is written, the transcript is post-processed), so
/// the services alone can report idle while the dictation is about to use them.
/// </summary>
/// <param name="InFlight">
/// A GUI dictation is recording, loading a model, transcribing or streaming
/// (MainViewModel.HasDictationInFlight).
/// </param>
/// <param name="LocalSpeech">Its mode transcribes locally (not a cloud provider).</param>
/// <param name="UsesParakeet">Its mode's local engine is Parakeet (otherwise Whisper).</param>
/// <param name="UsesLocalLlm">Its mode post-processes with the local LLM.</param>
public readonly record struct GuiDictationState(bool InFlight, bool LocalSpeech, bool UsesParakeet, bool UsesLocalLlm);

/// <summary>
/// Which local models to free when Windows reports low physical memory. The
/// Windows analogue of macOS's CRITICAL memory-pressure tier: every IDLE local
/// model is freed (speech and the local LLM alike), and a busy one never is.
/// <para>
/// There is no WARNING tier on Windows. macOS's softer tier (only speech models
/// idle for 10 min) hangs off a kernel "warning" event Windows does not have:
/// <c>CreateMemoryResourceNotification</c> offers only low and high. Inventing
/// one from a RAM-percentage threshold would fire on machines that are merely
/// using their memory, so there deliberately is none.
/// </para>
/// </summary>
public static class LowMemoryPolicy
{
    /// <summary>After acting, how often the monitor asks whether memory has recovered.</summary>
    public static readonly TimeSpan RecoveryPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The least time between two reclaims, however the signal flaps, so a
    /// low/high/low oscillation cannot loop unload/reload.
    /// </summary>
    public static readonly TimeSpan MinimumCooldown = TimeSpan.FromSeconds(60);

    /// <summary>The action for one model.</summary>
    public static LowMemoryAction Decide(LocalModelResidency model)
    {
        if (!model.Loaded) return LowMemoryAction.NotLoaded;
        return model.Busy ? LowMemoryAction.SkipBusy : LowMemoryAction.Free;
    }

    /// <summary>The action for every model, in the order given.</summary>
    public static IReadOnlyList<(LocalModelResidency Model, LowMemoryAction Action)> Plan(
        IEnumerable<LocalModelResidency> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        return models.Select(m => (m, Decide(m))).ToList();
    }

    /// <summary>
    /// True when the GUI pins <paramref name="kind"/>: a GUI dictation in flight
    /// will (or does) use it, or, for Parakeet, a Transcribe File job owns the
    /// daemon (#1609). A pinned model is busy, whatever its service reports.
    /// </summary>
    public static bool PinnedByGui(LocalModelKind kind, GuiDictationState dictation, bool parakeetFileJobOwnsDaemon) => kind switch
    {
        LocalModelKind.Parakeet => parakeetFileJobOwnsDaemon
            || (dictation.InFlight && dictation.LocalSpeech && dictation.UsesParakeet),
        LocalModelKind.Whisper => dictation.InFlight && dictation.LocalSpeech && !dictation.UsesParakeet,
        LocalModelKind.LocalLlm => dictation.InFlight && dictation.UsesLocalLlm,
        _ => false,
    };

    /// <summary>
    /// True when the monitor may arm for the next low-memory episode: the signal
    /// it acted on has cleared AND the cooldown since that reclaim has passed.
    /// The Win32 signal is level-triggered (it stays set while memory is low), so
    /// arming again while it is still set would reclaim in a loop.
    /// </summary>
    public static bool CanRearm(bool stillLow, TimeSpan sinceLastReclaim, TimeSpan cooldown) =>
        !stillLow && sinceLastReclaim >= cooldown;
}
