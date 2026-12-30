// PARAKEET: A GUI MODEL LOAD AND ITS FILE JOB COUNT AS BUSY (issue #1618)
//
// #1610 made a Local API / History Retry / onboarding Parakeet reload wait until
// nobody is counted in on the shared daemon (ReloadWhenIdleAsync). A GUI load
// through InitializeAsync waits for the daemon's READY line (30-90 s) outside the
// transcription lock, and counted nothing, so an idle reload in that window took
// the free lock and stopped the daemon the GUI was still starting; the housekeeping
// unload did the same. A Transcribe File job also left a gap between its load and
// its TranscribeAsync. These checks drive the real service: the GUI load starts a
// stand-in daemon (cmd.exe, through the StartDaemonProcess seam) that prints READY
// only when the check says so, and the job lease runs on a fake warm daemon.

using System.Diagnostics;
using System.IO;
using System.Reflection;
using HyperWhisper.Data;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.LocalApi;
using HyperWhisper.Services.Transcription;

namespace HyperWhisper.SmokeTests;

internal static class ParakeetGuiLoadReloadChecks
{
    /// <summary>How long a check gives the service to act wrongly before it asserts it did not.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(800);

    public static void RunAll(Action<string, Action> run)
    {
        run("Parakeet: timed unload waits for the last lease and honours disabling (#3234)",
            () => OffContext(TimedUnloadAsync));
        run("Parakeet: a preload decodes speech after READY before a queued dictation (#2859)",
            () => OffContext(() => PreloadWarmUpAsync(teardown: false)));
        run("Parakeet: retry empty VAD once without segmentation, never count a daemon error as a decode (#2859)",
            () => OffContext(async () =>
            {
                await PreloadWarmUpAsync(false, """{"text":"","duration_ms":15}""");
                await PreloadWarmUpAsync(false, """{"error":"decode failed"}""");
            }));
        run("Parakeet: teardown interrupts a warm-up and releases its clip and lease (#2859)",
            () => OffContext(() => PreloadWarmUpAsync(teardown: true)));
        run("Parakeet: an idle reload waits for a GUI model load still waiting for READY, then runs (#1618)",
            () => OffContext(IdleReloadWaitsForGuiLoadAsync));
        run("Parakeet: the housekeeping unload leaves a GUI model load in progress alone (#1618)",
            () => OffContext(HousekeepingUnloadSparesGuiLoadAsync));
        run("Parakeet: a GUI job's ReserveForJob lease keeps another model's idle reload waiting until disposed (#1618)",
            () => OffContext(JobLeaseHoldsIdleReloadAsync));
        run("Parakeet: /transcribe reports cold and reload time, with zero load_ms when warm (#3041)",
            () => OffContext(LoadAndReloadReportLoadMsAsync));
        run("Parakeet: a requested quit logs Info, an unrequested exit still warns with its code (#3040)",
            () => OffContext(DaemonExitLogLevelAsync));
        run("Parakeet: a crash after accepting quit still warns (#3040)",
            () => OffContext(async () =>
            {
                using var standIn = new StandInDaemon("crash-on-quit");
                using var service = standIn.CreateService();
                await CheckDaemonLoadAsync(standIn, service, null);
                var daemon = standIn.CurrentProcess!;
                var logged = new TaskCompletionSource<(bool Warn, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
                service.LogDaemonExit = (warn, message) => logged.TrySetResult((warn, message));
                service.DisposeModel();
                service.OnDaemonExited(daemon, EventArgs.Empty);
                var result = await logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(result.Warn && result.Message.Contains("exit code: 7"), "quit hid a nonzero exit");
            }));
        run("Parakeet: a failed kill does not excuse a later exit (#3040)",
            () => OffContext(async () =>
            {
                using var standIn = new StandInDaemon("failed-kill");
                using var service = standIn.CreateService();
                await CheckDaemonLoadAsync(standIn, service, null);
                var daemon = standIn.CurrentProcess!;
                var logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                service.LogDaemonExit = (warn, _) => logged.TrySetResult(warn);
                ParakeetTranscriptionService.KillDaemonProcess(daemon, _ => throw new InvalidOperationException());
                Assert(!daemon.HasExited, "failed kill stopped the stand-in");
                daemon.StandardInput.WriteLine("exit");
                daemon.StandardInput.Flush();
                Assert(await logged.Task.WaitAsync(TimeSpan.FromSeconds(5)), "failed kill hid an unrequested exit");
            }));
        run("Parakeet: a failed kill preserves a quit that won the race (#3040)",
            () => OffContext(async () =>
            {
                using var standIn = new StandInDaemon("quit-before-kill");
                using var service = standIn.CreateService();
                await CheckDaemonLoadAsync(standIn, service, null);
                var daemon = standIn.CurrentProcess!;
                daemon.Exited -= service.OnDaemonExited; // Replay the queued event after Kill throws.
                using var pending = new StringWriter();
                service.SendQuit(daemon, pending);
                ParakeetTranscriptionService.KillDaemonProcess(daemon, process =>
                {
                    process.StandardInput.Write(pending.ToString());
                    process.StandardInput.Flush();
                    process.WaitForExit(5000);
                    throw new InvalidOperationException("Already exited");
                });
                Assert(daemon.HasExited && daemon.ExitCode == 0, "the stand-in did not accept quit");
                bool graceful = false;
                service.LogDaemonExit = (warn, message) => graceful = !warn && message.Contains("after quit");
                service.OnDaemonExited(daemon, EventArgs.Empty);
                Assert(graceful, "the failed kill erased the successful quit");
            }));
        run("Parakeet: an exit during a failed quit write still warns (#3040)",
            () => OffContext(FailedQuitStillWarnsAsync));
    }

    /// <summary>
    /// On the thread pool: an earlier WPF case can leave a SynchronizationContext nothing
    /// pumps, and a blocking wait on an await captured by it hangs the whole suite.
    /// </summary>
    private static void OffContext(Func<Task> check) => Task.Run(check).GetAwaiter().GetResult();

    // Observe the actual deadline armed by WaitAsync without sleeping through a slow decode.
    private sealed class WarmUpTimerProbe : TimeProvider
    {
        internal readonly TaskCompletionSource<TimeSpan> Budget = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Budget.TrySetResult(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static async Task PreloadWarmUpAsync(bool teardown, string? rejectedReply = null)
    {
        Assert(AppPaths.IsAppDataRootOverridden, "the warm-up check needs the scratch profile");
        using var standIn = new StandInDaemon("warm-up", rejectedReply);
        using var service = standIn.CreateService();
        var timer = new WarmUpTimerProbe();
        service.WarmUpClock = timer;
        var preload = service.TryLoadIfIdleAsync(standIn.ModelDirectory, null);
        await standIn.WaitStartedAsync();
        standIn.SendReady();

        var clock = Stopwatch.StartNew();
        while (!File.Exists(standIn.WarmUpRequest))
        {
            Assert(!preload.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10), "no warm-up request after READY");
            await Task.Delay(20);
        }

        var request = File.ReadAllText(standIn.WarmUpRequest);
        var clip = Directory.GetFiles(AppPaths.Combine("Temp"), "onboarding-sample-*.wav")
            .Single(path => request.Contains(Path.GetFileName(path), StringComparison.Ordinal));
        using var speech = typeof(ParakeetTranscriptionService).Assembly.GetManifestResourceStream(
            HyperWhisper.Services.Onboarding.OnboardingLiveDependencies.SampleClipResourceName)!;
        using var expected = new MemoryStream();
        speech.CopyTo(expected);
        Assert(File.ReadAllBytes(clip).SequenceEqual(expected.ToArray()), "the warm-up did not send the bundled speech");

        if (teardown)
        {
            await Task.Run(service.DisposeModel).WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await preload.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(false, "the cancelled preload succeeded");
            }
            catch (TranscriptionException ex) when (ex.Code == TranscriptionErrorCode.Cancelled) { }
            Assert(!service.IsInUse && !service.IsInitialized && !File.Exists(clip), "warm-up survived teardown");
            return;
        }

        var audio = Path.Combine(standIn.ModelDirectory, "dictation.wav");
        File.Copy(clip, audio);
        var dictation = service.TranscribeAsync(audio);
        Assert(!dictation.IsCompleted, "dictation did not queue behind warm-up");
        var budget = await timer.Budget.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var wav = new NAudio.Wave.WaveFileReader(clip))
        {
            var floor = ParakeetTranscriptionService.ResponseFloorSeconds(false, false);
            Assert(budget == ParakeetTranscriptionService.ComputeResponseTimeout(floor, wav.TotalTime.TotalSeconds),
                $"the sample got {budget} instead of the normal response budget");
        }
        standIn.SendReady(); // Allow the stand-in to answer the first request.
        bool decoded = rejectedReply?.Contains("error") != true;
        Assert(await preload.WaitAsync(TimeSpan.FromSeconds(10)) == decoded && service.LastWarmUpDecoded == decoded,
            "preload must complete a decode even if VAD first returns empty");
        if (rejectedReply != null && decoded)
        {
            using var retry = System.Text.Json.JsonDocument.Parse(File.ReadAllText(standIn.RetryRequest));
            Assert(retry.RootElement.GetProperty("command").GetString() == "warmup"
                && retry.RootElement.GetProperty("audio_path").GetString() == clip, "retry did not bypass VAD for the sample");
        }
        Assert(await dictation.WaitAsync(TimeSpan.FromSeconds(10)) == "hello", "dictation received the warm-up reply");
        Assert(!File.Exists(clip), "the extracted warm-up clip survived the request");
    }

    private static async Task IdleReloadWaitsForGuiLoadAsync()
    {
        using var standIn = new StandInDaemon("reload");
        var service = standIn.CreateService();
        try
        {
            // The GUI's mode switch / Transcribe File load, now waiting for READY.
            var load = Task.Run(() => service.InitializeAsync(standIn.ModelDirectory, null));
            var pid = await standIn.WaitStartedAsync();

            // The Local API's request for another model, during that wait.
            var reload = service.ReloadWhenIdleAsync(
                "other-parakeet", standIn.MissingModelDirectory, null, CancellationToken.None);
            await Task.Delay(Settle);

            Assert(!reload.IsCompleted, $"the idle reload ran while a GUI load waited for READY (#1618): {Describe(reload)}");
            Assert(IsRunning(pid), "the idle reload stopped the daemon the GUI load is starting (#1618)");
            Assert(!load.IsCompleted, $"the GUI load ended before its daemon sent READY: {Describe(load)}");

            standIn.SendReady();
            await load.WaitAsync(TimeSpan.FromSeconds(20)); // READY: the load succeeded

            // The load has ended: the reload goes ahead, stops the GUI's daemon and starts
            // its own model, which fails here only because that model is not installed.
            await AssertReloadTriedMissingModelAsync(reload);
            Assert(HasExited(pid), "the reload did not stop the old daemon once the GUI load had ended");
            Assert(PendingRequests(service) == 0, $"{PendingRequests(service)} request(s) left counted in after the load and the reload");
        }
        finally
        {
            service.DisposeModel();
        }
    }

    private static async Task TimedUnloadAsync()
    {
        using var standIn = new StandInDaemon("timed-unload");
        using var service = standIn.CreateService();
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offsets = Program.SnapshotLogOffsets();
        service.IdleUnloaded = () =>
        {
            unloaded.TrySetResult();
            throw new IOException(@"private-leaf.wav at D:older\private-leaf.wav");
        };
        var load = service.InitializeAsync(standIn.ModelDirectory, null);
        var pid = await standIn.WaitStartedAsync();
        standIn.SendReady();
        await load.WaitAsync(TimeSpan.FromSeconds(20));
        var timeout = TimeSpan.FromMilliseconds(250);
        service.SetIdleTimeout(timeout);
        service.SetIdleTimeout(null);
        await Task.Delay(Settle);
        Assert(service.IsAvailable, "disabling idle unload left the timer armed");

        service.SetIdleTimeout(timeout);
        using (var recording = service.ReserveForJob())
        {
            using (service.ReserveForJob()) { }
            await Task.Delay(Settle);
            Assert(service.IsAvailable && IsRunning(pid), "idle timer stopped a leased daemon");
        }
        await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var deadline = Stopwatch.StartNew();
        string log;
        while (!(log = Program.ReadLogSince(offsets)).Contains("Idle unload failed") && deadline.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(20);
        Assert(log.Contains("Idle unload failed") && log.Contains("Exception: IOException") && !log.Contains("private-leaf.wav"),
            "idle unload logged private exception text or lost the exception type");
        Assert(HasExited(pid) && service.NeedsReload("stand-in-parakeet", null), "the idle daemon stayed warm");

        var previous = standIn.CurrentProcess;
        var reload = service.ReloadWhenIdleAsync("stand-in-parakeet", standIn.ModelDirectory, null, CancellationToken.None);
        await standIn.WaitStartedAsync(previous);
        standIn.SendReady();
        using var lease = await reload.WaitAsync(TimeSpan.FromSeconds(20));
        Assert(lease.Reloaded && service.IsAvailable, "the first request after idle did not reload");
    }

    private static async Task HousekeepingUnloadSparesGuiLoadAsync()
    {
        using var standIn = new StandInDaemon("unload");
        var service = standIn.CreateService();
        try
        {
            var load = Task.Run(() => service.InitializeAsync(standIn.ModelDirectory, null));
            var pid = await standIn.WaitStartedAsync();

            Assert(!service.TryDisposeModelIfIdle(), "the housekeeping unload stopped the daemon a GUI load is starting (#1618)");
            await Task.Delay(Settle);
            Assert(IsRunning(pid), "the housekeeping unload killed the starting daemon");
            Assert(!load.IsCompleted, $"the GUI load ended before its daemon sent READY: {Describe(load)}");

            standIn.SendReady();
            await load.WaitAsync(TimeSpan.FromSeconds(20));

            // As for a busy daemon (#1544): the unload it deferred runs once the load has left.
            var drained = Stopwatch.StartNew();
            while (service.IsInitialized && drained.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50);
            }

            Assert(!service.IsInitialized, "the unload deferred during the GUI load never ran after it");
            Assert(HasExited(pid), "the deferred unload did not stop the daemon");
            Assert(PendingRequests(service) == 0, $"{PendingRequests(service)} request(s) left counted in after the load");
        }
        finally
        {
            service.DisposeModel();
        }
    }

    private static async Task JobLeaseHoldsIdleReloadAsync()
    {
        var root = NewScratchFolder("lease");
        var service = new ParakeetTranscriptionService();
        using var daemon = AttachFakeWarmDaemon(service, "fake-parakeet");
        var pid = daemon.Id;
        try
        {
            // Transcribe File counted in before its load; it is converting the file now,
            // with nothing inside TranscribeAsync yet.
            var lease = service.ReserveForJob();
            var reload = service.ReloadWhenIdleAsync(
                "other-parakeet", Path.Combine(root, "no-such-model"), null, CancellationToken.None);
            await Task.Delay(Settle);

            Assert(!reload.IsCompleted, $"the idle reload ran while a GUI job held its lease (#1618): {Describe(reload)}");
            Assert(IsRunning(pid), "the idle reload stopped the daemon a GUI job holds");
            Assert(PendingRequests(service) == 1, $"expected only the job counted in (a waiting reload is not), got {PendingRequests(service)}");

            lease.Dispose();
            lease.Dispose(); // twice is harmless

            await AssertReloadTriedMissingModelAsync(reload);
            Assert(HasExited(pid), "the reload did not stop the old daemon once the lease was disposed");
            Assert(PendingRequests(service) == 0, $"{PendingRequests(service)} request(s) left counted in after the lease and the reload");
        }
        finally
        {
            try { if (!daemon.HasExited) daemon.Kill(entireProcessTree: true); } catch { }
            service.DisposeModel();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task CheckDaemonLoadAsync(
        StandInDaemon standIn, ParakeetTranscriptionService service, string? language)
    {
        var previous = standIn.CurrentProcess;
        var load = service.ReloadWhenIdleAsync(
            Path.GetFileName(standIn.ModelDirectory), standIn.ModelDirectory, language, CancellationToken.None);
        await standIn.WaitStartedAsync(previous);
        standIn.SendReady();
        using var lease = await load.WaitAsync(TimeSpan.FromSeconds(20));
        Assert(lease.Reloaded, "the daemon did not reload");
    }

    private static async Task LoadAndReloadReportLoadMsAsync()
    {
        Assert(AppPaths.IsAppDataRootOverridden, "the timing check needs the suite's scratch profile");
        await DatabaseInitializer.InitializeAsync();
        using var standIn = new StandInDaemon("timing");
        using var service = standIn.CreateService();
        using var orchestrator = new TranscriptionOrchestrator();
        var models = new ParakeetModelService();
        // Keep the process-wide server untouched and never start an HTTP listener.
        var server = (LocalApiServer)Activator.CreateInstance(typeof(LocalApiServer), nonPublic: true)!;
        ScriptGuardPorts.SetField(server, "_orchestrator", orchestrator);
        ScriptGuardPorts.SetField(server, "_parakeetModels", models);
        ScriptGuardPorts.SetField(server, "_parakeetTranscriptionProvider", service);
        var backend = new WindowsLocalApiBackend(server);
        var model = ParakeetModelInfo.AllModels.Single(m => m.Id == "parakeet-v3");
        var directory = models.GetModelDirectory(model);
        Assert(!Directory.Exists(directory), "the scratch profile already has the model");
        Directory.CreateDirectory(directory);
        try
        {
            // The real install check requires each file's catalog size. The stand-in reads none.
            foreach (var (name, size) in model.FileSizes!)
            {
                using var file = File.Create(Path.Combine(directory, name));
                file.SetLength(size);
            }

            using var audio = new MemoryStream();
            using (var wav = new NAudio.Wave.WaveFileWriter(audio, new NAudio.Wave.WaveFormat(16000, 16, 1)))
            {
                wav.Write(new byte[32000], 0, 32000);
            }
            var content = audio.ToArray();

            // Cold start, a language switch that forces a reload, then the same warm model.
            foreach (var (language, reload) in new[] { ((string?)null, true), ("en", true), ("en", false) })
            {
                var previous = standIn.CurrentProcess;
                var upload = new HyperWhisper.LocalApi.AudioUpload(
                    "job.wav", "audio/wav", content, null, "parakeet", model.Id, language);
                var request = backend.TranscribeAsync(upload, CancellationToken.None).AsTask();
                if (reload)
                {
                    await standIn.WaitStartedAsync(previous);
                    await Task.Delay(50); // Make the wait for READY measurable.
                    standIn.SendReady();
                }

                var response = await request.WaitAsync(TimeSpan.FromSeconds(20));
                Assert(reload ? response.LoadMs >= 25 : response.LoadMs == 0,
                    $"reload={reload}: unexpected load_ms {response.LoadMs}");
                Assert(response.DecodeMs >= 0 && response.LatencyMs == response.LoadMs + response.DecodeMs,
                    $"load {response.LoadMs}, decode {response.DecodeMs}, latency {response.LatencyMs}");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        // A restart inside transcription is already included in the orchestrator's elapsed time.
        var restart = WindowsLocalApiBackend.MeasureTimings(
            TimeSpan.FromMilliseconds(1300), TimeSpan.Zero, TimeSpan.FromMilliseconds(1000));
        Assert(restart == (1300, 1000), $"auto-restart: latency {restart.LatencyMs}, load {restart.LoadMs}");
    }

    private static async Task DaemonExitLogLevelAsync()
    {
        using var standIn = new StandInDaemon("exit");
        using var service = standIn.CreateService();
        var warning = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.LogDaemonExit = (warn, message) => (warn ? warning : quit).TrySetResult(message);

        await CheckDaemonLoadAsync(standIn, service, null);
        var oldDaemon = standIn.CurrentProcess!;
        await CheckDaemonLoadAsync(standIn, service, "en");

        // Replay an exit callback that arrived after teardown disposed the old process.
        service.OnDaemonExited(oldDaemon, EventArgs.Empty);
        Assert(!warning.Task.IsCompleted, "a graceful reload logged a crash warning");
        Assert(quit.Task.IsCompleted && quit.Task.Result.Contains("quit", StringComparison.Ordinal),
            "the requested quit was not logged at Info");
        Assert(service.IsAvailable, "the old daemon's late exit marked the replacement unavailable");

        // The stand-in exits on its next input line, without an app-requested quit.
        var current = standIn.CurrentProcess!;
        current.StandardInput.WriteLine("exit");
        current.StandardInput.Flush();
        var message = await warning.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert(message.Contains($"exited unexpectedly (exit code: {current.ExitCode})", StringComparison.Ordinal),
            $"the unexpected exit warning lost its exit code: {message}");
        Assert(!service.IsInitialized, "the exited daemon still reads as ready");
    }

    private static async Task FailedQuitStillWarnsAsync()
    {
        using var standIn = new StandInDaemon("broken-pipe");
        using var service = standIn.CreateService();
        await CheckDaemonLoadAsync(standIn, service, null);
        var daemon = standIn.CurrentProcess!;
        var logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.LogDaemonExit = (warn, _) => logged.TrySetResult(warn);

        // The daemon leaves after HasExited returned false, before quit reaches it.
        using var input = daemon.StandardInput;
        SetField(service, "_stdinWriter", new BrokenPipeWriter(input));
        service.DisposeModel();
        service.OnDaemonExited(daemon, EventArgs.Empty); // Also cover a delayed callback.
        Assert(await logged.Task.WaitAsync(TimeSpan.FromSeconds(5)), "a failed quit write hid an unexpected daemon exit");
    }

    private sealed class BrokenPipeWriter(StreamWriter input) : StreamWriter(Stream.Null)
    {
        public override void WriteLine(string? value)
        {
            input.WriteLine("exit");
            input.Flush();
            throw new IOException("Broken pipe");
        }
    }

    /// <summary>The reload stopped the old daemon and tried to start a model with no directory.</summary>
    private static async Task AssertReloadTriedMissingModelAsync(Task<ParakeetTranscriptionService.ModelLease> reload)
    {
        try
        {
            (await reload.WaitAsync(TimeSpan.FromSeconds(20))).Dispose();
            Assert(false, "the reload should have tried to start the missing model");
        }
        catch (TranscriptionException ex) when (ex.Code is TranscriptionErrorCode.OnnxModelFileMissing or TranscriptionErrorCode.DaemonStartFailed)
        {
        }
    }

    /// <summary>
    /// A stand-in parakeet-engine for a real InitializeAsync: cmd.exe, which ValidatePaths
    /// accepts as the daemon binary. It waits for one stdin line and prints the READY line
    /// only when that line is "go" (the service's quit command makes it exit instead, so a
    /// teardown closes its stdout as a killed daemon would), then answers audio requests
    /// until it receives a quit or exit line.
    /// </summary>
    internal sealed class StandInDaemon : IDisposable
    {
        private readonly string _root;
        private Process? _process;
        private int _pid;

        public StandInDaemon(string name, string? warmUpReply = null)
        {
            _root = NewScratchFolder(name);
            ModelDirectory = Path.Combine(_root, "stand-in-parakeet");
            Directory.CreateDirectory(ModelDirectory);
            if (name == "crash-on-quit") File.WriteAllText(Path.Combine(_root, "crash"), "");
            if (name == "warm-up")
                File.WriteAllText(Path.Combine(_root, "hold"), (warmUpReply ?? """{"text":"discard","duration_ms":1}""") + Environment.NewLine);
            File.WriteAllText(Path.Combine(_root, "daemon.cmd"), """
                set /p line=
                if not "!line!"=="go" exit /b
                echo {"status":"ready","provider":"cpu"}
                :read
                set /p "line=" || exit /b
                if exist crash exit /b 7
                if not "!line:~2,10!"=="audio_path" exit /b 0
                if exist hold (
                    echo !line!>request.tmp
                    move /y request.tmp warm-up.txt >nul
                    set /p "line=" || exit /b
                    if not "!line!"=="go" exit /b
                    type hold
                    del hold
                    goto read
                )
                if "!line:~-8,6!"=="warmup" (
                    echo !line!>retry.txt
                    echo {"text":"discard","duration_ms":1}
                    goto read
                )
                echo {"text":"hello","duration_ms":1}
                goto read
                """);
        }

        public string RetryRequest => Path.Combine(_root, "retry.txt");
        public string WarmUpRequest => Path.Combine(_root, "warm-up.txt");

        public string ModelDirectory { get; }

        public string MissingModelDirectory => Path.Combine(_root, "no-such-model");

        public ParakeetTranscriptionService CreateService() => new()
        {
            DaemonPathOverride = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            StartDaemonProcess = process =>
            {
                var startInfo = process.StartInfo;
                startInfo.ArgumentList.Clear();
                startInfo.WorkingDirectory = _root;
                startInfo.Arguments = "/d /q /v:on /c daemon.cmd";
                var started = process.Start();
                if (started)
                {
                    Volatile.Write(ref _pid, process.Id);
                    Volatile.Write(ref _process, process);
                }
                return started;
            },
        };

        public Process? CurrentProcess => Volatile.Read(ref _process);

        public bool Started => CurrentProcess != null;

        /// <summary>The stand-in's process id, once the load has started it.</summary>
        public async Task<int> WaitStartedAsync(Process? previous = null)
        {
            var clock = Stopwatch.StartNew();
            while (ReferenceEquals(CurrentProcess, previous))
            {
                Assert(clock.Elapsed < TimeSpan.FromSeconds(15), "the GUI load never started its daemon");
                await Task.Delay(20);
            }

            return Volatile.Read(ref _pid);
        }

        public void SendReady()
        {
            var input = Volatile.Read(ref _process)!.StandardInput;
            input.WriteLine("go");
            input.Flush();
        }

        public void Dispose()
        {
            var pid = Volatile.Read(ref _pid);
            if (pid != 0 && IsRunning(pid))
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch { }
            }

            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// A fake ready daemon, as Program.cs's #1608 checks attach one: a sacrificial child
    /// process so IsAvailable holds and a teardown has something to stop, and null stdio.
    /// </summary>
    internal static Process AttachFakeWarmDaemon(ParakeetTranscriptionService service, string loadedModelId)
    {
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "ping.exe",
            ArgumentList = { "-n", "600", "127.0.0.1" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("could not start the fake daemon process");

        SetField(service, "_daemonProcess", process);
        SetField(service, "_stdinWriter", new StreamWriter(Stream.Null));
        SetField(service, "_stdoutReader", new StreamReader(Stream.Null));
        SetField(service, "_loadedModelId", loadedModelId);
        SetField(service, "_lastLanguage", "auto");
        SetField(service, "_isReady", true);
        return process;
    }

    private static FieldInfo Field(string name) =>
        typeof(ParakeetTranscriptionService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"ParakeetTranscriptionService.{name} is gone; update this check");

    private static void SetField(ParakeetTranscriptionService service, string name, object? value) =>
        Field(name).SetValue(service, value);

    internal static int PendingRequests(ParakeetTranscriptionService service) =>
        (int)Field("_pendingRequests").GetValue(service)!;

    private static string NewScratchFolder(string name)
    {
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"parakeet-1618-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>By id: the service disposes the Process objects it tears down.</summary>
    internal static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static string Describe(Task task) =>
        task.Exception?.GetBaseException() is { } ex ? $"{task.Status}: {ex.GetType().Name}: {ex.Message}" : task.Status.ToString();

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
