using HyperWhisper.AudioNormalization;

namespace HyperWhisper.Linux;

/// <summary>The audio files on the command line: from a file manager's Open With, or typed.</summary>
internal static class LinuxOpenedFileArguments
{
    /// <summary>
    /// The full path of each supported audio file, in order. Options are not files; what follows a
    /// <c>--</c> is. Anything else is dropped with a <paramref name="log"/> line.
    /// </summary>
    /// <param name="workingDirectory">This process's folder: the running instance has another one.</param>
    internal static IReadOnlyList<string> Resolve(
        IEnumerable<string> args, string workingDirectory, Action<string> log)
    {
        var files = new List<string>();
        var optionsEnded = false;
        foreach (var arg in args)
        {
            if (arg.Length == 0) continue;
            if (!optionsEnded && arg[0] == '-')
            {
                optionsEnded = arg == "--";
                continue;
            }
            if (ToPath(arg, workingDirectory) is not { } path)
                log("HyperWhisper ignored an address that is not a local file.");
            else if (!SupportedAudioFiles.IsSupported(path))
                log($"HyperWhisper ignored {DisplayName(path)}: not a supported audio file.");
            else
                files.Add(path);
        }
        return files;
    }

    /// <summary>The file name alone, safe to print: a name may hold line breaks or terminal codes.</summary>
    internal static string DisplayName(string path) =>
        string.Concat(Path.GetFileName(path).Select(letter => char.IsControl(letter) ? '?' : letter));

    private static string? ToPath(string arg, string workingDirectory)
    {
        if (arg.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(arg, UriKind.Absolute, out var uri) || !uri.IsFile || !uri.IsLoopback) return null;
            arg = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        else if (arg.Contains("://", StringComparison.Ordinal)) return null;
        return arg.Contains('\0') ? null : Path.GetFullPath(arg, workingDirectory);
    }
}
