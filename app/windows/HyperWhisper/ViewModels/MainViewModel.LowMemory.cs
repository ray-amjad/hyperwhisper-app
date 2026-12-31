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

using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Memory;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel
{
    private LowMemoryMonitor? _lowMemoryMonitor;

    /// <summary>
    /// Set first thing in <see cref="CleanupAsync"/>. The monitor must not start
    /// after it, and a reclaim still running on the monitor thread stops touching
    /// services and the UI once it is set.
    /// </summary>
    private volatile bool _cleanupStarted;

    /// <summary>
    /// Starts watching for low memory, once, for the life of the main window.
    /// Never throws: a monitor that cannot start logs and does nothing. Does
    /// nothing once cleanup has begun (the window may be closed while it loads).
    /// </summary>
    internal void StartLowMemoryMonitor()
    {
        if (_cleanupStarted || _lowMemoryMonitor != null) return;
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
        if (_cleanupStarted) return;
        LoggingService.Info($"memory.pressure event=critical workingSetMB={LowMemoryMonitor.WorkingSetMB()}");

        // The services do not see a whole GUI dictation: after the recording the
        // Whisper worker hold is released before the transcription counts itself in
        // (the history row is written first), and the local LLM is idle between the
        // transcription and the post-processing. The services would report idle.
        var dictation = GuiDictationSnapshot();
        var plan = LowMemoryPolicy.Plan(
        [
            new LocalModelResidency(
                LocalModelKind.Parakeet,
                Loaded: _parakeetTranscriptionService.IsInitialized,
                Busy: LowMemoryPolicy.PinnedByGui(LocalModelKind.Parakeet, dictation, _parakeetFileJobOwnsDaemon)),
            new LocalModelResidency(
                LocalModelKind.Whisper,
                Loaded: _transcriptionService.IsWorkerRunning,
                Busy: _transcriptionService.IsWorkerBusy
                    || LowMemoryPolicy.PinnedByGui(LocalModelKind.Whisper, dictation, _parakeetFileJobOwnsDaemon)),
            new LocalModelResidency(
                LocalModelKind.LocalLlm,
                Loaded: _transcriptionOrchestrator.IsLocalLlmLoaded,
                Busy: _transcriptionOrchestrator.IsLocalLlmBusy
                    || LowMemoryPolicy.PinnedByGui(LocalModelKind.LocalLlm, dictation, _parakeetFileJobOwnsDaemon)),
            // A request that holds it is found when it is freed.
            new LocalModelResidency(
                LocalModelKind.LocalApiLlm,
                Loaded: PostProcessingService.IsLocalApiLlmLoaded,
                Busy: false),
        ]);

        var freed = 0;
        foreach (var (model, action) in plan)
        {
            // The window closed mid-reclaim (the monitor no longer waits for it).
            if (_cleanupStarted)
            {
                LoggingService.Info("memory.pressure.reclaim.abandoned reason=shutdown");
                return;
            }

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
        if (freed > 0 && !_cleanupStarted)
        {
            RefreshModelStatusAfterLowMemoryReclaim();
        }
    }

    /// <summary>
    /// The GUI dictation, for <see cref="LowMemoryPolicy.PinnedByGui"/>: whether
    /// one is in flight (<see cref="HasDictationInFlight"/>: recording, loading a
    /// model or transcribing) and what its mode uses.
    /// <para>
    /// Called off the UI thread (the monitor thread, and the Parakeet service's
    /// deferred unload on a thread-pool thread), exactly like
    /// <see cref="SelectedModeUsesParakeet"/>: every value read here is a plain
    /// field read (the [ObservableProperty] getters), no
    /// dispatcher is needed, and a reference or bool read cannot tear.
    /// </para>
    /// </summary>
    private GuiDictationState GuiDictationSnapshot()
    {
        var inFlight = HasDictationInFlight;
        var mode = _activeRecordingMode
            ?? SelectedMode;
        return new GuiDictationState(
            InFlight: inFlight,
            LocalSpeech: mode != null && mode.ProviderType != "cloud",
            UsesParakeet: mode?.LocalEngine == "parakeet",
            UsesLocalLlm: mode != null && ModeUsesLocalLlmPostProcessing(mode));
    }

    /// <summary>
    /// The Parakeet daemon must not be touched at all: a Transcribe File job owns
    /// it (#1609, as in <see cref="DisposeParakeetIfNotNeededForSelectedMode"/>),
    /// or a GUI dictation on a Parakeet mode is in flight (including while its
    /// model loads). The dictation's own lease (#2839) would only defer the unload,
    /// and the next dictation in the same mode would pay a cold start.
    /// Thread-safe: see <see cref="GuiDictationSnapshot"/>.
    /// </summary>
    private bool ParakeetPinnedByGui() =>
        LowMemoryPolicy.PinnedByGui(LocalModelKind.Parakeet, GuiDictationSnapshot(), _parakeetFileJobOwnsDaemon);

    /// <summary>
    /// True when the mode post-processes with the local LLM (as
    /// PostProcessingService.ProcessAsync routes it: enabled, not a custom
    /// endpoint, provider "local").
    /// </summary>
    internal static bool ModeUsesLocalLlmPostProcessing(Mode mode) =>
        mode.PostProcessingMode != 0
        && !CustomPostProcessingEndpoint.IsCustomProviderString(mode.PostProcessingProvider)
        && PostProcessingProviderExtensions.FromString(mode.PostProcessingProvider) == PostProcessingProvider.LocalLlm;

    private async Task<ModelFreeOutcome> FreeLocalModelIfIdleAsync(LocalModelKind kind)
    {
        switch (kind)
        {
            case LocalModelKind.Parakeet:
                // Busy with a Local API job (or anything counted in on the daemon): the
                // service arms its deferred unload (#1544) instead, and asks this again
                // when the job ends (on a thread-pool thread). Still unload then if memory
                // is still low, or if the selected mode no longer uses Parakeet: that is
                // the mode-switch housekeeping's own condition, and this arm replaces any
                // it made. Never while the GUI pins the daemon: a Parakeet dictation
                // started during the API job would lose it the moment the job leaves.
                return _parakeetTranscriptionService.TryDisposeModelIfIdle(
                    () => !ParakeetPinnedByGui() && (IsLowMemoryNow() || !SelectedModeUsesParakeet()))
                    ? ModelFreeOutcome.Freed
                    : ModelFreeOutcome.Deferred;
            case LocalModelKind.Whisper:
                return await _transcriptionService.TryStopWorkerIfIdleAsync().ConfigureAwait(false);
            case LocalModelKind.LocalLlm:
                return _transcriptionOrchestrator.TryUnloadLocalLlmIfIdle();
            case LocalModelKind.LocalApiLlm:
                return PostProcessingService.TryUnloadLocalApiLlmIfIdle();
            default:
                return ModelFreeOutcome.NotLoaded;
        }
    }

    private static string ModelLogId(LocalModelKind kind) => kind switch
    {
        LocalModelKind.Parakeet => "parakeet",
        LocalModelKind.Whisper => "whisper",
        LocalModelKind.LocalLlm => "local-llm",
        LocalModelKind.LocalApiLlm => "local-api-llm",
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
