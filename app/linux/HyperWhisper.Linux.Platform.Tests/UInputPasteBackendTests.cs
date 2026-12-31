using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Platform.Abstractions;

// The uinput paste backend against a fake device: a new virtual keyboard is given time to be
// attached by the compositor before Ctrl+V is written, and is never destroyed right after it.
static class UInputPasteBackendTests
{
    private const string CtrlDown = "1/29/1", VDown = "1/47/1", Syn = "0/0/0", VUp = "1/47/0", CtrlUp = "1/29/0";

    public static Task OnDemandPasteWaitsForSettle()
    {
        var h = new UInputHarness();
        Assert.Success(h.Backend.Paste());
        Assert.Equal(1, h.Factory.Created);
        Assert.Equal(UInputPasteBackend.SettleTime, h.Sleeps[0]);
        Assert.Equal(UInputPasteBackend.KeyGap, h.Sleeps[1]);
        Assert.Equal(2, h.Sleeps.Count);
        Assert.Equal(string.Join(",", "create1", CtrlDown, VDown, Syn, VUp, CtrlUp, Syn),
            string.Join(",", h.Factory.Log));
        return Task.CompletedTask;
    }

    /// <summary>A terminal gets Shift as well, and a Dvorak user the key V is on.</summary>
    public static Task ShortcutAndLayoutDecideTheKeys()
    {
        const string shiftDown = "1/42/1", shiftUp = "1/42/0", dvorakDown = "1/52/1", dvorakUp = "1/52/0";
        var h = new UInputHarness();
        Assert.Success(h.Backend.Paste(PasteShortcut.ControlShiftV));
        Assert.Equal(string.Join(",", "create1", CtrlDown, shiftDown, VDown, Syn, VUp, shiftUp, CtrlUp, Syn),
            string.Join(",", h.Factory.Log));

        var factory = new FakeUInputDeviceFactory();
        using var dvorak = new UInputPasteBackend(factory, () => 0, _ => { }, (_, _) => { }, _ => { }, () => 52);
        Assert.Success(dvorak.Paste());
        Assert.Equal(string.Join(",", "create1", CtrlDown, dvorakDown, Syn, dvorakUp, CtrlUp, Syn), string.Join(",", factory.Log));
        Assert.True(UInputPasteBackend.Keys.Contains((ushort)52) && UInputPasteBackend.Keys.Contains(UInputPasteBackend.KeyLeftShift),
            "the virtual keyboard does not have the key it sends");
        // A full first row (1 to 31) would make udev count it as a real keyboard.
        Assert.True(!UInputPasteBackend.Keys.Any(key => key < 16), "the virtual keyboard looks like a real one");
        return Task.CompletedTask;
    }

    public static Task WarmedDeviceWaitsOnlyTheRemainder()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.Now += 100;
        Assert.Success(h.Backend.Paste());
        Assert.Equal(TimeSpan.FromMilliseconds(200), h.Sleeps[0]);
        return Task.CompletedTask;
    }

    public static Task WarmedLongAgoDoesNotWait()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.Now += 5_000;
        Assert.Success(h.Backend.Paste());
        Assert.Equal(1, h.Sleeps.Count);
        Assert.Equal(UInputPasteBackend.KeyGap, h.Sleeps[0]);
        Assert.Equal(1, h.Factory.Created);
        return Task.CompletedTask;
    }

    public static Task OutOfSessionDestroyIsDeferred()
    {
        var h = new UInputHarness();
        Assert.Success(h.Backend.Paste());
        Assert.Equal(0, h.Factory.Destroyed);
        Assert.True(h.Backend.HasDevice, "The device must outlive the write.");
        Assert.Equal(1, h.Scheduled.Count);
        Assert.Equal(UInputPasteBackend.ReleaseDelay, h.Scheduled[0].Delay);
        h.RunDue();
        Assert.Equal(1, h.Factory.Destroyed);
        Assert.True(!h.Backend.HasDevice);
        Assert.Equal("destroy1", h.Factory.Log[^1]);
        return Task.CompletedTask;
    }

    public static Task SessionReusesOneDeviceAndReleasesIt()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.Now += 1_000;
        Assert.Success(h.Backend.Paste());
        h.Now += 1_000;
        Assert.Success(h.Backend.Paste());
        Assert.Equal(1, h.Factory.Created);
        Assert.Equal(0, h.Scheduled.Count);
        Assert.Equal(0, h.Factory.Destroyed);
        h.Backend.Release();
        Assert.Equal(0, h.Factory.Destroyed);
        Assert.Equal(UInputPasteBackend.ReleaseDelay, h.Scheduled[0].Delay);
        h.RunDue();
        Assert.Equal(1, h.Factory.Destroyed);
        return Task.CompletedTask;
    }

    public static Task NextSessionKeepsTheDeviceOfAReleasedOne()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.Backend.Release();
        h.Backend.Prepare();
        h.RunBackground();
        h.RunScheduled();
        Assert.Equal(1, h.Factory.Created);
        Assert.Equal(0, h.Factory.Destroyed);
        Assert.True(h.Backend.HasDevice);
        return Task.CompletedTask;
    }

    public static Task SessionEndDuringSettleStillDefersTheDestroy()
    {
        // The session ends while a paste waits out the settle time. The release timer comes due
        // during that wait and takes the device gate right after the last write (run here from the
        // write itself, the earliest it could). It must not destroy the device then.
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.OnSleep = d => { if (d == UInputPasteBackend.SettleTime) h.Backend.Release(); };
        var lastWriteAt = 0L;
        var writes = 0;
        h.Factory.OnWrite = () =>
        {
            lastWriteAt = h.Now;
            if (++writes == 6) h.RunScheduled();
        };
        Assert.Success(h.Backend.Paste());
        Assert.Equal(0, h.Factory.Destroyed);
        h.RunDue();
        Assert.Equal(1, h.Factory.Destroyed);
        Assert.True(h.Factory.DestroyedAt - lastWriteAt >= (long)UInputPasteBackend.ReleaseDelay.TotalMilliseconds,
            $"Destroyed {h.Factory.DestroyedAt - lastWriteAt} ms after the last write.");
        return Task.CompletedTask;
    }

    public static Task SlowFinalWriteDelaysTheDestroyFromItsReturn()
    {
        // The session ends during the settle wait and the final write blocks for longer than the
        // release delay. The release timer comes due during the write and takes the device gate
        // as the write returns (run here from the write, after the clock has moved). The destroy
        // must come at least the release delay after the write returned, not after it started.
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.OnSleep = d => { if (d == UInputPasteBackend.SettleTime) h.Backend.Release(); };
        var writeReturnedAt = 0L;
        var writes = 0;
        h.Factory.OnWrite = () =>
        {
            if (++writes != 6) return;
            h.Now += 250;
            writeReturnedAt = h.Now;
            h.RunScheduled();
        };
        Assert.Success(h.Backend.Paste());
        Assert.Equal(0, h.Factory.Destroyed);
        h.RunDue();
        Assert.Equal(1, h.Factory.Destroyed);
        Assert.True(h.Factory.DestroyedAt - writeReturnedAt >= (long)UInputPasteBackend.ReleaseDelay.TotalMilliseconds,
            $"Destroyed {h.Factory.DestroyedAt - writeReturnedAt} ms after the slow write returned.");
        return Task.CompletedTask;
    }

    public static Task DisposeAfterSlowWriteWaitsFromItsReturn()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.Now += 1_000;
        var writes = 0;
        h.Factory.OnWrite = () => { if (++writes == 6) h.Now += 250; };
        Assert.Success(h.Backend.Paste());
        var writeReturnedAt = h.Now;
        h.Backend.Dispose();
        Assert.Equal(1, h.Factory.Destroyed);
        Assert.True(h.Factory.DestroyedAt - writeReturnedAt >= (long)UInputPasteBackend.ReleaseDelay.TotalMilliseconds,
            $"Destroyed {h.Factory.DestroyedAt - writeReturnedAt} ms after the slow write returned.");
        return Task.CompletedTask;
    }

    public static Task DisposeDestroysTheDevice()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.RunBackground();
        h.Now += 1_000;
        Assert.Success(h.Backend.Paste());
        h.Sleeps.Clear();
        h.Backend.Dispose();
        Assert.Equal(1, h.Factory.Destroyed);
        // The write just happened: the readers get the release delay before the destroy.
        Assert.Equal(UInputPasteBackend.ReleaseDelay, h.Sleeps[0]);
        Assert.True(h.Backend.Paste().IsFailure);
        h.Backend.Prepare();
        h.RunBackground();
        Assert.Equal(1, h.Factory.Created);
        return Task.CompletedTask;
    }

    public static Task ReleaseBeforeTheWarmRunsCreatesNothing()
    {
        var h = new UInputHarness();
        h.Backend.Prepare();
        h.Backend.Release();
        h.RunBackground();
        h.RunScheduled();
        Assert.Equal(0, h.Factory.Created);
        return Task.CompletedTask;
    }

    public static Task KeyUpsWrittenAfterAFailedWrite()
    {
        var h = new UInputHarness();
        h.Factory.FailWriteAt = 1; // V down
        var result = h.Backend.Paste();
        Assert.True(result.IsFailure);
        Assert.Equal("uinput_write_failed", result.Error!.Code);
        Assert.Equal(string.Join(",", "create1", CtrlDown, VUp, CtrlUp, Syn, "destroy1"),
            string.Join(",", h.Factory.Log));
        // A fresh device serves the next paste.
        h.Factory.FailWriteAt = -1;
        Assert.Success(h.Backend.Paste());
        Assert.Equal(2, h.Factory.Created);
        return Task.CompletedTask;
    }

    public static Task CreateFailureIsReported()
    {
        var h = new UInputHarness();
        h.Factory.FailCreate = true;
        h.Backend.Prepare();
        h.RunBackground();
        var result = h.Backend.Paste();
        Assert.True(result.IsFailure);
        Assert.Equal("uinput_create_failed", result.Error!.Code);
        Assert.Equal(0, h.Factory.Log.Count(entry => entry.Contains('/')));
        return Task.CompletedTask;
    }

    public static async Task WarmDoesNotBlockAndPasteWaitsForIt()
    {
        var factory = new FakeUInputDeviceFactory();
        using var gate = new ManualResetEventSlim(false);
        factory.CreateGate = gate;
        var sleeps = new List<TimeSpan>();
        using var backend = new UInputPasteBackend(factory, static () => Environment.TickCount64,
            d => { lock (sleeps) sleeps.Add(d); },
            static (_, _) => { }, static action => ThreadPool.QueueUserWorkItem(_ => action()));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        backend.Prepare();
        Assert.True(watch.ElapsedMilliseconds < 500, "Prepare must not wait for the device.");
        var paste = Task.Run(() => backend.Paste());
        await Task.Delay(50);
        Assert.True(!paste.IsCompleted, "A paste waits for the device being created.");
        gate.Set();
        Assert.Success(await paste.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, factory.Created);
    }

    public static Task NativeFactoryReportsMissingUInput()
    {
        // The test box has no /dev/uinput; a desktop with one is fine too.
        var factory = new NativeUInputDeviceFactory();
        if (!File.Exists("/dev/uinput"))
        {
            Assert.True(!factory.IsAvailable);
            var created = factory.Create();
            Assert.True(created.IsFailure);
            Assert.Equal("uinput_unavailable", created.Error!.Code);
        }
        return Task.CompletedTask;
    }
}

sealed class UInputHarness
{
    public long Now = 1_000;
    public List<TimeSpan> Sleeps { get; } = [];
    public List<(TimeSpan Delay, Action Action)> Scheduled { get; } = [];
    private readonly List<long> _scheduledAt = [];
    public Action<TimeSpan>? OnSleep { get; set; }
    public List<Action> Background { get; } = [];
    public FakeUInputDeviceFactory Factory { get; } = new();
    public UInputPasteBackend Backend { get; }

    public UInputHarness()
    {
        Factory.Clock = () => Now;
        Backend = new UInputPasteBackend(Factory, () => Now,
            d => { Sleeps.Add(d); OnSleep?.Invoke(d); Now += (long)d.TotalMilliseconds; },
            (d, a) => { Scheduled.Add((d, a)); _scheduledAt.Add(Now); }, a => Background.Add(a));
    }

    public void RunBackground()
    {
        var work = Background.ToArray(); Background.Clear();
        foreach (var action in work) action();
    }

    public void RunScheduled()
    {
        var work = Scheduled.ToArray(); Scheduled.Clear(); _scheduledAt.Clear();
        foreach (var (_, action) in work) action();
    }

    /// <summary>Runs timers (including ones they schedule) in due order, moving the clock to each due time.</summary>
    public void RunDue()
    {
        while (Scheduled.Count > 0)
        {
            var next = 0;
            for (var i = 1; i < Scheduled.Count; i++)
            {
                if (_scheduledAt[i] + (long)Scheduled[i].Delay.TotalMilliseconds
                    < _scheduledAt[next] + (long)Scheduled[next].Delay.TotalMilliseconds) next = i;
            }
            Now = Math.Max(Now, _scheduledAt[next] + (long)Scheduled[next].Delay.TotalMilliseconds);
            var action = Scheduled[next].Action;
            Scheduled.RemoveAt(next); _scheduledAt.RemoveAt(next);
            action();
        }
    }
}

sealed class FakeUInputDeviceFactory : IUInputDeviceFactory
{
    private int _writes;
    public List<string> Log { get; } = [];
    public int Created { get; private set; }
    public int Destroyed { get; private set; }
    public int FailWriteAt { get; set; } = -1;
    public bool FailCreate { get; set; }
    public ManualResetEventSlim? CreateGate { get; set; }
    public Func<long>? Clock { get; set; }
    public Action? OnWrite { get; set; }
    public long DestroyedAt { get; private set; } = -1;
    public bool IsAvailable => true;

    public PlatformResult<IUInputDevice> Create()
    {
        CreateGate?.Wait();
        if (FailCreate) return PlatformResult<IUInputDevice>.Failure("uinput_create_failed", "test");
        lock (Log)
        {
            Created++;
            Log.Add($"create{Created}");
            return PlatformResult<IUInputDevice>.Success(new Device(this, Created));
        }
    }

    private sealed class Device(FakeUInputDeviceFactory owner, int id) : IUInputDevice
    {
        public void Write(ushort type, ushort code, int value)
        {
            lock (owner.Log)
            {
                if (owner._writes++ == owner.FailWriteAt) throw new IOException("simulated");
                owner.Log.Add($"{type}/{code}/{value}");
            }
            owner.OnWrite?.Invoke();
        }

        public void Dispose()
        {
            lock (owner.Log)
            {
                owner.Destroyed++;
                owner.DestroyedAt = owner.Clock?.Invoke() ?? -1;
                owner.Log.Add($"destroy{id}");
            }
        }
    }
}
