// A SECOND FILE JOB ASKS FIRST (the Windows half of macOS #1425)
//
// Drives the real entry points, the tray's Transcribe File and History's two Retry
// commands, over a gate whose question the test answers and a transcriber it holds and
// releases. FileJobGate's own rules are in HyperWhisper.OpenedFiles.Tests.

using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.FileJobs;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;
using HyperWhisper.Views.Windows;
using Microsoft.EntityFrameworkCore;
using NAudio.Wave;

namespace HyperWhisper.SmokeTests;

internal static class FileJobAskFirstChecks
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static void RunAll(Action<string, Action> run, Func<Application> ensureApplication)
    {
        run("file job: the tray offers Transcribe File during a file job, not during a dictation's transcription", () =>
        {
            var vm = (MainViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            SetField(vm, "_isTranscribing", true);
            Assert(!vm.CanOfferTrayFileTranscription, "offered while a dictation transcribes");
            SetField(vm, "_isFileTranscribing", true);
            Assert(!vm.CanOfferTrayFileTranscription, "offered while a dictation transcribes beside a file");
            SetField(vm, "_isTranscribing", false);
            Assert(vm.CanOfferTrayFileTranscription, "greyed out while a file job runs");
            SetField(vm, "_isModelLoading", true);
            Assert(!vm.CanOfferTrayFileTranscription, "offered while a model loads");
        });

        run("file job: Keep Running leaves the running import alone; Cancel It and Start keeps its row and runs the new one", () => WithRig(rig =>
        {
            var first = rig.Pick("first.wav");
            var firstAudio = rig.WaitForStart(1);
            Assert(rig.Vm.IsFileTranscribing && rig.Vm.CanOfferTrayFileTranscription, "the tray is greyed out while the import runs");
            Assert(rig.OfferedWhenTranscribingChanged.SequenceEqual(new[] { true }),
                "the tray read a greyed-out state when the import started");
            Assert(!rig.Vm.CanStartOpenedFile, "an opened file would start beside the import");

            rig.Answer = false;
            Wait(rig.Pick("second.wav"), "the kept-running pick");
            Assert(rig.Asked == 1 && rig.OfferedWhileAsking == false, $"asked {rig.Asked} times, tray offered while asking: {rig.OfferedWhileAsking}");
            Assert(rig.Started.Count == 1 && rig.Rows().Count == 1, "Keep Running left something of the second file behind");
            Assert(!first.IsCompleted && rig.Hidden == 0, "Keep Running touched the running import");
            Assert(!rig.Vm.IsFileDialogOpen, "the dialog flag stayed up after the answer");

            rig.Answer = true;
            var third = rig.Pick("third.wav");
            rig.WaitForStart(2);
            Wait(first, "the replaced import");
            Assert(rig.Hidden >= 1, "the replaced import's progress window stayed open");
            var kept = rig.Rows().Single(row => row.AudioFilePath == firstAudio);
            var cancelled = Loc.S("status.fileTranscriptionCancelled");
            Assert(kept.Status == TranscriptStatus.Failed && kept.FailedReason == cancelled && kept.Text == cancelled,
                $"the replaced import's row is {kept.Status}, '{kept.FailedReason}'");
            Assert(File.Exists(firstAudio), "the replaced import's audio is gone, so Retry cannot run");
            Assert(!third.IsCompleted && rig.Vm.IsFileTranscribing, "the replaced import's end took the new one's state down");

            rig.Release();
            Wait(third, "the replacement");
            Assert(rig.Rows().Count(row => row.Status == TranscriptStatus.Completed && row.Text == "held words") == 1,
                "the replacement did not complete");
            Assert(rig.Toasts.IsEmpty, $"toasted [{string.Join(" | ", rig.Toasts)}]");
            Assert(!rig.Gate.IsBusy && !rig.Vm.IsFileTranscribing && rig.Vm.CanStartOpenedFile, "the gate stayed held");
        }));

        run("file job: the user's own cancel keeps the row and its audio for Retry", () => WithRig(rig =>
        {
            var import = rig.Pick("cancelled.wav");
            var audio = rig.WaitForStart(1);
            rig.Vm.HandleCancelRequest().GetAwaiter().GetResult();
            Assert(!rig.Vm.CanCancelShortcut() && !import.IsCompleted, "Escape, which belongs to the dictation, cancelled the file");
            rig.CancelInProgressWindow!();
            Wait(import, "the cancelled import");
            var kept = rig.Rows().Single();
            Assert(kept.Status == TranscriptStatus.Failed && kept.FailedReason == Loc.S("status.fileTranscriptionCancelled")
                    && File.Exists(audio) && new TranscriptViewModel(kept).CanRetry,
                $"the cancelled row is {kept.Status}, '{kept.FailedReason}'");
            Assert(!rig.Gate.IsBusy, "the gate stayed held");
        }));

        run("file job: a dictation that starts under the question refuses the pick and frees the gate", () => WithRig(rig =>
        {
            var running = rig.Gate.TryBegin()!;
            rig.OnAsk = () =>
            {
                rig.Gate.End(running);
                SetField(rig.Vm, "_isRecording", true);
            };
            rig.Answer = true;
            Wait(rig.Pick("refused.wav"), "the refused pick");
            SetField(rig.Vm, "_isRecording", false);
            Assert(rig.Toasts.SequenceEqual(new[] { Loc.S("errors.fileTranscriptionBusy") }), $"toasted [{string.Join(" | ", rig.Toasts)}]");
            Assert(rig.Started.Count == 0 && rig.Rows().Count == 0 && !rig.Gate.IsBusy, "the refused pick started or kept the gate");
        }));

        run("file job: an import replaced after its text arrived keeps the text", () => WithRig(rig =>
        {
            var row = HistoryService.Instance.CreateProcessingTranscript(1.0, rig.Mode.Name, audioFilePath: null);
            row.Text = "finished words";
            row.Status = TranscriptStatus.Completed;
            HistoryService.Instance.KeepCancelledFileJob(row);
            var saved = rig.Rows().Single();
            Assert(saved.Status == TranscriptStatus.Completed && saved.Text == "finished words" && saved.FailedReason == null,
                $"the finished row became {saved.Status}, '{saved.Text}'");
        }));

        run("file job: a replaced import leaves the queue for the model lock at once, without the lock", () => WithRig(rig =>
        {
            using var modelLoadLock = new SemaphoreSlim(0, 1);   // an unrelated model load holds it
            SetField(rig.Vm, "_modelLoadLock", modelLoadLock);
            var waitForLock = typeof(MainViewModel).GetMethod("WaitForModelLoadLockAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using var replaced = new CancellationTokenSource();
            var wait = (Task<bool>)waitForLock.Invoke(rig.Vm, new object[] { replaced.Token })!;
            Assert(!wait.IsCompleted, "did not queue behind the running load");
            replaced.Cancel();
            Wait(wait, "the queued import");
            Assert(!wait.Result, "went on to load its model after it was replaced");

            // The load ends: the cancelled wait must not have taken the lock with it.
            modelLoadLock.Release();
            wait = (Task<bool>)waitForLock.Invoke(rig.Vm, new object[] { CancellationToken.None })!;
            Wait(wait, "the next import");
            Assert(wait.Result && modelLoadLock.CurrentCount == 0, "the next import did not get the lock");
        }));

        run("history retry: a second retry reaches the question; the replaced row is untouched and shows no error", () => WithRig(rig =>
        {
            // No constructor: the page's timers, player and list are not part of a retry.
            var history = (HistoryViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(HistoryViewModel));
            history.FileJobs = rig.Gate;
            var errors = new List<string>();
            var busyAtError = false;
            history.ShowRetryFailedOverride = text => { errors.Add(text); busyAtError = rig.Gate.IsBusy; };
            var starts = 0;
            var release = new TaskCompletionSource<TranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(history, "_retryHandler", new TranscriptionRetryHandler(
                (_, _, _, _, _, token, _) => { Interlocked.Increment(ref starts); return release.Task.WaitAsync(token); },
                _ => { }));

            var one = FailedRow(rig.WriteWav("one.wav"));
            var two = FailedRow(rig.WriteWav("two.wav"));
            // What the Retry command runs once it has found the row's mode.
            Task Retry(TranscriptViewModel row)
            {
                Assert(history.RetryTranscriptCommand.CanExecute(null), "a running retry disables the command");
                return history.RetryRowAsync(row, rig.Mode);
            }

            var first = Retry(one);
            Assert(starts == 1 && one.IsRetrying && rig.Gate.IsBusy, "the retry did not start under the gate");
            Wait(Retry(one), "the repeat on the same row");
            Assert(rig.Asked == 0 && starts == 1, "retrying a row that is already retrying did something");

            rig.Answer = false;
            Wait(Retry(two), "the kept-running retry");
            Assert(rig.Asked == 1 && starts == 1 && !two.IsRetrying && !first.IsCompleted, "Keep Running changed something");

            rig.Answer = true;
            var second = Retry(two);
            Wait(first, "the replaced retry");
            Assert(!one.IsRetrying && one.Status == TranscriptStatus.Failed && one.FailedReason == "old reason"
                   && one.Text == "old text" && one.RetryCount == 2 && one.LastRetryDate == OldRetry,
                $"the replaced row is now {one.Status}, '{one.FailedReason}', '{one.Text}', {one.RetryCount}");
            Assert(errors.Count == 0, $"the replaced retry showed '{errors.FirstOrDefault()}'");
            Assert(SpinWait.SpinUntil(() => Volatile.Read(ref starts) == 2, Limit), "the replacement did not start");

            // The box waits for the user, so the gate must be free before it shows.
            release.SetException(new InvalidOperationException("boom"));
            Wait(second, "the failing retry");
            Assert(errors.Count == 1 && !busyAtError, $"{errors.Count} error boxes, gate held under it: {busyAtError}");
            Assert(two.RetryCount == 3 && !rig.Gate.IsBusy, "the failed retry was not recorded or kept the gate");
        }));

        run("file job question: Keep Running is the default and Escape's answer, and only the other button says yes", () =>
        {
            var app = ensureApplication();
            var shutdownMode = app.ShutdownMode;
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                bool Answer(Action<FileJobBusyWindow> choose)
                {
                    var answer = FileJobBusyWindow.AskAsync();
                    var window = app.Windows.OfType<FileJobBusyWindow>().Single();
                    Assert(window.IsVisible && window.Topmost && window.Owner == null, "the question is hidden or can be hidden");
                    Assert(!answer.IsCompleted, "answered before the user chose");
                    choose(window);
                    Assert(answer.IsCompleted, "no answer after the window closed");
                    Assert(!app.Windows.OfType<FileJobBusyWindow>().Any(), "the question stayed open");
                    return answer.Result;
                }

                static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert(!Answer(window =>
                {
                    Assert(window.KeepRunningButton.IsDefault && window.KeepRunningButton.IsCancel
                           && !window.CancelAndStartButton.IsDefault && !window.CancelAndStartButton.IsCancel,
                        "Enter or Escape does not mean Keep Running");
                    Assert(window.KeepRunningButton.Content as string == Loc.S("transcribe.file.busy.keepRunning")
                           && window.CancelAndStartButton.Content as string == Loc.S("transcribe.file.busy.cancelAndStart"),
                        $"the buttons read '{window.KeepRunningButton.Content}' and '{window.CancelAndStartButton.Content}'");
                    Click(window.KeepRunningButton);
                }), "Keep Running answered yes");
                Assert(!Answer(window => window.Close()), "closing the window answered yes");
                Assert(Answer(window => Click(window.CancelAndStartButton)), "Cancel It and Start answered no");
            }
            finally
            {
                foreach (var window in app.Windows.OfType<FileJobBusyWindow>().ToArray()) window.Close();
                app.ShutdownMode = shutdownMode;
            }
        });
    }

    // =========================================================================
    // RIG
    // =========================================================================

    private static readonly DateTime OldRetry = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Rig
    {
        private readonly TaskCompletionSource<TranscriptionResult> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Rig(MainViewModel vm, Mode mode, string folder)
        {
            (Vm, Mode, Folder) = (vm, mode, folder);
            Gate = new FileJobGate
            {
                ConfirmReplace = () =>
                {
                    Asked++;
                    OfferedWhileAsking = vm.CanOfferTrayFileTranscription;
                    OnAsk?.Invoke();
                    return Task.FromResult(Answer);
                },
            };
            vm.FileJobs = Gate;
            vm.TranscribeFileOverride = (path, _, token) =>
            {
                Started.Enqueue(path);
                return _release.Task.WaitAsync(token);
            };
            vm.ShowErrorToastRequested += (_, e) => Toasts.Enqueue(e.Message);
            vm.ShowFileProgressRequested += (_, e) => CancelInProgressWindow = e.OnCancel;
            vm.HideFileProgressRequested += (_, _) => Interlocked.Increment(ref _hidden);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsFileTranscribing))
                    OfferedWhenTranscribingChanged.Enqueue(vm.CanOfferTrayFileTranscription);
            };
        }

        private int _hidden;

        public MainViewModel Vm { get; }
        public Mode Mode { get; }
        public string Folder { get; }
        public FileJobGate Gate { get; }
        public bool Answer { get; set; }
        public Action? OnAsk { get; set; }
        public Action? CancelInProgressWindow { get; private set; }
        public int Asked { get; private set; }
        public bool? OfferedWhileAsking { get; private set; }
        public int Hidden => Volatile.Read(ref _hidden);
        public System.Collections.Concurrent.ConcurrentQueue<string> Started { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> Toasts { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<bool> OfferedWhenTranscribingChanged { get; } = new();

        /// <summary>The tray's Transcribe File, with this file picked in the dialog.</summary>
        public Task Pick(string name)
        {
            var path = WriteWav(name);
            Vm.ShowFileDialogOverride = dialog =>
            {
                dialog.FileName = path;
                return true;
            };
            return Vm.TranscribeFileWithModeAsync(Mode);
        }

        /// <summary>Waits for the nth transcription to start and returns the audio it got.</summary>
        public string WaitForStart(int count)
        {
            Assert(SpinWait.SpinUntil(() => Started.Count >= count, Limit),
                $"transcription {count} never started; toasts [{string.Join(" | ", Toasts)}]");
            return Started.ElementAt(count - 1);
        }

        public void Release() => _release.TrySetResult(new TranscriptionResult("held words", "held words", "Held"));

        public string WriteWav(string name)
        {
            var path = Path.Combine(Folder, name);
            using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
            writer.Write(new byte[32000], 0, 32000);
            return path;
        }

        public List<Transcript> Rows()
        {
            using var db = new HyperWhisperDbContext();
            return db.Transcripts.AsNoTracking().Where(row => row.Mode == Mode.Name).ToList();
        }
    }

    private static void WithRig(Action<Rig> check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        // The harness pumps no dispatcher, so an awaited continuation must not be posted to one.
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        var settings = SettingsService.Instance;
        var storeAsM4A = settings.StoreAsM4A;
        settings.StoreAsM4A = false;
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"filejob-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        using var shortcuts = new KeyboardShortcutService();
        using var pushToTalk = new PushToTalkMonitor();
        Rig? rig = null;
        try
        {
            var mode = ModeDefaults.GetDefaultModes().Single();
            mode.Id = Guid.NewGuid();
            mode.Name = $"FileJob {mode.Id:N}";
            mode.ProviderType = "cloud";
            mode.CloudProvider = "openai";
            mode.PostProcessingMode = 0;
            rig = new Rig(ScriptGuardPorts.NewDictationViewModel(shortcuts, pushToTalk, recorder: null, mode), mode, folder);
            check(rig);
        }
        finally
        {
            if (rig != null)
            {
                rig.Release();
                SpinWait.SpinUntil(() => !rig.Gate.IsBusy, Limit);
                foreach (var row in rig.Rows()) HistoryService.Instance.DeleteTranscript(row.Id);
            }
            settings.StoreAsM4A = storeAsM4A;
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static TranscriptViewModel FailedRow(string audioPath) => new(new Transcript
    {
        Id = Guid.NewGuid(),
        Text = "old text",
        AudioFilePath = audioPath,
        Status = TranscriptStatus.Failed,
        FailedReason = "old reason",
        RetryCount = 2,
        LastRetryDate = OldRetry,
    });

    private static void Wait(Task task, string what)
    {
        Assert(Task.WhenAny(task, Task.Delay(Limit)).GetAwaiter().GetResult() == task, $"{what} did not end");
        task.GetAwaiter().GetResult();
    }

    private static void SetField(object target, string name, object? value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().Name, name)).SetValue(target, value);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
