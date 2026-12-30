//
//  SimpleRecorder.swift
//  hyperwhisper
//
//  Simplified audio recorder using AVAudioRecorder instead of AVAudioEngine.
//  Records directly at Whisper-optimized format (16kHz mono) without real-time conversion.
//

import Foundation
import AVFoundation
import CoreAudio
import Atomics

/// How a `SimpleRecorder.startRecording(to:)` attempt ended.
///
/// A start can now finish in three ways, not two: it can succeed, it can fail (throw),
/// or it can be **superseded** — a newer start, or a stop, took ownership of the
/// recorder while this attempt was suspended inside CoreAudio.
///
/// Supersede is neither success nor failure and must not be reported as either. A
/// superseded attempt installed nothing and already discarded its own recorder and WAV,
/// so a caller that treats it as success shows a live recording UI over a dead recorder,
/// and a caller that treats it as failure runs its cleanup over the *winning* attempt's
/// files. Returning it explicitly is what stops both.
///
/// Declared at file scope rather than nested in `SimpleRecorder`, because that type is
/// `@MainActor` and nesting would make this enum main-actor isolated for no reason.
enum RecorderStartOutcome: Sendable {
    /// The recorder is live and installed; `isRecording` is true.
    case started
    /// A newer start (or a stop) owns the recorder. Nothing was installed, and this
    /// attempt has already stopped its instance and deleted its own WAV.
    case superseded
}

/// How a `SimpleRecorder.stopRecording()` ended (#1359).
///
/// File scope for the same reason as `RecorderStartOutcome`.
enum RecorderStopOutcome: Sendable {
    /// `stop()` returned, so the file is finalised and safe to read. Also what a
    /// stop with no installed recorder reports.
    case stopped
    /// `stop()` did not return within `SimpleRecorder.recorderStopTimeout`,
    /// because a meter read ahead of it on the meter queue (or `stop()` itself) is
    /// stuck on the AudioQueue lock. The file was never finalised: do not read it.
    /// The stop still runs when the lock frees, so the microphone is released then.
    case timedOut
}

/// Simple audio recorder using AVAudioRecorder
///
/// **Why This Exists:**
/// The previous AVAudioEngine-based approach required real-time format conversion
/// from hardware format (48kHz stereo) to Whisper format (16kHz mono) inside a tap callback.
/// This was fragile and caused static/silence issues.
///
/// **How It Works:**
/// AVAudioRecorder handles all buffer management internally and can record
/// directly at 16kHz mono, eliminating the need for real-time conversion.
///
/// **Audio Level Monitoring:**
/// Uses built-in metering (averagePower) instead of custom RMS calculation.
/// The dB values (-60 to 0) are normalized to 0.0-1.0 for UI binding.
@MainActor
class SimpleRecorder: NSObject, ObservableObject {

    // MARK: - Properties

    /// The live recorder: an `AVAudioRecorder` on the macOS default input, or a
    /// `DeviceAudioRecorder` on the microphone chosen in HyperWhisper (see
    /// `makeLiveRecorder(url:settings:route:)`).
    private var recorder: (any LiveAudioRecording)?

    /// Task for periodic meter updates
    private var meterUpdateTask: Task<Void, Never>?

    /// Monotonic ticket that invalidates an in-flight `startRecording(to:)`.
    ///
    /// `startRecording(to:)` now suspends while CoreAudio brings the recorder up
    /// (see the doc comment on `makeLiveRecorder(url:settings:)`).
    /// `startRecording(to:)`, `stopRecording()` and `cancelPendingStart()` all bump
    /// this counter, so an attempt whose ticket no longer matches knows it was
    /// superseded, must throw its instance away instead of installing it, and must
    /// report `.superseded` to its caller. Only ever touched on the main actor.
    ///
    /// A ticket only ever tells the *loser* it lost. It says nothing to the winner about
    /// what the winner is about to overwrite — which is why the install path in
    /// `startRecording(to:)` also has to retire whatever recorder is already there.
    ///
    /// This is the one place in the audio stack where a monotonic ticket is the
    /// right tool: the losing attempt has to be told it lost *after* the fact,
    /// while holding a live object it must dispose of itself. Where a superseded
    /// operation merely has to stop, use `Task` cancellation instead.
    private var startGeneration: Int = 0

    /// How many `startRecording(to:)` calls are currently suspended inside
    /// `makeLiveRecorder(url:settings:)`.
    ///
    /// A counter rather than a `Bool` because two starts can overlap: the first to
    /// resume must not clear a flag the second is still relying on. Only read by
    /// `cancelPendingStart()`, so that it can report truthfully whether it invalidated
    /// anything instead of bumping the ticket unconditionally. Only ever touched on the
    /// main actor, and only outside the `await`.
    private var startsInFlight: Int = 0

    /// Dedicated **serial** queue for the blocking CoreAudio calls in
    /// `makeLiveRecorder(url:settings:)`.
    ///
    /// Serial, not concurrent, and not `Task.detached`: two overlapping recording
    /// starts must never be inside `AVAudioRecorder.record()` on the HAL at the
    /// same time — that is the state the daemon handles worst.
    ///
    /// ACTOR ISOLATION: `nonisolated(unsafe)` so the `nonisolated static` helper
    /// can reach it without hopping to the main actor. `DispatchQueue` is itself
    /// thread-safe and the queue is assigned once and never mutated, so escaping
    /// isolation here is safe. Same rationale as `deviceListenerQueue` in
    /// `AudioDeviceManager`.
    nonisolated(unsafe) private static let recorderStartQueue = DispatchQueue(
        label: "com.hyperwhisper.audio.recorder-start",
        qos: .userInitiated
    )

    /// How long a start waits for CoreAudio before it fails with
    /// `AudioError.audioSystemNotResponding`.
    ///
    /// A healthy start takes ~100 ms. The HYPERWHISPER-F7 route-change stalls ran to
    /// ~10 s, and a wedged `coreaudiod` has blocked one for minutes. Past a few
    /// seconds the user is better served by an error and a retry than by a shortcut
    /// that looks dead.
    nonisolated static let recorderStartTimeout: DispatchTimeInterval = .seconds(5)

    /// Bounds the wait on `recorderStartQueue`. Static because the queue is: an
    /// abandoned start blocks every `SimpleRecorder` behind it.
    nonisolated private static let recorderStartGate = RecorderStartGate(
        queue: recorderStartQueue,
        timeout: recorderStartTimeout
    )

    /// Current audio level (0.0 to 1.0) for UI visualization
    @Published var audioLevel: Float = 0

    /// Whether recording is currently active
    @Published var isRecording: Bool = false

    /// Called on the main actor when the installed recorder stops capturing on its
    /// own: a `DeviceAudioRecorder` whose device went away and that could not reopen
    /// the chosen microphone or the macOS default. The owner ends the recording
    /// through its error path; the file holds what was captured until then.
    var onCaptureLost: (() -> Void)?

    /// Called on the main actor with each meter tick's PEAK level in dBFS, for the
    /// live "mic hears nothing" warning (#2411). Only reads of the recorder that is
    /// still installed are delivered, like `audioLevel`.
    var onInputPeakDbfs: ((Float) -> Void)?

    // MARK: - Recording Settings

    /// Whisper-optimized recording format
    /// - 16kHz sample rate (Whisper's native format)
    /// - Mono (single channel)
    /// - 16-bit integer PCM
    /// - Little-endian, interleaved
    private let recordSettings: [String: Any] = [
        AVFormatIDKey: Int(kAudioFormatLinearPCM),
        AVSampleRateKey: 16000.0,
        AVNumberOfChannelsKey: 1,
        AVLinearPCMBitDepthKey: 16,
        AVLinearPCMIsFloatKey: false,
        AVLinearPCMIsBigEndianKey: false,
        AVLinearPCMIsNonInterleaved: false
    ]

    // MARK: - Audio Level Normalization

    /// Minimum dB value for normalization (silence threshold)
    nonisolated static let minDb: Float = -60.0

    /// Maximum dB value for normalization (full scale)
    nonisolated static let maxDb: Float = 0.0

    // MARK: - Meter Read (off the main actor)

    /// Reads one normalized (0-1) level from a recorder. Runs on `meterQueue`,
    /// never on the main thread.
    typealias MeterReader = @Sendable (any LiveAudioRecording) -> Float

    /// The production meter read: `readNormalizedLevel` over -60...0 dB.
    nonisolated static let defaultMeterReader: MeterReader = { recorder in
        SimpleRecorder.readNormalizedLevel(recorder, minDb: SimpleRecorder.minDb, maxDb: SimpleRecorder.maxDb)
    }

    /// The meter read. Test seam: a test swaps in a fake to see which thread it
    /// runs on and how many reads are in flight. Production never changes it.
    var meterReader: MeterReader = SimpleRecorder.defaultMeterReader
    nonisolated static let defaultMeterDeadline = DeadlineGate.after(.seconds(2))
    var meterDeadline = SimpleRecorder.defaultMeterDeadline
    var onMeterStall: @Sendable () -> Void = { SentryService.recordMeterStall() }

    /// Reads the peak level in dBFS. Runs on `meterQueue` straight after
    /// `meterReader`, whose `updateMeters()` refreshed it (#2411).
    typealias PeakReader = @Sendable (any LiveAudioRecording) -> Float

    /// The production peak read: the recorder's `peakPower(forChannel: 0)`.
    nonisolated static let defaultPeakReader: PeakReader = { recorder in
        recorder.peakPower(forChannel: 0)
    }

    /// The peak read. Test seam, like `meterReader`. Production never changes it.
    var peakReader: PeakReader = SimpleRecorder.defaultPeakReader

    /// Dedicated **serial** queue for the meter read (`updateMeters` + `averagePower`)
    /// (Sentry HYPERWHISPER-KB). Not `recorderStartQueue`: a meter read stuck on
    /// the AudioQueue lock must never hold up the next recording start.
    private let meterQueue = DispatchQueue(
        label: "com.hyperwhisper.simplerecorder.meter",
        qos: .userInitiated
    )

    /// True while a read is queued or running on `meterQueue`. A tick that finds
    /// it set is skipped, so a stuck AudioQueue lock costs one frozen meter bar,
    /// not a pile of blocked reads. Deliberately not cleared by a stop: a stuck
    /// read is still stuck, and the next recording must not stack a second one
    /// behind it. Only touched on the main actor.
    private(set) var meterReadInFlight = false

    // MARK: - Stop (off the main actor, behind the meter read)

    /// Stops one recorder. Runs on `meterQueue`, never on the main thread.
    typealias RecorderStopper = @Sendable (any LiveAudioRecording) -> Void

    /// The production stop. `delegate` is never assigned by this class; clearing
    /// it is belt and braces against a late callback into a retired recorder.
    nonisolated static let defaultRecorderStopper: RecorderStopper = { recorder in
        (recorder as? AVAudioRecorder)?.delegate = nil
        recorder.stop()
    }

    /// The stop. Test seam, like `meterReader`: a test swaps in a fake to see
    /// when, and on which thread, the stop runs. Production never changes it.
    var recorderStopper: RecorderStopper = SimpleRecorder.defaultRecorderStopper

    /// How long `stopRecording()` waits for `stop()` to run and return before it
    /// reports `.timedOut` (#1359, Ray 2026-10-07: at most 5 s). A healthy stop
    /// waits behind at most one ~1 ms meter read; the HYPERWHISPER-KB lock stall
    /// ran to 10 s.
    nonisolated static let recorderStopTimeout: DispatchTimeInterval = .seconds(5)

    // A late stop can return on the meter queue before the main actor
    // resumes from the deadline. The flag covers either ordering.
    @MainActor
    final class StopTimeoutHistory {
        private var pending: [() -> Bool] = []
        private var lastTimeout: UInt64?
        private var count = 0

        func record(returned: @escaping () -> Bool, now: UInt64) -> [String: Any] {
            pending.removeAll { $0() }
            let previous = pending.count
            let elapsed = lastTimeout.map { Int((now - $0) / 1_000_000) } ?? -1
            lastTimeout = now
            count += 1
            if !returned() { pending.append(returned) }
            return [
                "prior_stop_still_pending": previous > 0,
                "pending_stops": pending.count,
                "ms_since_last_stop_timeout": elapsed,
                "stop_timeouts_this_launch": count
            ]
        }
    }

    private static let stopHistory = StopTimeoutHistory()
    private var lastMeterReadStart: UInt64?
    private(set) var stopTimeoutMetadata: [String: Any] = [:]
    private var inputRoute = InputRoute()

    private struct InputRoute: Sendable {
        var transport = "unknown"
        var sampleRate = 0.0
        var channels: UInt32 = 0
    }

    /// Never ask a possibly wedged CoreAudio daemon for diagnostics at stop.
    private func snapshotInputRoute(deviceID: AudioDeviceID?, generation: Int) {
        inputRoute = InputRoute()
        guard AppLogger.isErrorLoggingEnabled else { return }
        Task { [weak self] in
            let route = await offMainActor {
                guard let id = deviceID ?? CoreAudioDeviceHelper.getSystemDefaultInputDeviceID() else {
                    return InputRoute()
                }
                let format = CoreAudioDeviceHelper.copyInputStreamFormat(for: id)
                let transport = CoreAudioDeviceHelper.transportTypeString(for: id) ?? "unknown"
                return InputRoute(
                    transport: transport.hasPrefix("unknown") ? "unknown" : transport,
                    sampleRate: format?.sampleRate ?? 0, channels: format?.channels ?? 0
                )
            }
            guard let self, self.startGeneration == generation else { return }
            self.inputRoute = route
        }
    }

    /// The deadline `stopRecording()` uses. Test seam, so a test fires it by hand
    /// instead of racing a wall-clock timer on a loaded CI runner (#1866).
    /// Production never changes it.
    var stopDeadline: DeadlineGate.Deadline = DeadlineGate.after(SimpleRecorder.recorderStopTimeout)

    /// Test seam: put `recorder` in the installed slot without starting it, the
    /// meter loop, or `isRecording`, so a test can reach the publish guards in
    /// `finishMeterRead`. Production never calls it.
    func installRecorderForTesting(_ recorder: any LiveAudioRecording) {
        self.recorder = recorder
    }

    deinit {
        meterUpdateTask?.cancel()
    }

    // MARK: - Recording Control

    /// Build a live `AVAudioRecorder` off the main actor and hand it back.
    ///
    /// **Why this exists (Sentry HYPERWHISPER-F7, "App hanging for at least
    /// 10000 ms"):** `AVAudioRecorder.record()` — and the `AVAudioRecorder(url:
    /// settings:)` init that precedes it — are synchronous CoreAudio calls that
    /// block in `mach_msg` waiting on the `coreaudiod` daemon. During an audio
    /// route change or wake-from-sleep that wait ran to 10086 ms of a 10287 ms
    /// `Recording Start` transaction, and because `SimpleRecorder` is
    /// `@MainActor` the whole app was frozen for it.
    ///
    /// **Why `nonisolated` alone is not enough:** a `nonisolated` method called
    /// from `@MainActor` code still runs synchronously on the caller's thread.
    /// The `DispatchQueue.async` hop underneath the continuation is what actually
    /// gets this work off the main thread; `nonisolated` only makes that hop legal
    /// without an actor round-trip.
    ///
    /// **Why a continuation over a dedicated serial queue, not `Task.detached`:**
    /// `AVAudioRecorder` is not `Sendable`, so it cannot be returned from a
    /// detached task. A checked continuation can carry it because
    /// `resume(returning:)` takes its value as `sending`, not `Sendable` — a
    /// one-shot transfer, which is exactly what this is. The queue is serial so
    /// two overlapping starts cannot be inside `record()` on the HAL at once.
    /// Continuation-over-a-queue precedent: `SilenceTrimmer.writeAudioFile(samples:to:)`.
    ///
    /// **Continuation safety:** two paths can now resume — the queue block and the
    /// deadline. `RecorderStartGate` guards them so exactly one does.
    ///
    /// **Delegate note:** `SimpleRecorder` never assigns an
    /// `AVAudioRecorderDelegate` (it only clears it on stop), so the usual
    /// "a recorder created on a thread without a run loop never delivers its
    /// delegate callbacks" hazard does not apply. Do not add a run loop here.
    ///
    /// **What did NOT move off the main actor:** the `recorder` state, the
    /// `@Published` `isRecording` and `audioLevel` writes, the
    /// `startMeterUpdates()` loop, and the bookkeeping half of `stopRecording()`.
    /// The meter read itself (`updateMeters` + `averagePower`) DID move, to
    /// `meterQueue` — see `requestMeterRead(from:)` (Sentry HYPERWHISPER-KB) —
    /// and so did the live recorder's `stop()`, behind it on the same queue —
    /// see `stopOnMeterQueue(_:on:deadline:using:lateReturn:)` (#1359). Resuming the
    /// continuation establishes the happens-before edge for each handoff, which
    /// is why no `@unchecked Sendable` conformance is needed anywhere.
    ///
    /// **Throws:** `AudioError.recordingFailed` if the recorder cannot be created
    /// or `record()` returns false. A failed instance is simply never handed back.
    ///
    /// **The `record()`-returned-false branch deletes its own file, and has to.**
    /// `AVAudioRecorder(url:settings:)` creates the file at `url` before `record()` is
    /// ever called, so a `record()` failure leaves a header-only `.incomplete_*.wav` on
    /// disk. Cleaning up here rather than at the call site is the only place that works
    /// for every exit: this function throws away the only reference to the instance, so
    /// no caller can call `deleteRecording()` on it afterwards. The caller's
    /// `cleanupFailedStartArtifacts()` does not cover it either — on a superseded
    /// attempt the caller deliberately runs no cleanup at all, and that exit is how a
    /// header-only WAV reached `synthesizeStubSessionsForUnclaimedWAVs`, which has no
    /// minimum-size filter, and became a phantom History entry on the next launch.
    ///
    /// **The wait is bounded.** `recorderStartGate` gives up after
    /// `recorderStartTimeout` and throws `RecorderStartGate.Failure`. A
    /// recorder that comes up after that is stopped and deleted on the queue by
    /// `discardSupersededRecorder`, exactly like a superseded one.
    ///
    /// **Pinned microphone.** With devices in `route`, the recorder is a
    /// `DeviceAudioRecorder` that opens them directly, in order, leaving the macOS
    /// default input alone. If none can be opened, the same job falls back to the
    /// `AVAudioRecorder` below on the default input, so a flaky device costs the user
    /// their choice for one recording, not the recording — unless the route was pinned
    /// to skip a virtual default (#2408): then it throws the usual start failure rather
    /// than silently record BlackHole. `DeviceAudioRecorder.record()` leaves no file
    /// behind when it fails, so the fallback starts on a clean URL.
    nonisolated private static func makeLiveRecorder(
        url: URL,
        settings: [String: Any],
        route: MicrophoneCaptureRoute
    ) async throws -> any LiveAudioRecording {
        // Written and read only on the start queue, including on a late throw.
        enum RecorderKind: String { case device, avaudiorecorder }
        var kind = RecorderKind.device
        return try await recorderStartGate.run({ () throws -> any LiveAudioRecording in
            let avoidsVirtualDefault = route.avoidsVirtualDefault
            for inputDeviceID in route.deviceIDs {
                let deviceRecorder = DeviceAudioRecorder(
                    deviceID: inputDeviceID,
                    url: url,
                    fallbackInputDeviceIDs: {
                        MicrophoneCaptureRouting.fallbackInputDeviceIDs(avoidingVirtualDefault: avoidsVirtualDefault)
                    }
                )
                deviceRecorder.isMeteringEnabled = true
                if deviceRecorder.record() {
                    AppLogger.audio.info("Recording from the pinned microphone (device \(inputDeviceID, privacy: .public))")
                    return deviceRecorder
                }
                AppLogger.audio.error("Pinned microphone could not be opened (device \(inputDeviceID, privacy: .public))")
            }
            guard route.fallsBackToSystemDefault else {
                AppLogger.audio.error("No non-virtual microphone could be opened - not falling back to the virtual macOS default input")
                SentryService.addBreadcrumb(
                    message: "Pinned microphones failed to open; virtual default input not used",
                    category: "audio.recording",
                    level: .warning
                )
                throw AudioError.recordingFailed(reason: "Failed to start recording")
            }
            if !route.deviceIDs.isEmpty {
                AppLogger.audio.error("Chosen microphone could not be opened - recording from the macOS default input instead")
                SentryService.addBreadcrumb(
                    message: "Chosen microphone failed to open; fell back to the default input",
                    category: "audio.recording",
                    level: .warning
                )
            }

            kind = .avaudiorecorder
            let newRecorder: AVAudioRecorder
            do {
                newRecorder = try AVAudioRecorder(url: url, settings: settings)
            } catch {
                AppLogger.audio.error("Failed to create AVAudioRecorder, code=\((error as NSError).code)")
                throw AudioError.recordingFailed(reason: error.localizedDescription)
            }

            newRecorder.isMeteringEnabled = true

            guard newRecorder.record() else {
                AppLogger.audio.error("AVAudioRecorder.record() returned false")
                // The init above already created the file. This is the last point at
                // which anything holds a reference to the instance, so it is the last
                // point at which the header-only WAV can be removed — see the
                // `record()`-returned-false note in this function's doc comment.
                if !newRecorder.deleteRecording() {
                    AppLogger.audio.warning("Could not delete the header-only WAV of a failed AVAudioRecorder start: \(url.lastPathComponent, privacy: .public)")
                }
                throw AudioError.recordingFailed(reason: "Failed to start recording")
            }

            return newRecorder
        }, discardLate: { (lateRecorder: any LiveAudioRecording) in
            SimpleRecorder.discardSupersededRecorder(lateRecorder)
        }, lateReturn: { blockedMs in
            AppLogger.audio.notice("recorder_start.late_return blocked_ms=\(blockedMs, privacy: .public) recorder_kind=\(kind.rawValue, privacy: .public)")
        }, timeoutError: { $0 })
    }

    /// Stop and release a recorder that came back from `makeLiveRecorder` after
    /// its start was superseded.
    ///
    /// Runs on `recorderStartQueue` because `stop()` is another blocking HAL call,
    /// and the whole point of this change is that those do not happen on the main
    /// thread. The deferred release mirrors `stopRecording()`: dropping an
    /// `AVAudioRecorder` immediately after `stop()` can race with AudioQueue
    /// callbacks that are still draining.
    ///
    /// `deleteRecording()` removes this attempt's own `.incomplete_<uuid>.wav`.
    /// The URL is unique per attempt, so this can never touch the winning
    /// attempt's file; leaving it behind would hand `CrashRecoveryManager` an
    /// unclaimed near-empty WAV to synthesize a stub session for.
    nonisolated private static func discardSupersededRecorder(_ recorder: any LiveAudioRecording) {
        SimpleRecorder.recorderStartQueue.async {
            (recorder as? AVAudioRecorder)?.delegate = nil
            recorder.stop()
            if !recorder.deleteRecording() {
                AppLogger.audio.warning("Failed to delete the WAV of a superseded AVAudioRecorder start")
            }
            SimpleRecorder.recorderStartQueue.asyncAfter(deadline: .now() + .milliseconds(300)) {
                withExtendedLifetime(recorder) {}
            }
        }
    }

    /// Start recording to the specified URL
    ///
    /// **What This Does:**
    /// 1. Creates AVAudioRecorder with Whisper-optimized settings
    /// 2. Enables metering for audio level visualization
    /// 3. Starts recording
    /// 4. Begins periodic meter updates (30 FPS)
    ///
    /// Steps 1-3 happen off the main actor (see `makeLiveRecorder(url:settings:)`
    /// for why — Sentry HYPERWHISPER-F7). Everything this method touches on
    /// `self`, including both `@Published` properties, still happens on the main
    /// actor: before the `await` for the teardown bookkeeping, after it for the
    /// install.
    ///
    /// **Re-entrancy:** the `await` is a suspension point that did not exist when
    /// this method was synchronous, so a second `startRecording(to:)` — from a
    /// double-tapped hotkey, or from a push-to-talk release that re-enters
    /// `toggleRecordingWithTranscription` while `isRecording` is still false —
    /// can now land in the middle of a start. Without the `startGeneration`
    /// ticket that interleaving leaks a live, running, invisible recorder holding
    /// the user's microphone: the second start overwrites `recorder` while the
    /// first instance is still running, and nothing can ever stop it again.
    ///
    /// A superseded attempt stops and deletes its own instance and reports
    /// `.superseded`. It does not throw, because the winning attempt owns the
    /// state now: throwing would send the caller down
    /// `handleRecordingStartFailure` → `cleanupFailedStartArtifacts()`, whose
    /// business is deleting the `.incomplete_*.wav` of a start that failed — not the
    /// one a winner is actively recording into. It does not return `.started` either: the
    /// caller would show a live recording UI, run a duration timer and persist a
    /// Core Data session over a recorder that does not exist.
    ///
    /// The same reasoning covers a failure that arrives after the attempt was
    /// superseded — `makeLiveRecorder` throwing is the loser's problem, not the
    /// winner's, so it is logged and reported as `.superseded` rather than
    /// rethrown into the winner's cleanup.
    ///
    /// **The ticket runs both ways.** It stops a *stale* attempt installing over a
    /// newer one, and — because a ticket only ever tells the loser it lost — the
    /// install below also has to cope with a recorder that is already live. That
    /// happens whenever a start completes while an earlier start is still recording:
    /// the newer attempt holds the highest ticket, so it legitimately wins, but
    /// assigning straight over `recorder` would drop the last strong reference to a
    /// *running* `AVAudioRecorder` and deallocate it inline on the main actor,
    /// mid-record, with none of the meter-queue stop and 300 ms AudioQueue-drain
    /// discipline the rest of this file insists on — and would leave the displaced
    /// recorder's `meterUpdateTask` running against it. `retireActiveRecorder()` is
    /// therefore run first, so there is exactly one path by which a live recorder is
    /// ever torn down.
    ///
    /// **Parameters:**
    /// - `url`: Where to save the WAV file
    /// - `route`: The microphones to open directly, in order, and whether the macOS
    ///   default input may be the last resort (`.systemDefault`: record from it).
    ///   Resolve it with `MicrophoneCaptureRouting.captureRoute(preferredUID:)`.
    ///
    /// **Returns:**
    /// - `.started` when the recorder is live and installed
    /// - `.superseded` when a newer start took over; nothing was installed
    ///
    /// **Throws:**
    /// - AudioError.recordingFailed if recorder cannot start
    /// - RecorderStartGate.Failure if CoreAudio did not start it within
    ///   `recorderStartTimeout`, or an earlier start is still stuck there
    func startRecording(to url: URL, route: MicrophoneCaptureRoute = .systemDefault) async throws -> RecorderStartOutcome {
        // A start that already timed out is still blocked on the serial queue, so
        // this one would only wait behind it. Fail now, with the same message.
        if let failure = SimpleRecorder.recorderStartGate.failureIfBlocked() {
            AppLogger.audio.error("Recorder start refused: an earlier start is still blocked in CoreAudio")
            throw failure
        }

        // Take a ticket for this attempt before suspending. Any stop, any
        // `cancelPendingStart()`, or any later start invalidates it.
        startGeneration &+= 1
        let generation = startGeneration

        // Advertise the suspension window to `cancelPendingStart()`. A counter, not a
        // flag, because two starts can be in flight at once.
        startsInFlight += 1
        defer { startsInFlight -= 1 }

        // Create recorder with Whisper-optimized settings and start it, off the
        // main actor. Throws exactly what the synchronous version threw.
        let startedRecorder: any LiveAudioRecording
        do {
            startedRecorder = try await SimpleRecorder.makeLiveRecorder(
                url: url,
                settings: recordSettings,
                route: route
            )
        } catch {
            // A failure only belongs to the caller if the caller still owns the
            // recorder. Rethrowing a superseded attempt's error would run the
            // winner's start down the failure path and delete the file it is
            // recording into.
            guard generation == startGeneration else {
                AppLogger.audio.warning("Superseded SimpleRecorder start also failed")
                return .superseded
            }
            if let timeout = error as? RecorderStartGate.Timeout {
                throw SimpleRecorder.recorderStartGate.propagated(timeout)
            }
            throw error
        }

        guard generation == startGeneration else {
            AppLogger.audio.warning("SimpleRecorder start was superseded while AVAudioRecorder was starting - discarding the orphaned recorder")
            SimpleRecorder.discardSupersededRecorder(startedRecorder)
            return .superseded
        }

        // WE WON — but winning does not mean the slot is empty. An earlier start may
        // already be live and recording. Tear it down with the same discipline
        // `stopRecording()` uses instead of dropping it on the floor.
        if recorder != nil {
            AppLogger.audio.warning("A new SimpleRecorder start completed while an earlier recorder was still live - retiring the earlier one")
            SentryService.addBreadcrumb(
                message: "Recorder start displaced a live recorder",
                category: "audio.recording",
                level: .warning
            )
            // Nobody reads the displaced recorder's file now, so its stop is not
            // awaited: it only has to land on the meter queue, behind any read.
            if let displaced = retireActiveRecorder() {
                let queue = meterQueue
                let stopper = recorderStopper
                queue.async {
                    SimpleRecorder.stopAndReleaseLater(displaced, on: queue, using: stopper)
                }
            }
        }

        recorder = startedRecorder
        snapshotInputRoute(deviceID: (startedRecorder as? DeviceAudioRecorder)?.deviceID, generation: generation)
        isRecording = true
        startMeterUpdates()
        if let deviceRecorder = startedRecorder as? DeviceAudioRecorder {
            deviceRecorder.setCaptureLostHandler { [weak self, weak deviceRecorder] in
                guard let self, let deviceRecorder else { return }
                Task { @MainActor in
                    // Only the recorder still installed may end the recording.
                    guard let installed = self.recorder, installed === deviceRecorder else { return }
                    self.onCaptureLost?()
                }
            }
        }

        AppLogger.audio.info("SimpleRecorder started recording to: \(url.lastPathComponent, privacy: .public)")
        return .started
    }

    /// Invalidate a `startRecording(to:)` that is currently suspended inside CoreAudio,
    /// without otherwise touching recorder state.
    ///
    /// **Why this exists.** `RecordingLifecycle.stopRecording()` is gated on
    /// `guard isRecording else { return nil }`, and `isRecording` is only set *after*
    /// the start's suspension resolves. So a user-initiated stop that lands inside the
    /// start window — a push-to-talk key released while `AVAudioRecorder.record()` is
    /// still blocked on an unresponsive `coreaudiod`, which is exactly the
    /// HYPERWHISPER-F7 condition — never reaches `stopRecording()` here and never bumps
    /// the ticket. The start would then resume, install a live recorder nothing is
    /// showing and nothing will ever stop, and hold the user's microphone open
    /// indefinitely.
    ///
    /// Bumping the ticket makes that start discard its own instance and report
    /// `.superseded`, which its caller already knows how to unwind. Nothing else is
    /// touched: there is no installed recorder to stop, and `isRecording` /
    /// `audioLevel` are already false / 0.
    ///
    /// - Returns: `true` if a start was in flight and has been invalidated.
    @discardableResult
    func cancelPendingStart() -> Bool {
        guard startsInFlight > 0 else { return false }
        startGeneration &+= 1
        AppLogger.audio.notice("Invalidated \(self.startsInFlight, privacy: .public) in-flight SimpleRecorder start(s) - they will discard their recorders")
        return true
    }

    /// Take whatever is installed in `recorder` out of the slot, and cancel the meter
    /// loop reading from it. The caller stops the returned recorder on `meterQueue`.
    ///
    /// The single teardown path for a *live* recorder, shared by `stopRecording()` and
    /// by the install path of `startRecording(to:)`. It does not call `stop()` itself:
    /// on the main actor that could overlap a meter read of the same recorder on
    /// `meterQueue`, and wait on the same stuck AudioQueue lock (#1359). Both callers
    /// hand the recorder to `stopAndReleaseLater(_:on:using:)` on `meterQueue`, which
    /// also keeps it alive 300 ms past `stop()` while AudioQueue callbacks drain.
    ///
    /// Deliberately does **not** touch `startGeneration`, `isRecording` or `audioLevel`
    /// — those belong to the caller. `stopRecording()` clears them; a start that is
    /// about to install its own recorder must not.
    ///
    /// Deliberately does **not** delete the retired recorder's file. Unlike a superseded
    /// start, which never captured anything and cleans up after itself in
    /// `discardSupersededRecorder(_:)`, a recorder that reached the installed state was
    /// live and may hold real audio. Leaving the WAV lets `CrashRecoveryManager` claim it
    /// as an unfinished recording, which is the non-destructive outcome.
    private func retireActiveRecorder() -> (any LiveAudioRecording)? {
        meterUpdateTask?.cancel()
        meterUpdateTask = nil

        let retired = recorder
        recorder = nil
        return retired
    }

    /// Stop `recorder` on `queue` once every meter read queued ahead of it has
    /// returned, and wait for that until `deadline` fires (#1359).
    ///
    /// **Why the meter queue:** `requestMeterRead(from:)` reads the same recorder on
    /// `meterQueue`. `AVAudioRecorder` is not documented as thread-safe, and a
    /// `stop()` on the main actor during a stuck read waited on the same AudioQueue
    /// lock, which only moved the HYPERWHISPER-KB 10 s hang from mid-recording to the
    /// moment of stop. The queue is serial, so a read and a stop never overlap.
    ///
    /// **Why bounded:** the read ahead of the stop can be stuck for 10 s or more.
    /// `DeadlineGate` stops waiting when `deadline` fires and returns `.timedOut`. The
    /// stop is not cancelled (`.runAnyway`): it runs when the lock frees, so the
    /// microphone is released then. Its file is the caller's to leave alone.
    nonisolated static func stopOnMeterQueue(
        _ recorder: any LiveAudioRecording,
        on queue: DispatchQueue,
        deadline: @escaping DeadlineGate.Deadline,
        using stopper: @escaping RecorderStopper,
        lateReturn: @escaping @Sendable () -> Void = {}
    ) async -> RecorderStopOutcome {
        let gate = DeadlineGate(queue: queue, deadline: deadline, queuedPastDeadline: .runAnyway)
        let outcome = await gate.run({
            SimpleRecorder.stopAndReleaseLater(recorder, on: queue, using: stopper)
        }, discardLate: { _ in
            lateReturn()
            AppLogger.audio.warning("AVAudioRecorder.stop() returned only after its stop had timed out - the microphone is released now")
        })
        switch outcome {
        case .finished:
            return .stopped
        case .timedOut:
            return .timedOut
        }
    }

    /// Stop `recorder`, then keep it alive 300 ms more. Call it only on `queue`.
    ///
    /// Dropping the last strong reference to an `AVAudioRecorder` right after
    /// `stop()` can race AudioQueue callbacks that are still draining. Same
    /// discipline as `discardSupersededRecorder(_:)`. Also used by
    /// `AudioRecordingManager.stopInputLevelPreview()` on its own meter queue.
    nonisolated static func stopAndReleaseLater(
        _ recorder: any LiveAudioRecording,
        on queue: DispatchQueue,
        using stopper: RecorderStopper
    ) {
        stopper(recorder)
        queue.asyncAfter(deadline: .now() + .milliseconds(300)) {
            withExtendedLifetime(recorder) {}
        }
    }

    /// Stop recording
    ///
    /// **What This Does:**
    /// 1. Cancels meter update task
    /// 2. Stops the recorder
    /// 3. Releases recorder instance
    /// 4. Resets audio level to 0
    ///
    /// **Re-entrancy:** bumping `startGeneration` invalidates a `startRecording(to:)`
    /// that is currently suspended inside CoreAudio, so it discards its instance
    /// instead of installing one nobody can see or stop.
    ///
    /// Be precise about what that does and does not protect. This method's only caller —
    /// `RecordingLifecycle.stopRecording()` — is gated on
    /// `guard isRecording else { return nil }`, and `isRecording` is set only *after*
    /// the suspension, so a user-initiated stop landing inside the start window never
    /// reaches this method at all. That window is closed by `cancelPendingStart()`,
    /// which the same caller now invokes from its `guard`'s else branch; the bump here
    /// covers the ordinary stop-a-live-recording case and any future caller that is not
    /// gated on `isRecording`.
    ///
    /// The teardown itself lives in `retireActiveRecorder()` so that the install path of
    /// `startRecording(to:)` uses the identical sequence.
    ///
    /// **Async since #1359.** `stop()` runs on `meterQueue`, after any meter read in
    /// flight, and this method waits for it there instead of on the main thread. The
    /// state above (`startGeneration`, `recorder`, `isRecording`, `audioLevel`) still
    /// changes before the first suspension, so a start or stop that lands during the
    /// wait sees a recorder that is already stopped.
    ///
    /// - Returns: `.stopped` once `stop()` has returned and the file is finalised, or
    ///   `.timedOut` after `recorderStopTimeout` (5 s) with the file NOT finalised. On
    ///   `.timedOut` the caller must not read the file; leave it for
    ///   `CrashRecoveryManager` (Ray, 2026-10-07).
    func stopRecording() async -> RecorderStopOutcome {
        // Invalidate any start that is still suspended in makeLiveRecorder().
        startGeneration &+= 1

        let retired = retireActiveRecorder()

        isRecording = false
        audioLevel = 0

        guard let retired else {
            AppLogger.audio.info("SimpleRecorder stopped recording (no recorder was installed)")
            return .stopped
        }

        let started = DispatchTime.now().uptimeNanoseconds
        let returned = ManagedAtomic<Bool>(false)
        let route = inputRoute
        let meterStart = lastMeterReadStart
        let outcome = await SimpleRecorder.stopOnMeterQueue(
            retired,
            on: meterQueue,
            deadline: stopDeadline,
            using: recorderStopper,
            lateReturn: {
                returned.store(true, ordering: .releasing)
                let elapsed = Int((DispatchTime.now().uptimeNanoseconds - started) / 1_000_000)
                SentryService.recordLateStop(milliseconds: elapsed)
            }
        )
        switch outcome {
        case .stopped:
            AppLogger.audio.info("SimpleRecorder stopped recording")
        case .timedOut:
            let now = DispatchTime.now().uptimeNanoseconds
            var fields = Self.stopHistory.record(returned: { returned.load(ordering: .acquiring) }, now: now)
            fields["meter_read_in_flight"] = meterReadInFlight && meterStart == lastMeterReadStart
            fields["last_meter_read_age_ms"] = meterStart.map { Int((now - $0) / 1_000_000) } ?? -1
            fields["input_transport"] = route.transport
            fields["input_sample_rate"] = route.sampleRate
            fields["input_channels"] = Int(route.channels)
            stopTimeoutMetadata = fields
            AppLogger.audio.error("SimpleRecorder stop timed out: AVAudioRecorder.stop() did not return in time, likely behind a meter read stuck on the AudioQueue lock")
        }
        return outcome
    }

    // MARK: - Audio Level Metering

    /// Start periodic meter updates for UI visualization
    ///
    /// **Update Rate:**
    /// 30 FPS (33ms interval)
    /// Provides smooth visualization without excessive CPU usage
    private func startMeterUpdates() {
        meterUpdateTask = Task {
            while !Task.isCancelled, let recorder {
                requestMeterRead(from: recorder)
                try? await Task.sleep(nanoseconds: 33_000_000) // ~30 FPS
            }
        }
    }

    /// One meter tick: read the level on `meterQueue`, then publish it here.
    ///
    /// **Why off the main actor (Sentry HYPERWHISPER-KB, "App hanging for at
    /// least 10000 ms"):** `updateMeters` takes an AudioQueue lock through XPC.
    /// While CoreAudio holds it (a route change, a busy HAL) the caller waits, and
    /// on the main actor that froze the whole app mid-recording.
    ///
    /// - At most one read is in flight; a tick that finds one pending is skipped.
    /// - The read holds `recorder` strongly, so `retireActiveRecorder()` cannot
    ///   free it mid-read.
    /// - The result is dropped if `stopRecording()` or a new start bumped
    ///   `startGeneration` meanwhile, or if `recorder` is no longer the installed
    ///   one. The level can lag by a frame.
    ///
    /// Internal, not private, so a test can drive a tick without a live recording.
    func requestMeterRead(from recorder: any LiveAudioRecording) {
        guard !meterReadInFlight else { return }
        meterReadInFlight = true
        lastMeterReadStart = DispatchTime.now().uptimeNanoseconds

        let generation = startGeneration
        let recorderID = ObjectIdentifier(recorder)
        let reader = meterReader
        let deadline = meterDeadline
        let onStall = onMeterStall
        let peakRead = self.peakReader
        let queue = meterQueue
        Task { [weak self] in
            let reading = await SimpleRecorder.readLevelAndPeak(
                from: recorder,
                on: queue,
                using: reader,
                peakReader: peakRead,
                deadline: deadline,
                onStall: onStall
            )
            self?.finishMeterRead(
                level: reading.level,
                peakDbfs: reading.peakDbfs,
                recorderID: recorderID,
                generation: generation
            )
        }
    }

    /// `readLevel`, plus the peak read in the same block on `queue`, so both come
    /// from the one `updateMeters()` (#2411).
    nonisolated static func readLevelAndPeak(
        from recorder: any LiveAudioRecording,
        on queue: DispatchQueue,
        using reader: @escaping MeterReader,
        peakReader: @escaping PeakReader,
        deadline: DeadlineGate.Deadline = SimpleRecorder.defaultMeterDeadline,
        onStall: @escaping @Sendable () -> Void = { SentryService.recordMeterStall() }
    ) async -> (level: Float, peakDbfs: Float) {
        // Watch from outside the meter queue. Only the read can resume the
        // caller, even if stop or a new recording lands during the stall.
        let pending = ManagedAtomic<Bool>(true)
        deadline {
            if pending.exchange(false, ordering: .relaxed) { onStall() }
        }
        return await withCheckedContinuation { continuation in
            queue.async {
                let level = reader(recorder)
                let peak = peakReader(recorder)
                pending.store(false, ordering: .relaxed)
                continuation.resume(returning: (level: level, peakDbfs: peak))
            }
        }
    }

    /// Run `reader` on `queue` and hand its result back through a continuation.
    ///
    /// `nonisolated` so the hop needs no main-actor round-trip; the
    /// `DispatchQueue.async` is what moves the blocking call off the main thread.
    /// Same pattern as `discardSupersededRecorder(_:)`. The block captures the
    /// recorder strongly until the read returns.
    nonisolated static func readLevel(
        from recorder: any LiveAudioRecording,
        on queue: DispatchQueue,
        using reader: @escaping MeterReader
    ) async -> Float {
        // Preview shares the watchdog but does not need a peak measurement.
        await readLevelAndPeak(from: recorder, on: queue, using: reader, peakReader: { _ in 0 }).level
    }

    /// Back on the main actor: clear the in-flight flag, and publish the level only
    /// if the recorder that was read is still the live one of the same start.
    private func finishMeterRead(level: Float, peakDbfs: Float, recorderID: ObjectIdentifier, generation: Int) {
        meterReadInFlight = false
        guard generation == startGeneration,
              let recorder,
              ObjectIdentifier(recorder) == recorderID else { return }
        audioLevel = level
        onInputPeakDbfs?(peakDbfs)
    }

    /// Read a recorder's built-in meter and normalize it. Blocking: call it only
    /// on a meter queue, never on the main thread.
    ///
    /// **What This Does:**
    /// 1. Calls `updateMeters` to refresh internal meter state
    /// 2. Gets average power in dB (-160 to 0)
    /// 3. Normalizes to 0.0-1.0 range for UI binding
    ///
    /// **Normalization:**
    /// - Values below `minDb` map to 0.0 (silence)
    /// - Values at `maxDb` map to 1.0 (full scale)
    /// - Linear interpolation between
    nonisolated static func readNormalizedLevel(
        _ recorder: any LiveAudioRecording,
        minDb: Float,
        maxDb: Float
    ) -> Float {
        recorder.updateMeters()
        let power = recorder.averagePower(forChannel: 0)

        if power <= minDb {
            return 0.0
        } else if power >= maxDb {
            return 1.0
        } else {
            return (power - minDb) / (maxDb - minDb)
        }
    }
}
