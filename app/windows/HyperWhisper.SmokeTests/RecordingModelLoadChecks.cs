// DICTATION AND ITS LOCAL MODEL (issues #3018, #3184, #2839)
//
// These checks drive the real push-to-talk handlers and the real start, stop and
// cancel path of MainViewModel with a fake microphone and paste target. The
// Parakeet stand-in daemon (cmd.exe) sends READY only when the check says so.
// The Whisper check sends the recording through the client to a fake worker.

using System.Diagnostics;
using System.IO;
using System.Reflection;
using HyperWhisper.Data;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;
using HyperWhisper.WhisperWorker;
using HyperWhisper.WhisperWorker.Tests;
using Microsoft.EntityFrameworkCore;

namespace HyperWhisper.SmokeTests;

internal static class RecordingModelLoadChecks
{
    private const string ModelId = "qwen3-asr-0.6b";
    private const string OtherModelId = "parakeet-v2";
    private const string ModeNamePrefix = "G3018 ";

    /// <summary>How long a check gives the app to act wrongly before it asserts it did not.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(600);

    public static void RunAll(Action<string, Action> run)
    {
        run("dictation: letting go of push-to-talk while the model loads leaves the microphone closed (#3018)", () =>
            WithRig(async rig =>
            {
                rig.PressPushToTalk();
                await rig.Daemon.WaitStartedAsync();
                rig.ReleasePushToTalk();
                rig.Daemon.SendReady();

                await rig.UntilLoadedAsync();
                await Task.Delay(Settle);
                Assert(rig.Recorder.Starts == 0 && !rig.Vm.IsRecording,
                    $"the microphone opened after the key was released (starts={rig.Recorder.Starts}, recording={rig.Vm.IsRecording})");
                Assert(ParakeetGuiLoadReloadChecks.PendingRequests(rig.Service) == 0, "the abandoned start still holds the model");

                // The next press, on the model that load left warm, records and its release stops it.
                rig.PressPushToTalk();
                await Until(() => rig.Vm.IsRecording, "the press after an abandoned start did not record");
                rig.ReleasePushToTalk();
                await Until(() => rig.Transcribed.Count == 1 && !rig.Vm.IsTranscribing, "the release did not stop and transcribe");
            }));

        run("dictation: releasing during context capture leaves a newer press in charge of the file gate and lease (#3018, #2839)", () =>
            WithRig(async rig =>
            {
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                rig.Vm.CaptureRecordingContextOverride = _ => first.Task;
                var tap = rig.Vm.StartRecordingAsync(fromPushToTalk: true);
                rig.ReleasePushToTalk();
                rig.Vm.CaptureRecordingContextOverride = _ => second.Task;
                var next = rig.Vm.StartRecordingAsync(fromPushToTalk: true);

                first.SetResult();
                await tap.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(!next.IsCompleted && !rig.Vm.CanStartOpenedFile && !rig.Vm.CanOfferTrayFileTranscription,
                    "the abandoned start released the newer start's file gate");
                Assert(ParakeetGuiLoadReloadChecks.PendingRequests(rig.Service) == 1, "expected only the newer start's lease");

                rig.ReleasePushToTalk();
                second.SetResult();
                await next.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(!rig.Daemon.Started && rig.Recorder.Starts == 0, "an abandoned start loaded a model or opened the microphone");
                Assert(rig.Vm.CanStartOpenedFile && rig.Vm.CanOfferTrayFileTranscription && !rig.Service.IsInUse,
                    "the final release left the file gate or daemon reserved");
            }));

        run("dictation: another key pressed with push-to-talk while the model loads leaves the microphone closed (#3018)", () =>
            WithRig(async rig =>
            {
                rig.PressPushToTalk();
                await rig.Daemon.WaitStartedAsync();
                rig.Raise("OnPushToTalkInterfered");
                rig.Daemon.SendReady();

                await rig.UntilLoadedAsync();
                await Task.Delay(Settle);
                Assert(rig.Recorder.Starts == 0 && !rig.Vm.IsRecording, "the microphone opened after the start was interfered with");
            }));

        run("dictation: a push-to-talk tap and then a real press during one load records once, until its own release (#3018)", () =>
            WithRig(async rig =>
            {
                rig.PressPushToTalk();
                await rig.Daemon.WaitStartedAsync();
                rig.ReleasePushToTalk();
                rig.PressPushToTalk();
                rig.Daemon.SendReady();

                await Until(() => rig.Vm.IsRecording, "the second press did not record");
                await Task.Delay(Settle);
                Assert(rig.Recorder.Starts == 1 && rig.Vm.IsRecording, $"the microphone was opened {rig.Recorder.Starts} times");
                Assert(ParakeetGuiLoadReloadChecks.PendingRequests(rig.Service) <= 1, "both starts hold the model");
                rig.ReleasePushToTalk();
                await Until(() => rig.Transcribed.Count == 1 && !rig.Vm.IsTranscribing, "the release did not stop and transcribe");
            }));

        run("dictation: a second toggle or the cancel shortcut while the model loads ends the start; a push-to-talk release does not (#3018)", () =>
        {
            foreach (var shortcut in new[] { "toggle", "cancel" })
            {
                WithRig(async rig =>
                {
                    var start = rig.PressShortcutAsync("toggle");
                    await rig.Daemon.WaitStartedAsync();
                    rig.ForgetToggleDebounce();
                    Assert(rig.Vm.CanCancelShortcut(), "Esc must cancel a pending recording start");
                    var second = rig.PressShortcutAsync(shortcut);
                    Assert(!rig.Vm.CanCancelShortcut(), "an abandoned start must let Esc through");
                    rig.Daemon.SendReady();
                    await Task.WhenAll(start, second).WaitAsync(TimeSpan.FromSeconds(20));
                    await Task.Delay(Settle);
                    Assert(rig.Recorder.Starts == 0 && !rig.Vm.IsRecording, $"{shortcut}: the microphone opened (starts={rig.Recorder.Starts})");
                });
            }

            WithRig(async rig =>
            {
                var start = rig.PressShortcutAsync("toggle");
                await rig.Daemon.WaitStartedAsync();
                rig.ReleaseToggle();
                rig.PressPushToTalk();
                rig.ReleasePushToTalk();
                rig.Daemon.SendReady();
                await start.WaitAsync(TimeSpan.FromSeconds(20));
                Assert(rig.Vm.IsRecording && rig.Recorder.Starts == 1,
                    $"a push-to-talk tap changed the toggle's start (starts={rig.Recorder.Starts}, recording={rig.Vm.IsRecording})");
            });
        });

        run("dictation: a mode on another Parakeet-family model loads that model before it records (#3184)", () =>
            WithRig(async rig =>
            {
                ParakeetGuiLoadReloadChecks.AttachFakeWarmDaemon(rig.Service, OtherModelId);
                var start = rig.Vm.StartRecordingAsync();
                await Until(() => rig.Vm.IsRecording || rig.Daemon.Started, "the start neither recorded nor loaded");
                Assert(!rig.Vm.IsRecording, $"it records on the old model '{rig.Service.LoadedModelId}'");
                rig.Daemon.SendReady();
                await start.WaitAsync(TimeSpan.FromSeconds(20));
                Assert(rig.Vm.IsRecording && rig.Service.LoadedModelId == ModelId,
                    $"recording={rig.Vm.IsRecording} on '{rig.Service.LoadedModelId}'");
            }));

        run("dictation: a language-only edit reloads a warm Qwen3 model before recording (#3184)", () =>
            WithRig(async rig =>
            {
                ParakeetGuiLoadReloadChecks.AttachFakeWarmDaemon(rig.Service, ModelId);
                ScriptGuardPorts.SetField(rig.Service, "_isQwen3", true);
                ScriptGuardPorts.SetField(rig.Service, "_lastLanguage", "en");
                rig.Local.Language = "fr";
                var start = rig.Vm.StartRecordingAsync();
                await rig.Daemon.WaitStartedAsync();
                Assert(!rig.Vm.IsRecording, "the microphone opened on the old language");
                rig.Daemon.SendReady();
                await start.WaitAsync(TimeSpan.FromSeconds(20));
                Assert(rig.Vm.IsRecording && rig.Service.LoadedLanguage == "fr", "the edited language did not reach the daemon");
            }));

        run("mode switch: a Parakeet-family mode preloads its own model, but not under a running dictation or a Local API job (#3184)", () =>
        {
            WithRig(async rig =>
            {
                Assert(rig.Vm.TrySelectMode(rig.Cloud), "TrySelectMode refused the switch");
                Assert(rig.Vm.TrySelectMode(rig.Local), "TrySelectMode refused the switch back");
                await rig.Daemon.WaitStartedAsync();
                rig.Daemon.SendReady();
                await rig.UntilLoadedAsync();
            });

            WithRig(async rig =>
            {
                Assert(rig.Vm.TrySelectMode(rig.Cloud), "TrySelectMode refused the switch");
                await rig.Vm.StartRecordingAsync();
                Assert(rig.Vm.IsRecording, "the cloud dictation did not start");
                Assert(rig.Vm.TrySelectMode(rig.Local), "TrySelectMode refused the switch");
                await Task.Delay(Settle);
                Assert(!rig.Daemon.Started, "the switch replaced the engine under a running dictation");
            });

            WithRig(async rig =>
            {
                // A Local API job holds another model while some mode is saved.
                var daemon = ParakeetGuiLoadReloadChecks.AttachFakeWarmDaemon(rig.Service, OtherModelId);
                var pid = daemon.Id;
                using var job = await rig.Service.ReloadWhenIdleAsync(
                    OtherModelId, rig.Daemon.MissingModelDirectory, null, CancellationToken.None);
                Assert(rig.Vm.TrySelectMode(rig.Cloud) && rig.Vm.TrySelectMode(rig.Local), "TrySelectMode refused the switch");
                await Task.Delay(Settle);
                Assert(!rig.Daemon.Started && ParakeetGuiLoadReloadChecks.IsRunning(pid),
                    "the preload ended a Local API job's model");

                // The load itself refuses too, for a job that arrives after the caller's own check.
                Assert(!await rig.Service.TryLoadIfIdleAsync(rig.Daemon.MissingModelDirectory, null)
                       && !rig.Daemon.Started && ParakeetGuiLoadReloadChecks.IsRunning(pid),
                    "TryLoadIfIdleAsync touched a daemon that a job holds");
            });

            WithRig(async rig =>
            {
                // The same job arrives while another GUI load holds the model lock, and the
                // switch queues behind that load.
                var daemon = ParakeetGuiLoadReloadChecks.AttachFakeWarmDaemon(rig.Service, OtherModelId);
                var pid = daemon.Id;
                var modelLoadLock = rig.ModelLoadLock;
                await modelLoadLock.WaitAsync();
                rig.Vm.IsModelLoading = true;
                using var job = await rig.Service.ReloadWhenIdleAsync(
                    OtherModelId, rig.Daemon.MissingModelDirectory, null, CancellationToken.None);
                Assert(rig.Vm.TrySelectMode(rig.Cloud) && rig.Vm.TrySelectMode(rig.Local), "TrySelectMode refused the switch");
                rig.Vm.IsModelLoading = false;
                modelLoadLock.Release();
                await Task.Delay(Settle);
                Assert(!rig.Daemon.Started && ParakeetGuiLoadReloadChecks.IsRunning(pid),
                    "the preload queued behind a load ended a Local API job's model");
            });
        });

        run("dictation: a short Whisper recording overlaps loading on first use and after idle (#3127)", () =>
            WithRig(async rig =>
            {
                var model = WhisperModelInfo.AllModels.Single(m => m.Type == "tiny");
                var path = new WhisperModelService().GetModelPath(model);
                Assert(!File.Exists(path), "precondition: the scratch profile already has the Whisper model");
                try
                {
                    Program.WriteGgmlFile(path, model.SizeInBytes);
                    var launcher = new FakeLauncher(_ => new FakeBehavior
                    {
                        Handle = async (process, command) =>
                        {
                            if (command is WhisperWorkerLoadCommand) await Task.Delay(750);
                            await FakeBehavior.DefaultHandle(process, command);
                        }
                    });
                    using var whisper = new TranscriptionService(isShared: false, launcher);
                    await whisper.InitializeAsync(path);
                    // Keep the first transcription's WMI hardware survey out of the comparison.
                    ScriptGuardPorts.SetField(whisper, "_hasLoggedGpuDiagnostics", true);
                    ScriptGuardPorts.SetField(rig.Vm, "_transcriptionService", whisper);
                    rig.Local.LocalEngine = "whisper";
                    rig.Local.ModelType = model.Type;
                    rig.Vm.TranscribeRecordingOverride = null; // Route the WAV through the real worker client.

                    async Task<TimeSpan> DictateAsync(int expectedStarts)
                    {
                        // Recording itself also requests warm-up. Check the earlier prewarm separately.
                        rig.Vm.CaptureRecordingContextOverride = async _ =>
                        {
                            await Task.Delay(100); // Allow an idle shutdown to release the worker gate.
                            Assert(launcher.Processes.Count == expectedStarts, "Whisper did not start during context capture");
                        };
                        await rig.Vm.StartRecordingAsync();
                        Assert(rig.Vm.IsRecording, "the Whisper dictation did not start");
                        await Task.Delay(2500); // Fixed speech duration, independent of load completion; roomy for a slow runner.

                        var timer = new Stopwatch();
                        rig.Vm.DeliverAutoPasteOverride = _ =>
                        {
                            timer.Stop();
                            return Task.FromResult((SmartPasteResult.Pasted, false));
                        };
                        timer.Start();
                        await rig.Vm.StopRecordingAndTranscribeAsync();
                        Assert(!timer.IsRunning, "the Whisper dictation never reached paste");
                        return timer.Elapsed;
                    }

                    var first = await DictateAsync(1);
                    var warm = await DictateAsync(1);
                    whisper.SetIdleTimeout(TimeSpan.FromMilliseconds(100));
                    await Until(() => launcher[0].HasExited, "the Whisper worker did not idle out");
                    whisper.SetIdleTimeout(null);
                    var afterIdle = await DictateAsync(2);
                    var limit = warm + TimeSpan.FromMilliseconds(300);
                    Assert(first <= limit && afterIdle <= limit,
                        $"stop to paste took {first} on first use and {afterIdle} after idle, versus {warm} warm");
                }
                finally
                {
                    File.Delete(path);
                }
            }));

        run("dictation: a pending Whisper start reserves the daemon only when it switches to Parakeet (#2839)", () =>
            WithRig(async rig =>
            {
                var model = WhisperModelInfo.AllModels.Single(m => m.Type == "tiny");
                var path = new WhisperModelService().GetModelPath(model);
                Assert(!File.Exists(path), "precondition: the scratch profile already has the Whisper model");
                try
                {
                    Program.WriteGgmlFile(path, model.SizeInBytes);
                    var whisper = new Mode { ProviderType = "local", LocalEngine = "whisper", ModelType = model.Type };
                    ScriptGuardPorts.SetField(rig.Vm, "_selectedMode", whisper);
                    rig.Vm.CaptureRecordingContextOverride = _ =>
                    {
                        Assert(!rig.Service.IsInUse, "Whisper reserved Parakeet during context capture");
                        return Task.CompletedTask;
                    };

                    // Pause the Whisper load behind another GUI load, then let that load
                    // finish with Whisper ready so no native worker needs to start.
                    await rig.ModelLoadLock.WaitAsync();
                    var start = rig.Vm.StartRecordingAsync();
                    var whisperWaitingWithoutLease = !start.IsCompleted && !rig.Service.IsInUse;
                    ParakeetGuiLoadReloadChecks.AttachFakeWarmDaemon(rig.Service, ModelId);
                    Assert(rig.Vm.TrySelectMode(rig.Local), "could not switch to Parakeet");
                    rig.MarkWhisperLoaded(path);
                    rig.ModelLoadLock.Release();

                    await start.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert(whisperWaitingWithoutLease, "Whisper blocked an idle Parakeet reload");
                    Assert(rig.Vm.IsRecording && ParakeetGuiLoadReloadChecks.PendingRequests(rig.Service) == 1,
                        "the recording did not take a lease on the newly selected Parakeet model");
                    await rig.Vm.ConfirmCancelRecordingAsync();
                    Assert(!rig.Service.IsInUse, "cancelling the switched recording left a lease behind");
                }
                finally
                {
                    File.Delete(path);
                }
            }));

        run("dictation: the model stays put from the start of a recording to the end of its transcription (#2839)", () =>
        {
            foreach (var cancel in new[] { false, true })
            {
                WithRig(async rig =>
                {
                    var daemon = ParakeetGuiLoadReloadChecks.AttachFakeWarmDaemon(rig.Service, ModelId);
                    var pid = daemon.Id;
                    await rig.Vm.StartRecordingAsync();
                    Assert(rig.Vm.IsRecording, "the dictation did not start");

                    // The Local API asks for another model while the user speaks.
                    var reload = rig.Service.ReloadWhenIdleAsync(
                        OtherModelId, rig.Daemon.MissingModelDirectory, null, CancellationToken.None);
                    await Task.Delay(Settle);
                    Assert(!reload.IsCompleted && ParakeetGuiLoadReloadChecks.IsRunning(pid),
                        "the reload replaced the model while the user was recording");

                    var reloadedDuringTranscription = false;
                    rig.OnTranscribe = async () =>
                    {
                        await Task.Delay(Settle);
                        reloadedDuringTranscription = reload.IsCompleted || !ParakeetGuiLoadReloadChecks.IsRunning(pid);
                    };
                    if (cancel) await rig.Vm.ConfirmCancelRecordingAsync();
                    else await rig.Vm.StopRecordingAndTranscribeAsync();
                    Assert(!reloadedDuringTranscription, "the reload replaced the model before the dictation was transcribed");
                    Assert(rig.Transcribed.Count == (cancel ? 0 : 1), $"{rig.Transcribed.Count} transcriptions ran");
                    if (!cancel)
                    {
                        var audioPath = rig.Transcribed.Single();
                        using var db = new HyperWhisperDbContext();
                        var row = db.Transcripts.AsNoTracking().Single(t => t.AudioFilePath == audioPath);
                        Assert(row.Status == TranscriptStatus.Completed && row.TranscriptionModelId == ModelId
                            && row.TranscriptionProvider == "G3018 Provider", "History lost the dictation's model or provider");
                    }

                    // The dictation is over: the reload goes ahead (and fails, that model is not installed).
                    await Until(() => reload.IsCompleted, "the reload still waits after the dictation ended");
                    Assert(reload.Exception?.GetBaseException() is TranscriptionException, $"the reload ended {reload.Status}");
                    Assert(ParakeetGuiLoadReloadChecks.PendingRequests(rig.Service) == 0, "the dictation still holds the model");
                });
            }
        });
    }

    private sealed class Rig
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

        public required MainViewModel Vm { get; init; }
        public required CountingRecorder Recorder { get; init; }
        public required ParakeetTranscriptionService Service { get; init; }
        public required ParakeetGuiLoadReloadChecks.StandInDaemon Daemon { get; init; }
        public required Mode Local { get; init; }
        public required Mode Cloud { get; init; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Transcribed { get; } = new();
        public Func<Task>? OnTranscribe { get; set; }

        public void PressPushToTalk() => Raise("OnPushToTalkPressed");

        public void ReleasePushToTalk() => Raise("OnPushToTalkReleased");

        public void Raise(string handler) =>
            Method(handler).Invoke(Vm, [null, EventArgs.Empty]);

        public Task PressShortcutAsync(string name) =>
            (Task)Method("HandleShortcutPressedAsync").Invoke(Vm, [new KeyboardShortcutService.ShortcutEventArgs(name, new KeyboardShortcut())])!;

        public void ReleaseToggle() => ScriptGuardPorts.SetField(Vm, "_toggleShortcutHeld", false);

        public void ForgetToggleDebounce() => ScriptGuardPorts.SetField(Vm, "_lastToggleTime", null);

        public SemaphoreSlim ModelLoadLock =>
            (SemaphoreSlim)typeof(MainViewModel).GetField("_modelLoadLock", Instance)!.GetValue(Vm)!;

        public void MarkWhisperLoaded(string path)
        {
            var service = typeof(MainViewModel).GetField("_transcriptionService", Instance)!.GetValue(Vm);
            typeof(TranscriptionService).GetProperty(nameof(TranscriptionService.LoadedModelPath))!.SetValue(service, path);
        }

        public Task UntilLoadedAsync() =>
            Until(() => Service.IsAvailable && Service.LoadedModelId == ModelId && !Vm.IsModelLoading, "the model never loaded");

        private static MethodInfo Method(string name) =>
            typeof(MainViewModel).GetMethod(name, Instance) ?? throw new MissingMethodException(nameof(MainViewModel), name);
    }

    private static void WithRig(Func<Rig, Task> check)
    {
        DatabaseInitializer.InitializeAsync().GetAwaiter().GetResult();
        var settings = SettingsService.Instance;
        var saved = (settings.AutoPasteEnabled, settings.AutocapitalizeInsert, settings.AutoIncreaseMicVolume,
            settings.StoreAsM4A, settings.MediaControlMode, settings.EnableSoundEffects);

        var models = new ParakeetModelService();
        var modelDirectory = models.GetModelDirectory(ParakeetModelInfo.AllModels.Single(m => m.Id == ModelId));
        Assert(!Directory.Exists(modelDirectory), "precondition: the scratch profile already has the model");

        using var daemon = new ParakeetGuiLoadReloadChecks.StandInDaemon("dictation");
        var service = daemon.CreateService();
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

            // Qwen3 has no pinned file sizes, so empty files count as installed.
            Directory.CreateDirectory(Path.Combine(modelDirectory, "tokenizer"));
            foreach (var file in new[] { "conv_frontend.onnx", "encoder.onnx", "decoder.onnx", @"tokenizer\vocab.json" })
            {
                File.WriteAllText(Path.Combine(modelDirectory, file), "");
            }

            Mode NewMode(string name)
            {
                var mode = ModeDefaults.GetDefaultModes().Single();
                mode.Id = Guid.NewGuid();
                mode.Name = ModeNamePrefix + name;
                mode.PostProcessingMode = 0;
                mode.EnableScreenOCR = false;
                return mode;
            }
            var local = NewMode("Local");
            local.ProviderType = "local";
            local.LocalEngine = "parakeet";
            local.LocalParakeetModel = ModelId;
            local.Language = "auto";
            var cloud = NewMode("Cloud");

            var recorder = new CountingRecorder();
            var vm = ScriptGuardPorts.NewDictationViewModel(shortcuts, pushToTalk, recorder, local, cloud);
            ScriptGuardPorts.SetField(vm, "_parakeetTranscriptionService", service);
            ScriptGuardPorts.SetField(vm, "_parakeetModelService", models);
            ScriptGuardPorts.SetField(vm, "_transcriptionOrchestrator", TranscriptionRuntime.Orchestrator);
            ScriptGuardPorts.SetField(vm, "_modelLoadLock", new SemaphoreSlim(1, 1));
            var built = rig = new Rig { Vm = vm, Recorder = recorder, Service = service, Daemon = daemon, Local = local, Cloud = cloud };
            vm.TranscribeRecordingOverride = async (audioPath, _) =>
            {
                if (built.OnTranscribe is { } during) await during();
                built.Transcribed.Enqueue(audioPath);
                return new TranscriptionResult("Hello.", "Hello.", "G3018 Provider");
            };
            vm.DeliverAutoPasteOverride = _ => Task.FromResult((SmartPasteResult.Pasted, false));

            // On the thread pool: an earlier WPF case can leave a context nothing pumps.
            Task.Run(() => check(built)).GetAwaiter().GetResult();
        }
        finally
        {
            // A failed check can leave a start waiting for READY: end its daemon first.
            service.DisposeModel();
            if (rig?.Vm.IsRecording == true)
            {
                try { rig.Vm.ConfirmCancelRecordingAsync().GetAwaiter().GetResult(); }
                catch (Exception) { /* best effort */ }
            }
            try { Directory.Delete(modelDirectory, recursive: true); } catch { /* best effort */ }
            using (var db = new HyperWhisperDbContext())
            {
                var ids = db.Transcripts.AsNoTracking()
                    .Where(t => t.Mode != null && t.Mode.StartsWith(ModeNamePrefix))
                    .Select(t => t.Id)
                    .ToList();
                foreach (var id in ids) HistoryService.Instance.DeleteTranscript(id);
            }
            settings.AutoPasteEnabled = saved.AutoPasteEnabled;
            settings.AutocapitalizeInsert = saved.AutocapitalizeInsert;
            settings.AutoIncreaseMicVolume = saved.AutoIncreaseMicVolume;
            settings.StoreAsM4A = saved.StoreAsM4A;
            settings.MediaControlMode = saved.MediaControlMode;
            settings.EnableSoundEffects = saved.EnableSoundEffects;
        }
    }

    /// <summary>The suite's fake microphone, counting how often it was opened.</summary>
    private sealed class CountingRecorder : IDictationRecorder
    {
        private readonly ScriptGuardPorts.FakeDictationRecorder _inner = new();
        private int _starts;

        public int Starts => Volatile.Read(ref _starts);
        public TimeSpan Duration => _inner.Duration;
        public long CapturedAudioBytes => _inner.CapturedAudioBytes;
        public bool IsCaptureLost => _inner.IsCaptureLost;

        public event Action? CaptureLost
        {
            add => _inner.CaptureLost += value;
            remove => _inner.CaptureLost -= value;
        }

        public void StartRecording(int deviceNumber)
        {
            Interlocked.Increment(ref _starts);
            _inner.StartRecording(deviceNumber);
        }

        public Result<string> StopRecording() => _inner.StopRecording();
        public void BoostMicVolume(int deviceNumber) { }
        public void RestoreMicVolume() { }
    }

    private static async Task Until(Func<bool> done, string otherwise)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert(clock.Elapsed < TimeSpan.FromSeconds(15), otherwise);
            await Task.Delay(20);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
