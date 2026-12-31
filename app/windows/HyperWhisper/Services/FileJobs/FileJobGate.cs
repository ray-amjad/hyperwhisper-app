namespace HyperWhisper.Services.FileJobs;

/// <summary>
/// A file job's claim on <see cref="FileJobGate"/>. <see cref="Token"/> is cancelled when
/// the user starts another file job instead, whatever stage this one is at; the job must
/// hand the ticket back with <see cref="FileJobGate.End"/> once it has fully unwound.
/// </summary>
public sealed class FileJobTicket
{
    // Never disposed: a job may read Token late, and a source without a timer holds nothing.
    private readonly CancellationTokenSource _replaced = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal FileJobTicket()
    {
    }

    public CancellationToken Token => _replaced.Token;

    /// <summary>True once the user chose another file job over this one.</summary>
    public bool IsReplaced => _replaced.IsCancellationRequested;

    internal Task Ended => _ended.Task;

    internal void Replace()
    {
        try
        {
            _replaced.Cancel();
        }
        catch (AggregateException ex)
        {
            // Some callback on the token threw. The job is cancelled all the same, and
            // its replacement still has to wait for it.
            LoggingService.Error("FileJobGate: a cancel callback failed", ex);
        }
    }

    internal void MarkEnded() => _ended.TrySetResult();
}

/// <summary>
/// One file job at a time, asked first: Transcribe File, opened files and History Retry.
/// The counterpart of the macOS FileJobGate (TranscriptionJobs.swift). A dictation never
/// goes through here.
///
/// Unlike macOS, a replacement also waits for the job it replaces to unwind, because
/// Windows file jobs share IsFileTranscribing, the cancellation source and the progress window.
///
/// Use it from the UI thread; every await resumes there.
/// </summary>
public sealed class FileJobGate
{
    private TaskCompletionSource? _asking;
    private bool _isStopped;

    /// <summary>The gate the app's file jobs share.</summary>
    public static FileJobGate Shared { get; } = new();

    /// <summary>
    /// Asks the user whether to cancel the running file job for a new one. True means
    /// Cancel It and Start. Until the main window sets it, the running job is kept.
    /// </summary>
    public Func<Task<bool>> ConfirmReplace { get; set; } = () => Task.FromResult(false);

    /// <summary>
    /// The job that holds the gate: running, or waiting for the one it replaced to end.
    /// </summary>
    public FileJobTicket? Running { get; private set; }

    /// <summary>True while the question is on screen.</summary>
    public bool IsAsking => _asking != null;

    /// <summary>
    /// Whether a file that waits its turn has to keep waiting. Also true while the user is
    /// asked: a file that started then would be the one their answer cancels.
    /// </summary>
    public bool IsBusy => Running != null || IsAsking;

    /// <summary>
    /// Claims the gate without asking, for a file that waits its turn. Null when busy.
    /// </summary>
    public FileJobTicket? TryBegin()
    {
        if (_isStopped || IsBusy)
            return null;

        return Running = new FileJobTicket();
    }

    /// <summary>
    /// Claims the gate for a new file job, asking first when one is running. Call it before
    /// the job changes anything, so that Keep Running leaves nothing behind.
    /// </summary>
    /// <returns>
    /// The new job's ticket, once the job it replaces has ended. Null when the user kept the
    /// running job, or when this one was itself replaced while it waited: the caller must
    /// then do nothing at all.
    /// </returns>
    public async Task<FileJobTicket?> BeginAsync()
    {
        // One question on screen at a time; a second request asks after the first answer.
        while (_asking is { } earlier)
            await earlier.Task;

        if (Running != null && !_isStopped && !await AskAsync())
        {
            LoggingService.Info("FileJobGate: the user kept the running file job; the new one does not start");
            return null;
        }

        if (_isStopped)
            return null;

        // Whatever runs NOW: the job asked about may have ended while the question was up.
        var replaced = Running;
        var ticket = new FileJobTicket();
        Running = ticket;
        if (replaced == null)
            return ticket;

        LoggingService.Info("FileJobGate: cancelling the running file job to start the new one");
        replaced.Replace();
        await replaced.Ended;

        if (ticket.IsReplaced || _isStopped)
        {
            End(ticket);
            return null;
        }

        return ticket;
    }

    /// <summary>
    /// Hands a ticket back. Call it on every path out of the job, once nothing of the job
    /// is left to run.
    /// </summary>
    public void End(FileJobTicket ticket)
    {
        // A replaced job no longer holds the gate, but its replacement waits for this.
        if (ReferenceEquals(Running, ticket))
            Running = null;

        ticket.MarkEnded();
    }

    /// <summary>
    /// Starts no more jobs, so that ending the running one during shutdown does not start
    /// the job that waits for it.
    /// </summary>
    public void Stop() => _isStopped = true;

    private async Task<bool> AskAsync()
    {
        var asking = _asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            return await ConfirmReplace();
        }
        finally
        {
            _asking = null;
            asking.SetResult();
        }
    }
}
