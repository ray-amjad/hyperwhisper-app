using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;

namespace HyperWhisper.PortableApplication;

/// <summary>The badge beside a mode's name on its card.</summary>
public enum ModeCardStatus
{
    None,
    /// <summary>The whole mode runs on this computer.</summary>
    Offline,
    /// <summary>The mode transcribes on this computer, but its model is not here.</summary>
    ModelMissing,
}

public static class ModeCardStatuses
{
    /// <summary>
    /// The macOS rule (ModeData.cardStatusChip): a cloud mode has no badge, a missing model replaces
    /// "Offline", and cloud clean-up takes "Offline" away because the text then leaves the computer.
    /// </summary>
    /// <param name="environment">Null when this head does not know which models are installed.</param>
    public static ModeCardStatus For(Mode mode, ModeEditorEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(mode);
        if (string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)) return ModeCardStatus.None;
        var id = string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase)
            ? mode.LocalParakeetModel ?? mode.Model
            : mode.ModelType ?? mode.Model;
        var model = PortableModelCatalog.All.FirstOrDefault(item => item.Kind != ManagedModelKind.LocalLlm
            && string.Equals(item.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (environment is not null && (model is null || !environment.IsInstalled(model))) return ModeCardStatus.ModelMissing;
        return mode.PostProcessingMode == 1 ? ModeCardStatus.None : ModeCardStatus.Offline;
    }
}
