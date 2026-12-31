using System.Globalization;
using System.Text.RegularExpressions;

namespace HyperWhisper.ModelManagement;

/// <summary>What surrounds a download: is there room for it, and what an earlier one left behind.</summary>
public sealed partial class PortableModelManager
{
    private const double FreeSpaceMargin = 1.1;

    /// <summary>
    /// Refuses a download that cannot fit: the disk needs 110% of the model free, as on Windows
    /// (ModelDownloader.EnsureDiskSpace). A disk that cannot be asked lets the download go ahead.
    /// </summary>
    private ModelManagementFailure? CheckFreeSpace(ManagedModel model, string directory)
    {
        long free;
        try { free = _freeBytes(directory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
        var needed = (long)Math.Min(long.MaxValue, model.ApproximateSizeBytes * FreeSpaceMargin);
        if (free >= needed) return null;
        string[] arguments = [model.DisplayName, SizeText(needed), SizeText(free)];
        return new(ModelManagementError.DiskSpace,
            $"Not enough disk space to download {arguments[0]}. Need {arguments[1]}, available {arguments[2]}.", arguments);
    }

    private static string SizeText(long bytes) => bytes >= 1_000_000_000
        ? string.Create(CultureInfo.CurrentCulture, $"{bytes / 1_000_000_000d:0.0} GB")
        : string.Create(CultureInfo.CurrentCulture, $"{bytes / 1_000_000d:0} MB");

    /// <summary>
    /// Removes what a crash or a kill left of a download: the hidden ".name.id.partial" and
    /// ".name.id.replaced" beside the catalog models. Only names this class makes, and only when
    /// they were last written before <paramref name="olderThanUtc"/>, so a running download is safe.
    /// A model that was moved aside and never replaced is put back.
    /// </summary>
    public int RemoveLeftovers(DateTime olderThanUtc)
    {
        var removed = 0;
        foreach (var folder in PortableModelCatalog.All.GroupBy(model => Path.GetDirectoryName(PathOf(model))!))
        {
            foreach (var model in folder)
            {
                var pattern = new Regex($@"^\.{Regex.Escape(model.StorageName)}\.[0-9a-f]{{32}}\.(partial|replaced)$");
                try
                {
                    var finalPath = GetInstalledPath(model);
                    if (!Directory.Exists(folder.Key)) continue;
                    foreach (var path in Directory.EnumerateFileSystemEntries(folder.Key, $".{model.StorageName}.*").ToArray())
                    {
                        if (!pattern.IsMatch(Path.GetFileName(path)) || new DirectoryInfo(path).LinkTarget is not null) continue;
                        if (File.GetLastWriteTimeUtc(path) >= olderThanUtc) continue;
                        if (path.EndsWith(".replaced", StringComparison.Ordinal) && Directory.Exists(path) && !Directory.Exists(finalPath))
                            Directory.Move(path, finalPath);
                        else DeletePath(path);
                        removed++;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
        return removed;
    }
}
