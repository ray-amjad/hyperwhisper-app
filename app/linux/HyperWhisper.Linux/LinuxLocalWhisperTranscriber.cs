using HyperWhisper.Data.Entities;
using HyperWhisper.LocalInference;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.Linux.Platform.SystemIntegration;
using System.Runtime.Versioning;

namespace HyperWhisper.Linux;

// This file is also compiled into HyperWhisper.Linux.E2E.Tests, which has no
// assembly-level SupportedOSPlatform("linux"); the type-level attribute keeps
// CA1416 satisfied there for the Linux-only CUDA package checks (#1002).
[SupportedOSPlatform("linux")]
internal sealed class LinuxLocalWhisperTranscriber : IRecordedAudioTranscriber, IDisposable
{
    private readonly string _modelsDirectory;
    private readonly ILocalWhisperService _service;
    private readonly ILinuxWhisperRuntimePreferenceSource _preferences;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private LocalWhisperLoadOptions? _loadedOptions;
    private bool _disposed;

    public LinuxLocalWhisperTranscriber(string modelsDirectory)
        : this(modelsDirectory, new LocalWhisperService(), new EnvironmentWhisperRuntimePreferenceSource())
    {
    }

    internal LinuxLocalWhisperTranscriber(
        string modelsDirectory,
        ILocalWhisperService service,
        ILinuxWhisperRuntimePreferenceSource preferences)
    {
        _modelsDirectory = Path.GetFullPath(modelsDirectory ?? throw new ArgumentNullException(nameof(modelsDirectory)));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
    }

    public TranscriptionBackendCapability Capability
    {
        get
        {
            var (modelPath, probeFailure) = TryResolveModelPath();
            var preference = _preferences.Resolve();
            var displayName = _service.IsLoaded
                ? DisplayNameForRuntime(_service.Runtime, preference)
                : preference.DisplayName;
            // The status line names the missing hyperwhisper-cuda package (#1002).
            // Results keep the plain runtime label, so history stays clean.
            if (preference.Notice is not null) displayName = $"{displayName} · {preference.Notice}";
            if (modelPath is null)
                return new TranscriptionBackendCapability(
                    false,
                    displayName,
                    probeFailure ?? $"Local Whisper is unavailable. Place a ggml .bin model in {_modelsDirectory} or set HYPERWHISPER_MODEL_PATH.");
            return preference.Unavailable
                ? new TranscriptionBackendCapability(false, displayName, LinuxCudaPackage.MissingFailure)
                : new TranscriptionBackendCapability(true, displayName);
        }
    }

    public async Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        string? language,
        CancellationToken cancellationToken = default)
        => await TranscribeSelectedAsync(audioPath, language, null, false, cancellationToken).ConfigureAwait(false);

    public Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default) =>
        TranscribeSelectedAsync(
            audioPath,
            request.Language,
            ModelId(request.SelectedMode),
            request.StoreWordTimestamps,
            cancellationToken);

    private async Task<PortableTranscriptionResult> TranscribeSelectedAsync(
        string audioPath,
        string? language,
        string? modelId,
        bool requestWordTimestamps,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (modelPath, modelFailure) = TryResolveModelPath(modelId);
        var preference = _preferences.Resolve();
        if (modelPath is null)
            return PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.BackendUnavailable,
                modelFailure ?? Capability.UnavailableReason!,
                Capability.DisplayName);
        if (preference.Unavailable)
            return PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.BackendUnavailable,
                LinuxCudaPackage.MissingFailure,
                preference.DisplayName);

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loadOptions = new LocalWhisperLoadOptions(
                modelPath,
                preference.Backend,
                preference.GpuDevice,
                preference.AllowCpuFallback);
            if (_loadedOptions != loadOptions)
            {
                var loaded = await _service.LoadAsync(
                    loadOptions,
                    cancellationToken).ConfigureAwait(false);
                if (!loaded.IsSuccess)
                    return MapFailure(loaded, preference.DisplayName);
                // Once per load, like the head's other stderr notices; backend names only (#1002).
                if (preference.Notice is not null)
                    try { Console.Error.WriteLine($"HyperWhisper whisper: CUDA requested but hyperwhisper-cuda is not installed; using {preference.Backend}."); } catch { }
                if (!preference.AllowCpuFallback
                    && preference.Backend != LocalWhisperBackend.Cpu
                    && !RuntimeMatches(preference.Backend, loaded.Runtime))
                {
                    return PortableTranscriptionResult.Failed(
                        PortableTranscriptionErrorCode.BackendUnavailable,
                        "The selected Whisper GPU runtime was not activated and CPU fallback is disabled.",
                        preference.DisplayName);
                }
                _loadedOptions = loadOptions;
            }

            var result = await _service.TranscribeAsync(
                new LocalWhisperRequest(
                    audioPath,
                    NormalizeLanguage(language),
                    IncludeWordTimestamps: requestWordTimestamps,
                    // No window of a long recording is primed with the text decoded
                    // before it, so a repeated phrase cannot replace the rest of the
                    // speech (#1559, the Windows fix is #1560). Linux sends no prompt.
                    MaxLastTextTokensZero: true,
                    TrimTrailingSilence: true),
                cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? PortableTranscriptionResult.Success(result.Text!, DisplayNameForRuntime(result.Runtime, preference)) with
                {
                    Timestamps = MapTimestamps(result.Timestamps),
                }
                : MapFailure(result, preference.DisplayName);
        }
        catch (OperationCanceledException)
        {
            return PortableTranscriptionResult.Failed(
                PortableTranscriptionErrorCode.Cancelled,
                "Local transcription was cancelled.",
                preference.DisplayName);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private static TranscriptionTimestamps? MapTimestamps(LocalWhisperTimestamps? timestamps) => timestamps is null
        ? null
        : new(
            timestamps.Segments.Select(item => new TranscriptionSegmentTimestamp(
                item.Id, item.Start, item.End, item.Text)).ToArray(),
            timestamps.Words.Select(item => new TranscriptionWordTimestamp(
                item.Word, item.Start, item.End, item.Probability)).ToArray(),
            timestamps.RawText);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _service.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _loadGate.Dispose();
    }

    private (string? Path, string? Failure) TryResolveModelPath(string? modelId = null)
    {
        try
        {
            var configured = Environment.GetEnvironmentVariable("HYPERWHISPER_MODEL_PATH");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                var fullPath = Path.GetFullPath(configured);
                return File.Exists(fullPath)
                    ? (fullPath, null)
                    : (null, "The configured local Whisper model does not exist or is inaccessible.");
            }
            if (!Directory.Exists(_modelsDirectory)) return (null, null);
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                var selected = PortableModelCatalog.Whisper.FirstOrDefault(model =>
                    string.Equals(model.Id, modelId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (selected is null)
                    return (null, "The selected local Whisper model is not supported.");
                var selectedPath = Path.Combine(_modelsDirectory, selected.StorageName);
                return File.Exists(selectedPath)
                    ? (selectedPath, null)
                    : (null, "The selected local Whisper model is not downloaded.");
            }
            return (DefaultModelPath(_modelsDirectory), null);
        }
        catch (Exception)
        {
            return (null, "The local Whisper model location could not be inspected safely.");
        }
    }

    /// <summary>The model id a mode asks for; blank runs <see cref="DefaultModelFileName"/>.</summary>
    internal static string? ModelId(Mode? mode) => mode?.ModelType ?? mode?.Model;

    /// <summary>The file a mode with no model id runs on, or null when none is installed.</summary>
    internal static string? DefaultModelFileName(string modelsDirectory)
    {
        try { return Path.GetFileName(DefaultModelPath(modelsDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? DefaultModelPath(string modelsDirectory) =>
        Directory.EnumerateFiles(modelsDirectory, "ggml*.bin", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();

    private static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : language.Trim();

    private static PortableTranscriptionResult MapFailure(LocalWhisperResult result, string displayName)
    {
        var failure = result.Failure!;
        var code = failure.Code switch
        {
            LocalWhisperErrorCode.InvalidRequest => PortableTranscriptionErrorCode.InvalidRequest,
            LocalWhisperErrorCode.RuntimeUnavailable or LocalWhisperErrorCode.ModelLoadFailed => PortableTranscriptionErrorCode.BackendUnavailable,
            LocalWhisperErrorCode.Cancelled => PortableTranscriptionErrorCode.Cancelled,
            _ => PortableTranscriptionErrorCode.TranscriptionFailed,
        };
        return PortableTranscriptionResult.Failed(code, failure.Message, displayName);
    }

    private static bool RuntimeMatches(LocalWhisperBackend backend, string? runtime) => backend switch
    {
        LocalWhisperBackend.Cuda12 => runtime?.Contains("Cuda12", StringComparison.OrdinalIgnoreCase) == true,
        LocalWhisperBackend.Vulkan => runtime?.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) == true,
        _ => runtime?.Contains("Cpu", StringComparison.OrdinalIgnoreCase) == true,
    };

    private static string DisplayNameForRuntime(string? runtime, LinuxWhisperRuntimePreference preference)
    {
        if (runtime?.Contains("Cuda12", StringComparison.OrdinalIgnoreCase) == true) return "Local Whisper (CUDA 12)";
        if (runtime?.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) == true) return "Local Whisper (Vulkan)";
        if (runtime?.Contains("Cpu", StringComparison.OrdinalIgnoreCase) == true
            && preference.Backend != LocalWhisperBackend.Cpu) return "Local Whisper (CPU fallback)";
        return preference.DisplayName;
    }
}

/// <param name="Notice">Why the backend differs from the one chosen (the CUDA
/// package is missing), or null.</param>
/// <param name="Unavailable">The chosen backend cannot run and nothing may
/// replace it.</param>
internal sealed record LinuxWhisperRuntimePreference(
    LocalWhisperBackend Backend,
    bool AllowCpuFallback,
    int GpuDevice = 0,
    string? Notice = null,
    bool Unavailable = false)
{
    public string DisplayName => Backend switch
    {
        LocalWhisperBackend.Cuda12 => $"Local Whisper (CUDA 12{FallbackSuffix})",
        LocalWhisperBackend.Vulkan => $"Local Whisper (Vulkan{FallbackSuffix})",
        _ => "Local Whisper (CPU)",
    };

    private string FallbackSuffix => AllowCpuFallback ? "; CPU fallback" : string.Empty;
}

internal interface ILinuxWhisperRuntimePreferenceSource
{
    LinuxWhisperRuntimePreference Resolve();
}

internal sealed class EnvironmentWhisperRuntimePreferenceSource : ILinuxWhisperRuntimePreferenceSource
{
    public LinuxWhisperRuntimePreference Resolve() => new(
        Parse(Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND")),
        !string.Equals(Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK"), "0", StringComparison.Ordinal));

    internal static LocalWhisperBackend Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "cuda" or "cuda12" => LocalWhisperBackend.Cuda12,
        "vulkan" => LocalWhisperBackend.Vulkan,
        _ => LocalWhisperBackend.Cpu,
    };
}

[SupportedOSPlatform("linux")]
internal sealed class LinuxWhisperRuntimePreferenceSource(
    IPrivateFileService files,
    IAppPaths paths,
    IGpuInfoProvider gpu,
    INativeRuntimeLocator? runtime = null) : ILinuxWhisperRuntimePreferenceSource
{
    // Read once: Whisper.net pins its native runtime for the whole process, so a
    // hyperwhisper-cuda installed while the app runs takes effect on restart.
    private readonly Lazy<INativeRuntimeLocator> _runtime =
        new(() => runtime ?? new LinuxNativeRuntimeLocator());

    public LinuxWhisperRuntimePreference Resolve()
    {
        var settings = new PortableSettingsService(files, paths);
        _ = settings.Load();
        var configured = Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND")
            ?? settings.Get("localWhisperBackend", "auto");
        var allowFallback = Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK") switch
        {
            "0" => false,
            "1" => true,
            _ => settings.Get("allowLocalWhisperCpuFallback", true),
        };
        return Resolve(configured, allowFallback);
    }

    /// <summary>What a picker choice resolves to on this machine, before it is saved.</summary>
    internal LinuxWhisperRuntimePreference Resolve(string? configured, bool allowFallback)
    {
        configured ??= "auto";
        if (!string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase))
            return WithCudaPackage(EnvironmentWhisperRuntimePreferenceSource.Parse(configured), allowFallback);
        var detected = gpu.GetBestGpu();
        var backend = detected.Value switch
        {
            { SupportsCuda: true } => LocalWhisperBackend.Cuda12,
            { SupportsVulkan: true } => LocalWhisperBackend.Vulkan,
            _ => LocalWhisperBackend.Cpu,
        };
        return WithCudaPackage(backend, allowFallback);
    }

    /// <summary>
    /// The Model Library's Whisper status line for the picker's choice: names the
    /// missing hyperwhisper-cuda package and the backend Whisper uses instead (#1002).
    /// Null when the choice runs as picked, and for "auto", whose GPU probe runs
    /// subprocesses this UI-thread binding must not wait on.
    /// </summary>
    internal string? DescribeChoice(string? configured, bool allowFallback) =>
        configured is null || string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : Describe(Resolve(configured, allowFallback));

    internal static string? Describe(LinuxWhisperRuntimePreference preference)
    {
        if (preference.Notice is null) return null;
        if (preference.Unavailable) return LinuxCudaPackage.MissingFailure;
        var fallback = preference.Backend == LocalWhisperBackend.Vulkan ? "Vulkan" : "CPU";
        return $"{preference.Notice}; Whisper falls back to {fallback}.";
    }

    /// <summary>CUDA 12 ships in hyperwhisper-cuda (#1002); without it, fall back.</summary>
    private LinuxWhisperRuntimePreference WithCudaPackage(LocalWhisperBackend backend, bool allowFallback)
    {
        if (backend != LocalWhisperBackend.Cuda12) return new(backend, allowFallback);
        var choice = LinuxCudaPackage.Choose(_runtime.Value, "whisper", NativeComputeBackend.Cuda, allowFallback);
        var selected = choice.Backend switch
        {
            NativeComputeBackend.Vulkan => LocalWhisperBackend.Vulkan,
            NativeComputeBackend.Cpu => LocalWhisperBackend.Cpu,
            _ => LocalWhisperBackend.Cuda12,
        };
        return new(selected, allowFallback, Notice: choice.Notice, Unavailable: choice.Unavailable);
    }
}
