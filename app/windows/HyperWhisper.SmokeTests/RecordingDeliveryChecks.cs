// RECORDING AND DELIVERY: THE DICTATION FLOW
//
// The real start, stop and delivery path of MainViewModel with a fake microphone,
// transcriber and paste target. The rules behind it run without a window in
// HyperWhisper.RecordingDelivery.Tests.

using System.IO;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.SmokeTests;

internal static class RecordingDeliveryChecks
{
    private const string ModePrefix = "G-Delivery ";

    public static void RunAll(Action<string, Action> run)
    {
        run("dictation: a tap under one second is dropped without a transcription, a History row or a message", () => WithRig(rig =>
        {
            foreach (var (recorded, kept) in new[] { (0.2, false), (0.999, false), (1.0, true) })
            {
                rig.Recorder.Duration = TimeSpan.FromSeconds(recorded);
                var before = rig.Transcribed.Count;
                rig.Dictate();
                Assert(rig.Transcribed.Count == before + (kept ? 1 : 0), $"{recorded} s: {rig.Transcribed.Count - before} transcriptions ran");
                Assert(!rig.Vm.IsRecording && !rig.Vm.IsTranscribing, $"{recorded} s: the dictation did not end");
            }

            Assert(rig.HistoryRows() == 1, $"{rig.HistoryRows()} History rows, expected 1: a tap left one");
            Assert(rig.Toasts.Count == 0, $"a tap showed '{rig.Toasts.FirstOrDefault()}'");
        }));
    }

    private sealed class Rig
    {
        public required MainViewModel Vm { get; init; }
        public required ScriptGuardPorts.FakeDictationRecorder Recorder { get; init; }
        public required Mode[] Modes { get; init; }
        public List<(string AudioPath, Mode Mode)> Transcribed { get; } = [];
        public List<string> Toasts { get; } = [];
        public SmartPasteResult PasteResult { get; set; } = SmartPasteResult.Pasted;

        public void Dictate(Action? whileRecording = null)
        {
            Vm.StartRecordingAsync().GetAwaiter().GetResult();
            whileRecording?.Invoke();
            Vm.StopRecordingAndTranscribeAsync().GetAwaiter().GetResult();
        }

        public int HistoryRows()
        {
            using var db = new HyperWhisperDbContext();
            return db.Transcripts.AsNoTracking().Count(t => t.Mode != null && t.Mode.StartsWith(ModePrefix));
        }
    }

    private static void WithRig(Action<Rig> check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        var settings = SettingsService.Instance;
        var saved = (settings.AutoPasteEnabled, settings.AutocapitalizeInsert, settings.AutoIncreaseMicVolume,
            settings.StoreAsM4A, settings.MediaControlMode, settings.EnableSoundEffects);
        using var shortcuts = new KeyboardShortcutService();
        using var pushToTalk = new PushToTalkMonitor();
        Rig? rig = null;
        try
        {
            settings.AutoPasteEnabled = true;
            settings.AutocapitalizeInsert = false;
            settings.AutoIncreaseMicVolume = false;
            settings.StoreAsM4A = false;
            settings.MediaControlMode = "off";
            settings.EnableSoundEffects = false;

            Mode NewMode(string name)
            {
                var mode = ModeDefaults.GetDefaultModes().Single();
                mode.Id = Guid.NewGuid();
                mode.Name = ModePrefix + name;
                mode.PostProcessingMode = 0;
                mode.EnableScreenOCR = false;
                return mode;
            }

            Mode[] modes = [NewMode("One"), NewMode("Two")];
            var recorder = new ScriptGuardPorts.FakeDictationRecorder();
            var vm = ScriptGuardPorts.NewDictationViewModel(shortcuts, pushToTalk, recorder, modes);
            var built = rig = new Rig { Vm = vm, Recorder = recorder, Modes = modes };
            vm.TranscribeRecordingOverride = (audioPath, mode) =>
            {
                built.Transcribed.Add((audioPath, mode));
                return Task.FromResult(new TranscriptionResult("Hello.", "Hello.", "G-Delivery Provider"));
            };
            vm.DeliverAutoPasteOverride = _ => Task.FromResult((built.PasteResult, false));
            vm.ShowErrorToastRequested += (_, e) => built.Toasts.Add(e.Message);
            check(built);
        }
        finally
        {
            if (rig?.Vm.IsRecording == true)
            {
                try { rig.Vm.ConfirmCancelRecordingAsync().GetAwaiter().GetResult(); }
                catch (Exception) { /* best effort */ }
            }
            using (var db = new HyperWhisperDbContext())
            {
                var ids = db.Transcripts.AsNoTracking()
                    .Where(t => t.Mode != null && t.Mode.StartsWith(ModePrefix)).Select(t => t.Id).ToList();
                foreach (var id in ids) HistoryService.Instance.DeleteTranscript(id);
            }
            foreach (var (audioPath, _) in rig?.Transcribed ?? [])
            {
                try { File.Delete(audioPath); } catch { /* best effort */ }
            }
            settings.AutoPasteEnabled = saved.AutoPasteEnabled;
            settings.AutocapitalizeInsert = saved.AutocapitalizeInsert;
            settings.AutoIncreaseMicVolume = saved.AutoIncreaseMicVolume;
            settings.StoreAsM4A = saved.StoreAsM4A;
            settings.MediaControlMode = saved.MediaControlMode;
            settings.EnableSoundEffects = saved.EnableSoundEffects;
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
