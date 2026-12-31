using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.Transcription;

/// <summary>
/// With a file lane, as the Linux app runs it, a dictation and a file do not wait for each other. The
/// file stays cancellable until its text is there, and neither job hides how the other one ended.
/// </summary>
static partial class ImportDuringOtherJobTests
{
    public static Task DictationBesideAFile(string root) => RunAsync(root, async rig =>
    {
        var (import, answer) = await rig.TranscribingFileAsync();
        Check(rig.ViewModel is { CanStartRecording: true, CanCancel: false, CanTranscribeFile: true, State: "Transcribing" },
            $"a running file blocks a dictation ({rig.ViewModel.State})");

        await rig.ViewModel.StartAsync();
        Check(rig.ViewModel is { State: "Recording", CanStop: true, IsImporting: true }, $"the dictation did not start: {rig.ViewModel.State}, {rig.ViewModel.Message}");
        var dictated = await rig.ViewModelStopAsync();
        Check(dictated.Text == "dictated words" && !import.IsCompleted, "the dictation waited for the file");
        Check(rig.ViewModel is { State: "Transcribing", IsImporting: true }, $"after the dictation the file is shown as {rig.ViewModel.State}");

        answer.SetResult(PortableTranscriptionResult.Success("imported words", "test"));
        await import.WaitAsync(Rig.Limit);
        var rows = await rig.History.ListAsync();
        Check(rows.Count == 2 && rows.All(row => row.Status == TranscriptStatus.Completed), $"{rows.Count} rows, not two completed ones");
        Check(rig.ViewModel is { State: "Completed", IsImporting: false, IsFileJobRunning: false, CanTranscribeFile: true, ErrorCode: null },
            $"the finished file left {rig.ViewModel.State}/{rig.ViewModel.ErrorCode}");
    }, lane: true);

    public static Task FileStartsDuringADictation(string root) => RunAsync(root, async rig =>
    {
        var opened = 0;
        rig.ViewModel.FileTranscribed += (_, _) => opened++;
        await rig.ViewModel.StartAsync();
        Check(rig.ViewModel.CanTranscribeFile, "a dictation blocks a file");
        rig.Normalizer.Release.SetResult();
        await rig.ViewModel.TranscribeFileAsync().WaitAsync(Rig.Limit);
        Check((await rig.History.ListAsync()).Single().Text == "imported words", "the file waited for the dictation");
        Check(rig.ViewModel is { State: "Recording", CanStop: true, CanCancel: true }, $"the file hid the dictation: {rig.ViewModel.State}");
        Check(opened == 1 && rig.ViewModel.LastFileTranscribed, "the window was not told that the file is in History");
        await rig.ViewModelStopAsync();
    }, lane: true);

    public static Task CancelStaysUntilTheTextIsThere(string root) => RunAsync(root, async rig =>
    {
        rig.ViewModel.FileTranscribed += (_, _) => throw new InvalidOperationException("a cancelled file would open History");
        var (import, _) = await rig.TranscribingFileAsync();
        Check(rig.ViewModel is { IsImporting: true, IsImportTranscribing: true, ImportFileName: "picked by the user.mp3" }
            && rig.ViewModel.CancelFileCommand.CanExecute(null), "the progress window closed before the transcription");

        // Both run: each Cancel ends its own job.
        await rig.ViewModel.StartAsync();
        await rig.ViewModel.CancelFileAsync();
        await import.WaitAsync(Rig.Limit);
        Check(rig.Workflow.Snapshot.State == TranscriptionWorkflowState.Recording, "cancelling the file ended the dictation");
        Check(rig.ViewModel is { IsImporting: false, State: "Recording" }, $"the cancelled file left {rig.ViewModel.State}");
        var row = (await rig.History.ListAsync()).Single();
        Check(row is { Status: TranscriptStatus.Failed, FailedReason: "Transcription cancelled" } && File.Exists(row.AudioFilePath),
            "the cancelled file cannot be retried");
        await rig.ViewModel.CancelAsync();
        Check(rig.ViewModel.State == "Cancelled", "the dictation could not be cancelled");
    }, lane: true);

    public static Task CancellingTheDictationKeepsTheFile(string root) => RunAsync(root, async rig =>
    {
        var (import, answer) = await rig.TranscribingFileAsync();
        await rig.ViewModel.StartAsync();
        await rig.ViewModel.CancelAsync();
        Check(rig.ViewModel is { IsImporting: true, State: "Transcribing" } && !import.IsCompleted, "cancelling the dictation ended the file");
        answer.SetResult(PortableTranscriptionResult.Success("imported words", "test"));
        await import.WaitAsync(Rig.Limit);
        Check((await rig.History.ListAsync()).Single().Text == "imported words", "the file was lost");
    }, lane: true);

    public static Task FileFailureIsShownAfterTheDictation(string root) => RunAsync(root, async rig =>
    {
        var (import, answer) = await rig.TranscribingFileAsync();
        await rig.ViewModel.StartAsync();
        answer.SetResult(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "the provider said no"));
        await import.WaitAsync(Rig.Limit);
        Check(rig.ViewModel is { State: "Recording", ErrorCode: null }, "the file's failure covered the dictation");
        await rig.ViewModelStopAsync();
        await rig.UntilAsync(() => rig.ViewModel.ErrorCode is not null, "the file's failure was never shown");
        Check(rig.ViewModel.Message == "the provider said no", $"the failure reads '{rig.ViewModel.Message}'");
        // It is said once: the next dictation clears it.
        await rig.ViewModel.StartAsync();
        await rig.ViewModelStopAsync(expectedRows: 2);
        Check(rig.ViewModel is { State: "Completed", ErrorCode: null }, "the old failure came back");
    }, lane: true);

    public static Task SecondFileAsksFirst(string root) => RunAsync(root, async rig =>
    {
        var questions = new List<TaskCompletionSource<bool>>();
        rig.Gate!.ConfirmReplace = () => { questions.Add(new(TaskCreationOptions.RunContinuationsAsynchronously)); return questions[^1].Task; };
        var (first, answer) = await rig.TranscribingFileAsync();
        var second = Path.Combine(Path.GetDirectoryName(rig.Source)!, "second.mp3");
        File.WriteAllBytes(second, [1, 2, 3]);

        // Keep Running: the second file leaves nothing behind.
        rig.ViewModel.FilePath = second;
        Check(rig.ViewModel.TranscribeFileCommand.CanExecute(null), "a second file cannot be started");
        var kept = rig.ViewModel.TranscribeFileAsync();
        Check(questions.Count == 1 && !kept.IsCompleted, "the user was not asked");
        Check(!await rig.ViewModel.TranscribeOpenedFileAsync(second), "an opened file did not wait for the answer");
        questions[0].SetResult(false);
        await kept.WaitAsync(Rig.Limit);
        Check(!first.IsCompleted && rig.ImportedCopies().Count == 1 && rig.ViewModel is { IsImporting: true, ErrorCode: null },
            "the file that was kept was disturbed");

        // Cancel It and Start. The box may name something else by the time the user answers.
        var replacing = rig.ViewModel.TranscribeFileAsync();
        Check(questions.Count == 2, "the user was not asked again");
        rig.ViewModel.FilePath = "/typed/meanwhile.mp3";
        var asked = rig.Transcriber.Paths.Count;
        questions[1].SetResult(true);
        await first.WaitAsync(Rig.Limit);
        await rig.UntilAsync(() => rig.Transcriber.Paths.Count > asked, "the second file did not start");
        // The window hears of it a moment after the engine does.
        await rig.UntilAsync(() => rig.ViewModel.ImportFileName == "second.mp3", "the window does not name the second file");
        Check(rig.ViewModel is { IsImporting: true, ImportFileName: "second.mp3", ErrorCode: null }, $"the window names {rig.ViewModel.ImportFileName}");
        answer.SetResult(PortableTranscriptionResult.Success("second words", "test"));
        await replacing.WaitAsync(Rig.Limit);
        var rows = await rig.History.ListAsync();
        Check(rows.Count == 2 && rows.Count(row => row is { Status: TranscriptStatus.Completed, Text: "second words" }) == 1
            && rows.Count(row => row is { Status: TranscriptStatus.Failed, FailedReason: "Transcription cancelled" }) == 1,
            $"the rows are {string.Join(", ", rows.Select(row => $"{row.Status}: {row.Text}"))}");

        // Nothing runs: no question.
        rig.ViewModel.FilePath = second;
        await rig.ViewModel.TranscribeFileAsync().WaitAsync(Rig.Limit);
        Check(questions.Count == 2 && rig.Gate.Running is null, "a file that is alone asked");
    }, lane: true);

    public static async Task GateStartsOneJobAtATime()
    {
        var gate = new FileJobGate();
        var asked = 0;
        gate.ConfirmReplace = () => { asked++; return Task.FromResult(true); };
        var first = (await gate.BeginAsync())!;
        Check(gate.TryBegin() is null, "a waiting file started beside another");
        var second = gate.BeginAsync();
        Check(first.IsReplaced && !second.IsCompleted, "the new job did not wait for the old one to end");
        // A third replaces the second, which never ran.
        var third = gate.BeginAsync();
        gate.End(first);
        Check(await second.WaitAsync(Rig.Limit) is null, "a job that was replaced while it waited started");
        var running = await third.WaitAsync(Rig.Limit);
        Check(running is not null && ReferenceEquals(gate.Running, running) && asked == 2, "the newest job does not hold the gate");
        // A quit: ending the running job starts nothing.
        var late = gate.BeginAsync();
        gate.Stop();
        gate.End(running!);
        Check(await late.WaitAsync(Rig.Limit) is null && gate.TryBegin() is null, "a job started during the quit");
    }

    private sealed partial class Rig
    {
        /// <summary>A file whose transcription runs until the returned answer is set.</summary>
        public async Task<(Task Import, TaskCompletionSource<PortableTranscriptionResult> Answer)> TranscribingFileAsync()
        {
            var answer = new TaskCompletionSource<PortableTranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var other = Transcriber.Answer;
            Transcriber.Answer = (path, token) => IsDictation(path) ? other(path, token) : answer.Task.WaitAsync(token);
            Normalizer.Release.TrySetResult();
            var import = ViewModel.TranscribeFileAsync();
            await UntilAsync(() => ViewModel.IsImportTranscribing, $"the file was not transcribed ({ViewModel.State}: {ViewModel.Message})");
            return (import, answer);
        }
    }
}
