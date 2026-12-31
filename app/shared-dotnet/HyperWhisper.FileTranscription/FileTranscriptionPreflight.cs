using System.Buffers.Binary;
using HyperWhisper.AudioNormalization;
using HyperWhisper.ModelManagement;
using HyperWhisper.SharedCore;

namespace HyperWhisper.FileTranscription;

public enum FileTranscriptionRoute { Local, Cloud }
public enum LocalTranscriptionEngine { Whisper, Parakeet }

public sealed record FileTranscriptionTarget(
    FileTranscriptionRoute Route,
    string Model,
    LocalTranscriptionEngine? LocalEngine = null,
    CloudTranscriptionProvider? CloudProvider = null,
    string? CloudCatalogTier = null);

public sealed record FileAudioMetadata(
    long LengthBytes,
    TimeSpan? Duration,
    ushort? WaveEncoding = null,
    ushort? Channels = null,
    uint? SampleRate = null,
    ushort? BitsPerSample = null,
    bool DataLengthRecomputed = false)
{
    public bool IsMuseCompatibleWave => MetaMuseAudioContract.IsCanonicalWave(this);
}

public enum MetaMuseAudioProblem { None, InvalidFormat, FileTooLarge, DurationTooLong }

/// <summary>
/// Canonical Meta Muse batch-audio rules shared by portable preflight and the
/// Windows transport. Hosts can import other containers only after normalizing
/// them to this exact network contract.
/// </summary>
public static class MetaMuseAudioContract
{
    public const long MaximumUploadBytes = 32L * 1024 * 1024;
    public const long MaximumSourceBytes = 64L * 1024 * 1024;
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(10);

    public static bool IsCanonicalWave(FileAudioMetadata metadata) =>
        metadata.WaveEncoding == 1
        && metadata.Channels == 1
        && metadata.BitsPerSample == 16
        && metadata.SampleRate is 16_000 or 24_000
        // An unpatched data length is sent as-is without normalization; rewrite it.
        && !metadata.DataLengthRecomputed
        && metadata.Duration is { } duration
        && duration > TimeSpan.Zero
        && !double.IsNaN(duration.TotalSeconds)
        && !double.IsInfinity(duration.TotalSeconds);

    public static MetaMuseAudioProblem ValidateCanonical(FileAudioMetadata? metadata)
    {
        if (metadata is null || !IsCanonicalWave(metadata)) return MetaMuseAudioProblem.InvalidFormat;
        if (metadata.LengthBytes > MaximumUploadBytes) return MetaMuseAudioProblem.FileTooLarge;
        if (metadata.Duration > MaximumDuration) return MetaMuseAudioProblem.DurationTooLong;
        return MetaMuseAudioProblem.None;
    }
}

public sealed record FileTranscriptionConstraints(
    long? MaximumBytes,
    TimeSpan? MaximumDuration,
    IReadOnlySet<string> SupportedExtensions,
    bool RequiresMuseWave = false,
    long? MaximumSourceBytes = null,
    bool RequiresPcm16Wave = false,
    IReadOnlySet<string>? UploadExtensions = null)
{
    /// <summary>
    /// True when the import takes this container but the provider behind it does not, so a WAV
    /// copy is sent. Null <see cref="UploadExtensions"/> means it takes whatever is imported.
    /// </summary>
    public bool RequiresConversion(string extension) => UploadExtensions?.Contains(extension) == false;
}

public enum FileTranscriptionPreflightError
{
    InvalidRequest,
    ProviderUnsupported,
    CredentialMissing,
    CredentialUnavailable,
    BackendUnavailable,
    ModelUnsupported,
    ModelNotInstalled,
    FileNotFound,
    FileUnreadable,
    FileEmpty,
    FormatUnsupported,
    DurationUnavailable,
    DurationInvalid,
    FileTooLarge,
    DurationTooLong,
    Cancelled,
}

/// <summary>
/// The numbers behind a rejection, so a host can word it in the user's language. Never a file name or
/// a path: the host already has the path it asked about.
/// </summary>
public sealed record FileTranscriptionFailureFacts(
    long? LengthBytes = null,
    long? MaximumBytes = null,
    TimeSpan? MaximumDuration = null,
    IReadOnlyCollection<string>? SupportedExtensions = null);

public sealed record FileTranscriptionPreflightFailure(
    FileTranscriptionPreflightError Error,
    string Code,
    string Message,
    FileTranscriptionFailureFacts? Facts = null);

public sealed record FileTranscriptionPreflightResult(
    FileAudioMetadata? Metadata,
    FileTranscriptionConstraints? Constraints,
    string? ResolvedModel,
    bool RequiresNormalization,
    FileTranscriptionPreflightFailure? Failure)
{
    /// <summary>The provider gets a small MP3 made from this file. That copy is checked again.</summary>
    public bool RequiresUploadConversion { get; init; }
    public bool IsSuccess => Failure is null && Metadata is not null;
    public static FileTranscriptionPreflightResult Success(
        FileAudioMetadata metadata, FileTranscriptionConstraints constraints, string model) =>
        new(metadata, constraints, model, false, null);
    public static FileTranscriptionPreflightResult Success(
        FileAudioMetadata metadata, FileTranscriptionConstraints constraints, string model,
        bool requiresNormalization) =>
        new(metadata, constraints, model, requiresNormalization, null);
    public static FileTranscriptionPreflightResult Failed(
        FileTranscriptionPreflightError error, string code, string message,
        FileTranscriptionFailureFacts? facts = null) =>
        new(null, null, null, false, new(error, code, message, facts));
}

public interface IFileAudioMetadataSource
{
    ValueTask<FileAudioMetadata?> ReadAsync(string path, CancellationToken cancellationToken = default);
}

public interface ILocalFileTranscriptionReadiness
{
    ValueTask<bool> IsBackendAvailableAsync(
        LocalTranscriptionEngine engine, CancellationToken cancellationToken = default);
    ValueTask<bool> IsModelInstalledAsync(
        ManagedModel model, CancellationToken cancellationToken = default);
}

/// <summary>
/// Validates an imported audio file and its selected transcription target before
/// conversion, normalization, persistence, or network upload. Failures contain
/// stable codes and never include paths, credentials, file names, or media data.
/// </summary>
public sealed class PortableFileTranscriptionPreflight
{
    // Exact Linux import set. Local routes normalize these containers to WAV;
    // cloud routes retain the selected container for provider-native upload,
    // except the types SupportedAudioFiles.IsConvertedForUpload names.
    private static readonly IReadOnlySet<string> PortableImportExtensions =
        new HashSet<string>(SupportedAudioFiles.Extensions.Select(extension => extension[1..]),
            StringComparer.OrdinalIgnoreCase);

    // MAI-Transcribe reads these and answers anything else with "unsupported format". macOS
    // converts and sends again after that answer (CloudAudioFormatRecovery); the import knows before.
    private static readonly IReadOnlySet<string> AzureMaiUploadExtensions =
        new HashSet<string>(["wav", "mp3", "flac"], StringComparer.OrdinalIgnoreCase);

    private readonly IFileAudioMetadataSource _metadata;
    private readonly ILocalFileTranscriptionReadiness _localReadiness;
    private readonly ICloudCredentialSource _credentials;

    public PortableFileTranscriptionPreflight(
        IFileAudioMetadataSource metadata,
        ILocalFileTranscriptionReadiness localReadiness,
        ICloudCredentialSource credentials)
    {
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _localReadiness = localReadiness ?? throw new ArgumentNullException(nameof(localReadiness));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    }

    public async ValueTask<FileTranscriptionPreflightResult> ValidateAsync(
        string path,
        FileTranscriptionTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) return Failure(
                FileTranscriptionPreflightError.InvalidRequest, "file_preflight.request_invalid",
                "An audio file is required.");

            var resolved = await ResolveTargetAsync(target, cancellationToken).ConfigureAwait(false);
            if (resolved.Failure is not null) return resolved.Failure;

            var extension = Path.GetExtension(path).TrimStart('.');
            // Converted first, so the provider's format and size rules are for the copy, not for this file.
            var converts = target.Route == FileTranscriptionRoute.Cloud && SupportedAudioFiles.IsConvertedForUpload(path);
            if (!converts && !resolved.Constraints!.SupportedExtensions.Contains(extension)) return Failure(
                FileTranscriptionPreflightError.FormatUnsupported, "file_preflight.format_unsupported",
                "The selected transcription provider does not accept this audio format.",
                new(SupportedExtensions: resolved.Constraints.SupportedExtensions.ToArray()));

            FileAudioMetadata? metadata;
            try { metadata = await _metadata.ReadAsync(path, cancellationToken).ConfigureAwait(false); }
            catch (FileNotFoundException) { return Failure(
                FileTranscriptionPreflightError.FileNotFound, "file_preflight.file_not_found",
                "The selected audio file no longer exists."); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { return Failure(FileTranscriptionPreflightError.FileUnreadable, "file_preflight.file_unreadable",
                "The selected audio file could not be read."); }

            if (metadata is null) return Failure(
                FileTranscriptionPreflightError.FileNotFound, "file_preflight.file_not_found",
                "The selected audio file no longer exists.");
            if (metadata.LengthBytes <= 0) return Failure(
                FileTranscriptionPreflightError.FileEmpty, "file_preflight.file_empty",
                "The selected audio file is empty.");
            // A WebM is uploaded as it is while it fits. A video over the limit can still have small sound.
            converts |= target.Route == FileTranscriptionRoute.Cloud && SupportedAudioFiles.IsVideo(path)
                && resolved.Constraints!.MaximumBytes is long limit && metadata.LengthBytes > limit;
            if (converts)
            {
                var needsWave = resolved.Constraints!.RequiresMuseWave || resolved.Constraints.RequiresPcm16Wave;
                return FileTranscriptionPreflightResult.Success(
                    metadata, resolved.Constraints, resolved.Model!, requiresNormalization: needsWave)
                    with { RequiresUploadConversion = !needsWave };
            }
            if (resolved.Constraints!.RequiresPcm16Wave
                && (metadata.WaveEncoding != 1 || metadata.BitsPerSample != 16
                    || metadata.Channels is not > 0 || metadata.SampleRate is not > 0))
                return Failure(FileTranscriptionPreflightError.FormatUnsupported,
                    "file_preflight.format_unsupported",
                    "AssemblyAI Dictation requires PCM16 WAV audio. Convert the file to WAV or select another model.");
            var requiresNormalization = resolved.Constraints.RequiresConversion(extension)
                || resolved.Constraints.RequiresMuseWave && !metadata.IsMuseCompatibleWave;
            if (requiresNormalization
                && resolved.Constraints.MaximumSourceBytes is long sourceBytes
                && metadata.LengthBytes > sourceBytes) return Failure(
                    FileTranscriptionPreflightError.FileTooLarge, "file_preflight.file_too_large",
                    "The audio file exceeds the selected provider's source limit.",
                    new(metadata.LengthBytes, sourceBytes));
            if (!requiresNormalization && resolved.Constraints.MaximumBytes is long bytes && metadata.LengthBytes > bytes) return Failure(
                FileTranscriptionPreflightError.FileTooLarge, "file_preflight.file_too_large",
                "The audio file exceeds the selected provider's upload limit.",
                new(metadata.LengthBytes, bytes));
            if (metadata.Duration is { } duration &&
                (duration <= TimeSpan.Zero || double.IsNaN(duration.TotalSeconds) || double.IsInfinity(duration.TotalSeconds)))
                return Failure(FileTranscriptionPreflightError.DurationInvalid, "file_preflight.duration_invalid",
                    "The audio duration is invalid.");
            // Conversion changes encoding and byte size, never duration. Reject a
            // known overlength Muse source before paying the conversion cost.
            if (resolved.Constraints.MaximumDuration is { } maximumDuration)
            {
                if (metadata.Duration is null && !requiresNormalization) return Failure(
                    FileTranscriptionPreflightError.DurationUnavailable, "file_preflight.duration_unavailable",
                    "The audio duration could not be established for this provider.");
                if (metadata.Duration is { } knownDuration && knownDuration > maximumDuration) return Failure(
                    FileTranscriptionPreflightError.DurationTooLong, "file_preflight.duration_too_long",
                    "The audio exceeds the selected provider's duration limit.",
                    new(MaximumDuration: maximumDuration));
            }
            return FileTranscriptionPreflightResult.Success(
                metadata, resolved.Constraints, resolved.Model!, requiresNormalization);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure(FileTranscriptionPreflightError.Cancelled, "file_preflight.cancelled",
                "File transcription preflight was cancelled.");
        }
    }

    private async ValueTask<TargetResolution> ResolveTargetAsync(
        FileTranscriptionTarget target, CancellationToken cancellationToken)
    {
        if (target.Route == FileTranscriptionRoute.Local)
        {
            if (target.LocalEngine is not { } engine) return TargetFailure(
                FileTranscriptionPreflightError.InvalidRequest, "file_preflight.local_engine_missing",
                "A local transcription engine is required.");
            var catalog = engine == LocalTranscriptionEngine.Parakeet
                ? PortableModelCatalog.Parakeet : PortableModelCatalog.Whisper;
            var model = catalog.FirstOrDefault(value =>
                string.Equals(value.Id, target.Model?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (model is null) return TargetFailure(
                FileTranscriptionPreflightError.ModelUnsupported, "file_preflight.model_unsupported",
                "The selected transcription model is not supported.");
            if (!await _localReadiness.IsModelInstalledAsync(model, cancellationToken).ConfigureAwait(false))
                return TargetFailure(FileTranscriptionPreflightError.ModelNotInstalled,
                    "file_preflight.model_not_installed", "The selected local transcription model is not installed.");
            if (!await _localReadiness.IsBackendAvailableAsync(engine, cancellationToken).ConfigureAwait(false))
                return TargetFailure(FileTranscriptionPreflightError.BackendUnavailable,
                    "file_preflight.backend_unavailable", "The selected local transcription engine is unavailable.");
            return new(model.Id, LocalConstraints(), null);
        }

        if (target.Route != FileTranscriptionRoute.Cloud || target.CloudProvider is not { } provider
            || !CloudCatalog.TryGetValue(provider, out var descriptor))
            return TargetFailure(FileTranscriptionPreflightError.ProviderUnsupported,
                "file_preflight.provider_unsupported", "The selected cloud transcription provider is not supported.");

        var requestedModel = target.Model?.Trim() ?? string.Empty;
        string modelId;
        if (provider == CloudTranscriptionProvider.HyperWhisperCloud)
        {
            var tier = SharedCoreBridge.CanonicalCloudSttTier(target.CloudCatalogTier);
            // File transcription is the pre-recorded route: a live-only model id
            // is a member of the tier but 400s on a POST, so it resolves to the
            // tier default. See `SharedCoreBridge.LiveOnlyCloudSttModelIds`.
            modelId = requestedModel.Length != 0
                && SharedCoreBridge.CloudSttContainsDictationModel(tier, requestedModel)
                ? requestedModel
                : SharedCoreBridge.CloudSttDefaultModel(tier) ?? string.Empty;
            if (modelId.Length == 0)
                return TargetFailure(FileTranscriptionPreflightError.ModelUnsupported,
                    "file_preflight.model_unsupported", "The selected transcription model is not supported by this provider.");
            if (string.Equals(tier, "metaMuse", StringComparison.OrdinalIgnoreCase)
                && SharedCoreBridge.CloudSttFileLimits(tier) is { } tierLimits)
            {
                descriptor = descriptor with
                {
                    Constraints = new FileTranscriptionConstraints(
                        tierLimits.MaximumBytes,
                        tierLimits.MaximumDuration,
                        PortableImportExtensions,
                        RequiresMuseWave: true,
                        MaximumSourceBytes: MetaMuseAudioContract.MaximumSourceBytes)
                };
            }
        }
        else
        {
            // A retired id resolves through the shared hw-catalog alias table first, the one
            // Windows (ModeService, ModeEditorWindow) and macOS apply to a stored mode, so a
            // Linux mode saved with Gemini `gemini-3-flash-preview` checks as gemini-3.8-flash
            // instead of failing as model_unsupported.
            modelId = requestedModel.Length == 0
                ? descriptor.DefaultModel
                : SharedCoreBridge.ResolveCloudSttModelAlias(
                    requestedModel, CloudTranscriptionProviderIdentifiers.Of(provider));
            if (!descriptor.Models.Contains(modelId)) return TargetFailure(
                FileTranscriptionPreflightError.ModelUnsupported, "file_preflight.model_unsupported",
                "The selected transcription model is not supported by this provider.");
        }
        // Dictation is a short PCM16 WAV route on both BYOK and Cloud. Keep
        // Universal's broader container and size policy unchanged. Language and
        // full RIFF integrity are also validated by the transport before upload.
        if (modelId == "dictation" && (provider == CloudTranscriptionProvider.AssemblyAi
            || (provider == CloudTranscriptionProvider.HyperWhisperCloud
                && SharedCoreBridge.CanonicalCloudSttTier(target.CloudCatalogTier) == "assemblyAI")))
        {
            descriptor = descriptor with
            {
                Constraints = new FileTranscriptionConstraints(
                    descriptor.Constraints.MaximumBytes, TimeSpan.FromSeconds(120),
                    new HashSet<string>(["wav"], StringComparer.OrdinalIgnoreCase),
                    RequiresPcm16Wave: true)
            };
        }
        if (provider == CloudTranscriptionProvider.AzureMai
            || (provider == CloudTranscriptionProvider.HyperWhisperCloud
                && SharedCoreBridge.CanonicalCloudSttTier(target.CloudCatalogTier) == "azureMaiTranscribe"))
        {
            descriptor = descriptor with
            {
                Constraints = descriptor.Constraints with { UploadExtensions = AzureMaiUploadExtensions }
            };
        }
        CloudCredential? credential;
        try { credential = await _credentials.GetCredentialAsync(provider, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return TargetFailure(FileTranscriptionPreflightError.CredentialUnavailable,
            "file_preflight.credential_unavailable", "The provider credential could not be read securely."); }
        var present = provider == CloudTranscriptionProvider.HyperWhisperCloud
            ? !string.IsNullOrWhiteSpace(credential?.LicenseKey) || !string.IsNullOrWhiteSpace(credential?.DeviceId)
            : descriptor.UsesAccountCredential
                ? !string.IsNullOrWhiteSpace(credential?.LicenseKey)
                : !string.IsNullOrWhiteSpace(credential?.ApiKey);
        if (!present) return TargetFailure(FileTranscriptionPreflightError.CredentialMissing,
            "file_preflight.credential_missing", "A credential is required for the selected cloud provider.");
        return new(modelId, descriptor.Constraints, null);
    }

    private static FileTranscriptionConstraints LocalConstraints() =>
        new(null, null, PortableImportExtensions);

    private static FileTranscriptionPreflightResult Failure(
        FileTranscriptionPreflightError error, string code, string message,
        FileTranscriptionFailureFacts? facts = null) =>
        FileTranscriptionPreflightResult.Failed(error, code, message, facts);

    private static TargetResolution TargetFailure(
        FileTranscriptionPreflightError error, string code, string message) =>
        new(null, null, Failure(error, code, message));

    private sealed record TargetResolution(
        string? Model,
        FileTranscriptionConstraints? Constraints,
        FileTranscriptionPreflightResult? Failure);

    private sealed record CloudTargetDescriptor(
        string DefaultModel,
        IReadOnlySet<string> Models,
        FileTranscriptionConstraints Constraints,
        bool UsesAccountCredential = false);

    private static CloudTargetDescriptor Cloud(
        long maximumBytes, string defaultModel, string[] models,
        TimeSpan? maximumDuration = null, bool account = false) =>
        new(defaultModel, new HashSet<string>(models, StringComparer.Ordinal),
            new(maximumBytes, maximumDuration, PortableImportExtensions), account);

    // Byte caps mirror Windows CloudTranscriptionProvider.GetMaxFileSizeBytes.
    // Windows does not impose a hard file-import duration cap for these routes.
    // Duration is still validated when a metadata source supplies it; a future
    // authoritative provider bound can be added without changing this API.
    //
    // The DefaultModel column here is deliberately NOT read from
    // cloud-stt-catalog.json, even though issue #580 single-sourced every other
    // default-model table on it. This one is paired with a Models allow-list
    // that is intentionally WIDER than the catalog — it accepts legacy and
    // dated spellings a stored Mode may still carry
    // (`gpt-4o-mini-transcribe-2025-12-15`, `universal-2-medical`) so that
    // importing a file with an old Mode does not fail preflight. Deriving the
    // default from the catalog while the allow-list stays hand-written would
    // create a new failure mode: a catalog flip to a model absent from the
    // list above would make preflight reject its own default. Converging the
    // two lists is tracked separately; until then this column must be edited
    // whenever cloud-stt-catalog.json's default moves, and the catalog is the
    // value to copy.

    private static readonly IReadOnlyDictionary<CloudTranscriptionProvider, CloudTargetDescriptor> CloudCatalog =
        new Dictionary<CloudTranscriptionProvider, CloudTargetDescriptor>
        {
            [CloudTranscriptionProvider.OpenAi] = Cloud(25L * 1024 * 1024, "gpt-transcribe",
                ["gpt-4o-mini-transcribe-2025-12-15", "gpt-4o-transcribe", "gpt-4o-mini-transcribe", "whisper-1", "gpt-transcribe"]),
            [CloudTranscriptionProvider.Groq] = Cloud(25L * 1024 * 1024, "whisper-large-v3-turbo",
                ["whisper-large-v3-turbo", "whisper-large-v3"]),
            [CloudTranscriptionProvider.Deepgram] = Cloud(2L * 1024 * 1024 * 1024, "nova-3-general",
                ["nova-3-general", "nova-3-medical", "nova-2-general", "nova-2-medical"]),
            [CloudTranscriptionProvider.AssemblyAi] = Cloud(5L * 1024 * 1024 * 1024, "universal-3-5-pro",
                ["universal-2", "universal-3-5-pro", "universal-2-medical", "universal-3-5-pro-medical", "dictation",
                 // STT-3.7 BYOK rows (#3106).
                 "assemblyai-stt-3-7", "assemblyai-stt-3-7-medical"]),
            [CloudTranscriptionProvider.ElevenLabs] = Cloud(3L * 1024 * 1024 * 1024, "scribe_v2", ["scribe_v2", "scribe_v2_medical", "scribe_v3"]),
            [CloudTranscriptionProvider.Mistral] = Cloud(100L * 1024 * 1024, "voxtral-mini-latest", ["voxtral-mini-latest", "voxtral-small-transcribe-3"]),
            // Soniox removes stt-async-v5 on 2026-12-15 (#3030); a stored v4/v5 id
            // resolves to v6 through the alias step above before this list is read.
            [CloudTranscriptionProvider.Soniox] = Cloud(1L * 1024 * 1024 * 1024, "stt-async-v6", ["stt-async-v6"]),
            // gemini-2.5-pro / gemini-2.5-flash removed (#3009): a stored id resolves to gemini-3.8-flash
            // through the alias step above.
            [CloudTranscriptionProvider.Gemini] = Cloud(2L * 1024 * 1024 * 1024, "gemini-3.8-flash",
                ["gemini-3.8-flash", "gemini-2.5-flash-lite", "gemini-3.1-flash-lite", "gemini-3.6-flash", "gemini-3.1-pro-preview"]),
            [CloudTranscriptionProvider.Grok] = Cloud(500L * 1024 * 1024, "", [""]),
            [CloudTranscriptionProvider.AzureMai] = Cloud(300L * 1024 * 1024, "mai-transcribe-2",
                ["mai-transcribe-2", "mai-transcribe-1.5"], account: true),
            [CloudTranscriptionProvider.GoogleChirp] = Cloud(9_500_000L, "chirp_3", ["chirp_3"], account: true),
            // BYOK Gemini 3.5 Transcribe. 14 MB is the inline-audio ceiling the
            // API enforces; `gemini-3.5-transcribe-live` is deliberately absent
            // because it is WebSocket-only and cannot serve a file.
            [CloudTranscriptionProvider.GeminiTranscribe] = Cloud(14L * 1024 * 1024, "gemini-3.5-transcribe",
                ["gemini-3.5-transcribe"]),
            // The server's body cap (hyperwhisper-cloud MAX_AUDIO_SIZE_BYTES).
            [CloudTranscriptionProvider.HyperWhisperCloud] = Cloud(128L * 1024 * 1024, "default", ["default"], account: true),
            [CloudTranscriptionProvider.Meta] = new(
                "muse-voice-transcribe-1.0",
                new HashSet<string>(["muse-voice-transcribe-1.0"], StringComparer.Ordinal),
                new FileTranscriptionConstraints(
                    MetaMuseAudioContract.MaximumUploadBytes,
                    MetaMuseAudioContract.MaximumDuration,
                    PortableImportExtensions,
                    RequiresMuseWave: true,
                    MaximumSourceBytes: MetaMuseAudioContract.MaximumSourceBytes)),
        };
}

/// <summary>
/// Reads file length from the stream and WAV duration from RIFF chunk metadata.
/// Payload chunks are skipped with seeking; audio bytes are never buffered.
/// Other containers report an unknown duration for a platform probe to supply.
/// </summary>
public sealed class StreamingFileAudioMetadataSource : IFileAudioMetadataSource
{
    private const int MaximumChunks = 256;

    public async ValueTask<FileAudioMetadata?> ReadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (!string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase) || length < 12)
            return new(length, null);

        var header = new byte[12];
        if (!await TryReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false)
            || !header.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !header.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            return new(length, null);

        uint? bytesPerSecond = null;
        long? dataBytes = null;
        var dataLengthRecomputed = false;
        ushort? waveEncoding = null;
        ushort? channels = null;
        uint? sampleRate = null;
        ushort? bitsPerSample = null;
        var chunkHeader = new byte[8];
        for (var count = 0; count < MaximumChunks && stream.Position + 8 <= length; count++)
        {
            if (!await TryReadExactlyAsync(stream, chunkHeader, cancellationToken).ConfigureAwait(false)) break;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4));
            var remaining = length - stream.Position;
            if (chunkHeader.AsSpan(0, 4).SequenceEqual("data"u8))
            {
                // A zero or past-EOF length (a crash-interrupted recorder, a piped
                // ffmpeg/sox WAV) means "to the end of the file", as PcmWaveHeader
                // and WaveFileDuration read it.
                if (size == 0 || size > remaining)
                {
                    dataBytes = remaining;
                    dataLengthRecomputed = true;
                    break;
                }
                dataBytes = size;
                stream.Seek(size, SeekOrigin.Current);
            }
            else if (size > remaining) break;
            else if (chunkHeader.AsSpan(0, 4).SequenceEqual("fmt "u8) && size >= 16)
            {
                var format = new byte[16];
                if (!await TryReadExactlyAsync(stream, format, cancellationToken).ConfigureAwait(false)) break;
                bytesPerSecond = BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(8));
                waveEncoding = BinaryPrimitives.ReadUInt16LittleEndian(format);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(14));
                stream.Seek(size - 16, SeekOrigin.Current);
            }
            else stream.Seek(size, SeekOrigin.Current);
            if ((size & 1) != 0 && stream.Position < length) stream.Seek(1, SeekOrigin.Current);
            if (bytesPerSecond is > 0 && dataBytes is not null) break;
        }
        TimeSpan? duration = bytesPerSecond is > 0 && dataBytes is { } data
            ? TimeSpan.FromSeconds((double)data / bytesPerSecond.Value) : null;
        return new(length, duration, waveEncoding, channels, sampleRate, bitsPerSample, dataLengthRecomputed);
    }

    private static async ValueTask<bool> TryReadExactlyAsync(
        Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var current = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (current == 0) return false;
            read += current;
        }
        return true;
    }
}
