using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HyperWhisper.Services;

/// <summary>
/// Keeps the computer awake while a dictation or a file transcription runs, as macOS
/// does with an idle-sleep assertion. The screen may still turn off, and a lid close
/// or a manual sleep still works: only the idle timer waits.
/// </summary>
internal sealed class KeepAwakeService
{
    internal static KeepAwakeService Instance { get; } = new(WindowsPowerRequest.TryCreate);

    private readonly Func<IDisposable?> _start;
    private readonly object _lock = new();
    private IDisposable? _active;

    /// <param name="start">Asks the system to stay awake until the result is disposed; null when it refused.</param>
    internal KeepAwakeService(Func<IDisposable?> start) => _start = start;

    /// <summary>
    /// Holds one request while <paramref name="busy"/> is true. Repeated calls with the
    /// same value do nothing, so recording can hand over to transcribing without a gap.
    /// </summary>
    internal void Update(bool busy)
    {
        lock (_lock)
        {
            if (busy == (_active != null)) return;

            if (busy)
            {
                _active = _start();
                return;
            }

            _active!.Dispose();
            _active = null;
        }
    }

    /// <summary>
    /// A Windows power request. Windows shows its text in "powercfg /requests" and drops
    /// it by itself if the process dies.
    /// </summary>
    private sealed class WindowsPowerRequest : IDisposable
    {
        private const uint ContextVersion = 0;
        private const uint ContextSimpleString = 1;
        private const int SystemRequired = 1;
        private const int ExecutionRequired = 3;
        private static readonly IntPtr InvalidHandle = new(-1);

        private readonly IntPtr _handle;

        private WindowsPowerRequest(IntPtr handle) => _handle = handle;

        internal static IDisposable? TryCreate()
        {
            var context = new ReasonContext
            {
                Version = ContextVersion,
                Flags = ContextSimpleString,
                SimpleReasonString = "HyperWhisper is recording or transcribing",
                ReservedCount = 0,
                ReservedStrings = IntPtr.Zero,
            };

            var handle = PowerCreateRequest(ref context);
            if (handle == IntPtr.Zero || handle == InvalidHandle)
            {
                LoggingService.Warn($"KeepAwake: no power request: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return null;
            }

            if (!PowerSetRequest(handle, SystemRequired))
            {
                LoggingService.Warn($"KeepAwake: the system may sleep: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                CloseHandle(handle);
                return null;
            }

            // Modern Standby pauses desktop apps when the screen turns off; this keeps ours
            // running. Older systems refuse it, and the request above is enough there.
            PowerSetRequest(handle, ExecutionRequired);
            LoggingService.Debug("KeepAwake: the computer stays awake");
            return new WindowsPowerRequest(handle);
        }

        public void Dispose()
        {
            CloseHandle(_handle);
            LoggingService.Debug("KeepAwake: the computer may sleep again");
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ReasonContext
        {
            public uint Version;
            public uint Flags;
            [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;
            // The native union is as large as its detailed variant: one module handle,
            // one id, one count and one string array.
            public uint ReservedCount;
            public IntPtr ReservedStrings;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
