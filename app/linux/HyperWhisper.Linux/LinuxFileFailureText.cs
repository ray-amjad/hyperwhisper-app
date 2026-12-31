using System.Globalization;
using HyperWhisper.Data.Entities;
using HyperWhisper.FileTranscription;
using HyperWhisper.Linux.Localization;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>Why a file the user picked cannot be read (macOS SourceFileAccess).</summary>
internal enum SourceFileAccess { Readable, Missing, FileDenied, FolderDenied, Unreadable }

/// <summary>
/// Words a file the app could not import the way the macOS alerts do (FileTranscriptionFlow.handleError,
/// transcribe.file.error.*): a title, then the cause. The shared code only knows an English sentence per
/// code; the file name, the sizes and the provider are added here, for the screen only.
///
/// A code that is not about the file (no API key, no FFmpeg, a cancel) returns null and keeps its own
/// message: none of these texts would be true for it.
/// </summary>
internal static class LinuxFileFailureText
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    /// <summary>The toast shows about six lines, so a very long name must not push the cause out of it.</summary>
    private const int MaximumNameLength = 40;

    public static FileInputFailureText? Describe(FileInputFailure failure, AvaloniaLocalizationBridge text)
    {
        FileInputFailureText Error(string key, params object?[] arguments) =>
            new(text.GetRequired("linux.file.error.title"), text.Format(key, arguments));
        // The user's own file passed; the app's converted copy did not. Every text below names the user's
        // file or its size, so only the title is used and the message stays the one about the copy.
        if (failure.Converted)
            return failure.Code.StartsWith("file_preflight.file_", StringComparison.Ordinal)
                || failure.Code is "file_preflight.format_unsupported" or "file_preflight.duration_invalid"
                    ? new(text.GetRequired("linux.file.error.title"), null) : null;
        var name = FileName(failure.Path);

        switch (failure.Code)
        {
            case "file_preflight.file_empty":
                return Error("linux.file.error.empty", name);

            case "file_preflight.duration_invalid":
            case "audio_normalization.ffmpeg_failed":
                return Error("linux.file.error.notAudio", name);

            case "audio_normalization.no_audio_track":
                return Error("errors.videoNoAudio");

            case "file_preflight.format_unsupported":
                return Format(failure, text);

            case "file_preflight.file_too_large":
            case "audio_import.invalid_size":
            case "audio_normalization.invalid_size":
                return Size(failure, text);

            case "file_preflight.duration_too_long" when failure.Facts?.MaximumDuration is { } limit:
                return Error("linux.file.error.duration", ProviderName(failure.Mode, text),
                    ((int)limit.TotalMinutes).ToString(CultureInfo.InvariantCulture));

            case "file_preflight.file_not_found":
            case "file_preflight.file_unreadable":
            case "audio_import.file_not_found":
            case "audio_import.failed":
            case "audio_normalization.io_failed":
                return Probe(failure.Path) switch
                {
                    SourceFileAccess.FileDenied => Error("linux.file.error.permission", name),
                    SourceFileAccess.FolderDenied => Error("linux.file.error.folderPermission", name),
                    SourceFileAccess.Missing => Error("errors.fileNotFound"),
                    // The source reads fine, so writing the app's copy is what failed.
                    SourceFileAccess.Readable when !failure.Code.StartsWith("file_preflight.", StringComparison.Ordinal)
                        => Error("linux.file.error.copy"),
                    _ => Error("linux.file.error.read"),
                };

            case "audio_import.permissions":
                return Error("linux.file.error.copy");

            case "file_preflight.model_not_installed":
                return Error("errors.modelNotDownloaded", LocalModelName(failure.Mode));

            default:
                return null;
        }
    }

    /// <summary>
    /// Tells a file that cannot be opened from a folder on its path that cannot be entered. A file's own
    /// mode never makes reading its attributes fail, so a refusal there is always a folder's.
    /// </summary>
    internal static SourceFileAccess Probe(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) return SourceFileAccess.Unreadable;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return SourceFileAccess.Missing;
        }
        catch (UnauthorizedAccessException) { return SourceFileAccess.FolderDenied; }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
            return SourceFileAccess.Unreadable;
        }

        try
        {
            using var handle = File.OpenHandle(path);
            return SourceFileAccess.Readable;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return SourceFileAccess.Missing;
        }
        catch (UnauthorizedAccessException) { return SourceFileAccess.FileDenied; }
        catch (IOException) { return SourceFileAccess.Unreadable; }
    }

    private static FileInputFailureText Format(FileInputFailure failure, AvaloniaLocalizationBridge text)
    {
        var title = text.GetRequired("linux.file.error.format.title");
        var extension = Path.GetExtension(failure.Path).TrimStart('.');
        // No list: the container is accepted and what is inside it is not (AssemblyAI Dictation takes
        // PCM16 WAV only). ".WAV files are not supported … Supported formats: .wav" would be nonsense,
        // and so would a sentence about a file with no extension. The default message is right for both.
        if (extension.Length == 0 || failure.Facts?.SupportedExtensions is not { Count: > 0 } supported)
            return new(title, null);
        var formats = string.Join(", ", supported.Order(StringComparer.Ordinal).Select(value => $".{value}"));
        return new(title, text.Format("linux.file.error.format.message",
            FileName(extension).ToUpperInvariant(), ProviderName(failure.Mode, text), formats));
    }

    private static FileInputFailureText Size(FileInputFailure failure, AvaloniaLocalizationBridge text)
    {
        var title = text.GetRequired("linux.file.error.size.title");
        if (failure.Facts?.MaximumBytes is not { } limit) return new(title, null);
        var length = failure.Facts.LengthBytes ?? LengthOf(failure.Path);
        // The import codes also cover a file emptied after the check. Neither sentence fits then.
        if (length is null || length <= limit) return new(text.GetRequired("linux.file.error.title"), null);
        return new(title, text.Format("linux.file.error.size.message",
            SizeText(length.Value, roundUp: true), SizeText(limit, roundUp: false), ProviderName(failure.Mode, text)));
    }

    /// <summary>
    /// Binary units, as the macOS alert uses, so OpenAI's cap reads "25 MB". The file is rounded up and
    /// the limit down to one decimal: a file one byte over reads "25.1 MB", never "25 MB exceeds 25 MB".
    /// </summary>
    internal static string SizeText(long bytes, bool roundUp)
    {
        var (unit, suffix) = bytes >= GiB ? (GiB, "GB") : (MiB, "MB");
        var tenths = (decimal)bytes * 10 / unit;
        tenths = roundUp ? Math.Ceiling(tenths) : Math.Floor(tenths);
        return $"{(tenths / 10).ToString("0.#", CultureInfo.CurrentCulture)} {suffix}";
    }

    private static long? LengthOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The name the Mode editor draws for the provider, or the local engine's.</summary>
    private static string ProviderName(Mode? mode, AvaloniaLocalizationBridge text)
    {
        if (!string.Equals(mode?.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase))
            return IsParakeet(mode) ? "Parakeet" : "Whisper";
        var id = ModeProviderLineConverter.IsHyperWhisperCloud(mode!.CloudProvider)
            ? "hyperwhisper" : mode.CloudProvider!.Trim().ToLowerInvariant();
        return new OptionLabelConverter(text).Convert(
            id is "xai" ? "grok" : id, typeof(string), "provider.", CultureInfo.CurrentCulture) as string ?? id;
    }

    private static string LocalModelName(Mode? mode)
    {
        var id = (IsParakeet(mode) ? mode?.LocalParakeetModel : mode?.ModelType) ?? mode?.Model ?? string.Empty;
        var catalog = IsParakeet(mode) ? PortableModelCatalog.Parakeet : PortableModelCatalog.Whisper;
        return catalog.FirstOrDefault(model => string.Equals(model.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? id;
    }

    private static bool IsParakeet(Mode? mode) =>
        string.Equals(mode?.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase);

    /// <summary>One line, and short enough to leave room for the cause. The end keeps the extension.</summary>
    private static string FileName(string path)
    {
        var name = new string(Path.GetFileName(path)
            .Select(character => char.IsControl(character) ? ' ' : character).ToArray());
        if (name.Length <= MaximumNameLength) return name;
        var elements = StringInfo.ParseCombiningCharacters(name);
        if (elements.Length <= MaximumNameLength) return name;
        const int kept = MaximumNameLength / 2;
        return name[..elements[kept]] + "…" + name[elements[^kept]..];
    }
}
