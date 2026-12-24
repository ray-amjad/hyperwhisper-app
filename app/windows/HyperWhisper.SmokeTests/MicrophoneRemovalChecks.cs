// MICROPHONE REMOVED MID-RECORDING (macOS #2284 parity)
//
// Drives AudioRecorderService through its capture seam with fake microphones that
// can be unplugged. HyperWhisper.AudioRecorder.Tests compiles this same file, so
// these checks also run without Windows; keep it free of WPF and app singletons.

using System.Diagnostics;
using System.IO;
using HyperWhisper.Models;
using HyperWhisper.Services;
using NAudio.Wave;

namespace HyperWhisper.SmokeTests;

internal static class MicrophoneRemovalChecks
{
    private const string Usb = "usb";
    private const string Laptop = "laptop";
    private const string Cable = "cable";

    public static void RunAll(Action<string, Action> run)
    {
        run("mic removed: capture continues on the automatic pick, in the same WAV", () =>
        {
            // The Windows default is a virtual input, so the pick must skip it (#2408).
            var hardware = new FakeHardware((Cable, "CABLE Output (VB-Audio Virtual "), (Usb, "USB Mic"), (Laptop, "Laptop Mic")) { DefaultId = Cable };
            using var recorder = NewRecorder(hardware);
            recorder.StartRecording(1);
            hardware.Captures[0].Deliver(11);
            hardware.Remove(Usb);

            var second = hardware.WaitForCapture(1);
            Assert(second.EndpointId == Laptop && second.Device == 1, $"reopened {second.EndpointId} as #{second.Device}, expected the laptop mic under its new number 1");
            second.Deliver(22);
            Assert(recorder.IsRecording && !recorder.IsCaptureLost, "the recording did not stay open");
            AssertAudio(recorder, 11, 22);
            Assert(hardware.Captures.All(c => !c.Running), "a capture still runs after the stop");
        });

        run("mic removed: the chosen microphone is reopened when it is back, under its new number", () =>
        {
            var hardware = new FakeHardware((Laptop, "Laptop Mic"), (Usb, "USB Mic")) { DefaultId = Laptop };
            using var recorder = NewRecorder(hardware);
            recorder.StartRecording(1);
            hardware.Captures[0].Deliver(1);
            // A quick replug: gone and back before the restart reads the list.
            hardware.Set((Usb, "USB Mic"), (Laptop, "Laptop Mic"));
            hardware.Captures[0].Die();
            var second = hardware.WaitForCapture(1);
            Assert(second.EndpointId == Usb && second.Device == 0, $"reopened {second.EndpointId} as #{second.Device}, expected the USB mic as #0");
            AssertAudio(recorder, 1);

            // The recording started on a stand-in while the saved microphone was away.
            hardware.Set((Laptop, "Laptop Mic"));
            recorder.SavedMicrophoneName = () => "USB Mic";
            recorder.StartRecording(0);
            hardware.Set((Usb, "USB Mic"), (Cable, "Other Mic"));
            hardware.DefaultId = Cable;
            hardware.RaiseDevicesChanged();
            Assert(hardware.WaitForCapture(3).EndpointId == Usb, "the saved microphone was back but was not used");
            recorder.StopRecording();
            DeleteWav(recorder);
        });

        run("mic removed: with no input left the capture is lost once and the earlier audio is kept", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic")) { DefaultId = Usb };
            using var recorder = NewRecorder(hardware);
            var lost = 0;
            recorder.CaptureLost += () => throw new InvalidOperationException("a bad subscriber");
            recorder.CaptureLost += () => Interlocked.Increment(ref lost);
            recorder.StartRecording(0);
            hardware.Captures[0].Deliver(7);
            hardware.Remove(Usb);
            WaitFor(() => Volatile.Read(ref lost) == 1, "capture lost was not raised");
            Assert(recorder.IsCaptureLost && hardware.Captures.Count == 1, "expected a lost capture and no new one");
            hardware.RaiseDevicesChanged();
            Thread.Sleep(50);
            Assert(lost == 1, $"capture lost was raised {lost} times");
            AssertAudio(recorder, 7);
            Assert(!recorder.IsCaptureLost, "the loss outlived its recording");

            hardware.Set((Usb, "USB Mic"));
            recorder.StartRecording(0);
            hardware.Captures[1].Deliver(8);
            AssertAudio(recorder, 8);
        });

        run("mic removed: another device leaving, or a failed device list, restarts nothing", () =>
        {
            var hardware = new FakeHardware((Laptop, "Laptop Mic"), (Usb, "USB Mic")) { DefaultId = Laptop };
            using var recorder = NewRecorder(hardware);
            recorder.StartRecording(1);
            hardware.Remove(Laptop);
            hardware.Captures[0].Deliver(5);
            Thread.Sleep(50);
            Assert(hardware.Captures.Count == 1 && hardware.Captures[0] is { Running: true, Stops: 0 }, "the capture was restarted for another device");
            AssertAudio(recorder, 5);

            // No endpoint ID: only the name can say the device is gone.
            hardware.Set((Usb, "USB Mic"), (Laptop, "Laptop Mic"));
            hardware.HideEndpointIds = true;
            recorder.StartRecording(0);
            hardware.ListFails = true;
            hardware.RaiseDevicesChanged();
            hardware.ListFails = false;
            hardware.Remove(Laptop);
            Thread.Sleep(50);
            Assert(hardware.Captures.Count == 2 && hardware.Captures[1].Running, "a device known by name was restarted while it was still there");
            hardware.Set((Laptop, "Laptop Mic"));
            hardware.RaiseDevicesChanged();
            Assert(hardware.WaitForCapture(2).EndpointId == Laptop, "a device known only by name was not replaced when it left");
            recorder.StopRecording();
            DeleteWav(recorder);
        });

        run("mic removed: a stop while the restart opens a device ends the recording and closes that device", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic"), (Laptop, "Laptop Mic")) { DefaultId = Laptop };
            using var recorder = NewRecorder(hardware);
            var lost = 0;
            recorder.CaptureLost += () => Interlocked.Increment(ref lost);
            foreach (var duringStart in new[] { false, true })
            {
                var count = hardware.Captures.Count;
                hardware.Set((Usb, "USB Mic"), (Laptop, "Laptop Mic"));
                recorder.StartRecording(0);
                hardware.Captures[count].Deliver(3);
                using var reached = new ManualResetEventSlim();
                using var go = new ManualResetEventSlim();
                Action block = () => { reached.Set(); go.Wait(5000); };
                if (duringStart) hardware.OnStart = block; else hardware.OnOpen = block;
                hardware.Remove(Usb);
                Assert(reached.Wait(5000), "the restart did not start");
                AssertAudio(recorder, 3); // returns while the device is still opening
                go.Set();
                hardware.OnOpen = hardware.OnStart = null;
                WaitFor(() => hardware.Captures.Count == count + 2, "the restart opened nothing");
                var opened = hardware.Captures[count + 1];
                WaitFor(() => opened.Disposed && !opened.Running, $"the device opened during the stop was left open (duringStart={duringStart})");
                Assert(!recorder.IsRecording && lost == 0, "the stopped recording came back or was reported lost");
            }
        });

        run("mic removed: a fallback that leaves while it is being opened is replaced too", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic"), (Laptop, "Laptop Mic"), (Cable, "Other Mic")) { DefaultId = Laptop };
            using var recorder = NewRecorder(hardware);
            recorder.StartRecording(0);
            hardware.Captures[0].Deliver(1);
            // Open runs before the capture is installed, so its event finds none to restart.
            hardware.OnOpened = () =>
            {
                hardware.OnOpened = null;
                hardware.DefaultId = Cable;
                hardware.Remove(Laptop);
            };
            hardware.Remove(Usb);
            var third = hardware.WaitForCapture(2);
            Assert(third.EndpointId == Cable, $"recording continues on {third.EndpointId}");
            WaitFor(() => !hardware.Captures[1].Running, "the removed fallback still runs");
            third.Deliver(2);
            AssertAudio(recorder, 1, 2);
        });

        run("mic removed: late callbacks from a replaced capture change nothing", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic"), (Laptop, "Laptop Mic")) { DefaultId = Laptop };
            using var recorder = NewRecorder(hardware);
            recorder.StartRecording(0);
            var old = hardware.Captures[0];
            old.Deliver(1);
            hardware.Remove(Usb);
            var current = hardware.WaitForCapture(1);
            current.Deliver(2);
            old.Deliver(99, late: true);
            old.Die(late: true);
            Thread.Sleep(50);
            Assert(hardware.Captures.Count == 2 && current is { Running: true, Disposed: false }, "a late stop touched the live capture");
            AssertAudio(recorder, 1, 2);

            // The same after a stop: the next recording is not the old capture's to end.
            recorder.StartRecording(0);
            current.Deliver(99, late: true);
            current.Die(late: true);
            hardware.Captures[2].Deliver(4);
            Assert(recorder.IsRecording, "the previous recording's late stop ended the new one");
            AssertAudio(recorder, 4);
        });

        run("mic removed: a device that opens and dies without audio uses up the restart budget; audio resets it", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic")) { DefaultId = Usb };
            using var recorder = NewRecorder(hardware);
            var lost = 0;
            recorder.CaptureLost += () => Interlocked.Increment(ref lost);
            recorder.StartRecording(0);
            hardware.Captures[0].Deliver(1);

            for (var i = 1; i <= 2 * AudioRecorderService.MaxRestartFailures; i++)
            {
                hardware.Captures[i - 1].Die();
                hardware.WaitForCapture(i).Deliver((short)(i + 1));
            }
            Assert(lost == 0, "restarts that delivered audio used up the budget");

            var before = hardware.Captures.Count;
            hardware.DieOnStart = true;
            hardware.Captures[before - 1].Die();
            WaitFor(() => Volatile.Read(ref lost) == 1, "a device that keeps dying never ended the capture");
            Assert(hardware.Captures.Count == before + AudioRecorderService.MaxRestartFailures,
                $"{hardware.Captures.Count - before} restarts, expected {AudioRecorderService.MaxRestartFailures}");
            AssertAudio(recorder, 1, 2, 3, 4, 5, 6, 7);

            // Opening fails outright, then works on the last attempt.
            hardware.DieOnStart = false;
            recorder.StartRecording(0);
            hardware.OpenFailures = AudioRecorderService.MaxRestartFailures - 1;
            var next = hardware.Captures.Count;
            hardware.Captures[next - 1].Die();
            hardware.WaitForCapture(next).Deliver(9);
            Assert(lost == 1, "a restart that worked on the last attempt was reported lost");
            AssertAudio(recorder, 9);
        });

        run("mic removed: the volume boost follows the device, and each gets its own level back", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic"), (Laptop, "Laptop Mic"), (Cable, "Other Mic")) { DefaultId = Laptop };
            hardware.Volumes[Usb] = 0.2f;
            hardware.Volumes[Laptop] = 0.3f;
            hardware.Volumes[Cable] = 0.1f;
            using var recorder = NewRecorder(hardware);
            recorder.BoostMicVolume(0);
            recorder.StartRecording(0);
            Assert(hardware.Volume(Usb) == 0.9f, "the chosen microphone was not boosted");
            hardware.Remove(Usb);
            hardware.WaitForCapture(1);
            WaitFor(() => hardware.Volume(Laptop) == 0.9f, "the fallback microphone was not boosted");
            hardware.Set((Usb, "USB Mic"), (Laptop, "Laptop Mic"), (Cable, "Other Mic"));
            recorder.StopRecording();
            recorder.RestoreMicVolume();
            Assert(hardware.Volume(Usb) == 0.2f && hardware.Volume(Laptop) == 0.3f && hardware.Volume(Cable) == 0.1f,
                $"levels after the restore: usb {hardware.Volume(Usb)}, laptop {hardware.Volume(Laptop)}, other {hardware.Volume(Cable)}");
            DeleteWav(recorder);

            // Boost off: a fallback must not raise anything.
            recorder.StartRecording(0);
            hardware.Remove(Usb);
            hardware.WaitForCapture(3).Deliver(1);
            Thread.Sleep(50);
            Assert(hardware.Volume(Laptop) == 0.3f, "a fallback boosted a microphone with the boost off");
            recorder.StopRecording();
            DeleteWav(recorder);
        });

        run("mic removed: a stop that WinMM refuses on a dead device still returns the audio", () =>
        {
            var hardware = new FakeHardware((Usb, "USB Mic")) { DefaultId = Usb };
            using var recorder = NewRecorder(hardware);
            recorder.StartRecording(0);
            hardware.Captures[0].Deliver(6);
            hardware.Captures[0].StopThrows = true;
            AssertAudio(recorder, 6);
        });

        run("mic removed: removals racing stops never hang, reopen after the stop or lose the file", () =>
        {
            var random = new Random(2284);
            for (var round = 0; round < 200; round++)
            {
                var hardware = new FakeHardware((Usb, "USB Mic"), (Laptop, "Laptop Mic")) { DefaultId = Laptop };
                using var recorder = NewRecorder(hardware);
                recorder.StartRecording(0);
                hardware.Captures[0].Deliver(1);
                var spin = random.Next(0, 20000);
                var removal = Task.Run(() => hardware.Remove(Usb));
                Thread.SpinWait(spin);
                var stop = Task.Run(recorder.StopRecording);
                Assert(((IAsyncResult)stop).AsyncWaitHandle.WaitOne(10000), "the stop hung");
                Assert(((IAsyncResult)removal).AsyncWaitHandle.WaitOne(10000), "the device change hung");
                Assert(stop.Result.IsSuccess && ReadSamples(stop.Result.Value!).SequenceEqual(new short[] { 1 }), "the audio before the removal was lost");
                File.Delete(stop.Result.Value!);
                WaitFor(() => hardware.Captures.All(c => !c.Running), "a capture was left open after the stop");
            }
        });
    }

    private static AudioRecorderService NewRecorder(FakeHardware hardware) => new(hardware, TimeSpan.FromMilliseconds(5));

    /// <summary>Stops, and checks the one WAV holds exactly these buffers in order.</summary>
    private static void AssertAudio(AudioRecorderService recorder, params short[] expected)
    {
        var stopped = recorder.StopRecording();
        Assert(stopped.IsSuccess, $"the stop failed: {stopped.Error}");
        try
        {
            var samples = ReadSamples(stopped.Value!);
            Assert(samples.SequenceEqual(expected), $"the WAV holds [{string.Join(",", samples)}], expected [{string.Join(",", expected)}]");
        }
        finally
        {
            File.Delete(stopped.Value!);
        }
    }

    /// <summary>One value per 100 ms buffer.</summary>
    private static List<short> ReadSamples(string path)
    {
        using var reader = new WaveFileReader(path);
        var buffer = new byte[3200];
        var samples = new List<short>();
        while (reader.Read(buffer, 0, buffer.Length) == buffer.Length)
            samples.Add(BitConverter.ToInt16(buffer, 0));
        return samples;
    }

    private static void DeleteWav(AudioRecorderService recorder)
    {
        var path = (string?)typeof(AudioRecorderService)
            .GetField("_tempFilePath", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(recorder);
        if (path != null) File.Delete(path);
    }

    private static void WaitFor(Func<bool> done, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert(clock.ElapsedMilliseconds < 10000, message);
            Thread.Sleep(1);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>A set of microphones whose WaveIn numbers are their positions, as on Windows.</summary>
    private sealed class FakeHardware : ICaptureHardware
    {
        private readonly object _lock = new();
        private readonly List<FakeCapture> _captures = [];
        private (string Id, string Name)[] _devices;
        private int _openFailures;

        public FakeHardware(params (string Id, string Name)[] devices) => _devices = devices;

        public event EventHandler? DevicesChanged;

        public string? DefaultId { get; set; }
        public bool HideEndpointIds { get; set; }
        public bool ListFails { get; set; }
        public bool DieOnStart { get; set; }
        public int OpenFailures { set => _openFailures = value; }
        public Action? OnOpen { get; set; }
        public Action? OnOpened { get; set; }
        public Action? OnStart { get; set; }
        public Dictionary<string, float> Volumes { get; } = [];

        public List<FakeCapture> Captures
        {
            get { lock (_lock) return [.. _captures]; }
        }

        public void Set(params (string Id, string Name)[] devices) => _devices = devices;

        public void Remove(string id)
        {
            _devices = _devices.Where(d => d.Id != id).ToArray();
            RaiseDevicesChanged();
        }

        public void RaiseDevicesChanged() => DevicesChanged?.Invoke(this, EventArgs.Empty);

        /// <summary>Waits until the capture with this index runs.</summary>
        public FakeCapture WaitForCapture(int index)
        {
            WaitFor(() => Captures.Count > index && Captures[index].Started, $"capture {index} was never started");
            return Captures[index];
        }

        public float Volume(string id)
        {
            lock (_lock) return Volumes[id];
        }

        public IWaveIn Open(int deviceNumber)
        {
            OnOpen?.Invoke();
            if (Interlocked.Decrement(ref _openFailures) >= 0)
                throw new InvalidOperationException("device busy");
            var capture = new FakeCapture(this, deviceNumber, _devices[deviceNumber].Id);
            lock (_lock) _captures.Add(capture);
            OnOpened?.Invoke();
            return capture;
        }

        public Result<List<AudioDeviceService.AudioDevice>> GetDevices() => ListFails
            ? Result<List<AudioDeviceService.AudioDevice>>.Failure("no list")
            : Result<List<AudioDeviceService.AudioDevice>>.Success(
                _devices.Select((d, i) => new AudioDeviceService.AudioDevice(i, d.Name)).ToList());

        public AudioDeviceService.AudioDevice? GetDefault(IReadOnlyList<AudioDeviceService.AudioDevice> devices)
        {
            var current = _devices;
            return devices.FirstOrDefault(d => current[d.DeviceNumber].Id == DefaultId) ?? devices.FirstOrDefault();
        }

        public (string? Name, string? EndpointId) Identify(int deviceNumber)
        {
            var (id, name) = _devices[deviceNumber];
            return (name, HideEndpointIds ? null : id);
        }

        public bool IsEndpointGone(string endpointId) => _devices.All(d => d.Id != endpointId);

        public string ResolveVolumeEndpoint(int deviceNumber) => _devices[deviceNumber].Id;

        public float GetVolume(string endpointId)
        {
            if (IsEndpointGone(endpointId)) throw new InvalidOperationException("endpoint not present");
            return Volume(endpointId);
        }

        public void SetVolume(string endpointId, float volume)
        {
            if (IsEndpointGone(endpointId)) throw new InvalidOperationException("endpoint not present");
            lock (_lock) Volumes[endpointId] = volume;
        }
    }

    /// <summary>
    /// Like WaveInEvent, raises RecordingStopped when it stops, for whatever reason. A
    /// late raise reaches every handler ever attached, as one already on NAudio's
    /// capture thread does.
    /// </summary>
    private sealed class FakeCapture(FakeHardware hardware, int device, string endpointId) : IWaveIn
    {
        private readonly List<EventHandler<StoppedEventArgs>> _everStopped = [];
        private readonly List<EventHandler<WaveInEventArgs>> _everData = [];
        private EventHandler<StoppedEventArgs>? _stopped;
        private EventHandler<WaveInEventArgs>? _data;
        private volatile bool _running;
        private volatile bool _started;
        private volatile bool _disposed;

        public int Device => device;
        public string EndpointId => endpointId;
        public bool Running => _running;
        public bool Started => _started;
        public bool Disposed => _disposed;
        public int Stops { get; private set; }
        public bool StopThrows { get; set; }
        public WaveFormat WaveFormat { get; set; } = new(16000, 16, 1);

        public event EventHandler<WaveInEventArgs>? DataAvailable
        {
            add { _data += value; if (value != null) _everData.Add(value); }
            remove => _data -= value;
        }

        public event EventHandler<StoppedEventArgs>? RecordingStopped
        {
            add { _stopped += value; if (value != null) _everStopped.Add(value); }
            remove => _stopped -= value;
        }

        public void StartRecording()
        {
            if (device != 0 || hardware.Captures.Count > 1) hardware.OnStart?.Invoke();
            _running = true;
            if (hardware.DieOnStart) Die();
            _started = true;
        }

        public void StopRecording()
        {
            Stops++;
            if (StopThrows) throw new InvalidOperationException("NoDriver calling waveInStop");
            if (!_running) return;
            _running = false;
            _stopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Deliver(short value, bool late = false)
        {
            var buffer = new byte[3200];
            BitConverter.TryWriteBytes(buffer, value);
            var args = new WaveInEventArgs(buffer, buffer.Length);
            if (!late) _data?.Invoke(this, args);
            else foreach (var handler in _everData.ToArray()) handler(this, args);
        }

        public void Die(bool late = false)
        {
            _running = false;
            var args = new StoppedEventArgs(new InvalidOperationException("NoDriver calling waveInAddBuffer"));
            if (!late) _stopped?.Invoke(this, args);
            else foreach (var handler in _everStopped.ToArray()) handler(this, args);
        }

        public void Dispose()
        {
            _running = false;
            _disposed = true;
        }
    }
}
