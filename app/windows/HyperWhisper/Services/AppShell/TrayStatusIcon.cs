using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using HyperWhisper.Localization;

namespace HyperWhisper.Services.AppShell;

/// <summary>
/// Shows a <see cref="TrayActivity"/> on the tray icon. The red icon is drawn once from the
/// app's own icon, at the size the tray already uses. UI thread only.
/// </summary>
internal sealed class TrayStatusIcon : IDisposable
{
    private const string AppName = "HyperWhisper";

    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly Icon? _idle;
    private Icon? _recording;
    private IntPtr _recordingHandle;
    private TrayActivity _shown = TrayActivity.Idle;
    private bool _disposed;

    public TrayStatusIcon(System.Windows.Forms.NotifyIcon notifyIcon)
    {
        _notifyIcon = notifyIcon;
        _idle = notifyIcon.Icon;
        _notifyIcon.Text = AppName;
    }

    public void Show(TrayActivity activity)
    {
        if (_disposed || activity == _shown) return;

        _shown = activity;
        _notifyIcon.Text = TrayActivityRules.TextKey(activity) is { } key
            ? $"{AppName} - {Loc.S(key)}"
            : AppName;
        _notifyIcon.Icon = activity == TrayActivity.Recording ? RecordingIcon() : _idle;
    }

    /// <summary>The red icon, or the normal one when Windows cannot draw it.</summary>
    private Icon? RecordingIcon()
    {
        if (_recording != null || _idle == null) return _recording ?? _idle;

        try
        {
            using var bitmap = _idle.ToBitmap();
            using var red = DrawRecording(bitmap);
            _recordingHandle = red.GetHicon();
            _recording = Icon.FromHandle(_recordingHandle);
            return _recording;
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"TrayStatusIcon: the recording icon could not be drawn: {ex.Message}");
            return _idle;
        }
    }

    internal static Bitmap DrawRecording(Bitmap source)
    {
        var area = new Rectangle(0, 0, source.Width, source.Height);
        var pixels = new int[source.Width * source.Height];

        var read = source.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(read.Scan0, pixels, 0, pixels.Length);
        source.UnlockBits(read);

        var red = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        var write = red.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(TrayActivityRules.RecordingPixels(pixels), 0, write.Scan0, pixels.Length);
        red.UnlockBits(write);
        return red;
    }

    /// <summary>Call after the NotifyIcon is gone: it draws with these handles.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _recording?.Dispose();
        // Icon.FromHandle does not own the handle GetHicon made.
        if (_recordingHandle != IntPtr.Zero) DestroyIcon(_recordingHandle);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}
