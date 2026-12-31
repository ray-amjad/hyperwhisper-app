using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Transcription;

namespace HyperWhisper.Linux;

/// <summary>Builds the tray's status from the app: its language, its shortcut and what it is doing.</summary>
internal sealed class LinuxTrayStatusSource(Func<string, string> text)
{
    private const int IconSize = 48;
    private TrayPixmap? _recordingIcon;
    private bool _iconRead;

    public TrayStatus Create(TranscriptionWorkflowState dictation, bool fileRuns, string shortcut, string version, bool rightToLeft)
    {
        var activity = Activity(dictation, fileRuns);
        return new(activity, shortcut, string.Format(System.Globalization.CultureInfo.InvariantCulture,
                text("menu.version.label"), version), rightToLeft,
            TrayStatus.LabelKeys.ToDictionary(key => key, text),
            activity == TrayActivity.Recording ? RecordingIcon() : null);
    }

    internal static TrayActivity Activity(TranscriptionWorkflowState dictation, bool fileRuns) => dictation switch
    {
        TranscriptionWorkflowState.Recording => TrayActivity.Recording,
        TranscriptionWorkflowState.Stopping or TranscriptionWorkflowState.Transcribing
            or TranscriptionWorkflowState.Retrying => TrayActivity.Processing,
        _ => fileRuns ? TrayActivity.Processing : TrayActivity.Idle,
    };

    /// <summary>Drawn from the app icon. Null when that cannot be read: the normal icon stays.</summary>
    internal TrayPixmap? RecordingIcon()
    {
        if (_iconRead) return _recordingIcon;
        _iconRead = true;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://HyperWhisper/Assets/app-icon.png"));
            using var icon = Bitmap.DecodeToWidth(stream, IconSize);
            var pixels = new byte[IconSize * IconSize * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                icon.CopyPixels(new PixelRect(0, 0, IconSize, IconSize), handle.AddrOfPinnedObject(), pixels.Length, IconSize * 4);
            }
            finally { handle.Free(); }
            if (icon.Format == PixelFormat.Rgba8888)
                for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            if (icon.AlphaFormat == AlphaFormat.Premul)
                for (var i = 0; i < pixels.Length; i += 4)
                    if (pixels[i + 3] is > 0 and < 255 and var alpha)
                        for (var channel = i; channel < i + 3; channel++)
                            pixels[channel] = (byte)Math.Min(255, pixels[channel] * 255 / alpha);
            _recordingIcon = TrayRecordingIcon.FromBgra(IconSize, pixels);
        }
        catch { /* The tray mirrors state; it must never break a recording. */ }
        return _recordingIcon;
    }
}
