namespace HyperWhisper.PortableApplication.Transcription;

/// <summary>
/// A file job's claim on <see cref="FileJobGate"/>. <see cref="Token"/> is cancelled when the user starts
/// another file job instead; the job hands the ticket back with <see cref="FileJobGate.End"/> once it has
/// fully unwound.
/// </summary>
public sealed class FileJobTicket
{
    // Never disposed: a job may read Token late, and a source without a timer holds nothing.
    private readonly CancellationTokenSource _replaced = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal FileJobTicket() { }

    public CancellationToken Token => _replaced.Token;

    /// <summary>True once the user chose another file job over this one.</summary>
    public bool IsReplaced => _replaced.IsCancellationRequested;

    internal Task Ended => _ended.Task;

    internal void Replace()
    {
        // A callback on the token threw: the job is cancelled all the same.
        try { _replaced.Cancel(); }
        catch (AggregateException) { }
    }

    internal void MarkEnded() => _ended.TrySetResult();
}

/// <summary>
/// One file job at a time, asked first: Transcribe File, opened files and History retries. The same rules
/// as the macOS and Windows gates (TranscriptionJobs.swift, FileJobGate.cs). A dictation never goes through
/// here. Use it from the UI thread; every await resumes there.
/// </summary>
public sealed class FileJobGate
{
    private TaskCompletionSource? _asking;
    private bool _isStopped;

    /// <summary>
    /// Asks whether to cancel the running file job for a new one. Until the window sets it, the running
    /// job is kept.
    /// </summary>
    public Func<Task<bool>> ConfirmReplace { get; set; } = () => Task.FromResult(false);

    /// <summary>The job that holds the gate: running, or waiting for the one it replaced to end.</summary>
    public FileJobTicket? Running { get; private set; }

    /// <summary>
    /// Whether a file that waits its turn has to keep waiting. Also true while the user is asked: a file
    /// that started then would be the one their answer cancels.
    /// </summary>
    public bool IsBusy => Running is not null || _asking is not null;

    /// <summary>Claims the gate without asking, for a file that waits its turn. Null when busy.</summary>
    public FileJobTicket? TryBegin() => _isStopped || IsBusy ? null : Running = new FileJobTicket();

    /// <summary>
    /// Claims the gate for a new file job, asking first when one is running. Call it before the job
    /// changes anything, so that Keep Running leaves nothing behind.
    /// </summary>
    /// <returns>
    /// The ticket, once the job it replaces has ended. Null when the user kept the running job, or when
    /// this one was itself replaced while it waited: the caller must then do nothing.
    /// </returns>
    public async Task<FileJobTicket?> BeginAsync()
    {
        // One question on screen at a time; a second request asks after the first answer.
        while (_asking is { } earlier) await earlier.Task;
        if (Running is not null && !_isStopped && !await AskAsync()) return null;
        if (_isStopped) return null;

        // Whatever runs NOW: the job asked about may have ended while the question was up.
        var replaced = Running;
        var ticket = new FileJobTicket();
        Running = ticket;
        if (replaced is null) return ticket;

        replaced.Replace();
        await replaced.Ended;
        if (!ticket.IsReplaced && !_isStopped) return ticket;
        End(ticket);
        return null;
    }

    /// <summary>Hands a ticket back, on every path out of the job.</summary>
    public void End(FileJobTicket ticket)
    {
        // A replaced job no longer holds the gate, but its replacement waits for this.
        if (ReferenceEquals(Running, ticket)) Running = null;
        ticket.MarkEnded();
    }

    /// <summary>Starts no more jobs, so that ending the running one at a quit does not start the next.</summary>
    public void Stop() => _isStopped = true;

    private async Task<bool> AskAsync()
    {
        var asking = _asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await ConfirmReplace(); }
        finally
        {
            _asking = null;
            asking.SetResult();
        }
    }
}
