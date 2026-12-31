using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>What happens to the clipboard after the app delivered a transcript.</summary>
internal enum ClipboardAfterDelivery
{
    /// <summary>The user's own clipboard comes back after the delay in Settings.</summary>
    RestoreUserContent,

    /// <summary>
    /// The transcript stays for a manual Ctrl+V. The user's own clipboard comes back
    /// with the next dictation, if nothing else was copied (macOS keepClipboardSnapshotForNextRecording).
    /// </summary>
    KeepTranscript,

    /// <summary>The transcript stays and is now the clipboard's content.</summary>
    LeaveAsIs,
}

/// <summary>
/// The decisions that follow a delivery. They use no window and no clipboard, so
/// HyperWhisper.RecordingDelivery.Tests runs them on any system.
/// </summary>
internal static class DeliveryRules
{
    /// <summary>
    /// A restore only makes sense after a real paste. When nothing was pasted, the
    /// clipboard holds the user's only quick way to the text, so a restore would lose it.
    /// </summary>
    internal static ClipboardAfterDelivery ClipboardAfter(SmartPasteResult result) => result switch
    {
        SmartPasteResult.CopiedToClipboard => ClipboardAfterDelivery.KeepTranscript,
        SmartPasteResult.SecureFieldSkipped => ClipboardAfterDelivery.LeaveAsIs,
        _ => ClipboardAfterDelivery.RestoreUserContent,
    };

    /// <summary>
    /// Whether the recording bar stays, with Copy and Close, until the user closes it or
    /// records again: the text is on the clipboard and nowhere else (macOS transcriptionPasteFailed).
    /// </summary>
    internal static bool BarStays(SmartPasteResult result) =>
        result is SmartPasteResult.CopiedToClipboard or SmartPasteResult.SecureFieldSkipped;
}
