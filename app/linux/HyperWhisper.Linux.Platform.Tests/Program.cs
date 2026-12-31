using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Linux.Platform.Audio;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Security;
using HyperWhisper.Linux.Platform.SystemIntegration;
using HyperWhisper.Platform.Abstractions;

[assembly: SupportedOSPlatform("linux")]

var tests = new (string Name, Func<Task> Run)[]
{
    ("XDG paths honor absolute overrides", XdgOverrides),
    ("XDG paths ignore relative overrides", XdgRelativeFallback),
    ("recordings path honors safe persisted override", RecordingsPathOverride),
    ("recordings path rejects relative and root overrides", RecordingsPathRejectsUnsafe),
    ("recordings directory validator requires private writable path", RecordingsDirectoryValidation),
    ("private writes create exact 0600 files", PrivateFileMode),
    ("database permissions repair an existing store and its sidecars", DatabasePermissionsRepairExisting),
    ("private overwrite restores exact 0600", PrivateOverwriteMode),
    ("atomic failure preserves prior contents", AtomicFailurePreservesTarget),
    ("private reads reject permissive files", RejectPermissiveRead),
    ("private delete is idempotent when the file was never written", PrivateDeleteIsIdempotent),
    ("evdev drops unrelated keys at boundary", DropsUnrelatedKeys),
    ("evdev emits configured logical shortcut", EmitsConfiguredShortcut),
    ("evdev session binding replacement preserves held actions", EvdevSessionBindingReplacement),
    ("evdev Ctrl+Alt alone toggles on its release, either order", EvdevModifierChordAloneFiresOnRelease),
    ("evdev Ctrl+Alt+Left never toggles, either release order", EvdevModifierChordWithKeyDoesNotFire),
    ("evdev Ctrl+Alt+Shift never toggles", EvdevModifierChordWithModifierDoesNotFire),
    ("evdev a key on another device spoils a held Ctrl+Alt", EvdevModifierChordSpoiledAcrossDevices),
    ("evdev a same-name rebind drops a held Ctrl+Alt", EvdevModifierChordDroppedOnRebind),
    ("evdev push-to-talk modifier-only chord fires on press", EvdevPushToTalkChordFiresOnPress),
    ("evdev service toggles a modifier-only chord on its release", EvdevServiceModifierChordFiresOnRelease),
    ("evdev disposal is bounded for uncooperative devices", EvdevDisposalBounded),
    ("evdev all-EACCES opens report the group fix, not missing devices", EvdevAllDeniedReportsPermission),
    ("evdev mixed or empty opens keep today's codes", EvdevMixedOrEmptyKeepsTodaysCodes),
    ("evdev permission code reaches Start unchanged", EvdevPermissionCodeReachesStart),
    ("input group membership reads /etc/group against the process groups", InputGroupMembershipCheck),
    ("global shortcut capability probe is content-free and closes sources", ShortcutCapabilityProbe),
    ("X11 mapper preserves logical shortcut privacy", X11ShortcutPrivacy),
    ("X11 modifier-only shortcuts emit press and release", X11ModifierShortcut),
    ("X11 shortcut released modifier-first fires again", X11ModifierFirstRelease),
    ("X11 maps multi-modifier-only shortcuts in either order", X11MultiModifierShortcut),
    ("X11 Ctrl+Alt alone toggles on its release, either order", X11ModifierChordAloneFiresOnRelease),
    ("X11 Ctrl+Alt+Left never toggles, either release order", X11ModifierChordWithKeyDoesNotFire),
    ("X11 Ctrl+Alt+Shift never toggles", X11ModifierChordWithModifierDoesNotFire),
    ("X11 push-to-talk modifier chord still fires on press", X11PushToTalkChordFiresOnPress),
    ("true Xorg selects XGrabKey instead of evdev", XorgSelectsXGrabKey),
    ("X11 XGrabKey host integration", X11GrabIntegration),
    ("X11 Display mutation is serialized with reader", X11ConcurrentMutationIntegration),
    ("X11 Ctrl+Alt toggle ignores Ctrl+Alt+Left on a real server", X11ModifierChordIntegration),
    ("StatusNotifierItem action protocol is bounded", StatusNotifierProtocol),
    ("StatusNotifierItem accepts every allowlisted action", StatusNotifierAllowlist),
    ("StatusNotifierItem rejects payload and casing variants", StatusNotifierRejectsPayloads),
    ("StatusNotifierItem bounded reader drains oversized lines", StatusNotifierBoundedReader),
    ("StatusNotifierItem dispatch is typed and subscriber-safe", StatusNotifierDispatch),
    ("StatusNotifierItem preserves legacy window events", StatusNotifierLegacyEvents),
    ("StatusNotifierItem helper exposes only fixed actions", StatusNotifierHelperManifest),
    ("StatusNotifierItem helper disconnect is observable", StatusNotifierDisconnect),
    ("StatusNotifierItem startup cancellation stops helper", StatusNotifierStartupCancellation),
    ("StatusNotifierItem helper serves dbusmenu on a private bus", StatusNotifierHelperServesDbusmenu),
    ("tray mode menu caps rows and keeps the active mode", TrayModeMenuCapsRows),
    ("tray mode labels are bounded single lines", TrayModeLabelsAreBounded),
    ("tray mode snapshot is one ASCII line", TrayModeSnapshotIsOneAsciiLine),
    ("tray mode clicks resolve only against the published snapshot", TrayModeClicksResolveAgainstSnapshot),
    ("StatusNotifierItem helper serves Select Mode over a private bus", StatusNotifierHelperServesSelectMode),
    ("StatusNotifierItem service resolves a real Select Mode click", StatusNotifierServiceResolvesModeClick),
    ("StatusNotifierItem helper shows the app's status, language and file modes", TrayStatusHelperTests.HelperShowsTheStatus),
    ("the recording icon is a red tile with a white rocket of the same shape", TrayStatusHelperTests.RecordingIconKeepsItsShape),
    ("StatusNotifierItem helper refreshes Select Mode for a KDE-style host", StatusNotifierHelperRefreshesSubmenuForKde),
    ("tray microphone menu orders and bounds its rows", TrayMicrophoneMenuOrdersRows),
    ("tray microphone snapshot is one ASCII line", TrayMicrophoneSnapshotIsOneAsciiLine),
    ("tray microphone clicks resolve only against the published snapshot", TrayMicrophoneClicksResolveAgainstSnapshot),
    ("StatusNotifierItem helper serves the Microphone list over a private bus", StatusNotifierHelperServesMicrophones),
    ("StatusNotifierItem helper refreshes Microphone for a KDE-style host", StatusNotifierHelperRefreshesMicrophoneForKde),
    ("StatusNotifierItem service delivers both lists of a burst and resolves a microphone click", StatusNotifierServiceDeliversBothMenus),
    ("StatusNotifierItem helper outlives a stdin that is not the app's pipe", StatusNotifierHelperIgnoresNonPipeStdinEnd),
    ("event dispatch isolates failing subscribers", IsolatesSubscribers),
    ("Pulse recorder writes private canonical WAV", PulseRecorderWritesWave),
    ("Pulse recorder names the file of a capture that failed", PulseRecorderNamesFailedCapture),
    ("a recording goes on with another microphone", MicrophoneFailoverTests.GoesOnWithAnotherMicrophone),
    ("a broken stream prefers the chosen microphone", MicrophoneFailoverTests.PrefersTheChosenMicrophone),
    ("a stream moved off its unplugged microphone is left", MicrophoneFailoverTests.LeavesAStreamThatWasMoved),
    ("a recording ends when no microphone is left", MicrophoneFailoverTests.EndsWhenNoMicrophoneIsLeft),
    ("a stop never waits for a hung sound server", MicrophoneFailoverTests.StopNeverWaitsForAHungSoundServer),
    ("a lost capture is named, stopped and transcribed", MicrophoneFailoverTests.CaptureLossStopsAndTranscribes),
    ("microphones unloaded during a recording", MicrophoneFailoverTests.RealSourcesUnloaded),
    ("Pulse recorder reports unavailable capability", PulseRecorderUnavailable),
    ("Pulse record fragment is 20 ms of whole frames", PulseRecordFragmentSize),
    ("Pulse buffer attributes match the pa_buffer_attr layout", PulseBufferAttributesLayout),
    ("Pulse record requests the fragment and playback keeps server defaults", PulseBufferAttributesSelection),
    ("Pulse recorder reads in fragment-sized blocks", PulseRecorderReadsFragmentBlocks),
    ("Pulse open passes the buffer attributes to pa_simple_new", PulseOpenPassesBufferAttributes),
    ("Pulse playback delegates PCM and ends safely", PulsePlaybackDelegates),
    ("Pulse playback isolates failing subscribers", PulsePlaybackSubscriberSafety),
    ("WAV reader recomputes an unpatched data length", WaveHeaderRecomputesDataLength),
    ("WAV reader rejects sample-free and non-canonical files", WaveHeaderRejectsEmptyAndInvalid),
    ("WAV playback stops at the declared data length", WavePlaybackStopsAtTheDeclaredDataLength),
    ("injection falls back losslessly to clipboard", InjectionClipboardFallback),
    ("injection uses uinput after clipboard", InjectionUsesUInput),
    ("injection restores captured clipboard", InjectionRestoresClipboard),
    ("injection restores every captured MIME format", InjectionRestoresAllFormats),
    ("clipboard privacy policy reaches copy-only and paste paths", ClipboardPrivacyPolicyPropagation),
    ("clipboard privacy policy is safe under concurrent updates", ClipboardPrivacyPolicyConcurrency),
    ("clipboard privacy hint is enabled only by policy", ClipboardPrivacyMimePolicy),
    ("clipboard privacy reports unsupported without native ownership", ClipboardPrivacyUnsupported),
    ("injection refuses a secure field before clipboard mutation", InjectionRefusesSecureField),
    ("injection falls back when captured target is lost", InjectionTargetLost),
    ("injection falls back when target changes before paste", InjectionTargetChanged),
    ("injection propagates cancellation", InjectionCancellation),
    ("disposing injection cancels scheduled restore", InjectionDisposalSafety),
    ("chained dictations inside the restore window restore the user clipboard", InjectionChainedDictationsRestoreUserClipboard),
    ("chained dictations keep the user clipboard with the privacy hint on", InjectionChainedDictationsWithPrivacyHint),
    ("a user copy between chained dictations is what comes back", InjectionUserCopyBetweenDictationsComesBack),
    ("a rich user copy of the transcript text is snapshotted afresh", InjectionRichUserCopyOfTranscriptIsSnapshotted),
    ("a single dictation restores the user clipboard", InjectionSingleDictationRestoresUserClipboard),
    ("a transcript left with no restore is snapshotted by the next dictation", InjectionTranscriptLeftWithoutRestoreIsSnapshotted),
    ("a copy-only transcript with a restore keeps the user clipboard in a chain", InjectionCopyOnlyChainKeepsUserClipboard),
    ("two dictations from an empty clipboard inside the restore delay leave the second", InjectionEmptyClipboardChainLeavesSecondTranscript),
    ("three dictations from an empty clipboard leave the last", InjectionEmptyClipboardThreeChainLeavesLastTranscript),
    ("after the restore delay an empty-clipboard transcript is the user's clipboard", InjectionEmptyClipboardTranscriptAfterDelayIsRestored),
    ("a user copy after an empty-clipboard dictation is what comes back", InjectionEmptyClipboardUserCopyComesBack),
    ("an empty-clipboard transcript left with no restore is snapshotted", InjectionEmptyClipboardRestoreOffIsSnapshotted),
    ("a no-write dictation inside the empty-clipboard window keeps it", InjectionEmptyClipboardNoWriteSessionKeepsWindow),
    ("a cancelled dictation inside the empty-clipboard window keeps it", InjectionEmptyClipboardCancelledSessionKeepsWindow),
    ("a restore-off write inside the empty-clipboard window ends it", InjectionEmptyClipboardRestoreOffWriteEndsWindow),
    ("a cancelled chained dictation restores the user clipboard at once", InjectionCancelledChainedDictationRestoresAtOnce),
    ("a chained dictation that writes nothing keeps the user clipboard", InjectionNoWriteChainedDictationKeepsUserClipboard),
    ("own-transcript match reads every target a transcript write publishes", InjectionOwnTranscriptMatchByTargets),
    ("a restore that finishes after a chained session starts keeps its snapshot", InjectionInFlightRestoreKeepsChainedSnapshot),
    ("a user copy in the restore window survives the scheduled restore", InjectionUserCopyInRestoreWindowSurvivesScheduledRestore),
    ("with no copy in the restore window the snapshot is restored", InjectionNoCopyInRestoreWindowRestoresSnapshot),
    ("a user copy survives the immediate restore", InjectionUserCopySurvivesImmediateRestore),
    ("a cancelled dictation keeps a copy made while recording", InjectionCancelledDictationKeepsUserCopy),
    ("chained dictations keep a user copy made after the last paste", InjectionChainedDictationsKeepUserCopyAfterLastPaste),
    ("an unreadable clipboard restores as before", InjectionUnreadableClipboardRestoresAsBefore),
    ("a clipboard too large to snapshot skips the restore", InjectionTooLargeClipboardSkipsRestore),
    ("a clipboard with an undeliverable target restores as before", InjectionUndeliverableClipboardRestoresAsBefore),
    ("a clipboard with excess targets skips the restore", InjectionExcessTargetsClipboardSkipsRestore),
    ("a Copy button press in the restore window survives the restore", InjectionCopyButtonInRestoreWindowSurvivesRestore),
    ("Wayland AT-SPI target accepts stable focused identity", AtSpiTargetStable),
    ("Wayland AT-SPI target rejects changed identity", AtSpiTargetChanged),
    ("Wayland AT-SPI capture does not block the recording start", AtSpiCaptureTests.CaptureDoesNotBlockStart),
    ("Wayland AT-SPI walk is launched before CaptureTarget returns, not behind the probe", AtSpiCaptureTests.CaptureLaunchesWalkBeforeReturning),
    ("Wayland AT-SPI probe that said no skips the walk", AtSpiCaptureTests.ProbeSaidNoSkipsWalk),
    ("Wayland AT-SPI capture slower than the stale limit counts as nothing", AtSpiCaptureTests.SlowCaptureCountsAsNothing),
    ("Wayland AT-SPI capture from an ended session never reaches the next", AtSpiCaptureTests.StaleCaptureIsDiscarded),
    ("Wayland session end during the capture wait copies only", AtSpiCaptureTests.SessionEndDuringCaptureWaitCopiesOnly),
    ("Wayland capture past the wait limit copies only", AtSpiCaptureTests.CaptureTimeoutCopiesOnly),
    ("Wayland paste makes two AT-SPI walks, not three", AtSpiCaptureTests.PasteUsesTwoFocusQueries),
    ("Wayland nothing focused copies only with the opt-in off", AtSpiCaptureTests.SettingOffNothingFocusedCopiesOnly),
    ("Wayland nothing focused pastes with the opt-in on", AtSpiCaptureTests.SettingOnNothingFocusedPastes),
    ("Wayland AT-SPI unavailable pastes with the opt-in on", AtSpiCaptureTests.SettingOnAtSpiUnavailablePastes),
    ("Wayland changed or lost target copies only with the opt-in on", AtSpiCaptureTests.SettingOnChangedOrLostTargetCopiesOnly),
    ("Wayland node focused only at paste time copies only with the opt-in on", AtSpiCaptureTests.SettingOnNodeAppearedAtPasteCopiesOnly),
    ("Wayland password field is skipped with the opt-in on", AtSpiCaptureTests.SettingOnSecureFieldIsSkipped),
    ("Wayland paste waits for the focus the overlay gave up, and still pastes only into the captured field (#3349)", AtSpiCaptureTests.PasteWaitsForReleasedFocus),
    ("X11 target path is unchanged by the Wayland capture and opt-in", AtSpiCaptureTests.X11TargetPathUnchanged),
    ("AT-SPI insertion context matches Windows terminators", AtSpiInsertionContextClassification),
    ("AT-SPI insertion context rejects content-bearing output", AtSpiInsertionContextPrivacy),
    ("clipboard failure prevents uinput", ClipboardFailurePreventsUInput),
    ("uinput exception preserves clipboard fallback", UInputExceptionFallsBack),
    ("injection session start warms uinput and session end releases it", InjectionSessionWarmsAndReleasesUInput),
    ("injection survives a throwing uinput warm and release", InjectionSurvivesThrowingUInputWarm),
    ("uinput on-demand paste waits out the settle time, then writes the chord in order", UInputPasteBackendTests.OnDemandPasteWaitsForSettle),
    ("uinput paste on a young warmed device waits only the remainder", UInputPasteBackendTests.WarmedDeviceWaitsOnlyTheRemainder),
    ("uinput paste on a device warmed long ago does not wait", UInputPasteBackendTests.WarmedLongAgoDoesNotWait),
    ("uinput out-of-session paste destroys the device only after the release delay", UInputPasteBackendTests.OutOfSessionDestroyIsDeferred),
    ("uinput session reuses one device and releases it after the session", UInputPasteBackendTests.SessionReusesOneDeviceAndReleasesIt),
    ("uinput next session keeps the device a released session left", UInputPasteBackendTests.NextSessionKeepsTheDeviceOfAReleasedOne),
    ("uinput session ending during the settle wait still destroys only after the release delay", UInputPasteBackendTests.SessionEndDuringSettleStillDefersTheDestroy),
    ("uinput release timer after a slow final write destroys only the release delay after it returned", UInputPasteBackendTests.SlowFinalWriteDelaysTheDestroyFromItsReturn),
    ("uinput dispose after a slow final write waits the release delay from its return", UInputPasteBackendTests.DisposeAfterSlowWriteWaitsFromItsReturn),
    ("uinput dispose destroys the device and refuses later work", UInputPasteBackendTests.DisposeDestroysTheDevice),
    ("uinput release before the warm runs creates no device", UInputPasteBackendTests.ReleaseBeforeTheWarmRunsCreatesNothing),
    ("uinput writes the key-ups after a failed write", UInputPasteBackendTests.KeyUpsWrittenAfterAFailedWrite),
    ("uinput create failure writes nothing", UInputPasteBackendTests.CreateFailureIsReported),
    ("uinput warm does not block and a paste waits for it", UInputPasteBackendTests.WarmDoesNotBlockAndPasteWaitsForIt),
    ("uinput native factory reports a missing /dev/uinput", UInputPasteBackendTests.NativeFactoryReportsMissingUInput),
    ("Wayland fallback advertises partial multi-MIME restore", CommandClipboardCapability),
    ("Wayland capture reads with --no-newline", CommandClipboardReadArguments),
    ("clipboard write returns when the helper forks a selection server", CommandClipboardWriteForkingHelper),
    ("a clipboard write Hyprland dropped goes through wl-copy, and one that arrived does not (#3349)", CommandClipboardDroppedNativeWrite),
    ("a clipboard readback that fails or hangs keeps every restored format and ends in time (#3349)", CommandClipboardUnreadableReadback),
    ("real wl-copy and xclip writes return at once", CommandClipboardRealWriteReturnsPromptly),
    ("Wayland native owner receives every MIME format", NativeWaylandRestore),
    ("Hyprland bridge: the user's text survives repeated dictations", HyprlandRepeatedDictationsKeepUserText),
    ("Hyprland bridge: rich content survives repeated dictations", HyprlandRepeatedDictationsKeepRichContent),
    ("Hyprland bridge: a user copy in the restore window stays", HyprlandUserCopyStays),
    ("Hyprland bridge: an empty text type is filled only from other text", HyprlandEmptyTextFilledFromOtherText),
    ("Hyprland bridge: an empty copy is restored, not replaced by the transcript", HyprlandEmptyCopyIsRestored),
    ("clipboard restore rejects snapshots above 32 MiB", ClipboardSnapshotBound),
    ("native X11 owner receives every MIME format", NativeX11Restore),
    ("native X11 owner serves every MIME format", NativeX11RoundTrip),
    ("native X11 owner sleeps while it holds the clipboard", NativeX11IdleSleeps),
    ("XWayland owner bridges text HTML and PNG", XWaylandRoundTrip),
    ("external desktop helpers have a hard timeout", ExternalHelperTimeout),
    ("a helper with discarded output keeps the hard timeout", ExternalHelperDiscardedOutputTimeout),
    ("external desktop helper output is bounded promptly", ExternalHelperOutputBound),
    ("X11 application context parses active window safely", X11ApplicationContext),
    ("Wayland application context uses AT-SPI", WaylandApplicationContext),
    ("GNOME Wayland prefers companion D-Bus", GnomeWaylandApplicationContext),
    ("KDE Wayland prefers KWin companion D-Bus", KdeWaylandApplicationContext),
    ("Application context carries a shared app-type classification", ApplicationContextIsClassified),
    ("An unclassifiable application context keeps the other default", ApplicationContextClassificationDefaults),
    ("Wayland companion falls back explicitly to AT-SPI", WaylandCompanionFallback),
    ("Wayland context reports unsupported without AT-SPI", WaylandContextUnsupported),
    ("active application timeout is explicit", ApplicationContextTimeout),
    ("file reveal percent-encodes the file URI", FileRevealTests.EncodesTheUri),
    ("file reveal selects the file through FileManager1", FileRevealTests.SelectsTheFileThroughFileManager1),
    ("file reveal falls back to opening the folder", FileRevealTests.FallsBackToTheFolder),
    ("file reveal reports when nothing opens", FileRevealTests.ReportsWhenNothingOpens),
    ("file reveal reports a missing file and runs nothing", FileRevealTests.ReportsAMissingFile),
    ("file reveal leaves a foreground file manager running", FileRevealTests.LeavesAForegroundFileManagerRunning),
    ("OCR uses private files, truncates, and cleans up", OcrPrivateCleanup),
    ("OCR capture failure cleans up", OcrCaptureFailureCleanup),
    ("OCR cancellation propagates and cleans up", OcrCancellationCleanup),
    ("OCR exposes portal capture hook capability", OcrPortalCapability),
    ("portal screenshot maps consent outcomes", PortalScreenshotOutcomes),
    ("portal screenshot cancellation propagates", PortalScreenshotCancellation),
    ("Wayland active-app host integration", WaylandApplicationContextIntegration),
    ("portal screenshot host integration", PortalScreenshotIntegration),
    ("Xvfb active-window integration", X11ApplicationContextIntegration),
    ("Linux runtime locator resolves packaged backend variants", RuntimeLocatorVariants),
    ("Linux runtime locator matches published app output", RuntimeLocatorPublishedOutput),
    ("CUDA backend choice falls back without the hyperwhisper-cuda runtime", CudaChoiceFallsBackWithoutCudaPackage),
    ("child launcher preserves literal argv", ChildProcessLiteralArgv),
    ("child launcher terminates process tree", ChildProcessTermination),
    ("GPU detector rejects software Vulkan renderer", GpuRejectsSoftwareRenderer),
    ("GPU detector requires CUDA hardware evidence", GpuCudaEvidence),
    ("host GPU evidence never promotes software renderer", HostGpuEvidence),
    ("Pulse input enumeration drops sink monitors and marks the default", PulseInputEnumeration),
    ("Pulse input enumeration promotes a microphone when the default is a monitor", PulseInputDefaultIsMonitor),
    ("Pulse input enumeration reports an empty success when every source is a monitor", PulseInputAllMonitorsIsEmptySuccess),
    ("Pulse device change notifies once without re-entrant recursion", PulseDeviceChangeIsNotReentrant),
    ("Pulse nested refresh reuses the list the raising frame enumerated", PulseNestedRefreshReusesTheEnumeratedList),
    ("Pulse recursion stays bounded when the device set flaps", PulseDeviceFlapCannotRecurse),
    ("Pulse refresh after a raise still enumerates", PulseRefreshAfterARaiseStillEnumerates),
    ("Pulse guard stays armed while a second service raises", PulseGuardStaysArmedWhileASecondServiceRaises),
    ("streaming audio emits copied chunks safely", StreamingAudioCapture),
    ("streaming audio Stop interrupts a blocked source", StreamingAudioBlockedStop),
    ("streaming parec asks for a 20 ms fragment only when opted in", StreamingParecLatencyArguments),
    ("streaming pw-record passes --raw only when its help lists it", StreamingPwRecordRawArguments),
    ("streaming audio groups reads into 100 ms chunks and flushes the tail", StreamingAudioGroupsHundredMillisecondChunks),
    ("streaming audio level survives a clipped -32768 sample", StreamingAudioLevelSurvivesClipping),
    ("private credential fallback is owner-only", PrivateCredentialFallback),
    ("Secret Service keeps credential out of argv", SecretServiceArgvPrivacy),
    ("Secret Service tells a failed lookup from no stored credential", SecretServiceLookupFailure),
    ("external process runner keeps stderr only when asked", ExternalProcessCapturesErrorOnlyWhenAsked),
    ("single-instance socket signals primary safely", SingleInstanceSocket),
    ("single-instance guard admits exactly one of two launches racing a stale socket", SingleInstanceStaleSocketRace),
    ("single-instance guard excludes launches with different runtime dirs on one database", SingleInstanceKeyedByDatabaseDirectory),
    ("single-instance guard defers to a running pre-lock build", SingleInstanceDefersToPreLockBuild),
    ("opened files reach the running instance, whole and in order, without raising its window", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.FilesReachTheInstance)),
    ("a one-byte launch from an older build still raises the window and hands over no files", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.OldClientStillActivates)),
    ("a running older build gets one plain activation and the files are reported as not taken", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.OldServerTakesNothing)),
    ("a running pre-lock build gets one plain activation and the files are reported as not taken", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.PreLockServerTakesNothing)),
    ("malformed and oversized hand-offs are refused and the instance keeps serving", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.MalformedMessagesAreRefused)),
    ("a slow sender holds up nobody and is cut off", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.SlowSenderHoldsUpNobody)),
    ("files of a sender that gave up are not taken", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.SenderThatGaveUpIsIgnored)),
    ("many launches at once each hand over all their files", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.ManySendersAtOnce)),
    ("a launch with files takes over from an instance that is quitting", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.TakesOverFromAQuittingInstance)),
    ("a launch with files takes over from an instance that died before it answered", () => WithTemporaryDirectoryAsync(OpenedFileHandoffTests.TakesOverFromACrashedInstance)),
    ("XDG autostart is atomic and owner-only", XdgAutostart),
    ("push-to-talk emits only configured logical action", PushToTalkPrivacy),
    ("push-to-talk double-press latches and unlatches", PushToTalkDoubleLock),
    ("push-to-talk hold activation and release are debounced", PushToTalkHoldDebounce),
    ("push-to-talk isolates event subscribers", PushToTalkSubscriberIsolation),
    ("evdev interference is content-free", PushToTalkInterferencePrivacy),
    ("push-to-talk active interference cancels without key data", PushToTalkActiveInterference),
    ("interaction registers cancel and change-mode actions atomically", InteractionActionRegistration),
    ("interaction suppresses repeats and emits content-free mode changes", InteractionActionPrivacy),
    ("interaction ignores toggle and push-to-talk while a result is in flight", InteractionIgnoresInputWhileProcessing),
    ("interaction accepts unassigned and multi-modifier shortcuts", InteractionFlexibleShortcutValidation),
    ("interaction conflicts and registration failures restore prior bindings", InteractionActionRollback),
    ("a refused shortcut set still takes the restore delay and double-press lock (#2934)", InteractionKeepShortcuts),
    ("a refused shortcut set does not strand a held push-to-talk press (#2934)", InteractionKeepShortcutsWhileHeld),
    ("a shortcut recorder pauses every shortcut and gets them back after (#3297)", InteractionPause),
    ("interaction restores live X11 grabs after registration failure", InteractionX11Rollback),
    ("clipboard restore delay applies when shortcuts cannot start", RestoreDelayWithoutShortcuts),
    ("clipboard restore delay applies when push-to-talk cannot start", RestoreDelayWithoutPushToTalk),
    ("clipboard restore delay applies when a new configuration is rejected", RestoreDelayAfterRejectedConfiguration),
    ("bare Escape is armed only for an active recording", SessionCancelLifecycle),
    ("cancel confirmation preserves the active desktop session", SessionCancelConfirmationPreservesSession),
    ("queued API cancel survives caller cancellation", QueuedApiCancelSurvivesCallerCancellation),
    ("a late second Stop leaves the import that started after the dictation", LateInteractionTests.LateStopLeavesTheNextJob),
    ("a second Escape leaves the import that started after the dictation", LateInteractionTests.SecondEscapeLeavesTheNextJob),
    ("a second cancel shortcut leaves the import that started after the dictation", LateInteractionTests.SecondCancelShortcutLeavesTheNextJob),
    ("a second Cancel click leaves the import that started after the dictation", LateInteractionTests.SecondCancelButtonLeavesTheNextJob),
    ("a second overlay confirm leaves the import that started after the dictation", LateInteractionTests.SecondOverlayConfirmLeavesTheNextJob),
    ("a cancel pressed after the next dictation was asked for reaches it", LateInteractionTests.CancelReachesTheNextDictation),
    ("Enter confirms the cancel question, only where the app in front does not get it", RecordingStartPlatformTests.EnterConfirmsTheCancel),
    ("push-to-talk released while the recording starts ends it", RecordingStartPlatformTests.ReleaseDuringTheStartEndsIt),
    ("the computer stays awake from the start to the result", RecordingStartPlatformTests.KeepsAwakeWithoutAGap),
    ("a new recordings folder counts at once, and an unavailable one is replaced", RecordingStartPlatformTests.RecordingFolderChangesAndFallsBack),
    ("Escape during the transcription ends it, and is then given back", LateInteractionTests.EscapeEndsTheTranscription),
    ("Escape never cancels a job that is not a recording", LateInteractionTests.EscapeNeverCancelsAJobThatIsNoRecording),
    ("session cancel registration failure restores idle bindings", SessionCancelRegistrationRollback),
    ("session cancel arm racing disposal restores idle bindings", SessionCancelDisposalRace),
    ("X11 session cancel failure restores existing grabs", SessionCancelX11Rollback),
    ("interaction duration limit stops UI and shortcut recordings once", InteractionDurationLimitStopsOnce),
    ("manual completion disarms interaction duration limit", InteractionDurationLimitManualCompletion),
    ("disposing interaction disarms duration limit callback", InteractionDurationLimitDisposal),
    ("max recording duration defaults to one hour and Off arms nothing", InteractionDurationLimitDefaultAndOff),
    ("max recording duration stops and transcribes once with the armed limit", InteractionDurationLimitStopsAndTranscribes),
    ("a stale duration-limit callback never stops a newer recording", InteractionDurationLimitStaleAttemptIgnored),
    ("a max duration change applies to the next recording, not the current one", InteractionDurationLimitSnapshotAtStart),
    ("device identity hashes machine id internally", DeviceIdentityHashesMachineId),
    ("device identity persists owner-only fallback", DeviceIdentityFallback),
    ("host device identity is privacy-preserving", HostDeviceIdentity),
    ("microphone volume boosts and restores every channel", MicrophoneVolumeRoundTrip),
    ("microphone volume reports pactl unsupported", MicrophoneVolumeUnsupported),
    ("microphone keep-warm suspends and resumes child", MicrophoneKeepWarmLifecycle),
    ("microphone keep-warm never opens the server default source", MicrophoneKeepWarmNeedsASelectedDevice),
    ("microphone keep-warm resumed twice keeps one capture child", MicrophoneKeepWarmResumedTwiceOpensOneSource),
    ("microphone keep-warm reconfigure returns on a blocked UI context", MicrophoneKeepWarmReconfigureOnBlockedContext),
    ("microphone keep-warm suspend returns on a blocked UI context", MicrophoneKeepWarmSuspendOnBlockedContext),
    ("microphone keep-warm stuck teardown never touches the replacement source", MicrophoneKeepWarmStuckTeardownSparesReplacement),
    ("microphone keep-warm turned off during a recording stays off after the restore", KeepWarmThreadContractTests.TurnedOffWhileRecordingStaysOff),
    ("microphone keep-warm turned on during a recording opens one source on resume", KeepWarmThreadContractTests.TurnedOnWhileRecordingOpensOnceOnResume),
    ("Linux child process terminate and dispose return on a blocked UI context", ChildProcessTeardownOnBlockedContext),
    ("sound effects expose unsupported and safe success", SoundEffectsPaths),
    ("a sound effect does not block the caller while the player runs", SoundEffectDoesNotBlockCaller),
    ("audio environment mute restores exact prior state", AudioEnvironmentMuteRestore),
    ("audio environment unchanged requires no backend", AudioEnvironmentUnchanged),
    ("audio environment duck restores channel volumes", AudioEnvironmentDuckRestore),
    ("device watch counts only source add/remove and server changes", DeviceWatcherTests.OnlySourceAndServerEventsCount),
    ("device watch turns a plug-in burst into one debounced event and ends pactl on dispose", DeviceWatcherTests.BurstIsOneDebouncedEvent),
    ("device watch re-reads and resubscribes after the sound server restarts", DeviceWatcherTests.ServerRestartRaisesAndResubscribes),
    ("device watch re-reads the list every time a subscription is established", DeviceWatcherTests.SubscribingRereadsTheList),
    ("device watch falls back to polling when pactl subscribe cannot start", DeviceWatcherTests.NoSubscribeDegradesToPolling),
    ("muffle moves other apps' streams and restores only those", MuffleTests.MovesOtherStreamsAndRestoresOnlyThose),
    ("muffle pump low-passes the monitor into the real sink", MuffleTests.PumpFiltersTheMonitorIntoTheRealSink),
    ("muffle recovers a stale sink from a crashed run", MuffleTests.StaleSinkIsRecovered),
    ("muffle falls back to duck when it cannot start", MuffleTests.FallsBackToDuck),
    ("muffle restore retries after failure and honours cancel", MuffleTests.RestoreRetriesAndCancels),
    ("muffle hands the sink to a recording that starts during restore", MuffleTests.NewRecordingTakesOverDuringRestore),
    ("muffle puts streams back when a helper dies", MuffleTests.HelperDeathPutsStreamsBack),
    ("muffle moves nothing into a sink that never carries audio", MuffleTests.SilentSinkMovesNothing),
    ("muffle stopped before audio arrives moves nothing and stays open", MuffleTests.RestoreBeforeAudioArrives),
    ("muffle quit flushes a pending restore at once", MuffleTests.QuitFlushesAPendingRestore),
    ("muffle never hands a dead run to the next recording", MuffleTests.DeadRunIsNotClaimed),
    ("muffle prepare does not block the caller", MuffleTests.PrepareDoesNotBlockTheCaller),
    ("muffle moves a stream that starts right after the scan", MuffleTests.StreamBetweenScanAndSubscribeIsMoved),
    ("muffle pactl subscribe dies with the app", MuffleTests.TiedChildDiesWithTheApp),
    ("muffle restore of an overtaken generation leaves the new claim muffled", MuffleTests.StaleRestoreDoesNotReleaseANewClaim),
    ("muffle helper death during a move strands no stream", MuffleTests.HelperDeathDuringAMoveStrandsNothing),
    ("audio restore joiners share the owner's failure and honour their own cancel", MuffleTests.JoinedRestoreSharesTheOutcome),
    ("muffle teardown stops the helpers and unloads when the move-back fails", MuffleTests.TeardownUnloadsWhenTheMoveBackFails),
    ("muffle keeps a run whose claim-time teardown failed, for the quit", MuffleTests.FailedClaimTeardownKeepsTheRun),
    ("muffle parses pactl JSON and parent pids", MuffleTests.ParsesPactlJson),
    ("UI dispatcher posts and invokes through context", UiDispatcherContext),
    ("UI dispatcher cancellation skips queued work", UiDispatcherCancellation),
    ("window chrome overrides force app or native chrome (#3236)", WindowChromePolicyTests.OverridesForceTheMode),
    ("window chrome treats unknown override values as automatic (#3236)", WindowChromePolicyTests.UnknownOverridesMeanAutomatic),
    ("window chrome follows the window manager's frame extents (#3236)", WindowChromePolicyTests.FrameExtentsDecideAutomaticMode),
    ("window chrome keeps the app chrome on malformed frame extents (#3236)", WindowChromePolicyTests.MalformedFrameExtentsKeepTheAppChrome),
    ("window chrome measures the frame when the window manager reports no extents (twm, #3236)", WindowChromePolicyTests.MeasuredFrameDecidesWhenNoExtentsAreReported),
    ("window chrome trusts reported frame extents over the measured frame (#3236)", WindowChromePolicyTests.ReportedExtentsOutrankTheMeasuredFrame),
    ("window frame extents reader never throws without a window or display (#3236)", WindowChromePolicyTests.FrameExtentsReaderNeverThrows),
    ("paste keys follow the app and the layout", UInputPasteBackendTests.ShortcutAndLayoutDecideTheKeys),
    ("paste into an app without an accessibility tree", PasteTargetTests.AppWithoutAccessibilityIsPasted),
    ("paste brings the first window back", PasteTargetTests.FirstWindowIsBroughtBack),
    ("paste stops when the window leaves", PasteTargetTests.WindowThatLeavesBeforeThePasteIsNotPastedInto),
    ("paste only copies where no text can go", PasteTargetTests.PlaceThatTakesNoTextIsCopyOnly),
    ("paste skips a password field in a known window", PasteTargetTests.PasswordFieldInKnownWindowIsSkipped),
    ("paste into terminals uses Ctrl+Shift+V", PasteTargetTests.TerminalsTakeControlShiftV),
    ("paste into a remote desktop keeps the text", PasteTargetTests.RemoteDesktopKeepsTheText),
    ("paste rules know an app by any name", PasteTargetTests.AppsAreKnownByAnyName),
    ("paste into a moved field of the same app", PasteTargetTests.SameAppFieldIsReady),
    ("desktop windows are parsed", PasteTargetTests.DesktopWindowsAreParsed),
    ("GNOME companion brings a window back", PasteTargetTests.GnomeCompanionBringsProcessBack),
    ("focused field answer is parsed", PasteTargetTests.FocusAnswerIsParsed),
    ("paste key follows the keyboard layout", PasteTargetTests.PasteKeyFollowsTheLayout),
    ("site, tab and field reach the context", ScreenContextTests.SiteAndTabReachTheContext),
    ("field context belongs to the window in front", ScreenContextTests.FieldBelongsToTheWindowInFront),
    ("private apps give no field text", ScreenContextTests.PrivateAppsGiveNoText),
    ("screen text is read in the user's language", ScreenContextTests.OcrReadsTheUsersLanguage),
    ("screen image is the right monitor", ScreenContextTests.ScreenImageIsTheRightMonitor),
    ("Escape is held only while it cancels", ScreenContextTests.EscapeIsHeldOnlyWhileItCancels),
    ("Escape helper gives the key back", ScreenContextTests.EscapeHelperGivesTheKeyBack),
    ("real windows and fields", LiveDesktopTests.RealWindowsAndFields),
};

var failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {test.Name}: {exception.Message}");
    }
}

Console.WriteLine($"{tests.Length - failed}/{tests.Length} tests passed");
return failed == 0 ? 0 : 1;

static Task XdgOverrides()
{
    var paths = new LinuxAppPaths(
        new FakeEnvironment("/users/test", new Dictionary<string, string>
        {
            ["XDG_DATA_HOME"] = "/xdg/data",
            ["XDG_CONFIG_HOME"] = "/xdg/config",
            ["XDG_CACHE_HOME"] = "/xdg/cache",
            ["XDG_STATE_HOME"] = "/xdg/state",
            ["XDG_RUNTIME_DIR"] = "/run/user/42",
            ["TMPDIR"] = "/var/tmp",
        }),
        new FakeUser(42));

    Assert.Equal("/xdg/data/hyperwhisper", paths.DataDirectory);
    Assert.Equal("/xdg/config/hyperwhisper", paths.ConfigDirectory);
    Assert.Equal("/xdg/cache/hyperwhisper", paths.CacheDirectory);
    Assert.Equal("/xdg/state/hyperwhisper/logs", paths.LogsDirectory);
    Assert.Equal("/run/user/42/hyperwhisper", paths.RuntimeDirectory);
    Assert.Equal("/var/tmp/hyperwhisper-42", paths.TemporaryDirectory);
    return Task.CompletedTask;
}

static Task XdgRelativeFallback()
{
    var paths = new LinuxAppPaths(
        new FakeEnvironment("/users/test", new Dictionary<string, string>
        {
            ["XDG_DATA_HOME"] = "relative/data",
            ["XDG_RUNTIME_DIR"] = "relative/runtime",
        }),
        new FakeUser(7));

    Assert.Equal("/users/test/.local/share/hyperwhisper", paths.DataDirectory);
    Assert.Equal("/users/test/.local/share/hyperwhisper/runtime", paths.RuntimeDirectory);
    return Task.CompletedTask;
}

static Task RecordingsPathOverride() => WithTemporaryDirectory(directory =>
{
    var configHome = Path.Combine(directory, "config");
    var custom = Path.Combine(directory, "voice");
    var configDirectory = Path.Combine(configHome, "hyperwhisper");
    Directory.CreateDirectory(configDirectory);
    File.WriteAllText(Path.Combine(configDirectory, "settings.json"),
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["storage.recordingsDirectory"] = custom,
        }));
    var paths = new LinuxAppPaths(
        new FakeEnvironment(directory, new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = configHome }),
        new FakeUser(9));
    Assert.Equal(custom, paths.RecordingsDirectory);
});

static Task RecordingsPathRejectsUnsafe() => WithTemporaryDirectory(directory =>
{
    var configHome = Path.Combine(directory, "config");
    var configDirectory = Path.Combine(configHome, "hyperwhisper");
    Directory.CreateDirectory(configDirectory);
    var settings = Path.Combine(configDirectory, "settings.json");
    File.WriteAllText(settings, "{\"storage.recordingsDirectory\":\"relative\"}");
    var environment = new FakeEnvironment(directory, new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = configHome });
    var paths = new LinuxAppPaths(environment, new FakeUser(9));
    Assert.Equal(Path.Combine(directory, ".local/share/hyperwhisper/recordings"), paths.RecordingsDirectory);
    File.WriteAllText(settings, "{\"storage.recordingsDirectory\":\"/\"}");
    paths = new LinuxAppPaths(environment, new FakeUser(9));
    Assert.Equal(Path.Combine(directory, ".local/share/hyperwhisper/recordings"), paths.RecordingsDirectory);
});

static Task RecordingsDirectoryValidation() => WithTemporaryDirectory(directory =>
{
    Assert.Equal("storage.path_relative", LinuxRecordingDirectoryValidator.ValidateAndPrepare("relative").Error?.Code);
    Assert.Equal("storage.path_root", LinuxRecordingDirectoryValidator.ValidateAndPrepare("/").Error?.Code);
    var target = Path.Combine(directory, "private-recordings");
    var valid = LinuxRecordingDirectoryValidator.ValidateAndPrepare(target);
    Assert.True(valid.IsSuccess);
    Assert.Equal(target, valid.Value);
    Assert.True(Directory.Exists(target));
    Assert.True(!Directory.EnumerateFileSystemEntries(target).Any());
});

static Task PrivateFileMode() => WithTemporaryDirectory(directory =>
{
    var path = Path.Combine(directory, "token");
    var service = new LinuxPrivateFileService();
    Assert.Success(service.WriteAllTextAtomically(path, "secret"));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    Assert.Equal("secret", service.ReadAllText(path).Value);
});

static Task DatabasePermissionsRepairExisting() => WithTemporaryDirectory(directory =>
{
    // #2573: a store from before the fix is 0644 in a 0755 folder; the existing file must be
    // chmodded, not re-created, and an existing file is not a failure.
    var state = Path.Combine(directory, "hyperwhisper");
    Directory.CreateDirectory(state);
    File.SetUnixFileMode(state, (UnixFileMode)0b111_101_101);
    var database = Path.Combine(state, "hyperwhisper.db");
    File.WriteAllText(database, "store");
    File.WriteAllText(database + "-journal", "journal");
    File.SetUnixFileMode(database, (UnixFileMode)0b110_100_100);
    File.SetUnixFileMode(database + "-journal", (UnixFileMode)0b110_100_100);
    Assert.Success(LinuxDatabaseFilePermissions.Secure(database));
    Assert.Equal((UnixFileMode)0b111_000_000, File.GetUnixFileMode(state));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(database));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(database + "-journal"));
    Assert.Equal("store", File.ReadAllText(database));
});

static Task PrivateOverwriteMode() => WithTemporaryDirectory(directory =>
{
    var path = Path.Combine(directory, "token");
    File.WriteAllText(path, "old");
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    var service = new LinuxPrivateFileService();
    Assert.Success(service.WriteAllTextAtomically(path, "new"));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    Assert.Equal("new", File.ReadAllText(path));
});

static Task AtomicFailurePreservesTarget() => WithTemporaryDirectory(directory =>
{
    var path = Path.Combine(directory, "token");
    File.WriteAllText(path, "old");
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    var service = new LinuxPrivateFileService(new UnixPrivateFilePermissions(), new FailingReplace());
    var result = service.WriteAllTextAtomically(path, "new");
    Assert.True(result.IsFailure);
    Assert.Equal("old", File.ReadAllText(path));
    Assert.Equal(0, Directory.GetFiles(directory, "*.tmp").Length);
});

static Task RejectPermissiveRead() => WithTemporaryDirectory(directory =>
{
    var path = Path.Combine(directory, "token");
    File.WriteAllText(path, "secret");
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    var result = new LinuxPrivateFileService().ReadAllText(path);
    Assert.True(result.IsFailure);
    Assert.Equal("private_file_insecure", result.Error!.Code);
});

// A fresh install has never written the autostart file, so its parent directory is absent
// too. Deleting must still report success: the caller asked for the file to be gone.
static Task PrivateDeleteIsIdempotent() => WithTemporaryDirectory(directory =>
{
    var service = new LinuxPrivateFileService();
    Assert.Success(service.Delete(Path.Combine(directory, "token")));
    Assert.Success(service.Delete(Path.Combine(directory, "autostart", "hyperwhisper.desktop")));
    var autostart = new LinuxAutostartService(directory, Path.Combine(directory, "hyperwhisper"), "/bin/true", service);
    Assert.Success(autostart.Disable());
});

static Task EvdevAllDeniedReportsPermission()
{
    string[] paths = ["/dev/input/event0", "/dev/input/event1"];
    var notMember = new LinuxKeyboardSourceFactory(() => paths, Deny, new FakeInputGroups("alice", "hyperwhisper-input:x:990:bob\n", 1000))
        .OpenKeyboardSources();
    Assert.Equal(0, notMember.Sources.Count);
    Assert.Equal(EvdevErrorCodes.PermissionDenied, notMember.ErrorCode);

    var relogin = new LinuxKeyboardSourceFactory(() => paths, Deny, new FakeInputGroups("alice", "hyperwhisper-input:x:990:bob,alice\n", 1000))
        .OpenKeyboardSources();
    Assert.Equal(EvdevErrorCodes.PermissionRelogin, relogin.ErrorCode);

    // The process already carries gid 990 and is still refused: joining cannot help, the udev rule
    // has not been applied, so this must not fall through to the join code.
    var active = new LinuxKeyboardSourceFactory(() => paths, Deny, new FakeInputGroups("alice", "hyperwhisper-input:x:990:alice\n", 1000, 990))
        .OpenKeyboardSources();
    Assert.Equal(0, active.Sources.Count);
    Assert.Equal(EvdevErrorCodes.PermissionRules, active.ErrorCode);
    return Task.CompletedTask;
}

static Task EvdevMixedOrEmptyKeepsTodaysCodes()
{
    var groups = new FakeInputGroups("alice", "hyperwhisper-input:x:990:\n", 1000);
    var mixed = new LinuxKeyboardSourceFactory(() => ["/dev/input/event0", "/dev/input/event1"],
        path => path.EndsWith('0') ? throw new UnauthorizedAccessException() : throw new IOException("ENODEV"), groups)
        .OpenKeyboardSources();
    Assert.Equal("evdev_unavailable", mixed.ErrorCode);

    var empty = new LinuxKeyboardSourceFactory(() => [], Deny, groups).OpenKeyboardSources();
    Assert.Equal("evdev_unavailable", empty.ErrorCode);

    var keyboard = new FakeSource("event1");
    var partial = new LinuxKeyboardSourceFactory(() => ["/dev/input/event0", "/dev/input/event1"],
        path => path.EndsWith('0') ? throw new UnauthorizedAccessException() : keyboard, groups)
        .OpenKeyboardSources();
    Assert.Equal(null, partial.ErrorCode);
    Assert.Equal(1, partial.Sources.Count);

    var enumeration = new LinuxKeyboardSourceFactory(() => throw new UnauthorizedAccessException(), Deny, groups)
        .OpenKeyboardSources();
    Assert.Equal("evdev_enumeration_failed", enumeration.ErrorCode);
    return Task.CompletedTask;
}

static Task EvdevPermissionCodeReachesStart()
{
    var factory = new LinuxKeyboardSourceFactory(() => ["/dev/input/event0"], Deny,
        new FakeInputGroups("alice", "hyperwhisper-input:x:990:\n", 1000));
    using var service = new LinuxGlobalShortcutService(factory, null);
    var started = service.Start();
    Assert.True(started.IsFailure, "Start succeeded with every keyboard node refused");
    Assert.Equal(EvdevErrorCodes.PermissionDenied, started.Error!.Code);
    Assert.Equal(false, service.GetCapabilities().Available);
    return Task.CompletedTask;
}

static Task InputGroupMembershipCheck()
{
    const string groups = "root:x:0:\ninput:x:104:alice\nhyperwhisper-input:x:990:bob,alice\n";
    // Listed in /etc/group but the session's groups predate it: log out and back in.
    Assert.Equal(InputGroupMembership.NeedsRelogin, InputGroupCheck.Check(new FakeInputGroups("alice", groups, 1000, 104)));
    // First setup offers the same three steps a failed shortcut start reports.
    Assert.Equal(EvdevErrorCodes.PermissionRelogin, LinuxInputAccess.MissingStep(new FakeInputGroups("alice", groups, 1000, 104)));
    Assert.Equal(EvdevErrorCodes.PermissionRules, LinuxInputAccess.MissingStep(new FakeInputGroups("alice", groups, 1000, 104, 990)));
    Assert.Equal(EvdevErrorCodes.PermissionDenied, LinuxInputAccess.MissingStep(new FakeInputGroups("carol", groups, 1000)));
    // The process carries gid 990: already active.
    Assert.Equal(InputGroupMembership.Active, InputGroupCheck.Check(new FakeInputGroups("alice", groups, 1000, 104, 990)));
    // Not listed, and a name that only prefixes a member does not count.
    Assert.Equal(InputGroupMembership.NotMember, InputGroupCheck.Check(new FakeInputGroups("ali", groups, 1000)));
    Assert.Equal(InputGroupMembership.NotMember, InputGroupCheck.Check(new FakeInputGroups("carol", groups, 1000)));
    // Membership in another group (input) is not membership in hyperwhisper-input.
    Assert.Equal(InputGroupMembership.NotMember,
        InputGroupCheck.Check(new FakeInputGroups("alice", "input:x:104:alice\nhyperwhisper-input:x:990:\n", 1000)));
    // No group line, or no readable /etc/group: the join instruction is the safe answer.
    Assert.Equal(InputGroupMembership.NotMember, InputGroupCheck.Check(new FakeInputGroups("alice", "root:x:0:\n", 1000)));
    Assert.Equal(InputGroupMembership.NotMember, InputGroupCheck.Check(new FakeInputGroups("alice", null, 1000)));
    // CRLF line endings and spaces around members still parse.
    Assert.Equal(InputGroupMembership.NeedsRelogin,
        InputGroupCheck.Check(new FakeInputGroups("alice", "hyperwhisper-input:x:990:bob, alice\r\n", 1000)));
    return Task.CompletedTask;
}

static IEvdevSource Deny(string path) => throw new UnauthorizedAccessException("EACCES");

static async Task DropsUnrelatedKeys()
{
    var source = new FakeSource("keyboard", Frame(48, 1), Frame(48, 0));
    using var service = new LinuxGlobalShortcutService(new FakeSourceFactory(source), null);
    service.RegisterShortcuts([new NamedShortcut("record", new GlobalShortcut(ShortcutModifiers.Control, new ShortcutKeyCode("A")))]);
    var count = 0;
    service.ShortcutPressed += (_, _) => count++;
    Assert.Success(service.Start());
    await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal(0, count);
}

static async Task EmitsConfiguredShortcut()
{
    var source = new FakeSource("keyboard", Frame(29, 1), Frame(30, 1), Frame(30, 0));
    using var service = new LinuxGlobalShortcutService(new FakeSourceFactory(source), null);
    service.RegisterShortcuts([new NamedShortcut("record", new GlobalShortcut(ShortcutModifiers.Control, new ShortcutKeyCode("A")))]);
    var events = new List<string>();
    service.ShortcutPressed += (_, args) => events.Add($"down:{args.Name}");
    service.ShortcutReleased += (_, args) => events.Add($"up:{args.Name}");
    Assert.Success(service.Start());
    await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal("down:record,up:record", string.Join(',', events));
}

static Task EvdevSessionBindingReplacement()
{
    var toggle = EvdevShortcutMapper.Map(new NamedShortcut(
        LinuxInteractionCoordinator.ToggleActionName,
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Shift, new("Space")))).Value!;
    var escape = EvdevShortcutMapper.Map(new NamedShortcut(
        LinuxInteractionCoordinator.SessionCancelActionName,
        new GlobalShortcut(ShortcutModifiers.None, new("Escape")))).Value!;
    var filter = new EvdevShortcutFilter();
    filter.ReplaceBindings([toggle]);
    _ = filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, 29, 1));
    _ = filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, 42, 1));
    var pressed = filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, 57, 1));
    Assert.Equal(LinuxInteractionCoordinator.ToggleActionName, pressed.Signals.Single().Shortcut.Name);

    filter.ReplaceBindings([toggle, escape]);
    var released = filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, 57, 0));
    Assert.True(!released.Signals.Single().Pressed);
    var cancelled = filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, 1, 1));
    Assert.Equal(LinuxInteractionCoordinator.SessionCancelActionName, cancelled.Signals.Single().Shortcut.Name);

    filter.ReplaceBindings([toggle]);
    filter.ReplaceBindings([toggle, escape]);
    var unrelatedRelease = filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, 29, 0));
    Assert.True(unrelatedRelease.Signals.All(signal => signal.Shortcut.Name != LinuxInteractionCoordinator.SessionCancelActionName));
    return Task.CompletedTask;
}

// Issue #1725. evdev codes: Ctrl_L 29, Alt_L 56, Shift_L 42, Left 105. Value 1 is a
// press, 0 a release, 2 an auto-repeat. Only the toggle is registered, so Shift and
// Left are irrelevant codes the filter drops after noting that they spoiled the chord.
static string RunEvdevToggle(X11ModifierOnlyTrigger trigger, params (ushort Code, int Value)[] input)
{
    var toggle = EvdevShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))).Value!;
    var filter = new EvdevShortcutFilter(trigger);
    filter.ReplaceBindings([toggle]);
    var events = new List<string>();
    foreach (var (code, value) in input)
        foreach (var signal in filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, code, value)).Signals)
            events.Add((signal.Pressed ? "down:" : "up:") + signal.Shortcut.Name);
    return string.Join(',', events);
}

static Task EvdevModifierChordAloneFiresOnRelease()
{
    // Nothing fires while the chord is held; it fires on the release that breaks it.
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease, (29, 1), (56, 1)));
    Assert.Equal("down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (56, 0), (29, 0)));
    Assert.Equal("down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (56, 1), (29, 1), (56, 0), (29, 0)));
    // A held Alt that auto-repeats is not another key joining the chord. It re-arms.
    Assert.Equal("down:toggle,up:toggle,down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (56, 2), (56, 2), (29, 0), (56, 0),
        (29, 1), (56, 1), (29, 0), (56, 0)));
    // The other Ctrl joining the chord is still the chord.
    Assert.Equal("down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (97, 1), (97, 0), (29, 0), (56, 0)));
    return Task.CompletedTask;
}

static Task EvdevModifierChordWithKeyDoesNotFire()
{
    // Ctrl+Alt+Left, Left released first.
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (105, 1), (105, 0), (56, 0), (29, 0)));
    // Ctrl+Alt+Left, a modifier released before Left (either one).
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (105, 1), (56, 0), (105, 0), (29, 0)));
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (105, 1), (29, 0), (105, 0), (56, 0)));
    // A spoiled chord does not leak into the next one: Ctrl+Alt+Left, then Ctrl+Alt alone.
    Assert.Equal("down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (105, 1), (105, 0), (56, 0),
        (56, 1), (56, 0), (29, 0)));
    // A registered key binding joining the chord spoils it the same way.
    var toggle = EvdevShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))).Value!;
    var left = EvdevShortcutMapper.Map(new NamedShortcut("left",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt, new("ArrowLeft")))).Value!;
    var filter = new EvdevShortcutFilter();
    filter.ReplaceBindings([toggle, left]);
    var names = new List<string>();
    foreach (var (code, value) in new (ushort, int)[] { (29, 1), (56, 1), (105, 1), (105, 0), (56, 0), (29, 0) })
        names.AddRange(filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, code, value)).Signals
            .Select(signal => signal.Shortcut.Name));
    Assert.Equal("left,left", string.Join(',', names));
    return Task.CompletedTask;
}

static Task EvdevModifierChordWithModifierDoesNotFire()
{
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (42, 1), (42, 0), (56, 0), (29, 0)));
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (29, 1), (56, 1), (42, 1), (29, 0), (56, 0), (42, 0)));
    // A key pressed before the chord is complete spoils it too: Shift (or Left, which
    // then only auto-repeats) first, then Ctrl+Alt, then T.
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (42, 1), (29, 1), (56, 1), (20, 1), (20, 0), (56, 0), (29, 0), (42, 0)));
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (42, 1), (29, 1), (56, 1), (56, 0), (29, 0), (42, 0)));
    Assert.Equal("", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (105, 1), (29, 1), (56, 1), (105, 2), (105, 2), (105, 0), (56, 0), (29, 0)));
    // ...and only that chord: once the key is up, a fresh Ctrl+Alt fires again.
    Assert.Equal("down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnCleanRelease,
        (42, 1), (29, 1), (56, 1), (42, 0), (56, 0), (29, 0),
        (29, 1), (56, 1), (56, 0), (29, 0)));

    // ChangeMode = Ctrl+Alt+Shift with Shift pressed first: Shift is relevant here, and only
    // change-mode, whose own key it is, fires.
    var toggle = EvdevShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))).Value!;
    var changeMode = EvdevShortcutMapper.Map(new NamedShortcut("change",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift))).Value!;
    var filter = new EvdevShortcutFilter();
    filter.ReplaceBindings([toggle, changeMode]);
    var names = new List<string>();
    foreach (var (code, value) in new (ushort, int)[] { (42, 1), (29, 1), (56, 1), (56, 0), (29, 0), (42, 0) })
        names.AddRange(filter.Process("keyboard", new EvdevEvent(EvdevEvent.KeyType, code, value)).Signals
            .Select(signal => signal.Shortcut.Name));
    Assert.Equal("change,change", string.Join(',', names));
    return Task.CompletedTask;
}

static Task EvdevModifierChordSpoiledAcrossDevices()
{
    var toggle = EvdevShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))).Value!;
    string Run(params (string Device, ushort Code, int Value)[] input)
    {
        var filter = new EvdevShortcutFilter();
        filter.ReplaceBindings([toggle]);
        var names = new List<string>();
        foreach (var (device, code, value) in input)
            names.AddRange(filter.Process(device, new EvdevEvent(EvdevEvent.KeyType, code, value)).Signals
                .Select(signal => (signal.Pressed ? "down:" : "up:") + signal.Shortcut.Name));
        return string.Join(',', names);
    }

    // Ctrl+Alt on keyboard A, Left on keyboard B while it is held.
    Assert.Equal("", Run(("a", 29, 1), ("a", 56, 1), ("b", 105, 1), ("a", 56, 0), ("a", 29, 0), ("b", 105, 0)));
    // Left held on keyboard B before the chord completes on keyboard A.
    Assert.Equal("", Run(("b", 105, 1), ("a", 29, 1), ("a", 56, 1), ("a", 56, 0), ("a", 29, 0), ("b", 105, 0)));
    // A clean chord on A still fires with a second keyboard idle.
    Assert.Equal("down:toggle,up:toggle", Run(("b", 105, 1), ("b", 105, 0), ("a", 29, 1), ("a", 56, 1), ("a", 56, 0), ("a", 29, 0)));
    return Task.CompletedTask;
}

static Task EvdevModifierChordDroppedOnRebind()
{
    var ctrlAlt = EvdevShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))).Value!;
    var ctrlShift = EvdevShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Shift))).Value!;
    string Run(EvdevBinding rebound)
    {
        var filter = new EvdevShortcutFilter();
        filter.ReplaceBindings([ctrlAlt]);
        var names = new List<string>();
        void Feed(ushort code, int value) => names.AddRange(filter.Process("keyboard",
            new EvdevEvent(EvdevEvent.KeyType, code, value)).Signals.Select(signal => (signal.Pressed ? "down:" : "up:") + signal.Shortcut.Name));
        Feed(29, 1);
        Feed(56, 1);
        filter.ReplaceBindings([rebound]);
        Feed(29, 0);
        Feed(56, 0);
        return string.Join(',', names);
    }

    // Rebound to Ctrl+Shift under the same name: the old Ctrl+Alt release fires nothing.
    Assert.Equal("", Run(ctrlShift));
    // Re-registered with the same keys: the held chord still fires on its release.
    Assert.Equal("down:toggle,up:toggle", Run(ctrlAlt));
    return Task.CompletedTask;
}

static Task EvdevPushToTalkChordFiresOnPress()
{
    // Push-to-talk holds, so its filter keeps the press, even when another key joins.
    Assert.Equal("down:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnPress, (29, 1), (56, 1)));
    Assert.Equal("down:toggle,up:toggle", RunEvdevToggle(X11ModifierOnlyTrigger.OnPress,
        (29, 1), (56, 1), (105, 1), (56, 0), (105, 0), (29, 0)));
    return Task.CompletedTask;
}

static async Task EvdevServiceModifierChordFiresOnRelease()
{
    // The interaction service defaults to release; Ctrl+Alt+Left then Ctrl+Alt fires once.
    var source = new FakeSource("keyboard", Frame(29, 1), Frame(56, 1), Frame(105, 1), Frame(105, 0),
        Frame(56, 0), Frame(56, 1), Frame(56, 0), Frame(29, 0));
    using var service = new LinuxGlobalShortcutService(new FakeSourceFactory(source), null);
    service.RegisterShortcuts([new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))]);
    var events = new List<string>();
    service.ShortcutPressed += (_, args) => events.Add($"down:{args.Name}");
    service.ShortcutReleased += (_, args) => events.Add($"up:{args.Name}");
    Assert.Success(service.Start());
    await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal("down:toggle,up:toggle", string.Join(',', events));
}

static Task EvdevDisposalBounded()
{
    var source = new UncooperativeSource();
    var service = new LinuxGlobalShortcutService(new FakeSourceFactory(source), null);
    Assert.Success(service.Start());
    var started = Stopwatch.StartNew();
    service.Dispose();
    Assert.True(started.Elapsed < TimeSpan.FromSeconds(2));
    source.Release();
    return Task.CompletedTask;
}

static Task ShortcutCapabilityProbe()
{
    var source = new ProbeSource();
    using var service = new LinuxGlobalShortcutService(new FakeSourceFactory(source), null);
    var capability = service.GetCapabilities();
    Assert.True(capability.Available);
    Assert.Equal("evdev", capability.Backend);
    Assert.True(source.Disposed);
    Assert.Equal(0, source.ReadCount);
    return Task.CompletedTask;
}

static async Task IsolatesSubscribers()
{
    var diagnostics = new FakeDiagnostics();
    var source = new FakeSource("keyboard", Frame(30, 1));
    using var service = new LinuxGlobalShortcutService(new FakeSourceFactory(source), diagnostics);
    service.RegisterShortcuts([new NamedShortcut("record", new GlobalShortcut(ShortcutModifiers.None, new ShortcutKeyCode("A")))]);
    var reached = false;
    service.ShortcutPressed += (_, _) => throw new InvalidOperationException("subscriber");
    service.ShortcutPressed += (_, _) => reached = true;
    Assert.Success(service.Start());
    await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.True(reached);
    Assert.Equal(1, diagnostics.SubscriberFailures);
}

static async Task X11ShortcutPrivacy()
{
    var connection = new FakeX11Connection(new X11HotkeyEvent(99, 0, true),
        new X11HotkeyEvent(38, 4, true), new X11HotkeyEvent(38, 4, false));
    using var service = new X11GlobalShortcutService(new FakeX11Factory(connection));
    var events = new List<string>();
    service.ShortcutPressed += (_, args) => events.Add("down:" + args.Name);
    service.ShortcutReleased += (_, args) => events.Add("up:" + args.Name);
    var result = service.RegisterShortcuts([new NamedShortcut("record", new(ShortcutModifiers.Control, new("A")))]);
    Assert.Success(result["record"]); Assert.Success(service.Start());
    await connection.Drained.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await Task.Delay(30);
    Assert.Equal("down:record,up:record", string.Join(',', events));
    Assert.Equal(4, connection.Grabs.Count);
}

static async Task X11ModifierShortcut()
{
    var connection = new FakeX11Connection(new X11HotkeyEvent(37, 0, true), new X11HotkeyEvent(37, 4, false));
    using var service = new X11GlobalShortcutService(new FakeX11Factory(connection), X11ModifierOnlyTrigger.OnPress);
    var events = 0;
    service.ShortcutPressed += (_, _) => events++;
    service.ShortcutReleased += (_, _) => events++;
    service.RegisterShortcuts([new NamedShortcut("ptt", new(ShortcutModifiers.Control))]);
    Assert.Success(service.Start());
    await connection.Drained.Task.WaitAsync(TimeSpan.FromSeconds(2)); await Task.Delay(30);
    Assert.Equal(2, events);
    Assert.Equal(8, connection.Grabs.Count);
    Assert.True(connection.Grabs.All(value => value.Modifiers is 0 or 2 or 16 or 18));
}

static async Task X11ModifierFirstRelease()
{
    var connection = new FakeX11Connection(new X11HotkeyEvent(65, 5, true),
        new X11HotkeyEvent(65, 0, false), new X11HotkeyEvent(65, 5, true));
    using var service = new X11GlobalShortcutService(new FakeX11Factory(connection));
    var events = new List<string>();
    service.ShortcutPressed += (_, args) => events.Add("down:" + args.Name);
    service.ShortcutReleased += (_, args) => events.Add("up:" + args.Name);
    service.RegisterShortcuts([new NamedShortcut("streaming",
        new(ShortcutModifiers.Control | ShortcutModifiers.Shift, new("Space")))]);
    Assert.Success(service.Start());
    await connection.Drained.Task.WaitAsync(TimeSpan.FromSeconds(2)); await Task.Delay(30);
    Assert.Equal("down:streaming,up:streaming,down:streaming", string.Join(',', events));
}

static Task X11MultiModifierShortcut()
{
    var mapped = X11ShortcutMapper.Map(new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt)));
    Assert.True(mapped.IsSuccess);
    Assert.Equal(4, mapped.Value!.Triggers.Count);
    Assert.True(mapped.Value.Triggers.Count(trigger => trigger.Modifiers == 4) == 2);
    Assert.True(mapped.Value.Triggers.Count(trigger => trigger.Modifiers == 8) == 2);
    return Task.CompletedTask;
}

// Issue #1511. Keycodes in FakeX11Connection: Ctrl_L 37, Alt_L 64, Shift_L 50,
// Left 113 (unregistered, so it only arrives while the chord's grab is active).
// X state bits: Shift 1, Control 4, Alt 8.
static async Task<string> RunX11Toggle(X11ModifierOnlyTrigger trigger, params X11HotkeyEvent[] input)
{
    var connection = new FakeX11Connection(input);
    using var service = new X11GlobalShortcutService(new FakeX11Factory(connection), trigger);
    var events = new List<string>();
    service.ShortcutPressed += (_, args) => events.Add("down:" + args.Name);
    service.ShortcutReleased += (_, args) => events.Add("up:" + args.Name);
    var registered = service.RegisterShortcuts([new NamedShortcut("toggle",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))]);
    Assert.Success(registered["toggle"]);
    Assert.Success(service.Start());
    await connection.Drained.Task.WaitAsync(TimeSpan.FromSeconds(2)); await Task.Delay(30);
    return string.Join(',', events);
}

static async Task X11ModifierChordAloneFiresOnRelease()
{
    // Ctrl down, Alt down (arms: the grab on Alt with Control held), then nothing fires
    // until a chord key comes up. Alt released first, then Ctrl first.
    Assert.Equal("down:toggle,up:toggle", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(64, 12, false), new X11HotkeyEvent(37, 4, false)));
    Assert.Equal("down:toggle,up:toggle", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(37, 12, false), new X11HotkeyEvent(64, 8, false)));
    // Alt down first, then Ctrl arms through the grab on Ctrl with Alt held. Twice: it re-arms.
    Assert.Equal("down:toggle,up:toggle,down:toggle,up:toggle", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(37, 8, true), new X11HotkeyEvent(37, 12, false),
        new X11HotkeyEvent(37, 8, true), new X11HotkeyEvent(64, 12, false)));
    // A held Alt that auto-repeats (its own bit now set) is not another key joining the chord.
    Assert.Equal("down:toggle,up:toggle", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(64, 12, true), new X11HotkeyEvent(64, 12, true),
        new X11HotkeyEvent(64, 12, false), new X11HotkeyEvent(37, 4, false)));
}

static async Task X11ModifierChordWithKeyDoesNotFire()
{
    // Ctrl+Alt+Left, Left released first.
    Assert.Equal("", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(113, 12, true),
        new X11HotkeyEvent(113, 12, false), new X11HotkeyEvent(64, 12, false), new X11HotkeyEvent(37, 4, false)));
    // Ctrl+Alt+Left, a modifier released before Left.
    Assert.Equal("", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(113, 12, true),
        new X11HotkeyEvent(64, 12, false), new X11HotkeyEvent(113, 4, false), new X11HotkeyEvent(37, 4, false)));
    Assert.Equal("", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(113, 12, true),
        new X11HotkeyEvent(37, 12, false), new X11HotkeyEvent(64, 8, false)));
    // A spoiled chord does not leak into the next one: Ctrl+Alt+Left, then Ctrl+Alt alone.
    Assert.Equal("down:toggle,up:toggle", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(113, 12, true),
        new X11HotkeyEvent(113, 12, false), new X11HotkeyEvent(64, 12, false),
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(64, 12, false)));
}

static async Task X11ModifierChordWithModifierDoesNotFire()
{
    Assert.Equal("", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(50, 12, true),
        new X11HotkeyEvent(50, 13, false), new X11HotkeyEvent(64, 12, false), new X11HotkeyEvent(37, 4, false)));
    Assert.Equal("", await RunX11Toggle(X11ModifierOnlyTrigger.OnCleanRelease,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(50, 12, true),
        new X11HotkeyEvent(37, 13, false), new X11HotkeyEvent(64, 9, false), new X11HotkeyEvent(50, 1, false)));
}

static async Task X11PushToTalkChordFiresOnPress()
{
    // Push-to-talk holds, so its service keeps the press, even when another key joins.
    Assert.Equal("down:toggle,up:toggle", await RunX11Toggle(X11ModifierOnlyTrigger.OnPress,
        new X11HotkeyEvent(64, 4, true), new X11HotkeyEvent(113, 12, true), new X11HotkeyEvent(64, 12, false)));
}

static Task XorgSelectsXGrabKey()
{
    var x11 = new FakeGlobalShortcutService();
    var source = new FakeSourceFactory();
    using var service = new LinuxGlobalShortcutService(source, null, x11);
    service.RegisterShortcuts([new NamedShortcut("record", new(ShortcutModifiers.None, new("A")))]);
    Assert.Success(service.Start());
    Assert.Equal(1, x11.StartCalls);
    Assert.Equal(0, source.OpenCalls);
    return Task.CompletedTask;
}

static Task StatusNotifierProtocol()
{
    Assert.Equal(StatusNotifierMessage.Available, LinuxStatusNotifierItemService.ParseMessage("CAPABILITY|available"));
    Assert.Equal(StatusNotifierMessage.Unsupported, LinuxStatusNotifierItemService.ParseMessage("CAPABILITY|unsupported"));
    Assert.Equal(StatusNotifierMessage.Show, LinuxStatusNotifierItemService.ParseMessage("ACTION|show"));
    Assert.Equal(StatusNotifierMessage.Hide, LinuxStatusNotifierItemService.ParseMessage("ACTION|hide"));
    Assert.Equal(StatusNotifierMessage.Quit, LinuxStatusNotifierItemService.ParseMessage("ACTION|quit"));
    Assert.Equal(StatusNotifierMessage.Unknown, LinuxStatusNotifierItemService.ParseMessage("ACTION|keystroke:secret"));
    return Task.CompletedTask;
}

static Task StatusNotifierAllowlist()
{
    var cases = new Dictionary<string, StatusNotifierMessage>(StringComparer.Ordinal)
    {
        ["record-start"] = StatusNotifierMessage.StartRecording,
        ["record-stop"] = StatusNotifierMessage.StopRecording,
        ["modes"] = StatusNotifierMessage.OpenModes,
        ["history"] = StatusNotifierMessage.OpenHistory,
        ["settings"] = StatusNotifierMessage.OpenSettings,
        ["help"] = StatusNotifierMessage.OpenHelp,
        ["support"] = StatusNotifierMessage.OpenSupport,
        ["feedback"] = StatusNotifierMessage.SendFeedback,
        ["show"] = StatusNotifierMessage.Show,
        ["hide"] = StatusNotifierMessage.Hide,
        ["quit"] = StatusNotifierMessage.Quit,
    };
    foreach (var item in cases)
        Assert.Equal(item.Value, LinuxStatusNotifierItemService.ParseMessage("ACTION|" + item.Key));
    // The three list clicks are the only parametric tokens: ACTION|<list>-select|<generation>|<index>.
    Assert.Equal(Enum.GetValues<StatusNotifierAction>().Length - 3, cases.Count);
    Assert.Equal(StatusNotifierMessage.TranscribeFile, LinuxStatusNotifierItemService.ParseMessage("ACTION|file-mode-select|3|12"));
    Assert.Equal(StatusNotifierMessage.SelectMicrophone, LinuxStatusNotifierItemService.ParseMessage("ACTION|microphone-select|0|0"));
    Assert.Equal(StatusNotifierMessage.SelectMicrophone, LinuxStatusNotifierItemService.ParseMessage("ACTION|microphone-select|2147483647|99"));
    Assert.Equal(StatusNotifierMessage.SelectMode, LinuxStatusNotifierItemService.ParseMessage("ACTION|mode-select|0|0"));
    Assert.Equal(StatusNotifierMessage.SelectMode, LinuxStatusNotifierItemService.ParseMessage("ACTION|mode-select|2147483647|99"));
    return Task.CompletedTask;
}

static Task StatusNotifierRejectsPayloads()
{
    string?[] rejected =
    [
        null, "", " ", "ACTION|", "action|show", "ACTION|SHOW", "ACTION|show ", " ACTION|show",
        "ACTION|show|extra", "ACTION|microphone-default", "ACTION|microphone-previous", "ACTION|microphone-next",
        "ACTION|microphone-select", "ACTION|microphone-select|1", "ACTION|microphone-select|1|100", "ACTION|microphone-select|01|1",
        "ACTION|microphone-select|1|-1", "ACTION|microphone-select|1|USB Mic", "ACTION|microphone-select|1|1|0", "ACTION|history/path", "ACTION|settings?key=value",
        "ACTION|record-start\0", "ACTION|quit\t", "ACTION|help\r", "ACTION|support\n",
        "ACTION|transcript", "ACTION|credential", "ACTION|keystroke:secret", "EVENT|show",
        "ACTION|transcribe-file", "ACTION|file-mode-select|1", "ACTION|file-mode-select|1|a.wav", "ACTION|file-microphone-select|1|1",
        "ACTION|mode-cycle", "ACTION|mode-select", "ACTION|mode-select|", "ACTION|mode-select|1",
        "ACTION|mode-select|1|", "ACTION|mode-select|01|1", "ACTION|mode-select|1|01", "ACTION|mode-select|1|100",
        "ACTION|mode-select|1|-1", "ACTION|mode-select|-1|1", "ACTION|mode-select|+1|1", "ACTION|mode-select|1|1|0",
        "ACTION|mode-select|1|1 ", "ACTION|mode-select|1 |1", "ACTION|mode-select|Work|1", "ACTION|mode-select|1|Work",
        "ACTION|mode-select|12345678901|1", "ACTION|mode-select|1|1\n", "ACTION|MODE-SELECT|1|1",
        "ACTION|mode-select|\u0661|1", "ACTION|mode-select|1|\uFF11", "ACTION|mode-select|6f1c1f0e-2a8f-4d0b-9a65-3b0f2a1c7d11",
        new string('A', LinuxStatusNotifierItemService.MaximumProtocolLineLength + 1)
    ];
    foreach (var value in rejected)
        Assert.Equal(StatusNotifierMessage.Unknown, LinuxStatusNotifierItemService.ParseMessage(value));

    Assert.Equal(StatusNotifierMessage.Unsupported, LinuxStatusNotifierItemService.ParseMessage("CAPABILITY|future"));
    return Task.CompletedTask;
}

static async Task StatusNotifierBoundedReader()
{
    var exact = new string('a', LinuxStatusNotifierItemService.MaximumProtocolLineLength);
    using var reader = new StringReader(exact + "\n" + new string('b', 4096) + "\nACTION|show\n");
    Assert.Equal(exact, await LinuxStatusNotifierItemService.ReadBoundedLineAsync(reader));
    Assert.Equal(string.Empty, await LinuxStatusNotifierItemService.ReadBoundedLineAsync(reader));
    Assert.Equal("ACTION|show", await LinuxStatusNotifierItemService.ReadBoundedLineAsync(reader));
    Assert.Equal<string?>(null, await LinuxStatusNotifierItemService.ReadBoundedLineAsync(reader));
}

static Task StatusNotifierDispatch()
{
    using var service = new LinuxStatusNotifierItemService(null, null);
    var actions = new List<StatusNotifierAction>();
    service.ActionRequested += (_, _) => throw new InvalidOperationException("subscriber");
    service.ActionRequested += (_, args) => actions.Add(args.Action);
    foreach (var message in Enum.GetValues<StatusNotifierMessage>()) service.Dispatch(message);
    // A list click never dispatches without a row resolved from the published snapshot,
    // and no other action ever carries one.
    var expected = Enum.GetValues<StatusNotifierAction>()
        .Where(action => action is not (StatusNotifierAction.SelectMode or StatusNotifierAction.SelectMicrophone
            or StatusNotifierAction.TranscribeFile)).ToArray();
    Assert.Equal(string.Join(',', expected), string.Join(',', actions));
    var id = Guid.NewGuid();
    service.Dispatch(StatusNotifierMessage.Show, id);
    Assert.Equal(expected.Length, actions.Count);
    Guid? received = null;
    service.ActionRequested += (_, args) => received = args.ModeId;
    service.Dispatch(StatusNotifierMessage.SelectMode, id);
    Assert.Equal(StatusNotifierAction.SelectMode, actions[^1]);
    Assert.Equal<Guid?>(id, received);
    received = null;
    service.Dispatch(StatusNotifierMessage.TranscribeFile, id);
    Assert.Equal(StatusNotifierAction.TranscribeFile, actions[^1]);
    Assert.Equal<Guid?>(id, received);
    var row = new TrayMicrophoneRow(TrayMicrophoneRowKind.Device, "id", "name", "name");
    TrayMicrophoneRow? microphone = null;
    service.ActionRequested += (_, args) => microphone = args.Microphone;
    var before = actions.Count;
    service.Dispatch(StatusNotifierMessage.Show, microphone: row);
    service.Dispatch(StatusNotifierMessage.SelectMicrophone, id);
    Assert.Equal(before, actions.Count);
    service.Dispatch(StatusNotifierMessage.SelectMicrophone, microphone: row);
    Assert.Equal(StatusNotifierAction.SelectMicrophone, actions[^1]);
    Assert.Equal<TrayMicrophoneRow?>(row, microphone);
    return Task.CompletedTask;
}

static Task StatusNotifierLegacyEvents()
{
    using var service = new LinuxStatusNotifierItemService(null, null);
    var show = 0; var hide = 0; var quit = 0; var typed = 0;
    service.ShowRequested += (_, _) => show++;
    service.HideRequested += (_, _) => hide++;
    service.QuitRequested += (_, _) => quit++;
    service.ActionRequested += (_, _) => typed++;
    service.Dispatch(StatusNotifierMessage.Show);
    service.Dispatch(StatusNotifierMessage.Hide);
    service.Dispatch(StatusNotifierMessage.Quit);
    service.Dispatch(StatusNotifierMessage.Unknown);
    Assert.Equal(1, show); Assert.Equal(1, hide); Assert.Equal(1, quit); Assert.Equal(3, typed);
    return Task.CompletedTask;
}

static Task StatusNotifierHelperManifest()
{
    var sourcePath = Path.Combine(AppContext.BaseDirectory, "DesktopCompanions", "status-notifier.py");
    var source = File.ReadAllText(sourcePath);
    string[] actions =
    [
        "record-start", "record-stop", "modes", "history", "settings", "help", "support", "feedback", "show", "hide", "quit"
    ];
    foreach (var action in actions) Assert.True(source.Contains("\"" + action + "\"", StringComparison.Ordinal));
    // The cycle item is gone: the Select Mode submenu replaces it, as on Windows and macOS.
    Assert.True(!source.Contains("\"mode-cycle\"", StringComparison.Ordinal));
    // So is stepping through microphones: the Microphone submenu lists them, as on macOS.
    foreach (var gone in new[] { "microphone-default", "microphone-previous", "microphone-next", "linux.tray.microphone" })
        Assert.True(!source.Contains(gone, StringComparison.Ordinal), gone + " is still in the helper");
    Assert.True(source.Contains("\"microphone-select|%d|%d\" % (self.generation, index)", StringComparison.Ordinal));
    // The only parametric output is two integers formatted by the helper itself.
    Assert.True(source.Contains("\"mode-select|%d|%d\" % (self.generation, index)", StringComparison.Ordinal));
    Assert.True(source.Contains("if action in ACTIONS.values()", StringComparison.Ordinal));
    Assert.True(!source.Contains("_data)", StringComparison.Ordinal));
    Assert.True(!source.Contains("print(_data", StringComparison.Ordinal));
    Assert.True(!source.Contains("device_name", StringComparison.OrdinalIgnoreCase));
    return Task.CompletedTask;
}

static async Task StatusNotifierDisconnect()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var script = Path.Combine(directory, "helper.sh");
        File.WriteAllText(script, "printf 'CAPABILITY|available\\nACTION|history\\n'\n");
        var prior = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "test:tray");
        try
        {
            using var service = new LinuxStatusNotifierItemService("/bin/sh", script);
            var action = new TaskCompletionSource<StatusNotifierAction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var unavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.ActionRequested += (_, args) => action.TrySetResult(args.Action);
            service.Unavailable += (_, _) => unavailable.TrySetResult();
            Assert.Success(await service.StartAsync());
            Assert.Equal(StatusNotifierAction.OpenHistory, await action.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            await unavailable.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", prior); }
    });
}

static async Task StatusNotifierStartupCancellation()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var script = Path.Combine(directory, "helper.sh");
        File.WriteAllText(script, "sleep 30\n");
        var prior = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "test:tray");
        try
        {
            using var service = new LinuxStatusNotifierItemService("/bin/sh", script);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var started = Stopwatch.StartNew();
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.StartAsync(cancellation.Token));
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(3));
        }
        finally { Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", prior); }
    });
}

// Runs the real helper against Assets/fake-status-notifier-watcher.py on a private
// dbus-daemon. The watcher checks the group methods libdbusmenu-glib relies on
// (#1265) and prints WATCHER|ok; EventGroup on item 5 must reach us as OpenHistory.
static async Task StatusNotifierHelperServesDbusmenu()
{
    var python = CommandClipboardBackend.FindExecutable("python3");
    var daemon = CommandClipboardBackend.FindExecutable("dbus-daemon");
    var helper = Path.Combine(AppContext.BaseDirectory, "DesktopCompanions", "status-notifier.py");
    var watcherScript = Path.Combine(AppContext.BaseDirectory, "Assets", "fake-status-notifier-watcher.py");
    Assert.True(File.Exists(helper) && File.Exists(watcherScript));
    if (python is null || daemon is null || !await PythonHasGiAsync(python))
    {
        Console.WriteLine("SKIP StatusNotifierItem helper serves dbusmenu: needs python3-gi and dbus-daemon");
        return;
    }
    using var bus = Process.Start(new ProcessStartInfo(daemon, "--session --nofork --print-address")
    { UseShellExecute = false, RedirectStandardOutput = true })
        ?? throw new InvalidOperationException("dbus-daemon failed to start");
    var priorAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
    var priorLocale = Environment.GetEnvironmentVariable("LC_ALL");
    Process? watcher = null;
    try
    {
        var address = (await bus.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))?.Trim();
        Assert.True(!string.IsNullOrEmpty(address));
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", address);
        Environment.SetEnvironmentVariable("LC_ALL", "C");
        watcher = Process.Start(new ProcessStartInfo(python, watcherScript)
        { UseShellExecute = false, RedirectStandardOutput = true })
            ?? throw new InvalidOperationException("fake watcher failed to start");
        Assert.Equal("WATCHER|ready", await watcher.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        using var service = new LinuxStatusNotifierItemService(python, helper);
        var actions = new System.Collections.Concurrent.ConcurrentQueue<StatusNotifierAction>();
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ActionRequested += (_, args) =>
        {
            actions.Enqueue(args.Action);
            if (args.Action == StatusNotifierAction.OpenHistory) history.TrySetResult();
        };
        Assert.Success(await service.StartAsync());
        Assert.Equal("WATCHER|ok", await watcher.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        await history.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            "Show,Hide,StartRecording,StopRecording,OpenHistory",
            string.Join(",", actions));
    }
    finally
    {
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", priorAddress);
        Environment.SetEnvironmentVariable("LC_ALL", priorLocale);
        foreach (var process in new[] { watcher, bus })
            if (process is { HasExited: false })
                try { process.Kill(entireProcessTree: true); process.WaitForExit(2000); } catch { }
        watcher?.Dispose();
    }
}

static async Task<bool> PythonHasGiAsync(string python)
{
    using var probe = Process.Start(new ProcessStartInfo(python, "-c \"import gi; gi.require_version('Gio', '2.0'); from gi.repository import Gio\"")
    { UseShellExecute = false, RedirectStandardError = true });
    if (probe is null) return false;
    await probe.WaitForExitAsync();
    return probe.ExitCode == 0;
}

static Task TrayModeMenuCapsRows()
{
    var empty = TrayModeMenu.Create([], null, enabled: true);
    Assert.Equal(0, empty.Rows.Count); Assert.Equal(-1, empty.ActiveIndex); Assert.True(!empty.HasMore);

    var ids = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToArray();
    var entries = ids.Select((id, index) => new TrayModeEntry(id, "Mode " + index)).ToArray();
    var first = TrayModeMenu.Create(entries, ids[3], enabled: true);
    Assert.Equal(TrayModeMenu.MaximumRows, first.Rows.Count);
    Assert.Equal(3, first.ActiveIndex);
    Assert.True(first.HasMore && first.Enabled);
    Assert.Equal("Mode 0", first.Rows[0].Label);

    // Windows TrayModeMenuModes (#1870): the active mode past the cap is one extra row.
    var past = TrayModeMenu.Create(entries, ids[57], enabled: false);
    Assert.Equal(TrayModeMenu.MaximumRows + 1, past.Rows.Count);
    Assert.Equal(TrayModeMenu.MaximumRows, past.ActiveIndex);
    Assert.Equal(ids[57], past.Rows[^1].Id);
    Assert.Equal(ids[49], past.Rows[49].Id);
    Assert.True(!past.Enabled);

    var unknown = TrayModeMenu.Create(entries.Take(3), Guid.NewGuid(), enabled: true);
    Assert.Equal(3, unknown.Rows.Count); Assert.Equal(-1, unknown.ActiveIndex); Assert.True(!unknown.HasMore);
    var exactlyCap = TrayModeMenu.Create(entries.Take(TrayModeMenu.MaximumRows), null, enabled: true);
    Assert.True(!exactlyCap.HasMore);
    return Task.CompletedTask;
}

static Task TrayModeLabelsAreBounded()
{
    Assert.Equal("", TrayModeMenu.BoundLabel(null));
    Assert.Equal("", TrayModeMenu.BoundLabel(" \t\r\n "));
    Assert.Equal("Work", TrayModeMenu.BoundLabel("Work"));
    Assert.Equal("a b c", TrayModeMenu.BoundLabel("  a\r\n\tb\u2028\u2029c  "));
    Assert.Equal("evil red", TrayModeMenu.BoundLabel("\u202Eevil\u0007 \u001b[31m".Replace("[31m", "red")));
    Assert.Equal("A|B\"}{", TrayModeMenu.BoundLabel("A|B\"}\n{").Replace(" ", ""));
    Assert.Equal("\u0645\u200C\u0645 \U0001F468\u200D\U0001F469", TrayModeMenu.BoundLabel("\u0645\u200C\u0645 \U0001F468\u200D\U0001F469"));
    Assert.Equal("x", TrayModeMenu.BoundLabel("\uD800x\uDC00"));
    // A name of joiners, variation selectors and fillers alone draws nothing: it is blank,
    // so the helper shows "Unnamed" rather than an empty row.
    Assert.Equal("", TrayModeMenu.BoundLabel("\u200D\u200C"));
    Assert.Equal("", TrayModeMenu.BoundLabel("\u200D \uFE0F\u3164\u034F\u202E"));
    Assert.Equal("a\u200D", TrayModeMenu.BoundLabel("a\u200D"));
    // Supplementary invisibles are surrogate pairs: judged by code point, still blank.
    Assert.Equal("", TrayModeMenu.BoundLabel("\U000E0100\U000E01EF"));
    Assert.Equal("", TrayModeMenu.BoundLabel("\U000E0001\U000E0067\U000E007F"));
    Assert.Equal("a\U000E0100", TrayModeMenu.BoundLabel("a\U000E0100"));
    var longName = TrayModeMenu.BoundLabel(new string('x', 500));
    Assert.Equal(new string('x', TrayModeMenu.MaximumLabelLength) + TrayModeMenu.Ellipsis, longName);
    // A surrogate pair that does not fit whole is dropped, never split.
    var emoji = TrayModeMenu.BoundLabel(new string('x', TrayModeMenu.MaximumLabelLength - 1) + "\U0001F600tail");
    Assert.Equal(new string('x', TrayModeMenu.MaximumLabelLength - 1) + TrayModeMenu.Ellipsis, emoji);
    foreach (var label in new[] { longName, emoji, TrayModeMenu.BoundLabel("a\nb") })
        Assert.True(!label.Any(char.IsControl));
    return Task.CompletedTask;
}

static Task TrayModeSnapshotIsOneAsciiLine()
{
    var hostile = "Evil\nACTION|quit\r\n{\"v\":1,\"generation\":9}\u0000\u2028\u202E\u00E9\U0001F600";
    var menu = TrayModeMenu.Create([new TrayModeEntry(Guid.NewGuid(), hostile), new TrayModeEntry(Guid.NewGuid(), "")],
        null, enabled: true);
    var line = LinuxStatusNotifierItemService.SerializeModeMenu(menu, 42);
    Assert.True(line.All(character => character is >= ' ' and <= '~'), "the stdin line is not printable ASCII");
    using var document = System.Text.Json.JsonDocument.Parse(line);
    var root = document.RootElement;
    Assert.Equal(1, root.GetProperty("v").GetInt32());
    Assert.Equal(42, root.GetProperty("generation").GetInt32());
    Assert.Equal(-1, root.GetProperty("active").GetInt32());
    Assert.True(root.GetProperty("enabled").GetBoolean() && !root.GetProperty("more").GetBoolean());
    var modes = root.GetProperty("modes").EnumerateArray().Select(item => item.GetString()).ToArray();
    Assert.Equal(2, modes.Length);
    Assert.Equal(TrayModeMenu.BoundLabel(hostile), modes[0]);
    Assert.Equal("", modes[1]);
    // No mode id ever leaves the process.
    Assert.True(!line.Contains(menu.Rows[0].Id.ToString("D"), StringComparison.OrdinalIgnoreCase));
    return Task.CompletedTask;
}

static Task TrayModeClicksResolveAgainstSnapshot()
{
    using var service = new LinuxStatusNotifierItemService(null, null);
    Assert.True(!service.TryResolveModeSelection("ACTION|mode-select|0|0", out _), "resolved with nothing published");
    var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    service.PublishModeMenu(TrayModeMenu.Create(ids.Select(id => new TrayModeEntry(id, "m")), ids[0], enabled: true));
    var generation = service.ModeGeneration;
    Assert.Equal(1, generation);
    Assert.True(service.TryResolveModeSelection($"ACTION|mode-select|{generation}|2", out var resolved));
    Assert.Equal(ids[2], resolved);
    Assert.True(!service.TryResolveModeSelection($"ACTION|mode-select|{generation}|3", out _), "index past the list");
    Assert.True(!service.TryResolveModeSelection($"ACTION|mode-select|{generation + 1}|0", out _), "future generation");
    Assert.True(!service.TryResolveModeSelection($"ACTION|mode-select|0{generation}|0", out _), "non-canonical generation");
    Assert.True(!service.TryResolveModeSelection(null, out _));
    Assert.True(!service.TryResolveModeSelection("ACTION|mode-select|99999999999|0", out _), "generation overflow");

    // A click the helper rendered before the newest publish is stale, even at a valid index.
    var replacement = new[] { Guid.NewGuid() };
    service.PublishModeMenu(TrayModeMenu.Create(replacement.Select(id => new TrayModeEntry(id, "n")), null, enabled: true));
    Assert.True(!service.TryResolveModeSelection($"ACTION|mode-select|{generation}|0", out _), "stale generation resolved");
    Assert.True(service.TryResolveModeSelection($"ACTION|mode-select|{service.ModeGeneration}|0", out resolved));
    Assert.Equal(replacement[0], resolved);

    // Onboarding disables the rows; a click that slips through still resolves to nothing.
    service.PublishModeMenu(TrayModeMenu.Create(replacement.Select(id => new TrayModeEntry(id, "n")), null, enabled: false));
    Assert.True(!service.TryResolveModeSelection($"ACTION|mode-select|{service.ModeGeneration}|0", out _), "disabled menu resolved");

    // A republish with nothing changed (a reload, an unrelated property) keeps the generation,
    // so a click on the menu the user has open still resolves.
    service.PublishModeMenu(TrayModeMenu.Create(replacement.Select(id => new TrayModeEntry(id, "n")), null, enabled: true));
    var steady = service.ModeGeneration;
    service.PublishModeMenu(TrayModeMenu.Create(replacement.Select(id => new TrayModeEntry(id, "n")), null, enabled: true));
    Assert.Equal(steady, service.ModeGeneration);
    Assert.True(service.TryResolveModeSelection($"ACTION|mode-select|{steady}|0", out resolved));
    Assert.Equal(replacement[0], resolved);
    // A rename, a moved check or a different id behind the same label is a change.
    service.PublishModeMenu(TrayModeMenu.Create(replacement.Select(id => new TrayModeEntry(id, "renamed")), null, enabled: true));
    Assert.Equal(steady + 1, service.ModeGeneration);
    service.PublishModeMenu(TrayModeMenu.Create(replacement.Select(id => new TrayModeEntry(id, "renamed")), replacement[0], enabled: true));
    Assert.Equal(steady + 2, service.ModeGeneration);
    service.PublishModeMenu(TrayModeMenu.Create([new TrayModeEntry(Guid.NewGuid(), "renamed")], null, enabled: true));
    Assert.Equal(steady + 3, service.ModeGeneration);
    return Task.CompletedTask;
}

static (string[] Labels, int[] States, int[] Ids, bool[] Enabled) ModeRows(System.Text.Json.JsonElement layout)
{
    var rows = layout.GetProperty("rows").EnumerateArray().ToArray();
    return (
        rows.Select(row => row.TryGetProperty("label", out var text) ? text.GetString()!
            : row.GetProperty("type").GetString() == "separator" ? "---" : throw new InvalidOperationException("unlabelled row")).ToArray(),
        rows.Select(row => row.TryGetProperty("toggle-state", out var state) ? state.GetInt32() : -1).ToArray(),
        rows.Select(row => row.GetProperty("id").GetInt32()).ToArray(),
        rows.Select(row => !row.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean()).ToArray());
}

// Drives the REAL helper as the app does (one SerializeModeMenu line per snapshot on its
// stdin) against a probe standing in for the desktop host on a private dbus-daemon, and
// reads the helper's raw stdout, so the exact tokens a click produces are asserted.
static async Task StatusNotifierHelperServesSelectMode()
{
    await using var probe = await ModeProbe.StartAsync();
    if (probe is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem helper serves Select Mode: needs python3-gi and dbus-daemon");
        return;
    }
    using var helper = Process.Start(new ProcessStartInfo(ModeProbe.Python, ModeProbe.Helper)
    { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })
        ?? throw new InvalidOperationException("helper failed to start");
    try
    {
        async Task<string?> HelperLine() => await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        async Task Send(string line) { await helper.StandardInput.WriteAsync(line + "\n"); await helper.StandardInput.FlushAsync(); }
        Assert.Equal("CAPABILITY|available", await HelperLine());
        Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());

        // Nothing sent yet: the old behaviour, a disabled "no modes" row under Select Mode.
        var initial = await probe.SendAsync("layout");
        Assert.Equal(1, initial.GetProperty("revision").GetInt32());
        Assert.Equal("Select Mode", initial.GetProperty("menu").GetProperty("label").GetString());
        Assert.Equal("submenu", initial.GetProperty("menu").GetProperty("children-display").GetString());
        Assert.True(!initial.GetProperty("top").EnumerateArray().Any(id => id.GetInt32() == 13), "Switch mode is still listed");
        var none = ModeRows(initial);
        Assert.Equal("No modes available", string.Join("|", none.Labels));
        Assert.Equal(16, none.Ids.Single()); Assert.True(!none.Enabled.Single()); Assert.Equal(-1, none.States.Single());

        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        TrayModeMenu Menu(int active) => TrayModeMenu.Create(
            ids.Select((id, index) => new TrayModeEntry(id, new[] { "Dictation", "Email", "my_notes" }[index])), ids[active], true);
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(Menu(1), 7));
        var first = await probe.SendAsync("wait 1");
        var rows = ModeRows(first);
        Assert.Equal("Dictation|Email|my__notes", string.Join("|", rows.Labels));
        Assert.Equal("0,1,0", string.Join(",", rows.States));
        Assert.True(first.GetProperty("rows").EnumerateArray().All(row => row.GetProperty("toggle-type").GetString() == "radio"));
        Assert.True(rows.Enabled.All(value => value));
        Assert.Equal(2, first.GetProperty("revision").GetInt32());

        // The app changes the active mode: the check moves and LayoutUpdated fires.
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(Menu(2), 8));
        var moved = await probe.SendAsync("wait 2");
        Assert.Equal("0,0,1", string.Join(",", ModeRows(moved).States));
        Assert.Equal(3, moved.GetProperty("revision").GetInt32());
        Assert.True(moved.GetProperty("signals").EnumerateArray().Any(signal => signal[0].GetInt32() == 3));
        // Every LayoutUpdated names a submenu that lists the modes: Select Mode or Transcribe File.
        Assert.True(moved.GetProperty("signals").EnumerateArray().All(signal => signal[1].GetInt32() is 12 or 14),
            "LayoutUpdated named a menu that does not list the modes");
        var current = ModeRows(moved).Ids;
        var subtree = await probe.SendAsync("layout-of 12");
        Assert.Equal(string.Join(",", current), string.Join(",", subtree.GetProperty("children").EnumerateArray().Select(id => id.GetInt32())));

        // A click carries only the generation and the index; the D-Bus event payload is ignored.
        await probe.SendAsync($"click {current[0]}");
        Assert.Equal("ACTION|mode-select|8|0", await HelperLine());
        // A click against the previous layout's ids matches nothing; the History sentinel
        // proves no line was written in between.
        await probe.SendAsync($"click {rows.Ids[1]}");
        await probe.SendAsync("click 5");
        Assert.Equal("ACTION|history", await HelperLine());

        // Hostile names: newline + token, control/escape characters, framing characters,
        // a bidi override, 500 characters, blank. Each stays one row with one bounded label.
        string[] hostile =
        [
            "Evil\nACTION|quit", "\u0007\u001b[31mred\r\n{\"v\":1,\"generation\":99,\"active\":0,\"enabled\":true,\"more\":false,\"modes\":[\"x\"]}",
            "A|B\"}\n{\"", "\u202Eevil", new string('x', 500), "", "tab\tname\u2028end", "\u200D\u200C\uFE0F",
            "\U000E0100\U000E01EF", "\U000E0001\U000E0067\U000E007F"
        ];
        var hostileIds = hostile.Select(_ => Guid.NewGuid()).ToArray();
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(
            TrayModeMenu.Create(hostile.Select((name, index) => new TrayModeEntry(hostileIds[index], name)), hostileIds[4], true), 9));
        var attacked = await probe.SendAsync("wait 3");
        var hostileRows = ModeRows(attacked);
        Assert.Equal(hostile.Length, hostileRows.Labels.Length);
        Assert.Equal(4, Array.IndexOf(hostileRows.States, 1));
        Assert.Equal(1, hostileRows.States.Count(state => state == 1));
        foreach (var label in hostileRows.Labels)
        {
            Assert.True(!label.Any(char.IsControl), "a control character reached a label");
            Assert.True(!label.Contains('\u2028') && !label.Contains('\u202E'), "a separator or bidi override reached a label");
            Assert.True(label.Length <= TrayModeMenu.MaximumLabelLength + 1, "a label is unbounded");
        }
        Assert.Equal("Evil ACTION|quit", hostileRows.Labels[0]);
        Assert.Equal(new string('x', 60) + "\u2026", hostileRows.Labels[4]);
        Assert.Equal("Unnamed", hostileRows.Labels[5]);
        Assert.Equal("tab name end", hostileRows.Labels[6]);
        Assert.Equal("Unnamed", hostileRows.Labels[7]);
        Assert.Equal("Unnamed", hostileRows.Labels[8]); // supplementary variation selectors
        Assert.Equal("Unnamed", hostileRows.Labels[9]); // tag characters
        Assert.Equal(4, attacked.GetProperty("revision").GetInt32());
        for (var index = 0; index < hostileRows.Ids.Length; index++)
        {
            await probe.SendAsync($"click {hostileRows.Ids[index]}");
            Assert.Equal($"ACTION|mode-select|9|{index}", await HelperLine());
        }
        await probe.SendAsync("click 5");
        Assert.Equal("ACTION|history", await HelperLine());

        // Malformed input from the pipe changes nothing: not JSON, wrong types, an index past
        // the list, too many modes, and a line over the 64 KiB frame (discarded whole, so its
        // tail cannot parse as a message of its own).
        await Send("not json");
        await Send("{\"v\":1,\"generation\":true,\"active\":0,\"enabled\":true,\"more\":false,\"modes\":[\"a\"]}");
        await Send("{\"v\":1,\"generation\":10,\"active\":1,\"enabled\":true,\"more\":false,\"modes\":[\"a\"]}");
        await Send("{\"v\":1,\"generation\":10,\"active\":0,\"enabled\":1,\"more\":false,\"modes\":[\"a\"]}");
        await Send("{\"v\":2,\"generation\":10,\"active\":0,\"enabled\":true,\"more\":false,\"modes\":[\"a\"]}");
        await Send("{\"v\":1,\"generation\":10,\"active\":0,\"enabled\":true,\"more\":false,\"modes\":["
            + string.Join(",", Enumerable.Repeat("\"a\"", 52)) + "]}");
        await Send(new string(' ', 70000) + "{\"v\":1,\"generation\":11,\"active\":0,\"enabled\":true,\"more\":false,\"modes\":[\"tail\"]}");
        // A valid message after the junk proves the reader recovered at the next newline.
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(
            TrayModeMenu.Create(Enumerable.Range(0, 55).Select(index => new TrayModeEntry(Guid.NewGuid(), "m" + index)), null, false), 12));
        var recovered = await probe.SendAsync("wait 4");
        Assert.Equal(5, recovered.GetProperty("revision").GetInt32());
        var capped = ModeRows(recovered);
        Assert.Equal(TrayModeMenu.MaximumRows + 2, capped.Labels.Length); // 50 rows, separator, More...
        Assert.Equal("More...", capped.Labels[^1]);
        Assert.Equal("---", capped.Labels[^2]);
        Assert.Equal(21, capped.Ids[^1]);
        Assert.True(capped.Enabled.Take(TrayModeMenu.MaximumRows).All(value => !value), "rows enabled while onboarding is open");
        Assert.True(capped.States.Take(TrayModeMenu.MaximumRows).All(state => state == 0));
        // Disabled rows emit nothing; More... opens the Modes page through its fixed token.
        await probe.SendAsync($"click {capped.Ids[0]}");
        await probe.SendAsync("click 21");
        Assert.Equal("ACTION|modes", await HelperLine());

        // An empty list goes back to the disabled "no modes" row, whose click emits nothing.
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(TrayModeMenu.Create([], null, true), 13));
        var emptied = await probe.SendAsync("wait 5");
        Assert.Equal("16", string.Join(",", ModeRows(emptied).Ids));
        await probe.SendAsync("click 16");
        await probe.SendAsync("click 21"); // More... is not in this layout, so it is ignored too
        await probe.SendAsync("click 5");
        Assert.Equal("ACTION|history", await HelperLine());

        // The app's end of the pipe closing (a crash, a kill) ends the helper, so no orphaned
        // icon stays behind driving nothing.
        helper.StandardInput.Close();
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, helper.ExitCode);
    }
    finally
    {
        if (!helper.HasExited)
            try { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); } catch { }
    }
}

// libdbusmenu-qt (KDE) fetches the root at depth 1, builds each submenu on AboutToShow, and
// afterwards refreshes a built submenu only on a LayoutUpdated naming it or an AboutToShow
// answering true. libdbusmenu-glib fetches everything at depth -1 and ignores the parent.
static async Task StatusNotifierHelperRefreshesSubmenuForKde()
{
    await using var probe = await ModeProbe.StartAsync();
    if (probe is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem helper refreshes Select Mode for a KDE-style host: needs python3-gi and dbus-daemon");
        return;
    }
    using var helper = Process.Start(new ProcessStartInfo(ModeProbe.Python, ModeProbe.Helper)
    { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })
        ?? throw new InvalidOperationException("helper failed to start");
    try
    {
        async Task Send(string line) { await helper.StandardInput.WriteAsync(line + "\n"); await helper.StandardInput.FlushAsync(); }
        async Task<bool> Needs(int id)
        {
            var about = await probe.SendAsync($"about {id}");
            var group = about.GetProperty("group").EnumerateArray().Select(value => value.GetInt32()).ToArray();
            Assert.Equal(about.GetProperty("need").GetBoolean(), group.Contains(id));
            return about.GetProperty("need").GetBoolean();
        }
        static int[] Children(System.Text.Json.JsonElement layout) =>
            layout.GetProperty("children").EnumerateArray().Select(value => value.GetInt32()).ToArray();
        Assert.Equal("CAPABILITY|available", await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());

        // Depth 1 is honoured: the root comes without the submenus' rows, so the root is
        // current and Select Mode is not.
        var root = await probe.SendAsync("layout-of 0 1");
        Assert.Equal(0, root.GetProperty("grandchildren").GetProperty("12").GetInt32());
        Assert.True(!await Needs(0), "the root asked for a refresh it does not need");
        Assert.True(await Needs(12), "an unfetched Select Mode did not ask for its rows");
        Assert.Equal("16", string.Join(",", Children(await probe.SendAsync("layout-of 12 1"))));
        Assert.True(!await Needs(12), "a just-fetched Select Mode asked again");

        // A mode list arrives: the signal names 12, and the built submenu is stale until fetched.
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(
            TrayModeMenu.Create(ids.Select(id => new TrayModeEntry(id, "m")), ids[0], true), 1));
        var signal = await probe.SendAsync("wait 1 nofetch");
        var named = signal.GetProperty("signals").EnumerateArray().Select(update => update.GetRawText().Replace(" ", ""));
        Assert.True(named.Contains("[2,12]"), "the signal did not name Select Mode");
        Assert.True(!await Needs(0), "a mode change dirtied the root");
        // Transcribe File lists the same modes, and KDE refreshes only what a signal names.
        named = (await probe.SendAsync("wait 1 nofetch")).GetProperty("signals").EnumerateArray().Select(update => update.GetRawText().Replace(" ", ""));
        Assert.True(named.Contains("[2,14]"), "the signal did not name Transcribe File");
        Assert.True(await Needs(12), "a changed Select Mode answered no update");
        var first = Children(await probe.SendAsync("layout-of 12 1"));
        Assert.Equal(2, first.Length);
        Assert.True(!await Needs(12), "a just-refreshed Select Mode asked again");

        // The next change: stale again; a libdbusmenu-glib style full fetch also settles it.
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(
            TrayModeMenu.Create(ids.Select(id => new TrayModeEntry(id, "m")), ids[1], true), 2));
        await probe.SendAsync("wait 2 nofetch");
        Assert.True(await Needs(12), "a second change answered no update");
        var full = await probe.SendAsync("layout");
        Assert.Equal("0,1", string.Join(",", ModeRows(full).States));
        Assert.True(!await Needs(12), "a full fetch left Select Mode stale");

        // A row id from an older layout is an error, never the whole menu; -1 is the root.
        var stale = await probe.SendAsync($"layout-of {first[0]}");
        Assert.Equal("org.freedesktop.DBus.Error.InvalidArgs", stale.GetProperty("error").GetString());
        Assert.Equal("org.freedesktop.DBus.Error.InvalidArgs",
            (await probe.SendAsync("layout-of 999999")).GetProperty("error").GetString());
        var whole = await probe.SendAsync("layout-of -1");
        Assert.Equal(0, whole.GetProperty("root").GetInt32());
        Assert.True(Children(whole).Contains(12), "GetLayout(-1) is not the root");
        Assert.True(!await Needs(999999), "an unknown id asked for a refresh");
    }
    finally
    {
        if (!helper.HasExited)
            try { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); } catch { }
    }
}

static TrayMicrophoneRow MicDefault(string label = "Default \u00b7 Built-in Audio") =>
    new(TrayMicrophoneRowKind.Default, null, null, label);
static TrayMicrophoneRow MicDevice(string id, string name) => new(TrayMicrophoneRowKind.Device, id, name, name);
static TrayMicrophoneRow MicMissing(string name) =>
    new(TrayMicrophoneRowKind.NotConnected, null, name, name + " (not connected)");
static TrayMicrophoneMenu MicMenu(TrayMicrophoneRow? selected, bool enabled, params TrayMicrophoneRow[] choices) =>
    TrayMicrophoneMenu.Create(choices, selected, enabled) ?? throw new InvalidOperationException("no microphone menu");

static Task TrayMicrophoneMenuOrdersRows()
{
    // The picker lists the unplugged device last; the menu shows it right under Default, as macOS does.
    var missing = MicMissing("Scarlett Solo");
    var menu = MicMenu(missing, true, MicDefault(), MicDevice("b", "Built-in Audio"), MicDevice("w", "Webcam"), missing);
    Assert.Equal("Default \u00b7 Built-in Audio|Scarlett Solo (not connected)|Built-in Audio|Webcam",
        string.Join("|", menu.Rows.Select(row => row.Label)));
    Assert.Equal(1, menu.ActiveIndex);
    Assert.True(menu.HasMissingDevice);
    Assert.Equal("0,2,3", string.Join(",", Enumerable.Range(-1, 6).Where(menu.IsSelectable)));
    var plain = MicMenu(MicDefault(), false, MicDefault(), MicDevice("b", "Built-in Audio"));
    Assert.True(!plain.HasMissingDevice && plain.ActiveIndex == 0 && !plain.IsSelectable(0), "a disabled menu is selectable");
    Assert.True(TrayMicrophoneMenu.Create([], null, true) is null, "an empty picker made a menu");

    // A long name is cut, but the row still says it is not connected; hostile text is one bounded line.
    var longMissing = MicMissing(new string('x', 200));
    var label = MicMenu(longMissing, true, MicDefault(), longMissing).Rows[1].Label;
    Assert.True(label.EndsWith("x\u2026 (not connected)", StringComparison.Ordinal), label);
    Assert.Equal(TrayModeMenu.MaximumLabelLength, label.Length);
    var hostile = MicMenu(null, true, MicDefault(), MicDevice("h", "USB\nACTION|quit\u202E" + new string('y', 500))).Rows[1].Label;
    Assert.True(hostile.StartsWith("USB ACTION|quity", StringComparison.Ordinal) && !hostile.Any(char.IsControl));
    Assert.Equal(TrayModeMenu.MaximumLabelLength + 1, hostile.Length);

    // Two identical devices stay two rows, and the check is on the exact one.
    var twins = MicMenu(MicDevice("usb-2", "USB Mic"), true, MicDefault(), MicDevice("usb-1", "USB Mic"), MicDevice("usb-2", "USB Mic"));
    Assert.Equal(3, twins.Rows.Count); Assert.Equal(2, twins.ActiveIndex);

    var many = Enumerable.Range(0, 60).Select(index => MicDevice("d" + index, "Mic " + index)).ToArray();
    var capped = MicMenu(many[57], true, [MicDefault(), .. many]);
    Assert.Equal(TrayMicrophoneMenu.MaximumDevices + 2, capped.Rows.Count);
    Assert.Equal("d57", capped.Rows[capped.ActiveIndex].DeviceId);
    return Task.CompletedTask;
}

static Task TrayMicrophoneSnapshotIsOneAsciiLine()
{
    var device = MicDevice("alsa_input.secret-id", "M\u00edc\nACTION|quit\u2028");
    var line = LinuxStatusNotifierItemService.SerializeMicrophoneMenu(MicMenu(device, true, MicDefault(), device), 42);
    Assert.True(line.All(character => character is >= ' ' and <= '~'), "the stdin line is not printable ASCII");
    Assert.True(!line.Contains("secret-id", StringComparison.Ordinal), "a device id left the process");
    using var document = System.Text.Json.JsonDocument.Parse(line);
    var root = document.RootElement;
    Assert.Equal("microphones", root.GetProperty("menu").GetString());
    Assert.Equal(42, root.GetProperty("generation").GetInt32());
    Assert.Equal(1, root.GetProperty("active").GetInt32());
    Assert.True(root.GetProperty("enabled").GetBoolean() && !root.GetProperty("missing").GetBoolean());
    Assert.Equal("Default \u00b7 Built-in Audio|M\u00edc ACTION|quit",
        string.Join("|", root.GetProperty("rows").EnumerateArray().Select(row => row.GetString())));
    return Task.CompletedTask;
}

static Task TrayMicrophoneClicksResolveAgainstSnapshot()
{
    using var service = new LinuxStatusNotifierItemService(null, null);
    bool Resolve(int generation, int index, out TrayMicrophoneRow? row) =>
        service.TryResolveMicrophoneSelection($"ACTION|microphone-select|{generation}|{index}", out row);
    Assert.True(!Resolve(0, 0, out _), "resolved with nothing published");
    var missing = MicMissing("Scarlett");
    TrayMicrophoneRow first = MicDevice("usb-1", "USB Mic"), second = MicDevice("usb-2", "USB Mic");
    service.PublishMicrophoneMenu(MicMenu(missing, true, MicDefault(), first, second, missing));
    Assert.Equal(1, service.MicrophoneGeneration);
    Assert.True(Resolve(1, 0, out var row) && row!.Kind == TrayMicrophoneRowKind.Default);
    Assert.True(!Resolve(1, 1, out row) && row is null, "the not-connected row resolved");
    Assert.True(Resolve(1, 2, out row) && row == first && Resolve(1, 3, out row) && row == second, "same-named devices were confused");
    Assert.True(!Resolve(1, 4, out _) && !Resolve(2, 0, out _), "an index past the list or a future generation resolved");
    Assert.True(!service.TryResolveMicrophoneSelection("ACTION|mode-select|1|0", out _), "a mode token resolved to a microphone");
    Assert.True(!service.TryResolveModeSelection("ACTION|microphone-select|1|0", out _), "a microphone token resolved to a mode");

    // An equal list keeps the generation; an unplug is a new one, and the old click is stale.
    service.PublishMicrophoneMenu(MicMenu(missing, true, MicDefault(), first, second, missing));
    Assert.Equal(1, service.MicrophoneGeneration);
    service.PublishMicrophoneMenu(MicMenu(missing, true, MicDefault(), second, missing));
    Assert.True(!Resolve(1, 2, out _), "a stale generation resolved");
    Assert.True(Resolve(2, 2, out row) && row == second);
    // The lists have separate generations: a mode change does not void a microphone click.
    service.PublishModeMenu(TrayModeMenu.Create([new TrayModeEntry(Guid.NewGuid(), "m")], null, true));
    Assert.True(Resolve(2, 2, out _), "a mode publish voided a microphone click");
    service.PublishMicrophoneMenu(MicMenu(missing, false, MicDefault(), second, missing));
    Assert.True(!Resolve(3, 0, out _), "a disabled menu resolved");
    return Task.CompletedTask;
}

static (string[] Labels, int[] States, int[] Ids, bool[] Enabled) MicrophoneRows(System.Text.Json.JsonElement layout)
{
    using var renamed = System.Text.Json.JsonDocument.Parse("{\"rows\":" + layout.GetProperty("microphone-rows").GetRawText() + "}");
    return ModeRows(renamed.RootElement.Clone());
}

static async Task StatusNotifierHelperServesMicrophones()
{
    await using var probe = await ModeProbe.StartAsync();
    if (probe is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem helper serves the Microphone list: needs python3-gi and dbus-daemon");
        return;
    }
    using var helper = Process.Start(new ProcessStartInfo(ModeProbe.Python, ModeProbe.Helper)
    { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })
        ?? throw new InvalidOperationException("helper failed to start");
    try
    {
        async Task<string?> HelperLine() => await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        async Task Send(string line) { await helper.StandardInput.WriteAsync(line + "\n"); await helper.StandardInput.FlushAsync(); }
        Assert.Equal("CAPABILITY|available", await HelperLine());
        Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());

        // Nothing published: the submenu is there for hosts that build it once, but hidden and empty.
        var initial = await probe.SendAsync("layout");
        Assert.True(!initial.GetProperty("microphone").GetProperty("visible").GetBoolean(), "Microphone shows before a list");
        Assert.Equal("submenu", initial.GetProperty("microphone").GetProperty("children-display").GetString());
        Assert.Equal(0, initial.GetProperty("microphone-rows").GetArrayLength());

        // The saved device is unplugged: checked, disabled, under Default, then a separator and the devices.
        var missing = MicMissing("Scarlett_Solo");
        await Send(LinuxStatusNotifierItemService.SerializeMicrophoneMenu(
            MicMenu(missing, true, MicDefault(), MicDevice("b", "Built-in Audio"), MicDevice("w", "Webcam"), missing), 7));
        var first = await probe.SendAsync("wait 1");
        Assert.Equal("Microphone", first.GetProperty("microphone").GetProperty("label").GetString());
        Assert.True(first.GetProperty("microphone").GetProperty("visible").GetBoolean(), "Microphone stayed hidden");
        var rows = MicrophoneRows(first);
        Assert.Equal("Default \u00b7 Built-in Audio|Scarlett__Solo (not connected)|---|Built-in Audio|Webcam", string.Join("|", rows.Labels));
        Assert.Equal("0,1,-1,0,0", string.Join(",", rows.States));
        Assert.Equal("True,False,True,True,True", string.Join(",", rows.Enabled));
        Assert.Equal("No modes available", string.Join("|", ModeRows(first).Labels));

        // The disabled row and the separator emit nothing; the others emit generation and index only.
        await probe.SendAsync($"click {rows.Ids[1]}");
        await probe.SendAsync($"click {rows.Ids[2]}");
        await probe.SendAsync($"click {rows.Ids[0]}");
        Assert.Equal("ACTION|microphone-select|7|0", await HelperLine());
        await probe.SendAsync($"click {rows.Ids[4]}");
        Assert.Equal("ACTION|microphone-select|7|3", await HelperLine());

        // The user picked the webcam: no missing row, the check moves, and old row ids are dead.
        var webcam = MicDevice("w", "Webcam");
        await Send(LinuxStatusNotifierItemService.SerializeMicrophoneMenu(
            MicMenu(webcam, true, MicDefault(), MicDevice("b", "Built-in Audio"), webcam), 8));
        var moved = await probe.SendAsync("wait 2");
        var picked = MicrophoneRows(moved);
        Assert.Equal("0,-1,0,1", string.Join(",", picked.States));
        Assert.True(picked.Enabled.All(value => value));
        await probe.SendAsync($"click {rows.Ids[4]}");
        await probe.SendAsync($"click {picked.Ids[2]}");
        Assert.Equal("ACTION|microphone-select|8|1", await HelperLine());

        // A mode list neither re-ids nor drops the microphone rows, and the other way round.
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(
            TrayModeMenu.Create([new TrayModeEntry(Guid.NewGuid(), "Dictation")], null, true), 3));
        var modes = await probe.SendAsync("wait 3");
        Assert.Equal(string.Join(",", picked.Ids), string.Join(",", MicrophoneRows(modes).Ids));

        // Malformed lines change nothing: no Default, a missing flag without its row, too many rows, an unknown list.
        const string head = "{\"v\":1,\"menu\":\"microphones\",\"generation\":9,\"enabled\":true,";
        await Send(head + "\"active\":-1,\"missing\":false,\"rows\":[]}");
        await Send(head + "\"active\":0,\"missing\":true,\"rows\":[\"a\"]}");
        await Send(head + "\"active\":0,\"missing\":0,\"rows\":[\"a\"]}");
        await Send(head + "\"active\":1,\"missing\":false,\"rows\":[\"a\"]}");
        await Send(head + "\"active\":0,\"missing\":false,\"rows\":[" + string.Join(",", Enumerable.Repeat("\"a\"", 54)) + "]}");
        await Send("{\"v\":1,\"menu\":\"speakers\",\"generation\":9,\"active\":0,\"enabled\":true,\"more\":false,\"modes\":[\"x\"]}");
        // No device connected: Default alone, with no separator under it. Onboarding: disabled, still checked.
        await Send(LinuxStatusNotifierItemService.SerializeMicrophoneMenu(MicMenu(MicDefault("Default"), false, MicDefault("Default")), 10));
        var alone = await probe.SendAsync("wait 4");
        Assert.Equal(5, alone.GetProperty("revision").GetInt32());
        var only = MicrophoneRows(alone);
        Assert.Equal("Default", string.Join("|", only.Labels));
        Assert.True(only.States.Single() == 1 && !only.Enabled.Single());
        Assert.Equal(ModeRows(modes).Ids.Single(), ModeRows(alone).Ids.Single());
        await probe.SendAsync($"click {only.Ids[0]}");
        await probe.SendAsync($"click {ModeRows(modes).Ids[0]}");
        Assert.Equal("ACTION|mode-select|3|0", await HelperLine());
    }
    finally
    {
        if (!helper.HasExited)
            try { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); } catch { }
    }
}

// See StatusNotifierHelperRefreshesSubmenuForKde for how libdbusmenu-qt refreshes.
static async Task StatusNotifierHelperRefreshesMicrophoneForKde()
{
    await using var probe = await ModeProbe.StartAsync();
    if (probe is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem helper refreshes Microphone for a KDE-style host: needs python3-gi and dbus-daemon");
        return;
    }
    using var helper = Process.Start(new ProcessStartInfo(ModeProbe.Python, ModeProbe.Helper)
    { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })
        ?? throw new InvalidOperationException("helper failed to start");
    try
    {
        async Task Send(string line) { await helper.StandardInput.WriteAsync(line + "\n"); await helper.StandardInput.FlushAsync(); }
        async Task<bool> Needs(int id) => (await probe.SendAsync($"about {id}")).GetProperty("need").GetBoolean();
        static string LastSignal(System.Text.Json.JsonElement signal) => signal.GetProperty("signals").EnumerateArray().Last().GetRawText();
        Assert.Equal("CAPABILITY|available", await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());
        await probe.SendAsync("layout-of 0 1");
        await probe.SendAsync("layout-of 12 1");
        Assert.True(!await Needs(8), "a hidden, empty Microphone asked for a refresh");

        // The first list makes the item visible, which is a property of a child of the ROOT.
        var webcam = MicDevice("w", "Webcam");
        await Send(LinuxStatusNotifierItemService.SerializeMicrophoneMenu(MicMenu(MicDefault(), true, MicDefault(), webcam), 1));
        Assert.Equal("[2, 0]", LastSignal(await probe.SendAsync("wait 1 nofetch")).Replace(",", ", ").Replace("  ", " "));
        Assert.True(await Needs(0) && await Needs(8), "the first list left the root or Microphone current");
        await probe.SendAsync("layout-of 0 1");
        await probe.SendAsync("layout-of 8 1");
        Assert.True(!await Needs(0) && !await Needs(8), "a just-fetched menu asked again");

        // Later lists name the Microphone submenu alone; Select Mode stays current, and vice versa.
        await Send(LinuxStatusNotifierItemService.SerializeMicrophoneMenu(MicMenu(webcam, true, MicDefault(), webcam), 2));
        Assert.Equal("[3, 8]", LastSignal(await probe.SendAsync("wait 2 nofetch")).Replace(",", ", ").Replace("  ", " "));
        Assert.True(await Needs(8), "a changed Microphone answered no update");
        Assert.True(!await Needs(12) && !await Needs(0), "a microphone change dirtied another menu");
        await probe.SendAsync("layout-of 8 1");
        Assert.True(!await Needs(8));
        await Send(LinuxStatusNotifierItemService.SerializeModeMenu(
            TrayModeMenu.Create([new TrayModeEntry(Guid.NewGuid(), "m")], null, true), 1));
        Assert.True((await probe.SendAsync("wait 3 nofetch")).GetProperty("signals").EnumerateArray()
            .Any(update => update[0].GetInt32() == 4 && update[1].GetInt32() == 12), "a mode change did not name Select Mode");
        Assert.True(await Needs(12) && !await Needs(8), "a mode change dirtied Microphone");
    }
    finally
    {
        if (!helper.HasExited)
            try { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); } catch { }
    }
}

// Both lists change at once, many times: the last of each must arrive. Then a click comes
// back carrying the exact device row, here the second of two devices with one name.
static async Task StatusNotifierServiceDeliversBothMenus()
{
    await using var probe = await ModeProbe.StartAsync();
    if (probe is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem service delivers both lists: needs python3-gi and dbus-daemon");
        return;
    }
    using var service = new LinuxStatusNotifierItemService(ModeProbe.Python, ModeProbe.Helper);
    var clicked = new TaskCompletionSource<TrayMicrophoneRow?>(TaskCreationOptions.RunContinuationsAsynchronously);
    service.ActionRequested += (_, args) =>
    {
        if (args.Action == StatusNotifierAction.SelectMicrophone) clicked.TrySetResult(args.Microphone);
    };
    TrayMicrophoneRow first = MicDevice("usb-1", "USB Mic"), second = MicDevice("usb-2", "USB Mic");
    void Publish(int round)
    {
        service.PublishModeMenu(TrayModeMenu.Create([new TrayModeEntry(Guid.NewGuid(), "Mode " + round)], null, true));
        service.PublishMicrophoneMenu(MicMenu(first, true, MicDefault("Default " + round), first, second));
    }
    async Task<System.Text.Json.JsonElement> Settled(int round)
    {
        for (var attempt = 0; ; attempt++)
        {
            var layout = await probe.SendAsync("layout");
            if (ModeRows(layout).Labels[0] == "Mode " + round
                && MicrophoneRows(layout).Labels.FirstOrDefault() == "Default " + round) return layout;
            Assert.True(attempt < 100, "a list of round " + round + " was lost");
            await Task.Delay(50);
        }
    }
    Publish(0); // before the start: the start hands over both
    Assert.Success(await service.StartAsync());
    Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());
    await Settled(0);
    for (var round = 1; round <= 200; round++) Publish(round);
    var rows = MicrophoneRows(await Settled(200));
    Assert.Equal("Default 200|---|USB Mic|USB Mic", string.Join("|", rows.Labels));
    Assert.Equal("0,-1,1,0", string.Join(",", rows.States));
    await probe.SendAsync($"click {rows.Ids[3]}");
    Assert.Equal<TrayMicrophoneRow?>(second, await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
}

// Run by hand (stdin a TTY, /dev/null or a file), the helper's stdin ending means nothing:
// it keeps serving the "no modes" menu. Only the app's pipe ending stops it.
static async Task StatusNotifierHelperIgnoresNonPipeStdinEnd()
{
    await using var probe = await ModeProbe.StartAsync();
    var shell = CommandClipboardBackend.FindExecutable("sh");
    if (probe is null || shell is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem helper outlives a stdin that is not the app's pipe: needs python3-gi, dbus-daemon and sh");
        return;
    }
    var start = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardOutput = true };
    start.ArgumentList.Add("-c");
    start.ArgumentList.Add("exec \"$0\" \"$1\" </dev/null");
    start.ArgumentList.Add(ModeProbe.Python);
    start.ArgumentList.Add(ModeProbe.Helper);
    using var helper = Process.Start(start) ?? throw new InvalidOperationException("helper failed to start");
    try
    {
        Assert.Equal("CAPABILITY|available", await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());
        Assert.Equal("No modes available", string.Join("|", ModeRows(await probe.SendAsync("layout")).Labels));
        await probe.SendAsync("click 5");
        Assert.Equal("ACTION|history", await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(!helper.HasExited, "the helper exited on the end of /dev/null");
    }
    finally
    {
        if (!helper.HasExited)
            try { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); } catch { }
    }
}

// The whole path through the service: a snapshot published before the helper starts is
// delivered on start, a probe click comes back as SelectMode carrying the id from our own
// snapshot, and a republish moves the check.
static async Task StatusNotifierServiceResolvesModeClick()
{
    await using var probe = await ModeProbe.StartAsync();
    if (probe is null)
    {
        Console.WriteLine("SKIP StatusNotifierItem service resolves a real Select Mode click: needs python3-gi and dbus-daemon");
        return;
    }
    using var service = new LinuxStatusNotifierItemService(ModeProbe.Python, ModeProbe.Helper);
    var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
    var actions = new System.Collections.Concurrent.ConcurrentQueue<StatusNotifierActionEventArgs>();
    var clicked = new TaskCompletionSource<StatusNotifierActionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    service.ActionRequested += (_, args) =>
    {
        actions.Enqueue(args);
        if (args.Action == StatusNotifierAction.SelectMode) clicked.TrySetResult(args);
    };
    service.PublishModeMenu(TrayModeMenu.Create(ids.Select(id => new TrayModeEntry(id, "Mode\n" + id)), ids[0], true));
    Assert.Success(await service.StartAsync());
    Assert.Equal("registered", (await probe.NextAsync()).GetProperty("event").GetString());
    var layout = await probe.SendAsync("wait 1");
    var rows = ModeRows(layout);
    Assert.Equal("1,0", string.Join(",", rows.States));
    await probe.SendAsync($"click {rows.Ids[1]}");
    var selection = await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Equal<Guid?>(ids[1], selection.ModeId);
    Assert.Equal(1, actions.Count);

    service.PublishModeMenu(TrayModeMenu.Create(ids.Select(id => new TrayModeEntry(id, "Mode")), ids[1], true));
    var moved = await probe.SendAsync($"wait {layout.GetProperty("revision").GetInt32()}");
    Assert.Equal("0,1", string.Join(",", ModeRows(moved).States));
}

static async Task X11GrabIntegration()
{
    if (Environment.GetEnvironmentVariable("HW_RUN_X11_GRAB_TEST") != "1") return;
    using var service = new X11GlobalShortcutService();
    var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    service.ShortcutPressed += (_, args) => { if (args.Name == "integration") pressed.TrySetResult(); };
    service.ShortcutReleased += (_, args) => { if (args.Name == "integration") released.TrySetResult(); };
    var registered = service.RegisterShortcuts([new NamedShortcut("integration", new(ShortcutModifiers.None, new("A")))]);
    Assert.Success(registered["integration"]); Assert.Success(service.Start());
    using var window = Process.Start(new ProcessStartInfo("xmessage", "-title hw-xgrab-test -buttons ok -timeout 5 test") { UseShellExecute = false });
    if (window is null) throw new InvalidOperationException("X11 test window failed to start");
    try
    {
        await Task.Delay(150);
        var search = new ProcessStartInfo("xdotool", "search --name hw-xgrab-test") { UseShellExecute = false, RedirectStandardOutput = true };
        using var finder = Process.Start(search);
        if (finder is null) throw new InvalidOperationException("xdotool search failed to start");
        var id = (await finder.StandardOutput.ReadToEndAsync()).Trim().Split('\n')[0];
        await finder.WaitForExitAsync(); Assert.Equal(0, finder.ExitCode);
        using var process = Process.Start(new ProcessStartInfo("xdotool", $"windowfocus {id} key a") { UseShellExecute = false });
        if (process is null) throw new InvalidOperationException("xdotool failed to start");
        await process.WaitForExitAsync(); Assert.Equal(0, process.ExitCode);
        await pressed.Task.WaitAsync(TimeSpan.FromSeconds(2)); await released.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }
    finally
    {
        if (!window.HasExited) window.Kill(entireProcessTree: true);
        await window.WaitForExitAsync();
        service.Dispose();
        // Let Xvfb process the final client close before the next host test
        // opens a fresh Display. Real desktop servers are long-lived, but the
        // in-process test sequence otherwise exposes an Xvfb teardown race.
        await Task.Delay(100);
    }
}

static async Task X11ConcurrentMutationIntegration()
{
    if (Environment.GetEnvironmentVariable("HW_RUN_X11_GRAB_TEST") != "1") return;
    using var service = new X11GlobalShortcutService();
    service.RegisterShortcuts([new NamedShortcut("concurrent", new(ShortcutModifiers.None, new("B")))]);
    Assert.Success(service.Start());
    await Task.Run(() =>
    {
        for (var index = 0; index < 100; index++)
        {
            var result = service.RegisterShortcuts([new NamedShortcut("concurrent", new(ShortcutModifiers.None, new("B")))]);
            Assert.Success(result["concurrent"]);
            if (index % 5 == 0) service.ResetKeyboardState();
        }
    });
}

// Issue #1511 on a real X server: the grab Ctrl+Alt activates must route the
// joining key to this client, or the chord could not be spoiled.
static async Task X11ModifierChordIntegration()
{
    if (Environment.GetEnvironmentVariable("HW_RUN_X11_GRAB_TEST") != "1") return;
    using var service = new X11GlobalShortcutService();
    var fired = 0;
    service.ShortcutPressed += (_, args) => { if (args.Name == "chord") Interlocked.Increment(ref fired); };
    var registered = service.RegisterShortcuts([new NamedShortcut("chord",
        new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Alt))]);
    Assert.Success(registered["chord"]); Assert.Success(service.Start());
    try
    {
        async Task Xdotool(string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo("xdotool", arguments) { UseShellExecute = false });
            if (process is null) throw new InvalidOperationException("xdotool failed to start");
            await process.WaitForExitAsync(); Assert.Equal(0, process.ExitCode);
            await Task.Delay(150);
        }
        await Xdotool("keydown ctrl keydown alt keydown Left keyup Left keyup alt keyup ctrl");
        await Xdotool("keydown ctrl keydown alt keydown Left keyup alt keyup Left keyup ctrl");
        await Xdotool("keydown ctrl keydown alt keydown shift keyup shift keyup alt keyup ctrl");
        Assert.Equal(0, Volatile.Read(ref fired));
        await Xdotool("keydown ctrl keydown alt keyup alt keyup ctrl");
        Assert.Equal(1, Volatile.Read(ref fired));
    }
    finally
    {
        service.Dispose();
        await Task.Delay(100);
    }
}

static async Task PulseRecorderWritesWave()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var session = new FakeRecordSession([1, 0, 2, 0]);
        var api = new FakePulseApi { RecordSession = session };
        using var recorder = new PulseAudioRecorder(api, new FakeAppPaths(directory));
        var levels = 0;
        recorder.AudioLevelChanged += (_, _) => levels++;
        // #2411: each fragment's peak feeds the "No sound from {mic}" warning; 2/32768 is -84 dBFS.
        var peaks = new List<double>();
        ((HyperWhisper.Platform.Abstractions.Audio.IAudioBlockPeakSource)recorder).BlockPeakDbfs += (_, peak) => peaks.Add(peak);
        Assert.Success(recorder.Start(new AudioRecordingOptions("default")));
        await session.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var stopped = recorder.Stop();
        Assert.True(stopped.IsSuccess);
        Assert.Equal(48L, new FileInfo(stopped.Value!).Length);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(stopped.Value!));
        Assert.Equal(1, levels);
        Assert.True(peaks.Count == 1 && Math.Abs(peaks[0] - 20 * Math.Log10(2 / 32768.0)) < 1e-9);
    });
}

static async Task PulseRecorderNamesFailedCapture()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var session = new FakeRecordSession([1, 0, 2, 0]) { FailAfterFirstRead = true };
        using var recorder = new PulseAudioRecorder(new FakePulseApi { RecordSession = session }, new FakeAppPaths(directory));
        Assert.True(recorder.RecordingPath is null);
        Assert.Success(recorder.Start(new AudioRecordingOptions("default")));
        await session.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(recorder.Stop().IsFailure);
        // What was captured before the failure is on disk, and the workflow keeps or deletes it by this path.
        Assert.Equal(48L, new FileInfo(recorder.RecordingPath!).Length);
    });
}

static Task PulseRecorderUnavailable()
{
    using var recorder = new PulseAudioRecorder(
        new FakePulseApi { Available = false },
        new FakeAppPaths("/tmp/not-used"));
    var result = recorder.Start(new AudioRecordingOptions("default"));
    Assert.True(result.IsFailure);
    Assert.Equal("pulse_unavailable", result.Error!.Code);
    return Task.CompletedTask;
}

// Issue #998: with NULL buffer attributes the record stream arrived in ~2 s fragments and
// Stop() waited up to 2 s on the in-flight 4096-byte read.
static Task PulseRecordFragmentSize()
{
    Assert.Equal(640, new WaveFormat(16_000, 16, 1).FragmentBytes);
    Assert.Equal(3840, new WaveFormat(48_000, 16, 2).FragmentBytes);
    Assert.Equal(3528, new WaveFormat(44_100, 16, 2).FragmentBytes);
    // 441 bytes is half a frame, so it rounds down to 440.
    Assert.Equal(440, new WaveFormat(11_025, 16, 1).FragmentBytes);
    // A rate too low for one frame in 20 ms still gets one whole frame.
    Assert.Equal(2, new WaveFormat(10, 16, 1).FragmentBytes);
    // ChannelCount 65536 narrows to 0 channels; the size is 0 instead of a DivideByZeroException.
    Assert.Equal(0, new WaveFormat(16_000, 16, unchecked((short)65_536)).FragmentBytes);
    return Task.CompletedTask;
}

static Task PulseBufferAttributesLayout()
{
    Assert.Equal(20, System.Runtime.InteropServices.Marshal.SizeOf<PulseBufferAttributes>());
    string[] fields = ["MaxLength", "TLength", "PreBuffer", "MinRequest", "FragSize"];
    for (var index = 0; index < fields.Length; index++)
    {
        Assert.Equal((nint)(index * 4), System.Runtime.InteropServices.Marshal.OffsetOf<PulseBufferAttributes>(fields[index]));
    }
    return Task.CompletedTask;
}

static Task PulseBufferAttributesSelection()
{
    var format = new WaveFormat(48_000, 16, 2);
    Assert.True(PulseAudioApi.BufferAttributesFor(format, record: false) is null);
    var record = PulseAudioApi.BufferAttributesFor(format, record: true);
    Assert.Equal(1, record!.Length);
    Assert.Equal(3840u, record[0].FragSize);
    Assert.Equal(uint.MaxValue, record[0].MaxLength);
    Assert.Equal(uint.MaxValue, record[0].TLength);
    Assert.Equal(uint.MaxValue, record[0].PreBuffer);
    Assert.Equal(uint.MaxValue, record[0].MinRequest);
    return Task.CompletedTask;
}

static Task PulseOpenPassesBufferAttributes()
{
    var format = new WaveFormat(48_000, 16, 2);
    var seen = new List<(PulseStreamDirection Direction, PulseBufferAttributes[]? Attributes)>();
    // Returning IntPtr.Zero makes Open fail, so no native handle is ever made.
    PulseSimpleNew simpleNew = (string? server, string applicationName, PulseStreamDirection direction, string? device,
        string streamName, ref PulseSampleSpec sampleSpec, IntPtr channelMap, PulseBufferAttributes[]? bufferAttributes, out int error) =>
    {
        seen.Add((direction, bufferAttributes));
        error = 0;
        return IntPtr.Zero;
    };
    Assert.Equal("pulse_open_failed", PulseAudioApi.Open("mic", format, record: true, simpleNew).Error!.Code);
    Assert.Equal("pulse_open_failed", PulseAudioApi.Open(null, format, record: false, simpleNew).Error!.Code);
    Assert.Equal(2, seen.Count);
    Assert.Equal(PulseStreamDirection.Record, seen[0].Direction);
    Assert.Equal(1, seen[0].Attributes!.Length);
    Assert.Equal(3840u, seen[0].Attributes![0].FragSize);
    Assert.Equal(PulseStreamDirection.Playback, seen[1].Direction);
    Assert.True(seen[1].Attributes is null);
    return Task.CompletedTask;
}

static async Task PulseRecorderReadsFragmentBlocks()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var session = new FakeRecordSession([1, 0, 2, 0]);
        using var recorder = new PulseAudioRecorder(new FakePulseApi { RecordSession = session }, new FakeAppPaths(directory));
        Assert.Success(recorder.Start(new AudioRecordingOptions("default", SampleRate: 11_025)));
        await session.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(recorder.Stop().IsSuccess);
        // 11,025 Hz mono is 440 bytes: not the old 4096, not a 640-byte floor, not the unrounded 441.
        Assert.Equal("440,440", string.Join(",", session.BufferLengths));
    });
}

static async Task PulsePlaybackDelegates()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var path = Path.Combine(directory, "sample.wav");
        using (var stream = File.Create(path))
        {
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 16, 1), 4);
            stream.Position = WaveFile.HeaderSize;
            stream.Write([1, 0, 2, 0]);
        }
        var playback = new FakePlaybackSession();
        using var service = new PulseAudioPlaybackService(new FakePulseApi { PlaybackSession = playback });
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PlaybackEnded += (_, _) => ended.TrySetResult();
        Assert.Success(service.Load(path));
        service.Play();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(4, playback.BytesWritten);
        Assert.Equal(1, playback.DrainCalls);
        var endedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PlaybackEnded += (_, _) => endedAgain.TrySetResult();
        service.Play();
        await endedAgain.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(8, playback.BytesWritten);
        Assert.Equal(2, playback.DrainCalls);
        var invalid = Path.Combine(directory, "invalid.wav");
        await File.WriteAllBytesAsync(invalid, [1, 2, 3]);
        Assert.True(service.Load(invalid).IsFailure);
        Assert.True(!service.IsLoaded);
        Assert.True(service.LoadedFilePath is null);
    });
}

static async Task PulsePlaybackSubscriberSafety()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var path = Path.Combine(directory, "sample.wav");
        using (var stream = File.Create(path))
        {
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 16, 1), 2);
            stream.Position = WaveFile.HeaderSize;
            stream.Write([1, 0]);
        }
        using var service = new PulseAudioPlaybackService(new FakePulseApi { PlaybackSession = new FakePlaybackSession() });
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PlaybackEnded += (_, _) => throw new InvalidOperationException("subscriber");
        service.PlaybackEnded += (_, _) => reached.TrySetResult();
        Assert.Success(service.Load(path));
        service.Play();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(2));
    });
}

// A recording interrupted by a crash keeps the placeholder header PulseAudioRecorder writes at
// start: `data` declares zero bytes even though every captured byte is on disk. The reader must
// recompute the payload from the file, and align down so a half-written frame is dropped.
static async Task WaveHeaderRecomputesDataLength()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var path = Path.Combine(directory, "crashed.wav");
        using (var stream = File.Create(path))
        {
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 16, 1), 0);
            stream.Position = WaveFile.HeaderSize;
            stream.Write([1, 0, 2, 0, 3, 0, 4]);
        }

        using (var stream = File.OpenRead(path))
        {
            var header = WaveFile.ReadHeader(stream);
            Assert.True(header.IsSuccess);
            Assert.Equal(6L, header.Value.DataLength);
            Assert.Equal(44L, header.Value.DataOffset);
            Assert.Equal(16_000, header.Value.Format.SampleRate);
            Assert.Equal((short)1, header.Value.Format.Channels);
        }

        var playback = new FakePlaybackSession();
        using var service = new PulseAudioPlaybackService(new FakePulseApi { PlaybackSession = playback });
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PlaybackEnded += (_, _) => ended.TrySetResult();
        Assert.Success(service.Load(path));
        Assert.Equal(TimeSpan.FromSeconds(6 / 32_000d), service.TotalDuration);
        service.Play();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(6, playback.BytesWritten);
    });
}

static async Task WaveHeaderRejectsEmptyAndInvalid()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var headerOnly = Path.Combine(directory, "header-only.wav");
        using (var stream = File.Create(headerOnly))
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 16, 1), 0);
        using (var stream = File.OpenRead(headerOnly))
        {
            var header = WaveFile.ReadHeader(stream);
            Assert.True(header.IsFailure);
            Assert.Equal("audio_format_unsupported", header.Error!.Code);
        }

        // A declared length far larger than the file no longer decides anything: the reader
        // trusts the file, so playback loads it and stops at the real end of the payload.
        var overDeclared = Path.Combine(directory, "over-declared.wav");
        using (var stream = File.Create(overDeclared))
        {
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 16, 1), 4096);
            stream.Position = WaveFile.HeaderSize;
            stream.Write([9, 0]);
        }
        using (var stream = File.OpenRead(overDeclared))
            Assert.Equal(2L, WaveFile.ReadHeader(stream).Value.DataLength);

        var eightBit = Path.Combine(directory, "eight-bit.wav");
        using (var stream = File.Create(eightBit))
        {
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 8, 1), 0);
            stream.Position = WaveFile.HeaderSize;
            stream.Write([1, 2, 3, 4]);
        }
        using (var stream = File.OpenRead(eightBit))
        {
            var header = WaveFile.ReadHeader(stream);
            Assert.True(header.IsFailure);
            Assert.Equal("audio_format_unsupported", header.Error!.Code);
        }

        var truncated = Path.Combine(directory, "truncated.wav");
        await File.WriteAllBytesAsync(truncated, [1, 2, 3]);
        using (var stream = File.OpenRead(truncated))
            Assert.True(WaveFile.ReadHeader(stream).IsFailure);
    });
}

// A `data` chunk followed by another RIFF chunk is a valid canonical WAV. Playback must stop at
// the declared length: counting the trailing chunk in the duration and writing its bytes to the
// sink plays it as noise.
static async Task WavePlaybackStopsAtTheDeclaredDataLength()
{
    await WithTemporaryDirectoryAsync(async directory =>
    {
        var path = Path.Combine(directory, "trailing-chunk.wav");
        using (var stream = File.Create(path))
        {
            WaveFile.WriteHeader(stream, new WaveFormat(16_000, 16, 1), 6);
            stream.Position = WaveFile.HeaderSize;
            stream.Write([1, 0, 2, 0, 3, 0]);
            stream.Write("LIST"u8);
            stream.Write(new byte[32]);
        }

        using (var stream = File.OpenRead(path))
            Assert.Equal(6L, WaveFile.ReadHeader(stream).Value.DataLength);

        var playback = new FakePlaybackSession();
        using var service = new PulseAudioPlaybackService(new FakePulseApi { PlaybackSession = playback });
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PlaybackEnded += (_, _) => ended.TrySetResult();
        Assert.Success(service.Load(path));
        Assert.Equal(TimeSpan.FromSeconds(6 / 32_000d), service.TotalDuration);
        service.Play();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(6, playback.BytesWritten);
    });
}

static async Task InjectionClipboardFallback()
{
    var clipboard = new FakeClipboard("old");
    var uinput = new FakeUInput(false);
    using var service = NewInjection(clipboard, uinput);
    service.CaptureTarget();
    var outcome = await service.InjectTranscriptAsync("transcript");
    Assert.Equal(TextInjectionOutcome.CopiedToClipboard, outcome);
    Assert.Equal("transcript", clipboard.Text);
    Assert.Equal(1, uinput.PasteCalls);
}

static async Task InjectionUsesUInput()
{
    var clipboard = new FakeClipboard("old");
    var uinput = new FakeUInput(true);
    using var service = NewInjection(clipboard, uinput);
    service.CaptureTarget();
    var outcome = await service.InjectTranscriptAsync("transcript");
    Assert.Equal(TextInjectionOutcome.Pasted, outcome);
    Assert.Equal("transcript", clipboard.Text);
    Assert.Equal(1, uinput.PasteCalls);
}

static async Task InjectionRestoresClipboard()
{
    var clipboard = new FakeClipboard("old");
    using var service = NewInjection(clipboard, new FakeUInput(false));
    service.StartSession();
    await service.CopyToClipboardAsync("transcript");
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal("old", clipboard.Text);
}

static async Task InjectionRestoresAllFormats()
{
    var formats = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["text/plain;charset=utf-8"] = "old"u8.ToArray(),
        ["image/png"] = [0x89, 0x50, 0x4e, 0x47],
    };
    var clipboard = new FakeClipboard(formats);
    using var service = NewInjection(clipboard, new FakeUInput(false));
    service.StartSession();
    await service.CopyToClipboardAsync("transcript");
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal(2, clipboard.Formats.Count);
    Assert.SequenceEqual(formats["text/plain;charset=utf-8"], clipboard.Formats["text/plain;charset=utf-8"]);
    Assert.SequenceEqual(formats["image/png"], clipboard.Formats["image/png"]);
}

static async Task ClipboardPrivacyPolicyPropagation()
{
    var clipboard = new FakeClipboard("old");
    using var service = NewInjection(clipboard, new FakeUInput(true));
    service.SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy.BestEffort);
    service.StartSession();
    Assert.Success(await service.CopyToClipboardAsync("copy-only"));
    Assert.Equal(ClipboardHistoryPrivacyPolicy.BestEffort, clipboard.LastPrivacyPolicy);
    service.CaptureTarget();
    Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("paste"));
    Assert.Equal(ClipboardHistoryPrivacyPolicy.BestEffort, clipboard.LastPrivacyPolicy);
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal("old", clipboard.Text);
    Assert.Equal(1, clipboard.Formats.Count);
}

static async Task ClipboardPrivacyPolicyConcurrency()
{
    var clipboard = new FakeClipboard("old");
    using var service = NewInjection(clipboard, new FakeUInput(false));
    var updates = Enumerable.Range(0, 200).Select(index => Task.Run(() =>
        service.SetClipboardHistoryPrivacyPolicy(index % 2 == 0
            ? ClipboardHistoryPrivacyPolicy.Disabled
            : ClipboardHistoryPrivacyPolicy.BestEffort)));
    await Task.WhenAll(updates);
    Assert.Success(await service.CopyToClipboardAsync("transcript"));
    Assert.True(clipboard.LastPrivacyPolicy is ClipboardHistoryPrivacyPolicy.Disabled
        or ClipboardHistoryPrivacyPolicy.BestEffort);
}

static async Task ClipboardPrivacyMimePolicy()
{
    var owner = new FakeNativeClipboardOwner();
    using var backend = new CommandClipboardBackend("/bin/true", "/bin/true", false, owner);
    Assert.Equal(ClipboardHistoryPrivacyCapability.BestEffortAvailable,
        backend.GetCapabilities().ClipboardHistoryPrivacy);
    Assert.Success(await backend.SetTextAsync("private transcript", ClipboardHistoryPrivacyPolicy.BestEffort,
        CancellationToken.None));
    // Five plain-text targets plus the privacy hint. Publishing text/plain;charset=utf-8 alone
    // meant an app that asks for UTF8_STRING or STRING -- which is most of them -- pasted nothing.
    Assert.Equal(6, owner.Owned!.Formats.Count);
    foreach (var format in new[] { "text/plain;charset=utf-8", "text/plain", "UTF8_STRING", "STRING", "TEXT" })
        Assert.SequenceEqual("private transcript"u8.ToArray(), owner.Owned.Formats[format]);
    Assert.SequenceEqual("secret"u8.ToArray(), owner.Owned.Formats["x-kde-passwordManagerHint"]);

    owner.Clear();
    _ = await backend.SetTextAsync("ordinary transcript", ClipboardHistoryPrivacyPolicy.Disabled,
        CancellationToken.None);
    Assert.True(owner.Owned is null);
}

static Task ClipboardPrivacyUnsupported()
{
    using var backend = new CommandClipboardBackend("/bin/true", "/bin/true", true, null);
    Assert.Equal(ClipboardHistoryPrivacyCapability.Unsupported,
        backend.GetCapabilities().ClipboardHistoryPrivacy);
    ITextInjectionService fake = new FakeInteractionTextInjection();
    Assert.Equal(ClipboardHistoryPrivacyCapability.Unsupported, fake.ClipboardHistoryPrivacyCapability);
    fake.SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy.BestEffort);
    return Task.CompletedTask;
}

static async Task InjectionRefusesSecureField()
{
    var clipboard = new FakeClipboard("old");
    var uinput = new FakeUInput(true);
    using var service = NewInjection(clipboard, uinput, new FakeSecureFieldGuard(SecureFieldState.Secure));
    service.CaptureTarget();
    var outcome = await service.InjectTranscriptAsync("secret transcript");
    Assert.Equal(TextInjectionOutcome.SecureFieldSkipped, outcome);
    Assert.Equal("old", clipboard.Text);
    Assert.Equal(0, uinput.PasteCalls);
}

static async Task InjectionTargetLost()
{
    var clipboard = new FakeClipboard("old");
    var uinput = new FakeUInput(true);
    using var service = NewInjection(clipboard, uinput, targets: new FakeTargetService(TargetFocusState.Lost));
    service.CaptureTarget();
    var outcome = await service.InjectTranscriptAsync("transcript");
    Assert.Equal(TextInjectionOutcome.CopiedToClipboard, outcome);
    Assert.Equal(0, uinput.PasteCalls);
}

static async Task InjectionTargetChanged()
{
    var clipboard = new FakeClipboard("old");
    var uinput = new FakeUInput(true);
    using var service = NewInjection(clipboard, uinput,
        targets: new FakeTargetService(TargetFocusState.Ready, TargetFocusState.Changed));
    service.CaptureTarget();
    var outcome = await service.InjectTranscriptAsync("transcript");
    Assert.Equal(TextInjectionOutcome.CopiedToClipboard, outcome);
    Assert.Equal(0, uinput.PasteCalls);
}

static async Task InjectionCancellation()
{
    var clipboard = new FakeClipboard("old") { BlockWrites = true };
    using var service = NewInjection(clipboard, new FakeUInput(true));
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
    await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        await service.InjectTranscriptAsync("transcript", cancellation.Token));
}

static async Task InjectionDisposalSafety()
{
    var clipboard = new FakeClipboard("old");
    var service = NewInjection(clipboard, new FakeUInput(false));
    service.StartSession();
    await service.CopyToClipboardAsync("transcript");
    service.ScheduleClipboardRestore(TimeSpan.FromMilliseconds(200));
    service.Dispose();
    await Task.Delay(300);
    Assert.Equal(0, clipboard.RestoreCalls);
}

// #1514: the restore window of the first dictation is long, so the second one starts inside it,
// as a user does who dictates twice within the restore delay of the first paste.
static TimeSpan ChainRestoreWindow() => TimeSpan.FromSeconds(30);
static TimeSpan ShortRestoreDelay() => TimeSpan.FromMilliseconds(20);

// The coordinator's order for one dictation: capture the target, start the session, deliver,
// end the session (the caller then schedules the restore when the outcome asks for one).
static async Task DictateAsync(LinuxTextInjectionService service, string text)
{
    service.CaptureTarget();
    service.StartSession();
    Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync(text));
    service.EndSession();
}

static async Task WaitForRestoreCallsAsync(FakeClipboard clipboard, int calls)
{
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
    while (clipboard.RestoreCalls < calls && DateTime.UtcNow < deadline) await Task.Delay(10);
    Assert.Equal(calls, clipboard.RestoreCalls);
}

static Task InjectionChainedDictationsRestoreUserClipboard() =>
    ChainedDictationsRestoreUserClipboard(ClipboardHistoryPrivacyPolicy.Disabled);

static Task InjectionChainedDictationsWithPrivacyHint() =>
    ChainedDictationsRestoreUserClipboard(ClipboardHistoryPrivacyPolicy.BestEffort);

static async Task ChainedDictationsRestoreUserClipboard(ClipboardHistoryPrivacyPolicy policy)
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    service.SetClipboardHistoryPrivacyPolicy(policy);
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ChainRestoreWindow());
    Assert.Equal("transcript A", clipboard.Text);

    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ChainRestoreWindow());
    Assert.Equal("transcript B", clipboard.Text);

    await DictateAsync(service, "transcript C");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("marker", clipboard.Text);
    Assert.Equal(1, clipboard.Formats.Count);
}

static async Task InjectionUserCopyBetweenDictationsComesBack()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ChainRestoreWindow());
    clipboard.UserCopy("user copy");

    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("user copy", clipboard.Text);
}

static async Task InjectionRichUserCopyOfTranscriptIsSnapshotted()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ChainRestoreWindow());
    // The user copies the pasted transcript back out of a browser: the same text, plus HTML.
    var richCopy = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["text/plain;charset=utf-8"] = "transcript A"u8.ToArray(),
        ["text/html"] = "<p>transcript A</p>"u8.ToArray(),
    };
    clipboard.UserCopy(richCopy);

    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal(2, clipboard.Formats.Count);
    Assert.SequenceEqual(richCopy["text/html"], clipboard.Formats["text/html"]);
}

static async Task InjectionSingleDictationRestoresUserClipboard()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("marker", clipboard.Text);

    // A later dictation snapshots the restored marker afresh.
    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 2);
    Assert.Equal("marker", clipboard.Text);
}

static async Task InjectionTranscriptLeftWithoutRestoreIsSnapshotted()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    // Restore after paste off: no restore is scheduled, so transcript A stays on purpose.
    await DictateAsync(service, "transcript A");

    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("transcript A", clipboard.Text);
}

// #2269: an empty clipboard, and a clock the test moves (the restore delay is 3 s on it).
static (FakeClipboard Clipboard, LinuxTextInjectionService Service, Action<long> Advance) NewEmptyClipboardInjection()
{
    var clipboard = new FakeClipboard(new Dictionary<string, byte[]>(StringComparer.Ordinal));
    var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    long now = 1_000_000;
    service.TickCountMs = () => Volatile.Read(ref now);
    return (clipboard, service, ms => Interlocked.Add(ref now, ms));
}

static TimeSpan EmptyClipboardRestoreDelay() => TimeSpan.FromSeconds(3);

static async Task InjectionEmptyClipboardChainLeavesSecondTranscript()
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
    advance(1_000);
    await DictateAsync(service, "transcript B");
    Assert.True(!service.HoldsSnapshot);
    // With A snapshotted (main), this 20 ms restore would write A back; with none, nothing runs.
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    advance(10_000);
    await Task.Delay(300);
    Assert.Equal("transcript B", clipboard.Text);
    Assert.Equal(0, clipboard.RestoreCalls);
}

static async Task InjectionEmptyClipboardThreeChainLeavesLastTranscript()
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    foreach (var text in new[] { "transcript A", "transcript B", "transcript C" })
    {
        await DictateAsync(service, text);
        service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
        // Each window starts at its own schedule, so 7.5 s in all stays inside every 3 s delay.
        advance(2_500);
    }
    Assert.True(!service.HoldsSnapshot);
    await Task.Delay(100);
    Assert.Equal("transcript C", clipboard.Text);
    Assert.Equal(0, clipboard.RestoreCalls);
}

static async Task InjectionEmptyClipboardTranscriptAfterDelayIsRestored()
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
    // The delay has ended: A is the clipboard's content now, and comes back after B, as before.
    advance(3_000);
    await DictateAsync(service, "transcript B");
    Assert.True(service.HoldsSnapshot);
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("transcript A", clipboard.Text);
}

static async Task InjectionEmptyClipboardUserCopyComesBack()
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
    advance(500);
    clipboard.UserCopy("user copy");
    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("user copy", clipboard.Text);
}

static async Task InjectionEmptyClipboardRestoreOffIsSnapshotted()
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    // Restore after paste off: no restore is scheduled, so A stays on purpose and is the user's.
    await DictateAsync(service, "transcript A");
    advance(500);
    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("transcript A", clipboard.Text);
}

static Task InjectionEmptyClipboardNoWriteSessionKeepsWindow() =>
    EmptyClipboardSessionWithoutWriteKeepsWindow(async service =>
    {
        service.StartSession();
        service.EndSession();
        service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
        await Task.CompletedTask;
    });

static Task InjectionEmptyClipboardCancelledSessionKeepsWindow() =>
    EmptyClipboardSessionWithoutWriteKeepsWindow(async service =>
    {
        service.StartSession();
        service.EndSession();
        Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    });

// Review round 2: a dictation inside A's window that writes the same text with restore off leaves
// it on purpose, so the next one snapshots it and puts it back, as after any restore-off write.
static async Task InjectionEmptyClipboardRestoreOffWriteEndsWindow()
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    await DictateAsync(service, "same text");
    service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
    advance(500);
    await DictateAsync(service, "same text");
    advance(500);
    await DictateAsync(service, "transcript C");
    Assert.True(service.HoldsSnapshot);
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("same text", clipboard.Text);
}

// A session inside A's window that writes nothing (silence, a cancel) keeps the mark, as the
// non-empty chain does, so a third dictation still inside A's delay leaves its own transcript.
static async Task EmptyClipboardSessionWithoutWriteKeepsWindow(Func<LinuxTextInjectionService, Task> secondSession)
{
    var (clipboard, service, advance) = NewEmptyClipboardInjection();
    using var _ = service;
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(EmptyClipboardRestoreDelay());
    advance(500);
    await secondSession(service);
    advance(500);
    await DictateAsync(service, "transcript C");
    Assert.True(!service.HoldsSnapshot);
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await Task.Delay(300);
    Assert.Equal("transcript C", clipboard.Text);
    Assert.Equal(0, clipboard.RestoreCalls);
}

static async Task InjectionCopyOnlyChainKeepsUserClipboard()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(false));
    // Auto-paste off: the transcript is copied, and the caller still schedules the restore.
    service.StartSession();
    Assert.Success(await service.CopyToClipboardAsync("transcript A"));
    service.EndSession();
    service.ScheduleClipboardRestore(ChainRestoreWindow());

    service.StartSession();
    Assert.Success(await service.CopyToClipboardAsync("transcript B"));
    service.EndSession();
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("marker", clipboard.Text);
}

static async Task InjectionCancelledChainedDictationRestoresAtOnce()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ChainRestoreWindow());

    // Dictation B starts inside A's window and is cancelled: the coordinator restores at once.
    service.CaptureTarget();
    service.StartSession();
    service.EndSession();
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal("marker", clipboard.Text);

    // The restore put the user's content back, so the next dictation snapshots it afresh.
    clipboard.UserCopy("user copy");
    await DictateAsync(service, "transcript C");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 2);
    Assert.Equal("user copy", clipboard.Text);
}

static Task InjectionOwnTranscriptMatchByTargets()
{
    var transcript = "transcript A"u8.ToArray();
    static ClipboardSnapshot Snapshot(params (string Format, string Value)[] formats) => new(
        formats.ToDictionary(pair => pair.Format, pair => System.Text.Encoding.UTF8.GetBytes(pair.Value), StringComparer.Ordinal));
    // What wl-copy or the native X11 owner publishes for a transcript, with and without the privacy hint.
    Assert.True(LinuxTextInjectionService.HoldsOnlyTranscript(Snapshot(
        ("text/plain;charset=utf-8", "transcript A"), ("text/plain", "transcript A"), ("UTF8_STRING", "transcript A"),
        ("STRING", "transcript A"), ("TEXT", "transcript A")), transcript));
    Assert.True(LinuxTextInjectionService.HoldsOnlyTranscript(Snapshot(
        ("UTF8_STRING", "transcript A"), ("x-kde-passwordManagerHint", "secret")), transcript));
    // Someone else's content: other text, an extra format, a text target that differs, or no UTF-8 text at all.
    Assert.True(!LinuxTextInjectionService.HoldsOnlyTranscript(Snapshot(("UTF8_STRING", "user copy")), transcript));
    Assert.True(!LinuxTextInjectionService.HoldsOnlyTranscript(Snapshot(
        ("UTF8_STRING", "transcript A"), ("text/html", "<p>transcript A</p>")), transcript));
    Assert.True(!LinuxTextInjectionService.HoldsOnlyTranscript(Snapshot(
        ("UTF8_STRING", "transcript A"), ("text/plain", "transcript B")), transcript));
    Assert.True(!LinuxTextInjectionService.HoldsOnlyTranscript(Snapshot(("STRING", "transcript A")), transcript));
    Assert.True(!LinuxTextInjectionService.HoldsOnlyTranscript(null, transcript));
    return Task.CompletedTask;
}

// A restore already inside the helper when the next session cancels it can still finish. The
// chained session keeps the same snapshot object, so the finished restore must not clear it:
// that left the session with no snapshot, no restore was scheduled, and transcript B stayed.
static async Task InjectionInFlightRestoreKeepsChainedSnapshot()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    var gate = new TaskCompletionSource();
    clipboard.RestoreGate = gate;
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await clipboard.RestoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Dictation B starts while A's restore is inside the helper: the clipboard still holds A.
    service.CaptureTarget();
    service.StartSession();
    clipboard.RestoreGate = null;
    gate.SetResult();
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("marker", clipboard.Text);

    Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript B"));
    service.EndSession();
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 2);
    Assert.Equal("marker", clipboard.Text);
}

static async Task InjectionNoWriteChainedDictationKeepsUserClipboard()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ChainRestoreWindow());

    // Dictation B writes nothing (no speech, or a secure field) and schedules no restore.
    service.CaptureTarget();
    service.StartSession();
    service.EndSession();
    Assert.Equal("transcript A", clipboard.Text);

    // The clipboard still holds transcript A, so C keeps the user's snapshot too.
    await DictateAsync(service, "transcript C");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("marker", clipboard.Text);
}

// #1590 (the Linux twin of #1583): a restore writes the snapshot back only over the app's own
// transcript. A copy the user makes inside the restore window is their clipboard now.
static TimeSpan SkipRestoreDelay() => TimeSpan.FromMilliseconds(200);

// The scheduled restore has decided: it captured, and it dropped the snapshot, either by skipping
// (#1590) or after RestoreAsync returned. So RestoreCalls is final once this returns, and a restore
// that never decides fails here instead of passing an "== 0" check vacuously.
static async Task WaitForRestoreDecisionAsync(LinuxTextInjectionService service, FakeClipboard clipboard, int captures)
{
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
    while ((clipboard.CaptureCalls < captures || service.HoldsSnapshot) && DateTime.UtcNow < deadline)
        await Task.Delay(5);
    Assert.Equal(captures, clipboard.CaptureCalls);
    Assert.True(!service.HoldsSnapshot);
}

static async Task InjectionUserCopyInRestoreWindowSurvivesScheduledRestore()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(SkipRestoreDelay());
    var captures = clipboard.CaptureCalls;
    clipboard.UserCopy("user copy");
    await WaitForRestoreDecisionAsync(service, clipboard, captures + 1);
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("user copy", clipboard.Text);

    // The stale snapshot is dropped: a later restore has nothing to write.
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("user copy", clipboard.Text);
}

static async Task InjectionNoCopyInRestoreWindowRestoresSnapshot()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(SkipRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("marker", clipboard.Text);
}

static async Task InjectionUserCopySurvivesImmediateRestore()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(false));
    service.StartSession();
    Assert.Success(await service.CopyToClipboardAsync("transcript A"));
    clipboard.UserCopy("user copy");
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("user copy", clipboard.Text);
}

static async Task InjectionCancelledDictationKeepsUserCopy()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    // The recording is cancelled before any transcript is written; the user copied meanwhile.
    service.CaptureTarget();
    service.StartSession();
    clipboard.UserCopy("user copy");
    service.EndSession();
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("user copy", clipboard.Text);

    // The next dictation snapshots the copy and restores it.
    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("user copy", clipboard.Text);
}

static async Task InjectionChainedDictationsKeepUserCopyAfterLastPaste()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(ChainRestoreWindow());
    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(SkipRestoreDelay());
    var captures = clipboard.CaptureCalls;
    clipboard.UserCopy("user copy");
    await WaitForRestoreDecisionAsync(service, clipboard, captures + 1);
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("user copy", clipboard.Text);

    // A chained dictation cancelled after a copy made during its recording: the restore expects
    // the previous transcript, finds the copy, and keeps it.
    clipboard.UserCopy("marker");
    await DictateAsync(service, "transcript C");
    service.ScheduleClipboardRestore(ChainRestoreWindow());
    service.CaptureTarget();
    service.StartSession();
    clipboard.UserCopy("copy while recording");
    service.EndSession();
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("copy while recording", clipboard.Text);
}

static async Task InjectionUnreadableClipboardRestoresAsBefore()
{
    // No helper, the helper failed listing the targets, or a read of one target failed (incomplete):
    // the content is unknown. null = a throw.
    foreach (var code in new[] { "clipboard_unavailable", "clipboard_command_failed", "clipboard_capture_incomplete", null })
    {
        var clipboard = new FakeClipboard("marker");
        using var service = NewInjection(clipboard, new FakeUInput(false));
        service.StartSession();
        Assert.Success(await service.CopyToClipboardAsync("transcript A"));
        clipboard.UserCopy("user copy");
        if (code is null) clipboard.ThrowOnCapture = true;
        else clipboard.CaptureFailureCode = code;
        Assert.Success(await service.RestoreClipboardImmediatelyAsync());
        Assert.Equal(1, clipboard.RestoreCalls);
        Assert.Equal("marker", clipboard.Text);
    }
}

static async Task InjectionTooLargeClipboardSkipsRestore()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(SkipRestoreDelay());
    var captures = clipboard.CaptureCalls;
    clipboard.UserCopy("a copy larger than any snapshot");
    clipboard.CaptureFailureCode = "clipboard_snapshot_too_large";
    await WaitForRestoreDecisionAsync(service, clipboard, captures + 1);
    Assert.Equal(0, clipboard.RestoreCalls);

    clipboard.CaptureFailureCode = null;
    Assert.Success(await service.RestoreClipboardImmediatelyAsync());
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("a copy larger than any snapshot", clipboard.Text);
}

// #1590 round 2: a capture that fails because the owner advertises a target it cannot deliver
// (incomplete) looks the same as a transient helper failure, so it is unknown and both restores
// run as before.
static Task InjectionUndeliverableClipboardRestoresAsBefore() =>
    AssertCaptureFailureRestoreDecisionAsync("clipboard_capture_incomplete", skips: false);

// #1590 review: more than 64 targets proves the clipboard is not a transcript write (it publishes
// at most six): the user's copy, so neither restore writes over it.
static Task InjectionExcessTargetsClipboardSkipsRestore() =>
    AssertCaptureFailureRestoreDecisionAsync("clipboard_snapshot_invalid", skips: true);

static async Task AssertCaptureFailureRestoreDecisionAsync(string code, bool skips)
{
    var expectedText = skips ? "an app copy with a broken target" : "marker";

    // The scheduled restore.
    var clipboard = new FakeClipboard("marker");
    using (var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService()))
    {
        await DictateAsync(service, "transcript A");
        service.ScheduleClipboardRestore(SkipRestoreDelay());
        var captures = clipboard.CaptureCalls;
        clipboard.UserCopy("an app copy with a broken target");
        clipboard.CaptureFailureCode = code;
        await WaitForRestoreDecisionAsync(service, clipboard, captures + 1);
        Assert.Equal(skips ? 0 : 1, clipboard.RestoreCalls);
        Assert.Equal(expectedText, clipboard.Text);
    }

    // The immediate restore (a cancelled or failed dictation).
    clipboard = new FakeClipboard("marker");
    using (var service = NewInjection(clipboard, new FakeUInput(false)))
    {
        service.StartSession();
        Assert.Success(await service.CopyToClipboardAsync("transcript A"));
        clipboard.UserCopy("an app copy with a broken target");
        clipboard.CaptureFailureCode = code;
        Assert.Success(await service.RestoreClipboardImmediatelyAsync());
        Assert.Equal(skips ? 0 : 1, clipboard.RestoreCalls);
        Assert.True(!service.HoldsSnapshot);
        Assert.Equal(expectedText, clipboard.Text);
    }
}

// #1590 review: CopyToClipboardAsync outside a dictation session is a Copy button (history, Local
// API, account key): the user's copy. A pending restore leaves it and drops the snapshot.
static async Task InjectionCopyButtonInRestoreWindowSurvivesRestore()
{
    var clipboard = new FakeClipboard("marker");
    using var service = NewInjection(clipboard, new FakeUInput(true), targets: new FakeTargetService());
    await DictateAsync(service, "transcript A");
    service.ScheduleClipboardRestore(SkipRestoreDelay());
    var captures = clipboard.CaptureCalls;
    Assert.Success(await service.CopyToClipboardAsync("NEW"));
    await WaitForRestoreDecisionAsync(service, clipboard, captures + 1);
    Assert.Equal(0, clipboard.RestoreCalls);
    Assert.Equal("NEW", clipboard.Text);

    // A dictation started next snapshots NEW (not marked as ours) and restores it.
    await DictateAsync(service, "transcript B");
    service.ScheduleClipboardRestore(ShortRestoreDelay());
    await WaitForRestoreCallsAsync(clipboard, 1);
    Assert.Equal("NEW", clipboard.Text);
}

static async Task AtSpiTargetStable()
{
    var query = new FakeAtSpiQuery(
        new AtSpiFocusInfo("42:0.1", SecureFieldState.NotSecure),
        new AtSpiFocusInfo("42:0.1", SecureFieldState.NotSecure));
    var targets = new AtSpiCapturedTargetService(query);
    var captured = targets.Capture();
    Assert.True(captured.IsSuccess && captured.Value is not null);
    Assert.Equal(TargetFocusState.Ready,
        await targets.ValidateAndFocusAsync(captured.Value!, CancellationToken.None));
}

static async Task AtSpiTargetChanged()
{
    var query = new FakeAtSpiQuery(
        new AtSpiFocusInfo("42:0.1", SecureFieldState.NotSecure),
        new AtSpiFocusInfo("42:0.2", SecureFieldState.NotSecure));
    var targets = new AtSpiCapturedTargetService(query);
    var captured = targets.Capture();
    Assert.True(captured.IsSuccess && captured.Value is not null);
    Assert.Equal(TargetFocusState.Changed,
        await targets.ValidateAndFocusAsync(captured.Value!, CancellationToken.None));
}

static Task AtSpiInsertionContextClassification()
{
    Assert.Equal(InsertionCursorContext.Unknown,
        AtSpiInsertionContextProvider.ClassifyPreceding(-1, "ignored"));
    Assert.Equal(InsertionCursorContext.StartOfSentence,
        AtSpiInsertionContextProvider.ClassifyPreceding(0, ""));
    Assert.Equal(InsertionCursorContext.StartOfSentence,
        AtSpiInsertionContextProvider.ClassifyPreceding(4, "    "));
    Assert.Equal(InsertionCursorContext.MidSentence,
        AtSpiInsertionContextProvider.ClassifyPreceding(6, "hello "));
    Assert.Equal(InsertionCursorContext.MidSentence,
        AtSpiInsertionContextProvider.ClassifyPreceding(6, "label: "));
    foreach (var terminator in new[] { '.', '!', '?', '…', '¡', '¿', ';', '\n', '\r' })
        Assert.Equal(InsertionCursorContext.StartOfSentence,
            AtSpiInsertionContextProvider.ClassifyPreceding(3, $"{terminator}  "));
    Assert.Equal(InsertionCursorContext.MidSentence,
        AtSpiInsertionContextProvider.ClassifyPreceding(65, "." + new string('a', 64)));
    return Task.CompletedTask;
}

static Task AtSpiInsertionContextPrivacy()
{
    Assert.Equal(InsertionCursorContext.StartOfSentence,
        AtSpiInsertionContextProvider.ParseClassificationOutput("START\n"u8));
    Assert.Equal(InsertionCursorContext.MidSentence,
        AtSpiInsertionContextProvider.ParseClassificationOutput("MID"u8));
    Assert.Equal(InsertionCursorContext.Unknown,
        AtSpiInsertionContextProvider.ParseClassificationOutput("UNKNOWN"u8));
    Assert.Equal(InsertionCursorContext.Unknown,
        AtSpiInsertionContextProvider.ParseClassificationOutput("START|private text"u8));
    Assert.Equal(InsertionCursorContext.Unknown,
        AtSpiInsertionContextProvider.ParseClassificationOutput("MID\nprivate text"u8));
    return Task.CompletedTask;
}

static async Task ClipboardFailurePreventsUInput()
{
    var clipboard = new FakeClipboard("old") { FailWrites = true };
    var uinput = new FakeUInput(true);
    using var service = NewInjection(clipboard, uinput);
    var outcome = await service.InjectTranscriptAsync("transcript");
    Assert.Equal(TextInjectionOutcome.Failed, outcome);
    Assert.Equal(0, uinput.PasteCalls);
}

static async Task UInputExceptionFallsBack()
{
    var clipboard = new FakeClipboard("old");
    using var service = NewInjection(clipboard, new ThrowingUInput());
    service.CaptureTarget();
    var outcome = await service.InjectTranscriptAsync("transcript");
    Assert.Equal(TextInjectionOutcome.CopiedToClipboard, outcome);
    Assert.Equal("transcript", clipboard.Text);
}

static Task InjectionSessionWarmsAndReleasesUInput()
{
    var clipboard = new FakeClipboard("old");
    var uinput = new FakeUInput(true);
    var service = NewInjection(clipboard, uinput);
    service.StartSession();
    Assert.Equal(1, uinput.PrepareCalls);
    Assert.Equal(0, uinput.ReleaseCalls);
    service.EndSession();
    Assert.Equal(1, uinput.ReleaseCalls);
    service.Dispose();
    Assert.True(uinput.Disposed);
    service.StartSession();
    Assert.Equal(1, uinput.PrepareCalls);
    return Task.CompletedTask;
}

static async Task InjectionSurvivesThrowingUInputWarm()
{
    var clipboard = new FakeClipboard("old");
    using var service = NewInjection(clipboard, new ThrowingUInput());
    service.StartSession();
    service.CaptureTarget();
    Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
    service.EndSession();
    Assert.Equal("transcript", clipboard.Text);
}

static async Task CommandClipboardCapability()
{
    using var backend = new CommandClipboardBackend("/bin/cat", "/bin/true", true, null);
    Assert.True(!backend.GetCapabilities().PreservesAllClipboardFormats);
    var result = await backend.RestoreAsync(new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["text/plain"] = "text"u8.ToArray(),
        ["text/html"] = "<b>text</b>"u8.ToArray(),
    }), CancellationToken.None);
    Assert.True(result.IsFailure && result.Error!.Code == "clipboard_restore_partial");
}

// #1514: wl-paste appends a newline to a text type unless it gets --no-newline, so a Wayland
// capture of "T" was "T\n": a restore wrote the extra newline back, and a chained dictation never
// recognised its own transcript. A fake helper echoes the read arguments it was given.
static async Task CommandClipboardReadArguments()
{
    var directory = Directory.CreateTempSubdirectory("hw-clipboard-args-");
    try
    {
        var helper = Path.Combine(directory.FullName, "paste");
        await File.WriteAllTextAsync(helper,
            "#!/bin/sh\ncase \"$*\" in *--list-types*|*TARGETS*) printf 'text/plain\\n'; exit 0;; esac\nprintf '%s|' \"$@\"\n");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using (var wayland = new CommandClipboardBackend("/bin/true", helper, true, null))
        {
            var captured = await wayland.CaptureAsync(CancellationToken.None);
            Assert.True(captured.IsSuccess);
            Assert.Equal("--no-newline|--type|text/plain|",
                System.Text.Encoding.UTF8.GetString(captured.Value!.Formats["text/plain"]));
        }
        using (var x11 = new CommandClipboardBackend("/bin/true", helper, false, null))
        {
            var captured = await x11.CaptureAsync(CancellationToken.None);
            Assert.True(captured.IsSuccess);
            Assert.Equal("-selection|clipboard|-target|text/plain|-out|",
                System.Text.Encoding.UTF8.GetString(captured.Value!.Formats["text/plain"]));
        }
    }
    finally { directory.Delete(true); }

    // With a real compositor and wl-clipboard, the capture holds exactly the copied bytes.
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return;
    var wlCopy = CommandClipboardBackend.FindExecutable("wl-copy");
    var wlPaste = CommandClipboardBackend.FindExecutable("wl-paste");
    if (wlCopy is null || wlPaste is null) return;
    // Seed with wl-copy directly: its forked server keeps any inherited pipe open, so detach it.
    var seeded = await ExternalProcessRunner.RunAsync("/bin/sh",
        ["-c", "printf 'no newline' | \"$0\" >/dev/null 2>&1", wlCopy], null, CancellationToken.None);
    Assert.Equal(0, seeded.ExitCode);
    using var real = new CommandClipboardBackend(wlCopy, wlPaste, true, null);
    var realCaptured = await real.CaptureAsync(CancellationToken.None);
    Assert.True(realCaptured.IsSuccess);
    Assert.True(realCaptured.Value!.Formats.Count > 0);
    foreach (var (_, value) in realCaptured.Value.Formats)
        Assert.SequenceEqual("no newline"u8.ToArray(), value);
}

// wl-copy and xclip -in fork a child that keeps serving the selection and inherits the helper's
// stdout and stderr. This fake does the same: it records what it was given, leaves a child holding
// every inherited descriptor, and exits. A write must return on the helper's exit (#1528).
static async Task CommandClipboardWriteForkingHelper()
{
    var directory = Directory.CreateTempSubdirectory("hyperwhisper-clipboard-fork-");
    try
    {
        var record = Path.Combine(directory.FullName, "record");
        var helper = Path.Combine(directory.FullName, "copy");
        await File.WriteAllTextAsync(helper,
            "#!/bin/sh\nprintf '%s|' \"$@\" > '" + record + "'\ncat >> '" + record + "'\nsleep 10 &\nexit 0\n");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        async Task AssertPromptAsync(Func<Task<PlatformResult>> write, string expected)
        {
            File.Delete(record);
            var started = Stopwatch.StartNew();
            Assert.Success(await write());
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), $"The write took {started.Elapsed}.");
            Assert.Equal(expected, await File.ReadAllTextAsync(record));
        }

        using (var wayland = new CommandClipboardBackend(helper, "/bin/true", true, null))
        {
            await AssertPromptAsync(async () => await wayland.SetTextAsync("transcript",
                ClipboardHistoryPrivacyPolicy.Disabled, CancellationToken.None), "|transcript");
            await AssertPromptAsync(async () => await wayland.RestoreAsync(new ClipboardSnapshot(
                new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["text/html"] = "<b>x</b>"u8.ToArray() }),
                CancellationToken.None), "--type|text/html|<b>x</b>");
        }
        using (var x11 = new CommandClipboardBackend(helper, "/bin/true", false, null))
        {
            await AssertPromptAsync(async () => await x11.SetTextAsync("transcript",
                ClipboardHistoryPrivacyPolicy.Disabled, CancellationToken.None), "-selection|clipboard|-in|transcript");
            await AssertPromptAsync(async () => await x11.RestoreAsync(new ClipboardSnapshot(
                new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["image/png"] = "PNG"u8.ToArray() }),
                CancellationToken.None), "-selection|clipboard|-target|image/png|-in|PNG");
        }

        // The helper's own exit code still decides the result.
        using var failing = new CommandClipboardBackend("/bin/false", "/bin/true", true, null);
        var failed = await failing.SetTextAsync("transcript", ClipboardHistoryPrivacyPolicy.Disabled, CancellationToken.None);
        Assert.True(failed.IsFailure && failed.Error!.Code == "clipboard_command_failed");
    }
    finally { directory.Delete(true); }
}

// #3349: Hyprland drops an X11 client's clipboard write while no X11 window has the focus. The fake owner says
// yes as the real one does. The clipboard is a folder with one file per type, written by the owner and by the
// fake wl-copy; the fake wl-paste lists and reads it, with the errors of the real one.
static async Task WithFakeWaylandClipboardAsync(Func<string, Func<string, string, Task<string>>, string, Task> run)
{
    var directory = Directory.CreateTempSubdirectory("hyperwhisper-clipboard-dropped-");
    try
    {
        var board = Path.Combine(directory.FullName, "board");
        async Task<string> HelperAsync(string name, string script)
        {
            var path = Path.Combine(directory.FullName, name);
            await File.WriteAllTextAsync(path, "#!/bin/sh\n" + script + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
        var paste = await HelperAsync("paste", $$"""
            cd '{{board}}' || exit 1
            if [ "$1" = --list-types ]; then
              [ -n "$(ls)" ] || { echo "Nothing is copied" >&2; exit 1; }
              ls | tr '_' '/'; exit 0
            fi
            file=$(echo "$3" | tr '/' '_')
            [ -f "$file" ] || { echo "Clipboard content is not available as requested type" >&2; exit 1; }
            cat "$file"
            """);
        await run(board, HelperAsync, paste);
    }
    finally { directory.Delete(true); }
}

static void FillBoard(string board, params (string Format, string Value)[] formats)
{
    if (Directory.Exists(board)) Directory.Delete(board, true);
    Directory.CreateDirectory(board);
    foreach (var (format, value) in formats) File.WriteAllText(Path.Combine(board, format.Replace('/', '_')), value);
}

static ClipboardSnapshot TextSnapshot(params (string Format, string Value)[] formats) =>
    new(formats.ToDictionary(pair => pair.Format, pair => System.Text.Encoding.UTF8.GetBytes(pair.Value), StringComparer.Ordinal));

static string ShowBoard(string board) => string.Join(" ", Directory.GetFiles(board).Order(StringComparer.Ordinal)
    .Select(path => $"{Path.GetFileName(path).Replace('_', '/')}={File.ReadAllText(path)}"));

static Task CommandClipboardDroppedNativeWrite() => WithFakeWaylandClipboardAsync(async (board, helperAsync, paste) =>
{
    var arguments = board + "-arguments";
    var copy = await helperAsync("copy", $$"""
        echo "[$*]" >> '{{arguments}}'
        rm -f '{{board}}'/*
        type=text/plain
        while [ $# -gt 0 ]; do [ "$1" = --type ] && type=$2; shift; done
        cat > '{{board}}'/"$(echo "$type" | tr '/' '_')"
        """);
    var oldCopy = await helperAsync("old-copy", $"case \"$*\" in *--sensitive*) exit 1;; esac; exec '{copy}' \"$@\"");
    var html = TextSnapshot(("text/html", "<b>mine</b>"), ("text/plain", "mine"));
    var image = TextSnapshot(("image/png", "PNG"));
    (string, string)[] text = [("text/plain", "before")];

    // arrives: what the clipboard offers once the owner's write reached it; null when it was dropped.
    async Task CheckAsync(string helper, (string, string)[] before, (string, string)[]? arrives, bool canBeDropped,
        Func<CommandClipboardBackend, ValueTask<PlatformResult>> write, string expectedBoard, string? expectedArguments)
    {
        FillBoard(board, before);
        File.Delete(arguments);
        var owner = new FakeNativeClipboardOwner { OnOwn = _ => { if (arrives is not null) FillBoard(board, arrives); } };
        using var backend = new CommandClipboardBackend(helper, paste, true, owner, canBeDropped);
        Assert.Success(await write(backend));
        Assert.Equal(expectedBoard, ShowBoard(board));
        Assert.Equal(expectedArguments, File.Exists(arguments) ? (await File.ReadAllTextAsync(arguments)).Trim() : null);
    }
    ValueTask<PlatformResult> Transcript(CommandClipboardBackend backend) =>
        backend.SetTextAsync("transcript", ClipboardHistoryPrivacyPolicy.BestEffort, CancellationToken.None);
    Func<CommandClipboardBackend, ValueTask<PlatformResult>> Restore(ClipboardSnapshot snapshot) =>
        backend => backend.RestoreAsync(snapshot, CancellationToken.None);

    // Dropped over text, over an image, and over an empty clipboard.
    await CheckAsync(copy, text, null, true, Transcript, "text/plain=transcript", "[--sensitive]");
    await CheckAsync(copy, [("image/png", "old")], null, true, Transcript, "text/plain=transcript", "[--sensitive]");
    await CheckAsync(copy, [], null, true, Transcript, "text/plain=transcript", "[--sensitive]");
    await CheckAsync(oldCopy, text, null, true, Transcript, "text/plain=transcript", "[]");
    await CheckAsync(copy, text, null, true, Restore(html), "text/plain=mine", "[]");
    await CheckAsync(copy, text, null, true, Restore(image), "image/png=PNG", "[--type image/png]");
    // Arrived.
    await CheckAsync(copy, text, [("text/plain", "transcript")], true, Transcript, "text/plain=transcript", null);
    await CheckAsync(copy, text, [("text/html", "<b>mine</b>"), ("text/plain", "mine")], true, Restore(html),
        "text/html=<b>mine</b> text/plain=mine", null);
    // Hyprland offers UTF8_STRING under its MIME name.
    await CheckAsync(copy, text, [("text/plain;charset=utf-8", "mine")], true, Restore(TextSnapshot(("UTF8_STRING", "mine"))),
        "text/plain;charset=utf-8=mine", null);
    // Every other desktop: the owner's answer stands and nothing is read back.
    await CheckAsync(copy, text, null, false, Transcript, "text/plain=before", null);
});

// #3349: a read that failed is no proof that the write was dropped. wl-copy would cut the user's text with HTML
// down to the text, and a hanging wl-paste must not hold the transcript back.
static Task CommandClipboardUnreadableReadback() => WithFakeWaylandClipboardAsync(async (board, helperAsync, paste) =>
{
    var copied = board + "-copied";
    var copy = await helperAsync("copy", $"touch '{copied}'; cat > /dev/null");
    var html = TextSnapshot(("text/html", "<b>mine</b>"), ("text/plain", "mine"));
    async Task KeepsOwnersWriteAsync(string name, string script, Func<CommandClipboardBackend, ValueTask<PlatformResult>> write)
    {
        FillBoard(board, ("text/html", "<b>mine</b>"), ("text/plain", "mine"));
        using var backend = new CommandClipboardBackend(copy, await helperAsync(name, script), true, new FakeNativeClipboardOwner(), true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Success(await write(backend));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"{name}: the readback took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.True(!File.Exists(copied), $"{name}: wl-copy replaced the owner's write.");
    }
    ValueTask<PlatformResult> Restore(CommandClipboardBackend backend) => backend.RestoreAsync(html, CancellationToken.None);
    ValueTask<PlatformResult> Transcript(CommandClipboardBackend backend) =>
        backend.SetTextAsync("transcript", ClipboardHistoryPrivacyPolicy.BestEffort, CancellationToken.None);
    var list = $"[ \"$1\" = --list-types ] && exec '{paste}' \"$@\"";

    await KeepsOwnersWriteAsync("paste-fails", "echo 'Failed to connect to a Wayland server' >&2; exit 1", Restore);
    await KeepsOwnersWriteAsync("paste-read-fails", list + "; exit 1", Restore);
    // The HTML could not be read and the text reads as something else.
    await KeepsOwnersWriteAsync("paste-html-fails", list + "; [ \"$3\" = text/html ] && exit 1; echo other", Restore);
    // wl-paste exits 0 with no bytes when the owner refused the read.
    await KeepsOwnersWriteAsync("paste-reads-nothing", list + "; exit 0", Restore);
    await KeepsOwnersWriteAsync("paste-hangs", "exec sleep 30", Restore);
    await KeepsOwnersWriteAsync("paste-read-hangs", list + "; exec sleep 30", Transcript);
    await KeepsOwnersWriteAsync("paste-hangs-for-transcript", "exec sleep 30", Transcript);
});

// With a real compositor (or X server) and its helper, a transcript write returns as soon as the
// helper has taken the selection, and the text is on the clipboard (#1528).
static async Task CommandClipboardRealWriteReturnsPromptly()
{
    var wlCopy = CommandClipboardBackend.FindExecutable("wl-copy");
    var wlPaste = CommandClipboardBackend.FindExecutable("wl-paste");
    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) && wlCopy is not null && wlPaste is not null)
    {
        using var wayland = new CommandClipboardBackend(wlCopy, wlPaste, true, null);
        var started = Stopwatch.StartNew();
        Assert.Success(await wayland.SetTextAsync("wayland transcript", ClipboardHistoryPrivacyPolicy.Disabled,
            CancellationToken.None));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), $"wl-copy took {started.Elapsed}.");
        var pasted = await ExternalProcessRunner.RunAsync("/bin/sh", ["-c", "\"$0\" -n 2>/dev/null", wlPaste], null,
            CancellationToken.None);
        Assert.Equal(0, pasted.ExitCode);
        Assert.Equal("wayland transcript", System.Text.Encoding.UTF8.GetString(pasted.Output));

        started.Restart();
        Assert.Success(await wayland.RestoreAsync(new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            { ["text/html"] = "<p>restored</p>"u8.ToArray() }), CancellationToken.None));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), $"wl-copy --type took {started.Elapsed}.");
        pasted = await ExternalProcessRunner.RunAsync("/bin/sh", ["-c", "\"$0\" -n --type text/html 2>/dev/null", wlPaste],
            null, CancellationToken.None);
        Assert.Equal("<p>restored</p>", System.Text.Encoding.UTF8.GetString(pasted.Output));
    }

    var xclip = CommandClipboardBackend.FindExecutable("xclip");
    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) && xclip is not null)
    {
        using var x11 = new CommandClipboardBackend(xclip, xclip, false, null);
        var started = Stopwatch.StartNew();
        Assert.Success(await x11.SetTextAsync("x11 transcript", ClipboardHistoryPrivacyPolicy.Disabled,
            CancellationToken.None));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), $"xclip took {started.Elapsed}.");
        var pasted = await ExternalProcessRunner.RunAsync(xclip, ["-selection", "clipboard", "-out"], null,
            CancellationToken.None);
        Assert.Equal("x11 transcript", System.Text.Encoding.UTF8.GetString(pasted.Output));
    }
}

static async Task NativeWaylandRestore()
{
    var owner = new FakeNativeClipboardOwner();
    using var backend = new CommandClipboardBackend("/bin/true", "/bin/true", true, owner);
    var snapshot = new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["text/plain;charset=utf-8"] = "text"u8.ToArray(),
        ["text/html"] = "<b>text</b>"u8.ToArray(),
        ["image/png"] = [0x89, 0x50, 0x00, 0x4e, 0x47],
    });
    Assert.Success(await backend.RestoreAsync(snapshot, CancellationToken.None));
    Assert.True(backend.GetCapabilities().PreservesAllClipboardFormats);
    // Every captured format, plus the four plain-text targets it lacked (#3341).
    Assert.Equal(7, owner.Owned!.Formats.Count);
    foreach (var format in new[] { "text/plain;charset=utf-8", "text/plain", "UTF8_STRING", "STRING", "TEXT" })
        Assert.SequenceEqual("text"u8.ToArray(), owner.Owned.Formats[format]);
    Assert.SequenceEqual(snapshot.Formats["text/html"], owner.Owned.Formats["text/html"]);
    Assert.SequenceEqual(snapshot.Formats["image/png"], owner.Owned.Formats["image/png"]);
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        await backend.RestoreAsync(snapshot, cancelled.Token));
}

// #3341: the second dictation used to leave text/plain and text/plain;charset=utf-8 offered but empty.
static async Task HyprlandRepeatedDictationsKeepUserText()
{
    string[] all = ["text/plain", "text/plain;charset=utf-8", "TEXT", "STRING", "UTF8_STRING"];
    foreach (var policy in new[] { ClipboardHistoryPrivacyPolicy.BestEffort, ClipboardHistoryPrivacyPolicy.Disabled })
    foreach (var offered in new[] { all, ["text/plain;charset=utf-8"], ["text/plain"] })
    {
        using var desktop = new FakeHyprlandClipboard();
        using var service = NewInjection(desktop.Backend, new FakeUInput(true), targets: new FakeTargetService());
        service.SetClipboardHistoryPrivacyPolicy(policy);
        desktop.UserCopy(offered.ToDictionary(format => format, _ => "MINE-A \u00e9"u8.ToArray()));
        for (var round = 1; round <= 4; round++)
        {
            await DictateAsync(service, $"transcript {round}");
            Assert.Equal($"transcript {round}", await desktop.PasteTextAsync("text/plain"));
            Assert.Success(await service.RestoreClipboardImmediatelyAsync());
            foreach (var format in new[] { "text/plain", "text/plain;charset=utf-8", "STRING" })
                Assert.Equal("MINE-A \u00e9", await desktop.PasteTextAsync(format));
        }
    }
}

static async Task HyprlandRepeatedDictationsKeepRichContent()
{
    using var desktop = new FakeHyprlandClipboard();
    using var service = NewInjection(desktop.Backend, new FakeUInput(true), targets: new FakeTargetService());
    service.SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy.BestEffort);
    byte[] html = "<b>MINE</b>"u8.ToArray(), png = [0x89, 0x50, 0x00, 0x0a, 0xff];
    foreach (var withText in new[] { true, false })
    {
        var copy = new Dictionary<string, byte[]> { ["text/html"] = html, ["image/png"] = png };
        if (withText) copy["text/plain"] = "MINE"u8.ToArray();
        desktop.UserCopy(copy);
        for (var round = 1; round <= 3; round++)
        {
            await DictateAsync(service, $"transcript {round}");
            Assert.Success(await service.RestoreClipboardImmediatelyAsync());
            Assert.SequenceEqual(html, await desktop.PasteAsync("text/html"));
            Assert.SequenceEqual(png, await desktop.PasteAsync("image/png"));
            Assert.Equal(withText ? "MINE" : "", await desktop.PasteTextAsync("text/plain"));
            // Content with no plain text gains none.
            if (!withText) Assert.Equal(2, desktop.OfferedCount);
        }
    }
}

static async Task HyprlandUserCopyStays()
{
    using var desktop = new FakeHyprlandClipboard();
    using var service = NewInjection(desktop.Backend, new FakeUInput(true), targets: new FakeTargetService());
    service.SetClipboardHistoryPrivacyPolicy(ClipboardHistoryPrivacyPolicy.BestEffort);
    desktop.UserCopy(new() { ["text/plain"] = "MINE-A"u8.ToArray() });
    // The same words are still a copy the user made (#1590) when a type our own write always fills,
    // or never has, is empty; so is a copy that is empty as a whole.
    foreach (var copy in new Dictionary<string, byte[]>[]
    {
        new() { ["text/plain"] = "transcript 1"u8.ToArray(), ["text/html"] = [] },
        new() { ["text/plain"] = "transcript 1"u8.ToArray(), ["text/plain;charset=utf-8"] = [] },
        new() { ["text/plain;charset=utf-8"] = "transcript 1"u8.ToArray(), ["text/plain"] = [] },
        new() { ["text/plain"] = [], ["text/plain;charset=utf-8"] = [] },
    })
    {
        desktop.UserCopy(new() { ["text/plain"] = "MINE-A"u8.ToArray() });
        await DictateAsync(service, "transcript 1");
        desktop.UserCopy(copy);
        Assert.Success(await service.RestoreClipboardImmediatelyAsync());
        Assert.Equal(copy.Count, desktop.OfferedCount);
        foreach (var (format, value) in copy) Assert.SequenceEqual(value, await desktop.PasteAsync(format));
    }
}

static async Task HyprlandEmptyTextFilledFromOtherText()
{
    using var desktop = new FakeHyprlandClipboard();
    // The state an earlier version left behind: both MIME types empty, only STRING with the text.
    desktop.UserCopy(new()
    {
        ["text/plain"] = [], ["text/plain;charset=utf-8"] = [], ["STRING"] = "MINE-A"u8.ToArray(), ["x-app/marker"] = [],
    });
    var captured = await desktop.Backend.CaptureAsync(CancellationToken.None);
    Assert.Success(await desktop.Backend.RestoreAsync(captured.Value!, CancellationToken.None));
    foreach (var format in new[] { "text/plain", "text/plain;charset=utf-8", "STRING" })
        Assert.Equal("MINE-A", await desktop.PasteTextAsync(format));
    // An empty type that is not plain text is still offered, and still empty.
    Assert.Equal(6, desktop.OfferedCount);
    Assert.Equal(0, (await desktop.PasteAsync("x-app/marker")).Length);

    // Latin-1 bytes are not UTF-8, so they are not offered as such.
    desktop.UserCopy(new() { ["STRING"] = [0xe9] });
    captured = await desktop.Backend.CaptureAsync(CancellationToken.None);
    Assert.Success(await desktop.Backend.RestoreAsync(captured.Value!, CancellationToken.None));
    Assert.Equal(1, desktop.OfferedCount);
}

static async Task HyprlandEmptyCopyIsRestored()
{
    using var desktop = new FakeHyprlandClipboard();
    using var service = NewInjection(desktop.Backend, new FakeUInput(true), targets: new FakeTargetService());
    foreach (var policy in new[] { ClipboardHistoryPrivacyPolicy.BestEffort, ClipboardHistoryPrivacyPolicy.Disabled })
    foreach (var html in new byte[]?[] { null, "<b>MINE</b>"u8.ToArray() })
    {
        service.SetClipboardHistoryPrivacyPolicy(policy);
        var copy = new Dictionary<string, byte[]> { ["text/plain"] = [], ["text/plain;charset=utf-8"] = [] };
        if (html is not null) copy["text/html"] = html;
        desktop.UserCopy(copy);
        for (var round = 1; round <= 3; round++)
        {
            await DictateAsync(service, $"transcript {round}");
            Assert.Equal($"transcript {round}", await desktop.PasteTextAsync("text/plain"));
            Assert.Success(await service.RestoreClipboardImmediatelyAsync());
            Assert.Equal(copy.Count, desktop.OfferedCount);
            foreach (var (format, value) in copy) Assert.SequenceEqual(value, await desktop.PasteAsync(format));
        }
    }
}

static async Task ClipboardSnapshotBound()
{
    var owner = new FakeNativeClipboardOwner();
    using var backend = new CommandClipboardBackend("/bin/true", "/bin/true", true, owner);
    var snapshot = new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        { ["application/octet-stream"] = new byte[32 * 1024 * 1024 + 1] });
    var result = await backend.RestoreAsync(snapshot, CancellationToken.None);
    Assert.True(result.IsFailure && result.Error!.Code == "clipboard_snapshot_too_large");
    Assert.True(owner.Owned is null);
}

static async Task NativeX11Restore()
{
    var owner = new FakeNativeClipboardOwner();
    using var backend = new CommandClipboardBackend("/bin/true", "/bin/true", false, owner);
    var snapshot = new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["text/plain"] = "text"u8.ToArray(),
        ["image/png"] = [1, 2, 3],
    });
    Assert.Success(await backend.RestoreAsync(snapshot, CancellationToken.None));
    Assert.True(backend.GetCapabilities().PreservesAllClipboardFormats);
    Assert.Equal(2, owner.Owned!.Formats.Count);
    Assert.SequenceEqual([1, 2, 3], owner.Owned.Formats["image/png"]);
}

static async Task NativeX11RoundTrip()
{
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))) return;
    var xclip = CommandClipboardBackend.FindExecutable("xclip");
    if (xclip is null) return;
    var owner = new NativeX11ClipboardOwner(allowXWayland:
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase));
    try
    {
        Assert.True(owner.IsAvailable);
        var snapshot = new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["text/plain"] = "native-text"u8.ToArray(),
            ["text/html"] = "<b>native</b>"u8.ToArray(),
            ["image/png"] = [0x89, 0x50, 0x4e, 0x47, 0x00, 0xff],
        });
        Assert.Success(await owner.OwnAsync(snapshot, CancellationToken.None));
        var targets = await ExternalProcessRunner.RunAsync(xclip,
            ["-selection", "clipboard", "-target", "TARGETS", "-out"], null, CancellationToken.None);
        var targetNames = System.Text.Encoding.UTF8.GetString(targets.Output);
        Assert.True(targetNames.Contains("text/plain", StringComparison.Ordinal));
        Assert.True(targetNames.Contains("text/html", StringComparison.Ordinal));
        Assert.True(targetNames.Contains("image/png", StringComparison.Ordinal));
        var image = await ExternalProcessRunner.RunAsync(xclip,
            ["-selection", "clipboard", "-target", "image/png", "-out"], null, CancellationToken.None);
        Assert.SequenceEqual(snapshot.Formats["image/png"], image.Output);

        Assert.Success(await owner.OwnAsync(new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            { ["text/plain"] = "replacement"u8.ToArray() }), CancellationToken.None));
        targets = await ExternalProcessRunner.RunAsync(xclip,
            ["-selection", "clipboard", "-target", "TARGETS", "-out"], null, CancellationToken.None);
        targetNames = System.Text.Encoding.UTF8.GetString(targets.Output);
        Assert.True(targetNames.Contains("text/plain", StringComparison.Ordinal)
            && !targetNames.Contains("image/png", StringComparison.Ordinal));
    }
    finally { owner.Dispose(); }
    owner.Dispose();
}

static async Task NativeX11IdleSleeps()
{
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))) return;
    using var owner = new NativeX11ClipboardOwner(allowXWayland:
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase));
    Assert.True(owner.IsAvailable);
    // Own the clipboard, as the app does after a paste, then leave it idle.
    Assert.Success(await owner.OwnAsync(new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        { ["text/plain"] = "idle"u8.ToArray() }), CancellationToken.None));
    await Task.Delay(200);
    // Linux truncates a thread name to 15 bytes in /proc.
    var tasks = Directory.GetDirectories("/proc/self/task")
        .Where(task => File.ReadAllText(Path.Combine(task, "comm")).Trim() == "HyperWhisper X1")
        .ToArray();
    Assert.True(tasks.Length > 0, "The X11 clipboard thread was not found in /proc/self/task.");
    static long Switches(string[] tasks) => tasks.Sum(task => File.ReadLines(Path.Combine(task, "status"))
        .Where(line => line.StartsWith("voluntary_ctxt_switches:", StringComparison.Ordinal))
        .Select(line => long.Parse(line.Split(':')[1].Trim()))
        .FirstOrDefault());
    var before = Switches(tasks);
    await Task.Delay(1000);
    var wakeups = Switches(tasks) - before;
    // The old loop woke every 10 ms, about 100 times in this second.
    Assert.True(wakeups <= 5, $"The idle X11 clipboard thread woke {wakeups} times in 1 s.");
}

static async Task XWaylandRoundTrip()
{
    var required = string.Equals(Environment.GetEnvironmentVariable("HW_REQUIRE_XWAYLAND_CLIPBOARD_BRIDGE"), "1", StringComparison.Ordinal);
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
    {
        if (required) throw new InvalidOperationException("WAYLAND_DISPLAY is required for the XWayland clipboard bridge gate.");
        return;
    }
    var wlPaste = CommandClipboardBackend.FindExecutable("wl-paste");
    var wlCopy = CommandClipboardBackend.FindExecutable("wl-copy");
    if (wlPaste is null || wlCopy is null || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
    {
        if (required) throw new InvalidOperationException("DISPLAY, wl-copy, and wl-paste are required for the XWayland clipboard bridge gate.");
        return;
    }
    using var sourceOwner = new NativeX11ClipboardOwner(allowXWayland: true);
    using var restoreOwner = new NativeX11ClipboardOwner(allowXWayland: true);
    if (!sourceOwner.IsAvailable || !restoreOwner.IsAvailable)
    {
        if (required) throw new InvalidOperationException("The native XWayland clipboard owner is unavailable.");
        return;
    }
    using var backend = new CommandClipboardBackend(wlCopy, wlPaste, true, restoreOwner);
    var snapshot = new ClipboardSnapshot(new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["text/plain;charset=utf-8"] = "wayland text"u8.ToArray(),
        ["text/html"] = "<p>wayland <b>html</b></p>"u8.ToArray(),
        ["image/png"] = [0x89, 0x50, 0x4e, 0x47, 0x00, 0xff, 0x01],
    });
    Assert.Success(await sourceOwner.OwnAsync(snapshot, CancellationToken.None));
    var captured = await backend.CaptureAsync(CancellationToken.None);
    if (!captured.IsSuccess || captured.Value is null)
    {
        if (required) throw new InvalidOperationException(
            $"The compositor did not bridge the XWayland selection to wl-paste: {captured.Error?.Code}: {captured.Error?.Message}");
        return;
    }
    foreach (var pair in snapshot.Formats)
        Assert.SequenceEqual(pair.Value, captured.Value!.Formats[pair.Key]);
    Assert.Success(await backend.SetTextAsync("temporary transcript", ClipboardHistoryPrivacyPolicy.Disabled,
        CancellationToken.None));
    Assert.Success(await backend.RestoreAsync(captured.Value!, CancellationToken.None));
    foreach (var pair in snapshot.Formats)
    {
        var read = await ExternalProcessRunner.RunAsync(wlPaste, ["--type", pair.Key], null,
            CancellationToken.None, maximumOutputBytes: pair.Value.Length + 1);
        Assert.Equal(0, read.ExitCode);
        Assert.SequenceEqual(pair.Value, read.Output);
    }
}

static async Task ExternalHelperTimeout()
{
    await Assert.ThrowsAsync<TimeoutException>(async () =>
        await ExternalProcessRunner.RunAsync("/bin/sh", ["-c", "sleep 30"], null,
            CancellationToken.None, TimeSpan.FromMilliseconds(50)));
}

static async Task ExternalHelperDiscardedOutputTimeout()
{
    var started = Stopwatch.StartNew();
    await Assert.ThrowsAsync<TimeoutException>(async () =>
        await ExternalProcessRunner.RunAsync("/bin/sh", ["-c", "sleep 30"], "input"u8.ToArray(),
            CancellationToken.None, TimeSpan.FromMilliseconds(50), discardOutput: true));
    Assert.True(started.Elapsed < TimeSpan.FromSeconds(2));
}

static async Task ExternalHelperOutputBound()
{
    var started = Stopwatch.StartNew();
    await Assert.ThrowsAsync<InvalidDataException>(async () =>
        await ExternalProcessRunner.RunAsync("/usr/bin/head", ["-c", "1048576", "/dev/zero"], null,
            CancellationToken.None, maximumOutputBytes: 16));
    Assert.True(started.Elapsed < TimeSpan.FromSeconds(2));
}

static async Task X11ApplicationContext()
{
    var runner = new FakeDesktopCommandRunner(
        new ExternalProcessResult(0, "_NET_ACTIVE_WINDOW(WINDOW): window id # 0x420001\n"u8.ToArray()),
        new ExternalProcessResult(0, """
_NET_WM_PID(CARDINAL) = 999999
_NET_WM_NAME(UTF8_STRING) = "Document - Editor"
WM_CLASS(STRING) = "editor", "Code"
"""u8.ToArray()));
    using var provider = new LinuxApplicationContextProvider(runner, "/usr/bin/xprop", null, false);
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("Code", result.Value!.ProcessName);
    Assert.Equal("Document - Editor", result.Value.WindowTitle);
    Assert.Equal("-root,_NET_ACTIVE_WINDOW", string.Join(',', runner.Calls[0].Arguments));
    Assert.Equal("-id,0x420001,_NET_WM_PID,_NET_WM_NAME,WM_NAME,WM_CLASS", string.Join(',', runner.Calls[1].Arguments));
}

static async Task WaylandApplicationContext()
{
    var app = Convert.ToBase64String("Writer"u8);
    var title = Convert.ToBase64String("Draft"u8);
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
        System.Text.Encoding.UTF8.GetBytes($"CONTEXT|999999|{app}|{title}|ACTIVE||||\n")));
    using var provider = new LinuxApplicationContextProvider(runner, null, "/usr/bin/python3", true);
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("Writer", result.Value!.ProcessName);
    Assert.Equal("Draft", result.Value.WindowTitle);
    Assert.Equal("-c", runner.Calls[0].Arguments[0]);
}

static async Task GnomeWaylandApplicationContext()
{
    var app = Convert.ToBase64String("Browser"u8);
    var title = Convert.ToBase64String("Private tab title"u8);
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
        System.Text.Encoding.UTF8.GetBytes($"('CONTEXT|999999|{app}|{title}',)\n")));
    using var provider = new LinuxApplicationContextProvider(runner, null, "/usr/bin/python3", true,
        gdbus: "/usr/bin/gdbus", desktop: "GNOME");
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("Browser", result.Value!.ProcessName);
    Assert.Equal("Private tab title", result.Value.WindowTitle);
    Assert.Equal("gnome-companion-dbus+atspi", provider.GetCapabilities().Backend);
    Assert.True(runner.Calls[0].Arguments.Contains(LinuxApplicationContextProvider.GnomeBusName));
}

static async Task KdeWaylandApplicationContext()
{
    var app = Convert.ToBase64String("Konsole"u8);
    var title = Convert.ToBase64String("Shell"u8);
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
        System.Text.Encoding.UTF8.GetBytes($"('CONTEXT|999999|{app}|{title}',)\n")));
    using var provider = new LinuxApplicationContextProvider(runner, null, "/usr/bin/python3", true,
        gdbus: "/usr/bin/gdbus", desktop: "KDE");
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("Konsole", result.Value!.ProcessName);
    Assert.Equal("kde-kwin-dbus+atspi", provider.GetCapabilities().Backend);
    Assert.True(runner.Calls[0].Arguments.Contains(LinuxApplicationContextProvider.KdeBusName));
}

// Linux shipped no classifier until issue #279, so every snapshot carried the
// `other` default and the Sensitive screen-OCR gate in the shared prompt builder
// could never fire. The rules live in hw-catalog and are proved by
// shared-conformance/app-type-vectors.json; what is asserted here is that this
// provider actually asks.
static async Task ApplicationContextIsClassified()
{
    var app = Convert.ToBase64String("KeePassXC"u8);
    var title = Convert.ToBase64String("Passwords - KeePassXC"u8);
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
        System.Text.Encoding.UTF8.GetBytes($"CONTEXT|999999|{app}|{title}|ACTIVE||||\n")));
    using var provider = new LinuxApplicationContextProvider(runner, null, "/usr/bin/python3", true);
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("sensitive", result.Value!.AppType);
    Assert.Equal("strong", result.Value.AppTypeConfidence);
    Assert.Equal("processName", result.Value.AppTypeSource);
    Assert.Equal("Sensitive", result.Value.Category);
    Assert.Equal("text", result.Value.TextFormat);
}

static async Task ApplicationContextClassificationDefaults()
{
    var app = Convert.ToBase64String("some-unknown-binary"u8);
    var title = Convert.ToBase64String("Untitled"u8);
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
        System.Text.Encoding.UTF8.GetBytes($"CONTEXT|999999|{app}|{title}|ACTIVE||||\n")));
    using var provider = new LinuxApplicationContextProvider(runner, null, "/usr/bin/python3", true);
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("other", result.Value!.AppType);
    Assert.Equal("unknown", result.Value.AppTypeConfidence);
    Assert.Equal("default", result.Value.AppTypeSource);
}

static async Task WaylandCompanionFallback()
{
    var app = Convert.ToBase64String("Writer"u8);
    var title = Convert.ToBase64String("Fallback"u8);
    var runner = new FakeDesktopCommandRunner(
        new ExternalProcessResult(1, []),
        new ExternalProcessResult(0, System.Text.Encoding.UTF8.GetBytes($"CONTEXT|999999|{app}|{title}|ACTIVE||||\n")));
    using var provider = new LinuxApplicationContextProvider(runner, null, "/usr/bin/python3", true,
        gdbus: "/usr/bin/gdbus", desktop: "GNOME");
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.Equal("Writer", result.Value!.ProcessName);
    Assert.Equal(2, runner.Calls.Count);
    Assert.Equal("-c", runner.Calls[1].Arguments[0]);
}

static async Task WaylandContextUnsupported()
{
    using var provider = new LinuxApplicationContextProvider(new FakeDesktopCommandRunner(), null, null, true);
    Assert.Equal(LinuxDesktopCapabilityState.Unsupported, provider.GetCapabilities().State);
    var result = await provider.GatherAsync();
    Assert.True(result.IsFailure);
    Assert.Equal("active_app_unsupported", result.Error!.Code);
}

static async Task ApplicationContextTimeout()
{
    var runner = new FakeDesktopCommandRunner(new TimeoutException("simulated"));
    using var provider = new LinuxApplicationContextProvider(runner, "/usr/bin/xprop", null, false);
    var result = await provider.GatherAsync();
    Assert.True(result.IsFailure);
    Assert.Equal("active_app_timeout", result.Error!.Code);
}

static Task OcrPrivateCleanup() => WithTemporaryDirectoryAsync(async directory =>
{
    var capture = new FakeCaptureHook([1, 2, 3, 4]);
    var runner = new FakeDesktopCommandRunner(
        new ExternalProcessResult(0, "List of available languages in \"/usr/share/\" (3):\ndeu\neng\nosd\n"u8.ToArray()),
        new ExternalProcessResult(0, "recognized private text"u8.ToArray()),
        new ExternalProcessResult(0, "more"u8.ToArray()));
    var service = new LinuxScreenOcrService(capture, runner, new FakeAppPaths(directory), "/usr/bin/tesseract");
    var result = await service.CaptureAndRecognizeAsync(10);
    Assert.True(result.IsSuccess);
    Assert.Equal("recognized", result.Value);
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, capture.ModeDuringCapture);
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, capture.DirectoryModeDuringCapture);
    Assert.Equal(0, Directory.GetFiles(directory).Length);
    Assert.Equal(0, Directory.GetDirectories(directory).Length);
    Assert.Equal("--list-langs", runner.Calls[0].Arguments[0]);
    Assert.Equal("stdout,-l,eng", string.Join(',', runner.Calls[1].Arguments.Skip(1)));
    Assert.True(Path.IsPathFullyQualified(runner.Calls[1].Arguments[0]));
    // The installed languages are read once.
    await service.CaptureAndRecognizeAsync(10, ["de-DE"]);
    Assert.Equal("stdout,-l,deu+eng", string.Join(',', runner.Calls[2].Arguments.Skip(1)));
});

static Task OcrCaptureFailureCleanup() => WithTemporaryDirectoryAsync(async directory =>
{
    var capture = new FakeCaptureHook([]) { Failure = PlatformResult.Failure("capture_failed", "test") };
    var service = new LinuxScreenOcrService(capture, new FakeDesktopCommandRunner(),
        new FakeAppPaths(directory), "/usr/bin/tesseract");
    var result = await service.CaptureAndRecognizeAsync();
    Assert.True(result.IsFailure);
    Assert.Equal(0, Directory.GetFiles(directory).Length);
    Assert.Equal(0, Directory.GetDirectories(directory).Length);
});

static Task OcrCancellationCleanup() => WithTemporaryDirectoryAsync(async directory =>
{
    var capture = new FakeCaptureHook([1]) { Cancel = true };
    var service = new LinuxScreenOcrService(capture, new FakeDesktopCommandRunner(),
        new FakeAppPaths(directory), "/usr/bin/tesseract");
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        await service.CaptureAndRecognizeAsync(cancellationToken: cancellation.Token));
    Assert.Equal(0, Directory.GetFiles(directory).Length);
    Assert.Equal(0, Directory.GetDirectories(directory).Length);
});

static Task OcrPortalCapability()
{
    var capture = new FakeCaptureHook([1]) { UsesPortal = true };
    var service = new LinuxScreenOcrService(capture, new FakeDesktopCommandRunner(),
        new FakeAppPaths("/tmp/not-used"), "/usr/bin/tesseract");
    var capability = service.GetCapabilities();
    Assert.True(capability.UsesDesktopPortal);
    Assert.True(capability.CaptureAvailable);
    return Task.CompletedTask;
}

static async Task PortalScreenshotOutcomes()
{
    foreach (var test in new[]
    {
        (Outcome: "SUCCESS", Error: (string?)null),
        (Outcome: "CANCELLED", Error: "screen_capture_cancelled"),
        (Outcome: "DENIED", Error: "screen_capture_denied"),
        (Outcome: "UNAVAILABLE", Error: "screen_capture_unavailable"),
        (Outcome: "TIMEOUT", Error: "screen_capture_timeout"),
        (Outcome: "INVALID", Error: "screen_capture_failed"),
    })
    {
        var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
            System.Text.Encoding.UTF8.GetBytes(test.Outcome + "\n")));
        var hook = new PortalScreenshotCaptureHook(runner, "/usr/bin/python3", true);
        var result = await hook.CaptureScreenAsync("/tmp/private-capture-test.png");
        Assert.Equal(test.Error, result.Error?.Code);
        Assert.True(hook.GetCapabilities().UsesDesktopPortal);
        Assert.Equal("-c", runner.Calls[0].Arguments[0]);
        Assert.Equal("/tmp/private-capture-test.png", runner.Calls[0].Arguments[2]);
    }
}

static async Task PortalScreenshotCancellation()
{
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var hook = new PortalScreenshotCaptureHook(new FakeDesktopCommandRunner(), "/usr/bin/python3", true);
    await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        await hook.CaptureScreenAsync("/tmp/not-created", cancellation.Token));
    var unavailable = new PortalScreenshotCaptureHook(new FakeDesktopCommandRunner(), null, false);
    var result = await unavailable.CaptureScreenAsync("/tmp/not-created");
    Assert.Equal("screen_capture_unsupported", result.Error!.Code);
}

static async Task WaylandApplicationContextIntegration()
{
    if (Environment.GetEnvironmentVariable("HYPERWHISPER_WAYLAND_CONTEXT_INTEGRATION") != "1") return;
    using var provider = new LinuxApplicationContextProvider();
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.True(!string.IsNullOrWhiteSpace(result.Value!.ProcessName));
}

static Task PortalScreenshotIntegration() => WithTemporaryDirectoryAsync(async directory =>
{
    if (Environment.GetEnvironmentVariable("HYPERWHISPER_PORTAL_INTEGRATION") != "1") return;
    var python = CommandClipboardBackend.FindExecutable("python3");
    Assert.True(python is not null);
    var destination = Path.Combine(directory, "portal.png");
    using (new FileStream(destination, new FileStreamOptions
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
    })) { }
    var hook = new PortalScreenshotCaptureHook(new DesktopCommandRunner(), python, true);
    var result = await hook.CaptureScreenAsync(destination);
    Assert.True(result.IsSuccess);
    Assert.True(new FileInfo(destination).Length > 0);
});

static async Task X11ApplicationContextIntegration()
{
    if (Environment.GetEnvironmentVariable("HYPERWHISPER_X11_INTEGRATION") != "1") return;
    using var provider = new LinuxApplicationContextProvider();
    var result = await provider.GatherAsync();
    Assert.True(result.IsSuccess && result.Value is not null);
    Assert.True(result.Value!.WindowTitle.Contains("HyperWhisper Context Test", StringComparison.Ordinal));
}

static Task RuntimeLocatorVariants() => WithTemporaryDirectory(directory =>
{
    var whisper = Path.Combine(directory, "runtimes", "vulkan", "linux-x64", "libwhisper.so");
    var whisperCpu = Path.Combine(directory, "runtimes", "linux-x64", "libwhisper.so");
    var llama = Path.Combine(directory, "runtimes", "linux-x64", "native", "cuda12", "libllama.so");
    var parakeet = Path.Combine(directory, "parakeet-engine", "parakeet-engine");
    Directory.CreateDirectory(Path.GetDirectoryName(whisper)!); File.WriteAllBytes(whisper, [1]);
    Directory.CreateDirectory(Path.GetDirectoryName(whisperCpu)!); File.WriteAllBytes(whisperCpu, [1]);
    Directory.CreateDirectory(Path.GetDirectoryName(llama)!); File.WriteAllBytes(llama, [1]);
    Directory.CreateDirectory(Path.GetDirectoryName(parakeet)!); File.WriteAllBytes(parakeet, [1]);
    File.SetUnixFileMode(parakeet, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var locator = new LinuxNativeRuntimeLocator(directory, System.Runtime.InteropServices.Architecture.X64);
    Assert.True(locator.FindLibrary("whisper", NativeComputeBackend.Vulkan).IsSuccess);
    Assert.True(locator.FindLibrary("whisper", NativeComputeBackend.Cpu).IsSuccess);
    Assert.True(locator.FindLibrary("llama", NativeComputeBackend.Cuda).IsSuccess);
    Assert.True(locator.FindExecutable("parakeet").IsSuccess);
    Assert.True(locator.Capabilities.ComputeBackends.Contains(NativeComputeBackend.Cuda));
});

// Issue #1002: the main .deb ships no runtimes/cuda12/linux-x64 (Whisper) and no
// runtimes/linux-x64/native/cuda12 (LLama); hyperwhisper-cuda adds them at those
// paths. Without them a CUDA choice falls back and names the package.
static Task CudaChoiceFallsBackWithoutCudaPackage() => WithTemporaryDirectory(directory =>
{
    static void Touch(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, [1]); }
    // The main package's layout: CPU and Vulkan for both engines, no CUDA tree.
    Touch(Path.Combine(directory, "runtimes", "linux-x64", "libwhisper.so"));
    Touch(Path.Combine(directory, "runtimes", "vulkan", "linux-x64", "libwhisper.so"));
    foreach (var isa in new[] { "noavx", "avx", "avx2", "avx512" })
        Touch(Path.Combine(directory, "runtimes", "linux-x64", "native", isa, "libllama.so"));
    Touch(Path.Combine(directory, "runtimes", "linux-x64", "native", "vulkan", "libllama.so"));
    Assert.True(!Directory.Exists(Path.Combine(directory, "runtimes", "cuda12")));

    var withoutCuda = new LinuxNativeRuntimeLocator(directory, System.Runtime.InteropServices.Architecture.X64);
    Assert.True(!withoutCuda.Capabilities.ComputeBackends.Contains(NativeComputeBackend.Cuda));
    Assert.True(withoutCuda.FindLibrary("whisper", NativeComputeBackend.Cuda).IsFailure);
    Assert.True(withoutCuda.FindLibrary("llama", NativeComputeBackend.Cuda).IsFailure);

    // CUDA falls back to the packaged Vulkan backend, and says which package to install.
    foreach (var component in new[] { "whisper", "llama" })
    {
        var choice = LinuxCudaPackage.Choose(withoutCuda, component, NativeComputeBackend.Cuda, allowCpuFallback: true);
        Assert.Equal(new LinuxComputeBackendChoice(NativeComputeBackend.Vulkan, true, false), choice);
        Assert.True(choice.Notice?.Contains("install the hyperwhisper-cuda package", StringComparison.Ordinal) == true);
    }
    // No usable Vulkan: CPU, when CPU fallback is allowed.
    Assert.Equal(new LinuxComputeBackendChoice(NativeComputeBackend.Cpu, true, false),
        LinuxCudaPackage.Choose(withoutCuda, "llama", NativeComputeBackend.Cuda, allowCpuFallback: true, vulkanUsable: false));
    // Strict mode with nothing to fall back to: unavailable with the install hint, never a crash.
    var strict = LinuxCudaPackage.Choose(withoutCuda, "llama", NativeComputeBackend.Cuda, allowCpuFallback: false, vulkanUsable: false);
    Assert.True(strict.Unavailable && strict.CudaPackageMissing);
    Assert.True(LinuxCudaPackage.MissingFailure.Contains("hyperwhisper-cuda", StringComparison.Ordinal));
    // A non-CUDA choice is never touched.
    Assert.Equal(new LinuxComputeBackendChoice(NativeComputeBackend.Vulkan, false, false),
        LinuxCudaPackage.Choose(withoutCuda, "whisper", NativeComputeBackend.Vulkan, allowCpuFallback: false));
    Assert.Equal(null, LinuxCudaPackage.Choose(withoutCuda, "whisper", NativeComputeBackend.Cpu, true).Notice);

    // Installing hyperwhisper-cuda adds exactly these two trees; CUDA is then used as chosen.
    Touch(Path.Combine(directory, "runtimes", "cuda12", "linux-x64", "libwhisper.so"));
    Touch(Path.Combine(directory, "runtimes", "linux-x64", "native", "cuda12", "libllama.so"));
    var withCuda = new LinuxNativeRuntimeLocator(directory, System.Runtime.InteropServices.Architecture.X64);
    Assert.True(withCuda.Capabilities.ComputeBackends.Contains(NativeComputeBackend.Cuda));
    Assert.True(withCuda.FindLibrary("whisper", NativeComputeBackend.Cuda).Value?.EndsWith(
        "runtimes/cuda12/linux-x64/libwhisper.so", StringComparison.Ordinal) == true);
    Assert.True(withCuda.FindLibrary("llama", NativeComputeBackend.Cuda).Value?.EndsWith(
        "runtimes/linux-x64/native/cuda12/libllama.so", StringComparison.Ordinal) == true);
    foreach (var component in new[] { "whisper", "llama" })
        Assert.Equal(new LinuxComputeBackendChoice(NativeComputeBackend.Cuda, false, false),
            LinuxCudaPackage.Choose(withCuda, component, NativeComputeBackend.Cuda, allowCpuFallback: false));
});

static Task RuntimeLocatorPublishedOutput()
{
    var output = Path.GetFullPath("app/linux/HyperWhisper.Linux/bin/Release/net10.0");
    if (!Directory.Exists(output)) return Task.CompletedTask;
    var locator = new LinuxNativeRuntimeLocator(output, System.Runtime.InteropServices.Architecture.X64);
    var cpu = locator.FindLibrary("whisper", NativeComputeBackend.Cpu);
    var vulkan = locator.FindLibrary("whisper", NativeComputeBackend.Vulkan);
    Assert.True(cpu.IsSuccess && cpu.Value?.EndsWith("runtimes/linux-x64/libwhisper.so", StringComparison.Ordinal) == true);
    Assert.True(vulkan.IsSuccess && vulkan.Value?.EndsWith("runtimes/vulkan/linux-x64/libwhisper.so", StringComparison.Ordinal) == true);
    return Task.CompletedTask;
}

static async Task ChildProcessLiteralArgv()
{
    var launcher = new LinuxChildProcessLauncher();
    var started = launcher.Start(new ChildProcessStartRequest
    {
        ExecutablePath = "/usr/bin/printf", Arguments = ["%s", "$(touch /tmp/should-not-exist)"], RedirectStandardOutput = true,
    });
    Assert.True(started.IsSuccess);
    await using var child = started.Value!;
    var text = await new StreamReader(child.StandardOutput!).ReadToEndAsync();
    Assert.Equal(0, await child.WaitForExitAsync());
    Assert.Equal("$(touch /tmp/should-not-exist)", text);
}

static async Task ChildProcessTermination()
{
    var started = new LinuxChildProcessLauncher().Start(new ChildProcessStartRequest
    { ExecutablePath = "/bin/sh", Arguments = ["-c", "sleep 30 & wait"] });
    Assert.True(started.IsSuccess);
    await using var child = started.Value!;
    await child.TerminateAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert.True(child.HasExited);
}

static Task GpuRejectsSoftwareRenderer()
{
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0,
        "deviceName = llvmpipe (LLVM 20)\ndeviceType = PHYSICAL_DEVICE_TYPE_CPU\n"u8.ToArray()));
    var provider = new LinuxGpuInfoProvider(runner, "/usr/bin/vulkaninfo", null);
    var result = provider.GetBestGpu();
    Assert.True(result.IsSuccess && result.Value is null);
    Assert.True(provider.GetCapabilities().SoftwareRendererDetected);
    return Task.CompletedTask;
}

static Task GpuCudaEvidence()
{
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0, "NVIDIA RTX Test, 8192\n"u8.ToArray()));
    var provider = new LinuxGpuInfoProvider(runner, null, "/usr/bin/nvidia-smi");
    var result = provider.GetBestGpu();
    var gpu = result.Value;
    Assert.True(result.IsSuccess && gpu is not null && gpu.SupportsCuda);
    Assert.Equal(8192L * 1024 * 1024, gpu!.DedicatedMemoryBytes);
    Assert.True(!gpu.SupportsVulkan);
    return Task.CompletedTask;
}

static Task HostGpuEvidence()
{
    var provider = new LinuxGpuInfoProvider();
    var result = provider.GetBestGpu();
    if (result.IsSuccess && provider.GetCapabilities().SoftwareRendererDetected) Assert.True(result.Value is null);
    if (result.IsSuccess && result.Value is not null)
        Assert.True(result.Value.SupportsCuda || result.Value.SupportsVulkan);
    return Task.CompletedTask;
}

// The first two rows are MEASURED. They were taken on 2026-09-15 from a live pulseaudio 16.1 server
// (`pulseaudio --start`, then `module-null-sink` and `module-null-source`), by running
// `pactl --format=json list sources`, and are copied verbatim except that keys this parser never
// reads — volume, latency, channel_map, flags, formats, owner_module — were dropped for width. They
// are the whole point of #627: a source carries NO `monitor_of_sink` key at all, which is why the
// documented field alone matched nothing; a monitor carries BOTH surviving markers at once
// (`monitor_source` naming its sink, and `device.class: "monitor"`); and a real source carries
// `monitor_source: ""` with `device.class: "abstract"` — NOT "sound", so no clause may require that.
//
// Every other row is SYNTHETIC: shapes this parser tolerates, not shapes pactl 16.1 was observed to
// emit. They exist so each clause of `IsMonitor` is proved by a row no other clause matches, and so
// each empty form a server might report (`monitor_of_sink: null`, `monitor_source: ""`, the key
// absent) is proved not to drop a real source. Keep them one-marker-per-row for that reason. If a
// later measurement contradicts one, trust the measurement and replace the row.
static string MeasuredPulseSources()
{
    return """
    [{"index":1,"state":"SUSPENDED","name":"VirtualSpeaker.monitor","description":"Monitor of Null_Output",
      "driver":"module-null-sink.c","monitor_source":"VirtualSpeaker","properties":{
      "device.description":"Monitor of Null_Output","device.class":"monitor",
      "device.icon_name":"audio-input-microphone"},"ports":[],"active_port":null},
     {"index":2,"state":"IDLE","name":"VirtualMic","description":"Null Input",
      "driver":"module-null-source.c","monitor_source":"","properties":{
      "device.description":"Null Input","device.class":"abstract",
      "device.icon_name":"audio-input-microphone"},"ports":[],"active_port":null},
     {"index":3,"name":"monitor.by_number","description":"Monitor of Legacy Sink","monitor_of_sink":2},
     {"index":4,"name":"monitor.by_name","description":"Monitor of Named Sink","monitor_of_sink":"2"},
     {"index":5,"name":"monitor.by_source","description":"Monitor of VirtualSpeaker","monitor_source":"speaker"},
     {"index":6,"name":"monitor.by_class","description":"Monitor of Built-in Audio","properties":{"device.class":"monitor"}},
     {"index":7,"name":"mic.null_sink","description":"Server Capture","monitor_of_sink":null},
     {"index":8,"name":"mic.empty_source","description":"Virtual microphone","monitor_source":"","properties":{"device.class":"sound"}},
     {"index":9,"name":"mic.no_markers","description":"Built-in Audio Analog Stereo"}]
    """;
}

// The source JSON is a parameter, not a baked-in constant: the state #627 newly makes reachable is a
// box with no offerable source at all, and that cannot be reached by varying the default-source name.
static PlatformResult<IReadOnlyList<AudioInputDevice>> EnumeratePulseInputs(string json, string defaultSource)
{
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0, System.Text.Encoding.UTF8.GetBytes(json)),
        new ExternalProcessResult(0, System.Text.Encoding.UTF8.GetBytes(defaultSource + "\n")));
    using var service = new PulseAudioInputDeviceService(runner, "/usr/bin/pactl");
    return service.GetAvailableDevices();
}

// Encodes the whole outcome in one string so a regression names itself: `Success([])` and
// `Failure("pulse_devices_failed")` are different states that a bare count assertion cannot tell
// apart, and the blanket catch in GetAvailableDevices turns any throw into the latter.
static string DescribePulseInputs(PlatformResult<IReadOnlyList<AudioInputDevice>> result) =>
    result.IsFailure
        ? $"failure:{result.Error!.Code}"
        : $"success:{string.Join('|', result.Value!.Select(device => $"{device.Id}:{device.IsDefault}"))}";

// Each assertion below is whole-outcome: one string carries the success/failure state, every
// surviving id IN ORDER, and every default flag. The id half is the only proof that every monitor was
// dropped AND that no real source was; the flag half pins the FALSE entries, so flagging every device
// default cannot pass.
static Task PulseInputEnumeration()
{
    Assert.Equal(
        "success:VirtualMic:False|mic.null_sink:False|mic.empty_source:True|mic.no_markers:False",
        DescribePulseInputs(EnumeratePulseInputs(MeasuredPulseSources(), "mic.empty_source")));
    return Task.CompletedTask;
}

static Task PulseInputDefaultIsMonitor()
{
    // Not hypothetical: on the pulseaudio 16.1 server measured above, `pactl set-default-source
    // VirtualSpeaker.monitor` is accepted and `pactl get-default-source` then prints that monitor.
    // The filter drops it, so the first offerable microphone carries the flag instead and the tray
    // and the workflow cannot disagree about which device is in use.
    Assert.Equal(
        "success:VirtualMic:True|mic.null_sink:False|mic.empty_source:False|mic.no_markers:False",
        DescribePulseInputs(EnumeratePulseInputs(MeasuredPulseSources(), "VirtualSpeaker.monitor")));
    return Task.CompletedTask;
}

// A box whose only pactl sources are sink monitors — a headless or loopback machine, and the state the
// #627 filter newly makes reachable, since before it every monitor was offered as a microphone. The
// enumeration must report an EMPTY SUCCESS: the promotion step must not reach for values[0], because
// the blanket catch in GetAvailableDevices would turn the IndexOutOfRangeException into
// `pulse_devices_failed` and the picker would show a stale error instead of an honest empty list.
// Nothing here can record: LinuxRecordingInputDeviceGate refuses both kinds with no device selected.
static Task PulseInputAllMonitorsIsEmptySuccess()
{
    // The first row is the measured pulseaudio 16.1 monitor from MeasuredPulseSources; the second is
    // synthetic, so the empty list is reached through more than one clause of the filter.
    const string json = """
    [{"index":1,"state":"SUSPENDED","name":"VirtualSpeaker.monitor","description":"Monitor of Null_Output",
      "driver":"module-null-sink.c","monitor_source":"VirtualSpeaker","properties":{
      "device.description":"Monitor of Null_Output","device.class":"monitor",
      "device.icon_name":"audio-input-microphone"},"ports":[],"active_port":null},
     {"index":2,"name":"monitor.by_number","description":"Monitor of Legacy Sink","monitor_of_sink":2}]
    """;
    Assert.Equal("success:", DescribePulseInputs(EnumeratePulseInputs(json, "VirtualSpeaker.monitor")));
    return Task.CompletedTask;
}

static Task PulseDeviceChangeIsNotReentrant()
{
    var runner = PactlRunner((OneMic(), "mic.one"), (TwoMics(), "mic.one"));
    using var service = new PulseAudioInputDeviceService(runner, "/usr/bin/pactl");
    var warmup = service.GetAvailableDevices();
    var raises = 0;
    // TranscriptionWorkflow.OnDevicesChanged calls RefreshDevices, which calls GetAvailableDevices
    // synchronously on this thread.
    service.DevicesChanged += (_, _) => { raises++; service.GetAvailableDevices(); };
    var changed = service.GetAvailableDevices();
    Assert.True(warmup.IsSuccess);
    Assert.True(changed.IsSuccess);
    Assert.Equal(1, raises);
    Assert.Equal(4, runner.Calls.Count);
    Assert.Equal(2, changed.Value!.Count);
    return Task.CompletedTask;
}

static Task PulseNestedRefreshReusesTheEnumeratedList()
{
    var runner = PactlRunner((OneMic(), "mic.one"), (TwoMics(), "mic.one"));
    using var service = new PulseAudioInputDeviceService(runner, "/usr/bin/pactl");
    var warmup = service.GetAvailableDevices();
    // Only two rounds are queued, so a nested refresh that shelled out to pactl again would drain the
    // queue and come back a Failure: an IsSuccess nested result proves it was served from memory.
    PlatformResult<IReadOnlyList<AudioInputDevice>>? nested = null;
    var callsBeforeNested = 0;
    service.DevicesChanged += (_, _) => { callsBeforeNested = runner.Calls.Count; nested = service.GetAvailableDevices(); };
    var outer = service.GetAvailableDevices();
    Assert.True(warmup.IsSuccess);
    Assert.True(outer.IsSuccess);
    Assert.True(nested is not null && nested.IsSuccess);
    Assert.Equal(callsBeforeNested, runner.Calls.Count);
    Assert.True(ReferenceEquals(outer.Value, nested!.Value));
    Assert.Equal(2, nested.Value!.Count);
    return Task.CompletedTask;
}

static Task PulseDeviceFlapCannotRecurse()
{
    // Issue #621's real shape: the device set never settles, so comparing each enumeration against a
    // predecessor key never reaches a fixed point. Nothing in the production code caps the depth if the
    // guard fails — the only backstop is this queue, which runs dry after 128 rounds and lets
    // FakeDesktopCommandRunner throw into the blanket catch in GetAvailableDevices. So a regression
    // reports the depth it reached instead of overflowing the harness stack.
    // MEASURED BASELINES, each with only this file's production counterpart reverted and the three
    // assertions below collapsed into one so all three numbers are reported at once:
    //   origin/main (raise, THEN publish the key)     -> deepest=127 raises=127 calls=257
    //   860dd79c    (publish, then compare the key to
    //                its immediate predecessor)       -> deepest=127 raises=127 calls=257
    // Both headline assertions below are therefore load-bearing against BOTH baselines. They were NOT
    // under the alternating device set this test used to queue: against main that version reported
    // deepest=1 raises=1 and failed on the pactl count alone. See UnsettledRounds for why.
    var runner = PactlRunner(UnsettledRounds(128));
    using var service = new PulseAudioInputDeviceService(runner, "/usr/bin/pactl");
    var warmup = service.GetAvailableDevices();
    var raises = 0;
    var depth = 0;
    var deepest = 0;
    service.DevicesChanged += (_, _) =>
    {
        raises++;
        depth++;
        if (depth > deepest) deepest = depth;
        service.GetAvailableDevices();
        depth--;
    };
    var changed = service.GetAvailableDevices();
    Assert.True(warmup.IsSuccess);
    Assert.True(changed.IsSuccess);
    Assert.Equal(1, deepest);
    Assert.Equal(1, raises);
    Assert.Equal(4, runner.Calls.Count);
    return Task.CompletedTask;
}

static Task PulseRefreshAfterARaiseStillEnumerates()
{
    // The guard must be a guard and not a latch. Every other re-entrancy test here ends the moment the
    // outer call returns, so all of them still pass with the `finally` that disarms the slot deleted —
    // and in production that leak would arm the Avalonia UI thread's slot FOREVER, so every later
    // refresh would be handed the list captured at the first device change and plugging a microphone in
    // would never update the list again. This test is the one that calls the SAME service again on the
    // SAME thread after a raise has completed, and demands a real re-enumeration.
    var runner = PactlRunner(UnsettledRounds(3));
    using var service = new PulseAudioInputDeviceService(runner, "/usr/bin/pactl");
    var warmup = service.GetAvailableDevices();
    var raises = 0;
    service.DevicesChanged += (_, _) => { raises++; service.GetAvailableDevices(); };
    var changed = service.GetAvailableDevices();
    // The raise has now unwound. A third device set is waiting; the service must go and see it.
    var later = service.GetAvailableDevices();
    Assert.True(warmup.IsSuccess);
    Assert.True(changed.IsSuccess);
    Assert.True(later.IsSuccess);
    Assert.Equal(1, warmup.Value!.Count);
    Assert.Equal(2, changed.Value!.Count);
    Assert.Equal(3, later.Value!.Count);
    Assert.True(!ReferenceEquals(changed.Value, later.Value));
    // Three real enumerations, two pactl calls each, and nothing extra from either nested refresh.
    Assert.Equal(6, runner.Calls.Count);
    // The third set is a change too, so the disarmed service is still able to notify about it.
    Assert.Equal(2, raises);
    return Task.CompletedTask;
}

static Task PulseGuardStaysArmedWhileASecondServiceRaises()
{
    // Two services, one thread, handlers pointing at each other: A -> B -> A. The guard slot is per
    // INSTANCE, so A's slot is still armed while B publishes and A's re-entry is served from it. A
    // process-wide slot that only saves and restores cannot do this: B's publication would displace A's
    // for the duration of B's raise, A would enumerate again, raise again, and the chain would have no
    // depth cap. 64 flapping rounds per service cap a regression instead of overflowing the harness.
    var firstRunner = PactlRunner(UnsettledRounds(64));
    var secondRunner = PactlRunner(UnsettledRounds(64));
    using var first = new PulseAudioInputDeviceService(firstRunner, "/usr/bin/pactl");
    using var second = new PulseAudioInputDeviceService(secondRunner, "/usr/bin/pactl");
    Assert.True(first.GetAvailableDevices().IsSuccess);
    Assert.True(second.GetAvailableDevices().IsSuccess);
    var depth = 0;
    var deepest = 0;
    first.DevicesChanged += (_, _) => { depth++; deepest = Math.Max(deepest, depth); second.GetAvailableDevices(); depth--; };
    second.DevicesChanged += (_, _) => { depth++; deepest = Math.Max(deepest, depth); first.GetAvailableDevices(); depth--; };
    var changed = first.GetAvailableDevices();
    Assert.True(changed.IsSuccess);
    // A raises (depth 1), B enumerates and raises (depth 2), B's handler re-enters A and is served from
    // A's still-armed slot without a pactl call. Two rounds each: the warm-up and one enumeration.
    Assert.Equal(2, deepest);
    Assert.Equal(4, firstRunner.Calls.Count);
    Assert.Equal(4, secondRunner.Calls.Count);
    return Task.CompletedTask;
}

static async Task StreamingAudioCapture()
{
    var source = new FakeStreamingAudioSource(new MemoryStream([1, 0, 2, 0]));
    using var capture = new PulseStreamingAudioCapture(new FakeStreamingAudioSourceFactory(source));
    var chunk = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    capture.AudioChunkAvailable += (_, _) => throw new InvalidOperationException("subscriber");
    capture.AudioChunkAvailable += (_, value) => chunk.TrySetResult(value);
    capture.CaptureStopped += (_, _) => stopped.TrySetResult();
    Assert.Success(capture.Start(new AudioRecordingOptions("default")));
    Assert.SequenceEqual([1, 0, 2, 0], (await chunk.Task.WaitAsync(TimeSpan.FromSeconds(2))).ToArray());
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.True(capture.Duration > TimeSpan.Zero);
}

static Task StreamingParecLatencyArguments()
{
    // #1015: with no latency flag PulseAudio gives parec a 2 s fragment, so live audio arrived in 2 s bursts.
    IReadOnlyList<string> ArgumentsFor(string? parec, string? pwRecord, bool lowLatency)
    {
        var launcher = new RecordingChildProcessLauncher();
        new ChildProcessStreamingAudioSourceFactory(launcher, parec, pwRecord, lowLatency).Open(new AudioRecordingOptions("mic"));
        return launcher.Requests.Single().Arguments;
    }
    Assert.Equal("--raw --format=s16le --rate=16000 --channels=1 --latency-msec=20 --device=mic",
        string.Join(' ', ArgumentsFor("/usr/bin/parec", null, lowLatency: true)));
    Assert.True(!ArgumentsFor("/usr/bin/parec", null, lowLatency: false).Any(argument => argument.StartsWith("--latency")));
    Assert.True(!ArgumentsFor(null, "/usr/bin/pw-record", lowLatency: true).Any(argument => argument.StartsWith("--latency")));
    return Task.CompletedTask;
}

static Task StreamingPwRecordRawArguments()
{
    // #1278: pw-record 0.3.65 (Debian 12) has no --raw, prints its usage and exits, so live audio was silent.
    string ArgumentsFor(Func<string, bool>? hasRaw)
    {
        var launcher = new RecordingChildProcessLauncher();
        new ChildProcessStreamingAudioSourceFactory(launcher, null, "/usr/bin/pw-record", true, hasRaw).Open(new AudioRecordingOptions("mic"));
        return string.Join(' ', launcher.Requests.Single().Arguments);
    }
    Assert.Equal("--raw --format s16 --rate 16000 --channels 1 --target=mic -", ArgumentsFor(_ => true));
    Assert.Equal("--format s16 --rate 16000 --channels 1 --target=mic -", ArgumentsFor(_ => false));
    var directory = Directory.CreateTempSubdirectory("hw-pwrecord-");
    try
    {
        string Script(string name, string body)
        {
            var path = Path.Combine(directory.FullName, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
        Assert.True(!ChildProcessStreamingAudioSourceFactory.PwRecordHasRaw(Script("old", "echo '      --format   Sample format'")));
        Assert.True(ChildProcessStreamingAudioSourceFactory.PwRecordHasRaw(Script("new", "echo '  -a, --raw   RAW mode'")));
        Assert.True(ChildProcessStreamingAudioSourceFactory.PwRecordHasRaw(Path.Combine(directory.FullName, "absent")));
    }
    finally { directory.Delete(true); }
    return Task.CompletedTask;
}

static async Task StreamingAudioGroupsHundredMillisecondChunks()
{
    // #1015: the live controller buffers 128 chunks, so a chunk per pipe read shrank the connect-time buffer.
    var pcm = Enumerable.Range(0, 8000).Select(index => (byte)index).ToArray();
    using var capture = new PulseStreamingAudioCapture(new FakeStreamingAudioSourceFactory(new FakeStreamingAudioSource(new MemoryStream(pcm))));
    var chunks = new List<byte[]>();
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    capture.AudioChunkAvailable += (_, value) => chunks.Add(value.ToArray());
    capture.CaptureStopped += (_, _) => stopped.TrySetResult();
    Assert.Success(capture.Start(new AudioRecordingOptions("default")));
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal("3200,3200,1600", string.Join(',', chunks.Select(chunk => chunk.Length)));
    Assert.SequenceEqual(pcm, chunks.SelectMany(chunk => chunk).ToArray());
    Assert.Equal(4800, PulseStreamingAudioCapture.ChunkBytes(new WaveFormat(24000, 16, 1)));
}

static async Task StreamingAudioLevelSurvivesClipping()
{
    // Math.Abs(short.MinValue) throws; a clipped microphone used to end live capture.
    var pcm = Enumerable.Repeat(new byte[] { 0x00, 0x80 }, 3200).SelectMany(sample => sample).ToArray();
    using var capture = new PulseStreamingAudioCapture(new FakeStreamingAudioSourceFactory(new FakeStreamingAudioSource(new MemoryStream(pcm))));
    var chunks = 0; var levels = new List<float>(); PlatformError? error = null;
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    capture.AudioChunkAvailable += (_, _) => chunks++;
    capture.AudioLevelChanged += (_, level) => levels.Add(level);
    var peaks = new List<double>();
    capture.BlockPeakDbfs += (_, peak) => peaks.Add(peak);
    capture.CaptureStopped += (_, value) => { error = value; stopped.TrySetResult(); };
    Assert.Success(capture.Start(new AudioRecordingOptions("default")));
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.True(error is null);
    Assert.Equal(2, chunks);
    Assert.True(levels.Count == 2 && levels.All(level => level == 1f));
    // #2411: a clipped chunk peaks at exactly 0 dBFS, once per chunk.
    Assert.True(peaks.Count == 2 && peaks.All(peak => peak == 0));
}

static async Task StreamingAudioBlockedStop()
{
    var stream = new BlockingAudioStream();
    var source = new FakeStreamingAudioSource(stream);
    using var capture = new PulseStreamingAudioCapture(new FakeStreamingAudioSourceFactory(source));
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    capture.CaptureStopped += (_, _) => stopped.TrySetResult();
    Assert.Success(capture.Start(new AudioRecordingOptions("default")));
    await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    capture.Stop();
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.True(!capture.IsCapturing);
    Assert.Equal(1, source.TerminateCalls);
}

static Task PrivateCredentialFallback() => WithTemporaryDirectory(directory =>
{
    var backend = new PrivateFileCredentialBackend(new LinuxPrivateFileService(), directory);
    var store = new LinuxCredentialStore(backend, new("private-file-0600", false, true));
    Assert.Success(store.Write("service", "account", [4, 5, 6]));
    Assert.SequenceEqual([4, 5, 6], store.Read("service", "account").Value!);
    var file = Directory.GetFiles(directory).Single();
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    Assert.True(!Path.GetFileName(file).Contains("service", StringComparison.Ordinal));
    Assert.Success(store.Delete("service", "account"));
});

static Task SecretServiceArgvPrivacy()
{
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0, []));
    var backend = new SecretToolCredentialBackend(runner, "/usr/bin/secret-tool");
    Assert.Success(backend.Write("resource", "account", "private-value"u8));
    Assert.True(!string.Join(' ', runner.Calls[0].Arguments).Contains("private-value", StringComparison.Ordinal));
    Assert.True(runner.Calls[0].Input is { Length: > 0 });
    return Task.CompletedTask;
}

// secret-tool lookup exits 1 both for "no item matches" and for an error. A D-Bus failure prints the
// reason on stderr; a locked keyring whose unlock prompt is dismissed or cannot show is as silent as a
// miss, so a silent exit 1 is "nothing stored" only when `search` (which never prompts) lists nothing.
// An error read as "nothing stored" let a rollback delete a key that exists (#2300).
static Task SecretServiceLookupFailure()
{
    byte[] silent = [];
    var runner = new FakeDesktopCommandRunner(
        new ExternalProcessResult(1, [], silent), new ExternalProcessResult(0, []),
        new ExternalProcessResult(1, [], silent),
        new ExternalProcessResult(0, "[/1]\nlabel = HyperWhisper\n"u8.ToArray()),
        new ExternalProcessResult(1, [], silent),
        new ExternalProcessResult(1, [], "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY\n"u8.ToArray()),
        new ExternalProcessResult(1, [], "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY\n"u8.ToArray()),
        new ExternalProcessResult(1, []),
        new ExternalProcessResult(2, [], silent),
        new ExternalProcessResult(0, "hyperwhisper-bytes-v1:AQID\n"u8.ToArray(), silent));
    var backend = new SecretToolCredentialBackend(runner, "/usr/bin/secret-tool");
    var missing = backend.Read("resource", "account");
    Assert.True(missing.IsSuccess && missing.Value is null, "a silent exit 1 with nothing listed is no stored credential");
    Assert.Equal("search resource resource account account", string.Join(' ', runner.Calls[1].Arguments));
    foreach (var because in new[] { "a locked item that search still lists", "a search that failed", "an error on stderr",
                 "a runner that could not read stderr", "an exit code other than 1" })
    {
        var failed = backend.Read("resource", "account");
        Assert.True(failed.IsFailure && failed.Error!.Code == "credential.read_failed", $"{because} must fail the read");
    }
    var stored = backend.Read("resource", "account");
    Assert.True(stored.IsSuccess);
    Assert.SequenceEqual([1, 2, 3], stored.Value!);
    Assert.Equal("lookup", runner.Calls[0].Arguments[0]);
    Assert.Equal(10, runner.Calls.Count);
    return Task.CompletedTask;
}

static async Task ExternalProcessCapturesErrorOnlyWhenAsked()
{
    string[] script = ["-c", "printf out; printf 'lookup failed\\n' >&2; exit 1"];
    var captured = await ExternalProcessRunner.RunAsync("/bin/sh", script, null, CancellationToken.None, captureError: true);
    Assert.Equal(1, captured.ExitCode);
    Assert.SequenceEqual("out"u8.ToArray(), captured.Output);
    Assert.SequenceEqual("lookup failed\n"u8.ToArray(), captured.Error!);
    var silent = await ExternalProcessRunner.RunAsync("/bin/sh", ["-c", "exit 1"], null, CancellationToken.None, captureError: true);
    Assert.True(silent.Error is { Length: 0 }, "a silent helper must report an empty stderr, not null");
    var plain = await ExternalProcessRunner.RunAsync("/bin/sh", script, null, CancellationToken.None);
    Assert.True(plain.Error is null, "stderr must stay unread unless the caller asks for it");
    Assert.SequenceEqual("out"u8.ToArray(), plain.Output);
    // A helper that floods stderr is drained to the end (it never blocks on a full pipe) and kept capped.
    var flood = await ExternalProcessRunner.RunAsync("/bin/sh", ["-c", "head -c 200000 /dev/zero >&2; printf done"], null,
        CancellationToken.None, captureError: true);
    Assert.Equal(ExternalProcessRunner.MaximumErrorBytes, flood.Error!.Length);
    Assert.SequenceEqual("done"u8.ToArray(), flood.Output);
    var real = new DesktopCommandRunner();
    var viaRunner = await real.RunCapturingErrorAsync("/bin/sh", script, null, CancellationToken.None, TimeSpan.FromSeconds(5));
    Assert.SequenceEqual("lookup failed\n"u8.ToArray(), viaRunner.Error!);
}

static Task SingleInstanceSocket() => WithTemporaryDirectoryAsync(async directory =>
{
    using var primary = new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory));
    using var secondary = new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory));
    Assert.True(primary.TryAcquire().Value);
    Assert.True(!secondary.TryAcquire().Value);
    var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    primary.ActivationRequested += (_, _) => activated.TrySetResult();
    Assert.Success(secondary.SignalExistingInstance());
    await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
    secondary.Dispose();
    Assert.True(File.Exists(primary.SocketPath));
});

// #1334: TryAcquire was check-then-act. Two launches that both found a stale instance.sock could
// both fail Bind, both fail to connect, both delete the file and both bind. Each round leaves a
// dead socket file behind, then releases two guards on one profile at the same moment.
static Task SingleInstanceStaleSocketRace() => WithTemporaryDirectoryAsync(directory =>
{
    string socketPath;
    using (var probe = new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory))) socketPath = probe.SocketPath;
    for (var round = 0; round < 200; round++)
    {
        // A crashed instance leaves its socket file with nobody listening. .NET unlinks a socket
        // file when the Socket is disposed, so bind elsewhere and move the file into place first.
        var bound = Path.Combine(directory, "bound.sock");
        using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            stale.Bind(new UnixDomainSocketEndPoint(bound));
            stale.Listen(1);
            File.Move(bound, socketPath);
        }
        Assert.True(File.Exists(socketPath), "the dead socket file must survive its socket");
        var guards = new[] { new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory)), new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory)) };
        var results = new bool[guards.Length];
        try
        {
            using var start = new Barrier(guards.Length);
            var threads = guards.Select((guard, i) => new Thread(() => { start.SignalAndWait(); results[i] = guard.TryAcquire() is { IsSuccess: true, Value: true }; })).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            var acquired = results.Count(value => value);
            Assert.True(acquired == 1, $"round {round}: exactly one guard must acquire, {acquired} did");
        }
        finally
        {
            // Losers first: a loser that (wrongly) believes it owns the socket would delete the
            // winner's file on dispose, and the next round must start from a fresh stale file.
            foreach (var i in Enumerable.Range(0, guards.Length).OrderBy(i => results[i])) guards[i].Dispose();
        }
        if (File.Exists(socketPath)) File.Delete(socketPath);
    }
    return Task.CompletedTask;
});

// #1334: the socket lives under XDG_RUNTIME_DIR, the database under XDG_STATE_HOME. Two launches
// with different runtime dirs must still exclude each other, because they share hyperwhisper.db,
// and the loser must still reach the owner's window.
static Task SingleInstanceKeyedByDatabaseDirectory() => WithTemporaryDirectoryAsync(async directory =>
{
    var state = Path.Combine(directory, "state");
    using var first = new LinuxSingleInstanceCoordinator(new SplitAppPaths(state, Path.Combine(directory, "run-a")));
    using var second = new LinuxSingleInstanceCoordinator(new SplitAppPaths(state, Path.Combine(directory, "run-b")));
    Assert.True(first.TryAcquire() is { IsSuccess: true, Value: true }, "the first launch owns the profile");
    Assert.True(second.TryAcquire() is { IsSuccess: true, Value: false }, "a second launch on the same database must not acquire");
    var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    first.ActivationRequested += (_, _) => activated.TrySetResult();
    Assert.Success(second.SignalExistingInstance());
    await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));

    // A different database on the SAME runtime dir is a different instance, while the first runs.
    using var other = new LinuxSingleInstanceCoordinator(new SplitAppPaths(Path.Combine(directory, "other-state"), Path.Combine(directory, "run-a")));
    Assert.True(other.TryAcquire() is { IsSuccess: true, Value: true }, "a different database is a different instance");
    Assert.True(other.SocketPath != first.SocketPath && File.Exists(first.SocketPath), "each database keeps its own socket");

    first.Release();
    Assert.True(second.TryAcquire() is { IsSuccess: true, Value: true }, "the guard frees when its owner releases");
});

// #1334: a build from before the lock listens on instance.sock and takes no lock. A new build on
// the same runtime dir must defer to it and raise its window, not open the database beside it.
static Task SingleInstanceDefersToPreLockBuild() => WithTemporaryDirectoryAsync(async directory =>
{
    using var legacy = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    legacy.Bind(new UnixDomainSocketEndPoint(Path.Combine(directory, "instance.sock")));
    legacy.Listen(4);
    using var guard = new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory));
    Assert.True(guard.TryAcquire() is { IsSuccess: true, Value: false }, "a live pre-lock instance wins");
    Assert.Success(guard.SignalExistingInstance());
    // The first connection is TryAcquire's own liveness probe, which sends nothing; the old build's
    // listener skips it the same way.
    var signalled = false;
    for (var connection = 0; connection < 2 && !signalled; connection++)
    {
        using var client = await legacy.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(2));
        signalled = await client.ReceiveAsync(new byte[1], SocketFlags.None) == 1;
    }
    Assert.True(signalled, "the activation byte reached the pre-lock build");
    // Deferring must give the lock back: once the old build is gone, the next launch owns the profile.
    legacy.Close();
    using var next = new LinuxSingleInstanceCoordinator(new FakeAppPaths(directory));
    Assert.True(next.TryAcquire() is { IsSuccess: true, Value: true }, "the lock was given back on deferral");
});

// GNOME, KDE and every XDG session read only $XDG_CONFIG_HOME/autostart/ (#2023). The entry was
// written under the app's own config folder, and this test passed because its fake paths had no
// hyperwhisper segment. Build the paths the real way so the two folders differ.
static Task XdgAutostart() => WithTemporaryDirectory(directory =>
{
    var configHome = Path.Combine(directory, "config");
    var paths = new LinuxAppPaths(
        new FakeEnvironment(directory, new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = configHome }),
        new FakeUser(1));
    Assert.Equal(configHome, paths.XdgConfigHome);
    var service = new LinuxAutostartService(paths.XdgConfigHome, paths.ConfigDirectory, "/bin/true", new LinuxPrivateFileService());
    var path = Path.Combine(configHome, "autostart", "hyperwhisper.desktop");
    var legacy = Path.Combine(configHome, "hyperwhisper", "autostart", "hyperwhisper.desktop");
    Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
    File.WriteAllText(legacy, "[Desktop Entry]\nX-GNOME-Autostart-enabled=true\n");
    Assert.Success(service.Enable());
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    Assert.True(!File.Exists(legacy));
    Assert.True(service.IsEnabled().Value);
    File.WriteAllText(legacy, "[Desktop Entry]\nX-GNOME-Autostart-enabled=true\n");
    Assert.Success(service.Disable());
    Assert.True(!File.Exists(path));
    Assert.True(!File.Exists(legacy));
    Assert.True(!service.IsEnabled().Value);
    // An entry the desktop's own startup tool made (a copy of the .deb launcher) survives the
    // Disable that startup runs while the switch is off.
    File.WriteAllText(path, "[Desktop Entry]\nType=Application\nExec=/usr/bin/hyperwhisper\nX-GNOME-Autostart-enabled=true\n");
    Assert.Success(service.Disable());
    Assert.True(File.Exists(path));
    Assert.Equal("/usr/bin/hyperwhisper", LinuxAutostartService.LaunchPath("/usr/lib/hyperwhisper/HyperWhisper", _ => true));
    Assert.Equal("/usr/lib/hyperwhisper/HyperWhisper", LinuxAutostartService.LaunchPath("/usr/lib/hyperwhisper/HyperWhisper", _ => false));
    Assert.Equal("/opt/hw/HyperWhisper", LinuxAutostartService.LaunchPath("/opt/hw/HyperWhisper", _ => true));
});

static Task PushToTalkPrivacy()
{
    var shortcuts = new FakeGlobalShortcutService(); var scheduler = new FakePushToTalkScheduler();
    using var monitor = new LinuxPushToTalkMonitor(shortcuts, scheduler);
    var pressed = 0; var released = 0;
    monitor.Pressed += (_, _) => pressed++; monitor.Released += (_, _) => released++;
    monitor.Configure(new PushToTalkConfiguration(PushToTalkMode.Modifier, ModifierSide.LeftAlt));
    Assert.Success(monitor.Start());
    Assert.Equal("push-to-talk", shortcuts.Registered!.Name);
    Assert.Equal("LeftAlt", shortcuts.Registered.Shortcut.Key.Value);
    shortcuts.Emit("unrelated", true); shortcuts.Emit("push-to-talk", true);
    scheduler.Advance(TimeSpan.FromMilliseconds(249)); Assert.Equal(0, pressed);
    scheduler.Advance(TimeSpan.FromMilliseconds(1)); shortcuts.Emit("push-to-talk", false);
    scheduler.Advance(TimeSpan.FromMilliseconds(100));
    Assert.Equal(1, pressed); Assert.Equal(1, released);
    return Task.CompletedTask;
}

static Task PushToTalkDoubleLock()
{
    var shortcuts = new FakeGlobalShortcutService(); var scheduler = new FakePushToTalkScheduler();
    using var monitor = new LinuxPushToTalkMonitor(shortcuts, scheduler);
    var pressed = 0; var released = 0; monitor.Pressed += (_, _) => pressed++; monitor.Released += (_, _) => released++;
    monitor.Configure(new PushToTalkConfiguration(PushToTalkMode.Modifier, DoublePressLock: true)); Assert.Success(monitor.Start());
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(100));
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false);
    Assert.Equal(1, pressed); Assert.Equal(0, released);
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false);
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false);
    Assert.Equal(0, released); // ignored during the two-second post-lock bounce window
    scheduler.Advance(TimeSpan.FromMilliseconds(2000));
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false);
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false);
    Assert.Equal(1, released);
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false);
    scheduler.Advance(TimeSpan.FromMilliseconds(100)); scheduler.Advance(TimeSpan.FromMilliseconds(1500));
    Assert.Equal(2, pressed); Assert.Equal(2, released);
    return Task.CompletedTask;
}

static Task PushToTalkHoldDebounce()
{
    var shortcuts = new FakeGlobalShortcutService(); var scheduler = new FakePushToTalkScheduler();
    using var monitor = new LinuxPushToTalkMonitor(shortcuts, scheduler);
    var pressed = 0; var released = 0; monitor.Pressed += (_, _) => pressed++; monitor.Released += (_, _) => released++;
    monitor.Configure(new PushToTalkConfiguration(PushToTalkMode.Modifier)); Assert.Success(monitor.Start());
    shortcuts.Emit("push-to-talk", true); scheduler.Advance(TimeSpan.FromMilliseconds(250)); Assert.Equal(1, pressed);
    shortcuts.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(50));
    shortcuts.Emit("push-to-talk", true); scheduler.Advance(TimeSpan.FromMilliseconds(100)); Assert.Equal(0, released);
    shortcuts.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(100)); Assert.Equal(1, released);
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(100));
    Assert.Equal(1, pressed); Assert.Equal(1, released); // quick tap without lock is silent
    return Task.CompletedTask;
}

static Task PushToTalkSubscriberIsolation()
{
    var shortcuts = new FakeGlobalShortcutService(); var scheduler = new FakePushToTalkScheduler();
    using var monitor = new LinuxPushToTalkMonitor(shortcuts, scheduler); var reached = false;
    monitor.Pressed += (_, _) => throw new InvalidOperationException("subscriber"); monitor.Pressed += (_, _) => reached = true;
    monitor.Configure(new PushToTalkConfiguration(PushToTalkMode.Modifier)); Assert.Success(monitor.Start());
    shortcuts.Emit("push-to-talk", true); scheduler.Advance(TimeSpan.FromMilliseconds(250)); Assert.True(reached);
    return Task.CompletedTask;
}

static async Task PushToTalkInterferencePrivacy()
{
    var source = new FakeSource("keyboard", Frame(56, 1), Frame(48, 1));
    using var shortcuts = new LinuxGlobalShortcutService(new FakeSourceFactory(source), null);
    using var monitor = new LinuxPushToTalkMonitor(shortcuts);
    var interfered = 0; monitor.Interfered += (_, _) => interfered++;
    monitor.Configure(new PushToTalkConfiguration(PushToTalkMode.Modifier, ModifierSide.LeftAlt)); Assert.Success(monitor.Start());
    await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2)); Assert.Equal(1, interfered);
}

static Task PushToTalkActiveInterference()
{
    var shortcuts = new FakeGlobalShortcutService(); var scheduler = new FakePushToTalkScheduler();
    using var monitor = new LinuxPushToTalkMonitor(shortcuts, scheduler); var reached = false;
    monitor.Interfered += (_, _) => throw new InvalidOperationException("subscriber");
    monitor.Interfered += (_, _) => reached = true;
    monitor.Configure(new PushToTalkConfiguration(PushToTalkMode.Modifier, DoublePressLock: true)); Assert.Success(monitor.Start());
    shortcuts.Emit("push-to-talk", true); shortcuts.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(100));
    Assert.True(shortcuts.InterferenceArmed); shortcuts.EmitInterference(); Assert.True(reached);
    Assert.True(!shortcuts.InterferenceArmed); scheduler.Advance(TimeSpan.FromMilliseconds(1500));
    return Task.CompletedTask;
}

static Task InteractionActionRegistration()
{
    var shortcuts = new FakeInteractionShortcutService();
    var pushToTalk = new FakeInteractionPushToTalk();
    var recording = new FakeInteractionRecordingSession { Active = true };
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, pushToTalk, new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));
    Assert.Equal(
        string.Join(',', LinuxInteractionCoordinator.ToggleActionName, LinuxInteractionCoordinator.CancelActionName,
            LinuxInteractionCoordinator.ChangeModeActionName, LinuxInteractionCoordinator.SessionCancelActionName),
        string.Join(',', shortcuts.Current.Select(item => item.Name)));
    Assert.Equal(1, shortcuts.StartCalls);
    Assert.Equal(1, pushToTalk.StartCalls);

    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
    Assert.Equal(1, recording.CancelCalls);
    return Task.CompletedTask;
}

static Task InteractionActionPrivacy()
{
    var shortcuts = new FakeInteractionShortcutService();
    var recording = new FakeInteractionRecordingSession { Active = true };
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));

    var modeChanges = 0;
    coordinator.ChangeModeRequested += (_, args) => Assert.True(ReferenceEquals(args, EventArgs.Empty));
    coordinator.ChangeModeRequested += (_, _) => throw new InvalidOperationException("subscriber");
    coordinator.ChangeModeRequested += (_, _) => modeChanges++;
    shortcuts.Emit(LinuxInteractionCoordinator.ChangeModeActionName, true);
    shortcuts.Emit(LinuxInteractionCoordinator.ChangeModeActionName, true);
    Assert.Equal(1, modeChanges);
    shortcuts.Emit(LinuxInteractionCoordinator.ChangeModeActionName, false);
    shortcuts.Emit(LinuxInteractionCoordinator.ChangeModeActionName, true);
    Assert.Equal(2, modeChanges);

    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
    Assert.Equal(1, recording.CancelCalls);
    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, false);
    recording.Active = true;
    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
    Assert.Equal(2, recording.CancelCalls);

    shortcuts.EmitUnregistered("raw-key-material", new GlobalShortcut(ShortcutModifiers.Meta, new("Q")));
    Assert.Equal(2, modeChanges);
    Assert.Equal(2, recording.CancelCalls);
    return Task.CompletedTask;
}

// Rust-unification piece 13: the shared dictation coordinator sees an open session whose result is
// in flight (stopping, transcribing, a history retry) as Transcribing. Only Cancel and Change mode act
// there; a toggle, a push-to-talk release or an interference no longer queue a Stop or a Cancel.
static Task InteractionIgnoresInputWhileProcessing()
{
    var shortcuts = new FakeInteractionShortcutService();
    var pushToTalk = new FakeInteractionPushToTalk();
    var recording = new FakeInteractionRecordingSession();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, pushToTalk, new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));

    // Idle: a push-to-talk press starts a batch recording; its release stops it.
    pushToTalk.Press();
    Assert.Equal(1, recording.StartCalls);
    Assert.Equal(InteractionRecordingKind.Batch, recording.StartKinds.Single());
    pushToTalk.Release();
    Assert.Equal(1, recording.StopCalls);

    // A result in flight: toggle, release and interference do nothing; a press only resets the monitor.
    recording.Active = true;
    recording.Processing = true;
    shortcuts.Emit(LinuxInteractionCoordinator.ToggleActionName, true);
    shortcuts.Emit(LinuxInteractionCoordinator.ToggleActionName, false);
    pushToTalk.Release();
    pushToTalk.Interfere();
    var resets = pushToTalk.ResetToIdleCalls;
    pushToTalk.Press();
    Assert.Equal(resets + 1, pushToTalk.ResetToIdleCalls);
    Assert.Equal(1, recording.StartCalls);
    Assert.Equal(1, recording.StopCalls);
    Assert.Equal(0, recording.CancelRequestCalls);

    // Cancel still reaches the work in flight.
    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
    Assert.Equal(1, recording.CancelRequestCalls);
    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, false);

    // Recording again: interference cancels it, and the toggle stops it.
    recording.Processing = false;
    recording.Active = true;
    pushToTalk.Interfere();
    Assert.Equal(2, recording.CancelRequestCalls);
    recording.Active = true;
    shortcuts.Emit(LinuxInteractionCoordinator.ToggleActionName, true);
    Assert.Equal(2, recording.StopCalls);
    return Task.CompletedTask;
}

static Task InteractionFlexibleShortcutValidation()
{
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), new FakeInteractionRecordingSession(),
        new ImmediateUiDispatcher());
    var valid = InteractionConfiguration() with
    {
        ToggleShortcut = new(ShortcutModifiers.Control | ShortcutModifiers.Alt),
        ChangeModeShortcut = null,
        SessionCancelShortcut = null,
    };
    Assert.Success(coordinator.ConfigureAndStart(valid));
    var invalid = coordinator.ConfigureAndStart(valid with
    {
        ToggleShortcut = new(ShortcutModifiers.Control),
    });
    Assert.Equal("interaction.toggle-transcription_invalid", invalid.Error!.Code);
    return Task.CompletedTask;
}

static Task InteractionActionRollback()
{
    var shortcuts = new FakeInteractionShortcutService();
    var pushToTalk = new FakeInteractionPushToTalk();
    var recording = new FakeInteractionRecordingSession { Active = true };
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, pushToTalk, new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
    var original = InteractionConfiguration();
    Assert.Success(coordinator.ConfigureAndStart(original));
    var originalNames = shortcuts.Current.Select(item => item.Name).ToArray();
    var originalRegistrationCalls = shortcuts.RegistrationHistory.Count;

    var unsafeCancel = coordinator.ConfigureAndStart(original with
    {
        CancelShortcut = new(ShortcutModifiers.None, new("Escape")),
    });
    Assert.True(unsafeCancel.IsFailure);
    Assert.Equal("interaction.cancel_shortcut_unsafe", unsafeCancel.Error!.Code);
    Assert.Equal(originalRegistrationCalls, shortcuts.RegistrationHistory.Count);

    var conflicts = new[]
    {
        original with { CancelShortcut = original.ToggleShortcut },
        original with { ChangeModeShortcut = original.ToggleShortcut },
        original with { ChangeModeShortcut = original.CancelShortcut },
        original with { SessionCancelShortcut = original.ToggleShortcut },
        original with { PushToTalk = new(PushToTalkMode.CustomShortcut, CustomShortcut: original.ToggleShortcut) },
        original with { PushToTalk = new(PushToTalkMode.CustomShortcut, CustomShortcut: original.CancelShortcut) },
        original with { PushToTalk = new(PushToTalkMode.CustomShortcut, CustomShortcut: original.ChangeModeShortcut) },
    };
    foreach (var conflict in conflicts)
    {
        var result = coordinator.ConfigureAndStart(conflict);
        Assert.True(result.IsFailure);
        Assert.Equal("interaction.shortcut_conflict", result.Error!.Code);
        Assert.Equal(originalRegistrationCalls, shortcuts.RegistrationHistory.Count);
        Assert.Equal(string.Join(',', originalNames), string.Join(',', shortcuts.Current.Select(item => item.Name)));
    }

    var replacement = original with
    {
        ToggleShortcut = new(ShortcutModifiers.Control, new("F8")),
        CancelShortcut = new(ShortcutModifiers.Control, new("F9")),
        ChangeModeShortcut = new(ShortcutModifiers.Control, new("F10")),
    };
    shortcuts.FailNextName = LinuxInteractionCoordinator.ChangeModeActionName;
    Assert.True(coordinator.ConfigureAndStart(replacement).IsFailure);
    Assert.Equal(string.Join(',', originalNames), string.Join(',', shortcuts.Current.Select(item => item.Name)));
    Assert.Equal(originalRegistrationCalls + 2, shortcuts.RegistrationHistory.Count);
    shortcuts.Emit(LinuxInteractionCoordinator.CancelActionName, true);
    Assert.Equal(1, recording.CancelCalls);
    return Task.CompletedTask;
}

static async Task InteractionKeepShortcuts()
{
    var shortcuts = new FakeInteractionShortcutService();
    var pushToTalk = new FakeInteractionPushToTalk();
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, pushToTalk, injection, new FakeInteractionRecordingSession { Active = true }, new ImmediateUiDispatcher());
    var original = InteractionConfiguration() with
    {
        PushToTalk = new(PushToTalkMode.CustomShortcut, CustomShortcut: new(ShortcutModifiers.Control, new("F9"))),
    };
    Assert.Success(coordinator.ConfigureAndStart(original));
    var bindings = string.Join(',', shortcuts.Current);
    Assert.True(coordinator.ConfigureAndStart(original with { ChangeModeShortcut = original.ToggleShortcut }).IsFailure);

    coordinator.KeepShortcuts(TimeSpan.FromSeconds(3), doublePressLock: true);
    Assert.Equal(original.PushToTalk with { DoublePressLock = true }, pushToTalk.Configuration);
    Assert.Equal(1, shortcuts.RegistrationHistory.Count);
    Assert.Equal(bindings, string.Join(',', shortcuts.Current));
    await coordinator.StopRecordingAsync();
    Assert.Equal(TimeSpan.FromSeconds(3), injection.ScheduledRestoreDelays[^1]);
}

static async Task InteractionPause()
{
    var shortcuts = new FakeInteractionShortcutService();
    var pushToTalk = new FakeInteractionPushToTalk();
    var recording = new FakeInteractionRecordingSession();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, pushToTalk, new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
    var failures = new List<string>();
    coordinator.OperationFailed += (_, error) => failures.Add(error.Code);
    var original = InteractionConfiguration() with
    {
        PushToTalk = new(PushToTalkMode.CustomShortcut, CustomShortcut: new(ShortcutModifiers.Control, new("F9"))),
    };
    void Live(string expected, PushToTalkMode mode)
    {
        Assert.Equal(expected, string.Join(',', shortcuts.Current.Select(item => item.Name)));
        Assert.Equal(mode, pushToTalk.Configuration.Mode);
    }
    const string All = "toggle-transcription,cancel-transcription,change-mode";
    Assert.Success(coordinator.ConfigureAndStart(original));

    // A push-to-talk recording whose key is still down gets its release: nothing would hear it later.
    pushToTalk.Press();
    Assert.Equal(1, recording.StartCalls);
    coordinator.SetPaused(true);
    Assert.Equal(1, recording.StopCalls);
    Live("", PushToTalkMode.Disabled);

    // A recording from the button must not bring Escape or the rest back while paused.
    await coordinator.StartRecordingAsync();
    Live("", PushToTalkMode.Disabled);
    coordinator.SetPaused(false);
    Live(All + ",session-cancel-transcription", PushToTalkMode.CustomShortcut);
    coordinator.SetPaused(true);
    await coordinator.StopRecordingAsync();
    Live("", PushToTalkMode.Disabled);

    // A push-to-talk press ignored during another recording must not end that recording later.
    coordinator.SetPaused(false);
    await coordinator.StartRecordingAsync();
    var stops = recording.StopCalls;
    pushToTalk.Press();
    coordinator.SetPaused(true);
    Assert.Equal(stops, recording.StopCalls);
    await coordinator.StopRecordingAsync();
    Live("", PushToTalkMode.Disabled);

    // A chord recorded meanwhile is still refused when the desktop refuses it, and goes live on resume.
    shortcuts.FailNextName = "toggle-transcription";
    Assert.True(coordinator.ConfigureAndStart(original).IsFailure);
    Live("", PushToTalkMode.Disabled);
    var changed = new GlobalShortcut(ShortcutModifiers.Control, new("F10"));
    Assert.Success(coordinator.ConfigureAndStart(original with { ToggleShortcut = changed }));
    Live("", PushToTalkMode.Disabled);
    coordinator.SetPaused(false);
    Live(All, PushToTalkMode.CustomShortcut);
    Assert.Equal(changed, shortcuts.Current[0].Shortcut);
    Assert.Equal(0, failures.Count);

    // Another program took a chord meanwhile: say so.
    coordinator.SetPaused(true);
    shortcuts.FailNextName = "toggle-transcription";
    coordinator.SetPaused(false);
    Assert.Equal("shortcut.conflict", string.Join(',', failures));
}

static Task InteractionKeepShortcutsWhileHeld()
{
    var keys = new FakeGlobalShortcutService(); var scheduler = new FakePushToTalkScheduler();
    using var monitor = new LinuxPushToTalkMonitor(keys, scheduler);
    var pressed = 0; var released = 0;
    monitor.Pressed += (_, _) => pressed++; monitor.Released += (_, _) => released++;
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), monitor, new FakeInteractionTextInjection(),
        new FakeInteractionRecordingSession(), new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration() with
    {
        PushToTalk = new(PushToTalkMode.Modifier, ModifierSide.LeftAlt),
    }));
    keys.Emit("push-to-talk", true); scheduler.Advance(TimeSpan.FromMilliseconds(250));
    Assert.Equal(1, pressed);

    coordinator.KeepShortcuts(TimeSpan.FromSeconds(3), doublePressLock: true);
    keys.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(100));
    Assert.Equal(1, released);

    // The new lock value counts from the next press: a quick double tap now stays on.
    keys.Emit("push-to-talk", true); keys.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(100));
    keys.Emit("push-to-talk", true); keys.Emit("push-to-talk", false); scheduler.Advance(TimeSpan.FromMilliseconds(1500));
    Assert.Equal(2, pressed); Assert.Equal(1, released);
    return Task.CompletedTask;
}

static LinuxInteractionConfiguration InteractionConfiguration() => new(
    new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Shift, new("Space")),
    new PushToTalkConfiguration(PushToTalkMode.Disabled),
    TimeSpan.FromSeconds(10),
    new GlobalShortcut(ShortcutModifiers.Control, new("Escape")),
    new GlobalShortcut(ShortcutModifiers.Control | ShortcutModifiers.Shift, new("Period")));

static Task InteractionX11Rollback()
{
    var connection = new FakeX11Connection();
    using var shortcuts = new X11GlobalShortcutService(new FakeX11Factory(connection));
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(),
        new FakeInteractionRecordingSession(), new ImmediateUiDispatcher());
    var original = InteractionConfiguration();
    Assert.Success(coordinator.ConfigureAndStart(original));
    var originalGrabs = connection.Grabs.ToArray();
    Assert.True(originalGrabs.Length > 0);

    connection.FailNextGrabForKeycode = connection.Keycode(0xffc7); // F10
    var replacement = original with
    {
        ToggleShortcut = new(ShortcutModifiers.Control, new("F8")),
        CancelShortcut = new(ShortcutModifiers.Control, new("F9")),
        ChangeModeShortcut = new(ShortcutModifiers.Control, new("F10")),
    };
    var failed = coordinator.ConfigureAndStart(replacement);
    Assert.True(failed.IsFailure);
    Assert.Equal("shortcut_grab_failed", failed.Error!.Code);
    Assert.Equal(
        string.Join(',', originalGrabs.Select(value => $"{value.Keycode}:{value.Modifiers}")),
        string.Join(',', connection.Grabs.Select(value => $"{value.Keycode}:{value.Modifiers}")));
    return Task.CompletedTask;
}

static async Task<TimeSpan> RestoreDelayOfNextStop(
    LinuxInteractionCoordinator coordinator, FakeInteractionTextInjection injection)
{
    var before = injection.ScheduledRestoreDelays.Count;
    await coordinator.StartRecordingAsync();
    await coordinator.StopRecordingAsync();
    Assert.Equal(before + 1, injection.ScheduledRestoreDelays.Count);
    return injection.ScheduledRestoreDelays[^1];
}

// #3340: without keyboard access nothing starts, and recording still works from the tray.
static async Task RestoreDelayWithoutShortcuts()
{
    var shortcuts = new FakeInteractionShortcutService
    {
        StartResult = PlatformResult.Failure("shortcut_permission_denied", "denied"),
    };
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), injection,
        new FakeInteractionRecordingSession(), new ImmediateUiDispatcher());
    foreach (var seconds in new[] { 15, 30 })
    {
        Assert.True(coordinator.ConfigureAndStart(InteractionConfiguration() with
        {
            ClipboardRestoreDelay = TimeSpan.FromSeconds(seconds),
        }).IsFailure);
        Assert.Equal(TimeSpan.FromSeconds(seconds), await RestoreDelayOfNextStop(coordinator, injection));
    }

    // The window sets the delay on its own when a saved shortcut cannot even be parsed.
    coordinator.SetClipboardRestoreDelay(TimeSpan.FromSeconds(45));
    Assert.Equal(TimeSpan.FromSeconds(45), await RestoreDelayOfNextStop(coordinator, injection));
}

static async Task RestoreDelayWithoutPushToTalk()
{
    var pushToTalk = new FakeInteractionPushToTalk
    {
        StartResult = PlatformResult.Failure("push_to_talk.failed", "failed"),
    };
    var shortcuts = new FakeInteractionShortcutService();
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, pushToTalk, injection,
        new FakeInteractionRecordingSession(), new ImmediateUiDispatcher());
    Assert.True(coordinator.ConfigureAndStart(InteractionConfiguration() with
    {
        PushToTalk = new(PushToTalkMode.CustomShortcut, CustomShortcut: new(ShortcutModifiers.Control | ShortcutModifiers.Alt)),
        ClipboardRestoreDelay = TimeSpan.FromSeconds(15),
    }).IsFailure);
    Assert.Equal(PushToTalkMode.Disabled, pushToTalk.Configuration.Mode);
    Assert.True(shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.ToggleActionName));
    Assert.True(shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.ChangeModeActionName));
    Assert.Equal(TimeSpan.FromSeconds(15), await RestoreDelayOfNextStop(coordinator, injection));
}

static async Task RestoreDelayAfterRejectedConfiguration()
{
    var shortcuts = new FakeInteractionShortcutService();
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), injection,
        new FakeInteractionRecordingSession(), new ImmediateUiDispatcher());
    var original = InteractionConfiguration();
    Assert.Success(coordinator.ConfigureAndStart(original));
    Assert.Equal(original.ClipboardRestoreDelay, await RestoreDelayOfNextStop(coordinator, injection));

    // The desktop refuses a shortcut: the old shortcuts come back, the new delay stays.
    shortcuts.FailNextName = LinuxInteractionCoordinator.ToggleActionName;
    Assert.True(coordinator.ConfigureAndStart(original with
    {
        ToggleShortcut = new(ShortcutModifiers.Control, new("F8")),
        ClipboardRestoreDelay = TimeSpan.FromSeconds(20),
    }).IsFailure);
    Assert.Equal(original.ToggleShortcut!,
        shortcuts.Current.Single(item => item.Name == LinuxInteractionCoordinator.ToggleActionName).Shortcut);
    Assert.Equal(TimeSpan.FromSeconds(20), await RestoreDelayOfNextStop(coordinator, injection));

    // Two actions share a shortcut: refused before anything is registered.
    Assert.True(coordinator.ConfigureAndStart(original with
    {
        ChangeModeShortcut = original.ToggleShortcut,
        ClipboardRestoreDelay = TimeSpan.FromSeconds(25),
    }).IsFailure);
    Assert.Equal(TimeSpan.FromSeconds(25), await RestoreDelayOfNextStop(coordinator, injection));

    // A negative delay is refused and changes nothing.
    Assert.Equal("interaction.restore_delay_invalid", coordinator.ConfigureAndStart(original with
    {
        ClipboardRestoreDelay = TimeSpan.FromSeconds(-1),
    }).Error!.Code);
    Assert.Equal(TimeSpan.FromSeconds(25), await RestoreDelayOfNextStop(coordinator, injection));
}

static async Task SessionCancelLifecycle()
{
    var shortcuts = new FakeInteractionShortcutService();
    var recording = new FakeInteractionRecordingSession();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(),
        recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));
    Assert.True(shortcuts.Current.All(item => item.Name != LinuxInteractionCoordinator.SessionCancelActionName));

    shortcuts.EmitUnregistered(
        LinuxInteractionCoordinator.SessionCancelActionName,
        new GlobalShortcut(ShortcutModifiers.None, new("Escape")));
    Assert.Equal(0, recording.CancelCalls);

    await coordinator.StartRecordingAsync();
    Assert.True(shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.SessionCancelActionName));
    shortcuts.Emit(LinuxInteractionCoordinator.SessionCancelActionName, true);
    Assert.Equal(1, recording.CancelCalls);
    Assert.True(shortcuts.Current.All(item => item.Name != LinuxInteractionCoordinator.SessionCancelActionName));
    Assert.True(shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.ToggleActionName));
    Assert.True(shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.ChangeModeActionName));
}

static async Task SessionCancelConfirmationPreservesSession()
{
    var shortcuts = new FakeInteractionShortcutService();
    var recording = new FakeInteractionRecordingSession { DeferCancelRequest = true };
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), injection, recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));
    await coordinator.StartRecordingAsync();

    await coordinator.CancelRecordingAsync();
    Assert.Equal(1, recording.CancelRequestCalls);
    Assert.Equal(0, recording.CancelCalls);
    Assert.True(recording.IsActive);
    Assert.Equal(0, injection.EndSessionCalls);
    Assert.True(shortcuts.Current.Any(item => item.Name == LinuxInteractionCoordinator.SessionCancelActionName));

    await coordinator.ConfirmCancelRecordingAsync();
    Assert.Equal(1, recording.CancelCalls);
    Assert.True(!recording.IsActive);
    Assert.Equal(1, injection.EndSessionCalls);
    Assert.True(shortcuts.Current.All(item => item.Name != LinuxInteractionCoordinator.SessionCancelActionName));
}

static async Task QueuedApiCancelSurvivesCallerCancellation()
{
    var context = new PumpSynchronizationContext();
    var recording = new FakeInteractionRecordingSession();
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(), injection, recording,
        new SynchronizationContextUiDispatcher(context));
    await coordinator.StartRecordingAsync();

    using var caller = new CancellationTokenSource();
    var cancel = coordinator.TryCancelDictationAsync(caller.Token)!;
    Assert.True(!cancel.IsCompleted && recording.IsActive && coordinator.ApiCancelRequested);
    caller.Cancel();
    context.RunOne();
    await cancel;

    Assert.Equal(1, recording.CancelCalls);
    Assert.True(!recording.IsActive && !coordinator.ApiCancelRequested);
    Assert.Equal(1, injection.EndSessionCalls);
}

static async Task SessionCancelRegistrationRollback()
{
    var shortcuts = new FakeInteractionShortcutService();
    var recording = new FakeInteractionRecordingSession();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(),
        recording, new ImmediateUiDispatcher());
    var configuration = InteractionConfiguration();
    Assert.Success(coordinator.ConfigureAndStart(configuration));
    var idleNames = shortcuts.Current.Select(item => item.Name).ToArray();
    PlatformError? failure = null;
    coordinator.OperationFailed += (_, error) => failure = error;

    shortcuts.FailNextName = LinuxInteractionCoordinator.SessionCancelActionName;
    await coordinator.StartRecordingAsync();
    Assert.True(recording.IsActive);
    Assert.Equal("interaction.session_cancel_registration_failed", failure!.Code);
    Assert.Equal(string.Join(',', idleNames), string.Join(',', shortcuts.Current.Select(item => item.Name)));
    await coordinator.StopRecordingAsync();

    recording.StartResult = PlatformResult.Failure("recording.failed", "failed");
    await coordinator.StartRecordingAsync();
    Assert.True(shortcuts.Current.All(item => item.Name != LinuxInteractionCoordinator.SessionCancelActionName));
}

static async Task SessionCancelX11Rollback()
{
    var connection = new FakeX11Connection();
    using var shortcuts = new X11GlobalShortcutService(new FakeX11Factory(connection));
    var recording = new FakeInteractionRecordingSession();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(),
        recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));
    var idleGrabs = connection.Grabs.ToArray();
    connection.FailNextGrabForKeycode = connection.Keycode(0xff1b);

    await coordinator.StartRecordingAsync();
    Assert.True(recording.IsActive);
    Assert.Equal(
        string.Join(',', idleGrabs.Select(value => $"{value.Keycode}:{value.Modifiers}")),
        string.Join(',', connection.Grabs.Select(value => $"{value.Keycode}:{value.Modifiers}")));
}

static async Task SessionCancelDisposalRace()
{
    var shortcuts = new FakeInteractionShortcutService();
    var recording = new FakeInteractionRecordingSession();
    var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(),
        recording, new ImmediateUiDispatcher());
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));
    shortcuts.Registering = desired =>
    {
        if (desired.Any(item => item.Name == LinuxInteractionCoordinator.SessionCancelActionName))
            coordinator.Dispose();
    };

    await coordinator.StartRecordingAsync();
    Assert.Equal(0, shortcuts.Current.Count);
}

static async Task InteractionDurationLimitStopsOnce()
{
    var shortcuts = new FakeInteractionShortcutService();
    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    using var coordinator = new LinuxInteractionCoordinator(
        shortcuts, new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(), recording,
        new ImmediateUiDispatcher(), scheduler, TimeSpan.FromMilliseconds(25));
    Assert.Success(coordinator.ConfigureAndStart(InteractionConfiguration()));
    var errors = new List<PlatformError>();
    coordinator.OperationFailed += (_, error) => errors.Add(error);
    var limits = new List<InteractionDurationLimitReachedEventArgs>();
    coordinator.DurationLimitReached += (_, args) => limits.Add(args);

    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMilliseconds(25));
    Assert.Equal(1, recording.StopCalls);
    Assert.Equal(1, limits.Count);
    Assert.Equal(0, errors.Count);
    scheduler.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(1, recording.StopCalls);
}

// macOS SettingsManager.maxRecordingDurationSeconds: 3600 by default; 0 is Off and arms no timer.
static async Task InteractionDurationLimitDefaultAndOff()
{
    Assert.Equal(TimeSpan.FromHours(1), LinuxInteractionCoordinator.DefaultMaximumRecordingDuration);
    using (var production = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), new FakeInteractionRecordingSession(), new ImmediateUiDispatcher()))
        Assert.Equal<TimeSpan?>(TimeSpan.FromHours(1), production.MaximumRecordingDuration);

    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher(), scheduler,
        LinuxInteractionCoordinator.DefaultMaximumRecordingDuration);
    var limits = 0;
    coordinator.DurationLimitReached += (_, _) => limits++;

    await coordinator.StartRecordingAsync();
    Assert.Equal(1, scheduler.ScheduledCount);
    Assert.Equal<TimeSpan?>(TimeSpan.FromHours(1), scheduler.LastDelay);
    scheduler.Advance(TimeSpan.FromMinutes(59));
    Assert.Equal(0, recording.StopCalls);
    await coordinator.StopRecordingAsync();
    Assert.Equal(1, recording.StopCalls);

    foreach (var off in new TimeSpan?[] { null, TimeSpan.Zero, TimeSpan.FromSeconds(-5) })
    {
        coordinator.MaximumRecordingDuration = off;
        Assert.Equal<TimeSpan?>(null, coordinator.MaximumRecordingDuration);
        var scheduledBefore = scheduler.ScheduledCount;
        await coordinator.StartRecordingAsync();
        Assert.Equal(scheduledBefore, scheduler.ScheduledCount);
        scheduler.Advance(TimeSpan.FromDays(1));
        Assert.True(recording.IsActive);
        await coordinator.StopRecordingAsync();
    }
    Assert.Equal(0, limits);
    Assert.Equal(0, recording.CancelCalls);

    // An "Off" picked while a recording from an armed cap is running leaves that cap alone; the next
    // recording is the one that runs unbounded.
    coordinator.MaximumRecordingDuration = TimeSpan.FromMinutes(20);
    await coordinator.StartRecordingAsync();
    Assert.Equal<TimeSpan?>(TimeSpan.FromMinutes(20), scheduler.LastDelay);
}

// The cap ends the recording through Stop (which transcribes), never Cancel, and says so once.
static async Task InteractionDurationLimitStopsAndTranscribes()
{
    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    var injection = new FakeInteractionTextInjection();
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(), injection, recording,
        new ImmediateUiDispatcher(), scheduler, TimeSpan.FromMinutes(20));
    var limits = new List<InteractionDurationLimitReachedEventArgs>();
    var stopCallsWhenRaised = -1;
    coordinator.DurationLimitReached += (_, args) => { limits.Add(args); stopCallsWhenRaised = recording.StopCalls; };
    // The shared core also emits RecordingDurationLimit ("20-minute safety limit"); the
    // limit-aware warning replaces it, so no second failure toast may appear.
    var failures = new List<PlatformError>();
    coordinator.OperationFailed += (_, error) => failures.Add(error);

    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMinutes(20));
    Assert.Equal(0, failures.Count);
    Assert.Equal(1, recording.StopCalls);
    Assert.Equal(0, recording.CancelCalls);
    Assert.Equal(0, recording.CancelRequestCalls);
    Assert.True(!recording.IsActive);
    var reached = limits.Single();
    Assert.Equal(TimeSpan.FromMinutes(20), reached.Limit);
    Assert.Equal(20, reached.LimitMinutes);
    // The toast goes up before the stop, as macOS shows its warning and then stops.
    Assert.Equal(0, stopCallsWhenRaised);
    scheduler.Advance(TimeSpan.FromHours(3));
    Assert.Equal(1, recording.StopCalls);
    Assert.Equal(1, limits.Count);

    Assert.Equal(1, new InteractionDurationLimitReachedEventArgs(TimeSpan.FromSeconds(30)).LimitMinutes);
    Assert.Equal(120, new InteractionDurationLimitReachedEventArgs(TimeSpan.FromHours(2)).LimitMinutes);
}

// macOS guards its timer with currentRecordingAttemptId; Linux with the duration generation. A
// callback of recording A that is already queued on the UI thread when A is stopped and B starts
// must leave B running and must not raise a toast.
static async Task InteractionDurationLimitStaleAttemptIgnored()
{
    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    var dispatcher = new QueuedInteractionUiDispatcher();
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), recording, dispatcher, scheduler,
        TimeSpan.FromMilliseconds(25));
    var limits = 0;
    coordinator.DurationLimitReached += (_, _) => limits++;

    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMilliseconds(25));   // A's callback is queued, not yet run
    await coordinator.StopRecordingAsync();
    await coordinator.StartRecordingAsync();            // B
    dispatcher.RunAll();
    Assert.Equal(1, recording.StopCalls);
    Assert.True(recording.IsActive);
    Assert.Equal(0, limits);

    // B's own cap still fires.
    scheduler.Advance(TimeSpan.FromMilliseconds(25));
    dispatcher.RunAll();
    Assert.Equal(2, recording.StopCalls);
    Assert.Equal(1, limits);

    // A stop already in progress when the cap fires: the stop disarms first, so the queued callback
    // finds nothing to stop and raises nothing.
    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMilliseconds(25));
    await coordinator.CancelRecordingAsync();
    dispatcher.RunAll();
    Assert.Equal(2, recording.StopCalls);
    Assert.Equal(1, recording.CancelCalls);
    Assert.Equal(1, limits);
}

// macOS reads the setting when it arms the timer at start.
static async Task InteractionDurationLimitSnapshotAtStart()
{
    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher(), scheduler,
        TimeSpan.FromMinutes(20));
    var limits = new List<InteractionDurationLimitReachedEventArgs>();
    coordinator.DurationLimitReached += (_, args) => limits.Add(args);

    await coordinator.StartRecordingAsync();
    coordinator.MaximumRecordingDuration = TimeSpan.FromHours(2);
    scheduler.Advance(TimeSpan.FromMinutes(20));
    Assert.Equal(1, recording.StopCalls);
    Assert.Equal(20, limits.Single().LimitMinutes);

    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMinutes(119));
    Assert.Equal(1, recording.StopCalls);
    scheduler.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(2, recording.StopCalls);
    Assert.Equal(120, limits[1].LimitMinutes);
}

static async Task InteractionDurationLimitManualCompletion()
{
    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    var dispatcher = new QueuedInteractionUiDispatcher();
    using var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), recording, dispatcher, scheduler,
        TimeSpan.FromMilliseconds(25));

    await coordinator.StartRecordingAsync();
    await coordinator.StopRecordingAsync();
    scheduler.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(1, recording.StopCalls);

    await coordinator.StartRecordingAsync();
    await coordinator.CancelRecordingAsync();
    scheduler.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(1, recording.StopCalls);
    Assert.Equal(1, recording.CancelCalls);

    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMilliseconds(25));
    await coordinator.StopRecordingAsync();
    dispatcher.RunAll();
    Assert.Equal(2, recording.StopCalls);
}

static async Task InteractionDurationLimitDisposal()
{
    var recording = new FakeInteractionRecordingSession();
    var scheduler = new FakeInteractionDurationScheduler();
    var dispatcher = new QueuedInteractionUiDispatcher();
    var coordinator = new LinuxInteractionCoordinator(
        new FakeInteractionShortcutService(), new FakeInteractionPushToTalk(),
        new FakeInteractionTextInjection(), recording, dispatcher, scheduler,
        TimeSpan.FromMilliseconds(25));
    await coordinator.StartRecordingAsync();
    scheduler.Advance(TimeSpan.FromMilliseconds(25));
    coordinator.Dispose();
    dispatcher.RunAll();
    scheduler.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(0, recording.StopCalls);
}

static Task DeviceIdentityHashesMachineId()
{
    var raw = "0123456789abcdef0123456789abcdef"u8.ToArray();
    var provider = new LinuxDeviceIdentityProvider(new FakeMachineIdentitySource(raw), new LinuxPrivateFileService(), "/tmp/not-used", () => new byte[32]);
    var result = provider.GetDeviceIdentity();
    Assert.True(result.IsSuccess); Assert.Equal(DeviceIdentitySource.PlatformMachineId, result.Value!.Source);
    Assert.True(result.Value.Id != "0123456789abcdef0123456789abcdef"); Assert.Equal(64, result.Value.Id.Length);
    return Task.CompletedTask;
}

static Task DeviceIdentityFallback() => WithTemporaryDirectory(directory =>
{
    var path = Path.Combine(directory, "identity");
    var generated = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
    var provider = new LinuxDeviceIdentityProvider(new FakeMachineIdentitySource(null), new LinuxPrivateFileService(), path,
        () => generated);
    var first = provider.GetDeviceIdentity(); var second = provider.GetDeviceIdentity();
    Assert.Equal(DeviceIdentitySource.GeneratedFallback, first.Value!.Source);
    Assert.Equal(DeviceIdentitySource.StoredFallback, second.Value!.Source); Assert.Equal(first.Value.Id, second.Value.Id);
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    Assert.True(generated.All(value => value == 0));
});

static Task HostDeviceIdentity()
{
    var result = new LinuxDeviceIdentityProvider().GetDeviceIdentity();
    Assert.True(result.IsSuccess); Assert.Equal(64, result.Value!.Id.Length);
    Assert.True(!result.Value.Id.Contains('-', StringComparison.Ordinal));
    return Task.CompletedTask;
}

static Task MicrophoneVolumeRoundTrip()
{
    var runner = new FakeDesktopCommandRunner(
        new ExternalProcessResult(0, "Volume: front-left: 32768 / 50% / 0.00 dB, front-right: 39322 / 60% / 0.00 dB\n"u8.ToArray()),
        new ExternalProcessResult(0, []), new ExternalProcessResult(0, []));
    var service = new LinuxMicrophoneVolumeService(runner, "/usr/bin/pactl");
    Assert.Success(service.BoostIfNeeded("mic")); Assert.Success(service.Restore());
    Assert.Equal("set-source-volume,mic,100%", string.Join(',', runner.Calls[1].Arguments));
    Assert.Equal("set-source-volume,mic,50%,60%", string.Join(',', runner.Calls[2].Arguments));
    return Task.CompletedTask;
}

static Task MicrophoneVolumeUnsupported()
{
    var service = new LinuxMicrophoneVolumeService(new FakeDesktopCommandRunner(), null);
    Assert.True(service.ReadLevel("default").IsFailure); Assert.True(service.BoostIfNeeded("default").IsFailure);
    Assert.Success(service.Restore()); return Task.CompletedTask;
}

static Task MicrophoneKeepWarmLifecycle()
{
    var first = new FakeStreamingAudioSource(new BlockingAudioStream());
    var second = new FakeStreamingAudioSource(new BlockingAudioStream());
    var factory = new CyclingStreamingSourceFactory(first, second);
    using var service = new LinuxMicrophoneKeepWarmService(factory);
    Assert.True(service.GetCapabilities().Available);
    service.Configure(true, "mic"); service.SuspendForRecording(); service.ResumeAfterRecording("mic2"); service.Dispose();
    Assert.Equal(2, factory.OpenCalls); Assert.Equal(1, first.TerminateCalls); Assert.Equal(1, second.TerminateCalls);
    Assert.Equal("mic|mic2", string.Join('|', factory.Devices));
    return Task.CompletedTask;
}

// #627: keep-warm used to substitute the id "default" when no device was selected, which makes the
// capture child omit --device and bind the PulseAudio server default source. On a box whose only
// sources are sink monitors — the state the monitor filter newly makes reachable, because the
// enumerated list is then empty and nothing can be selected — that held an open capture stream on a
// monitor, which the desktop shows to the user as HyperWhisper recording their speakers. With nothing
// selected there is nothing to keep warm, so no source may be opened at all.
static Task MicrophoneKeepWarmNeedsASelectedDevice()
{
    var factory = new CyclingStreamingSourceFactory(
        new FakeStreamingAudioSource(new BlockingAudioStream()), new FakeStreamingAudioSource(new BlockingAudioStream()));
    using var service = new LinuxMicrophoneKeepWarmService(factory);
    service.Configure(true, null);
    service.ResumeAfterRecording(null);
    service.Configure(true, "   ");
    Assert.Equal(0, factory.OpenCalls);
    service.Configure(true, "mic");
    Assert.Equal("mic", string.Join('|', factory.Devices));
    return Task.CompletedTask;
}

// #1038: a quit during a recording resumed keep-warm twice, and the second Start overwrote the first
// capture child, so Dispose stopped only one parec and the other held the microphone open after exit.
static Task MicrophoneKeepWarmResumedTwiceOpensOneSource()
{
    var first = new FakeStreamingAudioSource(new BlockingAudioStream());
    var second = new FakeStreamingAudioSource(new BlockingAudioStream());
    var third = new FakeStreamingAudioSource(new BlockingAudioStream());
    var factory = new CyclingStreamingSourceFactory(first, second, third);
    var service = new LinuxMicrophoneKeepWarmService(factory);
    service.Configure(true, "mic"); service.SuspendForRecording();
    service.ResumeAfterRecording("mic"); service.ResumeAfterRecording("mic");
    Assert.Equal(2, factory.OpenCalls);
    service.Dispose();
    Assert.Equal(1, first.TerminateCalls); Assert.Equal(1, second.TerminateCalls);
    return Task.CompletedTask;
}

// #1186: Configure and SuspendForRecording run on the Avalonia UI thread, and Stop blocked that thread on
// a teardown whose continuation was posted back to it, so the app froze for good. Each call below runs on a
// thread that owns a single-threaded context and is blocked by the call, so a posted continuation never runs.
static Task MicrophoneKeepWarmReconfigureOnBlockedContext()
{
    var first = new YieldingStreamingAudioSource(); var second = new YieldingStreamingAudioSource();
    var service = new LinuxMicrophoneKeepWarmService(new CyclingStreamingSourceFactory(first, second));
    BlockedContext.Run("Configure(true) twice", TimeSpan.FromSeconds(5), () => { service.Configure(true, "mic"); service.Configure(true, "mic"); });
    Assert.Equal(1, first.TerminateCalls); Assert.True(first.Disposed); Assert.True(!second.Disposed);
    service.Dispose(); return Task.CompletedTask;
}

static Task MicrophoneKeepWarmSuspendOnBlockedContext()
{
    var source = new YieldingStreamingAudioSource();
    var service = new LinuxMicrophoneKeepWarmService(new CyclingStreamingSourceFactory(source));
    BlockedContext.Run("SuspendForRecording", TimeSpan.FromSeconds(5), () => { service.Configure(true, "mic"); service.SuspendForRecording(); });
    Assert.Equal(1, source.TerminateCalls); Assert.True(source.Disposed);
    service.Dispose(); return Task.CompletedTask;
}

// A source whose terminate never honours its deadline must not hold Configure past the bound, and the
// late teardown must dispose only the source it detached, never the replacement opened after the timeout.
static Task MicrophoneKeepWarmStuckTeardownSparesReplacement()
{
    var stuck = new YieldingStreamingAudioSource { TerminateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
    var replacement = new YieldingStreamingAudioSource(); var factory = new CyclingStreamingSourceFactory(stuck, replacement);
    var service = new LinuxMicrophoneKeepWarmService(factory);
    BlockedContext.Run("Configure(true) over a stuck source", TimeSpan.FromSeconds(8), () => { service.Configure(true, "mic"); service.Configure(true, "mic"); });
    Assert.Equal(2, factory.OpenCalls); Assert.True(!stuck.Disposed);
    stuck.TerminateGate.SetResult();
    var deadline = DateTime.UtcNow.AddSeconds(5); while (!stuck.Disposed && DateTime.UtcNow < deadline) Thread.Yield();
    Assert.True(stuck.Disposed); Assert.True(!replacement.Disposed); Assert.Equal(0, replacement.TerminateCalls);
    service.Dispose(); Assert.True(replacement.Disposed); return Task.CompletedTask;
}

// The real child process is what keep-warm and PulseStreamingAudioCapture.Stop block on: its awaits must
// not resume on the caller's context either.
static Task ChildProcessTeardownOnBlockedContext()
{
    var launcher = new LinuxChildProcessLauncher();
    IChildProcess Start() { var started = launcher.Start(new ChildProcessStartRequest { ExecutablePath = "/bin/sleep", Arguments = ["30"] }); Assert.True(started.IsSuccess); return started.Value!; }
    var terminated = Start(); var disposed = Start(); int[] pids = [terminated.Id, disposed.Id];
    try
    {
        BlockedContext.Run("TerminateAsync", TimeSpan.FromSeconds(5), () => terminated.TerminateAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult());
        Assert.True(terminated.HasExited);
        BlockedContext.Run("DisposeAsync", TimeSpan.FromSeconds(5), () => disposed.DisposeAsync().AsTask().GetAwaiter().GetResult());
    }
    finally { foreach (var pid in pids) try { Process.GetProcessById(pid).Kill(); } catch { } }
    return Task.CompletedTask;
}

static Task SoundEffectsPaths() => WithTemporaryDirectory(directory =>
{
    var unsupported = new LinuxSoundEffectsService(new FakeDesktopCommandRunner(), null, directory);
    Assert.True(unsupported.Play(SoundEffect.RecordingStarted).IsFailure);
    File.WriteAllBytes(Path.Combine(directory, "start1.wav"), [1]);
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0, []));
    using var supported = new LinuxSoundEffectsService(runner, "/usr/bin/pw-play", directory);
    Assert.True(supported.ConfigureVolume(0.375).IsSuccess);
    Assert.Success(supported.Play(SoundEffect.RecordingStarted));
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
    while (runner.CallCount == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
    Assert.Equal("--volume=0.375", runner.Calls[0].Arguments[0]);
    Assert.Equal(Path.Combine(directory, "start1.wav"), runner.Calls[0].Arguments[1]);
    Assert.True(supported.ConfigureVolume(double.NaN).IsFailure);
    Assert.Equal("--volume=32768", LinuxSoundEffectsService.PlaybackArguments("/usr/bin/paplay", "sound.wav", 0.5)[0]);
    supported.Dispose(); Assert.True(supported.Play(SoundEffect.RecordingStarted).IsFailure);
    Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", "start1.wav")));
    Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", "stop1.wav")));
});

// #2453: paplay exits only once the chime has drained on the sink, and Play is called on the UI
// thread. A player that never finishes must not hold the caller.
static Task SoundEffectDoesNotBlockCaller() => WithTemporaryDirectory(directory =>
{
    File.WriteAllBytes(Path.Combine(directory, "stop1.wav"), [1]);
    var runner = new BlockingDesktopCommandRunner();
    using var service = new LinuxSoundEffectsService(runner, "/usr/bin/paplay", directory);
    var play = Task.Run(() => service.Play(SoundEffect.RecordingStopped));
    try
    {
        Assert.True(play.Wait(TimeSpan.FromSeconds(1)), "Play blocked while the player was still running.");
        Assert.Success(play.Result);
        Assert.True(runner.Started.Wait(TimeSpan.FromSeconds(5)), "The player was never started.");
        Assert.Equal("/usr/bin/paplay", runner.Executable);
        Assert.Equal(Path.Combine(directory, "stop1.wav"), runner.Arguments![1]);
    }
    finally { runner.Finish(); }
});

static async Task AudioEnvironmentMuteRestore()
{
    var runner = new FakeDesktopCommandRunner(new ExternalProcessResult(0, "Mute: no\n"u8.ToArray()),
        new ExternalProcessResult(0, []), new ExternalProcessResult(0, []));
    var service = new LinuxAudioEnvironmentService(runner, "/usr/bin/pactl");
    var prepared = service.PrepareForRecording(AudioEnvironmentPolicy.MuteOtherAudio, TimeSpan.Zero);
    Assert.True(prepared.IsSuccess); await prepared.Value!.RestoreAsync(); await prepared.Value.RestoreAsync();
    Assert.Equal(3, runner.Calls.Count);
    Assert.Equal("set-sink-mute,@DEFAULT_SINK@,0", string.Join(',', runner.Calls[2].Arguments));
}

static async Task AudioEnvironmentUnchanged()
{
    var service = new LinuxAudioEnvironmentService(new FakeDesktopCommandRunner(), null);
    var prepared = service.PrepareForRecording(AudioEnvironmentPolicy.Unchanged, TimeSpan.Zero);
    Assert.True(prepared.IsSuccess); await prepared.Value!.RestoreAsync();
    Assert.True(service.PrepareForRecording(AudioEnvironmentPolicy.DuckOtherAudio, TimeSpan.Zero).IsFailure);
    Assert.True(service.PrepareForRecording(AudioEnvironmentPolicy.Unchanged, TimeSpan.FromMilliseconds(-1)).IsFailure);
}

static async Task AudioEnvironmentDuckRestore()
{
    var runner = new FakeDesktopCommandRunner(
        new ExternalProcessResult(0, "Volume: left: 40% right: 55%\n"u8.ToArray()),
        new ExternalProcessResult(0, []), new ExternalProcessResult(0, []));
    var prepared = new LinuxAudioEnvironmentService(runner, "/usr/bin/pactl")
        .PrepareForRecording(AudioEnvironmentPolicy.DuckOtherAudio, TimeSpan.Zero);
    Assert.True(prepared.IsSuccess); await prepared.Value!.DisposeAsync();
    Assert.Equal("set-sink-volume,@DEFAULT_SINK@,35%,35%", string.Join(',', runner.Calls[1].Arguments));
    Assert.Equal("set-sink-volume,@DEFAULT_SINK@,40%,55%", string.Join(',', runner.Calls[2].Arguments));
}

static async Task UiDispatcherContext()
{
    var context = new PumpSynchronizationContext(); var dispatcher = new SynchronizationContextUiDispatcher(context); var reached = 0;
    dispatcher.Post(() => reached++); context.RunOne(); Assert.Equal(1, reached);
    var invoked = dispatcher.InvokeAsync(() => { reached++; return ValueTask.CompletedTask; }).AsTask();
    context.RunOne(); await invoked; Assert.Equal(2, reached);
}

static async Task UiDispatcherCancellation()
{
    var context = new PumpSynchronizationContext(); var dispatcher = new SynchronizationContextUiDispatcher(context);
    var reached = false; using var cancellation = new CancellationTokenSource();
    var pending = dispatcher.InvokeAsync(() => { reached = true; return ValueTask.CompletedTask; }, cancellation.Token).AsTask();
    cancellation.Cancel(); await Assert.ThrowsAsync<TaskCanceledException>(async () => await pending);
    context.RunOne(); Assert.True(!reached);
}

static LinuxTextInjectionService NewInjection(ILinuxClipboardBackend clipboard, IUInputPasteBackend uinput,
    ISecureFieldGuard? guard = null, ICapturedTargetService? targets = null) =>
    new(clipboard, uinput, guard ?? new FakeSecureFieldGuard(SecureFieldState.NotSecure),
        targets ?? new FakeTargetService(TargetFocusState.Ready, TargetFocusState.Ready));

static async Task WithTemporaryDirectory(Action<string> action)
{
    var directory = Path.Combine(Path.GetTempPath(), $"hyperwhisper-platform-tests-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    try
    {
        action(directory);
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }

    await Task.CompletedTask;
}

static async Task WithTemporaryDirectoryAsync(Func<string, Task> action)
{
    var directory = Path.Combine(Path.GetTempPath(), $"hyperwhisper-platform-tests-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    try { await action(directory); }
    finally { Directory.Delete(directory, recursive: true); }
}

static byte[] Frame(ushort code, int value)
{
    var frame = new byte[EvdevParser.X64FrameSize];
    BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(16, 2), EvdevEvent.KeyType);
    BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(18, 2), code);
    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(20, 4), value);
    return frame;
}

// One pactl "round" is what a single PulseAudioInputDeviceService.GetAvailableDevices() consumes:
// the `list sources` JSON, then the `get-default-source` id. This is the only place the field names
// pactl emits are spelled out. `sinkOf` is the monitor_of_sink value; anything non-null is filtered.
static string PactlSources(params (string Name, string Description, int? SinkOf)[] sources) =>
    "[" + string.Join(',', sources.Select(source =>
        $$"""{"name":"{{source.Name}}","description":"{{source.Description}}","monitor_of_sink":{{(source.SinkOf is null ? "null" : source.SinkOf.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}}}""")) + "]";

static string OneMic() => PactlSources(("mic.one", "Microphone", null));

static string TwoMics() => PactlSources(("mic.one", "Microphone", null), ("mic.two", "Headset", null));

// A device set that never settles and never repeats an earlier set: round j exposes mics 0..j.
// NOT repeating is the load-bearing part, and an earlier alternating one-mic/two-mic version of this
// helper was the reason these tests measured nothing against origin/main. Main raises BEFORE it
// publishes the key, so every frame in a descent compares against the key the OUTEST frame came in
// with; an alternating set hands that exact key back at the very next round, so main stopped at depth
// 1 by accident and only its pactl call count was ever wrong. A set that only grows never hands it
// back, so on any design that compares a key against a predecessor the depth reached is the queue
// length. The finite length is the backstop that turns a re-entrancy regression into a reported depth
// instead of a harness stack overflow.
static (string Json, string DefaultId)[] UnsettledRounds(int count) =>
    Enumerable.Range(0, count).Select(round => (PactlSources(Enumerable.Range(0, round + 1)
        .Select(index => ($"mic.{index}", $"Microphone {index}", (int?)null)).ToArray()), "mic.0")).ToArray();

static FakeDesktopCommandRunner PactlRunner(params (string Json, string DefaultId)[] rounds) =>
    new(rounds.SelectMany(round => new object[]
    {
        new ExternalProcessResult(0, System.Text.Encoding.UTF8.GetBytes(round.Json)),
        new ExternalProcessResult(0, System.Text.Encoding.UTF8.GetBytes(round.DefaultId + "\n")),
    }).ToArray());

sealed class FakeEnvironment(string home, IReadOnlyDictionary<string, string> values) : IProcessEnvironment
{
    public string? HomeDirectory => home;
    public string? Get(string name) => values.GetValueOrDefault(name);
}

sealed class FakeUser(uint id) : IUserIdentity
{
    public uint EffectiveUserId => id;
}

sealed class FailingReplace : IAtomicReplace
{
    public void Replace(string temporaryPath, string targetPath) => throw new IOException("simulated");
    public void TryDelete(string path) => File.Delete(path);
}

sealed class FakeInputGroups(string userName, string? groupFile, params uint[] processGroups) : IInputGroupSource
{
    public string UserName => userName;
    public string? ReadGroupFile() => groupFile;
    public IReadOnlyCollection<uint> ProcessGroupIds() => processGroups;
}

sealed class FakeSourceFactory(params IEvdevSource[] sources) : IEvdevSourceFactory
{
    public int OpenCalls { get; private set; }
    public PlatformOpenResult OpenKeyboardSources() { OpenCalls++; return new(sources); }
}

sealed class FakeX11Factory(FakeX11Connection connection) : IX11HotkeyConnectionFactory
{ public PlatformResult<IX11HotkeyConnection> Open() => PlatformResult<IX11HotkeyConnection>.Success(connection); }

sealed class FakeX11Connection(params X11HotkeyEvent[] events) : IX11HotkeyConnection
{
    private readonly Queue<X11HotkeyEvent> _events = new(events);
    public List<(byte Keycode, uint Modifiers)> Grabs { get; } = [];
    public byte? FailNextGrabForKeycode { get; set; }
    public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public byte Keycode(uint keysym) => keysym switch
    {
        0x20 => 65, 0x2e => 60, 0x41 => 38, 0xff1b => 9,
        0xffc5 => 74, 0xffc6 => 75, 0xffc7 => 76,
        0xffe3 => 37, 0xffe4 => 105, 0xffe9 => 64, 0xffea => 108,
        0xffe1 => 50, 0xffe2 => 62, 0xffeb => 133, 0xffec => 134, _ => 0,
    };
    public bool Grab(byte keycode, uint modifiers)
    {
        if (FailNextGrabForKeycode == keycode)
        {
            FailNextGrabForKeycode = null;
            return false;
        }
        Grabs.Add((keycode, modifiers));
        return true;
    }
    public void UngrabAll() => Grabs.Clear();
    public bool TryRead(out X11HotkeyEvent value)
    { if (_events.TryDequeue(out value)) return true; Drained.TrySetResult(); return false; }
    public void Dispose() { }
}

sealed class FakeSource(string id, params byte[][] frames) : IEvdevSource
{
    private readonly Queue<byte[]> _frames = new(frames);
    public string Id => id;
    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<bool> ReadFrameAsync(Memory<byte> frame, CancellationToken cancellationToken)
    {
        if (!_frames.TryDequeue(out var next))
        {
            Completed.TrySetResult();
            return ValueTask.FromResult(false);
        }
        next.CopyTo(frame);
        return ValueTask.FromResult(true);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class UncooperativeSource : IEvdevSource
{
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Id => "uncooperative";
    public ValueTask<bool> ReadFrameAsync(Memory<byte> frame, CancellationToken cancellationToken) =>
        new(_completion.Task);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void Release() => _completion.TrySetResult(false);
}

sealed class ProbeSource : IEvdevSource
{
    public string Id => "probe";
    public int ReadCount { get; private set; }
    public bool Disposed { get; private set; }
    public ValueTask<bool> ReadFrameAsync(Memory<byte> frame, CancellationToken cancellationToken)
    {
        ReadCount++;
        return ValueTask.FromResult(false);
    }
    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

sealed class FakeDiagnostics : IGlobalShortcutDiagnostics
{
    public int SubscriberFailures { get; private set; }
    public void MalformedFrame() { }
    public void SourceFailed() { }
    public void SubscriberFailed() => SubscriberFailures++;
}

sealed class SplitAppPaths(string state, string runtime) : IAppPaths
{
    public string DataDirectory => state;
    public string ConfigDirectory => state;
    public string CacheDirectory => state;
    public string StateDirectory => state;
    public string LogsDirectory => state;
    public string ModelsDirectory => state;
    public string RecordingsDirectory => state;
    public string RuntimeDirectory => runtime;
    public string TemporaryDirectory => state;
}

sealed class FakeAppPaths(string root) : IAppPaths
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

sealed class FakePulseApi : IPulseAudioApi
{
    public bool Available { get; init; } = true;
    public FakeRecordSession? RecordSession { get; init; }
    public FakePlaybackSession? PlaybackSession { get; init; }
    public PulseAudioCapabilities GetCapabilities() => new(Available, Available ? "fake" : "none", "test");
    public PlatformResult<IPulseAudioRecordSession> OpenRecord(AudioRecordingOptions options) =>
        PlatformResult<IPulseAudioRecordSession>.Success(RecordSession ?? new FakeRecordSession([]));
    public PlatformResult<IPulseAudioPlaybackSession> OpenPlayback(WaveFormat format) =>
        PlatformResult<IPulseAudioPlaybackSession>.Success(PlaybackSession ?? new FakePlaybackSession());
}

sealed class FakeRecordSession(byte[] bytes) : IPulseAudioRecordSession
{
    private bool _read;
    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<int> BufferLengths { get; } = [];
    public bool FailAfterFirstRead { get; init; }
    public PlatformResult<int> Read(byte[] buffer)
    {
        BufferLengths.Add(buffer.Length);
        if (_read)
        {
            Completed.TrySetResult();
            return FailAfterFirstRead
                ? PlatformResult<int>.Failure("pulse_read_failed", "expected")
                : PlatformResult<int>.Success(0);
        }
        _read = true;
        bytes.CopyTo(buffer, 0);
        return PlatformResult<int>.Success(bytes.Length);
    }
    public void Dispose() { }
}

sealed class FakePlaybackSession : IPulseAudioPlaybackSession
{
    public int BytesWritten { get; private set; }
    public int DrainCalls { get; private set; }
    public PlatformResult Write(byte[] buffer, int count) { BytesWritten += count; return PlatformResult.Success(); }
    public PlatformResult Drain() { DrainCalls++; return PlatformResult.Success(); }
    public void Dispose() { }
}

sealed class FakeStreamingAudioSourceFactory(FakeStreamingAudioSource source) : IStreamingAudioSourceFactory
{
    public bool IsAvailable => true;
    public string Backend => "fake";
    public PlatformResult<IStreamingAudioSource> Open(AudioRecordingOptions options) =>
        PlatformResult<IStreamingAudioSource>.Success(source);
}

sealed class RecordingChildProcessLauncher : IChildProcessLauncher
{
    public List<ChildProcessStartRequest> Requests { get; } = [];
    public PlatformResult<IChildProcess> Start(ChildProcessStartRequest request)
    { Requests.Add(request); return PlatformResult<IChildProcess>.Failure("test_not_started", "Recorded only."); }
}

sealed class FakeStreamingAudioSource(Stream output) : IStreamingAudioSource
{
    public Stream Output { get; } = output;
    public int TerminateCalls { get; private set; }
    public ValueTask TerminateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TerminateCalls++;
        if (Output is BlockingAudioStream blocked) blocked.Release();
        return ValueTask.CompletedTask;
    }
    public ValueTask DisposeAsync() { Output.Dispose(); return ValueTask.CompletedTask; }
}

sealed class BlockingAudioStream : Stream
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Release() => _released.TrySetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    { ReadStarted.TrySetResult(); await _released.Task.ConfigureAwait(false); return 0; }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class FakeClipboard : ILinuxClipboardBackend
{
    public FakeClipboard(string initial) : this(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        { ["text/plain;charset=utf-8"] = System.Text.Encoding.UTF8.GetBytes(initial) }) { }
    public FakeClipboard(IReadOnlyDictionary<string, byte[]> initial) => Formats = Clone(initial);
    public IReadOnlyDictionary<string, byte[]> Formats { get; private set; }
    public string Text => Formats.TryGetValue("text/plain;charset=utf-8", out var value)
        ? System.Text.Encoding.UTF8.GetString(value) : string.Empty;
    public bool FailWrites { get; init; }
    public bool BlockWrites { get; init; }
    // #1582: counted only after the restored formats are written, with a full fence. A test polls
    // RestoreCalls on another thread and then reads Formats; counting first let it read the
    // transcript the restore was about to replace.
    public int RestoreCalls => Volatile.Read(ref _restoreCalls);
    private int _restoreCalls;
    public ClipboardHistoryPrivacyPolicy LastPrivacyPolicy { get; private set; }
    /// <summary>Another app (the user) puts new content on the clipboard.</summary>
    public void UserCopy(IReadOnlyDictionary<string, byte[]> formats) => Formats = Clone(formats);
    public void UserCopy(string text) => UserCopy(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        { ["text/plain;charset=utf-8"] = System.Text.Encoding.UTF8.GetBytes(text) });
    public LinuxTextInjectionCapabilities GetCapabilities() => new(true, "fake", false, true, true, true,
        ClipboardHistoryPrivacyCapability.BestEffortAvailable);
    public int CaptureCalls => Volatile.Read(ref _captureCalls);
    private int _captureCalls;
    /// <summary>When set, a capture fails with this error code (#1590).</summary>
    public string? CaptureFailureCode { get; set; }
    /// <summary>When set, a capture throws, as a helper that crashes does (#1590).</summary>
    public bool ThrowOnCapture { get; set; }
    public ValueTask<PlatformResult<ClipboardSnapshot?>> CaptureAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _captureCalls);
        if (ThrowOnCapture) throw new InvalidOperationException("test");
        if (CaptureFailureCode is { } code)
            return ValueTask.FromResult(PlatformResult<ClipboardSnapshot?>.Failure(code, "test"));
        // An empty clipboard reads as no snapshot, as CommandClipboardBackend.CaptureAsync returns it (#2269).
        return ValueTask.FromResult(PlatformResult<ClipboardSnapshot?>.Success(
            Formats.Count == 0 ? null : new ClipboardSnapshot(Clone(Formats))));
    }
    /// <summary>When set, a restore waits for it and ignores cancellation, as a helper already writing does.</summary>
    public TaskCompletionSource? RestoreGate { get; set; }
    public TaskCompletionSource RestoreEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask<PlatformResult> RestoreAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (RestoreGate is { } gate) return GatedRestoreAsync(snapshot, gate);
        Formats = Clone(snapshot.Formats);
        Interlocked.Increment(ref _restoreCalls);
        return ValueTask.FromResult(PlatformResult.Success());
    }
    public async ValueTask<PlatformResult> SetTextAsync(string text, ClipboardHistoryPrivacyPolicy privacyPolicy,
        CancellationToken cancellationToken)
    {
        if (BlockWrites) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        if (FailWrites) return PlatformResult.Failure("clipboard_failed", "test");
        LastPrivacyPolicy = privacyPolicy;
        var formats = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            { ["text/plain;charset=utf-8"] = System.Text.Encoding.UTF8.GetBytes(text) };
        if (privacyPolicy == ClipboardHistoryPrivacyPolicy.BestEffort)
            formats["x-kde-passwordManagerHint"] = "secret"u8.ToArray();
        Formats = formats;
        return PlatformResult.Success();
    }
    private async ValueTask<PlatformResult> GatedRestoreAsync(ClipboardSnapshot snapshot, TaskCompletionSource gate)
    {
        RestoreEntered.TrySetResult();
        await gate.Task;
        Formats = Clone(snapshot.Formats);
        Interlocked.Increment(ref _restoreCalls);
        return PlatformResult.Success();
    }
    private static Dictionary<string, byte[]> Clone(IReadOnlyDictionary<string, byte[]> source) =>
        source.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
}

sealed class FakeSecureFieldGuard(SecureFieldState state) : ISecureFieldGuard
{
    public bool IsAvailable => true;
    public ValueTask<SecureFieldState> GetFocusedFieldStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(state);
    }
}

sealed class FakeTargetService(params TargetFocusState[] states) : ICapturedTargetService
{
    private readonly Queue<TargetFocusState> _states = new(states);
    public bool CanRestoreFocus => true;
    public PlatformResult<CapturedTarget?> Capture() =>
        PlatformResult<CapturedTarget?>.Success(new CapturedTarget("opaque-test-target"));
    public ValueTask<TargetFocusState> ValidateAndFocusAsync(CapturedTarget target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_states.TryDequeue(out var state) ? state : TargetFocusState.Ready);
    }
}

sealed class FakeAtSpiQuery(params AtSpiFocusInfo?[] focused) : IAtSpiFocusQuery
{
    private readonly Queue<AtSpiFocusInfo?> _focused = new(focused);
    public bool IsAvailable => true;
    public ValueTask<AtSpiFocusInfo?> GetFocusedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_focused.TryDequeue(out var value) ? value : null);
    }
}

sealed class FakeNativeClipboardOwner : INativeClipboardOwner
{
    public bool IsAvailable => true;
    public ClipboardSnapshot? Owned { get; private set; }
    public Action<ClipboardSnapshot>? OnOwn { get; init; }
    public void Clear() => Owned = null;
    public ValueTask<PlatformResult> OwnAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Owned = snapshot;
        OnOwn?.Invoke(snapshot);
        return ValueTask.FromResult(PlatformResult.Success());
    }
    public void Dispose() { }
}

/// <summary>
/// The clipboard as Hyprland shows it to wl-paste (#3341). A native Wayland copy is served under
/// its own names. For a selection an X11 owner holds it follows Hyprland's XDataSource.cpp:
/// UTF8_STRING and TEXT are listed under the MIME names, text/plain is always read from TEXT and
/// text/plain;charset=utf-8 from UTF8_STRING, and a target the owner lacks reads as empty with exit 0.
/// </summary>
sealed class FakeHyprlandClipboard : INativeClipboardOwner
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("hw-hyprland-");
    private readonly string _paste;

    public FakeHyprlandClipboard()
    {
        _paste = Script("paste", """
            case "$1" in --list-types) cat "$d/types"; exit 0;; esac
            type="$3"
            if [ -e "$d/x11" ]; then
              case "$type" in
                "text/plain") type=TEXT;;
                "text/plain;charset=utf-8") type=UTF8_STRING;;
              esac
            fi
            file="$d/data/$(printf %s "$type" | tr / _)"
            if [ -e "$file" ]; then cat "$file"; fi
            """);
        var copy = Script("copy", """
            rm -rf "$d/data" "$d/x11"; mkdir "$d/data"; : > "$d/types"
            cat > "$d/text"
            for type in "text/plain" "text/plain;charset=utf-8" TEXT STRING UTF8_STRING; do
              printf '%s\n' "$type" >> "$d/types"
              cp "$d/text" "$d/data/$(printf %s "$type" | tr / _)"
            done
            """);
        Backend = new CommandClipboardBackend(copy, _paste, true, this);
    }

    public CommandClipboardBackend Backend { get; }
    public bool IsAvailable => true;
    public int OfferedCount => File.ReadAllLines(Path.Combine(_directory.FullName, "types")).Length;

    public void UserCopy(Dictionary<string, byte[]> formats) => Publish(formats, x11: false);

    public ValueTask<PlatformResult> OwnAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
    {
        Publish(snapshot.Formats, x11: true);
        return ValueTask.FromResult(PlatformResult.Success());
    }

    public async Task<byte[]> PasteAsync(string format) => (await ExternalProcessRunner.RunAsync(_paste,
        ["--no-newline", "--type", format], null, CancellationToken.None)).Output;
    public async Task<string> PasteTextAsync(string format) =>
        System.Text.Encoding.UTF8.GetString(await PasteAsync(format));

    private void Publish(IReadOnlyDictionary<string, byte[]> formats, bool x11)
    {
        var data = Path.Combine(_directory.FullName, "data");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Directory.CreateDirectory(data);
        foreach (var (format, value) in formats) File.WriteAllBytes(Path.Combine(data, format.Replace('/', '_')), value);
        File.WriteAllLines(Path.Combine(_directory.FullName, "types"), formats.Keys.Select(format => !x11 ? format
            : format switch { "UTF8_STRING" => "text/plain;charset=utf-8", "TEXT" => "text/plain", _ => format }));
        var marker = Path.Combine(_directory.FullName, "x11");
        if (x11) File.WriteAllText(marker, ""); else File.Delete(marker);
    }

    private string Script(string name, string body)
    {
        var path = Path.Combine(_directory.FullName, name);
        File.WriteAllText(path, $"#!/bin/sh\nd='{_directory.FullName}'\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public void Dispose() { if (_directory.Exists) try { _directory.Delete(true); } catch (DirectoryNotFoundException) { } }
}

sealed record DesktopCommandCall(string Executable, IReadOnlyList<string> Arguments, byte[]? Input, TimeSpan Timeout);

/// <summary>A player that runs until Finish, as paplay does until the sound drains (#2453).</summary>
sealed class BlockingDesktopCommandRunner : IDesktopCommandRunner
{
    private readonly TaskCompletionSource<ExternalProcessResult> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManualResetEventSlim Started { get; } = new();
    public string? Executable { get; private set; }
    public IReadOnlyList<string>? Arguments { get; private set; }
    public Task<ExternalProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        byte[]? input, CancellationToken cancellationToken, TimeSpan timeout)
    {
        Executable = executable;
        Arguments = arguments.ToArray();
        Started.Set();
        return _exit.Task;
    }
    public void Finish() => _exit.TrySetResult(new ExternalProcessResult(0, []));
}

sealed class FakeDesktopCommandRunner(params object[] outcomes) : IDesktopCommandRunner
{
    private readonly Queue<object> _outcomes = new(outcomes);
    public List<DesktopCommandCall> Calls { get; } = [];
    // Read from another thread when the call runs off the caller's (#2453): bumped after Calls.Add.
    public int CallCount => Volatile.Read(ref _callCount);
    private int _callCount;
    public Task<ExternalProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        byte[]? input, CancellationToken cancellationToken, TimeSpan timeout)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(new DesktopCommandCall(executable, arguments.ToArray(), input?.ToArray(), timeout));
        Interlocked.Increment(ref _callCount);
        if (!_outcomes.TryDequeue(out var outcome)) throw new InvalidOperationException("No fake command result was configured.");
        if (outcome is Exception exception) return Task.FromException<ExternalProcessResult>(exception);
        return Task.FromResult((ExternalProcessResult)outcome);
    }
}

sealed class FakeCaptureHook(byte[] contents) : IScreenCaptureHook
{
    public PlatformResult? Failure { get; init; }
    public bool Cancel { get; init; }
    public bool UsesPortal { get; init; }
    public UnixFileMode ModeDuringCapture { get; private set; }
    public UnixFileMode DirectoryModeDuringCapture { get; private set; }
    public ScreenCaptureCapabilities GetCapabilities() => new(true, "fake", UsesPortal);
    public ValueTask<PlatformResult> CaptureScreenAsync(string privateDestinationPath,
        CancellationToken cancellationToken = default)
    {
        if (Cancel) cancellationToken.ThrowIfCancellationRequested();
        ModeDuringCapture = File.GetUnixFileMode(privateDestinationPath);
        DirectoryModeDuringCapture = File.GetUnixFileMode(Path.GetDirectoryName(privateDestinationPath)!);
        File.WriteAllBytes(privateDestinationPath, contents);
        return ValueTask.FromResult(Failure ?? PlatformResult.Success());
    }
}

sealed class FakeGlobalShortcutService : IGlobalShortcutService, IShortcutInterferenceSource
{
    public NamedShortcut? Registered { get; private set; }
    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutPressed;
    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutReleased;
    public event EventHandler? Interfered;
    public bool InterferenceArmed { get; private set; }
    public int StartCalls { get; private set; }
    public PlatformResult Start() { StartCalls++; return PlatformResult.Success(); }
    public IReadOnlyDictionary<string, PlatformResult> RegisterShortcuts(IReadOnlyCollection<NamedShortcut> shortcuts)
    { Registered = shortcuts.Single(); return new Dictionary<string, PlatformResult> { [Registered.Name] = PlatformResult.Success() }; }
    public void Emit(string name, bool pressed)
    {
        var shortcut = Registered?.Shortcut ?? new GlobalShortcut(ShortcutModifiers.None, new ShortcutKeyCode("A"));
        var args = new ShortcutTriggeredEventArgs(name, shortcut);
        if (pressed) ShortcutPressed?.Invoke(this, args); else ShortcutReleased?.Invoke(this, args);
    }
    public void EmitInterference() => Interfered?.Invoke(this, EventArgs.Empty);
    public void SetInterferenceArmed(bool armed) => InterferenceArmed = armed;
    public void Clear() => Registered = null;
    public void ResetKeyboardState() { }
    public void Dispose() { }
}

sealed class FakeInteractionShortcutService : IGlobalShortcutService
{
    public IReadOnlyList<NamedShortcut> Current { get; private set; } = [];
    public List<IReadOnlyList<NamedShortcut>> RegistrationHistory { get; } = [];
    public string? FailNextName { get; set; }
    public Action<IReadOnlyCollection<NamedShortcut>>? Registering { get; set; }
    public int StartCalls { get; private set; }
    public PlatformResult StartResult { get; set; } = PlatformResult.Success();
    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutPressed;
    public event EventHandler<ShortcutTriggeredEventArgs>? ShortcutReleased;
    public PlatformResult Start() { StartCalls++; return StartResult; }
    public IReadOnlyDictionary<string, PlatformResult> RegisterShortcuts(IReadOnlyCollection<NamedShortcut> shortcuts)
    {
        var snapshot = shortcuts.ToArray();
        RegistrationHistory.Add(snapshot);
        Current = snapshot.Where(item => item.Name != FailNextName).ToArray();
        var results = snapshot.ToDictionary(
            item => item.Name,
            item => item.Name == FailNextName
                ? PlatformResult.Failure("shortcut.conflict", "The shortcut is already registered.")
                : PlatformResult.Success(),
            StringComparer.Ordinal);
        FailNextName = null;
        Registering?.Invoke(snapshot);
        return results;
    }
    public void Emit(string name, bool pressed)
    {
        var configured = Current.FirstOrDefault(item => item.Name == name);
        if (configured is null) return;
        EmitUnregistered(name, configured.Shortcut, pressed);
    }
    public void EmitUnregistered(string name, GlobalShortcut shortcut, bool pressed = true)
    {
        var args = new ShortcutTriggeredEventArgs(name, shortcut);
        if (pressed) ShortcutPressed?.Invoke(this, args); else ShortcutReleased?.Invoke(this, args);
    }
    public void Clear() => Current = [];
    public void ResetKeyboardState() { }
    public void Dispose() { }
}

sealed class FakeInteractionPushToTalk : IPushToTalkMonitor
{
    public int StartCalls { get; private set; }
    public PushToTalkConfiguration Configuration { get; private set; } = new(PushToTalkMode.Disabled);
    public int ResetToIdleCalls { get; private set; }
    public event EventHandler? Pressed;
    public event EventHandler? Released;
    public event EventHandler? Interfered;
    public void Press() => Pressed?.Invoke(this, EventArgs.Empty);
    public void Release() => Released?.Invoke(this, EventArgs.Empty);
    public void Interfere() => Interfered?.Invoke(this, EventArgs.Empty);
    public void Configure(PushToTalkConfiguration configuration) => Configuration = configuration;
    public void SetDoublePressLock(bool enabled) => Configuration = Configuration with { DoublePressLock = enabled };
    public PlatformResult StartResult { get; set; } = PlatformResult.Success();
    public PlatformResult Start() { StartCalls++; return StartResult; }
    public void Reset() { }
    public void ResetToIdle() => ResetToIdleCalls++;
    public void Dispose() { }
}

sealed class FakeInteractionRecordingSession : IInteractionRecordingSession
{
    public bool Active { get; set; }
    public bool IsActive => Active;
    public bool Processing { get; set; }
    public bool IsProcessing => Active && Processing;
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int CancelCalls { get; private set; }
    public int CancelRequestCalls { get; private set; }
    public bool DeferCancelRequest { get; set; }
    public PlatformResult StartResult { get; set; } = PlatformResult.Success();
    public List<InteractionRecordingKind> StartKinds { get; } = [];
    public ValueTask<PlatformResult> StartAsync(
        InteractionRecordingKind kind,
        CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); StartCalls++; StartKinds.Add(kind); Active = StartResult.IsSuccess; return ValueTask.FromResult(StartResult); }
    public ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); StopCalls++; Active = false; return ValueTask.FromResult(new InteractionStopOutcome(PlatformResult.Success())); }
    public ValueTask CancelAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); CancelCalls++; Active = false; return ValueTask.CompletedTask; }
    public ValueTask<bool> RequestCancelAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelRequestCalls++;
        if (DeferCancelRequest) return ValueTask.FromResult(false);
        CancelCalls++; Active = false;
        return ValueTask.FromResult(true);
    }
}

sealed class FakeInteractionDurationScheduler : IInteractionDurationScheduler
{
    private readonly List<ScheduledInteractionDuration> _scheduled = [];
    private TimeSpan _now;

    public int ScheduledCount => _scheduled.Count;
    public TimeSpan? LastDelay { get; private set; }

    public IDisposable Schedule(TimeSpan delay, Action callback)
    {
        var scheduled = new ScheduledInteractionDuration(_now + delay, callback);
        _scheduled.Add(scheduled);
        LastDelay = delay;
        return scheduled;
    }

    public void Advance(TimeSpan amount)
    {
        _now += amount;
        var due = _scheduled.Where(item => !item.IsDisposed && !item.HasRun && item.Due <= _now).ToArray();
        foreach (var item in due)
        {
            item.HasRun = true;
            item.Callback();
        }
    }

    private sealed class ScheduledInteractionDuration(TimeSpan due, Action callback) : IDisposable
    {
        public TimeSpan Due { get; } = due;
        public Action Callback { get; } = callback;
        public bool HasRun { get; set; }
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }
}

sealed class FakeInteractionTextInjection : ITextInjectionService
{
    public int EndSessionCalls { get; private set; }
    public int RestoreClipboardImmediatelyCalls { get; private set; }
    public List<TimeSpan> ScheduledRestoreDelays { get; } = [];
    public bool IsCapturedTargetAvailable => true;
    public void CaptureTarget() { }
    public void StartSession() { }
    public void EndSession() => EndSessionCalls++;
    public void CancelPendingClipboardRestore() { }
    public void ScheduleClipboardRestore(TimeSpan delay) => ScheduledRestoreDelays.Add(delay);
    public ValueTask<PlatformResult> RestoreClipboardImmediatelyAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); RestoreClipboardImmediatelyCalls++; return ValueTask.FromResult(PlatformResult.Success()); }
    public ValueTask<PlatformResult> CopyToClipboardAsync(string text, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(PlatformResult.Success()); }
    public ValueTask<TextInjectionOutcome> InjectTranscriptAsync(string text, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(TextInjectionOutcome.Pasted); }
    public void Dispose() { }
}

sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;
    public void Post(Action action) => action();
    public ValueTask InvokeAsync(Func<ValueTask> action, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return action(); }
}

sealed class QueuedInteractionUiDispatcher : IUiDispatcher
{
    private readonly Queue<Action> _actions = new();
    public bool CheckAccess() => true;
    public void Post(Action action) => _actions.Enqueue(action);
    public ValueTask InvokeAsync(Func<ValueTask> action, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return action(); }
    public void RunAll()
    {
        while (_actions.TryDequeue(out var action)) action();
    }
}

sealed class FakePushToTalkScheduler : IPushToTalkScheduler
{
    private readonly List<Scheduled> _scheduled = [];
    // A virtual monotonic clock in milliseconds, matching the real scheduler's
    // Environment.TickCount64.
    public ulong NowMs { get; private set; }
    public IDisposable Schedule(TimeSpan delay, Action action)
    { var value = new Scheduled(NowMs + (ulong)delay.TotalMilliseconds, action); _scheduled.Add(value); return value; }
    public void Advance(TimeSpan amount)
    {
        NowMs += (ulong)amount.TotalMilliseconds;
        while (_scheduled.Where(value => !value.Cancelled && value.Due <= NowMs).OrderBy(value => value.Due).FirstOrDefault() is { } next)
        { _scheduled.Remove(next); next.Fire(); }
        _scheduled.RemoveAll(value => value.Cancelled);
    }
    private sealed class Scheduled(ulong due, Action action) : IDisposable
    {
        private Action? _action = action;
        public ulong Due { get; } = due;
        public bool Cancelled => _action is null;
        public void Fire() => Interlocked.Exchange(ref _action, null)?.Invoke();
        public void Dispose() => _action = null;
    }
}

sealed class FakeMachineIdentitySource(byte[]? raw) : IMachineIdentitySource
{
    public byte[]? ReadRaw() => raw?.ToArray();
}

sealed class CyclingStreamingSourceFactory(params IStreamingAudioSource[] sources) : IStreamingAudioSourceFactory
{
    private readonly Queue<IStreamingAudioSource> _sources = new(sources);
    public int OpenCalls { get; private set; }
    public List<string> Devices { get; } = [];
    public bool IsAvailable => true;
    public string Backend => "fake";
    public PlatformResult<IStreamingAudioSource> Open(AudioRecordingOptions options)
    { OpenCalls++; Devices.Add(options.DeviceId); return _sources.TryDequeue(out var source) ? PlatformResult<IStreamingAudioSource>.Success(source)
        : PlatformResult<IStreamingAudioSource>.Failure("fake_empty", "test"); }
}

// A UI thread blocked inside a call: Post queues to the thread's own queue, which nothing drains until
// the call returns. Run guards with a timeout so a deadlock fails the test instead of hanging the runner.
sealed class BlockedContext : SynchronizationContext
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
    public override void Send(SendOrPostCallback d, object? state) => throw new InvalidOperationException("Send on a blocked context.");
    public override SynchronizationContext CreateCopy() => this;
    public static void Run(string what, TimeSpan bound, Action work)
    {
        Exception? error = null; var context = new BlockedContext();
        var thread = new Thread(() =>
        {
            SetSynchronizationContext(context);
            try { work(); } catch (Exception exception) { error = exception; }
            while (context._queue.TryDequeue(out var item)) item.Callback(item.State);
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(bound)) throw new InvalidOperationException($"{what} did not return within {bound.TotalSeconds:0} s on a blocked UI context ({context._queue.Count} posted continuations never ran).");
        if (error is not null) throw error;
    }
}

// Completes terminate and dispose through Task.Yield, which posts the continuation to the caller's context
// exactly as Process.WaitForExitAsync did on the Avalonia UI thread.
sealed class YieldingStreamingAudioSource : IStreamingAudioSource
{
    private readonly BlockingAudioStream _output = new();
    public Stream Output => _output;
    public TaskCompletionSource? TerminateGate { get; init; }
    public int TerminateCalls; public volatile bool Disposed;
    public async ValueTask TerminateAsync(CancellationToken cancellationToken)
    { Interlocked.Increment(ref TerminateCalls); await Task.Yield(); if (TerminateGate is not null) await TerminateGate.Task; _output.Release(); }
    public async ValueTask DisposeAsync() { await Task.Yield(); _output.Dispose(); Disposed = true; }
}

sealed class PumpSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
    public void RunOne()
    {
        var work = _queue.Dequeue(); var prior = Current;
        try { SetSynchronizationContext(this); work.Callback(work.State); }
        finally { SetSynchronizationContext(prior); }
    }
}

sealed class FakeUInput(bool succeeds) : IUInputPasteBackend
{
    public bool IsAvailable => succeeds;
    public int PasteCalls { get; private set; }
    public int PrepareCalls { get; private set; }
    public int ReleaseCalls { get; private set; }
    public bool Disposed { get; private set; }
    public void Prepare() => PrepareCalls++;
    public void Release() => ReleaseCalls++;
    public void Dispose() => Disposed = true;
    public PasteShortcut LastShortcut { get; private set; }
    public PlatformResult Paste(PasteShortcut shortcut)
    {
        PasteCalls++;
        LastShortcut = shortcut;
        return succeeds ? PlatformResult.Success() : PlatformResult.Failure("uinput_unavailable", "test");
    }
}

sealed class ThrowingUInput : IUInputPasteBackend
{
    public bool IsAvailable => true;
    public void Prepare() => throw new IOException("simulated");
    public void Release() => throw new IOException("simulated");
    public void Dispose() => throw new IOException("simulated");
    public PlatformResult Paste(PasteShortcut shortcut) => throw new IOException("simulated");
}

static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition) throw new InvalidOperationException(message ?? "Expected true.");
    }
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }
    public static void Success(PlatformResult result)
    {
        if (result.IsFailure) throw new InvalidOperationException($"{result.Error!.Code}: {result.Error.Message}");
    }
    public static void SequenceEqual(byte[] expected, byte[] actual)
    {
        if (!expected.AsSpan().SequenceEqual(actual)) throw new InvalidOperationException("Byte sequences differ.");
    }
    public static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}

sealed class ModeProbe : IAsyncDisposable
{
    private readonly Process _bus;
    private readonly Process _probe;
    private readonly string? _priorAddress;
    private readonly string? _priorLocale;

    private ModeProbe(Process bus, Process probe, string? priorAddress, string? priorLocale)
    { _bus = bus; _probe = probe; _priorAddress = priorAddress; _priorLocale = priorLocale; }

    public static async Task<ModeProbe?> StartAsync()
    {
        var python = CommandClipboardBackend.FindExecutable("python3");
        var daemon = CommandClipboardBackend.FindExecutable("dbus-daemon");
        if (python is null || daemon is null || !await HasGiAsync(python)) return null;
        var bus = Process.Start(new ProcessStartInfo(daemon, "--session --nofork --print-address")
        { UseShellExecute = false, RedirectStandardOutput = true }) ?? throw new InvalidOperationException("dbus-daemon failed to start");
        var priorAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        var priorLocale = Environment.GetEnvironmentVariable("LC_ALL");
        var address = (await bus.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))?.Trim();
        Assert.True(!string.IsNullOrEmpty(address));
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", address);
        Environment.SetEnvironmentVariable("LC_ALL", "C");
        var script = Path.Combine(AppContext.BaseDirectory, "Assets", "status-notifier-mode-probe.py");
        var probe = Process.Start(new ProcessStartInfo(python, script)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true })
            ?? throw new InvalidOperationException("mode probe failed to start");
        var result = new ModeProbe(bus, probe, priorAddress, priorLocale);
        Assert.Equal("ready", (await result.NextAsync()).GetProperty("event").GetString());
        return result;
    }

    private static async Task<bool> HasGiAsync(string python)
    {
        using var check = Process.Start(new ProcessStartInfo(python, "-c \"import gi; gi.require_version('Gio', '2.0'); from gi.repository import Gio\"")
        { UseShellExecute = false, RedirectStandardError = true });
        if (check is null) return false;
        await check.WaitForExitAsync();
        return check.ExitCode == 0;
    }

    public static string Python => CommandClipboardBackend.FindExecutable("python3")!;
    public static string Helper => Path.Combine(AppContext.BaseDirectory, "DesktopCompanions", "status-notifier.py");

    public async Task<System.Text.Json.JsonElement> NextAsync()
    {
        var line = await _probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))
            ?? throw new InvalidOperationException("mode probe exited");
        var element = System.Text.Json.JsonDocument.Parse(line).RootElement.Clone();
        if (element.GetProperty("event").GetString() == "error")
            throw new InvalidOperationException("mode probe: " + element.GetProperty("detail").GetString());
        return element;
    }

    public async Task<System.Text.Json.JsonElement> SendAsync(string command)
    {
        await _probe.StandardInput.WriteLineAsync(command);
        await _probe.StandardInput.FlushAsync();
        return await NextAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", _priorAddress);
        Environment.SetEnvironmentVariable("LC_ALL", _priorLocale);
        foreach (var process in new[] { _probe, _bus })
        {
            if (!process.HasExited)
                try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } catch { }
            process.Dispose();
        }
    }
}
