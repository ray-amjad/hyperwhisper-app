// ON-DEVICE CLEAN-UP MODEL: loaded when a mode that uses it is selected, so the first
// dictation does not wait for it, and freed when the selected mode does not use it
// (macOS parity: prepareLocalRuntime).

using HyperWhisper.Data.Entities;
using HyperWhisper.Services;
using HyperWhisper.Services.Memory;

namespace HyperWhisper.ViewModels;

public partial class MainViewModel
{
    /// <summary>
    /// Loads or frees the clean-up model for the selected mode, off the UI thread. Never throws
    /// and shows nothing: a failed load is tried again, and reported, by the dictation itself.
    /// </summary>
    private async void PrepareLocalTextModel()
    {
        try
        {
            await Task.Run(async () =>
            {
                // Twice: the mode can change while a load runs, and the change then finds the model busy.
                for (var pass = 0; pass < 2 && !_cleanupStarted; pass++)
                {
                    var mode = SelectedMode;
                    var path = mode != null && ModeUsesLocalLlmPostProcessing(mode)
                        ? _transcriptionOrchestrator.DownloadedLocalLlmPath(mode)
                        : null;
                    var step = LocalTextModelPreload.Next(
                        path,
                        _transcriptionOrchestrator.LoadedLocalLlmPath,
                        LowMemoryPolicy.PinnedByGui(
                            LocalModelKind.LocalLlm, GuiDictationSnapshot(), _parakeetFileJobOwnsDaemon),
                        IsLowMemoryNow());

                    if (step == LocalTextModelStep.Nothing) return;
                    if (step == LocalTextModelStep.Unload)
                    {
                        _transcriptionOrchestrator.TryUnloadLocalLlmIfIdle();
                        return;
                    }
                    await _transcriptionOrchestrator.PreloadLocalLlmAsync(path!).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"MainViewModel: Could not prepare the on-device clean-up model: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
