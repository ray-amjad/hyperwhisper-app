using HyperWhisper.Services.Memory;

namespace HyperWhisper.Services;

/// <summary>One set of weights for /post-process, held across requests until idle.</summary>
internal sealed class LocalApiLlmCache(TimeSpan idleTimeout) : IDisposable
{
    private readonly object _sync = new();
    private LocalLlmService? _service;
    private System.Threading.Timer? _timer;
    private int _requests;
    private bool _disposed;

    internal LocalLlmService Acquire()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _timer?.Dispose();
            _timer = null;
            _requests++;
            return _service ??= new LocalLlmService();
        }
    }

    internal void Release()
    {
        lock (_sync)
        {
            if (--_requests != 0 || _disposed) return;
            // Timer(TimerCallback) passes the timer itself as the callback state.
            _timer = new System.Threading.Timer(Expire);
            _timer.Change(idleTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    internal bool IsLoaded
    {
        get { lock (_sync) return _service?.IsModelLoaded == true; }
    }

    /// <summary>Low memory: drops the weights now, unless a request holds them.</summary>
    internal ModelFreeOutcome TryClearIfIdle()
    {
        lock (_sync)
        {
            if (_service == null) return ModelFreeOutcome.NotLoaded;
            if (_requests > 0) return ModelFreeOutcome.Busy;
            var loaded = _service.IsModelLoaded;
            Clear();
            return loaded ? ModelFreeOutcome.Freed : ModelFreeOutcome.NotLoaded;
        }
    }

    private void Expire(object? timer)
    {
        lock (_sync)
        {
            // A callback already queued when the next request arrived can still run.
            if (!ReferenceEquals(timer, _timer)) return;
            Clear();
        }
    }

    private void Clear()
    {
        _timer?.Dispose();
        _timer = null;
        var service = _service;
        _service = null;
        service?.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
        }
    }
}
