using HyperWhisper.ModelManagement;

namespace HyperWhisper.PortableApplication.ViewModels;

// Which on-device models are really on this computer, and what the editor does when one is not.
public sealed partial class ModesViewModel
{
    private ModeEditorEnvironment? _environment;

    /// <summary>Null in a test or a head without models: every model then counts as installed.</summary>
    public ModeEditorEnvironment? Environment
    {
        get => _environment;
        set
        {
            _environment = value;
            _localLlmModels = null;
            Notify(nameof(Environment));
        }
    }

    private static ManagedModel? VoiceModel(string? id) => PortableModelCatalog.All.FirstOrDefault(model =>
        model.Kind is ManagedModelKind.Whisper or ManagedModelKind.Parakeet && string.Equals(model.Id, id, StringComparison.Ordinal));

    /// <summary>Whether the model picker should say that a model still needs a download.</summary>
    public bool IsVoiceModelMissing(string? id) =>
        _environment is { } environment && VoiceModel(id) is { } model && !environment.IsInstalled(model);

    /// <summary>The mode can be saved with this model, but it cannot transcribe before a download.</summary>
    public bool ShowLocalModelMissing => IsOnDeviceSource && IsVoiceModelMissing(_transcriptionModel);

    private void OnInstalledModelsChanged(object? sender, EventArgs args)
    {
        _localLlmModels = null;
        NotifyEditorReveals();
    }

    /// <summary>
    /// The picker opens On-device on a model this computer has, whichever engine runs it
    /// (macOS ModeEditorDefaults.onDeviceModel). With none installed the choice stays as it is.
    /// </summary>
    private void PreferInstalledVoiceModel()
    {
        if (_loadingEditor || !IsVoiceModelMissing(_transcriptionModel)) return;
        if (_environment!.InstalledVoiceModels() is not [var model, ..]) return;
        LocalEngine = EngineOf(model);
        if (_transcriptionModel != model.Id) TranscriptionModel = model.Id;
    }

    private static string EngineOf(ManagedModel model) => model.Kind == ManagedModelKind.Parakeet ? "parakeet" : "whisper";

    // ---- the on-device clean-up model ------------------------------------------------------

    private IReadOnlyList<string>? _localLlmModels;
    private string? _localLlmModelsExtra;

    /// <summary>
    /// The clean-up models on this computer. The mode's own model stays in the list while its file is
    /// missing, so opening a mode never swaps its model.
    /// </summary>
    public IReadOnlyList<string> LocalPostProcessingModels
    {
        get
        {
            var extra = string.IsNullOrWhiteSpace(_localPostProcessingModel) || InstalledLocalLlms().Contains(_localPostProcessingModel)
                ? null : _localPostProcessingModel;
            // A picked model must not shorten the list under the picker, so a listed extra row stays.
            if (_localLlmModels is not null && (extra is null || extra == _localLlmModelsExtra)) return _localLlmModels;
            _localLlmModelsExtra = extra;
            return _localLlmModels = extra is null ? InstalledLocalLlms() : [extra, .. InstalledLocalLlms()];
        }
    }

    private IReadOnlyList<string> InstalledLocalLlms() =>
        _environment?.InstalledLocalLlms() ?? [.. PortableModelCatalog.LocalLlm.Select(model => model.Id)];

    /// <summary>The picked row. Null writes come from a picker whose list is being replaced.</summary>
    public string? SelectedLocalPostProcessingModel
    {
        get => ShowLocalPostProcessingModel && _localPostProcessingModel.Length > 0 ? _localPostProcessingModel : null;
        set { if (!string.IsNullOrEmpty(value) && ShowLocalPostProcessingModel) LocalPostProcessingModel = value; }
    }

    public bool IsLocalLlmMissing(string? fileName) =>
        _environment is not null && !string.IsNullOrWhiteSpace(fileName) && !InstalledLocalLlms().Contains(fileName);

    /// <summary>On-device clean-up needs a model file, and the chosen one is not here.</summary>
    public bool ShowLocalLlmMissing => ShowLocalPostProcessingModel && IsLocalLlmMissing(_localPostProcessingModel);

    /// <summary>On-device clean-up opens on an installed model, or on the recommended one to download.</summary>
    private void SeedLocalPostProcessingModel()
    {
        if (_loadingEditor || !IsPpOnDeviceSource || !string.IsNullOrWhiteSpace(_localPostProcessingModel)) return;
        LocalPostProcessingModel = InstalledLocalLlms().FirstOrDefault()
            ?? (PortableModelCatalog.LocalLlm.FirstOrDefault(model => model.IsRecommended) ?? PortableModelCatalog.LocalLlm[0]).Id;
    }
}
