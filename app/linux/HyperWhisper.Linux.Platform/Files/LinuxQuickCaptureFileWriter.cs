using System.Globalization;
using System.Text;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Files;

/// <summary>
/// QUICK CAPTURE → TEXT FILE, the Linux destination for the Quick Capture shortcut. macOS sends the
/// same capture to Apple Notes (NotesDestination.swift); Ray chose a new text file on Linux and
/// Windows (2026-12-06). The folder default and the file name are shared with Windows
/// (QuickCaptureFileWriter.cs) so a capture looks the same on both:
///   folder  $(xdg-user-dir DOCUMENTS)/HyperWhisper/Quick Capture
///   file    HyperWhisper YYYY-MM-DD HH-mm-ss.txt, UTF-8 without a BOM, the transcript only
/// No Avalonia here, so the Platform test harness exercises it directly.
/// </summary>
public static class LinuxQuickCaptureFileWriter
{
    /// <summary>The highest " (n)" suffix tried before giving up on a free name.</summary>
    private const int MaxNameAttempts = 100;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// The user's Documents folder as <c>xdg-user-dir DOCUMENTS</c> reports it: XDG_DOCUMENTS_DIR from
    /// <c>$XDG_CONFIG_HOME/user-dirs.dirs</c> (default <c>~/.config</c>), else <c>~/Documents</c>.
    /// The file is parsed rather than the helper spawned, so the Settings page never waits on a process.
    /// </summary>
    public static string DocumentsDirectory(string? home = null, string? configHome = null)
    {
        home ??= Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        configHome ??= Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome) || !Path.IsPathFullyQualified(configHome))
            configHome = Path.Combine(home, ".config");
        string? contents = null;
        try
        {
            var file = Path.Combine(configHome, "user-dirs.dirs");
            if (File.Exists(file)) contents = File.ReadAllText(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return ParseUserDirsDocuments(contents, home) ?? Path.Combine(home, "Documents");
    }

    /// <summary>
    /// XDG_DOCUMENTS_DIR from a user-dirs.dirs body, or null when it is absent or unusable. The format
    /// (xdg-user-dirs-update) is shell syntax restricted to <c>XDG_xxx_DIR="$HOME/yyy"</c> or an
    /// absolute <c>"/yyy"</c>; <c>"$HOME/"</c> means the directory is disabled and xdg-user-dir then
    /// answers $HOME, so this does too. The last assignment wins, as when the shell sources the file.
    /// </summary>
    public static string? ParseUserDirsDocuments(string? contents, string home)
    {
        if (string.IsNullOrEmpty(contents)) return null;
        string? found = null;
        foreach (var rawLine in contents.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('#')) continue;
            var equals = line.IndexOf('=');
            if (equals < 0 || line[..equals].Trim() != "XDG_DOCUMENTS_DIR") continue;
            var value = line[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            value = value.Replace("\\\"", "\"", StringComparison.Ordinal);
            if (value == "$HOME" || value.StartsWith("$HOME/", StringComparison.Ordinal))
            {
                var rest = value.Length > 6 ? value[6..].TrimEnd('/') : string.Empty;
                found = rest.Length == 0 ? home : Path.Combine(home, rest);
            }
            else if (value.Length > 0 && Path.IsPathFullyQualified(value))
                found = value.Length > 1 ? value.TrimEnd('/') : value;
        }
        return found;
    }

    /// <summary>Documents/HyperWhisper/Quick Capture.</summary>
    public static string DefaultFolder(string? home = null, string? configHome = null)
        => Path.Combine(DocumentsDirectory(home, configHome), "HyperWhisper", "Quick Capture");

    /// <summary>The folder a capture goes to: the user's choice, or the default when none is stored. Never touches the disk.</summary>
    public static string ResolveFolder(string? stored)
        => string.IsNullOrWhiteSpace(stored) ? DefaultFolder() : stored.Trim();

    /// <summary>"HyperWhisper 2026-12-07 10-04-05.txt", in local time, culture-invariant.</summary>
    public static string FileNameFor(DateTime localTime)
        => "HyperWhisper " + localTime.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture) + ".txt";

    /// <summary>
    /// Writes <paramref name="text"/> to a NEW file in <paramref name="folder"/> (created if missing)
    /// and returns its full path. Two captures in the same second never overwrite each other: the
    /// second one gets " (2)", and so on. The file is opened with CreateNew, so even a write that lands
    /// between a check and the open cannot replace an existing capture. Error messages carry no path
    /// or transcript, only the exception type.
    /// </summary>
    public static PlatformResult<string> Write(string? folder, string? text, DateTime localTime)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            return PlatformResult<string>.Failure("quick_capture.folder_invalid", "No absolute Quick Capture folder is set.");
        if (string.IsNullOrWhiteSpace(text))
            return PlatformResult<string>.Failure("quick_capture.empty", "The transcript is empty.");

        try
        {
            // A folder this creates is private to the user, as the recordings folder is; an existing
            // folder (Documents itself, or one the user picked) keeps its own permissions.
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception exception)
        {
            return PlatformResult<string>.Failure(
                "quick_capture.folder_failed", $"Could not create the Quick Capture folder ({exception.GetType().Name}).");
        }

        var baseName = FileNameFor(localTime);
        var stem = Path.GetFileNameWithoutExtension(baseName);
        var bytes = Utf8NoBom.GetBytes(text);
        for (var attempt = 1; attempt <= MaxNameAttempts; attempt++)
        {
            var name = attempt == 1 ? baseName : $"{stem} ({attempt.ToString(CultureInfo.InvariantCulture)}).txt";
            var path = Path.Combine(folder, name);
            try
            {
                using (var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                }))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                return PlatformResult<string>.Success(path);
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                // Taken: try the next suffix.
            }
            catch (Exception exception)
            {
                return PlatformResult<string>.Failure(
                    "quick_capture.write_failed", $"Could not write the Quick Capture file ({exception.GetType().Name}).");
            }
        }
        return PlatformResult<string>.Failure("quick_capture.no_free_name", "No free Quick Capture file name.");
    }
}
