using System.Text;
using System.Text.Json;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Transcription;

namespace HyperWhisper.TranscriptionRouting;

/// <param name="Transcription">
/// The response-timeout FLOOR for one whole-file request: the whole budget for a short or
/// unreadable file. The real wait grows with the audio length (#1569); see
/// <see cref="ParakeetDaemonTranscriber.ComputeResponseTimeout"/>.
/// </param>
public sealed record ParakeetDaemonTimeouts(
    TimeSpan Startup,
    TimeSpan Transcription,
    TimeSpan Shutdown)
{
    public static ParakeetDaemonTimeouts Default { get; } = new(
        TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(3));
}

/// <summary>Serialized JSON-lines client for the packaged Parakeet daemon.</summary>
public sealed partial class ParakeetDaemonTranscriber : IRecordedAudioTranscriber, IDisposable
{
    private readonly INativeRuntimeLocator _runtime;
    private readonly IChildProcessLauncher _launcher;
    private readonly string _modelsRoot;
    private readonly string _vadModelPath;
    private readonly ParakeetDaemonTimeouts _timeouts;
    private readonly LocalModelLoadActivity _loadActivity;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Cancelled by Dispose once the in-flight response has had the floor (#1569): the
    // scaled wait can be hours, and Dispose blocks its (UI) thread on the gate.
    private readonly CancellationTokenSource _disposeCts = new();
    private IChildProcess? _process;
    private StreamReader? _stdout;
    private StreamWriter? _stdin;
    private Task? _stderrDrain;
    private string? _loadedModel;
    private string? _loadedLanguage;
    private string? _provider;
    private bool _disposed;

    public ParakeetDaemonTranscriber(
        INativeRuntimeLocator runtime,
        IChildProcessLauncher launcher,
        string modelsDirectory,
        string? vadModelPath = null,
        ParakeetDaemonTimeouts? timeouts = null,
        LocalModelLoadActivity? loadActivity = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _modelsRoot = Path.GetFullPath(Path.Combine(
            modelsDirectory ?? throw new ArgumentNullException(nameof(modelsDirectory)), "Parakeet"));
        _vadModelPath = Path.GetFullPath(vadModelPath ?? Path.Combine(
            AppContext.BaseDirectory, "parakeet-engine", "silero_vad.onnx"));
        _timeouts = timeouts ?? ParakeetDaemonTimeouts.Default;
        _loadActivity = loadActivity ?? LocalModelLoadActivity.Shared;
    }

    /// <summary>The model id this client records in <see cref="LocalModelLoadActivity"/>.</summary>
    internal const string LoadActivityModelId = "parakeet";

    /// <summary>
    /// The hard ceiling on one request's response timeout. It only guards against a
    /// nonsense duration from a broken header; no real input reaches it before several
    /// hours of audio.
    /// </summary>
    internal static readonly TimeSpan MaxResponseTimeout = TimeSpan.FromHours(24);

    /// <summary>
    /// How long to wait for the daemon's one reply to an <c>audio_path</c> request (#1569,
    /// the Linux side of Windows #1562).
    ///
    /// The daemon answers once, for the whole file, so the wait must grow with the audio:
    /// <c>floor + audioSeconds * floor / 30</c>. With the default 180 s floor that is 6 s of
    /// wait per audio second, so a 600 s file gets 3,780 s. A short clip keeps the floor.
    /// An unknown, zero, negative or non-finite duration falls back to the floor alone,
    /// and the 24 h <see cref="MaxResponseTimeout"/> bounds a nonsense header.
    /// </summary>
    internal static TimeSpan ComputeResponseTimeout(TimeSpan floor, double? audioSeconds)
    {
        if (audioSeconds is not { } seconds || !double.IsFinite(seconds) || seconds <= 0)
            return floor;
        if (floor >= MaxResponseTimeout) return floor;
        var scaledSeconds = floor.TotalSeconds + seconds * floor.TotalSeconds / 30.0;
        return scaledSeconds >= MaxResponseTimeout.TotalSeconds
            ? MaxResponseTimeout
            : TimeSpan.FromSeconds(scaledSeconds);
    }

    public TranscriptionBackendCapability Capability
    {
        get
        {
            var executable = _runtime.FindExecutable("parakeet-engine");
            return executable.IsSuccess
                ? new(true, "Parakeet (packaged daemon)")
                : new(false, "Parakeet", "The packaged Parakeet daemon is unavailable.");
        }
    }

    public Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        string? language,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.InvalidRequest,
            "Parakeet requires a selected mode and model.",
            "Parakeet"));

    public async Task<PortableTranscriptionResult> TranscribeAsync(
        string audioPath,
        TranscriptionWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(audioPath))
            return Failure(PortableTranscriptionErrorCode.InvalidRequest, "The audio file does not exist.");
        var unresolved = Resolve(request.SelectedMode, request.Language,
            out var model, out var modelDirectory, out var language);
        if (unresolved is not null) return unresolved;
        // Read before the gate: only the header is parsed, and an unreadable or non-WAV
        // file gives null, which keeps the fixed floor.
        var responseTimeout = ComputeResponseTimeout(
            _timeouts.Transcription, WaveFileDuration.TryReadSeconds(audioPath));
        try { await _gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        { return Failure(PortableTranscriptionErrorCode.Cancelled, "Parakeet transcription was cancelled."); }

        try
        {
            try
            {
                if (!IsReusable(model!.Id, language))
                {
                    // A cold load: first use, a mode/language/model switch, or a restart after
                    // the daemon died. The overlay reads "Loading model…" until it ends (macOS
                    // #3151); ended in finally, so a failure or cancellation also clears it.
                    var loadToken = _loadActivity.Begin(LoadActivityModelId);
                    PortableTranscriptionResult? started;
                    try
                    {
                        await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
                        started = await StartDaemonAsync(model, modelDirectory!, language, cancellationToken).ConfigureAwait(false);
                    }
                    finally { _loadActivity.End(loadToken); }
                    if (started is not null) return started;
                }

                var payload = JsonSerializer.Serialize(new { audio_path = Path.GetFullPath(audioPath) });
                await _stdin!.WriteLineAsync(payload).ConfigureAwait(false);
                await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
                string? response;
                using (var responseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token))
                    response = await ReadLineAsync(_stdout!, responseTimeout, responseCts.Token).ConfigureAwait(false);
                if (response is null)
                {
                    await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
                    return Failure(PortableTranscriptionErrorCode.TranscriptionFailed, "The Parakeet daemon stopped unexpectedly.");
                }

                using var document = JsonDocument.Parse(response);
                if (document.RootElement.TryGetProperty("text", out var text)
                    && !string.IsNullOrWhiteSpace(text.GetString()))
                    return PortableTranscriptionResult.Success(
                        text.GetString()!.Trim(),
                        $"Parakeet {model.Id} ({_provider ?? "cpu"})");
                return Failure(PortableTranscriptionErrorCode.TranscriptionFailed,
                    document.RootElement.TryGetProperty("error", out _)
                        ? "The Parakeet daemon could not transcribe the audio."
                        : "The Parakeet daemon returned no speech.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
                || _disposeCts.IsCancellationRequested)
            {
                await StopDaemonAsync(CancellationToken.None, force: true).ConfigureAwait(false);
                return Failure(PortableTranscriptionErrorCode.Cancelled, "Parakeet transcription was cancelled.");
            }
            catch (TimeoutException)
            {
                await StopDaemonAsync(CancellationToken.None, force: true).ConfigureAwait(false);
                return Failure(PortableTranscriptionErrorCode.TranscriptionFailed, "The Parakeet daemon timed out.");
            }
            catch (JsonException)
            {
                await StopDaemonAsync(CancellationToken.None, force: true).ConfigureAwait(false);
                return Failure(PortableTranscriptionErrorCode.TranscriptionFailed, "The Parakeet daemon returned an invalid response.");
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
            {
                await StopDaemonAsync(CancellationToken.None, force: true).ConfigureAwait(false);
                return Failure(PortableTranscriptionErrorCode.TranscriptionFailed, "The Parakeet daemon connection failed.");
            }
        }
        finally { _lastUsed = TimeProvider.System.GetTimestamp(); _gate.Release(); }
    }

    /// <summary>
    /// Loads the daemon for <paramref name="mode"/> before its first dictation (#1791), as
    /// Windows loads Parakeet on mode select. <paramref name="language"/> is the request
    /// language the head would send (it wins over the mode's own, as in
    /// <see cref="TranscribeAsync(string, TranscriptionWorkflowRequest, CancellationToken)"/>).
    /// A request that arrives meanwhile waits on the same gate and reuses the loaded daemon.
    /// Returns true when the daemon for this mode is loaded and has run one warm-up decode;
    /// a model that is not downloaded, a missing daemon, a failed start or a daemon that
    /// dies during the warm-up gives false and leaves nothing running.
    /// </summary>
    public async Task<bool> PrewarmAsync(
        Mode mode,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mode);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Resolve(mode, language, out var model, out var modelDirectory, out var resolvedLanguage) is not null)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        try { await _gate.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        try
        {
            if (_disposed) return false;
            if (IsReusable(model!.Id, resolvedLanguage)) return true;
            // A dictation that queues behind this prewarm on the gate waits for the load
            // and the warm-up decode, so both count as loading (macOS #3151).
            var loadToken = _loadActivity.Begin(LoadActivityModelId);
            try
            {
                await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
                if (await StartDaemonAsync(model, modelDirectory!, resolvedLanguage, linked.Token)
                    .ConfigureAwait(false) is not null) return false;
                if (await WarmUpAsync(linked.Token).ConfigureAwait(false))
                {
                    _lastUsed = TimeProvider.System.GetTimestamp();
                    return true;
                }
                await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException
                or JsonException or IOException or InvalidOperationException or ObjectDisposedException)
            {
                await StopDaemonAsync(CancellationToken.None, force: true).ConfigureAwait(false);
                return false;
            }
            finally { _loadActivity.End(loadToken); }
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // As on main, an in-flight request gets up to the floor to finish; past that it is
        // cancelled, so teardown never waits out a long file's scaled budget (#1569, as
        // Windows #1562 keeps its teardown wait at the engine floor).
        _disposeCts.CancelAfter(_timeouts.Transcription);
        _gate.Wait();
        try { StopDaemonAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        finally { _gate.Release(); _gate.Dispose(); _disposeCts.Dispose(); }
    }

    private async Task<PortableTranscriptionResult?> StartDaemonAsync(
        ManagedModel model,
        string modelDirectory,
        string language,
        CancellationToken cancellationToken)
    {
        var executable = _runtime.FindExecutable("parakeet-engine");
        if (executable.IsFailure)
            return Failure(PortableTranscriptionErrorCode.BackendUnavailable, "The packaged Parakeet daemon is unavailable.");

        var arguments = new List<string>
        {
            "--model", modelDirectory,
            // The packaged .NET daemon derives both language hints and TDT
            // no-space joining from --language.
            "--language", language,
        };
        if (File.Exists(_vadModelPath))
        {
            arguments.Add("--vad-model");
            arguments.Add(_vadModelPath);
        }
        arguments.Add("--engine");
        arguments.Add(EngineFor(model.Id));
        var started = _launcher.Start(new ChildProcessStartRequest
        {
            ExecutablePath = executable.Value!,
            WorkingDirectory = Path.GetDirectoryName(executable.Value!)!,
            Arguments = arguments,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (started.IsFailure)
            return Failure(PortableTranscriptionErrorCode.BackendUnavailable, "The Parakeet daemon could not be started.");

        _process = started.Value!;
        _stdin = new StreamWriter(_process.StandardInput!, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        _stdout = new StreamReader(_process.StandardOutput!, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var stderr = new StderrTail();
        _stderrDrain = stderr.ReadAsync(_process.StandardError!);

        var ready = await ReadLineAsync(_stdout, StartupTimeout(model.Id), cancellationToken).ConfigureAwait(false);
        if (ready is null)
        {
            await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
            // The stop waited for the end of the daemon's stderr.
            if (IsModelFault(stderr.Lines, modelDirectory)) LocalModelHealth.MarkBroken(modelDirectory);
            return Failure(PortableTranscriptionErrorCode.BackendUnavailable, "The Parakeet daemon exited during startup.");
        }
        using var document = JsonDocument.Parse(ready);
        if (!document.RootElement.TryGetProperty("status", out var status)
            || status.GetString() != "ready")
        {
            await StopDaemonAsync(CancellationToken.None).ConfigureAwait(false);
            if (IsModelFault(stderr.Lines, modelDirectory)) LocalModelHealth.MarkBroken(modelDirectory);
            return Failure(PortableTranscriptionErrorCode.BackendUnavailable, "The Parakeet daemon failed to initialize.");
        }
        _provider = document.RootElement.TryGetProperty("provider", out var provider)
            ? provider.GetString() : "cpu";
        LocalModelHealth.ClearBroken(modelDirectory);
        _loadedModel = model.Id;
        _loadedLanguage = language;
        return null;
    }

    /// <summary>The length of the silent clip <see cref="WarmUpAsync"/> decodes.</summary>
    internal const int WarmUpSeconds = 3;

    /// <summary>
    /// Runs one throwaway decode of a silent clip on the just-loaded daemon (#1791). The
    /// ready line only means the model is loaded; ONNX Runtime still pays its one-time
    /// first-inference setup on the first real request, which kept the first dictation
    /// ~25-40% slower than the second. Any reply (text, empty or an error) means the
    /// decode ran; no reply means the daemon died and the prewarm failed.
    /// </summary>
    private async Task<bool> WarmUpAsync(CancellationToken cancellationToken)
    {
        var clip = Path.Combine(Path.GetTempPath(), $"hyperwhisper-parakeet-warmup-{Guid.NewGuid():N}.wav");
        try
        {
            await File.WriteAllBytesAsync(clip, SilentWave(WarmUpSeconds), cancellationToken).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(new { audio_path = clip });
            await _stdin!.WriteLineAsync(payload).ConfigureAwait(false);
            await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
            return await ReadLineAsync(_stdout!, _timeouts.Transcription, cancellationToken)
                .ConfigureAwait(false) is not null;
        }
        finally { try { File.Delete(clip); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>A 16 kHz mono PCM16 WAV of <paramref name="seconds"/> of silence.</summary>
    internal static byte[] SilentWave(int seconds)
    {
        const int sampleRate = 16_000;
        var dataBytes = sampleRate * 2 * seconds;
        var wave = new byte[44 + dataBytes];
        using var writer = new BinaryWriter(new MemoryStream(wave));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        return wave;
    }

    /// <summary>
    /// The catalog model a mode's Parakeet model id names, or null. The one
    /// lookup, so the Local API's MODEL_NOT_FOUND check (issue #1935) refuses
    /// exactly the ids this transcriber would refuse.
    /// </summary>
    public static ManagedModel? FindModel(string? modelId)
    {
        var trimmed = modelId?.Trim();
        return PortableModelCatalog.Parakeet.FirstOrDefault(item =>
            string.Equals(item.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The one model/language resolution for a request and a prewarm (#1791), so a prewarm
    /// loads exactly the daemon the next request for the same mode will reuse.
    /// </summary>
    private PortableTranscriptionResult? Resolve(
        Mode? mode,
        string? requestLanguage,
        out ManagedModel? model,
        out string? modelDirectory,
        out string language)
    {
        model = FindModel(mode?.LocalParakeetModel);
        modelDirectory = null;
        language = NormalizeLanguage(requestLanguage ?? mode?.Language);
        if (model is null)
            return Failure(PortableTranscriptionErrorCode.InvalidRequest, "Choose a supported Parakeet model.");

        modelDirectory = Path.GetFullPath(Path.Combine(_modelsRoot, model.StorageName));
        if (!modelDirectory.StartsWith(_modelsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !HasCompleteModel(model, modelDirectory))
            return Failure(PortableTranscriptionErrorCode.BackendUnavailable, "The selected Parakeet model is not downloaded.",
                PortableTranscriptionFailureCause.ModelNotDownloaded);
        return null;
    }

    private bool IsReusable(string model, string language) => _process is { HasExited: false }
        && string.Equals(_loadedModel, model, StringComparison.OrdinalIgnoreCase)
        && string.Equals(_loadedLanguage, language, StringComparison.OrdinalIgnoreCase);

    private async Task StopDaemonAsync(CancellationToken cancellationToken, bool force = false)
    {
        var process = _process;
        _process = null;
        _loadedModel = null;
        _loadedLanguage = null;
        _provider = null;
        if (process is null) return;
        try
        {
            if (force && !process.HasExited)
            {
                await process.TerminateAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (!process.HasExited && _stdin is not null)
            {
                await _stdin.WriteLineAsync("{\"command\":\"quit\"}").ConfigureAwait(false);
                await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
                using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                shutdown.CancelAfter(_timeouts.Shutdown);
                try { await process.WaitForExitAsync(shutdown.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                { await process.TerminateAsync(CancellationToken.None).ConfigureAwait(false); }
            }
        }
        catch { try { await process.TerminateAsync(CancellationToken.None).ConfigureAwait(false); } catch { } }
        finally
        {
            _stdin?.Dispose();
            _stdout?.Dispose();
            _stdin = null;
            _stdout = null;
            await process.DisposeAsync().ConfigureAwait(false);
            if (_stderrDrain is not null) { try { await _stderrDrain.ConfigureAwait(false); } catch { } }
            _stderrDrain = null;
        }
    }

    private static async Task<string?> ReadLineAsync(
        StreamReader reader,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try { return await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException(); }
    }

    private TimeSpan StartupTimeout(string model) => model switch
    {
        "qwen3-asr-0.6b" => _timeouts.Startup,
        "nemotron-3.5-ml-560ms" => Min(_timeouts.Startup, TimeSpan.FromSeconds(45)),
        _ => Min(_timeouts.Startup, TimeSpan.FromSeconds(30)),
    };

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;
    private static string EngineFor(string model) => model switch
    {
        "qwen3-asr-0.6b" => "qwen3",
        "nemotron-3.5-ml-560ms" => "nemotron_ml",
        _ => "nemo_transducer",
    };
    private static bool HasCompleteModel(ManagedModel model, string directory)
    {
        if (!Directory.Exists(directory)) return false;
        if (model.Layout == ManagedModelLayout.FixedFiles)
            return model.Artifacts.Count > 0 && model.Artifacts.All(artifact =>
            {
                var path = Path.Combine(directory, artifact.RelativePath);
                return File.Exists(path) && new FileInfo(path).Length > 0;
            });
        if (model.Layout != ManagedModelLayout.HuggingFaceTree) return false;
        bool Has(string prefix) => Directory.EnumerateFiles(
            directory, prefix + "*.onnx", SearchOption.TopDirectoryOnly).Any(path => new FileInfo(path).Length > 0);
        var tokenizer = Path.Combine(directory, "tokenizer");
        return Has("conv_frontend") && Has("encoder") && Has("decoder")
            && Directory.Exists(tokenizer)
            && Directory.EnumerateFiles(tokenizer, "*", SearchOption.AllDirectories)
                .Any(path => new FileInfo(path).Length > 0);
    }
    private static string NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? "auto" : language.Trim().ToLowerInvariant();
    private PortableTranscriptionResult Failure(PortableTranscriptionErrorCode code, string message,
        PortableTranscriptionFailureCause cause = PortableTranscriptionFailureCause.None) =>
        PortableTranscriptionResult.Failed(code, message,
            _loadedModel is null ? "Parakeet" : $"Parakeet {_loadedModel} ({_provider ?? "cpu"})", cause);
}
