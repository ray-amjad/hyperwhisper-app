using System.Globalization;
using Avalonia.Threading;

namespace HyperWhisper.Linux;

// "Next check: 2m 30s" on the Storage page, as on macOS. It counts only while the page shows.
public partial class MainWindow
{
    private DispatcherTimer? _storageCountdown;

    private void CountDownToStorageCheck(bool shown)
    {
        if (!shown)
        {
            _storageCountdown?.Stop();
            return;
        }
        _storageCountdown ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ShowNextStorageCheck());
        ShowNextStorageCheck();
        _storageCountdown.Start();
    }

    private void ShowNextStorageCheck() => _viewModel.Storage.NextCheckText =
        _storageLoop.NextCheckUtc is not { } next ? string.Empty
        : ShortDuration(next - DateTime.UtcNow) is { } duration ? LF("linux.storage.autoDelete.nextCheck", duration)
        : L("linux.storage.autoDelete.nextCheck.now");

    /// <summary>At most two units, "1h 5m" or "2m 30s", without one that is zero. Null below a second.</summary>
    internal static string? ShortDuration(TimeSpan left)
    {
        var seconds = (long)left.TotalSeconds;
        if (seconds < 1) return null;
        var (large, largeUnit, small, smallUnit) = seconds >= 3600
            ? (seconds / 3600, "h", seconds % 3600 / 60, "m")
            : (seconds / 60, "m", seconds % 60, "s");
        var parts = new List<string>(2);
        if (large > 0) parts.Add(large.ToString(CultureInfo.CurrentCulture) + largeUnit);
        if (small > 0) parts.Add(small.ToString(CultureInfo.CurrentCulture) + smallUnit);
        return string.Join(' ', parts);
    }
}
