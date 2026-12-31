using System.Runtime.InteropServices;
using System.Text;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Desktop;

/// <summary>
/// Reads the monitor with the active window straight from the X server: no window opens, nothing
/// flashes and no other tool is needed. The image is written as a PNM file, which Tesseract reads.
/// </summary>
internal sealed class X11MonitorCapture : IScreenCaptureHook
{
    private const int ZPixmap = 2;

    public ScreenCaptureCapabilities GetCapabilities() =>
        new(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")), "x11", false);

    public async ValueTask<PlatformResult> CaptureScreenAsync(string privateDestinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (await Task.Run(Capture, cancellationToken).ConfigureAwait(false) is not { } image)
                return PlatformResult.Failure("screen_capture_failed", "The screen could not be read.");
            await File.WriteAllBytesAsync(privateDestinationPath, image, cancellationToken).ConfigureAwait(false);
            return PlatformResult.Success();
        }
        catch (DllNotFoundException) { return PlatformResult.Failure("screen_capture_unsupported", "The X11 library is unavailable."); }
    }

    private static byte[]? Capture()
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return null;
        var image = IntPtr.Zero;
        try
        {
            var root = XDefaultRootWindow(display);
            if (XGetGeometry(display, root, out _, out _, out _, out var width, out var height, out _, out _) == 0) return null;
            var screen = new ScreenArea(0, 0, (int)width, (int)height);
            var area = PickMonitor(Monitors(display, root), ActiveWindowCenter(display, root), screen);
            image = XGetImage(display, root, area.X, area.Y, (uint)area.Width, (uint)area.Height, nuint.MaxValue, ZPixmap);
            if (image == IntPtr.Zero) return null;
            var header = Marshal.PtrToStructure<XImage>(image);
            if (header.BitsPerPixel != 32 || header.Data == IntPtr.Zero) return null;
            var pixels = new byte[header.BytesPerLine * header.Height];
            Marshal.Copy(header.Data, pixels, 0, pixels.Length);
            return ToPixmap(pixels, header.Width, header.Height, header.BytesPerLine, header.ByteOrder != 0,
                (uint)header.RedMask, (uint)header.GreenMask, (uint)header.BlueMask);
        }
        finally
        {
            if (image != IntPtr.Zero) _ = XDestroyImage(image);
            _ = XCloseDisplay(display);
        }
    }

    /// <summary>The monitor that holds the point, else the first one, always inside the screen.</summary>
    internal static ScreenArea PickMonitor(IReadOnlyList<ScreenArea> monitors, (int X, int Y)? center, ScreenArea screen)
    {
        var picked = monitors.Count == 0 ? screen : monitors[0];
        if (center is { } point)
            foreach (var monitor in monitors)
                if (monitor.Contains(point.X, point.Y)) { picked = monitor; break; }
        // A monitor that was just unplugged can lie outside the screen, and reading there is an X error.
        var (left, top) = (Math.Max(picked.X, 0), Math.Max(picked.Y, 0));
        var (right, bottom) = (Math.Min(picked.X + picked.Width, screen.Width), Math.Min(picked.Y + picked.Height, screen.Height));
        return right > left && bottom > top ? new(left, top, right - left, bottom - top) : screen;
    }

    /// <summary>A binary PPM image of 32-bit pixels.</summary>
    internal static byte[] ToPixmap(byte[] pixels, int width, int height, int stride, bool bigEndian, uint red, uint green, uint blue)
    {
        var header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        var image = new byte[header.Length + width * height * 3];
        header.CopyTo(image, 0);
        var at = header.Length;
        var (redShift, greenShift, blueShift) = (Shift(red), Shift(green), Shift(blue));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var span = pixels.AsSpan(y * stride + x * 4, 4);
                var pixel = bigEndian ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(span)
                    : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span);
                image[at++] = Channel(pixel, red, redShift);
                image[at++] = Channel(pixel, green, greenShift);
                image[at++] = Channel(pixel, blue, blueShift);
            }
        return image;

        static int Shift(uint mask) => mask == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount(mask);
        // 10-bit screens hold more than one byte for each colour.
        static byte Channel(uint pixel, uint mask, int shift) =>
            mask == 0 ? (byte)0 : (byte)((ulong)((pixel & mask) >> shift) * 255 / (mask >> shift));
    }

    private static List<ScreenArea> Monitors(IntPtr display, nint root)
    {
        var monitors = new List<ScreenArea>();
        try
        {
            var list = XRRGetMonitors(display, root, 1, out var count);
            if (list == IntPtr.Zero) return monitors;
            for (var index = 0; index < count; index++)
            {
                var monitor = Marshal.PtrToStructure<MonitorInfo>(list + index * Marshal.SizeOf<MonitorInfo>());
                var area = new ScreenArea(monitor.X, monitor.Y, monitor.Width, monitor.Height);
                if (monitor.Primary != 0) monitors.Insert(0, area); else monitors.Add(area);
            }
            XRRFreeMonitors(list);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { }
        return monitors;
    }

    private static (int X, int Y)? ActiveWindowCenter(IntPtr display, nint root)
    {
        var status = XGetInputFocus(display, out var window, out _);
        // 0 and 1 are "none" and "follows the pointer", not windows.
        if (status == 0 || window <= 1 || window == root) return null;
        if (XGetGeometry(display, window, out _, out _, out _, out var width, out var height, out _, out _) == 0
            || XTranslateCoordinates(display, window, root, (int)width / 2, (int)height / 2, out var x, out var y, out _) == 0) return null;
        return (x, y);
    }

    internal readonly record struct ScreenArea(int X, int Y, int Width, int Height)
    {
        public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public nint Name;
        public int Primary, Automatic, OutputCount, X, Y, Width, Height, WidthMillimeters, HeightMillimeters;
        public nint Outputs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XImage
    {
        public int Width, Height, XOffset, Format;
        public IntPtr Data;
        public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel;
        public nuint RedMask, GreenMask, BlueMask;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern nint XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XGetInputFocus(IntPtr display, out nint window, out int revertTo);
    [DllImport("libX11.so.6")] private static extern int XGetGeometry(IntPtr display, nint drawable, out nint root, out int x, out int y,
        out uint width, out uint height, out uint border, out uint depth);
    [DllImport("libX11.so.6")] private static extern int XTranslateCoordinates(IntPtr display, nint source, nint destination, int x, int y,
        out int destinationX, out int destinationY, out nint child);
    [DllImport("libX11.so.6")] private static extern IntPtr XGetImage(IntPtr display, nint drawable, int x, int y, uint width, uint height,
        nuint planes, int format);
    [DllImport("libX11.so.6")] private static extern int XDestroyImage(IntPtr image);
    [DllImport("libXrandr.so.2")] private static extern IntPtr XRRGetMonitors(IntPtr display, nint window, int activeOnly, out int count);
    [DllImport("libXrandr.so.2")] private static extern void XRRFreeMonitors(IntPtr monitors);
}
