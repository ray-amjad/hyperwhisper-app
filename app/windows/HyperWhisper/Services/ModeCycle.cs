namespace HyperWhisper.Services;

/// <summary>Which mode the change-mode shortcut picks next.</summary>
internal static class ModeCycle
{
    /// <summary>
    /// The mode after <paramref name="current"/> among the ones that work now, back to the
    /// first after the last. When the current one is not among them, the first that works.
    /// Offline, the caller leaves out the modes that need the network, as on macOS.
    /// </summary>
    /// <returns>False when no mode works now.</returns>
    internal static bool TryNext<T>(IReadOnlyList<T> modes, Func<T, bool> worksNow, Func<T, bool> isCurrent, out T next)
        where T : class
    {
        next = null!;
        var available = modes.Where(worksNow).ToList();
        if (available.Count == 0) return false;

        next = available[(available.FindIndex(mode => isCurrent(mode)) + 1) % available.Count];
        return true;
    }
}
