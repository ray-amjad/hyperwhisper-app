namespace HyperWhisper.Services;

/// <summary>
/// Which clipboard formats beyond text, picture and files a snapshot keeps, so a copy from
/// Excel, PowerPoint or a drawing app comes back as itself and not as plain text.
/// Holds no clipboard access, so HyperWhisper.RecordingDelivery.Tests runs it anywhere.
/// </summary>
internal static class ClipboardExtraFormats
{
    /// <summary>The most a snapshot reads beyond the standard formats.</summary>
    internal const long MaxTotalBytes = 32L * 1024 * 1024;

    /// <summary>
    /// The longest a snapshot spends on them. Apps such as Excel build each format only when
    /// it is asked for, and the microphone waits for the snapshot.
    /// </summary>
    internal static readonly TimeSpan MaxTime = TimeSpan.FromMilliseconds(150);

    /// <summary>Read first: small notes that keep a copied password out of the clipboard history.</summary>
    private static readonly string[] PrivacyMarks =
    [
        "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory",
        "CanUploadToCloudClipboard", "Clipboard Viewer Ignore",
    ];

    /// <summary>Read next: the formats Excel itself pastes with formulas and formatting.</summary>
    private static readonly string[] Spreadsheets = ["Biff12", "Biff8", "XML Spreadsheet"];

    /// <summary>
    /// Left out: copies of what the standard formats already hold, picture handles that die
    /// with their app, and links to an object that lives in the app that made the copy.
    /// </summary>
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "UnicodeText", "Text", "OEMText", "Locale", "System.String", "Rich Text Format", "HTML Format",
        "Csv", "FileDrop", "FileName", "FileNameW", "Bitmap", "System.Drawing.Bitmap",
        "System.Windows.Media.Imaging.BitmapSource", "DeviceIndependentBitmap", "Format17", "Palette",
        "EnhancedMetafile", "MetaFilePict", "DataObject", "Ole Private Data", "Object Descriptor",
        "Link Source Descriptor", "Link Source", "Link", "Embed Source", "Embedded Object",
        "ObjectLink", "OwnerLink", "Native", "FileContents", "FileGroupDescriptor",
        "FileGroupDescriptorW", "PersistentObject", "System.Data.DataSet",
    };

    /// <summary>
    /// The formats to read, the important ones first, so a slow or large copy loses the least.
    /// </summary>
    internal static IReadOnlyList<string> Plan(IEnumerable<string> offered, IReadOnlyCollection<string> alreadySaved)
    {
        var wanted = offered
            .Where(format => !string.IsNullOrEmpty(format) && !Skipped.Contains(format) && !alreadySaved.Contains(format))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return wanted.OrderBy(Rank).ToList(); // Stable: the rest keep the app's own order.
    }

    /// <summary>
    /// Reads the planned formats until the time or the size is used up. A format that does
    /// not fit is left out and a smaller one after it can still be read.
    /// </summary>
    /// <param name="read">The raw bytes of one format, or null when it cannot be kept.</param>
    internal static Dictionary<string, byte[]> Read(
        IReadOnlyList<string> plan, Func<string, long, byte[]?> read, Func<TimeSpan> elapsed)
    {
        var kept = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var left = MaxTotalBytes;
        foreach (var format in plan)
        {
            if (elapsed() >= MaxTime) break;
            if (read(format, left) is not { } bytes || bytes.LongLength > left) continue;

            kept[format] = bytes;
            left -= bytes.LongLength;
        }

        return kept;
    }

    private static int Rank(string format) =>
        PrivacyMarks.Contains(format, StringComparer.OrdinalIgnoreCase) ? 0
        : Spreadsheets.Contains(format, StringComparer.OrdinalIgnoreCase) ? 1
        : 2;
}
