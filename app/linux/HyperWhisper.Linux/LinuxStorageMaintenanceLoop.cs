using HyperWhisper.Storage;

namespace HyperWhisper.Linux;

/// <summary>The storage-maintenance loop on its one PeriodicTimer. A PeriodicTimer allows one
/// pending WaitForNextTickAsync, so a second start returns the running loop instead of faulting a new
/// one (#833). A failed tick is reported and the loop keeps ticking; only cancellation ends it.</summary>
internal sealed class LinuxStorageMaintenanceLoop(
    PeriodicTimer timer, Func<CancellationToken, Task> tick, Func<Exception, Task> report)
{
    private StorageRetentionUnit _unit = StorageRetentionUnit.Days;

    private long _nextCheckTicks;

    internal Task? Running { get; private set; }

    /// <summary>When the next check runs. Null until the loop runs.</summary>
    internal DateTime? NextCheckUtc => Interlocked.Read(ref _nextCheckTicks) is > 0 and var ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;

    private void NoteNextCheck() => Interlocked.Exchange(ref _nextCheckTicks, (DateTime.UtcNow + timer.Period).Ticks);

    /// <summary>Checks as often as the unit asks for, from now on. False when it did so already.</summary>
    internal bool Schedule(StorageRetentionUnit unit)
    {
        if (unit == _unit) return false;
        _unit = unit;
        timer.Period = StorageRetentionPolicy.CheckInterval(unit);
        if (Running is not null) NoteNextCheck();
        return true;
    }

    internal Task EnsureStarted(CancellationToken cancellationToken) => Running ??= RunAsync(cancellationToken);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The timer has run since it was made. The first check is one whole period from now.
            timer.Period = timer.Period;
            NoteNextCheck();
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                NoteNextCheck();
                try { await tick(cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                { await report(exception).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
}
