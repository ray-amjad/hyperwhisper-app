import AppKit
import os

/// Clipboard restoration for the legacy paste round-trip tests (#1591).
final class TextInputService {

    // MARK: - Singleton

    static let shared = TextInputService()

    private let logger = Logger(subsystem: "com.hyperwhisper", category: "TextInputService")

    private init() {}

    private func restorePasteboardSnapshot(_ snapshot: [AccessibilityHelper.ClipboardItemData], to pasteboard: NSPasteboard) {
        pasteboard.clearContents()
        let items = snapshot.map { snapshotItem -> NSPasteboardItem in
            let item = NSPasteboardItem()
            for (type, data) in snapshotItem.data {
                item.setData(data, forType: type)
            }
            return item
        }
        _ = pasteboard.writeObjects(items)
    }

    /// Puts the streaming paste's snapshot back, but only over the paste's own
    /// write (#1591): when the change count moved since `changeCountAfterWrite`,
    /// something else (the user's own copy) wrote to the clipboard, so leave it.
    /// After a write-back, a pending dictation restore that expected the clipboard
    /// from before this paste is told the new count, so it still runs.
    ///
    /// With no snapshot (the #879 deadline passed) the streamed text stays on the
    /// clipboard. It is still the app's own write, so the pending dictation
    /// restore is told the post-write count and writes the original back over
    /// it, as before #1591. Internal, not private: a test drives it.
    func restoreSnapshotUnlessClipboardChanged(
        _ snapshot: [AccessibilityHelper.ClipboardItemData]?,
        to pasteboard: NSPasteboard,
        changeCountBeforeWrite: Int,
        changeCountAfterWrite: Int
    ) async {
        guard pasteboard.changeCount == changeCountAfterWrite else {
            logger.info("📋 Clipboard changed since the streaming paste wrote it; skipped the restore")
            return
        }
        guard let snapshot else {
            await AccessibilityHelper.shared.clipboardRoundTripRestored(
                from: changeCountBeforeWrite,
                to: changeCountAfterWrite
            )
            return
        }
        restorePasteboardSnapshot(snapshot, to: pasteboard)
        let changeCountAfterRestore = pasteboard.changeCount
        await AccessibilityHelper.shared.clipboardRoundTripRestored(
            from: changeCountBeforeWrite,
            to: changeCountAfterRestore
        )
    }
}
