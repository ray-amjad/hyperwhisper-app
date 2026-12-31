// HISTORY RETRY: WHAT A RETRY WRITES (issue #1037)
//
// TranscriptionRetryHandler is what the History "Retry" button runs. Its public
// constructor takes the process-wide orchestrator (a paid Cloud call) and the
// live History database. These checks use its internal constructor instead: a
// scripted transcribe and a list as the save sink, over a cloud mode and a temp
// audio file. Each saved row is copied at save time, because the handler hands
// the sink the view model's own source entity and keeps writing the view model.

using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Services.Transcription;
using HyperWhisper.ViewModels;

namespace HyperWhisper.SmokeTests;

internal static class TranscriptionRetryHandlerChecks
{
    private const string OldReason = "test1037 old reason";

    public static void RunAll(Action<string, Action> run)
    {
        run("history retry: a WAV with no frames stops before transcription, one frame passes (#1356)", () =>
            WithAudio(audio =>
            {
                var rig = new Rig((_, _, _, _, _, _, _) => Task.FromResult(new TranscriptionResult("raw", "final", "Provider")));
                var vm = FailedTranscript(audio);
                var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
                using (new NAudio.Wave.WaveFileWriter(audio, format)) { }

                var thrown = Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));
                Assert(rig.Calls.Count == 0, "a header-only WAV reached transcription");
                Assert(thrown?.Message == MainViewModel.EmptyCaptureMessage && vm.FailedReason == MainViewModel.EmptyCaptureMessage,
                    "the retry did not report an empty microphone capture");

                // A trailing INFO list counts toward the RIFF size, but the data chunk is still empty.
                using (var writer = new BinaryWriter(File.OpenWrite(audio)))
                {
                    writer.Seek(0, SeekOrigin.End);
                    writer.Write("LIST"u8);
                    writer.Write(16);
                    writer.Write("INFOINAM"u8);
                    writer.Write(4);
                    writer.Write("Mic\0"u8);
                    writer.Seek(4, SeekOrigin.Begin);
                    writer.Write((int)writer.BaseStream.Length - 8);
                }
                thrown = Catch(() => rig.Handler.RetryTranscriptionAsync(FailedTranscript(audio), CloudMode()));
                Assert(rig.Calls.Count == 0 && thrown?.Message == MainViewModel.EmptyCaptureMessage,
                    "a WAV with only trailing metadata must report an empty capture before transcription");

                using (new NAudio.Wave.WaveFileWriter(audio, format)) { }
                using (var stream = new FileStream(audio, FileMode.Append))
                    stream.Write(new byte[format.BlockAlign]);
                Await(rig.Handler.RetryTranscriptionAsync(FailedTranscript(audio), CloudMode()));
                Assert(rig.Calls.Count == 1, "an unpatched WAV with audio must be retriable");

                using (var writer = new NAudio.Wave.WaveFileWriter(audio, format))
                    writer.Write(new byte[format.BlockAlign], 0, format.BlockAlign);
                Await(rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));
                Assert(rig.Calls.Count == 2, "a complete silent frame must be retriable");
            }));

        run("history retry: a success writes Completed, the texts, both providers and the mode to the row and the view model (#1037)", () =>
            WithAudio(audio =>
            {
                var result = new TranscriptionResult("raw 1037", "final 1037", "Provider 1037", "Post 1037", "post-processed 1037");
                var rig = new Rig((_, _, _, _, _, _, _) => Task.FromResult(result));
                var vm = FailedTranscript(audio);
                var mode = CloudMode();
                using var cts = new CancellationTokenSource();

                var returned = Await(rig.Handler.RetryTranscriptionAsync(vm, mode, cts.Token));

                Assert(ReferenceEquals(returned, result), "the retry did not return the transcribe result");
                Assert(rig.Calls.Count == 1, $"transcribe ran {rig.Calls.Count} times");
                var call = rig.Calls[0];
                Assert(call.AudioPath == audio && call.Mode.Id == mode.Id && call.Mode.Name == mode.Name, $"transcribe got '{call.AudioPath}'");
                Assert(call.Vocabulary == null && call.LocalProvider == null && call.HadContext == false,
                    "a cloud retry passed a vocabulary, a local provider or an application context");
                Assert(call.Token == cts.Token, "transcribe did not get the caller's token");

                Assert(rig.Saved.Count == 1, $"the row was saved {rig.Saved.Count} times");
                var saved = rig.Saved[0];
                var shown = Row.Of(vm.ToEntity());
                foreach (var (label, row) in new[] { ("saved row", saved), ("view model", shown) })
                {
                    Assert(row.Status == TranscriptStatus.Completed, $"{label}: status {row.Status}");
                    Assert(row.FailedReason == null, $"{label}: kept FailedReason '{row.FailedReason}'");
                    Assert(row.Text == "final 1037", $"{label}: Text '{row.Text}'");
                    Assert(row.TranscribedText == "raw 1037", $"{label}: TranscribedText '{row.TranscribedText}'");
                    Assert(row.PostProcessedText == "post-processed 1037", $"{label}: PostProcessedText '{row.PostProcessedText}'");
                    Assert(row.TranscriptionProvider == "Provider 1037", $"{label}: TranscriptionProvider '{row.TranscriptionProvider}'");
                    Assert(row.PostProcessingProvider == "Post 1037", $"{label}: PostProcessingProvider '{row.PostProcessingProvider}'");
                    Assert(row.Mode == mode.Name, $"{label}: Mode '{row.Mode}'");
                }
            }));

        run("history retry: the request and the History label read one copy of the mode, so an edit mid-retry cannot split them (Codex last pass)", () =>
            WithAudio(audio =>
            {
                var mode = CloudMode();
                var rig = new Rig((_, _, _, _, _, _, _) =>
                {
                    // The editor edits the live Mode in place while the retry runs.
                    mode.ProviderType = "local";
                    mode.LocalEngine = "parakeet";
                    mode.LocalParakeetModel = "parakeet-v3";
                    return Task.FromResult(new TranscriptionResult("raw", "final", "Provider 1037"));
                });
                var vm = FailedTranscript(audio);

                Await(rig.Handler.RetryTranscriptionAsync(vm, mode));

                Assert(!ReferenceEquals(rig.Calls[0].Mode, mode), "the retry passed the live mode, not its copy");
                Assert(rig.Calls[0].Mode.ProviderType == "cloud", $"the request ran as '{rig.Calls[0].Mode.ProviderType}'");
                Assert(rig.Saved.Count == 1, $"the row was saved {rig.Saved.Count} times");
                Assert(rig.Saved[0].TranscriptionRoute == "ownKey",
                    $"a cloud (own key) retry saved route '{rig.Saved[0].TranscriptionRoute}'");
            }));

        run("history retry: a Cloud length refusal shows and saves both durations", () =>
            WithAudio(audio =>
            {
                var response = new uniffi.hyperwhisper_core.HttpResponse(413, [],
                    """{"actual_seconds":63,"max_seconds":55,"actual_size_mb":1.91,"max_size_mb":9}"""u8.ToArray());
                var failure = HyperWhisperCloudService.MapCloudError(response);
                var rig = new Rig((_, _, _, _, _, _, _) => Task.FromException<TranscriptionResult>(failure));
                var vm = FailedTranscript(audio);
                var thrown = Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));

                var expected = HyperWhisper.Localization.Loc.S("errors.audioTooLong", 63, 55, "HyperWhisper Cloud");
                Assert(ReferenceEquals(thrown, failure) && failure.HttpStatusCode == 413
                    && expected.Contains("63") && expected.Contains("55") && failure.Message == expected
                    && vm.FailedReason == expected && rig.Saved.Single().FailedReason == expected,
                    $"the retry showed '{vm.FailedReason}'");
            }));

        run("cloud: incomplete or invalid durations keep the 413 size message", () =>
        {
            string[] bodies =
            [
                """{"max_seconds":55,"actual_size_mb":31,"max_size_mb":25}""",
                """{"actual_seconds":63,"max_seconds":0,"actual_size_mb":31,"max_size_mb":25}""",
                """{"actual_seconds":55,"max_seconds":55,"actual_size_mb":31,"max_size_mb":25}""",
                """{"actual_seconds":"63","max_seconds":55,"actual_size_mb":31,"max_size_mb":25}""",
            ];
            foreach (var body in bodies)
            {
                var failure = HyperWhisperCloudService.MapCloudError(new uniffi.hyperwhisper_core.HttpResponse(
                    413, [], System.Text.Encoding.UTF8.GetBytes(body)));
                Assert(failure.Code == TranscriptionErrorCode.FileTooLarge && failure.Message.Contains("25 MB")
                    && failure.GetUserMessage().Contains("too large"), $"lost size refusal for {body}");
            }
        });

        run("history retry: a TranscriptionException saves Failed with its user message, and the caller still sees it (#1037)", () =>
            WithAudio(audio =>
            {
                var failure = new TranscriptionException(TranscriptionErrorCode.Unauthorized, "test1037 raw provider body", "Provider 1037");
                var rig = new Rig((_, _, _, _, _, _, _) => Task.FromException<TranscriptionResult>(failure));
                var vm = FailedTranscript(audio);

                var thrown = Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));

                Assert(ReferenceEquals(thrown, failure), $"the caller got {thrown?.GetType().Name ?? "no exception"}, not the failure");
                var userMessage = failure.GetUserMessage();
                Assert(userMessage != failure.Message, "the rig's user message equals its raw message");
                Assert(rig.Saved.Count == 1, $"the row was saved {rig.Saved.Count} times");
                foreach (var (label, row) in new[] { ("saved row", rig.Saved[0]), ("view model", Row.Of(vm.ToEntity())) })
                {
                    Assert(row.Status == TranscriptStatus.Failed, $"{label}: status {row.Status}");
                    Assert(row.FailedReason == userMessage, $"{label}: FailedReason '{row.FailedReason}'");
                    Assert(row.Text == $"Transcription failed: {userMessage}", $"{label}: Text '{row.Text}'");
                }

                // Any other exception stores its own message.
                var plain = new InvalidOperationException("test1037 plain failure");
                var plainRig = new Rig((_, _, _, _, _, _, _) => Task.FromException<TranscriptionResult>(plain));
                var plainVm = FailedTranscript(audio);
                Assert(ReferenceEquals(Catch(() => plainRig.Handler.RetryTranscriptionAsync(plainVm, CloudMode())), plain),
                    "a plain failure did not reach the caller");
                Assert(plainRig.Saved.Count == 1 && plainRig.Saved[0].FailedReason == plain.Message,
                    $"a plain failure saved FailedReason '{plainRig.Saved.ElementAtOrDefault(0)?.FailedReason}'");
                Assert(plainVm.FailedReason == plain.Message, $"a plain failure showed FailedReason '{plainVm.FailedReason}'");
            }));

        run("history retry: a cancelled retry leaves the row exactly as it was, whatever the cancelled work returned or threw", () =>
            WithAudio(audio =>
            {
                var arms = new (string Arm, Func<CancellationTokenSource, Task<TranscriptionResult>> Work)[]
                {
                    ("cancelled", cts => Task.FromCanceled<TranscriptionResult>(cts.Token)),
                    ("wrapped error", _ => Task.FromException<TranscriptionResult>(
                        new TranscriptionException(TranscriptionErrorCode.NetworkError, "test aborted"))),
                    ("late text", _ => Task.FromResult(new TranscriptionResult("raw", "final", "Provider"))),
                };
                foreach (var (arm, work) in arms)
                {
                    using var cts = new CancellationTokenSource();
                    var rig = new Rig((_, _, _, _, _, _, _) => { cts.Cancel(); return work(cts); });
                    var vm = FailedTranscript(audio);
                    var before = Row.Of(vm.ToEntity());

                    var thrown = Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode(), cts.Token));

                    Assert(thrown is OperationCanceledException, $"{arm}: threw {thrown?.GetType().Name ?? "nothing"}");
                    Assert(rig.Saved.Count == 0, $"{arm}: the row was saved {rig.Saved.Count} times");
                    Assert(Row.Of(vm.ToEntity()) == before, $"{arm}: the row changed to {Row.Of(vm.ToEntity())}");
                    Assert(!vm.IsRetrying, $"{arm}: IsRetrying stuck on");
                }
            }));

        run("history retry: RetryCount goes 2 to 3 and LastRetryDate is now, on the row and the view model, both arms (#1037)", () =>
            WithAudio(audio =>
            {
                var arms = new (string Arm, TranscriptionRetryHandler.TranscribeAudio Transcribe)[]
                {
                    ("success", (_, _, _, _, _, _, _) => Task.FromResult(new TranscriptionResult("raw", "final", "Provider 1037"))),
                    ("failure", (_, _, _, _, _, _, _) => Task.FromException<TranscriptionResult>(
                        new TranscriptionException(TranscriptionErrorCode.NetworkError, "test1037 offline"))),
                };
                foreach (var (arm, transcribe) in arms)
                {
                    var rig = new Rig(transcribe);
                    var vm = FailedTranscript(audio);
                    var before = DateTime.UtcNow;
                    Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));
                    var after = DateTime.UtcNow;

                    Assert(rig.Saved.Count == 1, $"{arm}: the row was saved {rig.Saved.Count} times");
                    foreach (var (label, row) in new[] { ("saved row", rig.Saved[0]), ("view model", Row.Of(vm.ToEntity())) })
                    {
                        Assert(row.RetryCount == 3, $"{arm} {label}: RetryCount {row.RetryCount}");
                        Assert(row.LastRetryDate is { } at && at >= before && at <= after,
                            $"{arm} {label}: LastRetryDate {row.LastRetryDate:O} not in {before:O}..{after:O}");
                    }
                }
            }));

        run("history retry: IsRetrying is set while it transcribes and cleared after a success and a failure (#1037)", () =>
            WithAudio(audio =>
            {
                foreach (var fail in new[] { false, true })
                {
                    var arm = fail ? "failure" : "success";
                    TranscriptViewModel? vm = null;
                    bool? duringCall = null;
                    var rig = new Rig((_, _, _, _, _, _, _) =>
                    {
                        duringCall = vm!.IsRetrying;
                        return fail
                            ? Task.FromException<TranscriptionResult>(new TranscriptionException(TranscriptionErrorCode.Unknown, "test1037"))
                            : Task.FromResult(new TranscriptionResult("raw", "final", "Provider 1037"));
                    });
                    vm = FailedTranscript(audio);

                    Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));

                    Assert(duringCall == true, $"{arm}: IsRetrying was {duringCall?.ToString() ?? "never read"} during transcribe");
                    Assert(!vm.IsRetrying, $"{arm}: IsRetrying stuck on after the retry");
                }
            }));

        run("history retry: the completed command still names the original row after selection changes", () =>
            WithAudio(audio =>
            {
                var original = FailedTranscript(audio);
                var other = FailedTranscript(audio);
                var completion = new TaskCompletionSource<TranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var rig = new Rig((_, _, _, _, _, _, _) => completion.Task);
                // Bypass playback, which the selection setter starts on a live page.
                var history = (HistoryViewModel)RuntimeHelpers.GetUninitializedObject(typeof(HistoryViewModel));
                history.FileJobs = new HyperWhisper.Services.FileJobs.FileJobGate();
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(HistoryViewModel).GetField("_retryHandler", fields)!.SetValue(history, rig.Handler);
                var selection = typeof(HistoryViewModel).GetField("_selectedTranscript", fields)!;
                selection.SetValue(history, original);
                var retry = history.RetryWithModeCommand.ExecuteAsync(CloudMode());
                selection.SetValue(history, other);
                completion.SetResult(new TranscriptionResult("raw", "final", "Provider"));
                retry.GetAwaiter().GetResult();

                Assert(original.IsCompleted && other.IsFailed, "the retry changed the wrong row");
                LoggingService.Flush();
                using var log = new FileStream(LoggingService.CurrentLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(log);
                Assert(reader.ReadToEnd().Contains($"HistoryViewModel: Retry successful for transcript {original.Id}"),
                    "the completion read the new selection instead of the row it retried");
            }));

        run("history retry: a reopened page shows the running retry and follows its result", () =>
            WithAudio(audio =>
            {
                foreach (var fail in new[] { false, true })
                {
                    var original = FailedTranscript(audio);
                    var completion = new TaskCompletionSource<TranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var rig = new Rig((_, _, _, _, _, _, _) => completion.Task);
                    var retry = rig.Handler.RetryTranscriptionAsync(original, CloudMode());
                    rig.Handler.Dispose(); // History was closed.
                    var stored = new Transcript { Id = original.Id, AudioFilePath = audio, Status = TranscriptStatus.Failed };
                    var reopened = HistoryViewModel.LoadHistoryRows(() => [stored]).Single();
                    var second = new Rig((_, _, _, _, _, _, _) => Task.FromResult(new TranscriptionResult("raw", "second", "Provider")));
                    try
                    {
                        Assert(reopened.IsRetrying && reopened.CanRetry, "the visible Retry button lost its busy state");
                        Assert(!second.Handler.CanRetry(reopened) && !second.Handler.CanRetry(new TranscriptViewModel(stored)),
                            "another handler can retry the same recording");
                        Assert(second.Handler.CanRetry(FailedTranscript(audio)), "a different recording was blocked");
                    }
                    finally
                    {
                        if (fail) completion.SetException(new InvalidOperationException("retry failed"));
                        else completion.SetResult(new TranscriptionResult("raw", "final", "Provider"));
                        var error = Catch(() => retry);
                        Assert((error != null) == fail, "unexpected retry outcome");
                    }
                    Assert(!reopened.IsRetrying && reopened.IsFailed == fail && second.Handler.CanRetry(reopened) == fail,
                        "the reopened row did not leave the busy state with the correct result");
                }
            }));

        run("history retry: a retry between the initial read and row installation supersedes the failed row", () =>
            WithAudio(audio =>
            {
                var history = new HistoryViewModel { IsLoading = true };
                try
                {
                    var original = FailedTranscript(audio);
                    var rows = HistoryViewModel.LoadHistoryRows(() => [new Transcript
                    {
                        Id = original.Id, AudioFilePath = audio, Status = TranscriptStatus.Failed,
                        RetryCount = original.RetryCount
                    }]);
                    Assert(rows.Single().CanRetry && history.IsEmpty, "expected a failed row awaiting installation");

                    using var handler = new TranscriptionRetryHandler(
                        (_, _, _, _, _, _, _) => Task.FromResult(new TranscriptionResult("raw", "final", "Provider")),
                        history.ApplyTranscriptUpdate);
                    Await(handler.RetryTranscriptionAsync(original, CloudMode()));
                    history.InstallHistoryRows(rows);

                    var shown = history.Transcripts.Single();
                    Assert(shown.IsCompleted && shown.Text == "final" && !shown.CanRetry,
                        "the initial load replaced a successful retry with a retryable failure");
                }
                finally
                {
                    history.Cleanup();
                }
            }));

        run("history retry: a row that is not Failed, has no audio path or a missing file is refused before any call (#1037)", () =>
            WithAudio(audio =>
            {
                var missing = Path.Combine(Path.GetDirectoryName(audio)!, $"missing-{Guid.NewGuid():N}.wav");
                var cases = new (string Label, TranscriptViewModel Vm)[]
                {
                    ("completed", FailedTranscript(audio, TranscriptStatus.Completed)),
                    ("processing", FailedTranscript(audio, TranscriptStatus.Processing)),
                    ("null path", FailedTranscript(null)),
                    ("empty path", FailedTranscript("")),
                    ("missing file", FailedTranscript(missing)),
                };
                var rig = new Rig((_, _, _, _, _, _, _) => Task.FromResult(new TranscriptionResult("raw", "final", "Provider 1037")));
                Assert(!rig.Handler.CanRetry(null), "CanRetry(null) was true");
                foreach (var (label, vm) in cases)
                {
                    Assert(!rig.Handler.CanRetry(vm), $"{label}: CanRetry was true");
                    var thrown = Catch(() => rig.Handler.RetryTranscriptionAsync(vm, CloudMode()));
                    Assert(thrown is InvalidOperationException, $"{label}: threw {thrown?.GetType().Name ?? "nothing"}");
                    Assert(!vm.IsRetrying, $"{label}: IsRetrying was left on");
                }
                Assert(rig.Calls.Count == 0, $"transcribe ran {rig.Calls.Count} times for refused rows");
                Assert(rig.Saved.Count == 0, $"{rig.Saved.Count} refused rows were saved");
                Assert(rig.Handler.CanRetry(FailedTranscript(audio)), "the control row (Failed, file present) was refused");
            }));
    }

    // =========================================================================
    // RIG
    // =========================================================================

    private sealed class Rig
    {
        public List<Call> Calls { get; } = new();
        public List<Row> Saved { get; } = new();
        public TranscriptionRetryHandler Handler { get; }

        public Rig(TranscriptionRetryHandler.TranscribeAudio transcribe)
        {
            Handler = new TranscriptionRetryHandler(
                (audioPath, mode, vocabulary, localProvider, applicationContext, token, recordingId) =>
                {
                    Calls.Add(new Call(audioPath, mode, vocabulary, localProvider, applicationContext != null, token));
                    return transcribe(audioPath, mode, vocabulary, localProvider, applicationContext, token, recordingId);
                },
                transcript => Saved.Add(Row.Of(transcript)));
        }
    }

    private sealed record Call(
        string AudioPath, Mode Mode, IReadOnlyList<string>? Vocabulary,
        ITranscriptionProvider? LocalProvider, bool HadContext, CancellationToken Token);

    /// <summary>The fields a retry writes, copied when the row is saved.</summary>
    private sealed record Row(
        TranscriptStatus Status, string? FailedReason, string Text, string? TranscribedText,
        string? PostProcessedText, string? TranscriptionProvider, string? PostProcessingProvider,
        int RetryCount, DateTime? LastRetryDate, string? Mode, string? TranscriptionRoute)
    {
        public static Row Of(Transcript t) => new(
            t.Status, t.FailedReason, t.Text, t.TranscribedText, t.PostProcessedText,
            t.TranscriptionProvider, t.PostProcessingProvider, t.RetryCount, t.LastRetryDate, t.Mode,
            t.TranscriptionRoute);
    }

    private static Mode CloudMode() => new() { Name = "Retry 1037", ProviderType = "cloud", CloudProvider = "openai" };

    private static TranscriptViewModel FailedTranscript(string? audioPath, TranscriptStatus status = TranscriptStatus.Failed) =>
        new(new Transcript
        {
            Text = $"Transcription failed: {OldReason}",
            AudioFilePath = audioPath,
            Status = status,
            FailedReason = OldReason,
            TranscriptionProvider = "Old provider",
            PostProcessingProvider = "Old post",
            Mode = "Old mode",
            RetryCount = 2,
            LastRetryDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });

    private static void WithAudio(Action<string> check)
    {
        var folder = Path.Combine(Path.GetTempPath(), "HyperWhisper.SmokeTests", $"retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var audio = Path.Combine(folder, "retry.wav");
        File.WriteAllBytes(audio, new byte[44]);

        // Blocking on the retry below must not wait on a DispatcherSynchronizationContext
        // an earlier case left on this thread with no loop pumping it (#2366).
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            check(audio);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static T Await<T>(Task<T> task) => task.GetAwaiter().GetResult();

    /// <summary>The exception the retry threw, or null when it returned.</summary>
    private static Exception? Catch(Func<Task> retry)
    {
        try
        {
            retry().GetAwaiter().GetResult();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
