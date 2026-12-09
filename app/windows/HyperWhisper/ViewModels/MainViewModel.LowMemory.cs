// LOW-MEMORY MODEL RECLAIM (macOS parity: MemoryPressureMonitor + ModelResidencyRegistry, PR #3151)
//
// When Windows reports low physical memory (LowMemoryMonitor), free every IDLE
// local model: the Parakeet daemon, the Whisper worker and the local LLM. Never
// a busy one, never by waiting a job out, and never on the UI thread. This is
// macOS's CRITICAL tier; Windows has no warning tier (see LowMemoryPolicy).
//
// The services are the process-wide ones from TranscriptionRuntime, shared with
// the Local API server, so a model the API loaded is reclaimed here too, and a
// job the API is running keeps its model.

using HyperWhisper.Services;
using HyperWhisper.Services.Memory;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel
{
    private LowMemoryMonitor? _lowMemoryMonitor;

    /// <summary>
    /// Starts watching for low memory, once, for the life of the main window.
    /// Never throws: a monitor that cannot start logs and does nothing.
    /// </summary>
    internal void StartLowMemoryMonitor()
    {
        if (_lowMemoryMonitor != null) return;
        _lowMemoryMonitor = LowMemoryMonitor.Start(FreeIdleLocalModelsForLowMemoryAsync);
    }

    private void StopLowMemoryMonitor()
    {
        var monitor = Interlocked.Exchange(ref _lowMemoryMonitor, null);
        try
        {
            monitor?.Dispose();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"MainViewModel: Stopping the low-memory monitor failed: {ex.Message}");
        }
    }

    private bool IsLowMemoryNow() => Volatile.Read(ref _lowMemoryMonitor)?.IsLowMemoryNow() == true;

    /// <summary>
    /// The low-memory reclaim. Runs on the monitor's background thread, once per
    /// low-memory episode.
    /// </summary>
    private async Task FreeIdleLocalModelsForLowMemoryAsync()
    {
        LoggingService.Info($"memory.pressure event=critical workingSetMB={LowMemoryMonitor.WorkingSetMB()}");

        var plan = LowMemoryPolicy.Plan(
        [
            new LocalModelResidency(
                LocalModelKind.Parakeet,
                Loaded: _parakeetTranscriptionService.IsInitialized,
                Busy: ParakeetPinnedByGui()),
            new LocalModelResidency(
                LocalModelKind.Whisper,
                Loaded: _transcriptionService.IsWorkerRunning,
                Busy: _transcriptionService.IsWorkerBusy),
            new LocalModelResidency(
                LocalModelKind.LocalLlm,
                Loaded: _transcriptionOrchestrator.IsLocalLlmLoaded,
                Busy: _transcriptionOrchestrator.IsLocalLlmBusy),
        ]);

        var freed = 0;
        foreach (var (model, action) in plan)
        {
            var id = ModelLogId(model.Kind);
            switch (action)
            {
                case LowMemoryAction.NotLoaded:
                    continue;
                case LowMemoryAction.SkipBusy:
                    LoggingService.Info($"memory.pressure.model id={id} result=skipped reason=busy");
                    continue;
            }

            ModelFreeOutcome outcome;
            try
            {
                outcome = await FreeLocalModelIfIdleAsync(model.Kind).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"memory.pressure.model id={id} result=failed ({ex.GetType().Name}: {ex.Message})");
                continue;
            }

            LoggingService.Info(outcome switch
            {
                ModelFreeOutcome.Freed => $"memory.pressure.model id={id} result=freed",
                ModelFreeOutcome.Busy => $"memory.pressure.model id={id} result=skipped reason=busy",
                ModelFreeOutcome.Deferred => $"memory.pressure.model id={id} result=deferred reason=busy",
                _ => $"memory.pressure.model id={id} result=skipped reason=not-loaded",
            });
            if (outcome == ModelFreeOutcome.Freed) freed++;
        }

        LoggingService.Info($"memory.pressure.reclaim.end freed={freed} workingSetMB={LowMemoryMonitor.WorkingSetMB()}");
        if (freed > 0)
        {
            RefreshModelStatusAfterLowMemoryReclaim();
        }
    }

    /// <summary>
    /// The Parakeet daemon must not be touched at all: a Transcribe File job owns
    /// it (#1609, as in <see cref="DisposeParakeetIfNotNeededForSelectedMode"/>),
    /// or a GUI dictation on a Parakeet mode is recording or transcribing. A GUI
    /// recording holds no lease on the daemon, so the service would see it idle
    /// and the dictation that is about to use it would pay a cold start.
    /// </summary>
    private bool ParakeetPinnedByGui()
    {
        if (_parakeetFileJobOwnsDaemon) return true;
        if (!IsRecording && !IsTranscribing) return false;

        var mode = _activeRecordingMode ?? SelectedMode;
        return mode != null && mode.ProviderType != "cloud" && mode.LocalEngine == "parakeet";
    }

    private async Task<ModelFreeOutcome> FreeLocalModelIfIdleAsync(LocalModelKind kind)
    {
        switch (kind)
        {
            case LocalModelKind.Parakeet:
                // Busy with a Local API job (or anything counted in on the daemon): the
                // service arms its deferred unload (#1544) instead, and asks this again
                // when the job ends. Still unload then if memory is still low, or if the
                // selected mode no longer uses Parakeet: that is the mode-switch
                // housekeeping's own condition, and this arm replaces any it made.
                return _parakeetTranscriptionService.TryDisposeModelIfIdle(
                    () => IsLowMemoryNow() || !SelectedModeUsesParakeet())
                    ? ModelFreeOutcome.Freed
                    : ModelFreeOutcome.Deferred;
            case LocalModelKind.Whisper:
                return await _transcriptionService.TryStopWorkerIfIdleAsync().ConfigureAwait(false);
            case LocalModelKind.LocalLlm:
                return _transcriptionOrchestrator.TryUnloadLocalLlmIfIdle();
            default:
                return ModelFreeOutcome.NotLoaded;
        }
    }

    private static string ModelLogId(LocalModelKind kind) => kind switch
    {
        LocalModelKind.Parakeet => "parakeet",
        LocalModelKind.Whisper => "whisper",
        LocalModelKind.LocalLlm => "local-llm",
        _ => kind.ToString(),
    };

    private void RefreshModelStatusAfterLowMemoryReclaim()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                UpdateModelStatus();
            }
            catch (Exception ex)
            {
                LoggingService.Warn($"MainViewModel: Status refresh after the low-memory reclaim failed: {ex.Message}");
            }
        });
    }
}
