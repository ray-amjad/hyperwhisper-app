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
/// Not thread-safe: use it from the UI thread only. Every await resumes there.
/// </summary>
public sealed class OpenedFileQueue
{
    private readonly Queue<string> _pending = new();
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

    internal int PendingCount => _pending.Count;

    /// <summary>The latest drain, so tests can await it.</summary>
    internal Task DrainTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Queues the supported files among <paramref name="paths"/> and starts them if
    /// the app is ready. Anything else is logged, by name only, and dropped.
    /// </summary>
    public void Open(IEnumerable<string> paths)
    {
        var accepted = 0;
        foreach (var path in paths)
        {
            if (_isStopped)
            {
                LoggingService.Warn($"OpenedFiles: the app is closing; dropped {Path.GetFileName(path)}");
            }
            else if (!SupportedAudioFiles.IsSupported(path))
            {
                LoggingService.Info($"OpenedFiles: ignored {Path.GetFileName(path)}, not a supported audio file");
            }
            else
            {
                _pending.Enqueue(path);
                accepted++;
            }
        }

        if (accepted == 0)
            return;

        LoggingService.Info($"OpenedFiles: queued {accepted} file(s), pending={_pending.Count}, ready={_transcribe != null}");
        StartDraining();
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
        StartDraining();
    }

    /// <summary>
    /// Drops the files that have not started, so that ending the running import during
    /// shutdown does not start the next one.
    /// </summary>
    public void Stop()
    {
        if (_pending.Count > 0)
            LoggingService.Warn($"OpenedFiles: the app is closing; dropped {_pending.Count} file(s) that had not started");

        _isStopped = true;
        _pending.Clear();
    }

    private void StartDraining()
    {
        if (_isDraining || _transcribe == null || _pending.Count == 0)
            return;

        _isDraining = true;
        DrainTask = DrainAsync(_canStart!, _transcribe);
    }

    private async Task DrainAsync(Func<bool> canStart, Func<string, Task> transcribe)
    {
        var loggedWait = false;
        while (_pending.Count > 0)
        {
            if (!canStart())
            {
                if (!loggedWait)
                    LoggingService.Info($"OpenedFiles: the app is busy; {_pending.Count} file(s) wait for it");

                loggedWait = true;
                await Task.Delay(_busyPollInterval);
                continue;
            }

            loggedWait = false;
            try
            {
                await transcribe(_pending.Dequeue());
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
