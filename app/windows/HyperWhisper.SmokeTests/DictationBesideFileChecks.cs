// DICTATE WHILE A FILE IS TRANSCRIBED (macOS parity)
//
// The real view model with a held file transcription and a fake recorder. Which modes can run
// side by side is in HyperWhisper.HistoryFiles.Tests, which runs without Windows.

using System.IO;
using System.Reflection;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Services;
using HyperWhisper.Services.FileJobs;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;
using NAudio.Wave;

namespace HyperWhisper.SmokeTests;

internal static class DictationBesideFileChecks
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static void RunAll(Action<string, Action> run)
    {
        run("beside a file: a dictation starts, its Escape leaves the file alone, and the file completes", () => WithFileJob("cloud", "cloud", rig =>
        {
            var vm = rig.Vm;
            Assert(vm.StatusText == Loc.S("status.fileTranscribing"), $"the file's line is '{vm.StatusText}'");
            Assert(vm.IsFileTranscribing && !vm.IsTranscribing && !vm.CanCancelShortcut(), "the file job took the dictation's state");

            vm.CaptureRecordingContextOverride = _ => Task.CompletedTask;
            vm.StartRecordingAsync().GetAwaiter().GetResult();
            Assert(vm.IsRecording && rig.Toasts.Count == 0, $"no dictation started; toasts [{string.Join(" | ", rig.Toasts)}]");
            Assert(vm.StatusText == Loc.S("recording.state.recording"), $"while recording the bar says '{vm.StatusText}'");
            Assert(!vm.CanOfferTrayFileTranscription, "another file could start under the dictation");

            vm.HandleCancelRequest().GetAwaiter().GetResult();
            Assert(!vm.IsRecording, "Escape did not cancel the recording");
            Assert(vm.IsFileTranscribing && !rig.Job.IsCompleted, "Escape cancelled the file");

            rig.Release();
            Assert(rig.Job.Wait(Limit), "the file did not end");
            var row = HistoryService.Instance.GetAllTranscripts().Single(t => t.Mode == rig.FileMode.Name);
            Assert(row.Status == TranscriptStatus.Completed && row.Text == "file words", $"the file's row is {row.Status}, '{row.Text}'");
            Assert(!vm.IsFileTranscribing && vm.CanStartOpenedFile, "the file job left its state up");
        }));

        run("beside a file: a dictation that needs another on-device model is refused with a message", () => WithFileJob("cloud", "local", rig =>
        {
            // The held job stands in for one on Parakeet; no model is on the test machine.
            SetField(rig.Vm, "_fileJobMode", new Mode { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "one" });
            rig.Vm.StartRecordingAsync().GetAwaiter().GetResult();
            Assert(!rig.Vm.IsRecording && !rig.Vm.IsModelLoading && rig.Toasts.SequenceEqual([Loc.S("transcribe.file.busy.title")]),
                $"recording {rig.Vm.IsRecording}, toasts [{string.Join(" | ", rig.Toasts)}]");
            rig.Release();
            Assert(rig.Job.Wait(Limit), "the file did not end");
            Assert(!rig.Vm.FileJobKeepsModelFrom(rig.Vm.SelectedMode), "the ended file job still keeps the model");
        }));
    }

    private sealed record Rig(MainViewModel Vm, Mode FileMode, Task Job, Action Release, List<string> Toasts);

    private static void WithFileJob(string fileProvider, string dictationProvider, Action<Rig> check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"beside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var fileMode = new Mode { Id = Guid.NewGuid(), Name = $"Beside {Guid.NewGuid():N}", ProviderType = fileProvider, CloudProvider = "openai" };
        var selected = new Mode { Id = Guid.NewGuid(), Name = "Dictation", ProviderType = dictationProvider, ModelType = "base" };
        using var shortcuts = new KeyboardShortcutService();
        using var pushToTalk = new PushToTalkMonitor();
        try
        {
            var vm = ScriptGuardPorts.NewDictationViewModel(shortcuts, pushToTalk, new ScriptGuardPorts.FakeDictationRecorder(), selected);
            SetField(vm, "_selectedAudioDevice", new AudioDeviceService.AudioDevice(0, "Test microphone"));
            var release = new TaskCompletionSource<TranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new ManualResetEventSlim();
            vm.FileJobs = new FileJobGate();
            vm.TranscribeFileOverride = (_, _, token) =>
            {
                started.Set();
                return release.Task.WaitAsync(token);
            };
            var toasts = new List<string>();
            vm.ShowErrorToastRequested += (_, e) => toasts.Add(e.Message);
            var wav = Path.Combine(folder, "file.wav");
            using (var writer = new WaveFileWriter(wav, new WaveFormat(16000, 16, 1))) writer.Write(new byte[32000], 0, 32000);
            vm.ShowFileDialogOverride = dialog =>
            {
                dialog.FileName = wav;
                return true;
            };

            var job = vm.TranscribeFileWithModeAsync(fileMode);
            Assert(started.Wait(Limit), $"the file never started; toasts [{string.Join(" | ", toasts)}]");
            var rig = new Rig(vm, fileMode, job, () => release.TrySetResult(new TranscriptionResult("file words", "file words", "Held")), toasts);
            try
            {
                check(rig);
            }
            finally
            {
                rig.Release();
                job.Wait(Limit);
            }
        }
        finally
        {
            foreach (var row in HistoryService.Instance.GetAllTranscripts().Where(t => t.Mode == fileMode.Name))
                HistoryService.Instance.DeleteTranscript(row.Id);
            Directory.Delete(folder, recursive: true);
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static void SetField(object target, string name, object? value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().Name, name)).SetValue(target, value);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
