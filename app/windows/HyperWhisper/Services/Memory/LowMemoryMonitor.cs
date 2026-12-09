// LOW-MEMORY MONITOR (macOS parity: MemoryPressureMonitor, PR #3151)
//
// Windows' own "low physical memory" signal, CreateMemoryResourceNotification
// (LowMemoryResourceNotification), is the analogue of macOS's CRITICAL memory
// pressure. When it fires, the owner frees every idle local model.
//
// The signal is level-triggered: the handle stays signalled for as long as
// memory is low. So one dedicated background thread waits on it, acts ONCE per
// low-memory episode, and then polls QueryMemoryResourceNotification until the
// signal clears (and a minimum cooldown has passed) before it waits again.
//
// There is no warning-level equivalent: see LowMemoryPolicy.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HyperWhisper.Services.Memory;

public sealed partial class LowMemoryMonitor : IDisposable
{
    private const int LowMemoryResourceNotification = 0;

    /// <summary>How long Dispose waits for the monitor thread (which may be mid-reclaim).</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<Task> _onLowMemory;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _cooldown;
    private readonly ManualResetEvent _stop = new(false);
    private SafeWaitHandle? _notification;
    private NotificationWaitHandle? _waitHandle;
    private Thread? _thread;
    private bool _disposed;

    private LowMemoryMonitor(Func<Task> onLowMemory, TimeSpan pollInterval, TimeSpan cooldown)
    {
        _onLowMemory = onLowMemory;
        _pollInterval = pollInterval;
        _cooldown = cooldown;
    }

    /// <summary>
    /// Starts watching for low memory. <paramref name="onLowMemory"/> runs on the
    /// monitor's own background thread, once per low-memory episode, and the
    /// monitor waits for it before it re-arms. Never throws: when the signal
    /// cannot be created it logs and returns a monitor that does nothing.
    /// </summary>
    public static LowMemoryMonitor Start(Func<Task> onLowMemory)
    {
        ArgumentNullException.ThrowIfNull(onLowMemory);
        var monitor = new LowMemoryMonitor(onLowMemory, LowMemoryPolicy.RecoveryPollInterval, LowMemoryPolicy.MinimumCooldown);
        try
        {
            var notification = CreateMemoryResourceNotification(LowMemoryResourceNotification);
            if (notification.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                notification.Dispose();
                LoggingService.Warn($"memory.pressure.monitor.unavailable error={error}");
                return monitor;
            }

            monitor._notification = notification;
            monitor._waitHandle = new NotificationWaitHandle(notification);
            monitor._thread = new Thread(monitor.Run)
            {
                IsBackground = true,
                Name = "HyperWhisper low-memory monitor",
                Priority = ThreadPriority.BelowNormal,
            };
            monitor._thread.Start();
            LoggingService.Info($"memory.pressure.monitor.started workingSetMB={WorkingSetMB()}");
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"memory.pressure.monitor.unavailable ({ex.GetType().Name}: {ex.Message})");
        }

        return monitor;
    }

    /// <summary>
    /// True while Windows reports low physical memory right now. False when the
    /// monitor is not running or the query fails.
    /// </summary>
    public bool IsLowMemoryNow()
    {
        var notification = Volatile.Read(ref _notification);
        if (notification == null || notification.IsClosed) return false;
        try
        {
            return QueryMemoryResourceNotification(notification, out var isLow) && isLow;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>This process's working set in MB, for the log lines.</summary>
    public static long WorkingSetMB() => Environment.WorkingSet / (1024 * 1024);

    private void Run()
    {
        try
        {
            var waitHandles = new WaitHandle[] { _stop, _waitHandle! };
            while (true)
            {
                if (WaitHandle.WaitAny(waitHandles) == 0) return;

                var reclaimedAt = Stopwatch.GetTimestamp();
                try
                {
                    _onLowMemory().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    LoggingService.Warn($"memory.pressure.reclaim.failed ({ex.GetType().Name}: {ex.Message})");
                }

                // Level-triggered: wait for this episode to end before arming again.
                while (true)
                {
                    if (_stop.WaitOne(_pollInterval)) return;
                    if (LowMemoryPolicy.CanRearm(IsLowMemoryNow(), Stopwatch.GetElapsedTime(reclaimedAt), _cooldown))
                    {
                        LoggingService.Info($"memory.pressure.cleared workingSetMB={WorkingSetMB()}");
                        break;
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Disposed under the wait: shutting down.
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"memory.pressure.monitor.stopped ({ex.GetType().Name}: {ex.Message})");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var joined = true;
        try
        {
            _stop.Set();
            if (_thread != null && Thread.CurrentThread != _thread)
            {
                joined = _thread.Join(StopTimeout);
                if (!joined)
                {
                    LoggingService.Warn("LowMemoryMonitor: The monitor thread is still reclaiming at dispose; leaving it to finish");
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"LowMemoryMonitor: Stopping the monitor thread failed: {ex.Message}");
        }

        // The SafeHandle is ref-counted across the wait and the query, so closing
        // it under a still-running thread fails that call (ObjectDisposedException,
        // caught in Run) instead of using a freed handle.
        SafeDispose(ref _waitHandle);
        var notification = Interlocked.Exchange(ref _notification, null);
        try { notification?.Dispose(); }
        catch (Exception ex) { LoggingService.Warn($"LowMemoryMonitor: Closing the notification handle failed: {ex.Message}"); }

        // A thread still running reads _stop; leave that event to the finalizer.
        if (joined)
        {
            try { _stop.Dispose(); }
            catch (Exception ex) { LoggingService.Warn($"LowMemoryMonitor: Disposing the stop event failed: {ex.Message}"); }
        }
    }

    private static void SafeDispose<T>(ref T? resource) where T : class, IDisposable
    {
        var value = resource;
        resource = null;
        try
        {
            value?.Dispose();
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"LowMemoryMonitor: Dispose of {typeof(T).Name} failed: {ex.Message}");
        }
    }

    /// <summary>Lets WaitHandle.WaitAny wait on the notification handle (which it owns).</summary>
    private sealed class NotificationWaitHandle : WaitHandle
    {
        public NotificationWaitHandle(SafeWaitHandle handle)
        {
            SafeWaitHandle = handle;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeWaitHandle CreateMemoryResourceNotification(int notificationType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryMemoryResourceNotification(
        SafeWaitHandle resourceNotificationHandle,
        [MarshalAs(UnmanagedType.Bool)] out bool resourceState);
}
