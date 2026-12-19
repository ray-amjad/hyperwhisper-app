using Microsoft.Data.Sqlite;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.Platform.Abstractions.Audio;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Overlay;
using System.Globalization;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.LocalInference;
using HyperWhisper.LocalApi;
using HyperWhisper.SpeechOutput;
using HyperWhisper.SharedCore;
using HyperWhisper.Diagnostics;
using HyperWhisper.LiveStreaming;
using HyperWhisper.ModelReadiness;
using System.Diagnostics;

[assembly: SupportedOSPlatform("linux")]

// A real Avalonia window needs a real windowing platform, and Avalonia allows one per process, so
// the #1629 render test re-runs this harness under xvfb-run in this mode.
if (args is [ModeEditorEngineSwitchRenderTests.ProbeArgument])
{
    Environment.Exit(await ModeEditorEngineSwitchRenderTests.RunProbeAsync());
}
if (args is [ModeEditorSourceSegmentRenderTests.ProbeArgument])
{
    Environment.Exit(await ModeEditorSourceSegmentRenderTests.RunProbeAsync());
}
if (args is [MediaControlComboRenderTests.ProbeArgument])
{
    Environment.Exit(await MediaControlComboRenderTests.RunProbeAsync());
}
if (args is [BackendPickerPageLeaveRenderTests.ProbeArgument])
{
    Environment.Exit(BackendPickerPageLeaveRenderTests.RunProbe());
}
if (args is [MicrophonePickerRenderTests.ProbeArgument])
{
    Environment.Exit(MicrophonePickerRenderTests.RunProbe());
}
if (args is [BackupErrorRenderTests.ProbeArgument])
{
    Environment.Exit(BackupErrorRenderTests.RunProbe());
}
if (args is [AutoDeleteDaysCommitRenderTests.ProbeArgument])
{
    Environment.Exit(AutoDeleteDaysCommitRenderTests.RunProbe());
}
if (args is [StorageLastCleanupRenderTests.ProbeArgument])
{
    Environment.Exit(StorageLastCleanupRenderTests.RunProbe());
}
if (args is [HistoryRevisitRenderTests.ProbeArgument])
{
    Environment.Exit(HistoryRevisitRenderTests.RunProbe());
}
if (args is [ProviderApiKeySaveFailureRenderTests.ProbeArgument])
{
    Environment.Exit(ProviderApiKeySaveFailureRenderTests.RunProbe());
}
if (args is [ProviderApiKeyNonAizaGeminiRenderTests.ProbeArgument])
{
    Environment.Exit(ProviderApiKeyNonAizaGeminiRenderTests.RunProbe());
}
if (args is [RadioButtonLightThemeRenderTests.ProbeArgument])
{
    Environment.Exit(RadioButtonLightThemeRenderTests.RunProbe());
}
if (args is [HomeLiveStateRenderTests.ProbeArgument])
{
    Environment.Exit(HomeLiveStateRenderTests.RunProbe());
}
if (args is [StatusHintRenderTests.ProbeArgument])
{
    Environment.Exit(StatusHintRenderTests.RunProbe());
}
if (args is [OverlayMeterRenderTests.ProbeArgument])
{
    Environment.Exit(OverlayMeterRenderTests.RunProbe());
}
if (args is [AccountLinkToastRenderTests.ProbeArgument])
{
    Environment.Exit(AccountLinkToastRenderTests.RunProbe());
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("toggle owns safe injection lifecycle", ToggleOwnsSafeInjectionLifecycle),
    ("max recording duration picker labels and toasts read the macOS copy", MaxRecordingDurationCopy),
    ("transcript database is owner-only under umask 022", TranscriptDatabaseIsOwnerOnly),
    ("failed start restores clipboard immediately", FailedStartRestoresImmediately),
    ("stop exception unwinds injection session", StopExceptionUnwindsInjection),
    ("secure completion preserves clipboard", SecureCompletionPreservesClipboard),
    ("push to talk starts stops and cancels", PushToTalkStartsStopsAndCancels),
    ("conflicting shortcuts are rejected", ConflictingShortcutsAreRejected),
    ("reconfiguration does not duplicate shortcut readers", ReconfigurationDoesNotDuplicateReaders),
    ("interaction actions are atomic and content-free", InteractionActionsAreAtomicAndContentFree),
    ("unsafe persistent cancel shortcut is rejected", UnsafePersistentCancelIsRejected),
    ("interaction registration failure restores prior bindings", InteractionRegistrationRollback),
    ("clipboard restore respects secure fields and preference", ClipboardRestoreRespectsOutcome),
    ("context capture skips disabled OCR", ContextCaptureSkipsDisabledOcr),
    ("OCR survives unavailable context", OcrSurvivesUnavailableContext),
    ("context survives OCR failure", ContextSurvivesOcrFailure),
    ("live post-processing failure persists raw transcript", LivePostProcessingFailurePersistsRaw),
    ("a live History row names the streaming model the session started with (#3198)", LiveRowNamesTheStreamingModel),
    ("live output processing matches batch semantics", LiveOutputProcessingMatchesBatch),
    ("live auto-paste off copies and persists", LiveAutoPasteOffCopiesAndPersists),
    ("live delivered final is not injected twice", LiveDeliveredFinalIsNotDuplicated),
    ("production live sink forwards partial and final updates", LiveSinkForwardsUpdates),
    ("cloud provider storage values route deterministically", CloudProviderStorageRoutes),
    ("a cloud mode with a blank cloudProvider reads as HyperWhisper Cloud on its card", BlankCloudProviderReadsAsHyperWhisperCloud),
    ("audio restoration is never caller-cancelled", AudioRestorationIsNonCancelable),
    ("recording refuses every kind when no input device is selected", RecordingRefusesWithoutInputDevice),
    ("a silent recording reads No speech detected, not Transcription failed", SilentRecordingReadsNoSpeech),
    ("live models are provider-specific", LiveModelsAreProviderSpecific),
    ("local and cloud live sessions select isolated engines", LiveEngineRoutingIsIsolated),
    ("production Whisper backend selection reaches inference", WhisperBackendSelectionReachesInference),
    ("local Whisper timestamps route through portable result", LocalWhisperTimestampsRoute),
    ("local Whisper turns off past-text carry-over without timestamps", LocalWhisperNoCarryOverWithoutTimestamps),
    ("production Whisper CPU fallback policy is enforced", WhisperCpuFallbackPolicyIsEnforced),
    ("production Whisper settings select detected and explicit backends", WhisperSettingsSelectBackends),
    ("Model Library Whisper line names a missing hyperwhisper-cuda package", ModelLibraryWhisperLineNamesMissingCudaPackage),
    ("Local API post-processing matches Windows transient modes", LocalApiPostProcessingTransientModes),
    ("Local API post-processing refuses a Cloud run with no account key", LocalApiPostProcessingCloudAccountRequired),
    ("Local API post-processing answers a deleted mode_id as MODE_NOT_FOUND", LocalApiPostProcessingDeletedModeNotFound),
    ("Local API /health key_present for hyperwhisper follows the account key", LocalApiHealthCloudKeyFollowsAccountKey),
    ("mode cycling is deterministic and wraps", ModeCyclingIsDeterministic),
    ("the Local API preferred port clamps, refuses and reads like the control", LocalApiPortEntryRules),
    ("typed tray actions route without unsafe overlap", TypedTrayActionsRouteSafely),
    ("tray mode selection is validated before it reaches the window", TrayModeSelectionIsValidated),
    ("tray microphone selection is deterministic", TrayMicrophoneSelectionIsDeterministic),
    ("the storage maintenance loop starts once and survives a failed tick", StorageMaintenanceLoopStartsOnce),
    ("a later window Opened retries only what has not yet succeeded", WindowStartupGateRetriesOnlyWhatFailed),
    ("shortcut recorder rules judge the key, not the role", ShortcutRecorderRulesJudgeTheKey),
    ("shortcut recorder rules replay the shared vectors", ShortcutRecorderRulesReplayTheSharedVectors),
    ("shortcut recorder verdicts all carry a catalogued message", ShortcutRecorderVerdictsCarryMessages),
    ("a keyboard-permission start failure shows its fix, other failures keep their text", ShortcutStartPermissionMessages),
    ("diagnostic capabilities fail closed from platform evidence", DiagnosticCapabilitiesFailClosed),
    ("lifecycle diagnostics expose only fixed fields", LifecycleDiagnosticsAreContentFree),
    ("M4A storage performs a real private FFmpeg encode", M4aStorageEncodes),
    ("M4A history playback performs a real FFmpeg decode", M4aPlaybackDecodes),
    ("History m4a Load returns before ffmpeg finishes and holds Play and Seek (#1004)", FfmpegPlaybackOffUiThreadTests.LoadReturnsBeforeDecodeAndHoldsPlay),
    ("a new History selection kills the old ffmpeg decode and keeps no temporary WAV (#1004)", FfmpegPlaybackOffUiThreadTests.NewSelectionKillsTheOldDecode),
    ("a failed background decode reports through PlaybackFailed (#1004)", FfmpegPlaybackOffUiThreadTests.FailedDecodeReportsThroughPlaybackFailed),
    ("disposing the player kills a running decode (#1004)", FfmpegPlaybackOffUiThreadTests.DisposeKillsTheDecode),
    ("anonymous speed opt-out is scoped to HyperWhisper Cloud", LatencyOptOutIsScoped),
    ("production batch transcription preserves the full retry envelope", BatchRetryBudgetIsUnbounded),
    ("Silero detector preserves bounded recurrent state", SileroDetectorStateIsBounded),
    ("packaged Silero ONNX model executes silence fixture", PackagedSileroExecutes),
    ("first-run onboarding persists decisions and gates real readiness", OnboardingStateMachine),
    ("onboarding checks secure credentials and installed local models", OnboardingModeReadiness),
    ("a second launch hands off and exits 0, a second smoke run fails", SecondLaunchHandsOff),
    ("a failed instance acquire exits 1 from the main loop", AcquireFailureExitsOne),
    ("a shutdown signal runs the quit once, then the watchdog or the runtime default", ShutdownSignalsRouteToQuit),
    ("streaming language picker offers the selected provider's catalog set", StreamingLanguagePickerFollowsProvider),
    ("a real Avalonia ComboBox shows Automatic after a provider or tier change resets the language", StreamingLanguageComboShowsResetToAutomatic),
    ("a finished batch dictation leaves the status bar reading Ready (#958)", RecordingStatusAfterStopTests.BatchStopLeavesReady),
    ("a failed clipboard write shows Copy failed on the overlay and a paste-failed status line (#1703, #1402)", RecordingStatusAfterStopTests.FailedCopyShowsCopyFailed),
    ("a silent recording warns No sound from the opened mic and hides on sound, stop and cancel (#2411)", MicSilenceWarningSessionTests.SilentBatchRecordingWarnsWithTheOpenedDevice),
    ("speech heard while the start is still finishing counts, so a pause after it does not warn No sound (#2411)", MicSilenceWarningSessionTests.PeakDuringStartCounts),
    ("the mode editor's local model combo shows the engine's model after an engine change (#1629)", ModeEditorEngineSwitchRenderTests.RunAsync),
    ("every Source segment in the mode editor shows its whole label (#635)", ModeEditorSourceSegmentRenderTests.RunAsync),
    ("the Sound page's media-control ComboBox shows its whole label in every long culture", MediaControlComboRenderTests.RunAsync),
    ("leaving Model Library keeps the Whisper and LLM backend picks in the view model and settings.json (#1967)", BackendPickerPageLeaveRenderTests.RunAsync),
    ("Settings → Sound shows the saved microphone (not connected) with the fallback line, an idle level bar, and Default clears it for Home too", MicrophonePickerRenderTests.RunAsync),
    ("the Storage auto-delete days box applies nothing until it loses focus (#2199)", AutoDeleteDaysCommitRenderTests.RunAsync),
    ("Storage shows the start-up cleanup's Last cleanup line on the first visit and after a revisit (#1371)", StorageLastCleanupRenderTests.RunAsync),
    ("the Backup page shows an inspect failure and clears it on a good file (#2124)", BackupErrorRenderTests.RunAsync),
    ("a History revisit with nothing changed does not reload the list; a period change or a write still does (#2099)", HistoryRevisitRenderTests.RunAsync),
    ("a failed provider-key save leaves no typed key in the shared credentials view model (#1388)", ProviderApiKeySaveFailureRenderTests.RunAsync),
    ("a Gemini key that does not start with AIza saves from the provider-key modal with no Invalid API Key notice", ProviderApiKeyNonAizaGeminiRenderTests.RunAsync),
    ("a RadioButton's disc reaches 3:1 on the light card and keeps Windows' #FFFFFF / #212121 in dark (#2514)", RadioButtonLightThemeRenderTests.RunAsync),
    ("a live stream that fails after delivering text keeps that text in History, the error only in FailedReason (#2282)", LiveFailureHistoryTests.KeepsDeliveredText),
    ("Home's state follows a live stream: Recording while it runs, Failed once it fails and is held (#2038)", HomeLiveStateRenderTests.MappingFollowsTheLiveStream),
    ("the real Home caption reads Failed for a held live stream and Idle again after Stop (#2038)", HomeLiveStateRenderTests.RunAsync),
    ("the overlay's macOS-style waveform keeps its 25 2 px bars inside the pill, peaks in the middle, grows with the level and animates only while shown (#2711)", OverlayMeterRenderTests.RunAsync),
    ("Home reads Recording from the moment a live start shows the overlay, Failed once it turns red, and the workflow state after a failed start (#2038)", HomeLiveStartTests.StartWindowFollowsTheOverlay),
    ("Home keeps Failed through the stop of a live stream whose connection failed, then reads the workflow state (#2038)", HomeLiveStartTests.StopOfAFailedStreamKeepsFailed),
    ("the status bar drops the record hint while anything is in flight (recording, finishing, Busy) and on an error line (#2599)", RecordingStatusAfterStopTests.StatusHintDroppedWhileInFlightOrOnError),
    ("the record hint comes back after a stop that wrote its own line while still finishing (#2599)", RecordingStatusAfterStopTests.HintReturnsAfterAStopThatWroteItsOwnLine),
    ("the status bar drops the record hint while a live start is still connecting and brings it back after (#2599)", RecordingStatusAfterStopTests.HintDroppedWhileALiveStartConnects),
    ("a held live stream's stop keeps the record hint off while it finishes, and brings it back after (#2599)", RecordingStatusAfterStopTests.HeldStreamStopKeepsTheHintOffWhileFinishing),
    ("the real status bar drops the record hint while a stream is open, on a Busy line or an error line, and keeps History's hotkey line (#2599)", StatusHintRenderTests.RunAsync),
    ("an account page the browser could not open gets no Open Settings button; other account codes keep it (#2632)", AccountLinkToastRenderTests.ClassifierDropsTheButtonForAccountLinks),
    ("the real error toast shows the account-link failure with no button and a selectable URL (#2632)", AccountLinkToastRenderTests.RunAsync),
    ("post-processing stores and emits the provider id (openai, local_llm), and the History badge maps it to a label (#1158)", PostProcessProviderIdTests.RunAsync),
};

foreach (var test in tests)
{
    await test.Run();
    Console.WriteLine($"PASS {test.Name}");
}
Console.WriteLine($"{tests.Length}/{tests.Length} Linux composition tests passed");

static Task BatchRetryBudgetIsUnbounded()
{
    Assert(LinuxModeAwareTranscriptionFactory.BatchRetryBudgetMs == 0,
        "the production Linux batch host silently inherited the 30s interactive retry budget");
    return Task.CompletedTask;
}

static Task OnboardingStateMachine()
{
    var mode = new Mode { Id = Guid.NewGuid(), Name = "Local Whisper", ProviderType = "local", LocalEngine = "whisper" };
    var microphone = new AudioInputDevice("mic-1", "Test microphone", true);
    var decisions = new List<bool>();
    Mode? selectedMode = mode;
    AudioInputDevice? selectedDevice = microphone;
    var onboarding = new LinuxOnboardingViewModel(
        new(true, true, true, true, true, true, false),
        [mode], mode, [microphone], microphone, selectedModeAvailable: true,
        skipped => { decisions.Add(skipped); return true; },
        value => selectedMode = value,
        value => selectedDevice = value,
        key => key);

    onboarding.Show();
    Assert(onboarding.IsVisible && onboarding.IsWelcome, "onboarding did not start at welcome");
    onboarding.Next();
    Assert(onboarding.IsCapabilities && onboarding.Capabilities.DesktopPortal, "capability step is not evidence-backed");
    onboarding.Next();
    Assert(onboarding.IsProvider && onboarding.IsSelectedModeAvailable, "ready local mode was rejected");
    onboarding.SelectedMode = mode;
    onboarding.Next();
    Assert(onboarding.IsMicrophone, "provider step did not advance");
    onboarding.SelectedDevice = microphone;
    onboarding.Next();
    Assert(onboarding.IsTest && onboarding.IsTestReady, "test readiness did not use the selected mode and microphone");
    Assert(onboarding.ContinueLabel == "linux.onboarding.finish", "the last step did not relabel its primary button");
    onboarding.SetTestStatus("complete", succeeded: true);
    onboarding.SelectedDevice = new AudioInputDevice("mic-2", "Second microphone", false);
    onboarding.SetTestStatus("complete", succeeded: true);
    onboarding.Next();
    Assert(!onboarding.IsVisible && decisions.SequenceEqual([false]), "completion was not durably requested");
    Assert(selectedMode == mode && selectedDevice?.Id == "mic-2", "selections did not reach the live adapters");

    // A fresh install has no credential, so every seeded mode is unavailable, and the provider
    // step offers no way to add one. Blocking Continue on readiness made the flow a dead end whose
    // only exit was Skip; blocking the test step on a test that cannot run moved the same dead end
    // one step later. Readiness is now reported, not enforced. Selecting NO mode still blocks,
    // because that is a choice the step itself can make.
    var unavailable = new LinuxOnboardingViewModel(
        new(true, true, false, false, false, true, false),
        [new Mode { Id = Guid.NewGuid(), Name = "Hyper", ProviderType = "cloud", CloudProvider = "hyperwhisper" }],
        null, [microphone], microphone, selectedModeAvailable: false,
        skipped => { decisions.Add(skipped); return true; }, _ => { }, _ => { }, key => key);
    unavailable.Show(); unavailable.Next(); unavailable.Next();
    Assert(unavailable.IsProvider && !unavailable.IsSelectedModeAvailable,
        "an unavailable mode was reported as ready");
    Assert(unavailable.UnavailableMessage == "linux.onboarding.provider.unavailable.cloud",
        "a cloud mode was told to fix its local engine");
    Assert(unavailable.ContinueLabel == "linux.onboarding.continue", "a middle step used the last step's label");
    Assert(unavailable.CanGoNext, "an unavailable mode still made onboarding a dead end");
    unavailable.SelectedMode = null;
    Assert(!unavailable.CanGoNext, "the provider step advanced with no mode chosen");
    unavailable.Skip();
    Assert(!unavailable.IsVisible && decisions.SequenceEqual([false, true]), "skip was not durably requested");

    // Issue #671. The Test step's only control binds IsTestReady, so on a fresh install — every
    // seeded mode is a cloud mode with no credential — it is disabled, while the line beside it
    // read "Ready for a test dictation." and named no reason. The string that explains the block
    // was written only inside that disabled button's own Click handler. These assertions need the
    // English text, not the key, so they run a real catalogue rather than this file's key => key.
    using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    var gated = new LinuxOnboardingViewModel(
        new(true, true, false, false, false, true, false),
        [new Mode { Id = Guid.NewGuid(), Name = "Hyper", ProviderType = "cloud", CloudProvider = "hyperwhisper" }],
        null, [microphone], microphone, selectedModeAvailable: false,
        _ => true, _ => { }, _ => { }, key => strings.GetRequired(key));
    // Nothing in this Exe re-reads a property when PropertyChanged fires, so a bare read of
    // TestStatus would pass even if the notification were missing and the real TextBlock never
    // repainted. Stand in for the binding: re-read on every notification, and assert on that.
    var painted = gated.TestStatus;
    gated.PropertyChanged += (_, args) =>
    {
        if (args.PropertyName == nameof(LinuxOnboardingViewModel.TestStatus)) painted = gated.TestStatus;
    };
    gated.Show(); gated.Next(); gated.Next(); gated.Next(); gated.Next();
    Assert(gated.IsTest, "onboarding did not reach the test step with a mode and a microphone chosen");
    // Issue #924. A mode and a microphone are both chosen here, so the line must name the one
    // conjunct that is false — the missing cloud credential — and not the two the user satisfied.
    var cloudBlocked = strings.GetRequired("linux.onboarding.provider.unavailable.cloud");
    Assert(!gated.IsTestReady && gated.TestStatus == cloudBlocked && painted == cloudBlocked,
        "the disabled test step did not name the missing cloud credential as its blocker");

    gated.SetSelectedModeAvailable(true);
    Assert(gated.IsTestReady && painted == "Ready for a test dictation.",
        "TestStatus was not raised beside IsTestReady, so the bound line kept the blocked message after the mode became available");

    // Every read above happens before any test has run, so the branch that renders a real test's
    // own message needs its own assertions — without them a getter that ignores the stored string
    // entirely, and shows "Ready for a test dictation." through recording, transcription, success
    // and failure alike, passes this file. Read it through `painted`, so a stored message that
    // changes the line without raising PropertyChanged fails here too.
    var recordingMessage = strings.GetRequired("linux.onboarding.test.recording");
    var failedMessage = strings.GetRequired("linux.onboarding.test.failed");
    var succeededMessage = strings.GetRequired("linux.onboarding.test.succeeded");
    gated.SetTestStatus(recordingMessage);
    Assert(painted == recordingMessage, "the line did not repaint with the message of a test that ran");

    // Nothing on the selection path stops the recorder — TranscriptionWorkflow.SelectDevice only
    // reassigns the device id — so relabelling a live recording "Ready for a test dictation."
    // invites the user to start a test that is already running, and their next click takes the STOP
    // arm and jumps to "Transcribing…". The message is theirs until a new one replaces it.
    gated.SelectedDevice = new AudioInputDevice("mic-2", "Second microphone", false);
    Assert(painted == recordingMessage, "a selection change relabelled a recording that was still running");

    // A second failed test writes the SAME string as the first, and `Set` is silent when the stored
    // string is unchanged — so that write repaints nothing at all. Relying on that is sound only
    // while the rendered text is a function of the stored message and the gate ALONE. Reading the
    // line straight after the repeat proves none of that: it already reads the string the repeat
    // writes, so the read holds for the correct view model, for one that drops the write, and for
    // one carrying a third input the write was supposed to restore. Move the gate under the message
    // instead — a readiness lookup can shut it while the second test is still running — and reach
    // the same two endpoints by two routes, where a third input has room to diverge.
    gated.SetTestStatus(failedMessage);
    Assert(painted == failedMessage, "the first failure never reached the line");
    gated.SelectedDevice = microphone;

    // Route 1: the gate shuts and reopens with no test in between. What the user is owed is still
    // the first failure, so a view model that drops the message on a momentary gate blip loses a
    // result this property's own contract promises to keep.
    gated.SetSelectedModeAvailable(false);
    gated.SetSelectedModeAvailable(true);
    Assert(painted == failedMessage && gated.TestStatus == failedMessage,
        "a failure did not outlive a gate that shut and reopened with no test in between");

    // Route 2: the same two endpoints, with the second failure — the IDENTICAL string — landing
    // while the gate is shut. Both routes must render the same line, because both leave the same
    // stored message and the same gate. A third input keyed to the store CHANGING (an "a test was
    // attempted" flag assigned from `Set`'s own result, say) passes route 1 and every assertion
    // above, and puts "Ready for a test dictation." here, after a test the user just watched fail.
    // Read the property directly as well as through `painted`: a suppressed write raises nothing,
    // so the stand-in alone cannot see a rendered value that went stale in place.
    gated.SetSelectedModeAvailable(false);
    gated.SetTestStatus(failedMessage);
    gated.SetSelectedModeAvailable(true);
    Assert(painted == failedMessage && gated.TestStatus == failedMessage,
        "a repeated failure after a selection change left a stale line");

    // The transcription-saved handler is wired for the whole app, not scoped to onboarding, and the
    // mode setter shuts the gate synchronously while the readiness lookup is still awaiting — so a
    // test that really ran can finish while the gate is momentarily shut. The shut gate still owns
    // the line, but the result must not be discarded, or the user is never told the test passed.
    gated.SetSelectedModeAvailable(false);
    gated.SetTestStatus(succeededMessage, succeeded: true);
    Assert(painted == cloudBlocked,
        "a stored message outranked a shut gate");
    gated.SetSelectedModeAvailable(true);
    Assert(gated.IsTestReady && painted == succeededMessage,
        "a test that finished while the gate was shut had its result swallowed for good");

    // Issue #924, the other three conjuncts. A shut gate names the FIRST false conjunct in
    // IsTestReady's own order — capture, mode, device, availability — and a move from one false
    // conjunct to another changes the line while IsTestReady stays false, so read it through a
    // stand-in that re-reads on PropertyChanged, the way the bound TextBlock does.
    var captureBlocked = strings.GetRequired("linux.onboarding.test.blocked.capture");
    var modeBlocked = strings.GetRequired("linux.onboarding.test.blocked.mode");
    var deviceBlocked = strings.GetRequired("linux.onboarding.test.blocked.device");
    Assert(new[] { captureBlocked, modeBlocked, deviceBlocked, cloudBlocked }.Distinct().Count() == 4,
        "two Test-step blockers share one string, so the line cannot say which one is false");
    var noCapture = new LinuxOnboardingViewModel(
        new(false, true, false, false, false, true, false),
        [], null, [], null, selectedModeAvailable: false,
        _ => true, _ => { }, _ => { }, key => strings.GetRequired(key));
    Assert(!noCapture.IsTestReady && noCapture.TestStatus == captureBlocked,
        "with no microphone capture the test step did not name capture first");

    var hyper = new Mode { Id = Guid.NewGuid(), Name = "Hyper", ProviderType = "cloud", CloudProvider = "hyperwhisper" };
    var blocked = new LinuxOnboardingViewModel(
        new(true, true, false, false, false, true, false),
        [hyper], hyper, [], null, selectedModeAvailable: false,
        _ => true, _ => { }, _ => { }, key => strings.GetRequired(key));
    var blockedLine = blocked.TestStatus;
    blocked.PropertyChanged += (_, args) =>
    {
        if (args.PropertyName == nameof(LinuxOnboardingViewModel.TestStatus)) blockedLine = blocked.TestStatus;
    };
    Assert(blockedLine == deviceBlocked, "with no microphone the test step did not name the microphone");
    blocked.SetDevices([microphone], microphone);
    Assert(blockedLine == cloudBlocked, "a microphone arriving left the line naming the microphone");
    blocked.SelectedDevice = null;
    Assert(blockedLine == deviceBlocked, "clearing the microphone did not repaint the line");
    blocked.SelectedMode = null;
    Assert(blockedLine == modeBlocked, "with no mode the test step did not name the mode first");
    blocked.SelectedMode = hyper;
    Assert(blockedLine == deviceBlocked, "choosing a mode left the line naming the mode");
    blocked.SelectedDevice = microphone;
    Assert(blockedLine == cloudBlocked, "choosing a microphone left the line naming the microphone");
    blocked.SetSelectedModeAvailable(true);
    Assert(blocked.IsTestReady && blockedLine == "Ready for a test dictation.",
        "an open gate still rendered a blocker");

    // Issue #626. The constructor COPIES the device list, and the shell enumerates microphones on a
    // background thread and posts the result to the UI context — so the copy is normally taken while
    // the list is still empty. The microphone step then showed an empty picker and "Microphone
    // capture is unavailable" for the whole flow, on a desktop with a working microphone.
    AudioInputDevice? late = null;
    var lateArrival = new LinuxOnboardingViewModel(
        new(true, true, false, false, false, true, false),
        [mode], mode, [], null, selectedModeAvailable: true,
        _ => true, _ => { }, value => late = value, key => key);
    var changed = new List<string?>();
    lateArrival.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
    Assert(lateArrival.HasNoMicrophone && lateArrival.Devices.Count == 0,
        "an empty onboarding device list did not report a missing microphone");

    lateArrival.SetDevices([microphone], microphone);
    Assert(lateArrival.Devices.Count == 1 && !lateArrival.HasNoMicrophone,
        "a microphone that arrived after onboarding was built never reached the picker");
    Assert(lateArrival.SelectedDevice?.Id == microphone.Id,
        "a late microphone left the picker with nothing selected");
    Assert(changed.Contains(nameof(LinuxOnboardingViewModel.HasNoMicrophone)),
        "the unavailable warning was not notified, so it stays on screen beside a filled picker");

    // A choice the user already made survives a later refill; the callback is the shell's own
    // selection path and must not fire again for a device the user did not pick.
    var second = new AudioInputDevice("mic-2", "Second microphone", false);
    lateArrival.SelectedDevice = second;
    late = null;
    lateArrival.SetDevices([microphone, second], microphone);
    Assert(lateArrival.SelectedDevice?.Id == "mic-2" && late is null,
        "a refill overwrote the microphone the user had already chosen");

    lateArrival.SetDevices([], null);
    Assert(lateArrival.HasNoMicrophone && lateArrival.SelectedDevice is null,
        "an unplugged microphone stayed selected in onboarding");
    return Task.CompletedTask;
}

static async Task OnboardingModeReadiness()
{
    var localCapability = new ModelCapability(
        "local/localWhisper/base", "Base", "localWhisper", "base",
        ModelDeployment.Local, ModelWorkload.Voice, ModelSurface.BatchTranscription,
        true, true, [], false, RequiresCredential: false);
    var cloudCapability = new ModelCapability(
        "cloud/stt/openai/whisper-1", "OpenAI", "openai", "whisper-1",
        ModelDeployment.Cloud, ModelWorkload.Voice, ModelSurface.BatchTranscription,
        true, true, [], false, CredentialAccount: "OpenAIApiKey");
    var metaCapability = new ModelCapability(
        "cloud/stt/metaMuse/muse-voice-transcribe-1.0", "Meta Muse", "meta",
        "muse-voice-transcribe-1.0", ModelDeployment.Cloud, ModelWorkload.Voice,
        ModelSurface.BatchTranscription, true, false, [], false,
        CloudTierEligible: true, ByokEligible: true, CredentialAccount: "MetaApiKey");
    var credentials = new OnboardingCredentials(("OpenAIApiKey", "private-test-key"),
        ("LicenseKey", "private-license"), ("MetaApiKey", "private-meta-key"));
    var localModels = new OnboardingLocalModels("base");
    var readiness = new LinuxOnboardingModeReadiness(credentials, localModels,
        [localCapability, cloudCapability, metaCapability]);

    Assert(await readiness.IsReadyAsync(new Mode
    {
        ProviderType = "local", LocalEngine = "whisper", Model = "base",
    }), "installed local model was rejected");
    Assert(!await readiness.IsReadyAsync(new Mode
    {
        ProviderType = "local", LocalEngine = "whisper", Model = "medium",
    }), "missing local model was accepted");
    Assert(await readiness.IsReadyAsync(new Mode
    {
        ProviderType = "cloud", CloudProvider = "openai", CloudTranscriptionModel = "whisper-1",
    }), "credentialed catalog cloud mode was rejected");
    Assert(!await readiness.IsReadyAsync(new Mode
    {
        ProviderType = "cloud", CloudProvider = "openai", CloudTranscriptionModel = "unknown-model",
    }), "unknown cloud model was accepted");
    Assert(await readiness.IsReadyAsync(new Mode
    {
        ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudTranscriptionModel = "scribe_v2",
    }), "credentialed HyperWhisper mode was rejected");
    Assert(await readiness.IsReadyAsync(new Mode
    {
        ProviderType = "cloud", CloudProvider = "meta",
        CloudTranscriptionModel = "muse-voice-transcribe-1.0",
    }), "explicit internal Meta composition could not read the isolated secure key");
    Assert(!await new LinuxOnboardingModeReadiness(
        new OnboardingCredentials(), localModels, [localCapability, cloudCapability]).IsReadyAsync(new Mode
        {
            ProviderType = "cloud", CloudProvider = "openai", CloudTranscriptionModel = "whisper-1",
        }), "credentialless cloud mode was accepted");

    // Linux has no cloud MODEL picker — the Modes screen's model field is free
    // text (MainWindow.axaml, ModeTranscriptionModel) — so what makes a new
    // HyperWhisper Cloud model selectable here is this validator accepting the
    // typed id. Every case above injects synthetic capabilities; this one omits
    // the argument so LinuxOnboardingModeReadiness falls back to
    // UnifiedModelCatalog.LoadBundled() and reads the REAL bundled
    // cloud-stt-catalog.json. Without that a catalog row could go missing and
    // every synthetic case would still pass.
    //
    // This used to probe Azure MAI through `microsoftazurespeech`, which the onboarding's own
    // alias switch mapped to `azure-mai`. Since issue #601 that id goes through the shared fold
    // and reads as HyperWhisper Cloud (below), so the bundled-catalog probe uses a BYOK vendor
    // whose provider id is its catalog id.
    var bundled = new LinuxOnboardingModeReadiness(credentials, localModels);
    foreach (var openAiModel in new[] { "whisper-1", "gpt-4o-transcribe" })
    {
        Assert(await bundled.IsReadyAsync(new Mode
        {
            ProviderType = "cloud", CloudProvider = "openai",
            CloudTranscriptionModel = openAiModel,
        }), $"the real bundled catalog rejected OpenAI model '{openAiModel}'");
    }
    Assert(!await bundled.IsReadyAsync(new Mode
    {
        ProviderType = "cloud", CloudProvider = "openai",
        CloudTranscriptionModel = "whisper-9",
    }), "a model id the catalog does not carry was accepted");

    // Issue #601 gap 3. The retired standalone ids go through the SHARED fold, the one the Local
    // API, the startup pass and the Mode editor use: they are HyperWhisper Cloud modes, ready
    // exactly when the licence is. The old hand-written switch sent `googlespeech` to
    // `google-chirp`, which no catalog provider carries since v8, so onboarding kept rejecting a
    // mode the Local API reported as folded.
    Assert(LinuxOnboardingModeReadiness.NormalizeCloudProvider("googlespeech") == "hyperwhisper"
        && LinuxOnboardingModeReadiness.NormalizeCloudProvider(" microsoftAzureSpeech ") == "hyperwhisper"
        && LinuxOnboardingModeReadiness.NormalizeCloudProvider("xai") == "grok"
        && LinuxOnboardingModeReadiness.NormalizeCloudProvider(" OpenAI ") == "openai",
        "onboarding's provider fold disagrees with the shared normalize_cloud_provider");
    foreach (var legacy in new[] { "googlespeech", "googleSpeech", "microsoftazurespeech", "microsoftAzureSpeech" })
    {
        Assert(await bundled.IsReadyAsync(new Mode { ProviderType = "cloud", CloudProvider = legacy }),
            $"a legacy '{legacy}' mode with a licence was not ready; it is a HyperWhisper Cloud mode");
        Assert(!await new LinuxOnboardingModeReadiness(new OnboardingCredentials(), localModels)
                .IsReadyAsync(new Mode { ProviderType = "cloud", CloudProvider = legacy }),
            $"a legacy '{legacy}' mode with no licence was accepted");
    }
}

static async Task M4aStorageEncodes()
{
    const string ffmpeg = "/usr/bin/ffmpeg";
    Assert(File.Exists(ffmpeg), "FFmpeg is required for M4A storage parity");
    var directory = Path.Combine(Path.GetTempPath(), $"hyperwhisper-m4a-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    try
    {
        var source = Path.Combine(directory, "recording.wav");
        using (var process = Process.Start(new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            ArgumentList = { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "0.1", source },
        })!) await process.WaitForExitAsync();
        Assert(File.Exists(source), "FFmpeg test WAV was not created");
        var result = await new FfmpegM4aAudioTransformer(() => true, ffmpeg).TransformAsync(source);
        Assert(result.IsSuccess && result.Value!.EndsWith(".m4a", StringComparison.Ordinal), "M4A transform failed");
        var destination = result.Value!;
        Assert(!File.Exists(source) && File.Exists(destination), "successful transform did not atomically replace WAV");
        Assert((File.GetUnixFileMode(destination) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
            "M4A output was readable outside the current user");
    }
    finally { Directory.Delete(directory, recursive: true); }
}

// The opt-out header used to be attached by a DelegatingHandler on the shared
// HttpClient, gated on the hardcoded production hostname. It is now built by the
// Rust core from TranscribeParams.shareAnonymousSpeedData, so this test asserts
// both halves of what that gate was reaching for:
//
//   1. an opted-out HyperWhisper Cloud request still carries the header — and,
//      unlike the old handler, it carries it on a NON-production base URL too,
//      which is the bug this replaced;
//   2. the same opted-out user's direct-vendor (OpenAI) request does not. That
//      is no longer a hostname check but a structural property of the core: only
//      build_routed_request emits the header, and no direct-vendor builder calls
//      it. Pinned in Rust by hw-net's hyperwhisper_cloud tests; asserted here
//      because this composition is what the Linux head actually ships.
//
// The third assertion pins the direction of the flag, which is the easy thing to
// get backwards: TRUE means SHARE, and a sharing user sends no header at all.
static async Task LatencyOptOutIsScoped()
{
    var audio = Path.Combine(Path.GetTempPath(), $"hyperwhisper-optout-{Guid.NewGuid():N}.wav");
    await File.WriteAllTextAsync(audio, "RIFF-test-audio");
    try
    {
        var sink = new CapturingHttpHandler();
        // false = the user turned "share anonymous speed data" OFF. TRUE would
        // mean sharing, i.e. no header at all.
        using var service = new CloudTranscriptionService(
            sink,
            new OptOutCredentials(),
            shareAnonymousSpeedData: () => false);

        var cloud = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.HyperWhisperCloud,
            audio,
            string.Empty,
            // Deliberately NOT transcribe-prod-v2.hyperwhisper.com: the deleted
            // handler dropped the user's choice everywhere else.
            BaseUrl: "https://transcribe-staging.hyperwhisper.test"));
        var direct = await service.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.OpenAi,
            audio,
            "whisper-1"));

        Assert(cloud.IsSuccess && direct.IsSuccess, "opt-out fixture did not complete both transcriptions");
        Assert(sink.OptOutValues.SequenceEqual(["1", null]),
            $"latency opt-out leaked to a direct provider or was omitted: [{string.Join(", ", sink.OptOutValues.Select(value => value ?? "(absent)"))}]");

        var sharing = new CapturingHttpHandler();
        using var sharingService = new CloudTranscriptionService(
            sharing,
            new OptOutCredentials(),
            shareAnonymousSpeedData: () => true);
        var shared = await sharingService.TranscribeAsync(new CloudTranscriptionRequest(
            CloudTranscriptionProvider.HyperWhisperCloud,
            audio,
            string.Empty,
            BaseUrl: "https://transcribe-staging.hyperwhisper.test"));
        Assert(shared.IsSuccess && sharing.OptOutValues.SequenceEqual([(string?)null]),
            "a sharing user's request carried the opt-out header — the flag is inverted");
    }
    finally
    {
        File.Delete(audio);
    }
}

static async Task M4aPlaybackDecodes()
{
    const string ffmpeg = "/usr/bin/ffmpeg";
    var directory = Path.Combine(Path.GetTempPath(), $"hyperwhisper-m4a-play-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    try
    {
        var source = Path.Combine(directory, "recording.m4a");
        using (var process = Process.Start(new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            ArgumentList = { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "0.1", "-c:a", "aac", source },
        })!) await process.WaitForExitAsync();
        using var playback = new InspectingPlaybackService();
        using var decoding = new FfmpegDecodingAudioPlaybackService(playback, new StaticPaths(directory), ffmpeg);
        var loaded = decoding.Load(source);
        // The decode runs off the caller's thread (#1004); wait for it before reading the result.
        await decoding.PendingLoad;
        Assert(loaded.IsSuccess && decoding.LoadedFilePath == source, "M4A playback wrapper did not preserve the history path");
        Assert(playback.LoadedPath is not null && Path.GetExtension(playback.LoadedPath) == ".wav"
            && File.Exists(playback.LoadedPath), "M4A playback did not decode a temporary WAV");

        // ffmpeg writes a LIST/INFO chunk between `fmt ` and `data` unless it is told not to, and
        // the player reads the canonical layout, which puts `data` at a fixed offset 36. So a
        // default-flags decode produced a file the player refused and EVERY imported non-WAV
        // recording reported "Audio file could not be loaded" with a good decode on disk.
        using (var decoded = File.OpenRead(playback.LoadedPath!))
            Assert(PcmWaveHeader.TryRead(decoded, out _) == PcmWaveHeaderStatus.Valid,
                "the decoded playback WAV is not the canonical layout the player reads");

        // A ".wav" extension used to skip the decode entirely, so a WAV carrying that same LIST
        // chunk -- which is what ffmpeg, and most recorders, write -- was handed straight to the
        // player and rejected. The extension no longer decides; a failed load falls back.
        var listChunkWav = Path.Combine(directory, "imported.wav");
        using (var process = Process.Start(new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            ArgumentList = { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "0.1", "-c:a", "pcm_s16le", listChunkWav },
        })!) await process.WaitForExitAsync();
        using (var raw = File.OpenRead(listChunkWav))
            Assert(PcmWaveHeader.TryRead(raw, out _) != PcmWaveHeaderStatus.Valid,
                "this WAV is already canonical, so it cannot show the fallback works");

        using var wavPlayback = new InspectingPlaybackService();
        using var wavDecoding = new FfmpegDecodingAudioPlaybackService(wavPlayback, new StaticPaths(directory), ffmpeg);
        var wavLoaded = wavDecoding.Load(listChunkWav);
        await wavDecoding.PendingLoad;
        Assert(wavLoaded.IsSuccess, "a non-canonical imported WAV did not fall back to the decode");
        Assert(wavDecoding.LoadedFilePath == listChunkWav, "the fallback lost the history path");
        Assert(wavPlayback.LoadAttempts is [var first, var second]
            && first == listChunkWav && second != listChunkWav,
            "the fallback did not try the file itself first, then the decode");
    }
    finally { Directory.Delete(directory, recursive: true); }
}

static async Task SileroDetectorStateIsBounded()
{
    var session = new FakeSileroSession();
    using var detector = new SileroVoiceActivityDetector(session);
    var first = await detector.ContainsSpeechAsync(new float[512]);
    var second = await detector.ContainsSpeechAsync(new float[512]);
    Assert(first.IsSuccess && first.Value == false && second.Value == true,
        "Silero threshold or recurrent state was not applied deterministically");
    Assert(session.States.Count == 2 && session.States[0].All(value => value == 0)
        && session.States[1].All(value => value == 1), "Silero state did not advance exactly once per frame");
    await detector.ResetAsync();
    _ = await detector.ContainsSpeechAsync(new float[512]);
    Assert(session.States[^1].All(value => value == 0), "Silero state was not reset between audio files");
    var invalid = await detector.ContainsSpeechAsync(new float[513]);
    Assert(invalid.IsFailure && invalid.Error!.Code == "vad.window_invalid", "oversized Silero frame was accepted");
}

static async Task PackagedSileroExecutes()
{
    var model = Path.Combine(AppContext.BaseDirectory, "parakeet-engine", "silero_vad.onnx");
    Assert(File.Exists(model), "packaged Silero model was not copied to the composition output");
    using var session = new OnnxSileroInferenceSession(model);
    var inference = session.Run(new float[512], new float[256]);
    Assert(inference.IsSuccess && inference.Value is not null,
        $"packaged Silero model did not execute safely: {inference.Error?.Code} {inference.Error?.Message}");
    var output = inference.Value!;
    Assert(output.State.Length == 256
        && float.IsFinite(output.SpeechProbability)
        && output.SpeechProbability is >= 0 and <= 1,
        "packaged Silero model returned invalid output tensor shapes or probability");
    await Task.CompletedTask;
}

static Task DiagnosticCapabilitiesFailClosed()
{
    var unavailable = LinuxDiagnosticCapabilityProbe.Create(new(
        AudioCapture: true,
        Clipboard: true,
        UInput: false,
        CapturedTargetFocus: true,
        GlobalShortcuts: false,
        ScreenCapture: true,
        UsesDesktopPortal: false,
        LocalInference: false,
        Cuda: true));
    Assert(unavailable.AudioCapture && unavailable.Clipboard,
        "independently verified capabilities were lost");
    Assert(!unavailable.TextInjection && !unavailable.GlobalShortcuts,
        "missing injection or shortcut evidence was promoted");
    Assert(!unavailable.PortalScreenCapture,
        "non-portal capture was reported as portal capture");
    Assert(!unavailable.LocalInference && !unavailable.Cuda,
        "CUDA was reported without available local inference");

    var available = LinuxDiagnosticCapabilityProbe.Create(new(
        true, true, true, true, true, true, true, true, true));
    Assert(available.AudioCapture && available.Clipboard && available.GlobalShortcuts
        && available.TextInjection && available.PortalScreenCapture
        && available.LocalInference && available.Cuda,
        "fully evidenced capabilities were not reported");
    return Task.CompletedTask;
}

static async Task LifecycleDiagnosticsAreContentFree()
{
    var events = new List<DiagnosticEvent>();
    var diagnostics = new LinuxLifecycleDiagnostics(
        () => true,
        (value, _) =>
        {
            events.Add(value);
            return Task.FromResult(DiagnosticWriteResult.Ok);
        });
    await diagnostics.ReportAsync(DiagnosticComponent.Transcription, DiagnosticOutcome.Failed);
    Assert(events.Count == 1, "lifecycle event was not written exactly once");
    Assert(events[0].Severity == DiagnosticSeverity.Error
        && events[0].Component == DiagnosticComponent.Transcription
        && events[0].Outcome == DiagnosticOutcome.Failed,
        "fixed lifecycle fields were mapped incorrectly");
    Assert(typeof(DiagnosticEvent).GetProperties().Select(property => property.Name).Order().SequenceEqual(
        new[] { "Component", "Outcome", "Severity", "TimestampUtc" }),
        "diagnostic event contract gained a content-bearing field");

    var disabled = new LinuxLifecycleDiagnostics(
        () => false,
        (_, _) => throw new InvalidOperationException("disabled writer was invoked"));
    await disabled.ReportAsync(DiagnosticComponent.Audio, DiagnosticOutcome.Started);
}

static async Task TypedTrayActionsRouteSafely()
{
    var target = new FakeTrayTarget();
    using var handler = target.CreateHandler();

    Assert((await handler.HandleAsync(StatusNotifierAction.StartRecording)).IsSuccess,
        "safe recording start was rejected");
    Assert(target.Events.SequenceEqual(["start"]), "start action routed incorrectly");
    Assert((await handler.HandleAsync(StatusNotifierAction.StartRecording)).Error?.Code == "tray.unsafe_state",
        "duplicate start was not refused");
    Assert((await handler.HandleAsync(StatusNotifierAction.SelectNextMicrophone)).Error?.Code == "tray.unsafe_state",
        "microphone changed during recording");
    Assert((await handler.HandleAsync(StatusNotifierAction.TranscribeFile)).Error?.Code == "tray.unsafe_state",
        "file import started during recording");
    Assert((await handler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, FakeTrayTarget.KnownMode))).IsSuccess,
        "a mode could not be selected during recording");
    Assert((await handler.HandleAsync(StatusNotifierAction.StopRecording)).IsSuccess,
        "active recording could not be stopped");

    var immediate = new[]
    {
        StatusNotifierAction.SelectDefaultMicrophone,
        StatusNotifierAction.SelectPreviousMicrophone,
        StatusNotifierAction.SelectNextMicrophone,
        StatusNotifierAction.TranscribeFile,
        StatusNotifierAction.OpenModes,
        StatusNotifierAction.OpenHistory,
        StatusNotifierAction.OpenSettings,
        StatusNotifierAction.OpenHelp,
        StatusNotifierAction.OpenSupport,
        StatusNotifierAction.SendFeedback,
        StatusNotifierAction.Show,
        StatusNotifierAction.Hide,
        StatusNotifierAction.Quit,
    };
    foreach (var action in immediate)
        Assert((await handler.HandleAsync(action)).IsSuccess, $"{action} did not route");

    Assert(target.Events.SequenceEqual([
        "start", "mode:" + FakeTrayTarget.KnownMode, "stop", "mic-default", "mic-previous", "mic-next", "file", "modes", "history",
        "settings", "help", "support", "feedback", "show", "hide", "quit"]),
        "typed tray action mapping changed");

    target.Importing = true;
    Assert((await handler.HandleAsync(StatusNotifierAction.StartRecording)).Error?.Code == "tray.unsafe_state",
        "recording overlapped an import");
    target.Importing = false;

    var blockedTarget = new FakeTrayTarget { StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
    using var blockedHandler = blockedTarget.CreateHandler();
    var pendingStart = blockedHandler.HandleAsync(StatusNotifierAction.StartRecording);
    Assert((await blockedHandler.HandleAsync(StatusNotifierAction.SelectDefaultMicrophone)).Error?.Code == "tray.busy",
        "overlapping state mutation was not refused");
    Assert((await blockedHandler.HandleAsync(StatusNotifierAction.Show)).IsSuccess,
        "window recovery was blocked by a long-running action");
    blockedTarget.StartGate.SetResult();
    Assert((await pendingStart).IsSuccess, "blocked start did not complete");

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    Assert((await blockedHandler.HandleAsync(StatusNotifierAction.StopRecording, cancelled.Token)).Error?.Code == "tray.cancelled",
        "pre-cancelled tray action escaped the handler");
    handler.Dispose();
    Assert((await handler.HandleAsync(StatusNotifierAction.Show)).Error?.Code == "tray.disposed",
        "disposed handler accepted an action");
}

// A Select Mode click reaches the handler with an id the tray service resolved from its own
// snapshot. The handler still refuses a missing id, an empty id, a pick during onboarding,
// and a mode that was deleted after the publish, and it never takes the operation lock.
static async Task TrayModeSelectionIsValidated()
{
    var target = new FakeTrayTarget();
    using var handler = target.CreateHandler();
    Assert((await handler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode))).Error?.Code
        == "tray.action_unknown", "a mode click without an id was accepted");
    Assert((await handler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, Guid.Empty))).Error?.Code
        == "tray.action_unknown", "an empty mode id was accepted");
    Assert((await handler.HandleAsync(StatusNotifierAction.SelectMode)).Error?.Code == "tray.action_unknown",
        "the bare SelectMode action routed without an id");
    Assert((await handler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, Guid.NewGuid()))).Error?.Code
        == "tray.unsafe_state", "a deleted mode was reported as selected");
    target.OnboardingOpen = true;
    Assert((await handler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, FakeTrayTarget.KnownMode))).Error?.Code
        == "tray.unsafe_state", "a mode was selected while onboarding was open");
    target.OnboardingOpen = false;
    Assert(target.Events.Count == 0, "a refused mode click reached the window");

    var blocked = new FakeTrayTarget { StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
    using var blockedHandler = blocked.CreateHandler();
    var pendingStart = blockedHandler.HandleAsync(StatusNotifierAction.StartRecording);
    Assert((await blockedHandler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, FakeTrayTarget.KnownMode))).IsSuccess,
        "a mode pick waited on a long-running recording start");
    blocked.StartGate.SetResult();
    await pendingStart;

    var throwing = new FakeTrayTarget { ThrowOnSelect = true };
    using var throwingHandler = throwing.CreateHandler();
    Assert((await throwingHandler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, FakeTrayTarget.KnownMode))).Error?.Code
        == "tray.action_failed", "a throwing mode pick escaped the handler");
    handler.Dispose();
    Assert((await handler.HandleAsync(new StatusNotifierActionEventArgs(StatusNotifierAction.SelectMode, FakeTrayTarget.KnownMode))).Error?.Code
        == "tray.disposed", "a disposed handler selected a mode");
}

static Task TrayMicrophoneSelectionIsDeterministic()
{
    var devices = new[]
    {
        new AudioInputDevice("z-id", "Private microphone name"),
        new AudioInputDevice("a-id", "Another private name"),
        new AudioInputDevice("m-id", "Default private name", true),
    };
    Assert(LinuxTrayMicrophoneSelector.SelectDefault(devices)?.Id == "m-id",
        "default microphone was not selected by stable identity");
    Assert(LinuxTrayMicrophoneSelector.SelectAdjacent(devices, "m-id", 1)?.Id == "z-id",
        "next microphone order was not deterministic");
    Assert(LinuxTrayMicrophoneSelector.SelectAdjacent(devices, "m-id", -1)?.Id == "a-id",
        "previous microphone order was not deterministic");
    Assert(LinuxTrayMicrophoneSelector.SelectAdjacent(devices, "missing", 1)?.Id == "z-id",
        "unknown selection did not recover from the default microphone");
    Assert(LinuxTrayMicrophoneSelector.SelectAdjacent([], null, 1) is null,
        "empty microphone list produced a selection");
    // #2408: a virtual OS default gives way to the first non-virtual input, in enumeration order.
    var virtualDefault = new[]
    {
        new AudioInputDevice("a-cable", "VB-Cable Virtual Source", true),
        new AudioInputDevice("z-mic", "Built-in Audio Analog Stereo"),
        new AudioInputDevice("m-mic", "HD Pro Webcam C920"),
    };
    Assert(LinuxTrayMicrophoneSelector.SelectDefault(virtualDefault)?.Id == "z-mic",
        "the tray's Default picked a virtual OS default over a physical input");
    Assert(LinuxTrayMicrophoneSelector.SelectAdjacent(virtualDefault, null, 1)?.Id == "a-cable",
        "unknown selection did not step on from the automatic pick (z-mic, then wraps to a-cable)");
    Assert(LinuxTrayMicrophoneSelector.SelectDefault([new AudioInputDevice("a-cable", "VB-Cable Virtual Source", true)])?.Id == "a-cable",
        "an all-virtual machine did not keep the OS default");
    return Task.CompletedTask;
}

static Task ShortcutRecorderRulesJudgeTheKey()
{
    // Evaluate takes no role and no session: the hazard is a property of the KEY, so every one of
    // these verdicts holds for all five recorder boxes -- toggle, cancel, changeMode, streaming
    // and push-to-talk alike -- and on Xorg and Wayland alike. That is enforced by the signature,
    // which is why there is no role argument to pin.

    // Every key MainWindow.MapShortcutKey can emit that ordinary typing also produces. Bare, each
    // one fires the action on a normal keystroke: consumed by XGrabKey on Xorg (#628) and left in
    // place but still firing under the evdev reader on Wayland.
    string[] typingKeys =
    [
        "A", "Z", "Digit0", "Digit9", "Space", "Enter", "Tab", "Backspace", "Delete", "Insert",
        "Home", "End", "PageUp", "PageDown", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight",
        "Period", "Comma", "Minus", "Equal", "Slash", "Backslash", "Semicolon", "Quote",
        "LeftBracket", "RightBracket", "Grave",
    ];
    foreach (var key in typingKeys)
        Assert(LinuxShortcutRecorderRules.Evaluate(0, key) == ShortcutRecorderVerdict.TypingKey,
            $"a bare {key} was accepted; ordinary typing produces it, so the action would fire while the user types");

    // The dedicated keys, which ordinary typing never produces. Both backends can bind them
    // (X11GlobalShortcutService.cs:246,251 and EvdevShortcutMapper.MapKey), a bare F13 toggle was
    // accepted on main, and bare Escape is the shipped cancel default (SettingsViewModel.cs:348).
    foreach (var key in new[] { "F1", "F5", "F10", "F11", "F12", "F13", "F24", "Escape" })
        Assert(LinuxShortcutRecorderRules.Evaluate(0, key) == ShortcutRecorderVerdict.Accept,
            $"a bare {key} was refused; it is a dedicated key, accepted on main, and refusing it makes a working shortcut unrecordable");
    // "F" alone and "F25" are not in the allow-list, so the parse cannot be widened by accident.
    foreach (var key in new[] { "F", "F0", "F25", "F99" })
        Assert(LinuxShortcutRecorderRules.Evaluate(0, key) == ShortcutRecorderVerdict.TypingKey,
            $"{key} was treated as a function key");

    // Any modifier at all makes the chord deliberate, whatever the key.
    foreach (var key in new[] { "A", "Space", "Grave", "F13", "Escape" })
        Assert(LinuxShortcutRecorderRules.Evaluate(1, key) == ShortcutRecorderVerdict.Accept,
            $"{key} with one modifier was refused");
    Assert(LinuxShortcutRecorderRules.Evaluate(2, "A") == ShortcutRecorderVerdict.Accept,
        "a key with two modifiers was refused");

    // The modifier-only rules are exactly main's and this change does not touch them.
    Assert(LinuxShortcutRecorderRules.Evaluate(0, "") == ShortcutRecorderVerdict.Ignore,
        "nothing held stopped being silently ignored");
    Assert(LinuxShortcutRecorderRules.Evaluate(1, "") == ShortcutRecorderVerdict.SingleModifier,
        "a single bare modifier stopped being refused");
    foreach (var count in new[] { 2, 3 })
        Assert(LinuxShortcutRecorderRules.Evaluate(count, "") == ShortcutRecorderVerdict.Accept,
            $"a deliberate {count}-modifier chord was refused; Ctrl+Alt is the shipped toggle default");
    return Task.CompletedTask;
}

static Task ShortcutStartPermissionMessages()
{
    using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    var join = LinuxShortcutStartMessages.Describe(
        new PlatformError(EvdevErrorCodes.PermissionDenied, "platform text"), strings.GetRequired);
    Assert(join.Contains("sudo usermod -aG hyperwhisper-input $USER", StringComparison.Ordinal),
        $"the not-a-member banner does not give the exact usermod command: {join}");
    Assert(join.Contains("log out and back in", StringComparison.Ordinal),
        "the not-a-member banner does not say to log out and back in");

    var relogin = LinuxShortcutStartMessages.Describe(
        new PlatformError(EvdevErrorCodes.PermissionRelogin, "platform text"), strings.GetRequired);
    Assert(relogin.Contains("Log out and back in", StringComparison.Ordinal),
        $"the already-a-member banner does not say to log out and back in: {relogin}");
    Assert(!relogin.Contains("usermod", StringComparison.Ordinal),
        "the already-a-member banner tells the user to join a group they are already in");

    var rules = LinuxShortcutStartMessages.Describe(
        new PlatformError(EvdevErrorCodes.PermissionRules, "platform text"), strings.GetRequired);
    Assert(rules.Contains("sudo udevadm control --reload-rules && sudo udevadm trigger --subsystem-match=input && sudo udevadm trigger --subsystem-match=misc --sysname-match=uinput", StringComparison.Ordinal),
        $"the rule-not-applied banner does not give the exact udevadm commands: {rules}");
    Assert(rules.Contains("restart HyperWhisper", StringComparison.Ordinal),
        "the rule-not-applied banner does not say to restart HyperWhisper");
    Assert(!rules.Contains("usermod", StringComparison.Ordinal) && !rules.Contains("log out", StringComparison.OrdinalIgnoreCase),
        "the rule-not-applied banner tells a member to join or log in again, which cannot restore access");

    // Every other failure keeps the platform text the banner shows today.
    foreach (var code in new[] { "evdev_unavailable", "evdev_enumeration_failed", "x11_grab_failed" })
    {
        Assert(LinuxShortcutStartMessages.MessageKey(code) is null, $"{code} was given a permission message");
        Assert(LinuxShortcutStartMessages.Describe(new PlatformError(code, "No readable keyboard event devices were found."),
                strings.GetRequired) == "No readable keyboard event devices were found.",
            $"{code} lost its platform message");
    }
    return Task.CompletedTask;
}

static Task ShortcutRecorderVerdictsCarryMessages()
{
    // OnShortcutBoxKeyDown has no per-verdict arm any more: it refuses everything that is not
    // Accept and asks ErrorMessageKey what to paint. That only fails safely if every rejecting
    // verdict names a key AND the key is in the catalogue, so enumerate the enum rather than
    // hand-listing the members a future change would forget to extend.
    using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    foreach (var verdict in Enum.GetValues<ShortcutRecorderVerdict>())
    {
        var messageKey = LinuxShortcutRecorderRules.ErrorMessageKey(verdict);
        if (verdict is ShortcutRecorderVerdict.Accept or ShortcutRecorderVerdict.Ignore)
        {
            Assert(messageKey is null,
                $"{verdict} writes or ignores the chord and must paint nothing, but it names {messageKey}");
            continue;
        }
        Assert(messageKey is not null,
            $"the {verdict} verdict refuses a chord with no message, so the recorder would refuse silently; add a key to LinuxShortcutRecorderRules.ErrorMessageKey");
        var message = strings.GetRequired(messageKey!);
        Assert(!string.IsNullOrWhiteSpace(message), $"{verdict} maps to blank catalogue entry {messageKey}");
        // The user is told what to press, not told to press a modifier on its own: Evaluate judges
        // every KeyDown alone, so "hold Ctrl and press the key again" walks the user into the
        // singleModifier refusal on the very next press.
        Assert(!message.Contains("again", StringComparison.OrdinalIgnoreCase),
            $"{messageKey} asks for a second press; every KeyDown is judged on its own, so that instruction paints a contradictory refusal");
    }
    return Task.CompletedTask;
}

static Task ShortcutRecorderRulesReplayTheSharedVectors()
{
    // shared-conformance/shortcut-rules-vectors.json: the core's verdicts, which Evaluate now asks
    // for. Rust, macOS, shared-dotnet and the Windows smoke tests replay the same file.
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "shared-conformance", "shortcut-rules-vectors.json")))
        directory = directory.Parent;
    Assert(directory is not null, "shared-conformance/shortcut-rules-vectors.json was not found above the test output");
    using var document = System.Text.Json.JsonDocument.Parse(
        File.ReadAllBytes(Path.Combine(directory!.FullName, "shared-conformance", "shortcut-rules-vectors.json")));
    var rows = 0;
    foreach (var row in document.RootElement.GetProperty("verdicts").EnumerateArray())
    {
        var count = row.GetProperty("modifierCount").GetInt32();
        var key = row.GetProperty("key").GetString()!;
        var expected = row.GetProperty("verdict").GetString() switch
        {
            "accept" => ShortcutRecorderVerdict.Accept,
            "ignore" => ShortcutRecorderVerdict.Ignore,
            "singleModifier" => ShortcutRecorderVerdict.SingleModifier,
            "typingKey" => ShortcutRecorderVerdict.TypingKey,
            var other => throw new InvalidOperationException($"unknown verdict {other}"),
        };
        var actual = LinuxShortcutRecorderRules.Evaluate(count, key);
        Assert(actual == expected, $"Evaluate({count}, \"{key}\") gave {actual}, the vectors say {expected}");
        rows++;
    }
    Assert(rows >= 15, $"only {rows} verdict rows were replayed");
    return Task.CompletedTask;
}

static Task ModeCyclingIsDeterministic()
{
    var alpha = new Mode { Id = Guid.Parse("00000000-0000-0000-0000-000000000003"), Name = "Alpha", SortOrder = 1 };
    var beta = new Mode { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), Name = "beta", SortOrder = 1 };
    var first = new Mode { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), Name = "Last by name", SortOrder = 0 };
    var modes = new[] { beta, first, alpha };
    var activeRecordingModeSnapshot = first;

    Assert(ReferenceEquals(LinuxModeCycler.Next(modes, null), first), "no selection did not choose the first ordered mode");
    Assert(ReferenceEquals(LinuxModeCycler.Next(modes, first), alpha), "sort/name ordering changed");
    Assert(ReferenceEquals(LinuxModeCycler.Next(modes, alpha), beta), "case-insensitive name ordering changed");
    Assert(ReferenceEquals(LinuxModeCycler.Next(modes, beta), first), "mode cycle did not wrap");
    Assert(ReferenceEquals(activeRecordingModeSnapshot, first),
        "cycling a future mode changed the active recording snapshot");
    Assert(ReferenceEquals(LinuxModeCycler.Next(modes, new Mode { Id = Guid.NewGuid() }), first),
        "unknown selection did not recover at the first mode");
    Assert(LinuxModeCycler.Next(Array.Empty<Mode>(), null) is null, "empty mode list produced a selection");
    return Task.CompletedTask;
}

/// <summary>
/// #692's numbers, pinned where they can be checked without an X server. The markup guard can only
/// assert that the field is WIRED and the smoke probe needs a real window, so before this the clamp
/// could be raised to 655350, or a negative entry turned into a committed port 0, with the whole
/// cheap suite still green.
/// </summary>
static Task LocalApiPortEntryRules()
{
    var german = CultureInfo.GetCultureInfo("de-DE").NumberFormat;
    var english = CultureInfo.GetCultureInfo("en-US").NumberFormat;

    // The fault itself: "70000" bound 7000 because the control swallowed it. The nearest legal
    // port is what commits, and it is what goes back on screen.
    Assert(LocalApiPortEntry.Committed(70000m) == 65535, "an out-of-range port no longer clamps to 65535");
    Assert(LocalApiPortEntry.Committed(65536m) == 65535, "one past the ceiling no longer clamps");
    Assert(LocalApiPortEntry.Committed(65535m) == 65535, "the ceiling itself is no longer accepted");
    Assert(LocalApiPortEntry.Committed(51671m) == 51671, "an ordinary port no longer commits unchanged");

    // Refusals restore the stored port. Clamping the low end instead lands on 0, which is a
    // different feature: the server binds an ephemeral port and rewrites local-api.json on every
    // launch, so a stray minus sign would quietly break every MCP client pinned to the old number.
    Assert(LocalApiPortEntry.Committed(-1m) is null, "a negative port is no longer refused");
    Assert(LocalApiPortEntry.Committed(null) is null, "an unreadable or empty entry is no longer refused");

    // ...but a typed 0 is NOT a refusal. Minimum="0" is in the markup, the row's label offers the
    // fallback, and the host binds an ephemeral port for it on purpose.
    Assert(LocalApiPortEntry.Committed(0m) == 0, "port 0 is no longer the documented ephemeral bind");

    // The entry is read the way the CONTROL reads it, NumberStyles.Any against its own format.
    // Anything narrower silently reverts text the field accepted before #692 was fixed.
    Assert(LocalApiPortEntry.Parse("8.080", german) == 8080m, "a group-separated German entry no longer reads as 8080");
    Assert(LocalApiPortEntry.Parse("8,080", english) == 8080m, "a group-separated English entry no longer reads as 8080");
    Assert(LocalApiPortEntry.Parse(" 8080 ", english) == 8080m, "a padded entry no longer reads");
    Assert(LocalApiPortEntry.Parse("-1", english) == -1m, "a negative entry no longer keeps its sign for the refusal");
    Assert(LocalApiPortEntry.Parse("", english) is null, "an empty entry no longer reads as refused");
    Assert(LocalApiPortEntry.Parse("八千", english) is null, "an unreadable entry no longer reads as refused");
    Assert(LocalApiPortEntry.Committed(LocalApiPortEntry.Parse("70000", english)) == 65535,
        "the two halves no longer meet on the issue's own entry");
    return Task.CompletedTask;
}

static async Task ToggleOwnsSafeInjectionLifecycle()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default).IsSuccess, "configure failed");

    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    await UntilAsync(() => fixture.Recording.StartCount == 1);
    Assert(fixture.Injection.Events.SequenceEqual(["capture", "session-start"]), "start lifecycle order changed");

    fixture.Shortcuts.Release(LinuxInteractionCoordinator.ToggleActionName);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    await UntilAsync(() => fixture.Recording.StopCount == 1);
    Assert(fixture.Injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-scheduled"]),
        "stop lifecycle order changed");
}

static async Task FailedStartRestoresImmediately()
{
    var fixture = new InteractionFixture();
    fixture.Recording.StartResult = PlatformResult.Failure("recording.failed", "failed");
    using var coordinator = fixture.Create();
    PlatformError? failure = null;
    coordinator.OperationFailed += (_, error) => failure = error;
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default).IsSuccess, "configure failed");
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    await UntilAsync(() => failure is not null);
    Assert(failure?.Code == "recording.failed", "original failure was not surfaced");
    Assert(fixture.Injection.Events.SequenceEqual(["capture", "session-start", "session-end", "restore-now"]),
        "failed start did not unwind injection state");
}

static async Task StopExceptionUnwindsInjection()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default).IsSuccess, "configure failed");
    await coordinator.StartRecordingAsync();
    fixture.Recording.ThrowOnStop = true;
    await coordinator.StopRecordingAsync();
    Assert(fixture.Injection.Events[^2..].SequenceEqual(["restore-now", "session-end"]),
        "stop exception left clipboard or target session active");
}

static async Task SecureCompletionPreservesClipboard()
{
    var fixture = new InteractionFixture();
    fixture.Recording.StopOutcome = new(PlatformResult.Success(), RestoreClipboard: false);
    using var coordinator = fixture.Create();
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default).IsSuccess, "configure failed");
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    await UntilAsync(() => fixture.Recording.IsActive);
    fixture.Shortcuts.Release(LinuxInteractionCoordinator.ToggleActionName);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    await UntilAsync(() => fixture.Recording.StopCount == 1);
    Assert(!fixture.Injection.Events.Contains("restore-scheduled"), "secure-field clipboard would be overwritten");
}

static async Task PushToTalkStartsStopsAndCancels()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default with
    {
        PushToTalk = new PushToTalkConfiguration(PushToTalkMode.Modifier, ModifierSide.LeftAlt)
    }).IsSuccess, "configure failed");
    fixture.PushToTalk.RaisePressed();
    await UntilAsync(() => fixture.Recording.StartCount == 1);
    fixture.PushToTalk.RaiseReleased();
    await UntilAsync(() => fixture.Recording.StopCount == 1);

    fixture.PushToTalk.RaisePressed();
    await UntilAsync(() => fixture.Recording.StartCount == 2);
    fixture.PushToTalk.RaiseInterfered();
    await UntilAsync(() => fixture.Recording.CancelCount == 1);
    Assert(fixture.Injection.Events[^2..].SequenceEqual(["session-end", "restore-now"]),
        "PTT interference did not safely cancel");
}

static Task ConflictingShortcutsAreRejected()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    var shortcut = LinuxInteractionConfiguration.Default.ToggleShortcut;
    var result = coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default with
    {
        PushToTalk = new PushToTalkConfiguration(PushToTalkMode.CustomShortcut, CustomShortcut: shortcut)
    });
    Assert(result.IsFailure && result.Error?.Code == "interaction.shortcut_conflict", "shortcut conflict accepted");
    return Task.CompletedTask;
}

static async Task ReconfigurationDoesNotDuplicateReaders()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default).IsSuccess, "first configure failed");
    Assert(coordinator.ConfigureAndStart(LinuxInteractionConfiguration.Default with
    {
        ClipboardRestoreDelay = TimeSpan.FromSeconds(2)
    }).IsSuccess, "second configure failed");
    Assert(fixture.Shortcuts.StartCount == 1, "reconfiguration started a duplicate shortcut reader");
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ToggleActionName);
    await UntilAsync(() => fixture.Recording.StartCount == 1);
    Assert(fixture.Recording.StartCount == 1, "reconfiguration duplicated event handlers");
}

static async Task InteractionActionsAreAtomicAndContentFree()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    var configuration = InteractionConfiguration();
    Assert(coordinator.ConfigureAndStart(configuration).IsSuccess, "interaction action registration failed");
    Assert(fixture.Shortcuts.Current.Keys.Order().SequenceEqual(new[]
    {
        LinuxInteractionCoordinator.CancelActionName,
        LinuxInteractionCoordinator.ChangeModeActionName,
        LinuxInteractionCoordinator.ToggleActionName,
    }.Order()), "named interaction actions were not registered atomically");

    var modeChanges = 0;
    coordinator.ChangeModeRequested += (_, args) =>
    {
        Assert(ReferenceEquals(args, EventArgs.Empty), "mode callback exposed input details");
        throw new InvalidOperationException("subscriber isolation");
    };
    coordinator.ChangeModeRequested += (_, _) => modeChanges++;
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ChangeModeActionName);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ChangeModeActionName);
    Assert(modeChanges == 1, "repeated mode key-down was not suppressed");
    fixture.Shortcuts.Release(LinuxInteractionCoordinator.ChangeModeActionName);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.ChangeModeActionName);
    Assert(modeChanges == 2, "released mode shortcut could not be used again");

    fixture.Recording.SetActive(true);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.CancelActionName);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.CancelActionName);
    await UntilAsync(() => fixture.Recording.CancelCount == 1);
    fixture.Shortcuts.EmitRaw("raw-key-material", new(ShortcutModifiers.Meta, new("Q")));
    Assert(modeChanges == 2 && fixture.Recording.CancelCount == 1,
        "unregistered raw input escaped the named-action boundary");
}

static Task UnsafePersistentCancelIsRejected()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    var result = coordinator.ConfigureAndStart(InteractionConfiguration() with
    {
        CancelShortcut = new(ShortcutModifiers.None, new("Escape")),
    });
    Assert(result.IsFailure && result.Error?.Code == "interaction.cancel_shortcut_unsafe",
        "persistent unmodified cancel shortcut was accepted");
    Assert(fixture.Shortcuts.RegistrationCount == 0,
        "unsafe cancel shortcut reached the global registration backend");
    return Task.CompletedTask;
}

static async Task InteractionRegistrationRollback()
{
    var fixture = new InteractionFixture();
    using var coordinator = fixture.Create();
    var original = InteractionConfiguration();
    Assert(coordinator.ConfigureAndStart(original).IsSuccess, "initial interaction registration failed");
    fixture.Shortcuts.FailNextName = LinuxInteractionCoordinator.ChangeModeActionName;
    var replacement = original with
    {
        ToggleShortcut = new(ShortcutModifiers.Control, new("F8")),
        CancelShortcut = new(ShortcutModifiers.Control, new("F9")),
        ChangeModeShortcut = new(ShortcutModifiers.Control, new("F10")),
    };
    var result = coordinator.ConfigureAndStart(replacement);
    Assert(result.IsFailure, "simulated live registration failure was accepted");
    Assert(fixture.Shortcuts.RegistrationCount == 3,
        "failed replacement did not trigger an atomic prior-binding restore");
    Assert(fixture.Shortcuts.Current[LinuxInteractionCoordinator.ToggleActionName] == original.ToggleShortcut
        && fixture.Shortcuts.Current[LinuxInteractionCoordinator.CancelActionName] == original.CancelShortcut
        && fixture.Shortcuts.Current[LinuxInteractionCoordinator.ChangeModeActionName] == original.ChangeModeShortcut,
        "failed replacement left partial shortcuts active");
    fixture.Recording.SetActive(true);
    fixture.Shortcuts.Press(LinuxInteractionCoordinator.CancelActionName);
    await UntilAsync(() => fixture.Recording.CancelCount == 1);
}

static LinuxInteractionConfiguration InteractionConfiguration() => new(
    new(ShortcutModifiers.Control | ShortcutModifiers.Shift, new("Space")),
    new(PushToTalkMode.Disabled),
    TimeSpan.FromMilliseconds(750),
    new(ShortcutModifiers.Control, new("Escape")),
    new(ShortcutModifiers.Control | ShortcutModifiers.Shift, new("Period")));

static Task ClipboardRestoreRespectsOutcome()
{
    Assert(!InteractionStopOutcome.FromInjection(PlatformResult.Success(), TextInjectionOutcome.SecureFieldSkipped, true).RestoreClipboard,
        "secure-field clipboard would be restored");
    Assert(InteractionStopOutcome.FromInjection(PlatformResult.Success(), TextInjectionOutcome.Pasted, true).RestoreClipboard,
        "pasted outcome ignored restore preference");
    Assert(InteractionStopOutcome.FromInjection(PlatformResult.Success(), TextInjectionOutcome.CopiedToClipboard, true).RestoreClipboard,
        "copied outcome ignored restore preference");
    Assert(!InteractionStopOutcome.FromInjection(PlatformResult.Success(), TextInjectionOutcome.Pasted, false).RestoreClipboard,
        "disabled restore preference was ignored");
    return Task.CompletedTask;
}

static async Task ContextCaptureSkipsDisabledOcr()
{
    var provider = new FakeContextProvider { Result = PlatformResult<ApplicationContextSnapshot?>.Success(
        new ApplicationContextSnapshot { ProcessName = "terminal", WindowTitle = "shell" }) };
    var ocr = new FakeOcr();
    var coordinator = new LinuxContextCaptureCoordinator(provider, ocr);
    var outcome = await coordinator.CaptureAsync(false);
    Assert(outcome.Snapshot?.ProcessName == "terminal" && ocr.Calls == 0, "disabled OCR was invoked");
}

static async Task OcrSurvivesUnavailableContext()
{
    var provider = new FakeContextProvider
    {
        Result = PlatformResult<ApplicationContextSnapshot?>.Failure("context.unavailable", "unavailable")
    };
    var ocr = new FakeOcr { Result = PlatformResult<string?>.Success("  visible words  ") };
    var outcome = await new LinuxContextCaptureCoordinator(provider, ocr).CaptureAsync(true);
    Assert(outcome.ContextFailure?.Code == "context.unavailable", "context failure was lost");
    Assert(outcome.Snapshot?.ScreenOcrText == "visible words", "OCR was lost without app context");
}

static async Task ContextSurvivesOcrFailure()
{
    var provider = new FakeContextProvider { Result = PlatformResult<ApplicationContextSnapshot?>.Success(
        new ApplicationContextSnapshot { ProcessName = "editor" }) };
    var ocr = new FakeOcr { Result = PlatformResult<string?>.Failure("ocr.denied", "denied") };
    var outcome = await new LinuxContextCaptureCoordinator(provider, ocr).CaptureAsync(true);
    Assert(outcome.Snapshot?.ProcessName == "editor", "context was lost after OCR failure");
    Assert(outcome.OcrFailure?.Code == "ocr.denied", "OCR failure was lost");
}

static async Task LiveRowNamesTheStreamingModel()
{
    // HyperWhisper Cloud live on its default tier: the relay serves Deepgram's live model.
    var cloudLabel = LinuxLiveTranscriptionFinalizer.ModelLabelFor(
        new LiveTranscriptionConfig(LiveTranscriptionProvider.HyperWhisperCloud, CloudTier: "deepgramNova3"));
    var transcript = new Transcript { Status = TranscriptStatus.Processing, Text = "processing" };
    var history = new FakeHistory(transcript);
    // The mode is on-device; the row must still name the streaming model, not the mode's.
    var mode = new Mode { Name = "Local", ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" };
    var result = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
        "live words", transcript, mode, null, new ThrowingPostProcessor(),
        new FakeTextInjection(), history, new TranscriptionWorkflowRequest(), modelLabel: cloudLabel);
    Assert(result.Result.IsSuccess, "live finalization failed");
    Assert(history.Updated?.TranscriptionRoute == "hyperwhisperCloud" && history.Updated.TranscriptionVendor == "deepgram"
        && history.Updated.TranscriptionModelId == "nova-3-general",
        $"the live row saved {history.Updated?.TranscriptionRoute} / {history.Updated?.TranscriptionVendor} / {history.Updated?.TranscriptionModelId}");

    // On-device Parakeet live names the Linux catalog's model.
    var local = LinuxLiveTranscriptionFinalizer.ModelLabelFor(
        new LiveTranscriptionConfig(LiveTranscriptionProvider.ParakeetLocal, Model: "parakeet-v2"));
    Assert(local is { Route: HyperWhisper.PortableApplication.TranscriptionRoute.OnDevice, VendorName: "NVIDIA", ModelId: "parakeet-v2" }
        && local.ModelName != "parakeet-v2", $"parakeet live label read {local?.Route} / {local?.VendorName} / {local?.ModelName}");
}

static async Task LivePostProcessingFailurePersistsRaw()
{
    var transcript = new Transcript { Status = TranscriptStatus.Processing, Text = "processing" };
    var history = new FakeHistory(transcript);
    var mode = new Mode { Name = "Local", PostProcessingMode = 2, PostProcessingProvider = "local_llm" };
    var result = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
        "  Ray raw transcript  ", transcript, mode, null, new ThrowingPostProcessor(),
        new FakeTextInjection(), history, new TranscriptionWorkflowRequest());
    Assert(result.Result.IsSuccess, "post-processing exception failed live transcription");
    Assert(history.Updated?.Status == TranscriptStatus.Completed, "history remained Processing");
    Assert(history.Updated?.Text == "Ray raw transcript" && history.Updated.PostProcessedText is null,
        "raw transcript fallback was not persisted");

    var cloudTranscript = new Transcript { Status = TranscriptStatus.Processing, Text = "processing" };
    var cloudHistory = new FakeHistory(cloudTranscript);
    var cloudMode = new Mode { Name = "Cloud", PostProcessingMode = 1, PostProcessingProvider = "anthropic" };
    var cloudResult = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
        "  Ray cloud raw transcript  ", cloudTranscript, cloudMode, null, new ThrowingPostProcessor(),
        new FakeTextInjection(), cloudHistory, new TranscriptionWorkflowRequest());
    Assert(cloudResult.Result.IsSuccess && cloudHistory.Updated?.Text == "Ray cloud raw transcript"
        && cloudHistory.Updated.PostProcessedText is null,
        "cloud post-processing failure did not preserve live raw transcript");
}

static async Task LiveOutputProcessingMatchesBatch()
{
    var transcript = new Transcript { Status = TranscriptStatus.Processing, Text = "processing" };
    var history = new FakeHistory(transcript);
    var injection = new FakeTextInjection();
    var mode = new Mode { Name = "Output", PostProcessingMode = 0, RemoveTrailingPeriod = true };
    var result = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
        "Um, I think API uses new line hyper whisper.", transcript, mode, null,
        new ThrowingPostProcessor(), injection, history,
        new TranscriptionWorkflowRequest(
            Language: "en",
            SelectedMode: mode,
            VocabularyReplacements: [new("hyper whisper", "HyperWhisper")],
            ModeVocabularyReplacements: [new("uses", "USES")],
            OutputOptions: new SpeechOutputProcessingOptions(
                RemoveFillerWords: true,
                RemoveTrailingPeriod: true,
                AutocapitalizeInsert: true),
            CursorContext: PortableCursorContext.MidSentence));
    Assert(result.Result.IsSuccess && history.Updated?.TranscribedText
        == "Um, I think API uses new line hyper whisper.", "live raw transcript was not preserved");
    Assert(history.Updated?.Text == "I think API USES \n\n HyperWhisper."
        && injection.InjectedText == "I think API USES \n\n HyperWhisper ",
        "live finalization diverged from batch ordered transcript/injection processing");
}

static async Task LiveAutoPasteOffCopiesAndPersists()
{
    var transcript = new Transcript { Status = TranscriptStatus.Processing, Text = "processing" };
    var history = new FakeHistory(transcript);
    var injection = new FakeTextInjection();
    var mode = new Mode { Name = "Copy", PostProcessingMode = 0, RemoveTrailingPeriod = true };
    var result = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
        "I’ll use API.", transcript, mode, null, new ThrowingPostProcessor(), injection, history,
        new TranscriptionWorkflowRequest(
            Language: "en",
            SelectedMode: mode,
            OutputOptions: new SpeechOutputProcessingOptions(
                RemoveFillerWords: false,
                RemoveTrailingPeriod: true,
                AutocapitalizeInsert: true),
            PasteResultText: false,
            CursorContext: PortableCursorContext.MidSentence));
    Assert(result.Result.IsSuccess && result.InjectionOutcome == TextInjectionOutcome.CopiedToClipboard,
        "live auto-paste off did not return copied outcome");
    Assert(injection.InjectedText is null && injection.CopiedText == "I’ll use API ",
        "live auto-paste off injected or copied the wrong text");
    Assert(history.Updated?.Text == "I’ll use API." && history.Updated.Status == TranscriptStatus.Completed,
        "live auto-paste off did not persist transcript history");
}

static async Task LiveDeliveredFinalIsNotDuplicated()
{
    var transcript = new Transcript { Status = TranscriptStatus.Processing, Text = "processing" };
    var history = new FakeHistory(transcript);
    var injection = new FakeTextInjection();
    var result = await LinuxLiveTranscriptionFinalizer.FinalizeAndPersistAsync(
        "already pasted", transcript, new Mode { Name = "Live" }, null,
        new ThrowingPostProcessor(), injection, history, new TranscriptionWorkflowRequest(),
        deliveredOutcome: TextInjectionOutcome.Pasted);
    Assert(result.Result.IsSuccess && result.InjectionOutcome == TextInjectionOutcome.Pasted,
        "pre-delivered live outcome was lost");
    Assert(injection.InjectedText is null && injection.CopiedText is null,
        "live final text was injected a second time at stop");
    Assert(history.Updated?.Text == "already pasted", "pre-delivered live transcript was not persisted");
}

static Task LiveSinkForwardsUpdates()
{
    var sink = new LinuxLiveTranscriptSink();
    var updates = new List<LiveTranscriptUpdate>();
    sink.TranscriptReceived += (_, _) => throw new InvalidOperationException("subscriber");
    sink.TranscriptReceived += (_, update) => updates.Add(update);
    sink.OnTranscript(new(" partial ", false));
    sink.OnTranscript(new(" final ", true));
    Assert(updates.SequenceEqual(new[]
    {
        new LiveTranscriptUpdate("partial", false),
        new LiveTranscriptUpdate("final", true),
    }), "production live sink lost or altered transcript update semantics");
    return Task.CompletedTask;
}

static Task CloudProviderStorageRoutes()
{
    var expected = new[]
    {
        "openai", "anthropic", "groq", "grok", "gemini", "cerebras", "mistral",
        "hyperwhispercloud", "hyperwhisper", "hyperwhisper_cloud",
    };
    foreach (var value in expected)
        Assert(LinuxPostProcessingRouter.TryResolveProvider(value, out _, out var endpointId) && endpointId is null,
            $"cloud post-processing provider {value} was not resolved");
    var id = Guid.NewGuid();
    Assert(LinuxPostProcessingRouter.TryResolveProvider($"custom:{id:D}", out var custom, out var resolved)
        && custom == HyperWhisper.CloudPostProcessing.CloudPostProcessingProvider.Custom && resolved == id,
        "custom endpoint provider was not resolved");
    Assert(!LinuxPostProcessingRouter.TryResolveProvider("unknown", out _, out _),
        "unknown cloud provider was accepted");
    return Task.CompletedTask;
}

// #1709. The mode card, the status bar, the editor and the router used to give four answers for a
// Cloud mode with no stored provider. The card and the status bar read it through the shared rule
// now: blank (including whitespace) is HyperWhisper Cloud, and a non-blank id keeps its own meaning.
static Task BlankCloudProviderReadsAsHyperWhisperCloud()
{
    foreach (var value in new string?[] { null, "", "   ", "hyperwhisper", "HyperWhisper", "hyperwhispercloud", "hyperwhisper_cloud" })
        Assert(ModeProviderLineConverter.IsHyperWhisperCloud(value),
            $"cloudProvider {(value is null ? "<null>" : $"'{value}'")} did not read as HyperWhisper Cloud");
    foreach (var value in new[] { "deepgram", "elevenlabs", "googlespeech", "microsoftazurespeech" })
        Assert(!ModeProviderLineConverter.IsHyperWhisperCloud(value),
            $"cloudProvider '{value}' read as HyperWhisper Cloud; only a blank value changes meaning");

    var statusBar = new StatusBarModelConverter();
    var explicitLabel = statusBar.Convert(
        new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", CloudAccuracyTier = "elevenLabsScribeV2" },
        typeof(string), null, CultureInfo.InvariantCulture) as string;
    foreach (var blank in new string?[] { null, "", "   " })
    {
        var label = statusBar.Convert(
            new Mode { ProviderType = "cloud", CloudProvider = blank, CloudAccuracyTier = "elevenLabsScribeV2" },
            typeof(string), null, CultureInfo.InvariantCulture) as string;
        Assert(label == explicitLabel && !string.IsNullOrWhiteSpace(label),
            $"status bar read '{label}' for a blank-provider cloud mode, not the tier label '{explicitLabel}'");
    }
    // #1908: a stored retired Grok 1.0 mode is named by its 2.0 successor, not drawn as a raw id.
    var retired = statusBar.Convert(
        new Mode { ProviderType = "cloud", CloudProvider = "grok", CloudTranscriptionModel = "grok-voice-transcribe-1.0" },
        typeof(string), null, CultureInfo.InvariantCulture) as string;
    var successor = statusBar.Convert(
        new Mode { ProviderType = "cloud", CloudProvider = "grok", CloudTranscriptionModel = "grok-voice-transcribe-2.0" },
        typeof(string), null, CultureInfo.InvariantCulture) as string;
    Assert(retired == successor && retired != "grok-voice-transcribe-1.0",
        $"status bar read '{retired}' for a stored Grok 1.0 mode, not the 2.0 label '{successor}'");
    // #1976: the status bar and the mode card both read the successor's catalog name, the card the
    // way Windows draws it ("Grok · Grok Voice Transcribe 2"), not the raw stored id.
    Assert(retired == "Grok Voice Transcribe 2",
        $"status bar read '{retired}' for a stored Grok 1.0 mode, not 'Grok Voice Transcribe 2'");
    using var strings = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    var card = new ModeProviderLineConverter(new OptionLabelConverter(strings)).Convert(
        new Mode { ProviderType = "cloud", CloudProvider = "grok", CloudTranscriptionModel = "grok-voice-transcribe-1.0" },
        typeof(string), "cloud", CultureInfo.InvariantCulture) as string;
    Assert(card is not null && card.EndsWith(" · Grok Voice Transcribe 2", StringComparison.Ordinal),
        $"mode card read '{card}' for a stored Grok 1.0 mode, not '… · Grok Voice Transcribe 2'");
    return Task.CompletedTask;
}

// macOS StorageSettingsSection.maxDurationLabel and recording/streaming.maxDuration.reachedToast,
// in English and through a translated satellite (the macOS translation with %d as {0}).
static Task MaxRecordingDurationCopy()
{
    using var english = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    var labels = new MaxRecordingDurationLabelConverter(english);
    var expected = new Dictionary<int, string>
    {
        [1200] = "20 minutes", [3600] = "1 hour", [7200] = "2 hours", [0] = "Off",
        [900] = "15 minutes", [10800] = "3 hours", [30] = "1 minutes",
    };
    foreach (var (seconds, label) in expected)
        Assert(labels.Convert(seconds, typeof(string), null, CultureInfo.InvariantCulture) as string == label,
            $"{seconds} s read '{labels.Label(seconds)}', not '{label}'");
    Assert(SettingsViewModel.MaxRecordingDurationPresets.Select(labels.Label)
        .SequenceEqual(["20 minutes", "1 hour", "2 hours", "Off"]), "the presets are not macOS' four");
    Assert(english.GetRequired("settings.storage.maxRecordingDuration.title") == "Max recording duration",
        "the row title is not the macOS one");
    Assert(english.GetRequired("settings.storage.maxRecordingDuration.subtitle")
        == "Automatically stop and transcribe recordings that run longer than this.", "the row subtitle is not the macOS one");
    Assert(english.Format("recording.maxDuration.reachedToast", 60) == "Recording stopped — 60-minute limit reached",
        "the recording toast is not the macOS one");
    Assert(english.Format("streaming.maxDuration.reachedToast", 20) == "Streaming stopped — 20-minute limit reached",
        "the streaming toast is not the macOS one");

    using var german = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("de"));
    var germanLabels = new MaxRecordingDurationLabelConverter(german);
    Assert(germanLabels.Label(7200) == "2 Stunden" && germanLabels.Label(0) == "Aus",
        $"the German picker read '{germanLabels.Label(7200)}' / '{germanLabels.Label(0)}'");
    Assert(german.Format("recording.maxDuration.reachedToast", 60) == "Aufnahme gestoppt — 60-Minuten-Limit erreicht",
        "the German toast is not the macOS translation");
    return Task.CompletedTask;
}

static async Task AudioRestorationIsNonCancelable()
{
    var environment = new FakeAudioEnvironmentSession();
    var volume = new FakeMicrophoneVolume();
    var warm = new FakeKeepWarm();
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await LinuxRecordingAudioRestorer.RestoreAsync(volume, environment, warm, "mic");
    Assert(environment.RestoreCalls == 1 && !environment.ObservedCancellationCanBeCanceled,
        "audio environment restore received a caller cancellation token");
    Assert(volume.RestoreCalls == 1 && warm.ResumeCalls == 1, "audio restoration did not complete every step");
}

// #627. `LinuxInteractionRecordingSession` used to substitute the id "default" for an absent selection,
// which makes parec omit --device and bind the PulseAudio server default source — a sink monitor on a
// box whose only sources are monitors. The batch path was saved by TranscriptionWorkflow's own
// `workflow.no_audio_device` check; streaming had none and recorded desktop audio. The gate below is
// what both kinds now consult, and the failure CODE is load-bearing twice over: the overlay mapper
// routes it to MicrophoneUnavailable by matching the substring "audio_device", and the batch workflow
// reports the same code, so a user sees one error however they started.
static Task RecordingRefusesWithoutInputDevice()
{
    foreach (var absent in new string?[] { null, "", "   " })
        Assert(LinuxRecordingInputDeviceGate.Check(absent).Error?.Code == "workflow.no_audio_device",
            $"the input device gate admitted an absent selection ({absent ?? "null"})");
    Assert(LinuxRecordingOverlayErrorMapper.FromCode(LinuxRecordingInputDeviceGate.NoDeviceCode, transcription: false)
        == LinuxRecordingOverlayError.MicrophoneUnavailable,
        "the refusal code no longer reaches the microphone-unavailable overlay");
    var selected = LinuxRecordingInputDeviceGate.Check("alsa_input.pci-0000_00_1f.3.analog-stereo");
    Assert(selected.IsSuccess && selected.Error is null,
        "the input device gate refused a real enumerated microphone");
    return Task.CompletedTask;
}

// Issue #1742: the workflow reports a transcript that is empty after Whisper's
// non-speech markers are stripped as workflow.no_speech. The batch stop path
// must hand that code to the overlay; every other failure stays one code.
static Task SilentRecordingReadsNoSpeech()
{
    Assert(LinuxRecordingOverlayErrorMapper.FromCode(
            LinuxInteractionRecordingSession.FailureCodeFor("workflow.no_speech"), transcription: true)
        == LinuxRecordingOverlayError.NoSpeechDetected,
        "a silent recording did not reach the no-speech overlay");
    foreach (var other in new string?[] { null, "workflow.transcriptionfailed", "workflow.backend_failed", "workflow.persistence_failed" })
        Assert(LinuxInteractionRecordingSession.FailureCodeFor(other) == "workflow.transcription_failed",
            $"a workflow failure ({other ?? "null"}) changed its overlay code");
    return Task.CompletedTask;
}

static Task LiveModelsAreProviderSpecific()
{
    Assert(LinuxLiveStreamingSettingsMapper.ModelForProvider("deepgram", "nova-3-general") == "nova-3-general",
        "Deepgram model was not routed");
    foreach (var provider in new[] { "openai", "elevenlabs", "grok", "hyperwhisper" })
        Assert(LinuxLiveStreamingSettingsMapper.ModelForProvider(provider, "nova-3-general") is null,
            $"Deepgram model leaked to {provider}");
    Assert(LinuxLiveStreamingSettingsMapper.ModelForProvider("parakeetLocal", null) == "parakeet-v3",
        "local Parakeet did not receive its production default model");
    Assert(LinuxLiveStreamingSettingsMapper.ModelForProvider("parakeet_local", "parakeet-v2") == "parakeet-v2",
        "local Parakeet selection was not preserved");
    Assert(LinuxLiveStreamingSettingsMapper.ModelForProvider("parakeetLocal", "nova-3-general") == "parakeet-v3",
        "a stale cloud model leaked into local Parakeet");
    Assert(LinuxLiveStreamingSettingsMapper.ModelForProvider("nemotronLocal", "wrong")
        == "nemotron-3.5-ml-560ms", "local Nemotron did not enforce its streaming model");
    return Task.CompletedTask;
}

static async Task LiveEngineRoutingIsIsolated()
{
    var cloud = new RecordingLiveTranscriber("cloud");
    var local = new RecordingLiveTranscriber("local");
    var router = new LinuxRoutingLiveTranscriber(cloud, local);
    _ = await router.TranscribeAsync(new(LiveTranscriptionProvider.Deepgram), EmptyAudio());
    _ = await router.TranscribeAsync(new(LiveTranscriptionProvider.ParakeetLocal), EmptyAudio());
    _ = await router.TranscribeAsync(new(LiveTranscriptionProvider.NemotronLocal), EmptyAudio());
    Assert(cloud.Providers.SequenceEqual([LiveTranscriptionProvider.Deepgram]),
        "cloud live mode reached the local daemon");
    Assert(local.Providers.SequenceEqual([
        LiveTranscriptionProvider.ParakeetLocal, LiveTranscriptionProvider.NemotronLocal]),
        "local live mode reached the network client");
}

static async IAsyncEnumerable<ReadOnlyMemory<byte>> EmptyAudio()
{
    await Task.CompletedTask;
    yield break;
}

static async Task WhisperBackendSelectionReachesInference()
{
    foreach (var backend in new[] { LocalWhisperBackend.Cpu, LocalWhisperBackend.Vulkan, LocalWhisperBackend.Cuda12 })
    {
        using var fixture = new WhisperTranscriberFixture(backend, allowFallback: false, RuntimeFor(backend));
        var result = await fixture.Transcriber.TranscribeAsync(fixture.AudioPath, "en");
        Assert(result.IsSuccess, $"production transcriber rejected {backend}");
        Assert(fixture.Service.LoadOptions?.Backend == backend
            && fixture.Service.LoadOptions.AllowCpuFallback == false,
            $"production transcriber did not forward {backend} and fallback policy");
        Assert(fixture.Service.TranscribeCalls == 1, $"production transcriber did not invoke {backend} inference");
        Assert(fixture.Transcriber.Capability.DisplayName.Contains(
            backend == LocalWhisperBackend.Cuda12 ? "CUDA 12" : backend.ToString(),
            StringComparison.OrdinalIgnoreCase), $"{backend} capability was not reported");
    }
}

static async Task LocalWhisperTimestampsRoute()
{
    using var fixture = new WhisperTranscriberFixture(LocalWhisperBackend.Cpu, allowFallback: true, RuntimeFor(LocalWhisperBackend.Cpu));
    var result = await fixture.Transcriber.TranscribeAsync(
        fixture.AudioPath,
        new TranscriptionWorkflowRequest(Language: "en", StoreWordTimestamps: true));
    Assert(result.IsSuccess && fixture.Service.LastRequest?.IncludeWordTimestamps == true,
        "portable timestamp preference did not reach local Whisper");
    Assert(fixture.Service.LastRequest?.MaxLastTextTokensZero == true,
        "local Whisper still primes each window with the text before it (#1559)");
    Assert(result.Timestamps is { Segments.Count: 1, Words.Count: 2 }
        && result.Timestamps.RawText == "Ray GPU route"
        && result.Timestamps.Words![0].Word == "Ray",
        "local Whisper timestamps were not mapped into the provider-neutral result");
}

static async Task LocalWhisperNoCarryOverWithoutTimestamps()
{
    using var fixture = new WhisperTranscriberFixture(LocalWhisperBackend.Cpu, allowFallback: true, RuntimeFor(LocalWhisperBackend.Cpu));
    var result = await fixture.Transcriber.TranscribeAsync(fixture.AudioPath, "en");
    Assert(result.IsSuccess && fixture.Service.LastRequest is { MaxLastTextTokensZero: true, IncludeWordTimestamps: false },
        "local Whisper still primes each window with the text before it (#1559)");
}

static async Task WhisperCpuFallbackPolicyIsEnforced()
{
    using (var allowed = new WhisperTranscriberFixture(
        LocalWhisperBackend.Vulkan, allowFallback: true, "Cpu: fallback runtime"))
    {
        var result = await allowed.Transcriber.TranscribeAsync(allowed.AudioPath, "en");
        Assert(result.IsSuccess && result.Provider == "Local Whisper (CPU fallback)",
            "allowed GPU fallback was not surfaced honestly");
        Assert(allowed.Service.LoadOptions?.AllowCpuFallback == true,
            "allowed CPU fallback policy was not forwarded");
    }
    using (var denied = new WhisperTranscriberFixture(
        LocalWhisperBackend.Cuda12, allowFallback: false, "Cpu: fallback runtime"))
    {
        var result = await denied.Transcriber.TranscribeAsync(denied.AudioPath, "en");
        Assert(!result.IsSuccess && result.Failure?.Code == PortableTranscriptionErrorCode.BackendUnavailable,
            "forbidden CUDA fallback was accepted");
        Assert(denied.Service.TranscribeCalls == 0,
            "transcription ran after forbidden CUDA fallback");
    }
}

static Task WhisperSettingsSelectBackends()
{
    var previousBackend = Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND");
    var previousFallback = Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK");
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-whisper-settings-{Guid.NewGuid():N}");
    try
    {
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND", null);
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK", null);
        var nvidia = new FixedGpu(new GpuInfo { Name = "NVIDIA", SupportsCuda = true, SupportsVulkan = true });
        var detected = new LinuxWhisperRuntimePreferenceSource(
            new MissingPrivateFiles(), new StaticPaths(root), nvidia,
            new FixedRuntime(NativeComputeBackend.Cpu, NativeComputeBackend.Vulkan, NativeComputeBackend.Cuda));
        Assert(detected.Resolve() == new LinuxWhisperRuntimePreference(LocalWhisperBackend.Cuda12, true),
            "automatic selection did not prefer detected CUDA 12");

        // Issue #1002: without the hyperwhisper-cuda package, CUDA falls back to
        // Vulkan and the status names the package.
        var noCudaPackage = new LinuxWhisperRuntimePreferenceSource(
            new MissingPrivateFiles(), new StaticPaths(root), nvidia,
            new FixedRuntime(NativeComputeBackend.Cpu, NativeComputeBackend.Vulkan));
        var fallback = noCudaPackage.Resolve();
        Assert(fallback == new LinuxWhisperRuntimePreference(LocalWhisperBackend.Vulkan, true,
                Notice: HyperWhisper.Linux.Platform.SystemIntegration.LinuxCudaPackage.MissingNotice),
            "a CUDA choice without hyperwhisper-cuda did not fall back to Vulkan");
        using (var fixture = new WhisperTranscriberFixture(fallback, "Vulkan"))
        {
            var capability = fixture.Transcriber.Capability;
            Assert(capability.IsAvailable
                    && capability.DisplayName.Contains("install the hyperwhisper-cuda package", StringComparison.Ordinal),
                "the Whisper status did not name the hyperwhisper-cuda package");
        }

        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND", "cuda12");
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK", "0");
        var strict = new LinuxWhisperRuntimePreferenceSource(
            new MissingPrivateFiles(), new StaticPaths(root), nvidia,
            new FixedRuntime(NativeComputeBackend.Cpu)).Resolve();
        Assert(strict.Unavailable && strict.Backend == LocalWhisperBackend.Cuda12,
            "strict CUDA without hyperwhisper-cuda or Vulkan was not reported unavailable");
        using (var fixture = new WhisperTranscriberFixture(strict, "Cpu"))
        {
            Assert(!fixture.Transcriber.Capability.IsAvailable, "strict missing CUDA still reported available");
            var failed = fixture.Transcriber.TranscribeAsync(fixture.AudioPath, "en").GetAwaiter().GetResult();
            Assert(!failed.IsSuccess
                    && failed.Failure?.Code == PortableTranscriptionErrorCode.BackendUnavailable
                    && failed.Failure.Message.Contains("hyperwhisper-cuda", StringComparison.Ordinal)
                    && fixture.Service.LoadOptions is null,
                "strict missing CUDA did not fail with the install hint before loading");
        }

        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND", "vulkan");
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK", "0");
        Assert(detected.Resolve() == new LinuxWhisperRuntimePreference(LocalWhisperBackend.Vulkan, false),
            "explicit strict Vulkan setting was not honored");
    }
    finally
    {
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND", previousBackend);
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK", previousFallback);
    }
    return Task.CompletedTask;
}

// Issue #1002: picking CUDA 12 without hyperwhisper-cuda falls back silently unless the Model
// Library's Whisper line (SettingsLocalWhisperRuntimeStatus, bound to LocalWhisperRuntimeStatus)
// says so. Wired the way MainWindow wires it; the runtime has no cuda12 library.
static Task ModelLibraryWhisperLineNamesMissingCudaPackage()
{
    var previousBackend = Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND");
    var previousFallback = Environment.GetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK");
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-whisper-line-{Guid.NewGuid():N}");
    try
    {
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND", null);
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK", null);
        var nvidia = new FixedGpu(new GpuInfo { Name = "NVIDIA", SupportsCuda = true, SupportsVulkan = true });
        LinuxWhisperRuntimePreferenceSource Source(params NativeComputeBackend[] backends) =>
            new(new MissingPrivateFiles(), new StaticPaths(root), nvidia, new FixedRuntime(backends));
        var settings = new SettingsViewModel(
            new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json")),
            localWhisperRuntimeStatus: "Mode-selected transcription");
        settings.LocalWhisperBackendNotice = Source(NativeComputeBackend.Cpu, NativeComputeBackend.Vulkan).DescribeChoice;
        var changes = new List<string?>();
        settings.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        settings.LocalWhisperBackend = "cuda12";
        Assert(changes.Contains(nameof(SettingsViewModel.LocalWhisperRuntimeStatus)),
            "picking CUDA 12 did not refresh the Whisper line");
        Assert(settings.LocalWhisperRuntimeStatus.Contains(
                "CUDA is not installed (install the hyperwhisper-cuda package); Whisper falls back to Vulkan.",
                StringComparison.Ordinal),
            $"the Whisper line did not name the missing package and the Vulkan fallback: {settings.LocalWhisperRuntimeStatus}");

        settings.LocalWhisperBackend = "vulkan";
        Assert(!settings.LocalWhisperRuntimeStatus.Contains("hyperwhisper-cuda", StringComparison.Ordinal),
            "the CUDA notice stayed on the Whisper line after picking Vulkan");

        settings.LocalWhisperBackendNotice = Source(NativeComputeBackend.Cpu).DescribeChoice;
        settings.LocalWhisperBackend = "cuda12";
        Assert(settings.LocalWhisperRuntimeStatus.EndsWith(
                "CUDA is not installed (install the hyperwhisper-cuda package); Whisper falls back to CPU.",
                StringComparison.Ordinal),
            $"the Whisper line did not name the CPU fallback: {settings.LocalWhisperRuntimeStatus}");
        settings.AllowLocalWhisperCpuFallback = false;
        Assert(settings.LocalWhisperRuntimeStatus.EndsWith(
                HyperWhisper.Linux.Platform.SystemIntegration.LinuxCudaPackage.MissingFailure, StringComparison.Ordinal),
            $"the Whisper line did not say strict CUDA cannot run: {settings.LocalWhisperRuntimeStatus}");

        settings.LocalWhisperBackendNotice = Source(
            NativeComputeBackend.Cpu, NativeComputeBackend.Vulkan, NativeComputeBackend.Cuda).DescribeChoice;
        Assert(settings.LocalWhisperRuntimeStatus == "Current process capability: Mode-selected transcription.",
            $"an installed hyperwhisper-cuda still got a notice: {settings.LocalWhisperRuntimeStatus}");
    }
    finally
    {
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_BACKEND", previousBackend);
        Environment.SetEnvironmentVariable("HYPERWHISPER_WHISPER_CPU_FALLBACK", previousFallback);
    }
    return Task.CompletedTask;
}

static string RuntimeFor(LocalWhisperBackend backend) => backend switch
{
    LocalWhisperBackend.Cuda12 => "Cuda12: test runtime",
    LocalWhisperBackend.Vulkan => "Vulkan: test runtime",
    _ => "Cpu: test runtime",
};

static async Task LocalApiPostProcessingCloudAccountRequired()
{
    // Issue #1487 (Ray, inbox #298): no account key on a HyperWhisper Cloud
    // run is MISSING_API_KEY, as on /transcribe. Any other skip keeps the
    // generic refusal this head already sent.
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-local-api-pp-key-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
        var database = new ApplicationDb(new StaticPaths(root));
        await database.MigrateAsync();
        var repository = new ModeRepository(database);
        var processor = new CapturingPostProcessor
        {
            Result = PortablePostProcessingResult.Skipped(
                "raw",
                PortablePostProcessingResult.CloudAccountRequiredFailureCode,
                "HyperWhisper Cloud requires an account key."),
        };
        var adapter = new LinuxLocalApiPostProcessor(processor, repository);
        try
        {
            _ = await adapter.ProcessAsync(
                new PostProcessRequest("raw", null, null, "Translate to French", null, null),
                CancellationToken.None);
            throw new InvalidOperationException("a Cloud run with no account key was not refused");
        }
        catch (LocalApiFailureException failure)
        {
            Assert(failure.Code == "MISSING_API_KEY", $"expected MISSING_API_KEY, got {failure.Code}");
            Assert(failure.HttpStatus == 200, $"a business failure must be HTTP 200, got {failure.HttpStatus}");
            Assert(failure.Hint?.Contains("HyperWhisper Cloud", StringComparison.Ordinal) == true,
                $"the hint does not name the Cloud settings page: {failure.Hint}");
        }

        processor.Result = PortablePostProcessingResult.Skipped(
            "raw", "postprocessing.missingcredential", "A provider API key is required.");
        try
        {
            _ = await adapter.ProcessAsync(
                new PostProcessRequest("raw", null, null, "Translate to French", "openai", "gpt-test"),
                CancellationToken.None);
            throw new InvalidOperationException("a skipped BYOK run was answered ok");
        }
        catch (LocalApiFailureException)
        {
            throw new InvalidOperationException("a BYOK missing key was reported as the Cloud account refusal");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Local post-processing is unavailable for this request.")
        {
        }
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

// Issue #1935: a well-formed mode_id that names no stored mode was an
// ArgumentException here, which the middleware answers HTTP 400
// INVALID_REQUEST. Windows, and this head's own GET /modes/<id>, answer HTTP
// 200 MODE_NOT_FOUND with "No mode with id '<id>'".
static async Task LocalApiPostProcessingDeletedModeNotFound()
{
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-local-api-pp-mode-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
        var database = new ApplicationDb(new StaticPaths(root));
        await database.MigrateAsync();
        var processor = new CapturingPostProcessor();
        var adapter = new LinuxLocalApiPostProcessor(processor, new ModeRepository(database));
        var deleted = Guid.NewGuid().ToString("D");
        try
        {
            _ = await adapter.ProcessAsync(
                new PostProcessRequest("raw", $" {deleted} ", null, null, null, null),
                CancellationToken.None);
            throw new InvalidOperationException("a deleted mode_id was not refused");
        }
        catch (LocalApiFailureException failure)
        {
            Assert(failure.Code == "MODE_NOT_FOUND", $"expected MODE_NOT_FOUND, got {failure.Code}");
            Assert(failure.HttpStatus == 200, $"a business failure must be HTTP 200, got {failure.HttpStatus}");
            Assert(failure.Message == $"No mode with id '{deleted}'", $"unexpected message: {failure.Message}");
        }

        // A malformed id is still a malformed request.
        try
        {
            _ = await adapter.ProcessAsync(
                new PostProcessRequest("raw", "not-a-guid", null, null, null, null),
                CancellationToken.None);
            throw new InvalidOperationException("a malformed mode_id was not refused");
        }
        catch (ArgumentException)
        {
        }
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

// Issue #650: /health reported key_present:true for `hyperwhisper` (both
// lists) on a profile with no account key, because a device identity counted as
// a credential, while /transcribe refuses the same provider with
// MISSING_API_KEY. Drives the real catalog the Local API backend serves.
static async Task LocalApiHealthCloudKeyFollowsAccountKey()
{
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-health-key-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
        var store = new MemoryCredentialStore();
        // A device identity that resolves: the old fallback answered true on it.
        var identity = new FixedDeviceIdentity();
        using var http = new HttpClient();
        var catalog = new LinuxLocalApiCapabilityCatalog(
            new HyperWhisper.ModelManagement.PortableModelManager(new StaticPaths(root), http),
            new NoLocalTranscriber(),
            store,
            identity,
            new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json")));
        // The source and the predicate /transcribe uses:
        // CloudTranscriptionService.CreateParams refuses an account-key provider
        // whose LicenseKey is null or whitespace.
        var transcribeSource = new HyperWhisper.TranscriptionRouting.CredentialStoreCloudCredentialSource(store, identity);

        static ProviderStatus Row(IReadOnlyList<ProviderStatus> rows, string id) =>
            rows.SingleOrDefault(row => row.Id == id)
                ?? throw new InvalidOperationException($"/health has no {id} row");

        async Task Expect(bool present, string label)
        {
            var credential = await transcribeSource.GetCredentialAsync(
                CloudTranscriptionProvider.HyperWhisperCloud, CancellationToken.None);
            Assert(!string.IsNullOrWhiteSpace(credential?.LicenseKey) == present,
                $"{label}: the /transcribe credential read disagrees with the test's expectation");
            foreach (var (list, rows) in new[]
            {
                ("providers", catalog.TranscriptionProviders),
                ("post_processing_providers", catalog.PostProcessingProviders),
            })
            {
                var row = Row(rows, "hyperwhisper");
                Assert(row.KeyPresent == present,
                    $"{label}: {list} hyperwhisper key_present={row.KeyPresent}, /transcribe would {(present ? "run" : "refuse")}");
                Assert((row.Status == "credential_required") == !present,
                    $"{label}: {list} hyperwhisper status {row.Status}");
            }
            // /models: the hyperwhisper Cloud models are usable (`installed`, the
            // Linux wire name for enabled) only when /transcribe would run them.
            var cloudModels = catalog.Models
                .Where(model => model.Provider.Equals("hyperwhisper", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert(cloudModels.Length > 0, $"{label}: /models lists no hyperwhisper Cloud model");
            foreach (var model in cloudModels)
                Assert(model.Installed == present,
                    $"{label}: /models {model.Id} enabled={model.Installed}, /transcribe would {(present ? "run" : "refuse")}");
        }

        await Expect(false, "no account key");
        store.Values["LicenseKey"] = System.Text.Encoding.UTF8.GetBytes("   ");
        await Expect(false, "whitespace-only account key");
        store.Values["LicenseKey"] = System.Text.Encoding.UTF8.GetBytes("account-value");
        await Expect(true, "stored account key");
        store.Values.Remove("LicenseKey");
        await Expect(false, "account key removed");
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

static async Task LocalApiPostProcessingTransientModes()
{
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-local-api-pp-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
        var database = new ApplicationDb(new StaticPaths(root));
        await database.MigrateAsync();
        var repository = new ModeRepository(database);
        var disabled = new Mode
        {
            Name = "Disabled", IsDefault = true, PostProcessingMode = 0,
            PostProcessingProvider = "none", Preset = "hyper",
        };
        await repository.UpsertAsync(disabled);
        var processor = new CapturingPostProcessor();
        var adapter = new LinuxLocalApiPostProcessor(processor, repository);

        try
        {
            _ = await adapter.ProcessAsync(
                new PostProcessRequest("raw", disabled.Id.ToString("D"), null, null, null, null),
                CancellationToken.None);
            throw new InvalidOperationException("disabled saved mode was accepted without an override");
        }
        catch (ArgumentException)
        {
        }

        var context = new LocalApiApplicationContext(
            "terminal", "Shell", null, null, null, null, null, "command",
            "terminal", "strong", "localApi", null);
        var cloud = await adapter.ProcessAsync(
            new PostProcessRequest(
                "raw", disabled.Id.ToString("D"), "message", null, "openai", "gpt-test", context),
            CancellationToken.None);
        Assert(processor.Mode is { PostProcessingMode: 1, PostProcessingProvider: "openai", LanguageModel: "gpt-test", Preset: "message" }
            && processor.Mode.Id != disabled.Id,
            "saved-mode cloud overrides were not applied to a transient clone");
        Assert(processor.Context?.AppType == "terminal" && cloud.Model == "gpt-test",
            "cloud override context/model response was lost");
        Assert((await repository.ListAsync()).Single().PostProcessingMode == 0,
            "Local API override mutated the persisted mode");

        var local = await adapter.ProcessAsync(
            new PostProcessRequest("raw", null, null, "custom prompt", "localLlm", "local.gguf"),
            CancellationToken.None);
        Assert(processor.Mode is
            { PostProcessingMode: 2, PostProcessingProvider: "local_llm", Preset: "custom", LocalPostProcessingModel: "local.gguf" },
            "local transient prompt/provider/model overrides did not match Windows semantics");
        Assert(local.Model == "local.gguf",
            "a local run with no resolved model did not fall back to the stored GGUF filename");

        // ...but that request sets BOTH `LanguageModel` and `LocalPostProcessingModel`,
        // so it cannot tell the two fallback arms apart. A saved LOCAL mode with no
        // `LanguageModel` at all is the only shape that reaches
        // `?? mode.LocalPostProcessingModel` — without it the response would name
        // `""` for a run that used a real GGUF.
        var localOnly = new Mode
        {
            Name = "Local only", PostProcessingMode = 2,
            PostProcessingProvider = "local_llm", Preset = "hyper",
            LanguageModel = null, LocalPostProcessingModel = "baseline.gguf",
        };
        await repository.UpsertAsync(localOnly);
        var localOnlyResult = await adapter.ProcessAsync(
            new PostProcessRequest("raw", localOnly.Id.ToString("D"), null, null, null, null),
            CancellationToken.None);
        Assert(localOnlyResult.Model == "baseline.gguf",
            "a saved local mode with no LanguageModel did not fall back to its GGUF filename");

        // Issue #314: the model the processor actually RAN wins over the one
        // stored on the working Mode. Without this the response names
        // `gpt-test` — a model that never saw the text — after any fallback or
        // substitution inside the cloud/local post-processors.
        processor.ResolvedModel = "grok-4.3";
        var substituted = await adapter.ProcessAsync(
            new PostProcessRequest("raw", disabled.Id.ToString("D"), "message", null, "openai", "gpt-test", context),
            CancellationToken.None);
        Assert(substituted.Model == "grok-4.3",
            "the resolved model did not win over the model stored on the Mode");

        // A RUN THAT DID NOT NAME ITS MODEL IS STILL A RUN, matching macOS
        // `responseLabels` and Windows `ResponseLabels`. Only NULL — the processor
        // named nothing — falls back to the Mode. A processor that ran and
        // answered blank reports blank: substituting the Mode's stored id there
        // would name `gpt-test` for text this run produced, which is #314 itself.
        processor.ResolvedModel = "   ";
        var blank = await adapter.ProcessAsync(
            new PostProcessRequest("raw", disabled.Id.ToString("D"), "message", null, "openai", "gpt-test", context),
            CancellationToken.None);
        Assert(blank.Model.Length == 0,
            "a run that did not name its model reported the Mode's stored model instead");
        processor.ResolvedModel = null;
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

// #956: the real app head, launched while a listener holds its instance socket. A Shutdown that runs
// before the dispatcher loop aborts with SIGABRT (134); a smoke run that hands off would pass with nothing drawn.
static async Task SecondLaunchHandsOff()
{
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-second-launch-{Guid.NewGuid():N}");
    var socketPath = Path.Combine(root, "run", "hyperwhisper", "instance.sock");
    Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
    using var holder = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
    holder.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));
    holder.Listen(4);
    // TryAcquire probes the socket with an empty connection first; only the handoff sends a byte.
    bool Signalled()
    {
        var signalled = false;
        while (holder.Poll(0, System.Net.Sockets.SelectMode.SelectRead))
            using (var client = holder.Accept()) signalled |= client.Receive(new byte[1]) == 1;
        return signalled;
    }
    try
    {
        var handoff = await LaunchLinuxHead(root);
        Assert(handoff.Code == 0, $"second launch exited {handoff.Code}: {handoff.Output}");
        Assert(Signalled(), "second launch did not signal the running instance");
        var smoke = await LaunchLinuxHead(root, "--smoke-test");
        Assert(smoke.Code == 1 && smoke.Output.Contains("another instance is already running", StringComparison.Ordinal),
            $"second smoke run exited {smoke.Code}: {smoke.Output}");
        Assert(!Signalled(), "a smoke run signalled the running instance");
    }
    finally { DeleteLaunchRoot(root); }
}

// #956: a regular file where the instance directory must go makes TryAcquire fail; that early exit
// must also reach the loop (exit 1 with its stderr line), not abort with 134.
static async Task AcquireFailureExitsOne()
{
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-acquire-fail-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(root, "run"));
    File.WriteAllText(Path.Combine(root, "run", "hyperwhisper"), string.Empty);
    try
    {
        var launch = await LaunchLinuxHead(root);
        Assert(launch.Code == 1 && launch.Output.Contains("single-instance startup failed: single_instance.acquire_failed", StringComparison.Ordinal),
            $"acquire-failure launch exited {launch.Code}: {launch.Output}");
    }
    finally { DeleteLaunchRoot(root); }
}

/// <summary>
/// #1038: a SIGTERM ended the process by the runtime default, so OnClosing never restored the sink or
/// the mic. The first signal must be cancelled and ask for the quit once, a hung quit must still
/// exit with the signal's own status, a clean quit (Dispose) must never be overwritten by the
/// watchdog, and a second signal must fall through to the runtime default.
/// </summary>
static async Task ShutdownSignalsRouteToQuit()
{
    var quits = 0;
    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var signals = new LinuxShutdownSignals(() => quits++, code => exited.TrySetResult(code), TimeSpan.FromMilliseconds(50)))
    {
        var first = new PosixSignalContext(PosixSignal.SIGTERM);
        signals.Handle(first);
        Assert(first.Cancel && quits == 1, $"the first SIGTERM was not cancelled into one quit (cancel {first.Cancel}, quits {quits})");
        var second = new PosixSignalContext(PosixSignal.SIGTERM);
        signals.Handle(second);
        Assert(!second.Cancel && quits == 1, "a second SIGTERM did not fall through to the runtime default");
        var code = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert(code == 143, $"a hung SIGTERM quit exited {code}, not 143");
    }

    foreach (var (signal, expected) in new[] { (PosixSignal.SIGINT, 130), (PosixSignal.SIGQUIT, 131) })
    {
        var forced = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signals = new LinuxShutdownSignals(() => { }, code => forced.TrySetResult(code), TimeSpan.FromMilliseconds(50));
        signals.Handle(new PosixSignalContext(signal));
        var code = await forced.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert(code == expected, $"a hung {signal} quit exited {code}, not {expected}");
    }

    // A clean quit disposes before the grace period ends: neither the timer nor a callback it had
    // already queued may force an exit after that.
    var forcedAfterDispose = new List<int>();
    var clean = new LinuxShutdownSignals(() => { }, forcedAfterDispose.Add, TimeSpan.FromMilliseconds(200));
    clean.Handle(new PosixSignalContext(PosixSignal.SIGTERM));
    clean.Dispose();
    clean.OnWatchdogElapsed(143);
    await Task.Delay(500);
    Assert(forcedAfterDispose.Count == 0, "the watchdog forced an exit after a clean quit disposed it");
    var disposedFirst = new LinuxShutdownSignals(() => quits++, forcedAfterDispose.Add, TimeSpan.FromMilliseconds(50));
    disposedFirst.Dispose();
    var late = new PosixSignalContext(PosixSignal.SIGTERM);
    disposedFirst.Handle(late);
    Assert(quits == 1, "a signal after Dispose still asked for a quit");
    Assert(!late.Cancel, "a signal after Dispose was still cancelled, so nothing would end the process");

    // The watchdog won: a Dispose racing in behind it must not flip the state back, and nothing may
    // force a second exit or swallow a later signal.
    var forcedOnce = new List<int>();
    var hung = new LinuxShutdownSignals(() => { }, forcedOnce.Add, Timeout.InfiniteTimeSpan);
    hung.Handle(new PosixSignalContext(PosixSignal.SIGTERM));
    hung.OnWatchdogElapsed(143);
    hung.Dispose();
    hung.OnWatchdogElapsed(143);
    var afterFired = new PosixSignalContext(PosixSignal.SIGTERM);
    hung.Handle(afterFired);
    Assert(hung.HasFired, "a Dispose after the watchdog fired undid the forced exit's state");
    Assert(forcedOnce.Count == 1, $"the watchdog forced {forcedOnce.Count} exits, not 1");
    Assert(!afterFired.Cancel, "a signal after the forced exit was still cancelled");

    // A signal the platform refuses is reported and skipped; the ones that registered stay registered.
    var error = new StringWriter();
    using var partial = LinuxShutdownSignals.Register(() => { }, _ => { },
        (signal, handler) => signal == PosixSignal.SIGINT
            ? throw new PlatformNotSupportedException("refused")
            : PosixSignalRegistration.Create(signal, handler),
        error);
    Assert(partial.RegistrationCount == 2, $"a refused SIGINT left {partial.RegistrationCount} registrations, not 2");
    Assert(error.ToString().Contains("HyperWhisper SIGINT registration failed: refused", StringComparison.Ordinal),
        $"a refused SIGINT was not reported on stderr: '{error}'");

    // A quit request that throws runs on the signal thread, so it is caught; it must still say so.
    var quitError = new StringWriter();
    using var throwing = new LinuxShutdownSignals(() => throw new InvalidOperationException("boom"), _ => { },
        Timeout.InfiniteTimeSpan, quitError);
    var failed = new PosixSignalContext(PosixSignal.SIGTERM);
    throwing.Handle(failed);
    Assert(failed.Cancel, "a throwing quit request uncancelled the signal, so the watchdog would not cover it");
    Assert(quitError.ToString().Contains("HyperWhisper SIGTERM quit request failed: boom", StringComparison.Ordinal),
        $"a throwing quit request was not reported on stderr: '{quitError}'");
}

// Ubuntu 22.04 xvfb-run runs the command with `2>&1`, so the head's stderr can arrive on stdout; read both.
static async Task<(int Code, string Output)> LaunchLinuxHead(string root, params string[] args)
{
    const string xvfbRun = "/usr/bin/xvfb-run";
    Assert(File.Exists(xvfbRun), "xvfb-run is required to launch the Linux head");
    var start = new ProcessStartInfo(xvfbRun) { RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (var argument in (string[])["-a", Path.Combine(AppContext.BaseDirectory, "HyperWhisper"), .. args]) start.ArgumentList.Add(argument);
    start.Environment["HOME"] = root;
    start.Environment["XDG_RUNTIME_DIR"] = Path.Combine(root, "run");
    foreach (var name in (string[])["XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME", "DBUS_SESSION_BUS_ADDRESS", "WAYLAND_DISPLAY"]) start.Environment.Remove(name);
    using var process = Process.Start(start)!;
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEndAsync();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    try { await process.WaitForExitAsync(deadline.Token); }
    catch (OperationCanceledException)
    {
        process.Kill(entireProcessTree: true);
        var partial = await Task.WhenAll(error, output).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(read => read.IsCompletedSuccessfully ? string.Concat(read.Result) : "(output unavailable)");
        throw new InvalidOperationException($"the Linux head did not exit within 60 s; output: {partial}");
    }
    return (process.ExitCode, await error + await output);
}

// Cleanup must never mask the assertion or timeout that ended the test.
static void DeleteLaunchRoot(string root)
{
    try { Directory.Delete(root, recursive: true); }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"could not delete {root}: {exception.Message}"); }
}

static async Task UntilAsync(Func<bool> condition)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    while (!condition()) await Task.Delay(10, deadline.Token);
}

// A second Opened must not start a second wait on the one PeriodicTimer, which throws (#833).
static async Task StorageMaintenanceLoopStartsOnce()
{
    var reported = new List<Exception>();
    Task Report(Exception exception) { lock (reported) reported.Add(exception); return Task.CompletedTask; }
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
    using var lifetime = new CancellationTokenSource();
    var ticks = 0;
    var loop = new LinuxStorageMaintenanceLoop(timer, _ => Task.FromResult(Interlocked.Increment(ref ticks)), Report);
    var first = loop.EnsureStarted(lifetime.Token);
    var second = loop.EnsureStarted(lifetime.Token);
    await UntilAsync(() => Volatile.Read(ref ticks) >= 3);
    Assert(ReferenceEquals(first, second) && !first.IsCompleted && reported.Count == 0,
        "a second start began another loop on the shared timer");
    lifetime.Cancel();
    // WhenAny never rethrows, so a faulted loop reaches the assert instead of escaping past it.
    await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(3)));
    Assert(first.IsCompletedSuccessfully, "cancelling the lifetime did not end the loop cleanly");

    // One failed tick is reported and the loop keeps ticking; only the lifetime ends it.
    using var failingTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(1));
    using var failingLifetime = new CancellationTokenSource();
    var calls = 0;
    Task FailFirst(CancellationToken _) =>
        Interlocked.Increment(ref calls) == 1 ? throw new IOException("disk") : Task.CompletedTask;
    var failing = new LinuxStorageMaintenanceLoop(failingTimer, FailFirst, Report).EnsureStarted(failingLifetime.Token);
    await Task.WhenAny(UntilAsync(() => Volatile.Read(ref calls) >= 3), Task.Delay(TimeSpan.FromSeconds(3)));
    Assert(reported is [IOException], "a maintenance failure was not reported");
    Assert(Volatile.Read(ref calls) >= 3 && !failing.IsCompleted, "one failed tick ended the hourly loop");
    failingLifetime.Cancel();
    await Task.WhenAny(failing, Task.Delay(TimeSpan.FromSeconds(3)));
    Assert(failing.IsCompletedSuccessfully && reported.Count == 1, "cancelling a loop that had failed did not end it cleanly");
}

// Opened is raised again on every Show() after Hide(), so a later Opened retries only what has not
// yet succeeded: the start-up chain until it succeeds once, then a tray helper that is down (#833).
static Task WindowStartupGateRetriesOnlyWhatFailed()
{
    var gate = new LinuxWindowStartupGate();
    Assert(gate.Next(trayAvailable: false) == LinuxWindowOpenedWork.Launch, "the first Opened did not launch");
    Assert(gate.Next(trayAvailable: false) == LinuxWindowOpenedWork.None, "a Show during start-up began a second chain");
    gate.Finish(succeeded: false);
    Assert(gate.Next(trayAvailable: true) == LinuxWindowOpenedWork.RetryStartUp, "a failed start-up was not retried");
    gate.Finish(succeeded: true);
    Assert(gate.Next(trayAvailable: true) == LinuxWindowOpenedWork.None, "start-up ran again after it had succeeded");
    Assert(gate.Next(trayAvailable: false) == LinuxWindowOpenedWork.RestartTray, "a dead tray was not restarted");
    Assert(gate.Next(trayAvailable: false) == LinuxWindowOpenedWork.None, "a Show during a tray restart began another");
    gate.Finish(succeeded: false);
    Assert(gate.Next(trayAvailable: false) == LinuxWindowOpenedWork.RestartTray, "a failed tray restart re-ran start-up");
    return Task.CompletedTask;
}

static Task StreamingLanguagePickerFollowsProvider()
{
    // #1346, the Linux sibling of #832 (PR #1345): the picker bound every language whatever the
    // provider. Windows' half of this check is the SmokeTests "#832" case.
    var root = Path.Combine(Path.GetTempPath(), $"hw-streaming-languages-{Guid.NewGuid():N}");
    var settings = new SettingsViewModel(new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json")));
    var streaming = new StreamingSettingsViewModel(settings);
    string[] Codes() => streaming.Languages.Select(option => option.Code).ToArray();
    var everyLanguage = SharedCoreBridge.AllLanguages().Count(language => language.Code != "auto") + 1;

    var languagesNotified = 0;
    streaming.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StreamingSettingsViewModel.Languages)) languagesNotified++; };

    settings.StreamingProvider = "elevenlabs";
    var elevenLabs = Codes();
    Assert(elevenLabs.Contains("am"), "ElevenLabs streaming must offer Amharic (am)");
    Assert(elevenLabs.Contains("sw"), "ElevenLabs streaming must offer Swahili (sw)");
    Assert(elevenLabs[0] == "auto", $"Automatic must be the first row, got {elevenLabs[0]}");
    Assert(languagesNotified == 1, $"a provider change must re-notify Languages once, got {languagesNotified}");

    settings.StreamingProvider = "deepgram";
    var deepgram = Codes();
    Assert(!deepgram.Contains("am"), "Deepgram streaming must not offer Amharic (am)");
    Assert(!deepgram.Contains("sw"), "Deepgram streaming must not offer Swahili (sw)");
    Assert(deepgram.Contains("en") && deepgram[0] == "auto", "Deepgram streaming must still offer Automatic and English");
    Assert(deepgram.Length < everyLanguage, "Deepgram streaming must not bind the unfiltered list");

    // The provider -> entry mapping, one row per cloud provider, on the Linux storage spellings.
    Assert(StreamingSettingsViewModel.LanguageCatalogEntryId("deepgram", null) == "deepgramNova3", "deepgram entry");
    Assert(StreamingSettingsViewModel.LanguageCatalogEntryId("elevenlabs", null) == "elevenLabsScribeV2", "elevenLabs entry");
    Assert(StreamingSettingsViewModel.LanguageCatalogEntryId("openai", null) == "openaiWhisper", "openAI entry");
    Assert(StreamingSettingsViewModel.LanguageCatalogEntryId("geminiTranscribe", null) == "geminiTranscribe", "gemini entry");
    Assert(StreamingSettingsViewModel.LanguageCatalogEntryId("grok", null) == "grokStt", "xAI entry");
    Assert(StreamingSettingsViewModel.LanguageCatalogEntryId("parakeetLocal", null) is null, "a local provider has no catalog entry");

    // An unverified set (Gemini) and a local provider keep the full list.
    settings.StreamingProvider = "geminiTranscribe";
    Assert(Codes().Length == everyLanguage, "Gemini's unverified set must keep the full list");
    settings.StreamingProvider = "parakeetLocal";
    Assert(Codes().Length == everyLanguage, "a local provider must keep the full list");

    // HyperWhisper Cloud follows the selected live tier, clamped like the route.
    settings.StreamingProvider = "hyperwhisper";
    foreach (var tier in settings.StreamingCloudTiers)
    {
        settings.StreamingCloudTier = tier;
        Assert(StreamingSettingsViewModel.LanguageCatalogEntryId(settings.StreamingProvider, settings.StreamingCloudTier) == tier,
            $"live tier {tier} must reach the picker unchanged");
    }
    // Only deepgramNova3 and geminiTranscribe are live tiers in the catalog (elevenLabsScribeV2
    // has no streaming model and clamps to Deepgram). Gemini's unverified set keeps Swahili.
    Assert(settings.StreamingCloudTiers.Contains("geminiTranscribe"), "geminiTranscribe must be a live tier");
    settings.StreamingCloudTier = "geminiTranscribe";
    Assert(Codes().Contains("sw"), "the Gemini live tier must offer Swahili");
    settings.StreamingCloudTier = "notATier";
    Assert(!Codes().Contains("sw"), "an unknown live tier clamps to Deepgram, which does not offer Swahili");

    // Region rows survive by primary subtag.
    settings.StreamingProvider = "elevenlabs";
    foreach (var regional in new[] { "en-GB", "en-US", "pt-BR" })
    {
        if (SharedCoreBridge.AllLanguages().Any(language => language.Code == regional))
            Assert(Codes().Contains(regional), $"{regional} must survive an entry that declares its base code");
    }

    // A saved language outside the new set resets to Automatic; one inside it is kept.
    settings.StreamingLanguage = "sw";
    Assert(settings.StreamingLanguage == "sw" && streaming.SelectedLanguage?.Code == "sw", "a Swahili pick must be kept on ElevenLabs");
    settings.StreamingProvider = "deepgram";
    Assert(settings.StreamingLanguage == "auto", $"a saved Swahili must reset when the provider becomes Deepgram, got {settings.StreamingLanguage}");
    Assert(streaming.SelectedLanguage?.Code == "auto", "the picker must show Automatic after the reset");
    settings.StreamingLanguage = "en";
    settings.StreamingProvider = "elevenlabs";
    Assert(settings.StreamingLanguage == "en", "a saved English must be kept across a provider change");

    // A stale saved pair is caught on load too.
    var loaded = new SettingsViewModel(new PortableSettingsService(
        new FixedSettingsFile("""{"streaming.provider":"deepgram","streaming.language":"sw"}"""),
        Path.Combine(root, "settings.json")));
    var loadedStreaming = new StreamingSettingsViewModel(loaded);
    loaded.Load();
    Assert(loaded.StreamingLanguage == "auto", $"a saved Swahili on Deepgram must reset on load, got {loaded.StreamingLanguage}");
    Assert(!loadedStreaming.Languages.Any(option => option.Code == "sw"), "the loaded Deepgram picker must not offer Swahili");

    // A valid saved pair survives Load whatever order Load writes the three keys in: Swahili on
    // the HyperWhisper Cloud Gemini live tier must not be checked against the default Deepgram tier.
    var cloudLoaded = new SettingsViewModel(new PortableSettingsService(
        new FixedSettingsFile("""{"streaming.provider":"hyperwhisper","streaming.cloudTier":"geminiTranscribe","streaming.language":"sw"}"""),
        Path.Combine(root, "settings.json")));
    var cloudStreaming = new StreamingSettingsViewModel(cloudLoaded);
    cloudLoaded.Load();
    Assert(cloudLoaded.StreamingCloudTier == "geminiTranscribe", $"the saved Gemini live tier must load, got {cloudLoaded.StreamingCloudTier}");
    Assert(cloudLoaded.StreamingLanguage == "sw", $"a saved Swahili on the Gemini live tier must survive load, got {cloudLoaded.StreamingLanguage}");
    Assert(cloudStreaming.SelectedLanguage?.Code == "sw", "the loaded picker must show Swahili");

    // A stale saved Cloud pair (Swahili on the Deepgram live tier) still resets on load.
    var staleCloud = new SettingsViewModel(new PortableSettingsService(
        new FixedSettingsFile("""{"streaming.provider":"hyperwhisper","streaming.cloudTier":"deepgramNova3","streaming.language":"sw"}"""),
        Path.Combine(root, "settings.json")));
    _ = new StreamingSettingsViewModel(staleCloud);
    staleCloud.Load();
    Assert(staleCloud.StreamingLanguage == "auto", $"a saved Swahili on the Deepgram live tier must reset on load, got {staleCloud.StreamingLanguage}");
    return Task.CompletedTask;
}

static Task StreamingLanguageComboShowsResetToAutomatic()
{
    // #1346 verify round: ElevenLabs + Swahili, then Deepgram, left the real picker BLANK. A
    // plain view model check passed, because the fault is in the binding round trip: Avalonia
    // clears a selection the new ItemsSource lacks, writes null back, re-reads the getter's
    // "Automatic" fallback mid-swap without showing it, and then skips every later "Automatic"
    // notification as unchanged. So this drives a real Avalonia ComboBox, bound the way
    // MainWindow.axaml binds StreamingLanguageInput. No platform is needed for selection.
    var root = Path.Combine(Path.GetTempPath(), $"hw-streaming-combo-{Guid.NewGuid():N}");
    var settings = new SettingsViewModel(new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json")));
    var streaming = new StreamingSettingsViewModel(settings);
    var combo = new Avalonia.Controls.ComboBox { DataContext = streaming };
    combo.Bind(Avalonia.Controls.ItemsControl.ItemsSourceProperty,
        new Avalonia.Data.Binding(nameof(StreamingSettingsViewModel.Languages)));
    combo.Bind(Avalonia.Controls.Primitives.SelectingItemsControl.SelectedItemProperty,
        new Avalonia.Data.Binding(nameof(StreamingSettingsViewModel.SelectedLanguage)) { Mode = Avalonia.Data.BindingMode.TwoWay });
    string Shown() => (combo.SelectedItem as StreamingLanguageOption)?.Code ?? "<blank>";
    void Settle() => Avalonia.Threading.Dispatcher.UIThread.RunJobs();

    settings.StreamingProvider = "elevenlabs";
    Settle();
    combo.SelectedItem = streaming.Languages.First(option => option.Code == "sw");
    Settle();
    Assert(settings.StreamingLanguage == "sw" && Shown() == "sw", $"the user's Swahili pick must reach the settings, shown {Shown()}");

    settings.StreamingProvider = "deepgram";
    Settle();
    Assert(settings.StreamingLanguage == "auto", $"Swahili must reset on Deepgram, got {settings.StreamingLanguage}");
    Assert(Shown() == "auto", $"the picker must show Automatic after the provider reset, shown {Shown()}");

    settings.StreamingProvider = "elevenlabs";
    Settle();
    Assert(Shown() == "auto", $"the picker must still show Automatic back on ElevenLabs, shown {Shown()}");

    // The same reset through a HyperWhisper Cloud live-tier change.
    settings.StreamingProvider = "hyperwhisper";
    settings.StreamingCloudTier = "geminiTranscribe";
    Settle();
    combo.SelectedItem = streaming.Languages.First(option => option.Code == "sw");
    Settle();
    Assert(settings.StreamingLanguage == "sw" && Shown() == "sw", $"Swahili must be pickable on the Gemini live tier, shown {Shown()}");
    settings.StreamingCloudTier = "deepgramNova3";
    Settle();
    Assert(settings.StreamingLanguage == "auto", $"Swahili must reset on the Deepgram live tier, got {settings.StreamingLanguage}");
    Assert(Shown() == "auto", $"the picker must show Automatic after the tier reset, shown {Shown()}");

    // A language both sets offer is kept and stays shown.
    combo.SelectedItem = streaming.Languages.First(option => option.Code == "en");
    settings.StreamingProvider = "elevenlabs";
    Settle();
    Assert(settings.StreamingLanguage == "en" && Shown() == "en", $"English must stay shown across a provider change, shown {Shown()}");
    return Task.CompletedTask;
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task TranscriptDatabaseIsOwnerOnly()
{
    // Issue #2573: SQLite made hyperwhisper.db with the umask, 0644 in a 0755 folder, while
    // settings, keys and recordings are owner-only.
    const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const UnixFileMode privateDirectory = privateFile | UnixFileMode.UserExecute;
    const UnixFileMode umaskDirectory = privateDirectory | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-db-mode-{Guid.NewGuid():N}");
    var xdgState = Path.Combine(root, "state");
    var state = Path.Combine(xdgState, "hyperwhisper");
    var databasePath = Path.Combine(state, "hyperwhisper.db");
    var previousMask = ProcessUmask.Set(0b000_010_010);
    try
    {
        var paths = new StaticPaths(state);
        var database = LinuxApplicationDatabase.Open(paths);
        Assert(File.GetUnixFileMode(state) == privateDirectory, $"the state folder is {File.GetUnixFileMode(state)} before SQLite opens it, not 0700");
        Assert(File.GetUnixFileMode(databasePath) == privateFile, "the database is not 0600 before SQLite opens it");
        await database.InitializeAsync();
        Assert(await new ModeRepository(database).ListAsync() is { Count: > 0 }, "the database was not migrated and seeded");
        Assert(File.GetUnixFileMode(xdgState) == umaskDirectory, "the shared XDG state folder was made private too, not just the app's own");
        Assert(File.GetUnixFileMode(state) == privateDirectory, $"the state folder is {File.GetUnixFileMode(state)}, not 0700");
        // SQLite gives a sidecar the database's mode; check any that exist (the store runs in
        // rollback-journal mode, so usually none does between transactions).
        Assert(File.GetUnixFileMode(databasePath) == privateFile, $"the database is {File.GetUnixFileMode(databasePath)}, not 0600");
        foreach (var path in new[] { "-wal", "-shm", "-journal" }.Select(suffix => databasePath + suffix).Where(File.Exists))
            Assert(File.GetUnixFileMode(path) == privateFile, $"{Path.GetFileName(path)} is {File.GetUnixFileMode(path)}, not 0600");
        SqliteConnection.ClearAllPools();

        // An install from before the fix: a 0644 database in a 0755 folder is repaired on launch.
        File.SetUnixFileMode(state, umaskDirectory);
        File.SetUnixFileMode(databasePath, privateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var reopened = LinuxApplicationDatabase.Open(paths);
        Assert(File.GetUnixFileMode(state) == privateDirectory, "an existing 0755 state folder was not repaired to 0700");
        Assert(File.GetUnixFileMode(databasePath) == privateFile, "an existing 0644 database was not repaired to 0600");
        await reopened.InitializeAsync();
        SqliteConnection.ClearAllPools();
    }
    finally
    {
        ProcessUmask.Set(previousMask);
        Directory.Delete(root, recursive: true);
    }
}

sealed class InteractionFixture
{
    public FakeShortcuts Shortcuts { get; } = new();
    public FakePushToTalk PushToTalk { get; } = new();
    public FakeTextInjection Injection { get; } = new();
    public FakeRecording Recording { get; } = new();
    public LinuxInteractionCoordinator Create() => new(Shortcuts, PushToTalk, Injection, Recording, new InlineDispatcher());
}

sealed class WhisperTranscriberFixture : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-whisper-route-{Guid.NewGuid():N}");
    public WhisperTranscriberFixture(LocalWhisperBackend backend, bool allowFallback, string runtime)
        : this(new LinuxWhisperRuntimePreference(backend, allowFallback), runtime)
    {
    }

    public WhisperTranscriberFixture(LinuxWhisperRuntimePreference preference, string runtime)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "ggml-test.bin"), [1]);
        AudioPath = Path.Combine(_root, "audio.wav");
        File.WriteAllBytes(AudioPath, [1]);
        Service = new FakeLocalWhisperService(runtime);
        Transcriber = new LinuxLocalWhisperTranscriber(
            _root, Service, new FixedWhisperPreferences(preference));
    }
    public string AudioPath { get; }
    public FakeLocalWhisperService Service { get; }
    public LinuxLocalWhisperTranscriber Transcriber { get; }
    public void Dispose()
    {
        Transcriber.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}

sealed class FixedWhisperPreferences(LinuxWhisperRuntimePreference preference) : ILinuxWhisperRuntimePreferenceSource
{
    public LinuxWhisperRuntimePreference Resolve() => preference;
}

sealed class FakeLocalWhisperService(string runtime) : ILocalWhisperService
{
    public LocalWhisperLoadOptions? LoadOptions { get; private set; }
    public int TranscribeCalls { get; private set; }
    public LocalWhisperRequest? LastRequest { get; private set; }
    public bool IsLoaded => LoadOptions is not null;
    public string? Runtime => runtime;
    public Task<LocalWhisperResult> LoadAsync(LocalWhisperLoadOptions options, CancellationToken cancellationToken = default)
    {
        LoadOptions = options;
        return Task.FromResult(LocalWhisperResult.Success(string.Empty, runtime));
    }
    public Task<LocalWhisperResult> TranscribeAsync(LocalWhisperRequest request, CancellationToken cancellationToken = default)
    {
        TranscribeCalls++;
        LastRequest = request;
        var timestamps = request.IncludeWordTimestamps
            ? new LocalWhisperTimestamps(
                [new(0, 0, 0.8, "Ray GPU route")],
                [new("Ray", 0, 0.3, 0.95), new("GPU", 0.3, 0.8, 0.9)],
                "Ray GPU route")
            : null;
        return Task.FromResult(LocalWhisperResult.Success("Ray GPU route", runtime, timestamps));
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class CapturingPostProcessor : ITranscriptionPostProcessor
{
    public Mode? Mode { get; private set; }
    public ApplicationContextSnapshot? Context { get; private set; }

    /// <summary>
    /// The model this fake claims actually ran (issue #314). Null means "the
    /// processor did not name one", which is the pre-fix behaviour and must
    /// still fall back to the labels stored on the Mode.
    /// </summary>
    public string? ResolvedModel { get; set; }

    /// <summary>When set, returned as-is instead of an applied result.</summary>
    public PortablePostProcessingResult? Result { get; set; }

    public Task<PortablePostProcessingResult> ProcessAsync(
        string transcript,
        Mode mode,
        CancellationToken cancellationToken = default) =>
        ProcessAsync(transcript, mode, null, cancellationToken);

    public Task<PortablePostProcessingResult> ProcessAsync(
        string transcript,
        Mode mode,
        ApplicationContextSnapshot? applicationContext,
        CancellationToken cancellationToken = default)
    {
        Mode = mode;
        Context = applicationContext;
        return Task.FromResult(
            Result ?? PortablePostProcessingResult.Applied($"processed {transcript}", "test-provider", ResolvedModel));
    }
}

/// <summary>Reports a packaged Whisper library for exactly the given backends.</summary>
sealed class FixedRuntime(params NativeComputeBackend[] backends) : INativeRuntimeLocator
{
    public NativeRuntimeCapabilities Capabilities =>
        new("linux-x64", "X64", true, false, true, backends.ToHashSet());
    public PlatformResult<string> FindLibrary(string component, NativeComputeBackend backend) =>
        backends.Contains(backend)
            ? PlatformResult<string>.Success($"/opt/test/{backend}/lib{component}.so")
            : PlatformResult<string>.Failure("native_runtime.library_not_found", "missing");
    public PlatformResult<string> FindExecutable(string component) =>
        PlatformResult<string>.Failure("native_runtime.executable_not_found", "missing");
}

sealed class FixedGpu(GpuInfo? gpu) : IGpuInfoProvider
{
    public PlatformResult<GpuInfo?> GetBestGpu() => PlatformResult<GpuInfo?>.Success(gpu);
    public void ClearCache() { }
}

sealed class FixedSettingsFile(string json) : IPrivateFileService
{
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents) => PlatformResult.Success();
    public PlatformResult WriteAllTextAtomically(string path, string contents) => PlatformResult.Success();
    public PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(null);
    public PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(json);
    public PlatformResult Delete(string path) => PlatformResult.Success();
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
}

sealed class MemoryCredentialStore : ICredentialStore
{
    public Dictionary<string, byte[]> Values { get; } = [];
    public PlatformResult<byte[]?> Read(string resource, string account) =>
        PlatformResult<byte[]?>.Success(resource == "HyperWhisper" && Values.TryGetValue(account, out var value)
            ? value.ToArray()
            : null);
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
    public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
}

sealed class FixedDeviceIdentity : IDeviceIdentityProvider
{
    public PlatformResult<DeviceIdentity> GetDeviceIdentity() =>
        PlatformResult<DeviceIdentity>.Success(new("device-id", DeviceIdentitySource.PlatformMachineId));
}

sealed class NoLocalTranscriber : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(false, "None", "Not configured");
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default) =>
        Task.FromResult(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.BackendUnavailable, "Not configured"));
}

sealed class MissingPrivateFiles : IPrivateFileService
{
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents) => PlatformResult.Success();
    public PlatformResult WriteAllTextAtomically(string path, string contents) => PlatformResult.Success();
    public PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(null);
    public PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(null);
    public PlatformResult Delete(string path) => PlatformResult.Success();
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
}

sealed class StaticPaths(string root) : IAppPaths
{
    public string DataDirectory => root;
    public string ConfigDirectory => root;
    public string CacheDirectory => root;
    public string StateDirectory => root;
    public string LogsDirectory => root;
    public string ModelsDirectory => root;
    public string RecordingsDirectory => root;
    public string RuntimeDirectory => root;
    public string TemporaryDirectory => root;
}

sealed class FakeShortcuts : IGlobalShortcutService
{
    private IReadOnlyDictionary<string, GlobalShortcut> _registered = new Dictionary<string, GlobalShortcut>();
    public IReadOnlyDictionary<string, GlobalShortcut> Current => _registered;
    public int RegistrationCount { get; private set; }
    public string? FailNextName { get; set; }
    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutPressed;
    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutReleased;
    public int StartCount { get; private set; }
    public PlatformResult Start() { StartCount++; return PlatformResult.Success(); }
    public IReadOnlyDictionary<string, PlatformResult> RegisterShortcuts(IReadOnlyCollection<NamedShortcut> shortcuts)
    {
        RegistrationCount++;
        _registered = shortcuts
            .Where(value => value.Name != FailNextName)
            .ToDictionary(value => value.Name, value => value.Shortcut);
        var results = shortcuts.ToDictionary(
            value => value.Name,
            value => value.Name == FailNextName
                ? PlatformResult.Failure("shortcut_grab_failed", "The shortcut is already in use.")
                : PlatformResult.Success());
        FailNextName = null;
        return results;
    }
    public void Press(string name) => ShortcutPressed?.Invoke(this, new(name, _registered[name]));
    public void Release(string name) => ShortcutReleased?.Invoke(this, new(name, _registered[name]));
    public void EmitRaw(string name, GlobalShortcut shortcut) => ShortcutPressed?.Invoke(this, new(name, shortcut));
    public void Clear() => _registered = new Dictionary<string, GlobalShortcut>();
    public void ResetKeyboardState() { }
    public void Dispose() { }
}

sealed class FakePushToTalk : IPushToTalkMonitor
{
    public event EventHandler? Pressed;
    public event EventHandler? Released;
    public event EventHandler? Interfered;
    public void Configure(PushToTalkConfiguration configuration) { }
    public PlatformResult Start() => PlatformResult.Success();
    public void RaisePressed() => Pressed?.Invoke(this, EventArgs.Empty);
    public void RaiseReleased() => Released?.Invoke(this, EventArgs.Empty);
    public void RaiseInterfered() => Interfered?.Invoke(this, EventArgs.Empty);
    public void Reset() { }
    public void ResetToIdle() { }
    public void Dispose() { }
}

sealed class FakeTextInjection : ITextInjectionService
{
    public List<string> Events { get; } = [];
    public string? CopiedText { get; private set; }
    public string? InjectedText { get; private set; }
    public bool IsCapturedTargetAvailable => true;
    public void CaptureTarget() => Events.Add("capture");
    public void StartSession() => Events.Add("session-start");
    public void EndSession() => Events.Add("session-end");
    public void CancelPendingClipboardRestore() { }
    public void ScheduleClipboardRestore(TimeSpan delay) => Events.Add("restore-scheduled");
    public ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(CancellationToken cancellationToken = default)
    { Events.Add("restore-now"); return ValueTask.FromResult(PlatformResult.Success()); }
    public ValueTask<PlatformResult> CopyToClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        CopiedText = text;
        return ValueTask.FromResult(PlatformResult.Success());
    }
    public ValueTask<TextInjectionOutcome> InjectTranscriptAsync(string text, CancellationToken cancellationToken = default)
    {
        InjectedText = text;
        return ValueTask.FromResult(TextInjectionOutcome.Pasted);
    }
    public void Dispose() { }
}

sealed class FakeRecording : IInteractionRecordingSession
{
    public bool IsActive { get; private set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }
    public int CancelCount { get; private set; }
    public PlatformResult StartResult { get; set; } = PlatformResult.Success();
    public InteractionStopOutcome StopOutcome { get; set; } = new(PlatformResult.Success());
    public bool ThrowOnStop { get; set; }
    public bool IsStreaming { get; private set; }
    public ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken = default)
    { StartCount++; IsStreaming = kind == InteractionRecordingKind.Streaming; IsActive = StartResult.IsSuccess; return ValueTask.FromResult(StartResult); }
    public ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
    { StopCount++; IsActive = false; if (ThrowOnStop) throw new InvalidOperationException("expected"); return ValueTask.FromResult(StopOutcome); }
    public ValueTask CancelAsync(CancellationToken cancellationToken = default)
    { CancelCount++; IsActive = false; return ValueTask.CompletedTask; }
    public void SetActive(bool active) => IsActive = active;
}

sealed class InlineDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;
    public void Post(Action action) => action();
    public ValueTask InvokeAsync(Func<ValueTask> action, CancellationToken cancellationToken = default) => action();
}

sealed class FakeContextProvider : IApplicationContextProvider
{
    public PlatformResult<ApplicationContextSnapshot?> Result { get; set; } =
        PlatformResult<ApplicationContextSnapshot?>.Success(null);
    public ValueTask<PlatformResult<ApplicationContextSnapshot?>> GatherAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Result);
    public void Dispose() { }
}

sealed class FakeOcr : IScreenOcrService
{
    public int Calls { get; private set; }
    public PlatformResult<string?> Result { get; set; } = PlatformResult<string?>.Success(null);
    public ValueTask<PlatformResult<string?>> CaptureAndRecognizeAsync(int maxCharacters = 2000,
        CancellationToken cancellationToken = default)
    { Calls++; return ValueTask.FromResult(Result); }
}

sealed class ThrowingPostProcessor : ITranscriptionPostProcessor
{
    public Task<PortablePostProcessingResult> ProcessAsync(string transcript, Mode mode,
        CancellationToken cancellationToken = default) => throw new InvalidOperationException("expected");
}

sealed class FakeTrayTarget
{
    public List<string> Events { get; } = [];
    public bool Active { get; private set; }
    public bool Importing { get; set; }
    public TaskCompletionSource? StartGate { get; init; }
    public bool OnboardingOpen { get; set; }
    public bool ThrowOnSelect { get; init; }
    public static readonly Guid KnownMode = Guid.Parse("6f1c1f0e-2a8f-4d0b-9a65-3b0f2a1c7d11");

    public LinuxTrayActionHandler CreateHandler() => new(
        () => Active,
        () => Importing,
        async _ =>
        {
            Events.Add("start");
            Active = true;
            if (StartGate is not null) await StartGate.Task;
        },
        _ => { Events.Add("stop"); Active = false; return Task.CompletedTask; },
        _ => { Events.Add("file"); return Task.CompletedTask; },
        () => Events.Add("mic-default"),
        () => Events.Add("mic-previous"),
        () => Events.Add("mic-next"),
        id =>
        {
            if (ThrowOnSelect) throw new InvalidOperationException("select");
            if (id != KnownMode) return false;
            Events.Add("mode:" + id);
            return true;
        },
        () => OnboardingOpen,
        () => Events.Add("modes"),
        () => Events.Add("history"),
        () => Events.Add("settings"),
        () => Events.Add("help"),
        () => Events.Add("support"),
        () => Events.Add("feedback"),
        () => Events.Add("show"),
        () => Events.Add("hide"),
        () => Events.Add("quit"),
        text => text);
}

sealed class FakeHistory(Transcript transcript) : ITranscriptionHistoryStore
{
    public Transcript? Updated { get; private set; }
    public Task<Transcript?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Transcript?>(transcript);
    public Task AddAsync(Transcript value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<bool> UpdateAsync(Transcript value, CancellationToken cancellationToken = default)
    { Updated = value; return Task.FromResult(true); }
    public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(true);
}

sealed class FakeMicrophoneVolume : IMicrophoneVolumeService
{
    public int RestoreCalls { get; private set; }
    public PlatformResult BoostIfNeeded(string deviceId) => PlatformResult.Success();
    public PlatformResult Restore() { RestoreCalls++; return PlatformResult.Success(); }
    public PlatformResult<float?> ReadLevel(string deviceId) => PlatformResult<float?>.Success(1);
}

sealed class FakeKeepWarm : IMicrophoneKeepWarmService
{
    public int ResumeCalls { get; private set; }
    public void Configure(bool enabled, string? deviceId) { }
    public void SuspendForRecording() { }
    public void ResumeAfterRecording(string? deviceId) => ResumeCalls++;
    public void Dispose() { }
}

sealed class FakeAudioEnvironmentSession : IAudioEnvironmentSession
{
    public int RestoreCalls { get; private set; }
    public bool ObservedCancellationCanBeCanceled { get; private set; }
    public ValueTask RestoreAsync(CancellationToken cancellationToken = default)
    { RestoreCalls++; ObservedCancellationCanBeCanceled = cancellationToken.CanBeCanceled; return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class CapturingHttpHandler : HttpMessageHandler
{
    // Owned by hw-net (`LATENCY_OPT_OUT_HEADER`, providers/hyperwhisper_cloud.rs).
    // Restated here because the constant is not exported over the FFI; a drift
    // fails the Rust tests before it reaches this one.
    internal const string OptOutHeaderName = "X-Latency-Opt-Out";

    public List<string?> OptOutValues { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        OptOutValues.Add(request.Headers.TryGetValues(OptOutHeaderName, out var values)
            ? values.Single() : null);
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"text\":\"ok\"}", System.Text.Encoding.UTF8, "application/json"),
        });
    }
}

sealed class OptOutCredentials : ICloudCredentialSource
{
    public ValueTask<CloudCredential?> GetCredentialAsync(
        CloudTranscriptionProvider provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Both a license key (HyperWhisper Cloud) and an API key (direct vendor),
        // so one source serves both halves of the test.
        return ValueTask.FromResult<CloudCredential?>(
            new CloudCredential("test-api-key", "test-license-key", "test-device"));
    }
}

sealed class InspectingPlaybackService : IAudioPlaybackService
{
    public event EventHandler? PlaybackEnded { add { } remove { } }
    public event EventHandler<TimeSpan>? PositionChanged { add { } remove { } }
    public event EventHandler<TimeSpan>? DurationReady { add { } remove { } }
    public event EventHandler<PlatformError>? PlaybackFailed { add { } remove { } }
    public bool IsPlaying => false;
    public bool IsLoaded => LoadedPath is not null;
    public TimeSpan TotalDuration => TimeSpan.Zero;
    public string? LoadedFilePath => LoadedPath;
    public string? LoadedPath { get; private set; }
    public List<string> LoadAttempts { get; } = [];

    /// <summary>
    /// Mirrors the real Pulse player: it reads the canonical 44-byte layout and refuses anything
    /// else. A fake that accepted every path could not tell a decode that produces a playable file
    /// from one that produces a file the player then rejects.
    /// </summary>
    public PlatformResult Load(string audioPath)
    {
        LoadAttempts.Add(audioPath);
        using (var stream = File.OpenRead(audioPath))
        {
            if (PcmWaveHeader.TryRead(stream, out _) != PcmWaveHeaderStatus.Valid)
                return PlatformResult.Failure("audio_format_unsupported", "Not canonical PCM.");
        }
        LoadedPath = audioPath;
        return PlatformResult.Success();
    }
    public void Play() { }
    public void Pause() { }
    public void Stop() { }
    public void Seek(TimeSpan position) { }
    public void Dispose() { }
}

sealed class FakeSileroSession : ISileroInferenceSession
{
    public List<float[]> States { get; } = [];
    public PlatformResult<SileroInferenceResult> Run(float[] frame, float[] state)
    {
        States.Add(state.ToArray());
        return PlatformResult<SileroInferenceResult>.Success(new(States.Count == 2 ? 0.75f : 0.25f,
            Enumerable.Repeat(1f, 256).ToArray()));
    }
    public void Dispose() { }
}

sealed class OnboardingCredentials(params (string Account, string Value)[] values) : IProviderCredentialSource
{
    private readonly Dictionary<string, string> _values = values.ToDictionary(item => item.Account, item => item.Value);

    public ValueTask<ProviderCredential?> GetCredentialAsync(
        string account, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_values.TryGetValue(account, out var value)
            ? new ProviderCredential(value) : null);
    }
}

sealed class OnboardingLocalModels(params string[] installed) : ILocalModelReadinessSource
{
    private readonly HashSet<string> _installed = installed.ToHashSet(StringComparer.Ordinal);

    public ValueTask<bool> IsInstalledAsync(
        ModelCapability model, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_installed.Contains(model.ModelId));
    }
}

static class ProcessUmask
{
    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint NativeUmask(uint mask);

    public static uint Set(uint mask) => NativeUmask(mask);
}

// #2282: a live stream whose provider closed the socket (1011) after one final had been pasted or copied
// saved the error as the History row's Text, so the user's words were only on the clipboard. The row
// goes through the real HistoryRepository and is read back from SQLite.
static class LiveFailureHistoryTests
{
    public static async Task KeepsDeliveredText()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hw-2282-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new StaticPaths(root);
            var database = new ApplicationDb(paths);
            await database.InitializeAsync();
            var history = new HistoryRepository(database, paths);
            const string failure = "The streaming provider closed the session unexpectedly.";

            async Task<Transcript> SaveAsync(string? received)
            {
                var row = new Transcript
                {
                    Status = TranscriptStatus.Processing,
                    Text = "Live transcription in progress",
                    Date = DateTime.UtcNow,
                    Mode = "Live",
                };
                await history.AddAsync(row);
                LinuxInteractionRecordingSession.RecordLiveFailure(row, received, failure, 1.4);
                _ = await history.UpdateAsync(row);
                return await history.GetAsync(row.Id) ?? throw new InvalidOperationException("the live row was not saved");
            }

            var delivered = await SaveAsync("the quick brown fox");
            Check(delivered.Status == TranscriptStatus.Failed, $"a failed stream saved as {delivered.Status}, not Failed");
            Check(delivered.Text == "the quick brown fox" && delivered.TranscribedText == "the quick brown fox",
                $"the delivered text was not kept in History: Text='{delivered.Text}', TranscribedText='{delivered.TranscribedText}'");
            Check(delivered.FailedReason == failure, $"the failure reason was lost: '{delivered.FailedReason}'");
            Check(Math.Abs(delivered.Duration - 1.4) < 0.001, $"duration was {delivered.Duration}");

            foreach (var nothing in new[] { null, "", "  " })
            {
                var empty = await SaveAsync(nothing);
                Check(empty.Status == TranscriptStatus.Failed && empty.Text == failure && empty.FailedReason == failure
                        && string.IsNullOrEmpty(empty.TranscribedText),
                    $"a stream that delivered nothing must still save the error as its text: Text='{empty.Text}'");
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
