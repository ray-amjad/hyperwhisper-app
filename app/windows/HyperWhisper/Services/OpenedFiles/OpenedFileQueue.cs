using System.IO;

namespace HyperWhisper.Services.OpenedFiles;

/// <summary>
/// Queues the files the app was asked to open and transcribes them one at a time,
/// in the order they were opened. The counterpart of the macOS OpenedFileRouter.
///
/// Files wait here until the main window has loaded and calls
/// <see cref="Configure"/>, and again whenever the app is busy (a dictation, another
/// file job), because the import path refuses to start then.
///
/// <see cref="Add"/> is safe from any thread, so the hand-off can say truthfully that
/// the files are kept while startup still blocks the UI thread. Use everything else from
/// the UI thread only; every await resumes there.
/// </summary>
public sealed class OpenedFileQueue
{
    // Guards _pending, _dropped and _isStopped.
    private readonly object _gate = new();
    private readonly Queue<(string Path, Func<string, Task>? Import)> _pending = new();
    private readonly List<string> _dropped = new();
    private readonly TimeSpan _busyPollInterval;
    private Func<bool>? _canStart;
    private Func<string, Task>? _transcribe;
    private bool _isDraining;
    private bool _isStopped;

    /// <param name="busyPollInterval">
    /// How often a waiting file looks again. A poll, because "busy" combines view model
    /// properties, a private field and a static that raises no event; it runs only
    /// while a file waits.
    /// </param>
    public OpenedFileQueue(TimeSpan busyPollInterval)
    {
        _busyPollInterval = busyPollInterval;
    }

    internal int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>The files <see cref="Stop"/> dropped before they started.</summary>
    public IReadOnlyList<string> Dropped
    {
        get { lock (_gate) return _dropped.ToArray(); }
    }

    /// <summary>The latest drain, so tests can await it.</summary>
    internal Task DrainTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Keeps the supported files among <paramref name="paths"/> without starting them;
    /// call <see cref="Start"/> on the UI thread for that. Anything else is logged, by
    /// name only, and ignored. Returns false, keeping nothing, once the app is closing.
    /// After true, every kept file is either started or in <see cref="Dropped"/>.
    /// </summary>
    public bool Add(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            if (_isStopped)
            {
                LoggingService.Warn("OpenedFiles: the app is closing; took no more files");
                return false;
            }

            var accepted = 0;
            foreach (var path in paths)
            {
                if (!SupportedAudioFiles.IsSupported(path))
                {
                    LoggingService.Info($"OpenedFiles: ignored {Path.GetFileName(path)}, not a supported audio file");
                    continue;
                }

                _pending.Enqueue((path, null));
                accepted++;
            }

            if (accepted > 0)
                LoggingService.Info($"OpenedFiles: queued {accepted} file(s), pending={_pending.Count}, ready={_transcribe != null}");
        }

        return true;
    }

    // A picker request already has a mode. Keep its import with the path so
    // Open With files can still use the mode selected when they start.
    internal void EnqueuePick(string path, Func<string, Task> import)
    {
        lock (_gate)
        {
            if (_isStopped) return;
            _pending.Enqueue((path, import));
        }
        Start();
    }

    /// <summary>
    /// Supplies the import step and starts the files that arrived before it.
    /// </summary>
    /// <param name="canStart">Whether an import may start right now.</param>
    /// <param name="transcribe">Imports one file; completes when that import has ended.</param>
    public void Configure(Func<bool> canStart, Func<string, Task> transcribe)
    {
        _canStart = canStart;
        _transcribe = transcribe;
        Start();
    }

    /// <summary>
    /// Takes no more files and moves the ones that have not started to
    /// <see cref="Dropped"/>, so that ending the running import during shutdown does not
    /// start the next one.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_pending.Count > 0)
                LoggingService.Warn($"OpenedFiles: the app is closing; dropped {_pending.Count} file(s) that had not started");

            _isStopped = true;
            _dropped.AddRange(_pending.Select(file => file.Path));
            _pending.Clear();
        }
    }

    /// <summary>Starts the kept files if the app is ready and none is running.</summary>
    public void Start()
    {
        if (_isDraining || _transcribe == null || PendingCount == 0)
            return;

        _isDraining = true;
        DrainTask = DrainAsync(_canStart!, _transcribe);
    }

    private async Task DrainAsync(Func<bool> canStart, Func<string, Task> transcribe)
    {
        var loggedWait = false;
        while (PendingCount > 0)
        {
            if (!canStart())
            {
                if (!loggedWait)
                    LoggingService.Info($"OpenedFiles: the app is busy; {PendingCount} file(s) wait for it");

                loggedWait = true;
                await Task.Delay(_busyPollInterval);
                continue;
            }

            loggedWait = false;
            try
            {
                (string Path, Func<string, Task>? Import) next;
                lock (_gate) next = _pending.Dequeue();
                await (next.Import ?? transcribe)(next.Path);
            }
            catch (Exception ex)
            {
                // One bad file must not strand the ones behind it.
                LoggingService.Error("OpenedFiles: an import failed unexpectedly", ex);
            }
        }

        _isDraining = false;
    }
}
