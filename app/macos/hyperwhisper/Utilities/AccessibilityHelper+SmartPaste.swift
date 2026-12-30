//
//  AccessibilityHelper+SmartPaste.swift
//  hyperwhisper
//
//  Created by Assistant on 16/08/2025.
//

import Foundation
import AppKit
import ApplicationServices
import os

extension AccessibilityHelper {

    // MARK: - Smart Paste Results

    /// Result of a smart paste operation
    enum SmartPasteResult {
        case success
        case noPermission
        case noFocusedField
        case secureField
        case failed(Error)
    }

    // MARK: - Async Smart Paste Methods (Non-blocking)

    /// Cancel any in-flight paste operation
    /// This should be called before starting a new paste to prevent overlapping keystrokes
    func cancelCurrentPasteTask() {
        currentPasteTask?.cancel()
        currentPasteTask = nil
        logger.debug("❌ Cancelled any in-flight paste operation")
    }

    /// Execute paste operation using accessibility APIs (async, non-blocking)
    ///
    /// **LOW-LEVEL IMPLEMENTATION:**
    /// This function performs the actual paste operations using macOS accessibility APIs.
    /// It should be called by higher-level wrapper functions (like handleAutoPaste) that
    /// interpret the result for UI decisions.
    ///
    /// - Parameters:
    ///   - text: Text to paste
    ///   - previousAppPID: PID of the app that was frontmost before recording
    ///   - previousAppBundleID: Bundle ID captured for that app at record-start.
    ///     macOS recycles PIDs, so if the captured target quits mid-recording its PID
    ///     can be reused by an unrelated app before the paste fires. Validating the
    ///     resolved `NSRunningApplication` against this bundle ID prevents the
    ///     transcript from leaking into that unrelated process.
    ///   - settings: Optional settings manager for restoration preferences
    /// - Returns: SmartPasteResult indicating success or failure reason
    ///
    /// **IMPROVEMENTS OVER SYNC VERSION:**
    /// - Non-blocking: Uses Task.sleep instead of Thread.sleep
    /// - Cancellable: Checks for cancellation between operations
    /// - Single-flight: Cancels any existing paste before starting
    /// - Schedules clipboard restoration (if enabled) only after a paste into a
    ///   target that is not a remote-desktop client, or when a secure field or the
    ///   onboarding gate withholds the text; every other exit schedules none
    ///
    /// **RESPONSIBILITIES:**
    /// - Check accessibility permissions
    /// - Reactivate previous application
    /// - Detect app type (Electron, browser, etc.)
    /// - Copy text to clipboard
    /// - Send ⌘V command
    /// - Schedule clipboard restoration
    func executePasteAsync(_ text: String,
                           previousAppPID: pid_t?,
                           previousAppBundleID: String?,
                           settings: SettingsManager?) async -> SmartPasteResult {
        // Cancel any existing paste operation to prevent overlapping
        cancelCurrentPasteTask()

        // Create a new task for this paste operation
        let task = Task<SmartPasteResult, Never> { @MainActor in
            // DIAGNOSTICS: metadata for this attempt, reported at every exit so
            // the last step of the record → transcribe → paste flow is visible
            // in production. Holds counts and identifiers only, never the text.
            //
            // Seed the target from what record-start captured, NOT from the
            // resolved app. On the `target_lost` path the app has already quit,
            // so resolution fails and only this captured value still names the
            // app the transcript was meant for.
            var attempt = PasteAttempt(targetBundleID: previousAppBundleID,
                                       hadCapturedTarget: previousAppPID != nil || previousAppBundleID != nil,
                                       characterCount: text.count)

            // Check accessibility permission. A Release build has only the
            // real check; the Debug-only test seam never reaches shipping code.
            #if DEBUG
            guard pastePermissionOverrideForTesting ?? hasAccessibilityPermission() else {
                self.reportPasteOutcome(.noAccessibilityPermission, attempt: attempt)
                return .noPermission
            }
            #else
            guard hasAccessibilityPermission() else {
                self.reportPasteOutcome(.noAccessibilityPermission, attempt: attempt)
                return .noPermission
            }
            #endif

            // Cancel any pending restoration from previous recordings
            cancelPendingClipboardRestoration()

            // Reactivate the previous app and get its bundle ID
            var targetBundleID: String? = nil
            // Tracks whether we positively re-targeted the intended app (or hid our own
            // app so the previous app comes forward). If neither happens, the frontmost
            // app is an unknown third party and pasting into it would leak the transcript.
            var targetHandled = false
            // Resolve the captured target PID (if any) to a running app exactly once,
            // then validate it against the bundle ID captured at record-start to guard
            // against PID reuse (see this method's doc comment).
            let targetResolution = MainActorHangTrace.shared.withActive(
                flow: .autoPaste,
                step: .resolveTarget
            ) {
                self.resolveCapturedTarget(pid: previousAppPID,
                                           expectedBundleID: previousAppBundleID)
            }
            attempt.recordTargetResolution(targetResolution.outcome,
                                           resolvedBundleID: targetResolution.resolvedBundleID)
            let capturedApp = targetResolution.acceptedApplication
            // True when we captured a distinct target PID but it is no longer running
            // (the app quit mid-recording) OR the resolved app failed bundle-ID
            // validation (PID reuse). In that case we never know which app is
            // frontmost now, so we must refuse to paste rather than risk leaking the
            // transcript into an unrelated app — including our own, since hiding it
            // would just reveal some other third-party app.
            //
            // captureFailed: record-start named a target app (bundle ID) but could
            // not find its PID, which happens when macOS reports -1 and the
            // window-owner repair in `effectivePID(of:)` finds no match. That is an
            // unresolved external target, not "no target", so it must fail closed
            // too and never reach the hide-and-paste fallback below.
            let captureFailed = previousAppPID == nil && previousAppBundleID != nil
            let capturedTargetLost = (previousAppPID != nil && capturedApp == nil) || captureFailed
            // The target is running, but another app is still frontmost after we
            // asked macOS to bring the target forward (#2716).
            var targetNotFrontmost = false
            if let app = capturedApp {
                targetBundleID = app.bundleIdentifier
                attempt.targetBundleID = targetBundleID ?? previousAppBundleID
                logger.info("🔄 Reactivating captured paste target")
                MainActorHangTrace.shared.withActive(flow: .autoPaste, step: .activateTarget) {
                    app.activate(options: [.activateIgnoringOtherApps])
                }
                targetHandled = true

                // Wait until the target is frontmost with a focused element (#994).
                // The old fixed settle per app type is now only the upper bound, so
                // no app waits longer than it did before.
                let isBrowser = isBrowserBundleId(targetBundleID ?? "")
                let isElectron = targetBundleID.map { isElectronCodeEditor($0) || $0 == "com.tinyspeck.slackmacgap" } ?? false
                let delayMs: UInt64 = isBrowser ? 250 : (isElectron ? 180 : 100)

                // Check for cancellation before delay
                if Task.isCancelled {
                    self.reportPasteOutcome(.cancelled, attempt: attempt)
                    return .failed(CancellationError())
                }

                // The captured PID, not `app.processIdentifier`: that reads -1 for
                // an app whose LaunchServices record has no PID.
                let targetPID = previousAppPID ?? app.processIdentifier
                let targetElement = AXUIElementCreateApplication(targetPID)
                // Not wrapped in MainActorHangTrace: each probe's AX read is capped at
                // 50 ms, far below the 10 s hang threshold, and a frame per poll would
                // log and publish up to ~17 times for a target that never reports focus.
                let wait = await Self.waitForPasteTargetReady(upperBoundMs: delayMs) { remaining in
                    self.isPasteTargetReady(pid: targetPID, element: targetElement, timeout: remaining)
                }
                logger.info("⏱️ Paste target settle: \(wait.waitedMs, privacy: .public) ms of \(delayMs, privacy: .public) ms bound, ready=\(wait.ready, privacy: .public)")

                // Check for cancellation after delay
                if Task.isCancelled {
                    self.reportPasteOutcome(.cancelled, attempt: attempt)
                    return .failed(CancellationError())
                }

                // macOS ignores `activate` when HyperWhisper is not the active app and
                // a third app is frontmost, and ⌘V would then go to that app. A slow
                // target gets more time first; a target that is already frontmost
                // never waits here.
                if self.isAnotherAppFrontmost(targetPID: targetPID, targetBundleID: targetBundleID) {
                    let late = await Self.waitForPasteTargetReady(upperBoundMs: Self.lateActivationBoundMs) { _ in
                        !self.isAnotherAppFrontmost(targetPID: targetPID, targetBundleID: targetBundleID)
                    }
                    if Task.isCancelled {
                        self.reportPasteOutcome(.cancelled, attempt: attempt)
                        return .failed(CancellationError())
                    }
                    // Look once more: the last poll can be older than the bound.
                    targetNotFrontmost = !late.ready
                        && self.isAnotherAppFrontmost(targetPID: targetPID, targetBundleID: targetBundleID)
                }
            } else if previousAppPID == nil, !captureFailed,
                      let front = MainActorHangTrace.shared.withActive(
                          flow: .autoPaste,
                          step: .inspectFrontmostApp,
                          { NSWorkspace.shared.frontmostApplication }
                      ),
                      front.bundleIdentifier == Bundle.main.bundleIdentifier {
                // We never captured a distinct target (e.g. HyperWhisper itself was
                // frontmost when recording started). Hiding our own app brings the
                // app behind it forward as the intended paste target.
                MainActorHangTrace.shared.withActive(flow: .autoPaste, step: .activateTarget) {
                    NSApp.hide(nil)
                }
                targetHandled = true

                if Task.isCancelled {
                    self.reportPasteOutcome(.cancelled, attempt: attempt)
                    return .failed(CancellationError())
                }
                try? await Task.sleep(nanoseconds: 120 * 1_000_000) // 120ms
                // Hiding our own app brought the app behind it forward. Name it
                // now that the 120ms settle is over, so this branch's reports
                // are not filed under an "unknown" target.
                attempt.targetBundleID = MainActorHangTrace.shared.withActive(
                    flow: .autoPaste,
                    step: .inspectFrontmostApp,
                    { NSWorkspace.shared.frontmostApplication?.bundleIdentifier }
                )
                if Task.isCancelled {
                    self.reportPasteOutcome(.cancelled, attempt: attempt)
                    return .failed(CancellationError())
                }
            }
            // NOTE: when previousAppPID is non-nil but NSRunningApplication lookup
            // failed above, the captured target quit mid-recording. We intentionally
            // leave targetHandled == false so the confidentiality guard below refuses
            // to paste into whatever third-party app is now frontmost — even if that
            // happens to be HyperWhisper (hiding it would reveal an unrelated app).

            // Confidentiality guard: refuse to auto-paste when we cannot be confident
            // the frontmost app is the intended target.
            //  - capturedTargetLost: the captured app quit mid-recording, so any app
            //    that is frontmost now (third party OR our own) is not the target.
            //  - targetNotFrontmost: the captured app runs, but another app is frontmost.
            //  - !targetHandled && frontmost is not us: we never re-targeted and some
            //    unknown third-party app is frontmost.
            // In each case, pasting would leak the transcript into the wrong app, so
            // refuse and leave the text on the clipboard.
            var unknownFrontmostTarget = false
            if !capturedTargetLost && !targetHandled {
                let frontmostBundleID = MainActorHangTrace.shared.withActive(
                    flow: .autoPaste,
                    step: .inspectFrontmostApp,
                    { NSWorkspace.shared.frontmostApplication?.bundleIdentifier }
                )
                unknownFrontmostTarget = frontmostBundleID != Bundle.main.bundleIdentifier
            }
            if capturedTargetLost || targetNotFrontmost || unknownFrontmostTarget {
                logger.warning("⚠️ Captured paste target is gone or a different app is frontmost — refusing auto-paste. Text left on clipboard.")
                // No restoration: nothing was pasted, so the timer would only wipe
                // the transcript the user now needs for a manual Cmd+V (#783).
                copyToClipboard(text)
                keepClipboardSnapshotForNextRecording(transcriptChangeCount: NSPasteboard.general.changeCount,
                                                      settings: settings)
                // Every branch returns `.noFocusedField` to the caller, which
                // cannot tell them apart. Report them separately: a lost target
                // means the app quit or its PID was reused mid-recording, a target
                // that is not frontmost still runs, and an unknown target means we
                // never captured one.
                self.reportPasteOutcome(capturedTargetLost ? .targetLost
                                            : targetNotFrontmost ? .targetNotFrontmost : .targetUnknown,
                                        attempt: attempt)
                return .noFocusedField
            }

            // Detect remote desktop target
            let isRemoteDesktop = targetBundleID.map { self.isRemoteDesktopBundleId($0) } ?? false
            attempt.isRemoteDesktop = isRemoteDesktop

            // Skip ConcealedType for remote desktop apps — their clipboard forwarding may ignore concealed items
            copyToClipboard(text, skipConcealedType: isRemoteDesktop)
            // Read now, so a later write (the user's own copy) breaks the match (#1061).
            let transcriptChangeCount = NSPasteboard.general.changeCount

            // Check for secure field
            if MainActorHangTrace.shared.withActive(
                flow: .autoPaste,
                step: .inspectFocusedElement,
                { self.isSecureFieldFocused() }
            ) {
                logger.info("🔒 Secure field focused. Skipping auto-paste for safety.")
                scheduleClipboardRestoration(settings: settings,
                                             transcriptChangeCount: transcriptChangeCount)
                self.reportPasteOutcome(.secureField, attempt: attempt)
                return .secureField
            }

            // Check if we can paste, with a short retry for Electron/Slack
            if !MainActorHangTrace.shared.withActive(
                flow: .autoPaste,
                step: .inspectFocusedElement,
                { self.canPasteIntoFocusedElement() }
            ) {
                if let bid = targetBundleID, (isElectronCodeEditor(bid) || bid == "com.tinyspeck.slackmacgap") {
                    attempt.usedFocusRetry = true
                    if Task.isCancelled {
                        self.reportPasteOutcome(.cancelled, attempt: attempt)
                        return .failed(CancellationError())
                    }
                    try? await Task.sleep(nanoseconds: 120 * 1_000_000)
                    if Task.isCancelled {
                        self.reportPasteOutcome(.cancelled, attempt: attempt)
                        return .failed(CancellationError())
                    }

                    if MainActorHangTrace.shared.withActive(
                        flow: .autoPaste,
                        step: .inspectFocusedElement,
                        { self.canPasteIntoFocusedElement() }
                    ) {
                        attempt.focusRetrySucceeded = true
                        logger.info("✅ Focus became ready after short retry")
                    } else {
                        logger.info("ℹ️ Focus not ready after retry")
                    }
                }
            }

            if !MainActorHangTrace.shared.withActive(
                flow: .autoPaste,
                step: .inspectFocusedElement,
                { self.canPasteIntoFocusedElement() }
            ) {
                logger.info("ℹ️ No paste target focused. Text left on clipboard.")
                // No restoration: nothing was pasted, the dialog stays open, and the
                // transcript is left on the clipboard for a manual Cmd+V, so a restore
                // would only overwrite it (#1034).
                keepClipboardSnapshotForNextRecording(transcriptChangeCount: transcriptChangeCount,
                                                      settings: settings)
                self.reportPasteOutcome(.noFocusedField, attempt: attempt)
                return .noFocusedField
            }

            // Check cancellation before paste
            if Task.isCancelled {
                // No restoration: nothing was pasted, and the newer paste that
                // cancelled this one owns the clipboard from here (#1034).
                self.reportPasteOutcome(.cancelled, attempt: attempt)
                return .failed(CancellationError())
            }

            // Extra delay for remote desktop apps — give clipboard forwarding time to register the change
            if isRemoteDesktop {
                try? await Task.sleep(nanoseconds: 150 * 1_000_000) // 150ms
            }

            // Focus can change during the retry or remote forwarding delay, and
            // again during the command's final Accessibility read.
            let targetIsFrontmost = {
                guard let pid = previousAppPID else { return true }
                targetNotFrontmost = self.isAnotherAppFrontmost(targetPID: pid, targetBundleID: targetBundleID)
                return !targetNotFrontmost
            }
            let pasteSucceeded = targetIsFrontmost() && MainActorHangTrace.shared.withActive(
                flow: .autoPaste,
                step: .sendPasteCommand,
                { self.sendPasteCommand(canPost: targetIsFrontmost) }
            )
            if targetNotFrontmost {
                keepClipboardSnapshotForNextRecording(transcriptChangeCount: transcriptChangeCount,
                                                      settings: settings)
                self.reportPasteOutcome(.targetNotFrontmost, attempt: attempt)
                return .noFocusedField
            }
            if !pasteSucceeded {
                // `sendPasteCommand` returns false for five different reasons and
                // reports none of them back. Re-test the three cheap ones so a
                // healthy app is not filed as a defect: the user can revoke the
                // accessibility permission or move focus during the awaits
                // above, and the onboarding gate is a deliberate refusal. Only
                // what is left — a CGEvent that could not be built or posted —
                // is `command_failed`.
                let failureOutcome: PasteOutcome
                if TextDeliveryGate.isSuppressed {
                    failureOutcome = .suppressed
                } else if !AXIsProcessTrusted() {
                    failureOutcome = .noAccessibilityPermission
                } else if !MainActorHangTrace.shared.withActive(
                    flow: .autoPaste,
                    step: .inspectFocusedElement,
                    { self.canPasteIntoFocusedElement() }
                ) {
                    failureOutcome = .noFocusedField
                } else {
                    failureOutcome = .commandFailed
                }
                // Restore only for the onboarding gate, which withholds the text on
                // purpose like a secure field. Every other failure pasted nothing: the
                // dialog stays open and the transcript is left on the clipboard for a
                // manual Cmd+V, so a restore would only overwrite it (#1034).
                if failureOutcome.withholdsTextOnPurpose {
                    scheduleClipboardRestoration(settings: settings,
                                                 transcriptChangeCount: transcriptChangeCount)
                } else {
                    keepClipboardSnapshotForNextRecording(transcriptChangeCount: transcriptChangeCount,
                                                          settings: settings)
                }
                self.reportPasteOutcome(failureOutcome, attempt: attempt)
                return .failed(NSError(domain: "AccessibilityHelper",
                                       code: -1,
                                       userInfo: [NSLocalizedDescriptionKey: "accessibility.error.paste.commandFailed".localized]))
            }

            // Skip clipboard restoration for remote desktop apps — the remote session may need
            // the clipboard content available for subsequent manual pastes
            scheduleClipboardRestoration(settings: isRemoteDesktop ? nil : settings,
                                         transcriptChangeCount: transcriptChangeCount)

            logger.info("✅ Successfully auto-pasted into focused input (async)")
            self.reportPasteOutcome(.success, attempt: attempt)
            return .success
        }

        // Store the task so it can be cancelled if needed
        currentPasteTask = task

        // Await and return the result
        return await task.value
    }

    // MARK: - Paste Target Readiness (#994)

    /// Extra time for a target that is not frontmost when its settle ends, before
    /// the paste is refused (#2716).
    static let lateActivationBoundMs: UInt64 = 500

    /// How long the readiness wait took, and whether the target became ready
    /// before the upper bound ran out.
    struct PasteTargetWait {
        let ready: Bool
        let waitedMs: Int
    }

    /// Polls `isReady` every `pollIntervalMs` until it returns true or
    /// `upperBoundMs` has passed, whichever comes first. `isReady` gets the time
    /// left before the bound, so a slow probe cannot run past it. A cancelled task
    /// stops waiting at once; the caller checks `Task.isCancelled` after this returns.
    @MainActor
    static func waitForPasteTargetReady(upperBoundMs: UInt64,
                                        pollIntervalMs: UInt64 = 15,
                                        isReady: (_ remaining: Duration) -> Bool) async -> PasteTargetWait {
        let clock = ContinuousClock()
        let start = clock.now
        let deadline = start.advanced(by: .milliseconds(Int64(upperBoundMs)))
        func elapsedMs() -> Int {
            let elapsed = start.duration(to: clock.now).components
            return Int(elapsed.seconds * 1_000 + elapsed.attoseconds / 1_000_000_000_000_000)
        }
        while true {
            let remaining = clock.now.duration(to: deadline)
            if remaining <= .zero || Task.isCancelled {
                return PasteTargetWait(ready: false, waitedMs: elapsedMs())
            }
            if isReady(remaining) {
                return PasteTargetWait(ready: true, waitedMs: elapsedMs())
            }
            let left = clock.now.duration(to: deadline)
            if left <= .zero || Task.isCancelled {
                return PasteTargetWait(ready: false, waitedMs: elapsedMs())
            }
            try? await Task.sleep(for: min(.milliseconds(Int64(pollIntervalMs)), left))
        }
    }

    /// True when the app with `pid` is frontmost and Accessibility reports a
    /// focused element inside it. The AX read times out after at most 50 ms, and
    /// never after `timeout`, so a hung target cannot stretch the settle past
    /// its old fixed value.
    func isPasteTargetReady(pid: pid_t, element: AXUIElement, timeout: Duration) -> Bool {
        guard frontmostPID() == pid else {
            return false
        }
        let parts = min(timeout, .milliseconds(50)).components
        let seconds = Double(parts.seconds) + Double(parts.attoseconds) / 1e18
        AXUIElementSetMessagingTimeout(element, Float(seconds))
        var focused: CFTypeRef?
        let result = AXUIElementCopyAttributeValue(element,
                                                   kAXFocusedUIElementAttribute as CFString,
                                                   &focused)
        return result == .success && AXCast.element(focused) != nil
    }

    // MARK: - PID-Reuse Defense

    /// Resolve a captured target PID to a running app, rejecting it when the resolved
    /// app's bundle ID does not match the one captured at record-start.
    ///
    /// macOS recycles PIDs: if the captured target quits between record-start and the
    /// paste, its PID may already belong to a DIFFERENT app. `NSRunningApplication`
    /// then resolves successfully but to the wrong process, which would leak the
    /// transcript. Validating the bundle ID closes that window. When the expected
    /// bundle ID is unknown (nil) we fall back to PID-existence only, preserving the
    /// previous behaviour.
    ///
    /// - Parameters:
    ///   - pid: PID captured for the paste target at record-start (nil if none).
    ///   - expectedBundleID: Bundle ID captured for that target at record-start.
    /// - Returns: The accepted app and diagnostic evidence from the same lookup.
    private func resolveCapturedTarget(pid: pid_t?, expectedBundleID: String?) -> TargetResolution {
        guard let pid else {
            return TargetResolution(acceptedApplication: nil,
                                    outcome: .notAttempted,
                                    resolvedBundleID: nil)
        }
        guard let resolved = NSRunningApplication(processIdentifier: pid) else {
            return TargetResolution(acceptedApplication: nil,
                                    outcome: .processNotFound,
                                    resolvedBundleID: nil)
        }
        let resolvedBundleID = resolved.bundleIdentifier
        let outcome = TargetResolutionOutcome.classify(
            capturedPIDExists: true,
            resolvedApplicationExists: true,
            expectedBundleID: expectedBundleID,
            resolvedBundleID: resolvedBundleID
        )
        // Reject whenever we have a concrete expectation and the resolved app does
        // NOT match it — including the case where the resolved app has NO bundle ID
        // (e.g. PID reused by a bundle-less command-line tool, daemon, or helper).
        // Only a nil expected bundle ID falls through to the legacy PID-existence
        // behaviour, so we never break paste for callers that captured no expectation.
        if !outcome.allowsPasteTarget {
            logger.warning("⚠️ Captured paste target identity did not match — likely PID reuse. Treating target as lost.")
        }
        return TargetResolution(
            acceptedApplication: outcome.allowsPasteTarget ? resolved : nil,
            outcome: outcome,
            resolvedBundleID: resolvedBundleID
        )
    }

    /// One target lookup and the evidence derived from that exact result.
    private struct TargetResolution {
        let acceptedApplication: NSRunningApplication?
        let outcome: TargetResolutionOutcome
        let resolvedBundleID: String?
    }
}
