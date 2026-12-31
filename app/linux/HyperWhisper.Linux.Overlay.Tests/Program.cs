using System.Reflection;
using System.Globalization;
using System.Xml.Linq;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Linux.Localization;
using HyperWhisper.ModelManagement;

var tests = new (string Name, Func<Task> Run)[]
{
    ("mode labels are bounded and control-free", ModeLabelsAreSanitized),
    ("recording duration and transcribing states advance", RecordingDurationAdvances),
    ("audio levels drive bounded waveform state", AudioLevelsDriveWaveform),
    ("completion outcomes are distinct and transient", CompletionOutcomesAreDistinct),
    ("a text that was not pasted stays with Copy until it is closed or replaced", NotPastedStays),
    ("a recording that cannot be read stays with Retry until it is closed or replaced", RetryStays),
    ("the clean-up is named after the transcription, also over a model load", CleaningUpIsNamed),
    ("cancel confirmation resumes the active recording", CancelConfirmationResumes),
    ("audio level ticks cannot hide a pending cancel confirmation", CancelConfirmationSurvivesLevelTicks),
    ("mode change during a cancel confirmation keeps the confirmation up", ModeChangeKeepsCancelConfirmation),
    ("audio level ticks cannot cut a mode toast short", ModeToastSurvivesLevelTicks),
    ("a duration tick queued before a cancel confirmation cannot paint over it", QueuedDurationTickCannotCoverConfirmation),
    ("a mode toast expiry queued before a cancel confirmation cannot paint over it", QueuedToastExpiryCannotCoverConfirmation),
    ("mode changes replace and resume recording", ModeChangeResumesRecording),
    ("errors are normalized and auto-hide", ErrorsAreNormalized),
    ("expired feedback cannot overwrite its replacement", ExpiredFeedbackCannotOverwriteReplacement),
    ("cancel feedback transitions to hidden", CancelTransitionsToHidden),
    ("render and dispatch failures never escape", FailuresAreBestEffort),
    ("dispose cancels feedback and owns surface lifetime", DisposalIsSafe),
    ("public event API cannot accept content payloads", PublicApiIsContentFree),
    ("mic silence warning shows alongside the live recording face (#2411)", MicSilenceWarningKeepsTheLiveFace),
    ("mic silence warning waits out a cancel prompt (#2411)", MicSilenceWarningWaitsOutPrompts),
    ("mic silence warning is gone when the recording ends or a new one starts (#2411)", MicSilenceWarningEndsWithTheRecording),
    ("placement defaults to safe bottom center", PlacementDefaultsSafely),
    ("placement restores across work areas and scales", PlacementRestoresAcrossScales),
    ("invalid and offscreen placement is clamped", PlacementIsValidatedAndClamped),
    ("placement writes are debounced", PlacementWritesAreDebounced),
    ("placement persists in the private config store", PlacementRoundTripsPrivately),
    ("placement store failures are isolated", PlacementStoreFailuresAreIsolated),
    ("overlay interaction policy cannot activate or focus", OverlayDoesNotActivate),
    ("COSMIC maps the overlay override-redirect; every other desktop keeps the window-manager hints", OverlayStackingFollowsDesktop),
    ("only Hyprland lets the pointer give the overlay the keyboard focus (#3349)", PointerTakesFocusOnHyprlandOnly),
    ("override-redirect overlay drags by the pointer delta in screen pixels", OverrideRedirectDragFollowsPointer),
    ("error toast message is readable in full", ErrorToastMessageIsFullyReadable),
    ("error toast message can be selected, so a URL in it can be copied (#2632)", ErrorToastSelectableMessageTests.MessageCanBeSelected),
    ("model load ledger: begin marks a load, end clears it (#3151)", ModelLoadBeginEnd),
    ("model load ledger: overlapping loads stay loading until the last ends (#3151)", ModelLoadOverlapping),
    ("model load ledger: a repeated or stale end is ignored and raises nothing (#3151)", ModelLoadRepeatedEndIgnored),
    ("model load ledger: Changed sees the new state, and a throwing listener cannot break a load (#3151)", ModelLoadChangedSeesState),
    ("model load ledger: concurrent begin/end from many threads stays consistent (#3151)", ModelLoadConcurrency),
    ("transcribing reads Loading model while a local model cold-loads (#3151)", TranscribingShowsLoadingModel),
    ("a load that starts or ends mid-transcription repaints on the UI dispatcher (#3151)", ModelLoadChangeRepaintsOnDispatcher),
    ("a model load never overwrites another status (#3151)", ModelLoadNeverOverwritesOtherStatus),
    ("dispose unsubscribes from the model load ledger (#3151)", DisposeUnsubscribesFromModelLoads),
};

var failed = 0;
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception exception) { failed++; Console.Error.WriteLine($"FAIL {test.Name}: {exception.Message}"); }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} overlay tests passed");
return failed == 0 ? 0 : 1;

static Task ModeLabelsAreSanitized()
{
    var label = LinuxOverlayModeLabel.Create("  Hyper\0\r\nMode " + new string('x', 100));
    Assert(label.Value.Length <= LinuxOverlayModeLabel.MaximumCharacters, "mode label exceeded its bound");
    Assert(!label.Value.Any(char.IsControl), "mode label retained control characters");
    Assert(LinuxOverlayModeLabel.Create("\0\r").Value == "Default", "empty label did not use safe fallback");
    return Task.CompletedTask;
}

static Task RecordingDurationAdvances()
{
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    using var fixture = OverlayFixture.Create(() => now);
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Hyper"));
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.Recording, "recording was not shown");
    Assert(fixture.ViewModel.DurationText == "00:00", "recording did not start at zero");
    now = now.AddSeconds(65);
    fixture.Controller.TickDuration();
    Assert(fixture.ViewModel.DurationText == "01:05", "recording duration was formatted incorrectly");
    fixture.Controller.ShowTranscribing();
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.Transcribing, "transcribing was not shown");
    Assert(fixture.ViewModel.StatusText == TestText.Get("recording.state.transcribing"), "transcribing text drifted");
    return Task.CompletedTask;
}

static Task AudioLevelsDriveWaveform()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.UpdateAudioLevel(.2f);
    // The macOS mapping: dBFS from -60 (0) to 0 (1), so .2 (-14 dBFS) reads about .77.
    Assert(fixture.ViewModel.AudioLevel > .75 && fixture.ViewModel.AudioLevel < .78,
        "real recorder level was not mapped from dBFS like macOS");
    fixture.Controller.UpdateAudioLevel(.0794f);
    Assert(fixture.ViewModel.AudioLevel > .62 && fixture.ViewModel.AudioLevel < .645,
        "normal speech (-22 dBFS) did not read as a mid-to-tall level");
    fixture.Controller.UpdateAudioLevel(.0005f);
    Assert(fixture.ViewModel.AudioLevel == 0, "a level under -60 dBFS was not silence");
    fixture.Controller.UpdateAudioLevel(float.PositiveInfinity);
    Assert(fixture.ViewModel.AudioLevel == 0, "non-finite recorder level escaped normalization");
    fixture.Controller.UpdateAudioLevel(100);
    Assert(fixture.ViewModel.AudioLevel == 1, "waveform level exceeded its visual bound");
    return Task.CompletedTask;
}

static async Task CompletionOutcomesAreDistinct()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.Pasted);
    Assert(fixture.ViewModel.IsPasted, "pasted completion was not shown");
    fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.ShownInApp);
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.Hidden, "a setup trial claimed that its text went somewhere");
    fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.Copied);
    Assert(fixture.ViewModel.IsCopied, "copied completion was not shown");
    fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.SecureField);
    Assert(fixture.ViewModel.IsSecureField
        && fixture.ViewModel.StatusText == TestText.Get("linux.overlay.secure_field"),
        "secure-field protection was not distinguished");
    // #1703: a failed clipboard write shows an error, never "Copied!".
    fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.CopyFailed);
    Assert(fixture.ViewModel.IsError && !fixture.ViewModel.IsCopied
        && fixture.ViewModel.StatusText == TestText.Get("linux.overlay.error.copy"),
        "a failed copy was not shown as an error");
    Assert(fixture.Delay.LatestDuration == TimeSpan.FromSeconds(8), "a failed copy did not stay up as long as an error");
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.State == LinuxRecordingOverlayState.Hidden);
}

static async Task NotPastedStays()
{
    foreach (var completion in new[] { LinuxRecordingOverlayCompletion.Copied, LinuxRecordingOverlayCompletion.SecureField })
    {
        using var fixture = OverlayFixture.Create();
        fixture.Controller.ShowTranscribing();
        fixture.Controller.ShowCompletion(completion);
        Assert(fixture.ViewModel.IsNotPasted && fixture.ViewModel.CopyText == TestText.Get("recording.copy.copied"),
            $"{completion}: the bar does not say that the text was copied");
        Assert(fixture.Delay.LatestDuration == TimeSpan.FromMilliseconds(1500), $"{completion}: 'Copied!' does not last 1.5 s");
        fixture.Delay.CompleteLatest();
        await WaitUntil(() => fixture.ViewModel.CopyText == TestText.Get("common.copy"));
        Assert(fixture.ViewModel.IsNotPasted, $"{completion}: the bar closed by itself");
        fixture.Controller.ConfirmCopied();
        Assert(fixture.ViewModel.CopyText == TestText.Get("recording.copy.copied"), $"{completion}: Copy was not confirmed");
        // A mode toast covers it for a moment only.
        fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Email"));
        fixture.Delay.CompleteLatest();
        await WaitUntil(() => fixture.ViewModel.IsNotPasted);
        fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
        fixture.Controller.ConfirmCopied();
        Assert(fixture.ViewModel.IsRecording, $"{completion}: a late Copy painted over a new recording");
        fixture.Controller.ShowCompletion(completion);
        fixture.Controller.Hide();
        Assert(!fixture.ViewModel.IsVisible, $"{completion}: Close did not hide the bar");
    }
}

static async Task RetryStays()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowRetry();
    Assert(fixture.ViewModel.IsRetry && fixture.ViewModel.StatusText == TestText.Get("recording.retry.pending"), "Retry was not offered");
    fixture.Controller.ConfirmCopied();
    Assert(fixture.ViewModel.IsRetry && fixture.ViewModel.CopyText.Length == 0, "a late Copy changed the Retry bar");
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Email"));
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.IsRetry);
    fixture.Controller.ShowTranscribing();
    Assert(fixture.ViewModel.IsTranscribing, "the retry did not show that it runs");
}

static Task CleaningUpIsNamed()
{
    var activity = new LocalModelLoadActivity();
    using var fixture = OverlayFixture.Create(modelLoads: activity);
    fixture.Controller.ShowCleaningUp();
    Assert(!fixture.ViewModel.IsVisible, "a clean-up without a dictation was shown");
    fixture.Controller.ShowTranscribing();
    fixture.Controller.ShowCleaningUp();
    Assert(fixture.ViewModel.IsTranscribing && fixture.ViewModel.StatusText == TestText.Get("recording.state.enhancing"), "the clean-up was not named");
    var token = activity.Begin("local");
    Assert(fixture.ViewModel.StatusText == TestText.Get("recording.state.enhancing"), "a model load hid the clean-up");
    activity.End(token);
    fixture.Controller.ShowTranscribing();
    Assert(fixture.ViewModel.StatusText == TestText.Get("recording.state.transcribing"), "the next dictation still reads as a clean-up");
    fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.Pasted);
    fixture.Controller.ShowCleaningUp();
    Assert(fixture.ViewModel.IsPasted, "a late clean-up painted over the result");
    return Task.CompletedTask;
}

static Task CancelConfirmationResumes()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.ShowCancelConfirmation();
    Assert(fixture.ViewModel.IsCancelConfirmation, "cancel confirmation was not shown");
    fixture.Controller.DismissCancelConfirmation();
    Assert(fixture.ViewModel.IsRecording, "dismissed confirmation did not resume recording");
    return Task.CompletedTask;
}

static Task CancelConfirmationSurvivesLevelTicks()
{
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    using var fixture = OverlayFixture.Create(() => now);
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    now = now.AddSeconds(20);
    fixture.Controller.TickDuration();
    fixture.Controller.ShowCancelConfirmation();
    Assert(fixture.ViewModel.IsCancelConfirmation, "cancel confirmation was not shown");
    // About 1 s of recorder level ticks, plus a duration tick, while the user decides (#1245).
    for (var tick = 0; tick < 50; tick++)
    {
        fixture.Controller.UpdateAudioLevel(.05f + tick % 5 * .01f);
        Assert(fixture.ViewModel.IsCancelConfirmation, $"level tick {tick} painted over the cancel confirmation");
    }
    now = now.AddSeconds(1);
    fixture.Controller.TickDuration();
    Assert(fixture.ViewModel.IsCancelConfirmation, "duration tick painted over the cancel confirmation");
    fixture.Controller.UpdateAudioLevel(.2f);
    fixture.Controller.DismissCancelConfirmation();
    Assert(fixture.ViewModel.IsRecording, "dismissed confirmation did not resume recording");
    Assert(fixture.ViewModel.AudioLevel > .75 && fixture.ViewModel.AudioLevel < .78,
        "resumed recording did not show the latest level");
    fixture.Controller.UpdateAudioLevel(.1f);
    Assert(fixture.ViewModel.IsRecording && fixture.ViewModel.AudioLevel > .65 && fixture.ViewModel.AudioLevel < .68,
        "level ticks did not drive the waveform after the confirmation was dismissed");

    // A recording that ends with the confirmation still up must not leave the next one frozen.
    fixture.Controller.ShowCancelConfirmation();
    fixture.Controller.Hide();
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.UpdateAudioLevel(.2f);
    Assert(fixture.ViewModel.IsRecording && fixture.ViewModel.AudioLevel > .6,
        "a confirmation left pending by the last recording froze the next one");
    return Task.CompletedTask;
}

static Task ModeChangeKeepsCancelConfirmation()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.ShowCancelConfirmation();
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Coding"));
    // The toast would hide the Yes/No buttons while the session still holds the prompt open.
    Assert(fixture.ViewModel.IsCancelConfirmation, "a mode change hid a pending cancel confirmation");
    // No toast was shown, so no toast expiry may be waiting to repaint over the confirmation later.
    Assert(fixture.Delay.PendingCount == 0, "a mode change during a cancel confirmation scheduled a toast expiry");
    fixture.Controller.UpdateAudioLevel(.2f);
    Assert(fixture.ViewModel.IsCancelConfirmation, "the cancel confirmation did not stay up after a mode change");
    fixture.Controller.DismissCancelConfirmation();
    Assert(fixture.ViewModel.IsRecording && fixture.ViewModel.ModeText == "Coding",
        "dismissed confirmation did not resume the recording in the new mode");

    // A toast shown before the confirmation must not expire into it, or into the resumed recording.
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Draft"));
    Assert(fixture.ViewModel.IsModeChanged && fixture.Delay.PendingCount == 1, "the mode toast did not start its expiry");
    fixture.Controller.ShowCancelConfirmation();
    Assert(fixture.ViewModel.IsCancelConfirmation, "cancel confirmation did not replace the mode toast");
    Assert(fixture.Delay.PendingCount == 0, "the replaced mode toast kept its expiry running under the cancel confirmation");
    fixture.Controller.DismissCancelConfirmation();
    Assert(fixture.ViewModel.IsRecording && fixture.ViewModel.ModeText == "Draft" && fixture.Delay.PendingCount == 0,
        "dismissed confirmation did not resume the recording, or left a toast expiry pending");
    return Task.CompletedTask;
}

static async Task ModeToastSurvivesLevelTicks()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Coding"));
    for (var tick = 0; tick < 50; tick++)
    {
        fixture.Controller.UpdateAudioLevel(.05f + tick % 5 * .01f);
        Assert(fixture.ViewModel.IsModeChanged, $"level tick {tick} cut the mode toast short");
    }
    fixture.Controller.TickDuration();
    Assert(fixture.ViewModel.IsModeChanged, "duration tick cut the mode toast short");
    fixture.Controller.UpdateAudioLevel(.2f);
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.IsRecording);
    Assert(fixture.ViewModel.ModeText == "Coding" && fixture.ViewModel.AudioLevel > .75 && fixture.ViewModel.AudioLevel < .78,
        "recording did not resume with the new mode and the latest level");
}

static Task QueuedDurationTickCannotCoverConfirmation()
{
    var viewModel = new LinuxRecordingOverlayViewModel();
    var dispatcher = new QueueingDispatcher();
    using var controller = new LinuxRecordingOverlayController(viewModel, dispatcher, new FakeSurface(),
        new FakeDelay(), () => DateTimeOffset.UtcNow, false, TestText.Get);
    controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    // The duration Timer runs on the threadpool, so its paint waits in the UI queue...
    dispatcher.Inline = false;
    controller.TickDuration();
    Assert(dispatcher.Pending == 1, "duration tick did not post a paint");
    // ...while Cancel, on the UI thread, paints the confirmation at once.
    dispatcher.Inline = true;
    controller.ShowCancelConfirmation();
    Assert(viewModel.IsCancelConfirmation, "cancel confirmation was not shown");
    dispatcher.Drain();
    Assert(viewModel.IsCancelConfirmation, "a queued duration tick painted Recording over the cancel confirmation");
    return Task.CompletedTask;
}

static async Task QueuedToastExpiryCannotCoverConfirmation()
{
    var viewModel = new LinuxRecordingOverlayViewModel();
    var dispatcher = new QueueingDispatcher();
    var delay = new FakeDelay();
    using var controller = new LinuxRecordingOverlayController(viewModel, dispatcher, new FakeSurface(),
        delay, () => DateTimeOffset.UtcNow, false, TestText.Get);
    controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Coding"));
    dispatcher.Inline = false;
    delay.CompleteLatest();
    await WaitUntil(() => dispatcher.Pending == 1);
    dispatcher.Inline = true;
    controller.ShowCancelConfirmation();
    Assert(viewModel.IsCancelConfirmation, "cancel confirmation was not shown");
    dispatcher.Drain();
    Assert(viewModel.IsCancelConfirmation, "a queued mode-toast expiry painted over the cancel confirmation");
    controller.DismissCancelConfirmation();
    dispatcher.Drain();
    Assert(viewModel.IsRecording && viewModel.ModeText == "Coding", "dismiss did not resume the recording");
}

static async Task ModeChangeResumesRecording()
{
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    using var fixture = OverlayFixture.Create(() => now);
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    now = now.AddSeconds(3);
    fixture.Controller.TickDuration();
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Draft"));
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.ModeChanged, "mode toast was not shown");
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Coding"));
    Assert(fixture.ViewModel.ModeText == "Coding", "mode name was lost");
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.State == LinuxRecordingOverlayState.Recording);
    Assert(fixture.ViewModel.ModeText == "Coding" && fixture.ViewModel.DurationText == "00:03",
        "recording did not resume after mode toast");
}

static async Task ErrorsAreNormalized()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowError(LinuxRecordingOverlayError.NoSpeechDetected, 9.1);
    Assert(fixture.ViewModel.StatusText == $"No speech detected · {9.1} credits", "silent charge was hidden");
    fixture.Controller.ShowError(LinuxRecordingOverlayError.NoSpeechDetected, 0);
    Assert(fixture.ViewModel.StatusText == TestText.Get("linux.overlay.error.no_speech"), "free silence showed a charge");
    fixture.Controller.ShowError(LinuxRecordingOverlayError.ProviderUnavailable);
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.Error, "error was not shown");
    Assert(fixture.ViewModel.StatusText == TestText.Get("linux.overlay.error.provider"), "error text was not normalized");
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.State == LinuxRecordingOverlayState.Hidden);
}

static async Task ExpiredFeedbackCannotOverwriteReplacement()
{
    var viewModel = new LinuxRecordingOverlayViewModel();
    var surface = new FakeSurface();
    var delay = new FakeDelay();
    using var dispatcher = new BlockingDispatcher();
    using var controller = new LinuxRecordingOverlayController(viewModel, dispatcher, surface,
        delay, () => DateTimeOffset.UtcNow, false, TestText.Get);
    controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Old"));
    var oldTimer = delay.Latest ?? throw new InvalidOperationException("old timer was not created");

    dispatcher.BlockNextPost();
    var replacement = Task.Run(() => controller.ShowError(LinuxRecordingOverlayError.RecordingFailed));
    Assert(dispatcher.WaitUntilBlocked(), "replacement render did not enter the race gate");
    _ = oldTimer.TrySetResult();
    await Task.Delay(50);
    Assert(viewModel.State == LinuxRecordingOverlayState.Error,
        "expired feedback overwrote the replacement state");
    dispatcher.Release();
    await replacement;
    Assert(viewModel.State == LinuxRecordingOverlayState.Error,
        "replacement state changed after its timer was installed");
}

static async Task CancelTransitionsToHidden()
{
    using var fixture = OverlayFixture.Create();
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.Cancel();
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.Cancelled, "cancel feedback was not shown");
    Assert(fixture.ViewModel.StatusText == "Recording cancelled", "recording cancellation text changed");
    fixture.Controller.Cancel(fileTranscription: true);
    Assert(fixture.ViewModel.StatusText == "File transcription cancelled", "file cancellation named a recording");
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.State == LinuxRecordingOverlayState.Hidden);
}

static Task FailuresAreBestEffort()
{
    var viewModel = new LinuxRecordingOverlayViewModel();
    using (var controller = new LinuxRecordingOverlayController(viewModel, new ImmediateDispatcher(),
        new ThrowingSurface(), new FakeDelay(), () => DateTimeOffset.UtcNow, false, TestText.Get))
        controller.ShowRecording(LinuxOverlayModeLabel.Create("Safe"));
    Assert(viewModel.State == LinuxRecordingOverlayState.Recording, "surface failure prevented state transition");

    using var dispatchFailure = new LinuxRecordingOverlayController(new(), new ThrowingDispatcher(),
        new FakeSurface(), new FakeDelay(), () => DateTimeOffset.UtcNow, false, TestText.Get);
    dispatchFailure.ShowTranscribing();
    dispatchFailure.Hide();
    return Task.CompletedTask;
}

static Task DisposalIsSafe()
{
    var fixture = OverlayFixture.Create();
    fixture.Controller.ShowError(LinuxRecordingOverlayError.Unknown);
    fixture.Controller.Dispose();
    fixture.Controller.Dispose();
    fixture.Delay.CompleteLatest();
    Assert(fixture.Surface.DisposeCalls == 1 && fixture.Surface.HideCalls >= 1,
        "surface lifetime was not owned idempotently");
    fixture.Dispose();
    return Task.CompletedTask;
}

static Task PublicApiIsContentFree()
{
    var forbidden = new[] { typeof(string), typeof(byte[]), typeof(Stream), typeof(ReadOnlyMemory<byte>) };
    var methods = typeof(LinuxRecordingOverlayController).GetMethods(BindingFlags.Instance | BindingFlags.Public)
        .Where(method => method.DeclaringType == typeof(LinuxRecordingOverlayController) && !method.IsSpecialName);
    foreach (var parameter in methods.SelectMany(method => method.GetParameters()))
        Assert(!forbidden.Contains(parameter.ParameterType), $"content-bearing parameter leaked: {parameter.ParameterType}");
    Assert(methods.Select(method => method.Name).Order().SequenceEqual(
        new[] { "Cancel", "DismissCancelConfirmation", "Dispose", "Hide", "ShowCancelConfirmation",
            "ShowCompletion", "ShowError", "ShowModeChanged", "ShowRecording",
            "ShowTranscribing", "UpdateAudioLevel",
            "ShowMicSilence", "HideMicSilence", "ShowCleaningUp", "ShowRetry", "ConfirmCopied" }.Order()),
        "controller public event surface drifted");
    return Task.CompletedTask;
}

static Task MicSilenceWarningKeepsTheLiveFace()
{
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    using var fixture = OverlayFixture.Create(() => now);
    var recording = TestText.Get("linux.overlay.recording");
    // Before any recording there is no live face to warn on.
    fixture.Controller.ShowMicSilence(LinuxOverlayMicrophoneLabel.Create("USB Mic"));
    Assert(!fixture.ViewModel.IsVisible && !fixture.ViewModel.IsMicSilent, "a warning showed with no recording");

    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.UpdateAudioLevel(.1f);
    now = now.AddSeconds(2);
    fixture.Controller.TickDuration();
    fixture.Controller.ShowMicSilence(LinuxOverlayMicrophoneLabel.Create("USB Mic"));
    Assert(fixture.ViewModel.IsRecording, "the warning replaced the recording face instead of joining it");
    Assert(fixture.ViewModel.StatusText == "No sound from USB Mic",
        $"the warning read '{fixture.ViewModel.StatusText}', not 'No sound from USB Mic'");
    Assert(fixture.ViewModel.IsMicSilent && fixture.ViewModel.StatusForeground == "#FFFFC107",
        $"the warning is not amber: {fixture.ViewModel.StatusForeground}");
    Assert(fixture.ViewModel.ModeText == "Default" && fixture.ViewModel.DurationText == "00:02"
        && fixture.ViewModel.AudioLevel > 0, "the mode, duration or levels left the live face with the warning");

    // Level and duration ticks keep it up; it stays one line, whatever the name.
    now = now.AddSeconds(1);
    fixture.Controller.TickDuration();
    fixture.Controller.UpdateAudioLevel(0);
    Assert(fixture.ViewModel.IsMicSilent && fixture.ViewModel.DurationText == "00:03", "a tick dropped the warning");

    fixture.Controller.HideMicSilence();
    Assert(fixture.ViewModel.IsRecording && !fixture.ViewModel.IsMicSilent && fixture.ViewModel.StatusText == recording
        && fixture.ViewModel.StatusForeground == "#E6FFFFFF", "sound did not bring the recording status back");

    // A nameless device still reads as a sentence; control characters never reach the pill.
    fixture.Controller.ShowMicSilence(LinuxOverlayMicrophoneLabel.Create("  \r\n "));
    Assert(fixture.ViewModel.StatusText == "No sound from " + TestText.Get("menu.microphone"),
        $"a nameless device read '{fixture.ViewModel.StatusText}'");
    var label = LinuxOverlayMicrophoneLabel.Create("Mic\0\nArray " + new string('x', 200));
    Assert(label.Value.Length == LinuxOverlayMicrophoneLabel.MaximumCharacters && !label.Value.Any(char.IsControl),
        $"the microphone label was not bounded and control-free: {label.Value.Length}");
    return Task.CompletedTask;
}

static async Task MicSilenceWarningWaitsOutPrompts()
{
    using var fixture = OverlayFixture.Create();
    // A cancel prompt keeps its face; the warning is back when the prompt is dismissed.
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    fixture.Controller.ShowCancelConfirmation();
    fixture.Controller.ShowMicSilence(LinuxOverlayMicrophoneLabel.Create("USB Mic"));
    Assert(fixture.ViewModel.IsCancelConfirmation && !fixture.ViewModel.IsMicSilent,
        "the warning painted over the cancel prompt");
    fixture.Controller.DismissCancelConfirmation();
    Assert(fixture.ViewModel.IsRecording && fixture.ViewModel.IsMicSilent, "the warning did not return with the live face");

    // A mode toast likewise.
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Email"));
    Assert(fixture.ViewModel.IsModeChanged && !fixture.ViewModel.IsMicSilent, "the warning painted over the mode toast");
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.State == LinuxRecordingOverlayState.Recording);
    Assert(fixture.ViewModel.IsMicSilent, "the warning did not return after the mode toast");
}

static Task MicSilenceWarningEndsWithTheRecording()
{
    using var fixture = OverlayFixture.Create();
    foreach (var end in new Action[]
    {
        fixture.Controller.ShowTranscribing,
        fixture.Controller.Cancel,
        fixture.Controller.Hide,
        () => fixture.Controller.ShowError(LinuxRecordingOverlayError.RecordingFailed),
        () => fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.Pasted),
    })
    {
        fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
        fixture.Controller.ShowMicSilence(LinuxOverlayMicrophoneLabel.Create("USB Mic"));
        end();
        Assert(!fixture.ViewModel.IsMicSilent && !fixture.ViewModel.StatusText.Contains("USB Mic"),
            $"the warning outlived the recording into {fixture.ViewModel.State}");
        // A warning that arrives after the recording ended is ignored.
        fixture.Controller.ShowMicSilence(LinuxOverlayMicrophoneLabel.Create("USB Mic"));
        Assert(!fixture.ViewModel.IsMicSilent, $"a late warning painted over {fixture.ViewModel.State}");
        // The next recording starts clean.
        fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
        Assert(!fixture.ViewModel.IsMicSilent && fixture.ViewModel.StatusText == TestText.Get("linux.overlay.recording"),
            "a new recording kept the last recording's warning");
    }
    return Task.CompletedTask;
}

static Task PlacementDefaultsSafely()
{
    var point = LinuxOverlayPlacementCalculator.Restore(null, new(100, 200, 1920, 1040), 260, 52, 1);
    Assert(point == new LinuxOverlayPixelPoint(930, 1168), $"unexpected default placement: {point}");
    return Task.CompletedTask;
}

static Task PlacementRestoresAcrossScales()
{
    var stored = new LinuxOverlayPlacement(.25, .75);
    var normal = LinuxOverlayPlacementCalculator.Restore(stored, new(0, 0, 1920, 1080), 260, 52, 1);
    var scaled = LinuxOverlayPlacementCalculator.Restore(stored, new(1920, -100, 2560, 1440), 390, 78, 1.5);
    Assert(normal == new LinuxOverlayPixelPoint(415, 771), "normal-scale ratio drifted");
    Assert(scaled == new LinuxOverlayPixelPoint(2462, 922), $"scaled ratio drifted: {scaled}");
    var captured = LinuxOverlayPlacementCalculator.Capture(scaled, new(1920, -100, 2560, 1440), 390, 78);
    Assert(Math.Abs(captured.XRatio - .25) < .001 && Math.Abs(captured.YRatio - .75) < .001,
        "scaled placement did not round-trip");
    return Task.CompletedTask;
}

static Task PlacementIsValidatedAndClamped()
{
    var area = new LinuxOverlayPixelRect(-1000, 50, 800, 600);
    var invalid = LinuxOverlayPlacementCalculator.Restore(new(double.NaN, 20), area, 260, 52, 1);
    Assert(invalid.X == -730 && invalid.Y >= area.Y && invalid.Y + 52 <= area.Bottom,
        "invalid placement did not fall back within the work area");
    var left = LinuxOverlayPlacementCalculator.Capture(new(-9000, -9000), area, 260, 52);
    var right = LinuxOverlayPlacementCalculator.Capture(new(9000, 9000), area, 260, 52);
    Assert(left == new LinuxOverlayPlacement(0, 0) && right == new LinuxOverlayPlacement(1, 1),
        "offscreen position was not clamped");
    return Task.CompletedTask;
}

static Task PlacementWritesAreDebounced()
{
    var store = new FakePlacementStore();
    var scheduler = new FakePlacementScheduler();
    using var persistence = new LinuxOverlayPlacementPersistence(store, TimeSpan.FromMilliseconds(1), scheduler.Schedule);
    persistence.SaveDebounced(new(.1, .2));
    persistence.SaveDebounced(new(.3, .4));
    Assert(scheduler.PendingCount == 1 && store.Saves.Count == 0, "drag writes were not coalesced");
    scheduler.CompleteLatest();
    Assert(store.Saves.SequenceEqual(new[] { new LinuxOverlayPlacement(.3, .4) }), "latest placement was not saved");
    return Task.CompletedTask;
}

static Task PlacementStoreFailuresAreIsolated()
{
    var scheduler = new FakePlacementScheduler();
    using var persistence = new LinuxOverlayPlacementPersistence(new ThrowingPlacementStore(),
        TimeSpan.Zero, scheduler.Schedule);
    Assert(persistence.LoadBestEffort() is null, "failed load escaped or returned data");
    persistence.SaveDebounced(new(.5, .5));
    scheduler.CompleteLatest();
    return Task.CompletedTask;
}

static Task PlacementRoundTripsPrivately()
{
    var root = Path.Combine(Path.GetTempPath(), "hyperwhisper-overlay-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new JsonLinuxOverlayPlacementStore(root);
        var expected = new LinuxOverlayPlacement(.125, .875);
        store.Save(expected);
        Assert(store.Load() == expected, "placement did not survive a config-store round trip");
        if (!OperatingSystem.IsWindows())
        {
            var path = Path.Combine(root, "hyperwhisper", "overlay-placement.json");
            var mode = File.GetUnixFileMode(path);
            Assert((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead
                | UnixFileMode.OtherWrite)) == 0, "placement config was readable by another user");
        }
    }
    finally { try { Directory.Delete(root, true); } catch { } }
    return Task.CompletedTask;
}

static Task OverlayDoesNotActivate()
{
    Assert(!LinuxOverlayInteractionPolicy.ShowActivated && !LinuxOverlayInteractionPolicy.Focusable,
        "overlay interaction policy could steal the dictated target");
    return Task.CompletedTask;
}

static Task OverlayStackingFollowsDesktop()
{
    foreach (var desktop in new[] { "COSMIC", "cosmic", "pop:COSMIC", "COSMIC:GNOME" })
        Assert(LinuxOverlayStackingPolicy.Choose(desktop) == LinuxOverlayStacking.OverrideRedirect,
            $"'{desktop}' did not map the overlay override-redirect");
    foreach (var desktop in new[] { null, "", "  ", "GNOME", "ubuntu:GNOME", "KDE", "pop:GNOME", "XFCE", "X-Cinnamon",
                 "sway", "Hyprland", "MATE", "Unity" })
        Assert(LinuxOverlayStackingPolicy.Choose(desktop) == LinuxOverlayStacking.WindowManagerHints,
            $"'{desktop}' left the window-manager hints path");
    // Of the desktops with a window manager, only Hyprland ignores a request to move the overlay (#3350).
    Assert(LinuxOverlayStackingPolicy.IgnoresMoveRequests("Hyprland"), "the overlay would not move itself on Hyprland");
    foreach (var desktop in new[] { null, "", "GNOME", "ubuntu:GNOME", "KDE", "XFCE", "sway" })
        Assert(!LinuxOverlayStackingPolicy.IgnoresMoveRequests(desktop), $"'{desktop}' no longer moves the overlay itself");
    return Task.CompletedTask;
}

static Task PointerTakesFocusOnHyprlandOnly()
{
    foreach (var desktop in new[] { "Hyprland", "hyprland", "Hyprland:wlroots" })
        Assert(LinuxOverlayFocusPolicy.PointerTakesFocus(desktop), $"'{desktop}' would keep the focus on the overlay");
    foreach (var desktop in new[] { null, "", "GNOME", "ubuntu:GNOME", "KDE", "COSMIC", "XFCE", "sway" })
        Assert(!LinuxOverlayFocusPolicy.PointerTakesFocus(desktop), $"'{desktop}' would hide the overlay before a paste");
    return Task.CompletedTask;
}

static Task OverrideRedirectDragFollowsPointer()
{
    var moved = LinuxOverlayStackingPolicy.DragTo(new(100, 900), new(150, 915), new(1910, 40));
    Assert(moved == new LinuxOverlayPixelPoint(1860, 25), "drag did not keep the grab point under the pointer");
    var back = LinuxOverlayStackingPolicy.DragTo(new(2000, 50), new(2010, 60), new(-5, 70));
    Assert(back == new LinuxOverlayPixelPoint(-15, 60), "drag across a left monitor lost negative coordinates");
    return Task.CompletedTask;
}

/// <summary>
/// The CHEAP half of #669's guard, and deliberately not the whole of it. This suite has no
/// display, so it can only read the markup; the measured guard — which is what catches a cap
/// arriving from a style, from a child element, from the constructor, or from the Grid column
/// beside the message — is ErrorToastLayoutFailureAsync in MainWindow, run by
/// app/linux/scripts/run-ui-smoke.sh. What this still earns its place for is the mistake that
/// harness cannot report clearly: the attribute simply being deleted, named here so the failure
/// says which attribute and what it was set to instead of a pixel measurement.
///
/// Every clause is its own assertion, and every one prints the offending value: a MaxHeight of 9
/// and a MaxHeight of 130 are different mistakes from a MaxHeight that is missing.
/// </summary>
static Task ErrorToastMessageIsFullyReadable()
{
    XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
    var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "OverlaySurface",
        "LinuxErrorToastWindow.axaml"));
    var message = document.Root?.Descendants()
        .FirstOrDefault(element => element.Attribute(x + "Name")?.Value == "ToastMessage");
    Assert(message is not null, "the error toast has no ToastMessage element to show a failure in");
    Assert(message?.Attribute("MaxWidth") is null,
        "the error toast message is width-capped again, so \"A HyperWhisper account key is required.\""
        + " renders clipped and the user cannot see what to do");
    Assert(message?.Attribute("TextWrapping")?.Value == "Wrap",
        "the error toast message does not wrap, so every failure longer than one line is cut off");
    Assert(message?.Attribute("TextTrimming")?.Value == "CharacterEllipsis",
        "the error toast message lost its ellipsis, so an extreme failure overflows the toast silently");
    var maxHeight = message?.Attribute("MaxHeight")?.Value;
    Assert(maxHeight is not null,
        "the error toast message has no MaxHeight at all, so a runaway provider exception grows the"
        + " toast without limit instead of ellipsizing its last line");
    Assert(double.TryParse(maxHeight, NumberStyles.Float, CultureInfo.InvariantCulture,
            out var height), $"the error toast message's MaxHeight is not a number: \"{maxHeight}\"");
    // Pinned, not bounded. A range accepts both of this attribute's real failure modes: a typo of
    // 9 for 90 clips the message to a sliver -- strictly worse than the 200px width cap #669
    // removed -- and drift upwards breaks the Windows parity this file's header asserts.
    // app/windows/HyperWhisper/Views/Windows/ErrorToastWindow.xaml ships MaxHeight="90".
    Assert(height == 90, $"the error toast message caps its height at {height}, not the 90 Windows"
        + " ships: below that a failure is clipped to a sliver, above it the two heads disagree");
    return Task.CompletedTask;
}

static Task ModelLoadBeginEnd()
{
    var activity = new LocalModelLoadActivity();
    var changes = 0;
    activity.Changed += (_, _) => changes++;
    Assert(!activity.IsLoading, "a fresh ledger reported a load");
    var token = activity.Begin("parakeet");
    Assert(activity.IsLoading && changes == 1, "begin did not mark a load and raise one change");
    activity.End(token);
    Assert(!activity.IsLoading && changes == 2, "end did not clear the load and raise one change");
    Assert(LinuxTranscribingStatus.LocalizationKey(true) == "recording.state.loadingModel"
        && LinuxTranscribingStatus.LocalizationKey(false) == "recording.state.transcribing",
        "the transcribing face resolved to the wrong key");
    // The Mac Base wording, from the shared catalog (no Linux duplicate key).
    Assert(TestText.Get("recording.state.loadingModel") == "Loading model…", "the loading text drifted from macOS");
    return Task.CompletedTask;
}

static Task ModelLoadOverlapping()
{
    var activity = new LocalModelLoadActivity();
    var first = activity.Begin("parakeet");
    var second = activity.Begin("parakeet");
    Assert(first != second, "two loads of one model got the same token");
    activity.End(first);
    Assert(activity.IsLoading, "the first load to finish cleared the second");
    activity.End(second);
    Assert(!activity.IsLoading, "ending both loads left one in flight");
    return Task.CompletedTask;
}

static Task ModelLoadRepeatedEndIgnored()
{
    var activity = new LocalModelLoadActivity();
    var changes = 0;
    activity.Changed += (_, _) => changes++;
    var first = activity.Begin("parakeet");
    activity.End(first);
    activity.End(first);
    Assert(changes == 2, $"a repeated end raised a change ({changes} changes, not 2)");
    var second = activity.Begin("parakeet");
    activity.End(first);
    Assert(activity.IsLoading && changes == 3, "a stale token closed a newer load or raised a change");
    activity.End(default);
    Assert(activity.IsLoading && changes == 3, "a default token closed a load");
    activity.End(second);
    Assert(!activity.IsLoading && changes == 4, "the newer load did not end");
    return Task.CompletedTask;
}

static Task ModelLoadChangedSeesState()
{
    var activity = new LocalModelLoadActivity();
    var seen = new List<bool>();
    activity.Changed += (_, _) => throw new InvalidOperationException("listener failure");
    activity.Changed += (_, _) => seen.Add(activity.IsLoading);
    var token = activity.Begin("parakeet");
    activity.End(token);
    Assert(seen.SequenceEqual(new[] { true, false }),
        $"a listener after a throwing one saw [{string.Join(",", seen)}], not [True,False]");
    Assert(!activity.IsLoading, "a throwing listener left a load in flight");
    return Task.CompletedTask;
}

static async Task ModelLoadConcurrency()
{
    var activity = new LocalModelLoadActivity();
    var changes = 0;
    activity.Changed += (_, _) => Interlocked.Increment(ref changes);
    Parallel.For(0, 10_000, _ => activity.End(activity.Begin("parakeet")));
    Assert(!activity.IsLoading, "a racing begin/end pair leaked a load");
    Assert(Volatile.Read(ref changes) == 20_000, $"expected 20000 changes, got {changes}");

    // Overlapping holders on many threads: loading while any holds, idle once all release.
    using var release = new ManualResetEventSlim(false);
    using var allBegun = new CountdownEvent(32);
    // Dedicated threads, not the pool: 32 blocked pool workers would starve it.
    var holders = Enumerable.Range(0, 32).Select(_ => new Thread(() =>
    {
        var token = activity.Begin("parakeet");
        allBegun.Signal();
        release.Wait(TimeSpan.FromSeconds(10));
        activity.End(token);
        activity.End(token);
    }) { IsBackground = true }).ToArray();
    foreach (var holder in holders) holder.Start();
    Assert(allBegun.Wait(TimeSpan.FromSeconds(10)) && activity.IsLoading, "concurrent holders did not read as loading");
    release.Set();
    await Task.Run(() => { foreach (var holder in holders) holder.Join(TimeSpan.FromSeconds(10)); });
    Assert(!activity.IsLoading, "concurrent overlapping loads did not end idle");
}

static Task TranscribingShowsLoadingModel()
{
    var activity = new LocalModelLoadActivity();
    using var fixture = OverlayFixture.Create(modelLoads: activity);
    var transcribing = TestText.Get("recording.state.transcribing");
    var loading = TestText.Get("recording.state.loadingModel");

    // A load already in flight when the recording stops (e.g. the prewarm after a mode switch).
    var prewarm = activity.Begin("parakeet");
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    Assert(fixture.ViewModel.StatusText != loading, "the live recording face read Loading model");
    fixture.Controller.ShowTranscribing();
    Assert(fixture.ViewModel.IsTranscribing && fixture.ViewModel.StatusText == loading,
        "transcribing during a cold load did not read Loading model");
    activity.End(prewarm);
    Assert(fixture.ViewModel.IsTranscribing && fixture.ViewModel.StatusText == transcribing,
        "the end of the load did not switch back to Transcribing");

    // A load that starts mid-transcription (a daemon restart after a crash).
    var restart = activity.Begin("parakeet");
    Assert(fixture.ViewModel.StatusText == loading, "a load starting mid-transcription did not show");
    var overlap = activity.Begin("parakeet");
    activity.End(restart);
    Assert(fixture.ViewModel.StatusText == loading, "one of two overlapping loads ending cleared Loading model");
    activity.End(overlap);
    Assert(fixture.ViewModel.StatusText == transcribing, "the last load ending did not restore Transcribing");
    return Task.CompletedTask;
}

static async Task ModelLoadChangeRepaintsOnDispatcher()
{
    var activity = new LocalModelLoadActivity();
    var dispatcher = new QueueingDispatcher();
    using var fixture = OverlayFixture.Create(modelLoads: activity, dispatcher: dispatcher);
    fixture.Controller.ShowTranscribing();
    Assert(fixture.ViewModel.StatusText == TestText.Get("recording.state.transcribing"), "transcribing was not shown");

    // The load starts on a worker thread: nothing touches the view model until the UI dispatcher runs.
    dispatcher.Inline = false;
    var token = await Task.Run(() => activity.Begin("parakeet"));
    Assert(dispatcher.Pending == 1 && fixture.ViewModel.StatusText == TestText.Get("recording.state.transcribing"),
        "a load change painted off the UI dispatcher");
    dispatcher.Drain();
    Assert(fixture.ViewModel.StatusText == TestText.Get("recording.state.loadingModel"), "the queued repaint did not land");

    // Several changes from worker threads queue up before the UI runs. Each paint is computed under
    // the controller's gate in the order the changes happened, so draining them one by one walks
    // through every intermediate truth and the last paint to land is the current state, never a
    // stale "Loading model…" from an earlier change.
    var loading = TestText.Get("recording.state.loadingModel");
    var second = await Task.Run(() => activity.Begin("parakeet"));
    await Task.Run(() => activity.End(token));
    await Task.Run(() => activity.End(second));
    Assert(dispatcher.Pending == 3 && fixture.ViewModel.StatusText == loading,
        $"expected 3 queued paints and no early paint, got {dispatcher.Pending}");
    dispatcher.DrainOne();
    Assert(fixture.ViewModel.StatusText == loading, "the overlapping load's paint was not Loading model");
    dispatcher.DrainOne();
    Assert(fixture.ViewModel.StatusText == loading, "the first load ending painted Transcribing while one was still loading");
    dispatcher.DrainOne();
    Assert(dispatcher.Pending == 0 && fixture.ViewModel.StatusText == TestText.Get("recording.state.transcribing"),
        "the last of several queued changes did not paint the current state");
}

static async Task ModelLoadNeverOverwritesOtherStatus()
{
    var activity = new LocalModelLoadActivity();
    using var fixture = OverlayFixture.Create(modelLoads: activity);
    var loading = TestText.Get("recording.state.loadingModel");

    // The live recording face.
    fixture.Controller.ShowRecording(LinuxOverlayModeLabel.Create("Default"));
    var token = activity.Begin("parakeet");
    Assert(fixture.ViewModel.IsRecording && fixture.ViewModel.StatusText == TestText.Get("linux.overlay.recording"),
        "a load overwrote the recording face");
    activity.End(token);

    // A mode toast shown while transcribing: a load neither repaints it nor brings Transcribing back.
    fixture.Controller.ShowTranscribing();
    fixture.Controller.ShowModeChanged(LinuxOverlayModeLabel.Create("Draft"));
    token = activity.Begin("parakeet");
    Assert(fixture.ViewModel.IsModeChanged, "a load overwrote a mode toast shown during transcription");
    activity.End(token);
    Assert(fixture.ViewModel.IsModeChanged, "a load ending overwrote a mode toast");
    fixture.Delay.CompleteLatest();
    await WaitUntil(() => fixture.ViewModel.State == LinuxRecordingOverlayState.Hidden);

    // An error, a completion and a cancel.
    foreach (var (show, check, name) in new (Action Show, Func<bool> Check, string Name)[]
    {
        (() => fixture.Controller.ShowError(LinuxRecordingOverlayError.TranscriptionFailed),
            () => fixture.ViewModel.IsError, "error"),
        (() => fixture.Controller.ShowCompletion(LinuxRecordingOverlayCompletion.Pasted),
            () => fixture.ViewModel.IsPasted, "completion"),
        (() => fixture.Controller.Cancel(), () => fixture.ViewModel.IsCancelled, "cancel"),
    })
    {
        fixture.Controller.ShowTranscribing();
        show();
        token = activity.Begin("parakeet");
        Assert(check() && fixture.ViewModel.StatusText != loading, $"a load overwrote the {name} status");
        activity.End(token);
        Assert(check(), $"a load ending overwrote the {name} status");
    }

    // Hidden stays hidden.
    fixture.Controller.Hide();
    token = activity.Begin("parakeet");
    Assert(fixture.ViewModel.State == LinuxRecordingOverlayState.Hidden && !fixture.ViewModel.IsVisible,
        "a load showed a hidden overlay");
    activity.End(token);
}

static Task DisposeUnsubscribesFromModelLoads()
{
    var activity = new LocalModelLoadActivity();
    var fixture = OverlayFixture.Create(modelLoads: activity);
    Assert(ModelLoadListeners(activity) == 1, "the controller did not subscribe to the ledger");
    fixture.Controller.ShowTranscribing();
    fixture.Controller.Dispose();
    Assert(ModelLoadListeners(activity) == 0, "dispose left the controller subscribed to the ledger");
    var applied = fixture.ViewModel.Snapshot;
    activity.End(activity.Begin("parakeet"));
    Assert(fixture.ViewModel.Snapshot == applied, "a disposed controller repainted on a load change");
    fixture.Dispose();
    Assert(ModelLoadListeners(activity) == 0, "a second dispose resubscribed");
    return Task.CompletedTask;
}

static int ModelLoadListeners(LocalModelLoadActivity activity) =>
    (typeof(LocalModelLoadActivity).GetField(nameof(LocalModelLoadActivity.Changed),
        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activity) as Delegate)?.GetInvocationList().Length ?? 0;

static async Task WaitUntil(Func<bool> condition)
{
    for (var attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(5);
    Assert(condition(), "asynchronous overlay transition did not complete");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class OverlayFixture : IDisposable
{
    public required LinuxRecordingOverlayViewModel ViewModel { get; init; }
    public required LinuxRecordingOverlayController Controller { get; init; }
    public required FakeSurface Surface { get; init; }
    public required FakeDelay Delay { get; init; }

    public static OverlayFixture Create(Func<DateTimeOffset>? clock = null,
        LocalModelLoadActivity? modelLoads = null, ILinuxOverlayDispatcher? dispatcher = null)
    {
        var viewModel = new LinuxRecordingOverlayViewModel();
        var surface = new FakeSurface();
        var delay = new FakeDelay();
        return new()
        {
            ViewModel = viewModel,
            Surface = surface,
            Delay = delay,
            Controller = new(viewModel, dispatcher ?? new ImmediateDispatcher(), surface, delay,
                clock ?? (() => DateTimeOffset.UtcNow), false, TestText.Get,
                // Each fixture gets its own ledger unless a test shares one: .Shared is the app's.
                modelLoads ?? new LocalModelLoadActivity()),
        };
    }

    public void Dispose() => Controller.Dispose();
}

static class TestText
{
    public static string Get(string key)
    {
        using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
        return bridge.GetRequired(key);
    }
}

sealed class ImmediateDispatcher : ILinuxOverlayDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>Inline mimics a post from the UI thread; queued mimics a post from the threadpool.</summary>
sealed class QueueingDispatcher : ILinuxOverlayDispatcher
{
    private readonly Queue<Action> _queue = new();
    public volatile bool Inline = true;
    public int Pending { get { lock (_queue) return _queue.Count; } }
    public void Post(Action action)
    {
        if (Inline) { action(); return; }
        lock (_queue) _queue.Enqueue(action);
    }
    public void DrainOne()
    {
        Action action;
        lock (_queue) { if (!_queue.TryDequeue(out action!)) return; }
        action();
    }
    public void Drain()
    {
        while (true)
        {
            Action action;
            lock (_queue) { if (!_queue.TryDequeue(out action!)) return; }
            action();
        }
    }
}

sealed class ThrowingDispatcher : ILinuxOverlayDispatcher
{
    public void Post(Action action) => throw new InvalidOperationException("expected dispatcher failure");
}

sealed class BlockingDispatcher : ILinuxOverlayDispatcher, IDisposable
{
    private readonly ManualResetEventSlim _blocked = new(false);
    private readonly ManualResetEventSlim _release = new(false);
    private int _blockNext;

    public void BlockNextPost() => Interlocked.Exchange(ref _blockNext, 1);
    public bool WaitUntilBlocked() => _blocked.Wait(TimeSpan.FromSeconds(2));
    public void Release() => _release.Set();
    public void Post(Action action)
    {
        action();
        if (Interlocked.Exchange(ref _blockNext, 0) == 0) return;
        _blocked.Set();
        _release.Wait(TimeSpan.FromSeconds(2));
    }
    public void Dispose() { _blocked.Dispose(); _release.Dispose(); }
}

class FakeSurface : ILinuxRecordingOverlaySurface
{
    public int ShowCalls { get; private set; }
    public int HideCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public virtual void ShowBestEffort() => ShowCalls++;
    public virtual void HideBestEffort() => HideCalls++;
    public virtual bool ReleaseFocusBestEffort() => false;
    public virtual void Dispose() => DisposeCalls++;
}

sealed class ThrowingSurface : FakeSurface
{
    public override void ShowBestEffort() => throw new InvalidOperationException("expected surface failure");
}


sealed class FakeDelay : ILinuxOverlayDelay
{
    private readonly object _gate = new();
    private readonly List<TaskCompletionSource> _pending = [];
    public TaskCompletionSource? Latest
    {
        get { lock (_gate) return _pending.LastOrDefault(); }
    }
    public TimeSpan? LatestDuration { get; private set; }

    public Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        lock (_gate)
        {
            _pending.Add(completion);
            LatestDuration = delay;
        }
        return completion.Task;
    }

    /// <summary>Delays not yet completed or cancelled, so a test can tell "no expiry scheduled" from "expiry ran".</summary>
    public int PendingCount
    {
        get { lock (_gate) return _pending.Count(item => !item.Task.IsCompleted); }
    }

    /// <summary>Returns false when no delay was pending, i.e. the call completed nothing.</summary>
    public bool CompleteLatest()
    {
        TaskCompletionSource? completion;
        lock (_gate) completion = _pending.LastOrDefault(item => !item.Task.IsCompleted);
        return completion?.TrySetResult() ?? false;
    }
}

sealed class FakePlacementStore : ILinuxOverlayPlacementStore
{
    public List<LinuxOverlayPlacement> Saves { get; } = [];
    public LinuxOverlayPlacement? Load() => null;
    public void Save(LinuxOverlayPlacement placement) => Saves.Add(placement);
}

sealed class ThrowingPlacementStore : ILinuxOverlayPlacementStore
{
    public LinuxOverlayPlacement? Load() => throw new IOException("expected");
    public void Save(LinuxOverlayPlacement placement) => throw new IOException("expected");
}

sealed class FakePlacementScheduler
{
    private readonly List<Entry> _entries = [];
    public int PendingCount => _entries.Count(entry => !entry.Cancelled && !entry.Completed);
    public IDisposable Schedule(TimeSpan _, Action callback)
    {
        var entry = new Entry(callback);
        _entries.Add(entry);
        return new Cancellation(() => entry.Cancelled = true);
    }
    public void CompleteLatest()
    {
        var entry = _entries.Last(item => !item.Cancelled && !item.Completed);
        entry.Completed = true;
        entry.Callback();
    }
    private sealed class Entry(Action callback) { public Action Callback { get; } = callback; public bool Cancelled; public bool Completed; }
    private sealed class Cancellation(Action cancel) : IDisposable { public void Dispose() => cancel(); }
}
