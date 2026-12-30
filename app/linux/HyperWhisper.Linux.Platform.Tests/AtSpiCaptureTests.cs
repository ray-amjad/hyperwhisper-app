using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

// Wayland auto-paste (the AT-SPI target check): the capture runs in the background so it never
// delays the recording start, a capture from an ended session never reaches the next one, the
// paste costs two AT-SPI walks instead of three, and the off-by-default "paste without a focus
// check" opt-in applies only when AT-SPI saw no focused element. X11 keeps its own path.
static class AtSpiCaptureTests
{
    private static AtSpiFocusInfo Clear(string identity) => new(identity, SecureFieldState.NotSecure);
    private static AtSpiFocusInfo Secure(string identity) => new(identity, SecureFieldState.Secure);
    private static Task<AtSpiFocusInfo?> Answer(AtSpiFocusInfo? value) => Task.FromResult(value);

    private static LinuxTextInjectionService NewWayland(FakeClipboard clipboard, FakeUInput uinput, ScriptedAtSpiQuery query) =>
        // The guard shares the query, as both read the same AT-SPI tree in production, so
        // query.Calls counts every python3 walk a dictation costs.
        new(clipboard, uinput, new AtSpiSecureFieldGuard(query), new AtSpiCapturedTargetService(query));

    /// <summary>A slow walk (here: one that never answers until released) no longer holds up the start.</summary>
    public static async Task CaptureDoesNotBlockStart()
    {
        var gate = new TaskCompletionSource<AtSpiFocusInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new ScriptedAtSpiQuery(call => call == 1 ? gate.Task : Answer(Clear("42:0.1")));
        var clipboard = new FakeClipboard("old");
        var uinput = new FakeUInput(true);
        using var service = NewWayland(clipboard, uinput, query);
        var start = Task.Run(() => { service.CaptureTarget(); service.StartSession(); });
        var returned = await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(2))) == start;
        gate.SetResult(Clear("42:0.1"));
        await start;
        Assert.True(returned, "CaptureTarget/StartSession waited for the AT-SPI walk");
        // The background capture is still the one the paste checks against.
        Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(1, uinput.PasteCalls);
        Assert.Equal("transcript", clipboard.Text);
    }

    /// <summary>
    /// The walk starts at the hotkey, not later: python3 is launched before CaptureTarget returns,
    /// on the caller's thread, even while the one-time availability probe has not answered yet.
    /// Queued on the thread pool, or held behind the probe, it could see a field focused after the
    /// hotkey and treat it as the target.
    /// </summary>
    public static async Task CaptureLaunchesWalkBeforeReturning()
    {
        var probeGate = new ManualResetEventSlim(false);
        var walk = new TaskCompletionSource<ExternalProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        var launchThread = -1;
        var probeAnswered = false;
        var probeAnsweredAtLaunch = true;
        var query = new PythonAtSpiFocusQuery("/usr/bin/python3",
            _ => { probeGate.Wait(TimeSpan.FromSeconds(3)); Volatile.Write(ref probeAnswered, true); return true; },
            (_, _, _) =>
            {
                launchThread = Environment.CurrentManagedThreadId;
                probeAnsweredAtLaunch = Volatile.Read(ref probeAnswered);
                Interlocked.Increment(ref launches);
                return walk.Task;
            });
        var uinput = new FakeUInput(true);
        using var service = new LinuxTextInjectionService(new FakeClipboard("old"), uinput,
            new AtSpiSecureFieldGuard(query), new AtSpiCapturedTargetService(query));
        var caller = Environment.CurrentManagedThreadId;
        service.CaptureTarget();
        var launchedBeforeReturn = Volatile.Read(ref launches);
        probeGate.Set();
        walk.SetResult(new ExternalProcessResult(0, "FOCUS|42|0.1|CLEAR\n"u8.ToArray()));
        Assert.Equal(1, launchedBeforeReturn);
        Assert.Equal(caller, launchThread);
        Assert.True(!probeAnsweredAtLaunch, "the walk waited for the availability probe");
        service.StartSession();
        // The walk launched at the hotkey is the target the paste checks against.
        Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(1, uinput.PasteCalls);
    }

    /// <summary>A probe that already said no (no python3-gi) still skips the walk.</summary>
    public static async Task ProbeSaidNoSkipsWalk()
    {
        var launches = 0;
        var query = new PythonAtSpiFocusQuery("/usr/bin/python3", _ => false,
            (_, _, _) => { Interlocked.Increment(ref launches); return Task.FromResult(new ExternalProcessResult(1, [])); });
        Assert.True(!query.IsAvailable);
        Assert.True(await query.GetFocusedAsync(CancellationToken.None) is null);
        Assert.Equal(0, launches);
    }

    /// <summary>
    /// A walk that answers more than CaptureStaleLimit after the hotkey may have found a field the
    /// user focused later, so it counts as nothing captured: copy only, even though the paste-time
    /// walk finds that same field focused (with the opt-in on, too: a field AT-SPI sees now is a
    /// positive signal).
    /// </summary>
    public static async Task SlowCaptureCountsAsNothing()
    {
        foreach (var optIn in new[] { false, true })
        {
            var now = 1_000L;
            var gate = new TaskCompletionSource<AtSpiFocusInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var query = new ScriptedAtSpiQuery(call => call == 1 ? gate.Task : Answer(Clear("42:0.2")));
            var clipboard = new FakeClipboard("old");
            var uinput = new FakeUInput(true);
            using var service = NewWayland(clipboard, uinput, query);
            service.TickCountMs = () => Volatile.Read(ref now);
            service.SetPasteWithoutFocusCheck(optIn);
            service.CaptureTarget();
            service.StartSession();
            Volatile.Write(ref now, 1_000L + 1_600);
            gate.SetResult(Clear("42:0.2"));
            Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
            Assert.Equal(0, uinput.PasteCalls);
            Assert.Equal("transcript", clipboard.Text);
        }

        // Within the limit the same walk is the target.
        var fast = 1_000L;
        var fastGate = new TaskCompletionSource<AtSpiFocusInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastQuery = new ScriptedAtSpiQuery(call => call == 1 ? fastGate.Task : Answer(Clear("42:0.2")));
        var fastUInput = new FakeUInput(true);
        using var fastService = NewWayland(new FakeClipboard("old"), fastUInput, fastQuery);
        fastService.TickCountMs = () => Volatile.Read(ref fast);
        fastService.CaptureTarget();
        fastService.StartSession();
        Volatile.Write(ref fast, 1_000L + 1_400);
        fastGate.SetResult(Clear("42:0.2"));
        Assert.Equal(TextInjectionOutcome.Pasted, await fastService.InjectTranscriptAsync("transcript"));
        Assert.Equal(1, fastUInput.PasteCalls);
    }

    /// <summary>
    /// Session 1's walk answers only after session 2 started. Its node must not become session 2's
    /// target: session 2 saw no focused element, so it copies only, even though the paste-time walk
    /// finds session 1's node focused.
    /// </summary>
    public static async Task StaleCaptureIsDiscarded()
    {
        var gate = new TaskCompletionSource<AtSpiFocusInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new ScriptedAtSpiQuery(call => call switch
        {
            1 => gate.Task,          // session 1's capture, still in flight when session 1 ends
            2 => Answer(null),       // session 2's capture: nothing focused that AT-SPI can see
            _ => Answer(Clear("42:0.1")),
        });
        var clipboard = new FakeClipboard("old");
        var uinput = new FakeUInput(true);
        using var service = NewWayland(clipboard, uinput, query);
        var release = Task.Run(async () => { await Task.Delay(300); gate.SetResult(Clear("42:0.1")); });
        service.CaptureTarget();
        await WaitForCallsAsync(query, 1);
        service.StartSession();
        service.EndSession();
        service.CaptureTarget();
        service.StartSession();
        await release;
        await Task.Delay(50);
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, uinput.PasteCalls);
        Assert.Equal("transcript", clipboard.Text);
    }

    /// <summary>A session that ends while its paste waits for the capture copies only, whatever the capture finds.</summary>
    public static async Task SessionEndDuringCaptureWaitCopiesOnly()
    {
        var gate = new TaskCompletionSource<AtSpiFocusInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new ScriptedAtSpiQuery(call => call == 1 ? gate.Task : Answer(Clear("42:0.1")));
        var clipboard = new FakeClipboard("old");
        var uinput = new FakeUInput(true);
        using var service = NewWayland(clipboard, uinput, query);
        service.SetPasteWithoutFocusCheck(true);
        service.CaptureTarget();
        service.StartSession();
        var inject = service.InjectTranscriptAsync("transcript").AsTask();
        await Task.Delay(100);
        service.EndSession();
        gate.SetResult(Clear("42:0.1"));
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await inject);
        Assert.Equal(0, uinput.PasteCalls);
    }

    /// <summary>A capture still running past the wait limit counts as "saw nothing": copy only with the setting off.</summary>
    public static async Task CaptureTimeoutCopiesOnly()
    {
        var gate = new TaskCompletionSource<AtSpiFocusInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new ScriptedAtSpiQuery(call => call == 1 ? gate.Task : Answer(Clear("42:0.1")));
        var uinput = new FakeUInput(true);
        using var service = NewWayland(new FakeClipboard("old"), uinput, query);
        service.CaptureWaitLimit = TimeSpan.FromMilliseconds(100);
        service.CaptureTarget();
        service.StartSession();
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, uinput.PasteCalls);
        gate.SetResult(null);
    }

    /// <summary>
    /// #3349: on Hyprland a click on the overlay's Stop button gives the overlay the focus, so no field is
    /// focused at paste time. The overlay gives it up first, and the paste waits for a field to report it.
    /// Where it may paste is unchanged: only the captured field, never another one or a password field.
    /// </summary>
    public static async Task PasteWaitsForReleasedFocus()
    {
        var cases = new (string Name, bool Released, AtSpiFocusInfo? Back, TextInjectionOutcome Expected)[]
        {
            ("the captured field", true, Clear("42:0.1"), TextInjectionOutcome.Pasted),
            ("another field of the same app", true, Clear("42:0.2"), TextInjectionOutcome.CopiedToClipboard),
            ("another app", true, Clear("77:0.1"), TextInjectionOutcome.CopiedToClipboard),
            ("a password field", true, Secure("42:0.1"), TextInjectionOutcome.SecureFieldSkipped),
            ("no field", true, null, TextInjectionOutcome.CopiedToClipboard),
            // Nothing of ours had the focus: one walk decides, as before.
            ("the captured field, but nothing was released", false, Clear("42:0.1"), TextInjectionOutcome.CopiedToClipboard),
        };
        foreach (var (name, released, back, expected) in cases)
        {
            var releases = 0;
            // The capture, then two walks with nothing focused, then the field that gets the focus back.
            var query = new ScriptedAtSpiQuery(call => Answer(call switch { 1 => Clear("42:0.1"), 2 or 3 => null, _ => back }));
            var uinput = new FakeUInput(true);
            using var service = NewWayland(new FakeClipboard("old"), uinput, query);
            service.FocusReturnLimit = TimeSpan.FromMilliseconds(back is null ? 300 : 5_000);
            service.ReleaseOwnFocus = () => { releases++; return ValueTask.FromResult(released); };
            service.CaptureTarget();
            service.StartSession();
            await WaitForCallsAsync(query, 1);
            var outcome = await service.InjectTranscriptAsync("transcript");
            Assert.True(outcome == expected, $"focus back on {name}: {outcome}, expected {expected}");
            Assert.Equal(expected == TextInjectionOutcome.Pasted ? 1 : 0, uinput.PasteCalls);
            Assert.Equal(1, releases);
            if (!released) Assert.Equal(2, query.Calls);
        }
    }

    /// <summary>
    /// A paste into a verified target costs one walk at the hotkey and two at paste time (focus plus
    /// secure state from one walk, then the re-check after the clipboard write). It was three at paste time.
    /// </summary>
    public static async Task PasteUsesTwoFocusQueries()
    {
        var query = new ScriptedAtSpiQuery(_ => Answer(Clear("42:0.1")));
        var uinput = new FakeUInput(true);
        using var service = NewWayland(new FakeClipboard("old"), uinput, query);
        service.CaptureTarget();
        service.StartSession();
        await WaitForCallsAsync(query, 1);
        Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(1, uinput.PasteCalls);
        Assert.Equal(3, query.Calls);
    }

    /// <summary>Today's behaviour, unchanged by default: AT-SPI sees no focused element, so copy only, with no paste-time walk.</summary>
    public static async Task SettingOffNothingFocusedCopiesOnly()
    {
        var query = new ScriptedAtSpiQuery(_ => Answer(null));
        var clipboard = new FakeClipboard("old");
        var uinput = new FakeUInput(true);
        using var service = NewWayland(clipboard, uinput, query);
        service.CaptureTarget();
        service.StartSession();
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, uinput.PasteCalls);
        Assert.Equal("transcript", clipboard.Text);
        Assert.Equal(1, query.Calls);
    }

    /// <summary>The opt-in: AT-SPI sees nothing at the hotkey nor at paste time, so paste, and say so for diagnostics.</summary>
    public static async Task SettingOnNothingFocusedPastes()
    {
        var query = new ScriptedAtSpiQuery(_ => Answer(null));
        var clipboard = new FakeClipboard("old");
        var uinput = new FakeUInput(true);
        using var service = NewWayland(clipboard, uinput, query);
        service.SetPasteWithoutFocusCheck(true);
        service.CaptureTarget();
        service.StartSession();
        Assert.True(!service.PastedWithoutFocusCheck);
        Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(1, uinput.PasteCalls);
        Assert.Equal("transcript", clipboard.Text);
        Assert.True(service.PastedWithoutFocusCheck, "an unverified paste was not flagged for diagnostics");
        // The flag belongs to the session: the next one starts clear.
        service.EndSession();
        service.CaptureTarget();
        service.StartSession();
        Assert.True(!service.PastedWithoutFocusCheck);
    }

    /// <summary>AT-SPI unavailable altogether (no python3-gi, no bus) is "saw nothing" too.</summary>
    public static async Task SettingOnAtSpiUnavailablePastes()
    {
        var query = new ScriptedAtSpiQuery(_ => Answer(null)) { Available = false };
        var uinput = new FakeUInput(true);
        using var service = NewWayland(new FakeClipboard("old"), uinput, query);
        service.SetPasteWithoutFocusCheck(true);
        service.CaptureTarget();
        service.StartSession();
        Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(1, uinput.PasteCalls);
    }

    /// <summary>The setting never overrides a positive signal: a captured target that changed or was lost still copies only.</summary>
    public static async Task SettingOnChangedOrLostTargetCopiesOnly()
    {
        foreach (var atPaste in new AtSpiFocusInfo?[] { Clear("42:0.2"), null })
        {
            var query = new ScriptedAtSpiQuery(call => Answer(call == 1 ? Clear("42:0.1") : atPaste));
            var clipboard = new FakeClipboard("old");
            var uinput = new FakeUInput(true);
            using var service = NewWayland(clipboard, uinput, query);
            service.SetPasteWithoutFocusCheck(true);
            service.CaptureTarget();
            service.StartSession();
            Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
            Assert.Equal(0, uinput.PasteCalls);
            Assert.Equal("transcript", clipboard.Text);
            Assert.True(!service.PastedWithoutFocusCheck);
        }

        // A target that changes between the first check and the re-check after the clipboard write.
        var late = new ScriptedAtSpiQuery(call => Answer(call <= 2 ? Clear("42:0.1") : Clear("42:0.2")));
        var lateUInput = new FakeUInput(true);
        using var lateService = NewWayland(new FakeClipboard("old"), lateUInput, late);
        lateService.SetPasteWithoutFocusCheck(true);
        lateService.CaptureTarget();
        lateService.StartSession();
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await lateService.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, lateUInput.PasteCalls);
    }

    /// <summary>
    /// With nothing seen at the hotkey, a focused node AT-SPI CAN see at paste time is a positive
    /// signal (focus moved): copy only, as without the setting.
    /// </summary>
    public static async Task SettingOnNodeAppearedAtPasteCopiesOnly()
    {
        var query = new ScriptedAtSpiQuery(call => Answer(call == 1 ? null : Clear("77:0.3")));
        var uinput = new FakeUInput(true);
        using var service = NewWayland(new FakeClipboard("old"), uinput, query);
        service.SetPasteWithoutFocusCheck(true);
        service.CaptureTarget();
        service.StartSession();
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await service.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, uinput.PasteCalls);
    }

    /// <summary>A password field AT-SPI detects is skipped with the setting on, captured or not, and the clipboard is left alone.</summary>
    public static async Task SettingOnSecureFieldIsSkipped()
    {
        foreach (var atHotkey in new AtSpiFocusInfo?[] { Secure("42:0.1"), null })
        {
            var query = new ScriptedAtSpiQuery(call => Answer(call == 1 ? atHotkey : Secure("42:0.1")));
            var clipboard = new FakeClipboard("old");
            var uinput = new FakeUInput(true);
            using var service = NewWayland(clipboard, uinput, query);
            service.SetPasteWithoutFocusCheck(true);
            service.CaptureTarget();
            service.StartSession();
            Assert.Equal(TextInjectionOutcome.SecureFieldSkipped, await service.InjectTranscriptAsync("secret"));
            Assert.Equal(0, uinput.PasteCalls);
            Assert.Equal("old", clipboard.Text);
        }
    }

    /// <summary>
    /// X11 is untouched: the capture runs synchronously inside CaptureTarget, the paste makes the
    /// same three checks as before, and the Wayland opt-in does nothing.
    /// </summary>
    public static async Task X11TargetPathUnchanged()
    {
        var targets = new CountingX11Targets(captures: true, TargetFocusState.Ready, TargetFocusState.Ready);
        var guard = new CountingSecureFieldGuard();
        var uinput = new FakeUInput(true);
        using (var service = new LinuxTextInjectionService(new FakeClipboard("old"), uinput, guard, targets))
        {
            Assert.True(!service.SupportsPasteWithoutFocusCheck);
            service.CaptureTarget();
            Assert.Equal(1, targets.Captures);
            Assert.True(service.IsCapturedTargetAvailable);
            service.StartSession();
            Assert.Equal(TextInjectionOutcome.Pasted, await service.InjectTranscriptAsync("transcript"));
            Assert.Equal(2, targets.Validations);
            Assert.Equal(1, guard.Calls);
        }

        // No X11 target and the opt-in on: still copy only.
        var none = new CountingX11Targets(captures: false);
        var noneUInput = new FakeUInput(true);
        using var noTarget = new LinuxTextInjectionService(new FakeClipboard("old"), noneUInput, new CountingSecureFieldGuard(), none);
        noTarget.SetPasteWithoutFocusCheck(true);
        noTarget.CaptureTarget();
        noTarget.StartSession();
        Assert.Equal(TextInjectionOutcome.CopiedToClipboard, await noTarget.InjectTranscriptAsync("transcript"));
        Assert.Equal(0, noneUInput.PasteCalls);
        Assert.True(!noTarget.PastedWithoutFocusCheck);
    }

    private static async Task WaitForCallsAsync(ScriptedAtSpiQuery query, int calls)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (query.Calls < calls && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert.Equal(calls, query.Calls);
    }
}

/// <summary>An AT-SPI query answered per call (1-based), counting every walk.</summary>
sealed class ScriptedAtSpiQuery(Func<int, Task<AtSpiFocusInfo?>> answer) : IAtSpiFocusQuery
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public bool Available { get; init; } = true;
    public bool IsAvailable => Available;
    public async ValueTask<AtSpiFocusInfo?> GetFocusedAsync(CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _calls);
        if (!Available) return null;
        return await answer(call).ConfigureAwait(false);
    }
}

sealed class CountingX11Targets(bool captures, params TargetFocusState[] states) : ICapturedTargetService
{
    private readonly Queue<TargetFocusState> _states = new(states);
    public int Captures { get; private set; }
    public int Validations { get; private set; }
    public bool CanRestoreFocus => true;
    public PlatformResult<CapturedTarget?> Capture()
    {
        Captures++;
        return captures
            ? PlatformResult<CapturedTarget?>.Success(new CapturedTarget("0x4200001"))
            : PlatformResult<CapturedTarget?>.Failure("target_capture_failed", "test");
    }
    public ValueTask<TargetFocusState> ValidateAndFocusAsync(CapturedTarget target, CancellationToken cancellationToken)
    {
        Validations++;
        return ValueTask.FromResult(_states.TryDequeue(out var state) ? state : TargetFocusState.Ready);
    }
}

sealed class CountingSecureFieldGuard : ISecureFieldGuard
{
    public int Calls { get; private set; }
    public bool IsAvailable => true;
    public ValueTask<SecureFieldState> GetFocusedFieldStateAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return ValueTask.FromResult(SecureFieldState.NotSecure);
    }
}
