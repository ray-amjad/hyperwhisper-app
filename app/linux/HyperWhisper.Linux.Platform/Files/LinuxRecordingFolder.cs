namespace HyperWhisper.Linux.Platform.Files;

/// <summary>
/// The folder new recordings go to. It never moves or deletes a file: recordings of another folder stay
/// where they are, and their History rows name them there.
/// </summary>
public sealed class LinuxRecordingFolder(LinuxAppPaths paths)
{
    /// <summary>A folder the user chose, or a restored backup named. Takes effect with the next recording.</summary>
    public void Use(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
        var full = Path.GetFullPath(path);
        if (full != Path.GetPathRoot(full)) paths.RecordingsDirectory = full;
    }

    /// <summary>
    /// Before a recording: when the folder cannot be written, as with a drive that is not connected, the
    /// app's own folder takes its place. Returns that folder, or null when nothing changed.
    /// </summary>
    public string? FallBackWhenUnavailable()
    {
        if (paths.RecordingsDirectory == paths.DefaultRecordingsDirectory || !IsUnavailable(paths.RecordingsDirectory)
            || IsUnavailable(paths.DefaultRecordingsDirectory)) return null;
        return paths.RecordingsDirectory = paths.DefaultRecordingsDirectory;
    }

    private static bool IsUnavailable(string path) =>
        LinuxRecordingDirectoryValidator.ValidateAndPrepare(path).Error?.Code == LinuxRecordingDirectoryValidator.UnwritableCode;
}
