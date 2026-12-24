using System.IO;

namespace HyperWhisper.Services.OpenedFiles;

/// <summary>
/// Turns the command line into full paths. Explorer's Open With passes one file;
/// a user or a script may pass several, relative to their own folder.
/// </summary>
public static class OpenedFileArguments
{
    /// <summary>
    /// The full path of each argument, in order. Every argument is taken as a path:
    /// the app has no command-line switches, and <see cref="OpenedFileQueue"/> drops
    /// what is not an audio file.
    /// </summary>
    /// <param name="workingDirectory">
    /// The launching process's folder. Relative paths must be resolved here, before a
    /// hand-off: the running instance has a different one.
    /// </param>
    public static IReadOnlyList<string> Resolve(IEnumerable<string> args, string workingDirectory)
    {
        var paths = new List<string>();
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
                continue;

            try
            {
                paths.Add(Path.GetFullPath(arg, workingDirectory));
            }
            catch (Exception ex)
            {
                // The type only: the message can hold the path.
                LoggingService.Warn($"OpenedFiles: ignored an argument that is not a path ({ex.GetType().Name})");
            }
        }

        return paths;
    }
}
