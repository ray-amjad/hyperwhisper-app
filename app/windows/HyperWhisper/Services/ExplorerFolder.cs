using System.Diagnostics;
using System.IO;

namespace HyperWhisper.Services;

/// <summary>Opens a file's folder in Explorer with the file selected.</summary>
internal static class ExplorerFolder
{
    /// <summary>
    /// Explorer reads its own command line: the path is quoted after "/select,", because a
    /// comma or a space outside quotes ends it there.
    /// </summary>
    internal static string SelectArguments(string path) => $"/select,\"{Path.GetFullPath(path)}\"";

    /// <summary>Throws when Explorer cannot be started. The caller checks that the file exists.</summary>
    internal static void ShowFile(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("explorer.exe", SelectArguments(path))
        {
            UseShellExecute = true
        });
    }
}
