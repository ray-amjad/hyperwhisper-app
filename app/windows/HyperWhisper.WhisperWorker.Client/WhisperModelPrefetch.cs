using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace HyperWhisper.WhisperWorker;

/// <summary>
/// Ask Windows to read the selected GGML file into its reclaimable cache.
/// No managed copy, locked pages or open file left behind between requests.
/// </summary>
internal static class WhisperModelPrefetch
{
    internal static void Run(string path, Func<bool> stillNeeded)
    {
        if (!OperatingSystem.IsWindows() || !stillNeeded()) return;

        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
            MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        var address = view.SafeMemoryMappedViewHandle.DangerousGetHandle();

        // Stop between batches on a model change, disposal or worker start.
        const int batch = 64 * 1024 * 1024;
        for (long offset = 0; offset < view.Capacity && stillNeeded(); offset += batch)
        {
            var range = new MemoryRange
            {
                Address = address + (nint)offset,
                Size = (nuint)Math.Min(batch, view.Capacity - offset)
            };
            // -1 is the current process pseudo-handle. A rejected hint is harmless.
            if (!PrefetchVirtualMemory(-1, 1, ref range, 0)) break;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRange
    {
        public nint Address;
        public nuint Size;
    }

    [DllImport("kernel32.dll")]
    private static extern bool PrefetchVirtualMemory(nint process, nuint count, ref MemoryRange ranges, uint flags);
}
