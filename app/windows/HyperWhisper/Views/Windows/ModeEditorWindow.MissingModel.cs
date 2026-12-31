// The mode's own on-device models, which may be missing without keeping the mode from being saved.

using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.ViewModels;

namespace HyperWhisper.Views.Windows;

public partial class ModeEditorWindow
{
    /// <summary>"engine:model" as the local model picker tags it. Null for a Cloud or a new mode.</summary>
    private string? _storedSpeechModel;

    /// <summary>The clean-up model's id. Null when the mode does not clean up on this PC, or is new.</summary>
    private string? _storedCleanUpModel;

    private void RememberStoredModels()
    {
        if (_isCreateMode) return;

        if (!LocalModeModel.IsCloud(_mode))
        {
            _storedSpeechModel = _mode.LocalEngine == "parakeet"
                ? $"parakeet:{_mode.LocalParakeetModel ?? "parakeet-v2"}"
                : $"whisper:{_mode.ModelType ?? "base"}";
        }

        if (MainViewModel.ModeUsesLocalLlmPostProcessing(_mode))
        {
            _storedCleanUpModel = PostProcessingService.ResolveModel(
                PostProcessingProvider.LocalLlm,
                PostProcessingService.SelectedModelId(_mode, PostProcessingProvider.LocalLlm))?.Id;
        }
    }
}
