namespace HyperWhisper.Services;

/// <summary>What a restored backup still needs from the network.</summary>
/// <param name="ModeCount">Restored modes that lack a model.</param>
/// <param name="ModelIds">The library ids to download, each once.</param>
internal sealed record MissingLocalModels(int ModeCount, IReadOnlyList<string> ModelIds);

/// <summary>
/// After a restore, the on-device models the restored modes use that are not here yet
/// (macOS SettingsBackupManager.pendingLocalDownloadModelIds).
/// </summary>
internal static class RestoredModeModels
{
    /// <param name="modelsPerMode">For each restored mode, the library ids of the on-device models it uses.</param>
    /// <param name="downloadable">
    /// The library ids that can be downloaded now. A model that is here, is on its way, or does
    /// not run on this PC is not in it.
    /// </param>
    internal static MissingLocalModels Missing(
        IEnumerable<IReadOnlyCollection<string>> modelsPerMode, IReadOnlySet<string> downloadable)
    {
        var modes = 0;
        var ids = new List<string>();
        foreach (var models in modelsPerMode)
        {
            var missing = models.Where(downloadable.Contains).ToList();
            if (missing.Count > 0) modes++;
            ids.AddRange(missing);
        }

        return new MissingLocalModels(modes, ids.Distinct().ToList());
    }
}
