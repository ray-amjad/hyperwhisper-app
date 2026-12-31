using HyperWhisper.ModelManagement;

namespace HyperWhisper.PortableApplication;

/// <summary>
/// What the mode pages must know about this computer and this account: which models are on the disk,
/// and whether HyperWhisper Cloud can run. Without one, every model counts as installed.
/// </summary>
/// <param name="isInstalled">Whether the model's files are complete.</param>
/// <param name="extraLocalLlmFiles">GGUF files the user put beside the downloaded clean-up models.</param>
/// <param name="hasCloudAccount">Whether a working HyperWhisper Cloud account key is stored.</param>
public sealed class ModeEditorEnvironment(
    Func<ManagedModel, bool> isInstalled,
    Func<IReadOnlyList<string>>? extraLocalLlmFiles = null,
    Func<bool>? hasCloudAccount = null)
{
    // The order macOS offers installed models in (ModeEditorDefaults.sortedLocalModelIds).
    private static readonly string[] PreferredFirst = ["parakeet-v3", "qwen3-asr-0.6b", "nemotron-3.5-ml-560ms"];

    private readonly Dictionary<string, bool> _installed = new(StringComparer.Ordinal);
    private IReadOnlyList<string>? _extraFiles;

    /// <summary>A download finished or a model was deleted.</summary>
    public event EventHandler? InstalledModelsChanged;

    public bool HasCloudAccount => hasCloudAccount?.Invoke() ?? true;

    /// <summary>Looks at the disk again: an editor opens, or the installed models changed.</summary>
    public void Refresh()
    {
        lock (_installed) { _installed.Clear(); _extraFiles = null; }
    }

    public void NotifyInstalledModelsChanged()
    {
        Refresh();
        InstalledModelsChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsInstalled(ManagedModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        lock (_installed)
        {
            if (!_installed.TryGetValue(model.Id, out var known)) _installed[model.Id] = known = isInstalled(model);
            return known;
        }
    }

    /// <summary>The installed transcription models, the one macOS would offer first at the front.</summary>
    public IReadOnlyList<ManagedModel> InstalledVoiceModels() =>
    [
        .. PortableModelCatalog.All
            .Where(model => model.Kind is ManagedModelKind.Whisper or ManagedModelKind.Parakeet && IsInstalled(model))
            .OrderBy(model => Array.IndexOf(PreferredFirst, model.Id) is >= 0 and var preferred ? preferred
                : model.Kind == ManagedModelKind.Whisper ? PreferredFirst.Length : PreferredFirst.Length + 1),
    ];

    /// <summary>The clean-up models on the disk: the catalog's, then the user's own GGUF files.</summary>
    public IReadOnlyList<string> InstalledLocalLlms()
    {
        string[] installed = [.. PortableModelCatalog.LocalLlm.Where(IsInstalled).Select(model => model.Id)];
        lock (_installed) _extraFiles ??= extraLocalLlmFiles?.Invoke() ?? [];
        return [.. installed, .. _extraFiles.Where(file => PortableModelCatalog.LocalLlm.All(model => model.Id != file))];
    }

    /// <summary>The GGUF files in a folder, or none when it cannot be read.</summary>
    public static IReadOnlyList<string> GgufFiles(string? directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? [.. Directory.EnumerateFiles(directory).Select(path => Path.GetFileName(path))
                    // A search pattern is case-sensitive on Linux, and the editor accepts "Mine.GGUF".
                    .Where(name => name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }
}
