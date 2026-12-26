namespace HyperWhisper.Linux;

/// <summary>
/// Files the app was asked to open, transcribed one at a time in the order they came: the Linux
/// counterpart of the macOS OpenedFileRouter. They wait here until the window is ready and whenever
/// the app is busy. <see cref="Add"/> and <see cref="Stop"/> may run on any thread; the rest runs on
/// the UI thread.
/// </summary>
/// <param name="post">Runs an action on the UI thread.</param>
/// <param name="busyPoll">How often a waiting file looks again. Busy is made of several states with no
/// common event, and this runs only while a file waits.</param>
internal sealed class LinuxOpenedFileQueue(Action<Action> post, TimeSpan busyPoll, Action<string> log)
{
    private readonly object _gate = new();
    private readonly List<string> _pending = [];
    private string? _running;
    private bool _stopped;
    private Func<bool>? _canStart;
    private Func<string, Task<bool>>? _transcribe;
    private Func<bool>? _isUnfinished;
    private bool _draining;

    internal int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>Keeps the files. False once the app is closing.</summary>
    internal bool Add(IReadOnlyList<string> files)
    {
        lock (_gate)
        {
            if (_stopped) return false;
            _pending.AddRange(files);
        }
        post(Start);
        return true;
    }

    /// <param name="transcribe">Completes when the import has ended. False: another job got in first,
    /// so the file was not taken and stays at the head of the queue.</param>
    /// <param name="isUnfinished">Whether the file that runs still needs work. False once it is
    /// transcribed, failed or was cancelled, which is before <paramref name="transcribe"/> completes.</param>
    internal void Configure(Func<bool> canStart, Func<string, Task<bool>> transcribe, Func<bool> isUnfinished)
    {
        (_canStart, _transcribe, _isUnfinished) = (canStart, transcribe, isUnfinished);
        Start();
    }

    /// <summary>Takes no more files, starts none, and returns the ones the end of the app leaves without
    /// a transcription, in order: the one that runs, if it is unfinished, and those that had not started.
    /// Call it before the running one is cancelled, or that looks like the user's own cancel.</summary>
    internal IReadOnlyList<string> Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            if (_running is { } file && _isUnfinished!()) _pending.Insert(0, file);
            _running = null;
            string[] left = [.. _pending];
            _pending.Clear();
            return left;
        }
    }

    private void Start()
    {
        if (!_draining && _transcribe is not null) _ = DrainAsync(_canStart!, _transcribe);
    }

    private async Task DrainAsync(Func<bool> canStart, Func<string, Task<bool>> transcribe)
    {
        _draining = true;
        while (PendingCount > 0)
        {
            if (!canStart() || !await RunNextAsync(transcribe)) await Task.Delay(busyPoll);
        }
        _draining = false;
    }

    private async Task<bool> RunNextAsync(Func<string, Task<bool>> transcribe)
    {
        string file;
        lock (_gate)
        {
            if (_pending.Count == 0) return true;
            file = _pending[0];
            _pending.RemoveAt(0);
            _running = file;
        }
        var taken = true;
        try
        {
            taken = await transcribe(file);
        }
        catch (Exception exception)
        {
            // One bad file must not strand the ones behind it.
            log($"HyperWhisper could not transcribe {LinuxOpenedFileArguments.DisplayName(file)}: {exception.GetType().Name}");
        }
        lock (_gate)
        {
            if (!taken && !_stopped) _pending.Insert(0, file);
            _running = null;
        }
        return taken;
    }
}
