namespace HyperWhisper.Linux;

/// <summary>What /proc/meminfo says about free memory.</summary>
internal static class LinuxMemory
{
    /// <summary>The value of a /proc/meminfo line in bytes, or null when it is not there.</summary>
    internal static long? Read(string meminfo, string name)
    {
        foreach (var line in meminfo.Split('\n'))
        {
            if (!line.StartsWith(name + ":", StringComparison.Ordinal)) continue;
            var number = line[(name.Length + 1)..].Trim().Split(' ')[0];
            return long.TryParse(number, out var kilobytes) ? kilobytes * 1024 : null;
        }
        return null;
    }

    /// <summary>
    /// False when the model is larger than the free memory: then a failed load says nothing about
    /// the file. A machine that cannot say counts as having room.
    /// </summary>
    internal static bool HasRoomFor(string modelPath)
    {
        try
        {
            return Read(File.ReadAllText("/proc/meminfo"), "MemAvailable") is not { } available
                || available > new FileInfo(modelPath).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }
}
