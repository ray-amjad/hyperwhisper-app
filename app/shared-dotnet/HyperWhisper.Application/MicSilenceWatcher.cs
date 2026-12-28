using System.Diagnostics;
using HyperWhisper.Platform.Abstractions.Audio;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.Audio;

/// <summary>
/// The live "mic hears nothing" rule (#2411), the same on every head: while a recording captures,
/// the warning shows once <see cref="WarnAfter"/> has passed with NO block heard yet, and it is gone
/// for the rest of that recording the moment one block is heard.
/// </summary>
/// <remarks>
/// <para>The rule itself is the shared Rust core's (<c>hw_audio::mic_silence</c>), pinned by
/// <c>shared-conformance/mic-silence-vectors.json</c>; this class owns the clock, the timer, the
/// lock and the event.</para>
/// <para>A block is heard when its peak (<see cref="AudioBlockPeak"/>) is at least
/// <see cref="SilenceThresholdDbfs"/>. Speech peaks around -40..-6 dBFS, and a live microphone's room
/// noise peaks above -60 dBFS in an ordinary room, while a muted, privacy-blocked, unplugged or idle
/// virtual input reads exact zero or below -70. -60 is also where every head's waveform is flat.</para>
/// <para>The first heard block DISARMS the watcher: noise-gated headsets (Bluetooth, AirPods, Voice
/// Isolation) deliver true digital silence between words, so a "2 s of continuous silence" rule would
/// fire on ordinary pauses. The clock starts at <see cref="Start"/>, which a head calls once capture
/// has really started; it is driven by <see cref="Tick"/> (a timer in production), so a device that
/// delivers no blocks at all still warns.</para>
/// <para>Thread-safe: blocks arrive on a capture thread and ticks on a timer thread.
/// <see cref="WarningChanged"/> is raised outside the state lock but serialized, and only when the
/// published value differs from the last one, so the last call a subscriber sees is always the
/// current state. A subscriber must not block on the UI thread (post, do not invoke): the UI thread
/// calls <see cref="Start"/> and <see cref="Stop"/>, which publish too.</para>
/// </remarks>
public sealed class MicSilenceWatcher : IDisposable
{
    /// <summary>A block whose peak is at least this is "heard" (-60 dBFS, the core's).</summary>
    public static readonly double SilenceThresholdDbfs = SharedCoreBridge.MicSilenceThresholdDbfs();

    /// <summary>How long a recording captures with nothing heard before the warning shows (the core's).</summary>
    public static readonly TimeSpan WarnAfter = SharedCoreBridge.MicSilenceWarnAfter();

    /// <summary>How often the production timer evaluates the clock.</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);

    private readonly object _gate = new();
    private readonly object _publishGate = new();
    private readonly Func<TimeSpan> _clock;
    private readonly Timer? _timer;
    private PortableMicSilenceState _state = PortableMicSilenceState.Idle;
    private bool _published;
    private bool _disposed;

    /// <summary>A watcher on the monotonic clock, ticked by its own timer while armed.</summary>
    public MicSilenceWatcher()
        : this(MonotonicClock(), startTimer: true)
    {
    }

    /// <param name="clock">Monotonic elapsed time; only differences are used.</param>
    /// <param name="startTimer">False in tests, which call <see cref="Tick"/> themselves.</param>
    public MicSilenceWatcher(Func<TimeSpan> clock, bool startTimer)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (startTimer)
            _timer = new Timer(static state => ((MicSilenceWatcher)state!).Tick(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The warning appeared (true) or went away (false).</summary>
    public event Action<bool>? WarningChanged;

    /// <summary>The warning should be on screen now.</summary>
    public bool IsWarning
    {
        get { lock (_gate) return _state.Warning; }
    }

    /// <summary>A recording is capturing and has not heard a block yet.</summary>
    public bool IsArmed
    {
        get { lock (_gate) return _state.Phase == PortableMicSilencePhase.Listening; }
    }

    /// <summary>True when a block with this peak counts as sound. NaN never does.</summary>
    public static bool IsHeard(double peakDbfs) => SharedCoreBridge.MicSilenceIsHeard(peakDbfs);

    /// <summary>
    /// Capture has started for a new recording: forget the last one and start the clock. A block
    /// heard since <see cref="Listen"/> already proved the microphone works: no clock then.
    /// </summary>
    public void Start() => Apply(state => SharedCoreBridge.MicSilenceStart(state, _clock()));

    /// <summary>
    /// Capture is about to start and may deliver blocks before <see cref="Start"/> is reached (a head
    /// whose start still awaits work after the device opened). A heard block from here on counts for
    /// the coming recording, while the clock waits for <see cref="Start"/>, so a slow start never
    /// warns. <see cref="Stop"/> forgets it, so a failed start leaves nothing behind.
    /// </summary>
    public void Listen() => Apply(SharedCoreBridge.MicSilenceListen);

    /// <summary>The recording stopped, was cancelled or failed: hide the warning and stop watching.</summary>
    public void Stop() => Apply(SharedCoreBridge.MicSilenceStop);

    /// <summary>One captured block's peak, in dBFS. The first heard block hides the warning for good.</summary>
    public void ObserveBlockPeak(double peakDbfs) =>
        // Idle or already heard: the core would change nothing, so skip its call on the capture
        // thread. The check runs under the same lock as the step, so a block racing a Stop and a
        // new Start can never count for the wrong recording.
        Apply(state => SharedCoreBridge.MicSilenceBlock(state, peakDbfs, _clock()),
            when: state => state.Phase is PortableMicSilencePhase.Listening or PortableMicSilencePhase.Pending);

    /// <summary>Evaluates the clock. Called by the timer, or by a test.</summary>
    public void Tick() =>
        Apply(state => SharedCoreBridge.MicSilenceTick(state, _clock()),
            when: state => state.Phase == PortableMicSilencePhase.Listening && !state.Warning);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _state = PortableMicSilenceState.Idle;
        }
        _timer?.Dispose();
        WarningChanged = null;
    }

    /// <summary>Steps the core's rule under the lock, runs the timer only while listening, then publishes.</summary>
    private void Apply(
        Func<PortableMicSilenceState, PortableMicSilenceState> step,
        Func<PortableMicSilenceState, bool>? when = null)
    {
        lock (_gate)
        {
            if (_disposed || (when is not null && !when(_state))) return;
            var wasListening = _state.Phase == PortableMicSilencePhase.Listening;
            _state = step(_state);
            var listening = _state.Phase == PortableMicSilencePhase.Listening;
            if (listening != wasListening || !listening)
                ChangeTimerLocked(running: listening);
        }
        Publish();
    }

    private void ChangeTimerLocked(bool running)
    {
        try
        {
            _timer?.Change(running ? TickInterval : Timeout.InfiniteTimeSpan,
                running ? TickInterval : Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) { }
    }

    private void Publish()
    {
        lock (_publishGate)
        {
            bool current;
            lock (_gate) current = _state.Warning;
            if (current == _published) return;
            _published = current;
            var handlers = WarningChanged;
            if (handlers is null) return;
            foreach (Action<bool> handler in handlers.GetInvocationList())
            {
                // One bad subscriber must not stop the others, or the capture thread.
                try { handler(current); } catch { }
            }
        }
    }

    private static Func<TimeSpan> MonotonicClock()
    {
        var origin = Stopwatch.GetTimestamp();
        return () => Stopwatch.GetElapsedTime(origin);
    }
}
