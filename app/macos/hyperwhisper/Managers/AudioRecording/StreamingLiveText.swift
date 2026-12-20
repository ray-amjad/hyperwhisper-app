//
//  StreamingLiveText.swift
//  hyperwhisper
//
//  DEDICATED HIGH-FREQUENCY PREVIEW TEXT OBJECT
//  Isolates the rapidly-updating streamed AI post-processing preview text from
//  AppState so the main app view tree is not invalidated on every delta.
//
//  **The Problem (HYPERWHISPER-F7):**
//  `AppState.streamingText` used to be `@Published` directly on `AppState`. Deltas
//  arrive several times per second, each replacing the string wholesale. Because
//  SwiftUI's `@EnvironmentObject` dependency tracking is coarse-grained (any
//  `@Published` change on the object invalidates every view holding that object),
//  every delta forced a full re-evaluation of the main window's view graph. Under
//  memory pressure this surfaced as multi-second main thread "App Hang"s (Sentry
//  HYPERWHISPER-F7).
//
//  **The Solution:**
//  Same pattern as `AudioRecordingManager.liveMetrics` (30 FPS audioLevel /
//  recordingDuration) — the high-frequency value lives in its own
//  `ObservableObject` so only the views that need it observe it directly.
//  `AppState.streamingText` remains available as a computed passthrough, but it no
//  longer republishes through `AppState`'s `objectWillChange`.
//
//  **Usage:**
//  - Inject via `.environmentObject(appState.liveStreamingText)`
//  - Only RecordingDialog should observe this directly
//

import Foundation
import Combine

/// Dedicated object for the high-frequency post-processing preview text.
/// Isolated from `AppState` so main app views don't invalidate on every delta.
@MainActor
final class StreamingLiveText: ObservableObject {

    /// Latest streamed post-processing text. Updated multiple times per second
    /// while AI post-processing streams its reply.
    @Published var text: String = ""
}
