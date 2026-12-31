using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Injection;

/// <summary>One created uinput virtual keyboard. Dispose destroys it (UI_DEV_DESTROY) and closes the node.</summary>
internal interface IUInputDevice : IDisposable
{
    /// <summary>Writes one input_event. Throws IOException (or similar) when the write fails.</summary>
    void Write(ushort type, ushort code, int value);
}

internal interface IUInputDeviceFactory
{
    bool IsAvailable { get; }
    /// <summary>Configures and creates a virtual keyboard; a failure result when /dev/uinput refuses.</summary>
    PlatformResult<IUInputDevice> Create();
}

/// <summary>
/// Pastes with a synthetic Ctrl+V, or Ctrl+Shift+V for a terminal, through a uinput virtual keyboard.
///
/// A new uinput device is only usable once udev has processed it and the compositor (libinput
/// in cosmic-comp, Mutter, KWin, or Xorg's input driver) has opened its /dev/input/event* node.
/// The kernel delivers an event only to readers that have the node open at the time, and a
/// reader's unread events are lost when the device is destroyed (evdev_read returns -ENODEV).
/// So the device is never written to right after it is created, nor destroyed right after the
/// write: <see cref="Prepare"/> creates it at recording start, off the caller's thread, and it
/// lives until <see cref="Release"/> plus <see cref="ReleaseDelay"/>, and never less than
/// <see cref="ReleaseDelay"/> after its last write, whatever order a release and a paste run in. A paste waits until the
/// device is at least <see cref="SettleTime"/> old (only an un-warmed, on-demand device waits),
/// and an out-of-session paste destroys its device <see cref="ReleaseDelay"/> after the write.
///
/// The device registers only Ctrl, Shift and the letter keys (a layout can have V on any). udev tags it ID_INPUT_KEY (not
/// ID_INPUT_KEYBOARD, which needs all of keys 1..31), and libinput maps ID_INPUT_KEY to its
/// keyboard capability, so compositors attach it as a keyboard; a full keyboard range would also
/// match the hyperwhisper-input keyboard udev rule and count as a physical keyboard.
/// </summary>
internal sealed class UInputPasteBackend : IUInputPasteBackend
{
    internal static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(200);
    internal static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(10);

    internal const ushort EventSync = 0;
    internal const ushort EventKey = 1;
    internal const ushort KeyLeftControl = 29;
    internal const ushort KeyLeftShift = 42;
    /// <summary>V on QWERTY and most other layouts.</summary>
    internal const ushort KeyV = 47;
    internal static readonly ushort[] Keys = [KeyLeftControl, KeyLeftShift, .. PasteKeyResolver.LetterKeys];

    private readonly IUInputDeviceFactory _factory;
    private readonly Func<long> _clockMs;
    private readonly Action<TimeSpan> _sleep;
    private readonly Action<TimeSpan, Action> _schedule;
    private readonly Action<Action> _runInBackground;
    private readonly Func<ushort> _pasteKey;
    // Serializes device creation, writes and destruction. Prepare and Release never take it on
    // the caller's thread.
    private readonly object _deviceGate = new();
    private IUInputDevice? _device;
    private long _createdAtMs;
    private long _lastWriteAtMs;
    private bool _writeInFlight;
    private bool _disposed;
    // A dictation session holds the device (Prepare to Release). Bumped by Prepare, Release and
    // an out-of-session paste, so a deferred destroy that is no longer current does nothing.
    private volatile bool _held;
    private long _generation;

    public UInputPasteBackend() : this(new NativeUInputDeviceFactory(), static () => Environment.TickCount64,
        Thread.Sleep, ScheduleOnTimer, static action => ThreadPool.QueueUserWorkItem(_ => action()), new PasteKeyResolver().Resolve)
    {
    }

    internal UInputPasteBackend(IUInputDeviceFactory factory, Func<long> clockMs, Action<TimeSpan> sleep,
        Action<TimeSpan, Action> schedule, Action<Action> runInBackground,
        Func<ushort>? pasteKey = null)
    {
        _pasteKey = pasteKey ?? (static () => KeyV);
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _clockMs = clockMs ?? throw new ArgumentNullException(nameof(clockMs));
        _sleep = sleep ?? throw new ArgumentNullException(nameof(sleep));
        _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
        _runInBackground = runInBackground ?? throw new ArgumentNullException(nameof(runInBackground));
    }

    public bool IsAvailable => _factory.IsAvailable;

    /// <summary>Test seam: whether a virtual keyboard currently exists.</summary>
    internal bool HasDevice { get { lock (_deviceGate) return _device is not null; } }

    /// <summary>
    /// Starts creating the virtual keyboard for a dictation session and keeps it until
    /// <see cref="Release"/>. Returns at once: the creation runs on the thread pool.
    /// </summary>
    public void Prepare()
    {
        if (Volatile.Read(ref _disposed)) return;
        _held = true;
        Interlocked.Increment(ref _generation);
        _runInBackground(() =>
        {
            try
            {
                lock (_deviceGate)
                {
                    if (!_disposed && _held) EnsureDeviceLocked();
                }
            }
            catch { }
        });
    }

    /// <summary>Ends the session hold; the device is destroyed after <see cref="ReleaseDelay"/>.</summary>
    public void Release()
    {
        if (Volatile.Read(ref _disposed)) return;
        _held = false;
        ScheduleDestroy(Interlocked.Increment(ref _generation));
    }

    public PlatformResult Paste(PasteShortcut shortcut = PasteShortcut.ControlV)
    {
        PlatformResult result;
        var key = _pasteKey();
        lock (_deviceGate)
        {
            if (_disposed) return PlatformResult.Failure("uinput_disposed", "The virtual keyboard is disposed.");
            var created = EnsureDeviceLocked();
            if (created.IsFailure) return created;
            var age = _clockMs() - _createdAtMs;
            var remaining = (long)SettleTime.TotalMilliseconds - age;
            if (remaining > 0) _sleep(TimeSpan.FromMilliseconds(remaining));
            result = WriteChordLocked(_device!, shortcut == PasteShortcut.ControlShiftV, key);
            // A failed write may leave the node broken; a fresh device serves the next paste.
            if (result.IsFailure) DestroyLocked(waitForReaders: true);
        }
        if (result.IsSuccess && !_held) ScheduleDestroy(Interlocked.Increment(ref _generation));
        return result;
    }

    public void Dispose()
    {
        lock (_deviceGate)
        {
            if (_disposed) return;
            _disposed = true;
            DestroyLocked(waitForReaders: true);
        }
    }

    private PlatformResult EnsureDeviceLocked()
    {
        if (_device is not null) return PlatformResult.Success();
        PlatformResult<IUInputDevice> created;
        try { created = _factory.Create(); }
        catch { return PlatformResult.Failure("uinput_unavailable", "The virtual keyboard is unavailable."); }
        if (created.IsFailure) return PlatformResult.Failure(created.Error!.Code, created.Error.Message);
        _device = created.Value;
        _createdAtMs = _clockMs();
        _lastWriteAtMs = long.MinValue;
        return PlatformResult.Success();
    }

    /// <summary>
    /// Ctrl (and Shift) down, V down, SYN; a short gap; V up, the modifiers up, SYN. The release frame is written
    /// even when the press frame failed, so no key is left held down.
    /// </summary>
    private PlatformResult WriteChordLocked(IUInputDevice device, bool shift, ushort key)
    {
        var pressed = TryWrite(device, EventKey, KeyLeftControl, 1)
            && (!shift || TryWrite(device, EventKey, KeyLeftShift, 1))
            && TryWrite(device, EventKey, key, 1)
            && TryWrite(device, EventSync, 0, 0);
        _sleep(KeyGap);
        var released = TryWrite(device, EventKey, key, 0);
        if (shift) released &= TryWrite(device, EventKey, KeyLeftShift, 0);
        released &= TryWrite(device, EventKey, KeyLeftControl, 0);
        released &= TryWrite(device, EventSync, 0, 0);
        return pressed && released
            ? PlatformResult.Success()
            : PlatformResult.Failure("uinput_write_failed", "The virtual keyboard could not send the paste shortcut.");
    }

    private bool TryWrite(IUInputDevice device, ushort type, ushort code, int value)
    {
        // The release delay runs from when the write returned: a write that blocks must not
        // use up the readers' time. While it is in flight, a timer that gets the device gate
        // reschedules instead of destroying.
        _writeInFlight = true;
        try { device.Write(type, code, value); return true; }
        catch { return false; }
        finally
        {
            _lastWriteAtMs = _clockMs();
            _writeInFlight = false;
        }
    }

    /// <summary>
    /// Destroys the device <paramref name="delay"/> from now, unless the hold or generation
    /// changed by then. The timer may wait for the device gate while a paste writes (a session
    /// ending during the settle wait), so it re-checks the last write and, if that returned less
    /// than <see cref="ReleaseDelay"/> ago (or is still in flight), reschedules itself for the
    /// rest instead of destroying.
    /// </summary>
    private void ScheduleDestroy(long generation) => ScheduleDestroy(generation, ReleaseDelay);

    private void ScheduleDestroy(long generation, TimeSpan delay)
    {
        try
        {
            _schedule(delay, () =>
            {
                try
                {
                    lock (_deviceGate)
                    {
                        if (_disposed || _held || Interlocked.Read(ref _generation) != generation) return;
                        if (_writeInFlight)
                        {
                            ScheduleDestroy(generation, ReleaseDelay);
                            return;
                        }
                        if (_device is not null && _lastWriteAtMs != long.MinValue)
                        {
                            var remaining = (long)ReleaseDelay.TotalMilliseconds - (_clockMs() - _lastWriteAtMs);
                            if (remaining > 0)
                            {
                                ScheduleDestroy(generation, TimeSpan.FromMilliseconds(remaining));
                                return;
                            }
                        }
                        DestroyLocked(waitForReaders: false);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    /// <summary>
    /// Destroys the device. With <paramref name="waitForReaders"/>, a write less than
    /// <see cref="ReleaseDelay"/> ago is given the rest of that time to be read first.
    /// </summary>
    private void DestroyLocked(bool waitForReaders)
    {
        var device = _device;
        if (device is null) return;
        _device = null;
        if (waitForReaders && _lastWriteAtMs != long.MinValue)
        {
            var remaining = (long)ReleaseDelay.TotalMilliseconds - (_clockMs() - _lastWriteAtMs);
            if (remaining > 0) _sleep(TimeSpan.FromMilliseconds(remaining));
        }
        try { device.Dispose(); } catch { }
    }

    private static void ScheduleOnTimer(TimeSpan delay, Action action) =>
        _ = Task.Delay(delay).ContinueWith(static (_, state) => ((Action)state!)(), action,
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
}

internal sealed class NativeUInputDeviceFactory : IUInputDeviceFactory
{
    private const string DevicePath = "/dev/uinput";
    private const ulong SetEventBit = 0x40045564;
    private const ulong SetKeyBit = 0x40045565;
    private const ulong DeviceSetup = 0x405C5503;
    private const ulong DeviceCreate = 0x5501;
    private const ulong DeviceDestroy = 0x5502;

    public bool IsAvailable
    {
        get
        {
            try
            {
                using var stream = new FileStream(DevicePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                return stream.CanWrite;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public PlatformResult<IUInputDevice> Create()
    {
        FileStream? stream = null;
        try
        {
            // Unbuffered: every input_event reaches the kernel when it is written, so the gap
            // between the press and release frames is real.
            stream = new FileStream(DevicePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
            var descriptor = checked((int)stream.SafeFileHandle.DangerousGetHandle());
            if (IoctlValue(descriptor, SetEventBit, UInputPasteBackend.EventKey) < 0
                || IoctlValue(descriptor, SetEventBit, UInputPasteBackend.EventSync) < 0
                || UInputPasteBackend.Keys.Any(key => IoctlValue(descriptor, SetKeyBit, key) < 0))
            {
                stream.Dispose();
                return PlatformResult<IUInputDevice>.Failure("uinput_configure_failed", "The virtual keyboard could not be configured.");
            }

            var setup = new UInputSetup
            {
                Id = new InputId { BusType = 3, Vendor = 0x1209, Product = 0x0001, Version = 1 },
                Name = "HyperWhisper Virtual Keyboard",
            };
            if (IoctlSetup(descriptor, DeviceSetup, ref setup) < 0 || Ioctl(descriptor, DeviceCreate) < 0)
            {
                stream.Dispose();
                return PlatformResult<IUInputDevice>.Failure("uinput_create_failed", "The virtual keyboard could not be created.");
            }
            var device = new NativeUInputDevice(stream);
            stream = null;
            return PlatformResult<IUInputDevice>.Success(device);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or OverflowException
            or NotSupportedException
            or InvalidOperationException)
        {
            try { stream?.Dispose(); } catch { }
            return PlatformResult<IUInputDevice>.Failure("uinput_unavailable", "The virtual keyboard is unavailable.");
        }
    }

    private sealed class NativeUInputDevice(FileStream stream) : IUInputDevice
    {
        public void Write(ushort type, ushort code, int value)
        {
            Span<byte> input = stackalloc byte[24];
            BinaryPrimitives.WriteUInt16LittleEndian(input[16..18], type);
            BinaryPrimitives.WriteUInt16LittleEndian(input[18..20], code);
            BinaryPrimitives.WriteInt32LittleEndian(input[20..24], value);
            stream.Write(input);
        }

        public void Dispose()
        {
            try { _ = Ioctl(checked((int)stream.SafeFileHandle.DangerousGetHandle()), DeviceDestroy); } catch { }
            try { stream.Dispose(); } catch { }
        }
    }

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int Ioctl(int descriptor, ulong request);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int IoctlValue(int descriptor, ulong request, int value);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int IoctlSetup(int descriptor, ulong request, ref UInputSetup setup);

    [StructLayout(LayoutKind.Sequential)]
    private struct InputId
    {
        public ushort BusType;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct UInputSetup
    {
        public InputId Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string Name;
        public uint ForceFeedbackEffectsMaximum;
    }
}
