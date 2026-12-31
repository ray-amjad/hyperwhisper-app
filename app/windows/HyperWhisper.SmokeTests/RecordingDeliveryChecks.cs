// RECORDING AND DELIVERY: THE DICTATION FLOW
//
// The real start, stop and delivery path of MainViewModel with a fake microphone,
// transcriber and paste target. The rules behind it run without a window in
// HyperWhisper.RecordingDelivery.Tests.

using System.IO;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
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

        run("dictation: a cloud mode without a network or a key is refused before the microphone opens", () => WithRig(rig =>
        {
            rig.Vm.CloudStartBlockOverride = null;

            rig.Vm.IsOnlineOverride = () => false;
            rig.Vm.CloudAccountKeyPresentOverride = () => true;
            rig.Vm.StartRecordingAsync().GetAwaiter().GetResult();
            Assert(!rig.Recorder.Recording && !rig.Vm.IsRecording, "an offline cloud mode opened the microphone");
            Assert(rig.Toasts.SequenceEqual([Loc.S("alerts.api.internet.offline")]), $"offline showed '{rig.Toasts.LastOrDefault()}'");

            rig.Vm.IsOnlineOverride = () => true;
            rig.Vm.CloudAccountKeyPresentOverride = () => false;
            rig.Vm.StartRecordingAsync().GetAwaiter().GetResult();
            Assert(!rig.Recorder.Recording && !rig.Vm.IsRecording, "a cloud mode without an account opened the microphone");
            Assert(rig.Toasts.Count == 2, $"a missing account showed {rig.Toasts.Count - 1} messages");

            rig.Vm.CloudAccountKeyPresentOverride = () => true;
            rig.Dictate();
            Assert(rig.Transcribed.Count == 1 && rig.Toasts.Count == 2, "a ready cloud mode did not record");
        }));

        run("dictation: a microphone that comes back after sleep is used without a second try", () => WithRig(rig =>
        {
            var microphone = rig.Vm.SelectedAudioDevice;
            var looks = 0;
            rig.Vm.SelectedAudioDevice = null;
            rig.Vm.RefreshMicrophonesOverride = () => { if (++looks == 2) rig.Vm.SelectedAudioDevice = microphone; };
            rig.Dictate();
            Assert(looks == 2 && rig.Transcribed.Count == 1 && rig.Toasts.Count == 0,
                $"{looks} looks, {rig.Transcribed.Count} transcriptions, {rig.Toasts.Count} messages");
        }));

        run("dictation: the bar stays with its text when nothing was pasted, and closes by itself after a paste", () => WithRig(rig =>
        {
            var (shown, timed, hidden) = (0, 0, 0);
            rig.Vm.ShowCopiedRequested += (_, _) => shown++;
            rig.Vm.HideOverlayAfterHoldRequested += (_, _) => timed++;
            rig.Vm.HideOverlayRequested += (_, _) => hidden++;

            rig.PasteResult = SmartPasteResult.CopiedToClipboard;
            rig.Dictate();
            Assert((shown, timed, hidden) == (1, 0, 0), $"not pasted: shown {shown}, timed {timed}, hidden {hidden}");
            rig.Vm.CloseUndeliveredText();
            Assert(hidden == 1, "Close did not hide the bar");

            rig.PasteResult = SmartPasteResult.Pasted;
            rig.Dictate();
            Assert((shown, timed, hidden) == (1, 1, 1), $"pasted: shown {shown}, timed {timed}, hidden {hidden}");
        }));

        run("dictation: a recording that cannot be read is kept, and Retry completes its row and delivers the text", () => WithRig(rig =>
        {
            var (retry, copied, picks) = (0, 0, new List<IReadOnlyList<Mode>>());
            rig.Vm.ShowRetryRequested += (_, _) => retry++;
            rig.Vm.ShowCopiedRequested += (_, _) => copied++;
            rig.Vm.PickRetryModeRequested += (_, modes) => picks.Add(modes);
            rig.Vm.FileJobs = new HyperWhisper.Services.FileJobs.FileJobGate();
            rig.Vm.RecordingReadableOverride = _ => Task.FromResult(false);
            rig.PasteResult = SmartPasteResult.CopiedToClipboard;

            rig.Dictate();
            Assert(retry == 1 && rig.Transcribed.Count == 0, $"{retry} offers, {rig.Transcribed.Count} transcriptions");
            Assert(rig.Toasts.SequenceEqual([Loc.S("audio.error.readFile")]), $"showed '{rig.Toasts.LastOrDefault()}'");
            Assert(rig.Statuses().SequenceEqual([TranscriptStatus.Failed]), "the recording has no failed History row");

            // Its mode is gone: nothing is sent, the user picks.
            rig.Vm.RetryModesOverride = () => [rig.Modes[1]];
            rig.Vm.RetryPendingRecordingAsync().GetAwaiter().GetResult();
            Assert(picks.Count == 1 && rig.Transcribed.Count == 0, "a deleted mode was replaced without asking");

            rig.Vm.RetryPendingRecordingAsync(rig.Modes[1]).GetAwaiter().GetResult();
            Assert(rig.Transcribed.Count == 1 && rig.Transcribed[0].Mode.Name == rig.Modes[1].Name, "the picked mode did not run");
            Assert(copied == 1, "the text of the retry was not delivered");
            Assert(rig.Statuses().SequenceEqual([TranscriptStatus.Completed]), "the retry did not complete the same row");

            rig.Vm.RetryPendingRecordingAsync().GetAwaiter().GetResult();
            Assert(rig.Transcribed.Count == 1, "a finished retry ran again");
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

        public List<TranscriptStatus> Statuses()
        {
            using var db = new HyperWhisperDbContext();
            return db.Transcripts.AsNoTracking()
                .Where(t => t.Mode != null && t.Mode.StartsWith(ModePrefix)).Select(t => t.Status).ToList();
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
