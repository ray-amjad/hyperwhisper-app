using System.Diagnostics.CodeAnalysis;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;

namespace HyperWhisper.Linux;

/// <summary>The local text model of a mode comes into memory with the mode, not with the first clean-up.</summary>
internal sealed partial class LinuxLocalPostProcessor
{
    private static bool IsModelFileName([NotNullWhen(true)] string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && fileName == Path.GetFileName(fileName)
        && !fileName.Contains('\\')
        && fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    /// <summary>The model file this mode's clean-up runs, or null. The router asks the same two things.</summary>
    internal static string? ModelFileFor(Mode mode) => mode.PostProcessingMode == 2
        && string.Equals(mode.PostProcessingProvider, LocalLlmProviderId, StringComparison.OrdinalIgnoreCase)
        && IsModelFileName(mode.LocalPostProcessingModel) ? mode.LocalPostProcessingModel : null;

    /// <summary>
    /// True when the app closed while it read this file. The library then offers a new download, and
    /// neither the mode nor a clean-up tries the file again.
    /// </summary>
    private static bool EndedTheApp(string path)
    {
        if (!LocalModelLoadGuard.NeverCameBack(path)) return false;
        LocalModelHealth.MarkBroken(path);
        return true;
    }

    /// <summary>
    /// Loads the mode's text model, as macOS does when a mode is selected (TranscriptionModelManager).
    /// False when the mode has none, it is not downloaded, it would not fit into the free memory, or
    /// it failed; the first clean-up then loads it as before.
    /// </summary>
    public async Task<bool> PrewarmAsync(Mode mode, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ModelFileFor(mode) is not { } fileName) return false;
        var path = Path.Combine(_modelsDirectory, fileName);
        if (!File.Exists(path) || !LinuxMemory.HasRoomFor(path)) return false;
        if (EndedTheApp(path)) return false;
        var allowCpuFallback = _settings.Get("allowLocalLlmCpuFallback", true);
        if (ResolveBackend(ParseBackend(_settings.Get("localLlmBackend", "cpu")), allowCpuFallback, out _) is not { } backend) return false;
        using var note = LocalModelLoadGuard.Enter(path);
        return await _service.PrewarmAsync(path, backend, allowCpuFallback, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gives the text model's memory back unless a clean-up runs.</summary>
    public async Task<bool> UnloadIfIdleAsync() => !_disposed && await _service.UnloadIfIdleAsync().ConfigureAwait(false);
}
