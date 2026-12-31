using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperWhisper.Linux.Platform.Audio;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

/// <summary>An unplugged microphone: the recording goes on with another one, or ends by itself.</summary>
static class MicrophoneFailoverTests
{
    private static readonly AudioInputDevice Headset = new("headset", "Headset");
    private static readonly AudioInputDevice BuiltIn = new("builtin", "Built-in", true);

    private static PulseMicrophoneFailover Failover(params AudioInputDevice[] connected) => new(
        () => PlatformResult<IReadOnlyList<AudioInputDevice>>.Success(connected),
        devices => devices.FirstOrDefault(device => device.IsDefault) ?? devices.FirstOrDefault());

    public static async Task GoesOnWithAnotherMicrophone()
    {
        var api = new ScriptedPulse { ["headset"] = [2, -1], ["builtin"] = [-2] };
        await WithRecorder(api, Failover(BuiltIn), async (recorder, _) =>
        {
            var used = new List<string>();
            recorder.MicrophoneReplaced += (_, device) => used.Add(device.Name);
            Assert.Success(recorder.Start(new AudioRecordingOptions(Headset.Id)));
            await WaitAsync(() => recorder.Duration > TimeSpan.FromMilliseconds(200), "the recording did not go on");
            var stopped = recorder.Stop();
            Assert.True(stopped.IsSuccess, "a recording that went on failed at its end");
            Assert.Equal("headset,builtin", string.Join(',', api.Opened));
            Assert.Equal("Built-in", used.Single());
            var file = File.ReadAllBytes(stopped.Value!);
            Assert.True(file[44] == (byte)'h' && file[^1] == (byte)'b' && BitConverter.ToInt32(file, 40) == file.Length - 44,
                "the two microphones are not in one valid file");
        });
    }

    public static async Task PrefersTheChosenMicrophone()
    {
        // It is still connected: its stream broke, as when the sound server moved it to another profile.
        var api = new ScriptedPulse { ["headset"] = [1, -1], ["builtin"] = [-2] };
        await WithRecorder(api, Failover(Headset, BuiltIn), async (recorder, _) =>
        {
            Assert.Success(recorder.Start(new AudioRecordingOptions(Headset.Id)));
            await WaitAsync(() => api.Opened.Count >= 3, "no second try");
            recorder.Stop();
            Assert.True(api.Opened.Take(3).All(id => id == "headset"), string.Join(',', api.Opened));
        });
    }

    /// <summary>PulseAudio moves the stream to its default source, which can be what the computer plays.</summary>
    public static async Task LeavesAStreamThatWasMoved()
    {
        var connected = new List<AudioInputDevice> { Headset, BuiltIn };
        var failover = new PulseMicrophoneFailover(
            () => PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([.. connected]), devices => devices.FirstOrDefault());
        var api = new ScriptedPulse { ["headset"] = [-2], ["builtin"] = [-2] };
        await WithRecorder(api, failover, async (recorder, _) =>
        {
            Assert.Success(recorder.Start(new AudioRecordingOptions(Headset.Id)));
            await WaitAsync(() => recorder.Duration > TimeSpan.FromMilliseconds(60), "no audio");
            recorder.CheckMicrophone();
            await Task.Delay(100);
            Assert.Equal(1, api.Opened.Count);
            connected.Remove(Headset);
            recorder.CheckMicrophone();
            await WaitAsync(() => api.Opened.Count == 2, "the moved stream was kept");
            Assert.True(recorder.Stop().IsSuccess);
            Assert.Equal("builtin", api.Opened[1]);
        });
    }

    public static async Task EndsWhenNoMicrophoneIsLeft()
    {
        var api = new ScriptedPulse { ["headset"] = [3, -1] };
        await WithRecorder(api, Failover(), async (recorder, _) =>
        {
            var lost = new TaskCompletionSource<PlatformError>(TaskCreationOptions.RunContinuationsAsynchronously);
            recorder.CaptureLost += (_, error) => lost.TrySetResult(error);
            Assert.Success(recorder.Start(new AudioRecordingOptions(Headset.Id)));
            var error = await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(PulseAudioRecorder.MicrophoneLostCode, error.Code);
            Assert.True(!recorder.IsRecording);
            Assert.True(recorder.Stop().IsFailure);
            Assert.Equal(44L + 3 * 640, new FileInfo(recorder.RecordingPath!).Length);
        });
    }

    public static async Task StopNeverWaitsForAHungSoundServer()
    {
        var api = new ScriptedPulse { ["headset"] = [2, -3] };
        await WithRecorder(api, Failover(Headset), async (recorder, _) =>
        {
            Assert.Success(recorder.Start(new AudioRecordingOptions(Headset.Id)));
            await WaitAsync(() => recorder.Duration > TimeSpan.Zero, "no audio");
            var watch = Stopwatch.StartNew();
            Assert.True(recorder.Stop().IsSuccess);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Stop took {watch.Elapsed}");
        });
        api.Release.Set();
    }

    public static async Task CaptureLossStopsAndTranscribes()
    {
        var recording = new LosingSession();
        var errors = new List<string>();
        using var coordinator = new LinuxInteractionCoordinator(new FakeInteractionShortcutService(),
            new FakeInteractionPushToTalk(), new FakeInteractionTextInjection(), recording, new ImmediateUiDispatcher());
        coordinator.OperationFailed += (_, error) => errors.Add(error.Code);

        // Nothing records: a late notice must not stop, or name, anything.
        recording.Lose();
        Assert.Equal(0, recording.Stops + errors.Count);

        await coordinator.StartRecordingAsync();
        recording.Lose();
        Assert.Equal(1, recording.Stops);
        Assert.Equal("audio_microphone_lost", errors.Single());
        recording.Lose();
        Assert.Equal(1, recording.Stops);
    }

    /// <summary>The same through libpulse, with sources that are unloaded while they record.</summary>
    public static async Task RealSourcesUnloaded()
    {
        if (CommandClipboardBackend.FindExecutable("pulseaudio") is not { } server
            || CommandClipboardBackend.FindExecutable("pactl") is not { } pactl)
        {
            Console.WriteLine("SKIP microphones unloaded during a recording: needs pulseaudio and pactl");
            return;
        }
        var directory = Directory.CreateTempSubdirectory("hw-mic-").FullName;
        var socket = "unix:" + Path.Combine(directory, "pulse");
        var start = new ProcessStartInfo(server) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in (string[])["-n", "--daemonize=no", "--use-pid-file=no", "--exit-idle-time=-1", "--disable-shm=yes",
            "-L", $"module-native-protocol-unix auth-anonymous=1 socket={socket[5..]}", "-L", "module-rescue-streams",
            "-L", "module-null-sink sink_name=played", "-L", "module-null-sink sink_name=a", "-L", "module-null-sink sink_name=b",
            "-L", "module-remap-source source_name=mic_a master=a.monitor source_properties=device.description=Mic-A",
            "-L", "module-remap-source source_name=mic_b master=b.monitor source_properties=device.description=Mic-B"])
            start.ArgumentList.Add(argument);
        start.Environment["XDG_RUNTIME_DIR"] = start.Environment["PULSE_RUNTIME_PATH"] = directory;
        start.Environment["HOME"] = directory;
        using var daemon = Process.Start(start)!;
        _ = daemon.StandardError.ReadToEndAsync();
        _ = daemon.StandardOutput.ReadToEndAsync();
        var before = Environment.GetEnvironmentVariable("PULSE_SERVER");
        try
        {
            SetServer(socket);
            await WaitAsync(() => Run(pactl, "info").Code == 0, "the private PulseAudio did not start");
            using var devices = new PulseAudioInputDeviceService();
            using var watcher = new PulseAudioDeviceWatcher();
            var failover = new PulseMicrophoneFailover(devices.GetAvailableDevices, list => list.FirstOrDefault());
            using var recorder = new PulseAudioRecorder(new FakeAppPaths(directory), failover);
            watcher.DevicesMayHaveChanged += (_, _) => recorder.CheckMicrophone();
            watcher.Start();
            var names = new List<string>();
            recorder.MicrophoneReplaced += (_, device) => { lock (names) names.Add(device.Id); };
            var lost = new TaskCompletionSource<PlatformError>(TaskCreationOptions.RunContinuationsAsynchronously);
            recorder.CaptureLost += (_, error) => lost.TrySetResult(error);

            Assert.Success(recorder.Start(new AudioRecordingOptions("mic_a")));
            await WaitAsync(() => recorder.Duration > TimeSpan.FromSeconds(0.5), "no audio from mic_a");
            Run(pactl, "unload-module", ModuleOf(pactl, "source_name=mic_a"));
            await WaitAsync(() => { lock (names) return names.Contains("mic_b"); }, "the recording did not go to mic_b");
            var at = recorder.Duration;
            await WaitAsync(() => recorder.Duration > at + TimeSpan.FromSeconds(0.5), "no audio from mic_b");
            Assert.True(recorder.IsRecording && !lost.Task.IsCompleted);

            // What the computer plays is all that is left, and it is not a microphone.
            Run(pactl, "unload-module", ModuleOf(pactl, "source_name=mic_b"));
            Assert.Equal(PulseAudioRecorder.MicrophoneLostCode, (await lost.Task.WaitAsync(TimeSpan.FromSeconds(10))).Code);
            Assert.True(recorder.Duration > TimeSpan.FromSeconds(1));
            Assert.Equal("mic_b", string.Join(',', names));
        }
        finally
        {
            SetServer(before);
            try { daemon.Kill(); daemon.WaitForExit(5000); } catch { }
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static string ModuleOf(string pactl, string argument) =>
        Run(pactl, "list", "short", "modules").Output.Split('\n').Single(line => line.Contains(argument)).Split('\t')[0];

    private static (int Code, string Output) Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        _ = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    // libpulse reads the C environment, which .NET leaves alone; pactl gets the .NET one.
    private static void SetServer(string? value)
    {
        Environment.SetEnvironmentVariable("PULSE_SERVER", value);
        _ = value is null ? unsetenv("PULSE_SERVER") : setenv("PULSE_SERVER", value, 1);
    }

    [DllImport("libc")] private static extern int setenv(string name, string value, int overwrite);
    [DllImport("libc")] private static extern int unsetenv(string name);

    private static async Task WithRecorder(
        ScriptedPulse api, PulseMicrophoneFailover failover, Func<PulseAudioRecorder, string, Task> run)
    {
        var directory = Directory.CreateTempSubdirectory("hw-mic-").FullName;
        try
        {
            using var recorder = new PulseAudioRecorder(api, new FakeAppPaths(directory), failover);
            await run(recorder, directory);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task WaitAsync(Func<bool> condition, string failure)
    {
        for (var waited = Stopwatch.StartNew(); !condition(); await Task.Delay(20))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), failure);
    }

    private sealed class LosingSession : IInteractionRecordingSession
    {
        public int Stops { get; private set; }
        public bool IsActive { get; private set; }
        public event EventHandler<PlatformError>? CaptureLost;
        public void Lose() => CaptureLost?.Invoke(this, new(PulseAudioRecorder.MicrophoneLostCode, "expected"));
        public ValueTask<PlatformResult> StartAsync(InteractionRecordingKind kind, CancellationToken cancellationToken = default)
        {
            IsActive = true;
            return ValueTask.FromResult(PlatformResult.Success());
        }
        public ValueTask<InteractionStopOutcome> StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            IsActive = false;
            return ValueTask.FromResult(new InteractionStopOutcome(PlatformResult.Success()));
        }
        public ValueTask CancelAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    /// <summary>Per device: fragments to deliver, then -1 a broken stream, -2 audio for ever, -3 a hung read.</summary>
    private sealed class ScriptedPulse : Dictionary<string, int[]>, IPulseAudioApi
    {
        public List<string> Opened { get; } = [];
        public ManualResetEventSlim Release { get; } = new();
        public PulseAudioCapabilities GetCapabilities() => new(true, "scripted", "test");
        public PlatformResult<IPulseAudioRecordSession> OpenRecord(AudioRecordingOptions options)
        {
            lock (Opened) Opened.Add(options.DeviceId);
            return PlatformResult<IPulseAudioRecordSession>.Success(new Session(this, options.DeviceId));
        }
        public PlatformResult<IPulseAudioPlaybackSession> OpenPlayback(WaveFormat format) => throw new NotSupportedException();

        private sealed class Session(ScriptedPulse owner, string id) : IPulseAudioRecordSession
        {
            private readonly Queue<int> _steps = new(owner[id]);
            private int _left;
            public PlatformResult<int> Read(byte[] buffer)
            {
                if (_left == 0 && _steps.TryDequeue(out var step))
                {
                    if (step == -1) return PlatformResult<int>.Failure("pulse_read_failed", "expected");
                    if (step == -3)
                    {
                        owner.Release.Wait();
                        return PlatformResult<int>.Success(0);
                    }
                    _left = step == -2 ? int.MaxValue : step;
                }
                _left--;
                Thread.Sleep(20);
                Array.Fill(buffer, (byte)id[0]);
                return PlatformResult<int>.Success(buffer.Length);
            }
            public void Dispose() { }
        }
    }
}
