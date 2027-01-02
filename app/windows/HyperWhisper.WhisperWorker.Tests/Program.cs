using System.Diagnostics;
using System.Threading.Channels;
using HyperWhisper.LocalInference;
using HyperWhisper.Services.Memory;
using HyperWhisper.WhisperWorker;
using HyperWhisper.WhisperWorker.Tests;
using Whisper.net.LibraryLoader;
using Whisper.net.Wave;

// Console harness for the Whisper worker (issue #1194). Prints PASS/FAIL per
// check and "x/y tests passed"; exits 1 on any failure.
//
// Optional: HW_WHISPER_TEST_MODEL=<ggml model> adds a real-model check that
// transcribes the onboarding sample through the worker and in process, and
// compares the text. HW_WHISPER_WORKER_EXE overrides where the worker is.

var failures = 0;
var checks = 0;
var fast = new WhisperWorkerClientTimings
{
    IdleTimeout = TimeSpan.FromMilliseconds(300),
    ReadyTimeout = TimeSpan.FromSeconds(2),
    ShutdownTimeout = TimeSpan.FromMilliseconds(500),
    CancelTimeout = TimeSpan.FromMilliseconds(500),
};
var model = new WhisperWorkerModel("/models/ggml-base.bin", GpuDevice: 1, FlashAttention: true, GpuName: "Fake GPU");
var options = new WhisperWorkerTranscribeOptions(SingleSegment: true, MaxLastTextTokensZero: true, Threads: 7);

// =========================================================================
// PROTOCOL
// =========================================================================

await CheckAsync("protocol: every command builds and parses back", () =>
{
    WhisperWorkerCommand[] commands =
    [
        new WhisperWorkerLoadCommand(1, @"C:\Users\Zoë\models\ggml-base.bin", 2, true, "NVIDIA GeForce RTX 4060"),
        new WhisperWorkerLoadCommand(2, "/m.bin", 0, false, null),
        new WhisperWorkerTranscribeCommand(3, @"C:\Temp\a ""b"".wav", null, new WhisperWorkerTranscribeOptions(false, true, 15)),
        new WhisperWorkerTranscribeCommand(4, "/a.wav", "ja", new WhisperWorkerTranscribeOptions(true, false, null)),
        new WhisperWorkerTranscribeCommand(6, "/p.wav", null, new WhisperWorkerTranscribeOptions(true, false, 4, "Xylofex Quarnby \"Priya\"\nZoë 東京")),
        new WhisperWorkerCancelCommand(5, 4),
        new WhisperWorkerShutdownCommand(),
    ];
    foreach (var command in commands)
    {
        var line = WhisperWorkerProtocol.BuildCommand(command);
        Assert(!line.Contains('\n') && !line.Contains('\r'), $"a command line holds a newline: {line}");
        Assert(WhisperWorkerProtocol.TryParseCommand(line, out var parsed, out _, out var error), $"{line} did not parse: {error}");
        Assert(Equals(parsed, command), $"{line} parsed as {parsed}, not {command}");
    }
    return Task.CompletedTask;
});

await CheckAsync("protocol: the wire names are the spec's", () =>
{
    var load = WhisperWorkerProtocol.BuildCommand(new WhisperWorkerLoadCommand(7, "m", 1, true, null));
    Assert(load == "{\"id\":7,\"cmd\":\"load\",\"model\":\"m\",\"gpuDevice\":1,\"flashAttention\":true}", load);
    var transcribe = WhisperWorkerProtocol.BuildCommand(new WhisperWorkerTranscribeCommand(8, "w", null, new(true, true, 3)));
    Assert(transcribe == "{\"id\":8,\"cmd\":\"transcribe\",\"wav\":\"w\",\"language\":null,\"options\":{\"singleSegment\":true,\"maxLastTextTokensZero\":true,\"threads\":3}}", transcribe);
    Assert(WhisperWorkerProtocol.BuildCommand(new WhisperWorkerCancelCommand(9, 8)) == "{\"id\":9,\"cmd\":\"cancel\",\"target\":8}", "cancel");
    Assert(WhisperWorkerProtocol.BuildCommand(new WhisperWorkerShutdownCommand()) == "{\"cmd\":\"shutdown\"}", "shutdown");
    Assert(WhisperWorkerProtocol.BuildReady("vulkan", 42) == "{\"status\":\"ready\",\"runtime\":\"vulkan\",\"pid\":42}", "ready");
    return Task.CompletedTask;
});

await CheckAsync("protocol: bad commands are rejected, with the id when there is one", () =>
{
    Assert(!WhisperWorkerProtocol.TryParseCommand("nope", out _, out var id, out var error) && id is null && error is not null, "non-JSON");
    Assert(!WhisperWorkerProtocol.TryParseCommand("[1]", out _, out _, out _), "array");
    Assert(!WhisperWorkerProtocol.TryParseCommand("{\"id\":4,\"cmd\":\"explode\"}", out _, out id, out error) && id == 4
        && error!.Contains("explode"), "unknown cmd keeps the id");
    Assert(!WhisperWorkerProtocol.TryParseCommand("{\"id\":5,\"cmd\":\"load\"}", out _, out id, out _) && id == 5, "load without a model");
    Assert(!WhisperWorkerProtocol.TryParseCommand("{\"cmd\":\"transcribe\",\"wav\":\"a\"}", out _, out _, out _), "transcribe without an id");
    Assert(!WhisperWorkerProtocol.TryParseCommand("{\"id\":1,\"cmd\":\"cancel\"}", out _, out _, out _), "cancel without a target");
    Assert(!WhisperWorkerProtocol.TryParseCommand("", out _, out _, out _), "empty");
    return Task.CompletedTask;
});

await CheckAsync("protocol: worker messages parse; other stdout lines do not", () =>
{
    Assert(WhisperWorkerProtocol.TryParseMessage(WhisperWorkerProtocol.BuildReady(null, 12), out var ready)
        && ready is WhisperWorkerReady { Runtime: null, Pid: 12 }, "ready");
    Assert(WhisperWorkerProtocol.TryParseMessage(WhisperWorkerProtocol.BuildLoadOk(3, "cpu", null, "Cpu: AVX2"), out var load)
        && load is WhisperWorkerReply { Id: 3, Ok: true, Runtime: "cpu", Gpu: null, Info: "Cpu: AVX2" }, "load ok");
    var spoken = "こんにちは \"quoted\"\nnext line \\ end";
    Assert(WhisperWorkerProtocol.TryParseMessage(WhisperWorkerProtocol.BuildTranscribeOk(4, spoken.Trim(), " " + spoken, "ja", 3), out var text)
        && text is WhisperWorkerReply { Id: 4, Ok: true, Language: "ja", SegmentCount: 3 } reply
        && reply.Text == spoken.Trim() && reply.RawText == " " + spoken, "transcribe ok keeps the text exactly");
    Assert(!WhisperWorkerProtocol.BuildTranscribeOk(4, spoken, spoken, null, 1).Contains('\n'), "a reply line holds a raw newline");
    Assert(WhisperWorkerProtocol.TryParseMessage(WhisperWorkerProtocol.BuildError(5, WhisperWorkerErrorCodes.ModelFile, "bad"), out var error)
        && error is WhisperWorkerReply { Id: 5, Ok: false, Code: "model_file", Message: "bad" }, "error");
    Assert(WhisperWorkerProtocol.TryParseMessage(WhisperWorkerProtocol.BuildError(null, "protocol", "x"), out var noId)
        && noId is WhisperWorkerReply { Id: 0 }, "an error with no id answers id 0");
    foreach (var junk in new[] { "", "whisper_init_from_file: loading model", "{not json", "{\"hello\":1}", "[]", null })
    {
        Assert(!WhisperWorkerProtocol.TryParseMessage(junk, out _), $"'{junk}' parsed as a message");
    }
    return Task.CompletedTask;
});

await CheckAsync("protocol: the vocabulary prompt survives the worker JSON, and a line without it means none (#1564)", () =>
{
    var prompt = "Xylofex Quarnby Priya Quarnby \"quoted\" back\\slash\nZoë 東京";
    var sent = new WhisperWorkerTranscribeCommand(3, "/a.wav", "en", new(SingleSegment: true, MaxLastTextTokensZero: false, Threads: 2, Prompt: prompt));
    var line = WhisperWorkerProtocol.BuildCommand(sent);
    Assert(!line.Contains('\n') && !line.Contains('\r'), $"the prompt put a raw newline on the line: {line}");
    Assert(line.Contains("\"prompt\":"), $"no prompt field: {line}");
    Assert(WhisperWorkerProtocol.TryParseCommand(line, out var parsed, out _, out var error), $"did not parse: {error}");
    Assert(parsed is WhisperWorkerTranscribeCommand { Options: { Prompt: var back, MaxLastTextTokensZero: false } } && back == prompt,
        $"the prompt came back as {parsed}");
    // No prompt: no field, so the line is byte-for-byte what it was before #1564.
    var bare = WhisperWorkerProtocol.BuildCommand(new WhisperWorkerTranscribeCommand(8, "w", null, new(true, true, 3)));
    Assert(!bare.Contains("prompt"), $"a request with no prompt wrote one: {bare}");
    // An older app's line (no prompt field) parses with no prompt; a non-string one is ignored.
    Assert(WhisperWorkerProtocol.TryParseCommand(
            "{\"id\":1,\"cmd\":\"transcribe\",\"wav\":\"a\",\"options\":{\"singleSegment\":true,\"maxLastTextTokensZero\":true}}",
            out var old, out _, out _)
        && old is WhisperWorkerTranscribeCommand { Options: { Prompt: null, MaxLastTextTokensZero: true } }, $"old line {old}");
    Assert(WhisperWorkerProtocol.TryParseCommand(
            "{\"id\":1,\"cmd\":\"transcribe\",\"wav\":\"a\",\"options\":{\"prompt\":42}}",
            out var odd, out _, out _)
        && odd is WhisperWorkerTranscribeCommand { Options.Prompt: null }, $"numeric prompt {odd}");
    return Task.CompletedTask;
});

// =========================================================================
// VOCABULARY PROMPT RULE (#1564: up to 30 s the prompt, above it the #1560 guard)
// =========================================================================

await CheckAsync("vocabulary: up to 30 s with vocabulary sets the prompt and leaves MaxLastTextTokens alone", () =>
{
    string[] words = ["Xylofex", "Quarnby", "Priya Quarnby"];
    foreach (var samples in new long[] { 1, 16000 * 5, 16000 * 15 + 1, WhisperVocabularyPrompt.CarryOverSampleLimit })
    {
        var decision = WhisperVocabularyPrompt.Decide(samples, words);
        Assert(decision == new WhisperPromptDecision("Xylofex Quarnby Priya Quarnby", MaxLastTextTokensZero: false),
            $"{samples} samples: {decision}");
    }
    Assert(WhisperVocabularyPrompt.CarryOverSampleLimit == 30 * 16000, "the limit is not 30 s at 16 kHz");
    return Task.CompletedTask;
});

await CheckAsync("vocabulary: over 30 s keeps MaxLastTextTokens(0) and sends no prompt", () =>
{
    string[] words = ["Xylofex", "Quarnby"];
    foreach (var samples in new long[] { WhisperVocabularyPrompt.CarryOverSampleLimit + 1, 16000 * 31, 16000 * 132, 16000L * 3 * 3600 })
    {
        var decision = WhisperVocabularyPrompt.Decide(samples, words);
        Assert(decision == new WhisperPromptDecision(null, MaxLastTextTokensZero: true), $"{samples} samples: {decision}");
    }
    return Task.CompletedTask;
});

await CheckAsync("vocabulary: no vocabulary keeps MaxLastTextTokens(0) and no prompt, at any length", () =>
{
    IEnumerable<string?>?[] none = [null, [], [""], ["  ", "\t\n"], [null]];
    foreach (var vocabulary in none)
    {
        foreach (var samples in new long[] { 16000 * 3, WhisperVocabularyPrompt.CarryOverSampleLimit, 16000 * 600 })
        {
            var decision = WhisperVocabularyPrompt.Decide(samples, vocabulary);
            Assert(decision == new WhisperPromptDecision(null, MaxLastTextTokensZero: true),
                $"{samples} samples, [{string.Join("|", vocabulary ?? Array.Empty<string?>())}]: {decision}");
        }
    }
    return Task.CompletedTask;
});

await CheckAsync("vocabulary: the prompt is the words trimmed, without empty ones, space-joined (the macOS vocabularyPrompt)", () =>
{
    Assert(WhisperVocabularyPrompt.Build([" Xylofex ", "", "  ", null, "Priya Quarnby\n", "東京"]) == "Xylofex Priya Quarnby 東京",
        $"built {WhisperVocabularyPrompt.Build([" Xylofex ", "", "  ", null, "Priya Quarnby\n", "東京"])}");
    Assert(WhisperVocabularyPrompt.Build(["one"]) == "one", "one word");
    Assert(WhisperVocabularyPrompt.Build(null) is null && WhisperVocabularyPrompt.Build([]) is null, "no words gave a prompt");
    return Task.CompletedTask;
});

// =========================================================================
// WAV HANDOVER
// =========================================================================

await CheckAsync("wav: Whisper.net reads back the exact samples the app prepared", async () =>
{
    // What TranscriptionService.ToWhisperInput produces: 16-bit steps over 32768,
    // including the clamp to 32767 at full scale and resampler overshoot.
    float Quantize(float sample) => (short)(Math.Clamp(sample, -1f, 1f) * short.MaxValue) / 32768f;
    var random = new Random(1194);
    var samples = new float[16000 * 3 + 17];
    for (int i = 0; i < samples.Length; i++) samples[i] = Quantize((float)(random.NextDouble() * 2.4 - 1.2));
    samples[0] = Quantize(1f);
    samples[1] = Quantize(-1f);
    samples[2] = Quantize(0f);

    using var stream = new MemoryStream();
    WhisperWav.Write(stream, samples);
    Assert(stream.Length == 44 + samples.Length * 2L, $"size {stream.Length}");
    stream.Position = 0;
    var parser = new WaveParser(stream);
    var read = await parser.GetAvgSamplesAsync();
    Assert(parser.SampleRate == 16000 && parser.Channels == 1 && parser.BitsPerSample == 16, "header");
    Assert(read.Length == samples.Length, $"{read.Length} samples read, {samples.Length} written");
    for (int i = 0; i < samples.Length; i++)
    {
        Assert(BitConverter.SingleToInt32Bits(read[i]) == BitConverter.SingleToInt32Bits(samples[i]),
            $"sample {i}: wrote {samples[i]:R}, read {read[i]:R}");
    }
});

await CheckAsync("wav: an empty chunk is still a valid file", async () =>
{
    using var stream = new MemoryStream();
    WhisperWav.Write(stream, ReadOnlySpan<float>.Empty);
    stream.Position = 0;
    var read = await new WaveParser(stream, new WaveParserOptions { AllowLessSamples = true }).GetAvgSamplesAsync();
    Assert(read.Length == 0, "samples in an empty file");
});

// =========================================================================
// CLIENT STATE MACHINE (fake worker)
// =========================================================================

await CheckAsync("client: selecting a model starts nothing (D5)", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    await Task.Delay(50);
    Assert(launcher.Processes.Count == 0 && !client.IsRunning, "a worker started at selection");
    Assert(client.Model == model, "selection not recorded");
});

await CheckAsync("client: prefetch the file at selection and after idle without keeping Vulkan alive (#3127)", async () =>
{
    var launcher = new FakeLauncher();
    var hints = Channel.CreateUnbounded<(string Path, Func<bool> StillNeeded)>();
    await using var client = new WhisperWorkerClient(launcher, timings: fast)
    {
        Prefetch = (path, stillNeeded) => hints.Writer.TryWrite((path, stillNeeded))
    };

    await client.SelectModelAsync(model);
    var first = await hints.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(first.Path == model.Path && first.StillNeeded() && launcher.Processes.Count == 0,
        "selection should prefetch the file without starting the worker");
    await client.SelectModelAsync(model);
    await client.WarmUpAsync();
    Assert(!first.StillNeeded(), "a prefetch still competes with the running worker");
    var next = await hints.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(!first.StillNeeded(), "idle shutdown revived the interrupted prefetch");
    Assert(next.Path == model.Path && next.StillNeeded() && launcher[0].ShutdownReceived
        && client.IdleShutdownCount == 1 && launcher.Processes.Count == 1, "idle did not leave only a file hint");
    await client.SelectModelAsync(null);
    Assert(!next.StillNeeded(), "clearing the model left prefetch running");
});

await CheckAsync("client: immediate recording interrupts prefetch at selection and after idle (#3127)", async () =>
{
    var launcher = new FakeLauncher();
    var reads = Channel.CreateUnbounded<(Func<bool> StillNeeded, TaskCompletionSource Finish)>();
    await using var client = new WhisperWorkerClient(launcher, timings: fast)
    {
        Prefetch = (_, stillNeeded) =>
        {
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Writer.TryWrite((stillNeeded, finish));
            finish.Task.Wait(TimeSpan.FromSeconds(5));
        }
    };
    await client.SelectModelAsync(model);
    for (int take = 0; take < 2; take++)
    {
        var read = await reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        using var recording = client.HoldWarm();
        try
        {
            // Check prefetch interruption here. RecordingModelLoadChecks times the app through paste.
            var warming = client.WarmUpAsync();
            var result = await client.TranscribeAsync("/short.wav", null, options).WaitAsync(TimeSpan.FromSeconds(2));
            await warming;
            Assert(!read.StillNeeded(), "another batch would compete with the recording");
            Assert(result.StartAndLoad == TimeSpan.Zero && client.StartCount == take + 1,
                "transcription did not reuse the worker while prefetch was blocked");
        }
        finally { read.Finish.TrySetResult(); }
    }
    Assert(client.IdleShutdownCount == 1 && launcher[0].HasExited, "Vulkan stayed alive across idle");
});

await CheckAsync("client: a transcribe starts the worker, loads once, then reuses it", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var first = await client.TranscribeAsync("/tmp/a.wav", null, options);
    var second = await client.TranscribeAsync("/tmp/b.wav", "en", options);
    Assert(first with { StartAndLoad = default } == new WhisperWorkerTranscript("hello", " hello", "en", 1), $"first {first}");
    Assert(second.Text == "hello", "second");
    Assert(launcher.Processes.Count == 1 && client.StartCount == 1, "more than one worker");
    var commands = launcher[0].Commands.ToArray();
    var loads = commands.OfType<WhisperWorkerLoadCommand>().ToArray();
    Assert(loads.Length == 1, $"{loads.Length} loads");
    Assert(loads[0] is { Model: "/models/ggml-base.bin", GpuDevice: 1, FlashAttention: true, GpuName: "Fake GPU" }, $"load {loads[0]}");
    var transcribes = commands.OfType<WhisperWorkerTranscribeCommand>().ToArray();
    Assert(transcribes.Length == 2 && transcribes[0].Options == options && transcribes[1].Language == "en"
        && transcribes[0].Language is null, "transcribe commands");
    Assert(client.LoadResult is { Runtime: "vulkan", Gpu: "Fake GPU" }, $"load result {client.LoadResult}");
});

await CheckAsync("client: a cold request reports its worker start and model load; a warm one reports zero (#1932)", async () =>
{
    var loadDelay = TimeSpan.FromMilliseconds(150);
    // Task.Delay can finish up to one Windows timer tick (15.6 ms) before the
    // Stopwatch says it should (#1996: 149.2-149.9 ms on CI), so the floor
    // allows that much. It still fails a measurement that misses the load.
    var loadFloor = loadDelay - TimeSpan.FromMilliseconds(20);
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = async (process, command) =>
        {
            if (command is WhisperWorkerLoadCommand) await Task.Delay(loadDelay);
            await FakeBehavior.DefaultHandle(process, command);
        },
    });
    // No idle exit between the two: a slow runner must not turn "warm" cold.
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var cold = await client.TranscribeAsync("/a.wav", null, options);
    var warm = await client.TranscribeAsync("/b.wav", null, options);
    Assert(cold.StartAndLoad >= loadFloor, $"cold start and load {cold.StartAndLoad.TotalMilliseconds} ms");
    Assert(warm.StartAndLoad == TimeSpan.Zero, $"warm start and load {warm.StartAndLoad.TotalMilliseconds} ms");

    await client.StopAsync(); // what the idle timer does
    Assert(client.LastLoadResult is { Runtime: "vulkan" } && client.LoadResult is null, "the last load result was not kept after the exit");
    var afterStop = await client.TranscribeAsync("/c.wav", null, options);
    Assert(afterStop.StartAndLoad >= loadFloor, $"after the worker stopped {afterStop.StartAndLoad.TotalMilliseconds} ms");
});

await CheckAsync("client: a worker killed while idle is logged as an unasked exit; an idle shutdown is not (#1932)", async () =>
{
    var warnings = new List<string>();
    var infos = new List<string>();
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(
        launcher,
        info: line => { lock (infos) infos.Add(line); },
        warn: line => { lock (warnings) warnings.Add(line); },
        timings: fast);
    await client.SelectModelAsync(model);

    await client.TranscribeAsync("/a.wav", null, options);
    await WaitUntilAsync(() => !client.IsRunning, "the idle shutdown");
    lock (warnings) Assert(warnings.Count == 0, $"a clean idle exit warned: {string.Join(" | ", warnings)}");
    lock (infos) Assert(infos.Any(l => l.Contains($"Worker exited (pid {launcher[0].Id})")), "the clean exit was not logged");

    await client.TranscribeAsync("/b.wav", null, options);
    launcher[1].Exit(); // killed from outside, between requests
    await WaitUntilAsync(() => { lock (warnings) return warnings.Count > 0; }, "the unasked-exit warning");
    lock (warnings)
    {
        Assert(warnings.Count == 1 && warnings[0].Contains($"(pid {launcher[1].Id}) exited while idle without being asked to stop"),
            $"warnings: {string.Join(" | ", warnings)}");
    }
});

await CheckAsync("client: without a selected model a request fails as not_loaded and starts nothing", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.TranscribeAsync("/a.wav", null, options));
    Assert(error.Code == WhisperWorkerErrorCodes.NotLoaded, error.Code);
    Assert(launcher.Processes.Count == 0, "started a worker");
});

await CheckAsync("client: idle shutdown after the last request, then a fresh start and load", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    await client.TranscribeAsync("/a.wav", null, options);
    Assert(client.IsRunning, "not running after a request");
    await WaitUntilAsync(() => !client.IsRunning, "the idle shutdown");
    Assert(launcher[0].ShutdownReceived && !launcher[0].Killed, "it was not a clean shutdown");
    Assert(client.IdleShutdownCount == 1, $"idle shutdowns {client.IdleShutdownCount}");
    Assert(client.Model == model, "the idle exit cleared the selection");

    await client.TranscribeAsync("/b.wav", null, options);
    Assert(launcher.Processes.Count == 2, "no new worker after the idle exit");
    Assert(launcher[1].Commands.OfType<WhisperWorkerLoadCommand>().Count() == 1, "the new worker did not load");
});

await CheckAsync("client: changing the idle timeout respects a recording hold and restores the default (#3234)", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(5) });
    await client.SelectModelAsync(model);
    await client.WarmUpAsync();
    client.SetIdleTimeout(fast.IdleTimeout);
    client.SetIdleTimeout(null);
    await Task.Delay(fast.IdleTimeout * 2);
    Assert(client.IsRunning, "turning off early unloading left the short timer armed");

    using (client.HoldWarm())
    {
        client.SetIdleTimeout(fast.IdleTimeout);
        await Task.Delay(fast.IdleTimeout * 2);
        Assert(client.IsRunning, "changing the timeout unloaded a held model");
    }
    await WaitUntilAsync(() => !client.IsRunning, "the shorter idle timeout");
    Assert(client.IdleShutdownCount == 1 && client.Model == model, "idle unload lost the model selection");
});

await CheckAsync("client: the idle timer restarts with each request", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMilliseconds(400) });
    await client.SelectModelAsync(model);
    for (int i = 0; i < 4; i++)
    {
        await client.TranscribeAsync("/a.wav", null, options);
        await Task.Delay(200);
    }
    Assert(client.IsRunning && client.IdleShutdownCount == 0, "the timer fired while requests kept coming");
    await WaitUntilAsync(() => !client.IsRunning, "the idle shutdown");
});

await CheckAsync("client: a recording hold keeps the worker warm; releasing it arms the timer", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    var hold = client.HoldWarm();
    var warm = await client.WarmUpAsync();
    Assert(warm.Runtime == "vulkan", "warm-up result");
    await Task.Delay(fast.IdleTimeout * 3);
    Assert(client.IsRunning, "the worker idled out under a hold");
    await client.TranscribeAsync("/a.wav", null, options);
    await Task.Delay(fast.IdleTimeout * 2);
    Assert(client.IsRunning, "the worker idled out under a hold after a request");
    hold.Dispose();
    hold.Dispose(); // a second dispose is harmless
    await WaitUntilAsync(() => !client.IsRunning, "the idle shutdown after the hold");
    Assert(launcher.Processes.Count == 1, "warm-up and the request used different workers");
});

await CheckAsync("client: a low-memory stop frees an idle worker and keeps the selection", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    Assert(await client.TryStopIfIdleAsync() == WhisperWorkerIdleStopResult.NotRunning, "a stop with no worker did not say NotRunning");

    await client.TranscribeAsync("/a.wav", null, options);
    Assert(client.IsRunning, "no worker after the request");
    Assert(await client.TryStopIfIdleAsync() == WhisperWorkerIdleStopResult.Stopped, "an idle worker was not stopped");
    Assert(!client.IsRunning && launcher[0].ShutdownReceived, "the worker was not shut down cleanly");
    Assert(client.Model == model, "the stop cleared the selection");

    var again = await client.TranscribeAsync("/b.wav", null, options);
    Assert(again.Text == "hello" && client.StartCount == 2, $"the next request did not start a fresh worker (starts {client.StartCount})");
});

await CheckAsync("client: a low-memory stop never touches a worker that is transcribing or held warm", async () =>
{
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = async (process, command) =>
        {
            if (command is WhisperWorkerTranscribeCommand)
            {
                started.TrySetResult();
                await release.Task;
            }
            await FakeBehavior.DefaultHandle(process, command);
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);

    var running = client.TranscribeAsync("/a.wav", null, options);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(await client.TryStopIfIdleAsync() == WhisperWorkerIdleStopResult.Busy, "a transcribing worker did not read as busy");
    Assert(client.IsRunning && !launcher[0].ShutdownReceived, "the stop touched a transcribing worker");
    release.TrySetResult();
    Assert((await running).Text == "hello", "the running request did not finish");

    using (client.HoldWarm())
    {
        Assert(await client.TryStopIfIdleAsync() == WhisperWorkerIdleStopResult.Busy, "a held worker did not read as busy");
        Assert(client.IsRunning, "the stop touched a held worker");
    }

    Assert(await client.TryStopIfIdleAsync() == WhisperWorkerIdleStopResult.Stopped, "the worker was not stopped once idle");
    Assert(launcher.Processes.Count == 1, "the busy checks started another worker");
});

// =========================================================================
// LOW-MEMORY POLICY (app/windows/HyperWhisper/Services/Memory/LowMemoryPolicy.cs, linked)
// =========================================================================

await CheckAsync("low memory: every idle resident model is freed, a busy one never, an absent one ignored", () =>
{
    var plan = LowMemoryPolicy.Plan(
    [
        new LocalModelResidency(LocalModelKind.Parakeet, Loaded: true, Busy: false),
        new LocalModelResidency(LocalModelKind.Whisper, Loaded: true, Busy: true),
        new LocalModelResidency(LocalModelKind.LocalLlm, Loaded: false, Busy: false),
    ]);
    Assert(plan.Count == 3, $"{plan.Count} decisions");
    Assert(plan[0] is { Model.Kind: LocalModelKind.Parakeet, Action: LowMemoryAction.Free }, $"parakeet {plan[0].Action}");
    Assert(plan[1] is { Model.Kind: LocalModelKind.Whisper, Action: LowMemoryAction.SkipBusy }, $"whisper {plan[1].Action}");
    Assert(plan[2] is { Model.Kind: LocalModelKind.LocalLlm, Action: LowMemoryAction.NotLoaded }, $"llm {plan[2].Action}");
    return Task.CompletedTask;
});

await CheckAsync("low memory: the local LLM is freed like a speech model (the critical tier), and busy beats loaded for every kind", () =>
{
    foreach (var kind in Enum.GetValues<LocalModelKind>())
    {
        Assert(LowMemoryPolicy.Decide(new(kind, Loaded: true, Busy: false)) == LowMemoryAction.Free, $"idle {kind} not freed");
        Assert(LowMemoryPolicy.Decide(new(kind, Loaded: true, Busy: true)) == LowMemoryAction.SkipBusy, $"busy {kind} not skipped");
        Assert(LowMemoryPolicy.Decide(new(kind, Loaded: false, Busy: true)) == LowMemoryAction.NotLoaded, $"absent {kind} acted on");
        Assert(LowMemoryPolicy.Decide(new(kind, Loaded: false, Busy: false)) == LowMemoryAction.NotLoaded, $"absent idle {kind} acted on");
    }
    return Task.CompletedTask;
});

await CheckAsync("low memory: an in-flight GUI dictation pins the models its mode uses, and only those", () =>
{
    static bool Pin(LocalModelKind kind, bool inFlight, bool local, bool parakeet, bool llm, bool fileJob = false) =>
        LowMemoryPolicy.PinnedByGui(kind, new GuiDictationState(inFlight, local, parakeet, llm), fileJob);

    // Whisper dictation in flight: the worker is pinned even though the worker hold
    // was released and the transcription has not counted itself in yet.
    Assert(Pin(LocalModelKind.Whisper, inFlight: true, local: true, parakeet: false, llm: false), "whisper dictation did not pin the worker");
    Assert(!Pin(LocalModelKind.Parakeet, inFlight: true, local: true, parakeet: false, llm: false), "whisper dictation pinned parakeet");
    Assert(!Pin(LocalModelKind.LocalLlm, inFlight: true, local: true, parakeet: false, llm: false), "dictation without local post-processing pinned the LLM");

    // Parakeet dictation in flight (including while its model loads): the daemon is pinned.
    Assert(Pin(LocalModelKind.Parakeet, inFlight: true, local: true, parakeet: true, llm: false), "parakeet dictation did not pin the daemon");
    Assert(!Pin(LocalModelKind.Whisper, inFlight: true, local: true, parakeet: true, llm: false), "parakeet dictation pinned the whisper worker");

    // Local LLM post-processing: pinned for the whole dictation, whatever the speech engine.
    Assert(Pin(LocalModelKind.LocalLlm, inFlight: true, local: true, parakeet: true, llm: true), "local post-processing did not pin the LLM (parakeet)");
    Assert(Pin(LocalModelKind.LocalLlm, inFlight: true, local: false, parakeet: false, llm: true), "local post-processing did not pin the LLM (cloud speech)");

    // A cloud dictation pins no speech model.
    Assert(!Pin(LocalModelKind.Whisper, inFlight: true, local: false, parakeet: false, llm: false), "cloud dictation pinned whisper");
    Assert(!Pin(LocalModelKind.Parakeet, inFlight: true, local: false, parakeet: true, llm: false), "cloud dictation pinned parakeet");

    // Nothing in flight: nothing pinned, except a Transcribe File job's Parakeet daemon (#1609).
    foreach (var kind in Enum.GetValues<LocalModelKind>())
    {
        Assert(!Pin(kind, inFlight: false, local: true, parakeet: kind == LocalModelKind.Parakeet, llm: true), $"idle GUI pinned {kind}");
    }
    Assert(Pin(LocalModelKind.Parakeet, inFlight: false, local: false, parakeet: false, llm: false, fileJob: true), "a file job's daemon was not pinned");
    Assert(!Pin(LocalModelKind.Whisper, inFlight: false, local: true, parakeet: false, llm: false, fileJob: true), "a parakeet file job pinned whisper");

    // A pin makes a loaded model SkipBusy even when its service reports idle.
    var pinned = Pin(LocalModelKind.Whisper, inFlight: true, local: true, parakeet: false, llm: false);
    Assert(LowMemoryPolicy.Decide(new(LocalModelKind.Whisper, Loaded: true, Busy: false || pinned)) == LowMemoryAction.SkipBusy, "a pinned whisper worker was freed");
    return Task.CompletedTask;
});

await CheckAsync("low memory: the monitor re-arms only once the signal clears AND the cooldown has passed", () =>
{
    var cooldown = LowMemoryPolicy.MinimumCooldown;
    Assert(!LowMemoryPolicy.CanRearm(stillLow: true, cooldown * 10, cooldown), "re-armed while memory is still low (level-triggered loop)");
    Assert(!LowMemoryPolicy.CanRearm(stillLow: false, cooldown - TimeSpan.FromSeconds(1), cooldown), "re-armed inside the cooldown (a flapping signal would loop)");
    Assert(LowMemoryPolicy.CanRearm(stillLow: false, cooldown, cooldown), "did not re-arm at the cooldown");
    Assert(LowMemoryPolicy.CanRearm(stillLow: false, cooldown * 3, cooldown), "did not re-arm after recovery");
    Assert(LowMemoryPolicy.MinimumCooldown >= TimeSpan.FromSeconds(60) && LowMemoryPolicy.RecoveryPollInterval > TimeSpan.Zero,
        "the cooldown or poll interval is out of range");
    return Task.CompletedTask;
});

await CheckAsync("client: a crash mid-request restarts once and retries", async () =>
{
    var launcher = new FakeLauncher(index => index == 0
        ? new FakeBehavior
        {
            Handle = (process, command) =>
            {
                if (command is WhisperWorkerTranscribeCommand) process.Exit();
                else FakeBehavior.DefaultHandle(process, command);
                return Task.CompletedTask;
            },
        }
        : new FakeBehavior());
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    var result = await client.TranscribeAsync("/a.wav", null, options);
    Assert(result.Text == "hello", "no result after the restart");
    Assert(client.StartCount == 2, $"starts {client.StartCount}");
    Assert(launcher[1].Commands.OfType<WhisperWorkerLoadCommand>().Count() == 1, "the restarted worker did not load");
    Assert(launcher[1].Commands.OfType<WhisperWorkerTranscribeCommand>().Count() == 1, "the request was not retried");
});

await CheckAsync("client: a second crash returns the error", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = (process, command) =>
        {
            if (command is WhisperWorkerTranscribeCommand) process.Exit();
            else FakeBehavior.DefaultHandle(process, command);
            return Task.CompletedTask;
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.TranscribeAsync("/a.wav", null, options));
    Assert(error.Code == WhisperWorkerErrorCodes.Crashed && !error.IsModelFileFault, error.Code);
    Assert(client.StartCount == 2, $"starts {client.StartCount}");
    // The next request may start again: the failure is not sticky.
    Assert(!client.IsRunning, "a dead worker reads as running");
});

await CheckAsync("client: a worker that dies while idle is replaced on the next request", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    await client.TranscribeAsync("/a.wav", null, options);
    launcher[0].Exit();
    await WaitUntilAsync(() => !client.IsRunning, "the exit to be seen");
    await client.TranscribeAsync("/a.wav", null, options);
    Assert(client.StartCount == 2, $"starts {client.StartCount}");
});

await CheckAsync("client: cancel sends cancel with the request id and keeps an answering worker", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = (process, command) =>
        {
            if (command is not WhisperWorkerTranscribeCommand) return FakeBehavior.DefaultHandle(process, command);
            return Task.CompletedTask; // runs until cancelled
        },
        OnCancel = (process, cancel) =>
            process.Send(WhisperWorkerProtocol.BuildError(cancel.Target, WhisperWorkerErrorCodes.Cancelled, "cancelled")),
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    await client.WarmUpAsync();
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    var watch = Stopwatch.StartNew();
    await ThrowsAsync<OperationCanceledException>(() => client.TranscribeAsync("/a.wav", null, options, cts.Token));
    Assert(watch.Elapsed < TimeSpan.FromSeconds(2), $"cancel took {watch.Elapsed}");
    var transcribe = launcher[0].Commands.OfType<WhisperWorkerTranscribeCommand>().Single();
    await WaitUntilAsync(() => launcher[0].Commands.OfType<WhisperWorkerCancelCommand>().Any(), "the cancel command");
    Assert(launcher[0].Commands.OfType<WhisperWorkerCancelCommand>().Single().Target == transcribe.Id, "cancel targets another id");
    Assert(client.IsRunning && !launcher[0].Killed, "an answering worker was killed");
    Assert(client.StartCount == 1, "restarted");
});

await CheckAsync("client: a worker that ignores cancel is killed, and the next request starts fresh", async () =>
{
    var launcher = new FakeLauncher(index => new FakeBehavior
    {
        Handle = (process, command) =>
            index == 0 && command is WhisperWorkerTranscribeCommand
                ? Task.CompletedTask
                : FakeBehavior.DefaultHandle(process, command),
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
    await ThrowsAsync<OperationCanceledException>(() => client.TranscribeAsync("/a.wav", null, options, cts.Token));
    Assert(launcher[0].Killed, "the silent worker was not killed");
    var result = await client.TranscribeAsync("/a.wav", null, options);
    Assert(result.Text == "hello" && client.StartCount == 2, "no fresh worker");
});

await CheckAsync("client: a cancelled wait for the gate leaves the running request alone", async () =>
{
    var release = new TaskCompletionSource();
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = async (process, command) =>
        {
            if (command is WhisperWorkerTranscribeCommand) await release.Task;
            await FakeBehavior.DefaultHandle(process, command);
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var running = client.TranscribeAsync("/a.wav", null, options);
    await WaitUntilAsync(() => launcher.Processes.Count == 1 && launcher[0].Commands.OfType<WhisperWorkerTranscribeCommand>().Any(), "the first request");
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    await ThrowsAsync<OperationCanceledException>(() => client.TranscribeAsync("/b.wav", null, options, cts.Token));
    release.SetResult();
    Assert((await running).Text == "hello", "the running request failed");
    Assert(!launcher[0].Commands.OfType<WhisperWorkerCancelCommand>().Any(), "a cancel reached the worker");
});

await CheckAsync("client: one request at a time, even when callers race", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = async (process, command) =>
        {
            await Task.Delay(20);
            await FakeBehavior.DefaultHandle(process, command);
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var tasks = Enumerable.Range(0, 12).Select(i => i % 3 == 0
        ? (Task)client.WarmUpAsync()
        : client.TranscribeAsync($"/{i}.wav", null, options)).ToArray();
    await Task.WhenAll(tasks);
    Assert(launcher.Processes.Count == 1, $"{launcher.Processes.Count} workers");
    Assert(!launcher[0].SawOverlap, "two requests ran in the worker at once");
    Assert(launcher[0].Commands.OfType<WhisperWorkerLoadCommand>().Count() == 1, "loaded more than once");
});

await CheckAsync("client: a request during an idle shutdown waits for the exit, then starts a new worker", async () =>
{
    var launcher = new FakeLauncher(index => new FakeBehavior { ShutdownDelay = index == 0 ? TimeSpan.FromMilliseconds(300) : TimeSpan.Zero });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMilliseconds(100), ShutdownTimeout = TimeSpan.FromSeconds(2) });
    await client.SelectModelAsync(model);
    await client.TranscribeAsync("/a.wav", null, options);
    await WaitUntilAsync(() => launcher[0].ShutdownReceived, "the idle shutdown to start");
    var result = await client.TranscribeAsync("/b.wav", null, options);
    Assert(result.Text == "hello", "the request failed");
    Assert(launcher.Processes.Count == 2, $"{launcher.Processes.Count} workers");
    Assert(launcher.PeakAlive == 1, $"{launcher.PeakAlive} workers were alive at once");
    Assert(!launcher[0].Killed, "the exiting worker was killed");
});

await CheckAsync("client: a worker that does not exit on shutdown is killed after the timeout", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior { IgnoreShutdown = true });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { ShutdownTimeout = TimeSpan.FromMilliseconds(200) });
    await client.SelectModelAsync(model);
    await client.WarmUpAsync();
    var watch = Stopwatch.StartNew();
    await client.StopAsync();
    Assert(launcher[0].ShutdownReceived && launcher[0].Killed, "not shut down then killed");
    Assert(watch.Elapsed < TimeSpan.FromSeconds(2), $"stop took {watch.Elapsed}");
    Assert(!client.IsRunning && client.Model == model, "stop changed the selection");
});

await CheckAsync("client: switching models stops the old worker before the new one loads", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior { ShutdownDelay = TimeSpan.FromMilliseconds(100) });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    await client.WarmUpAsync();
    await client.SelectModelAsync(model); // same model: nothing happens
    Assert(client.IsRunning && launcher.Processes.Count == 1, "re-selecting the same model restarted");
    var other = model with { Path = "/models/ggml-small.bin" };
    await client.SelectModelAsync(other);
    Assert(!client.IsRunning && launcher[0].HasExited, "the old worker survived the switch");
    await client.TranscribeAsync("/a.wav", null, options);
    Assert(launcher.PeakAlive == 1, "two workers held a model at once");
    Assert(launcher[1].Commands.OfType<WhisperWorkerLoadCommand>().Single().Model == other.Path, "loaded the wrong model");
    await client.SelectModelAsync(null);
    Assert(!client.IsRunning && client.Model is null, "clearing the model left a worker");
});

await CheckAsync("client: model_file is a model fault; the worker stays", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = (process, command) =>
        {
            if (command is WhisperWorkerLoadCommand load)
                process.Send(WhisperWorkerProtocol.BuildError(load.Id, WhisperWorkerErrorCodes.ModelFile, "The Whisper model could not be loaded by the selected runtime."));
            return Task.CompletedTask;
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.TranscribeAsync("/a.wav", null, options));
    Assert(error.IsModelFileFault && error.Code == "model_file", error.Code);
    Assert(client.IsRunning && client.StartCount == 1, "a model fault restarted or stopped the worker");
});

await CheckAsync("client: runtime is not a model fault, and the poisoned worker is stopped", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = (process, command) =>
        {
            if (command is WhisperWorkerLoadCommand load)
                process.Send(WhisperWorkerProtocol.BuildError(load.Id, WhisperWorkerErrorCodes.Runtime, "no runtime"));
            return Task.CompletedTask;
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
    Assert(!error.IsModelFileFault && error.Code == "runtime", error.Code);
    Assert(!client.IsRunning, "a worker whose runtime failed kept running");
});

await CheckAsync("client: no ready line times out, retries once, then fails as timeout", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior { SendReady = false });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { ReadyTimeout = TimeSpan.FromMilliseconds(150) });
    await client.SelectModelAsync(model);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
    Assert(error.Code == WhisperWorkerErrorCodes.Timeout, error.Code);
    Assert(client.StartCount == 2 && launcher.Processes.All(p => p.HasExited), "not two killed starts");
});

await CheckAsync("client: a missing worker exe fails as start_failed without a retry", async () =>
{
    var launcher = new FakeLauncher { FailStartWith = new WhisperWorkerException(WhisperWorkerErrorCodes.StartFailed, "missing") };
    await using var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
    Assert(error.Code == WhisperWorkerErrorCodes.StartFailed, error.Code);

    var real = new WhisperWorkerProcessLauncher(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.exe"));
    error = await ThrowsAsync<WhisperWorkerException>(() => Task.FromResult(real.Start()));
    Assert(error.Code == WhisperWorkerErrorCodes.StartFailed, error.Code);
});

await CheckAsync("launcher: a worker exe that will not start fails with no path in the message (#2381)", async () =>
{
    // A real Process.Start failure: a text file is no program on Windows (error 216)
    // and is not executable on Linux (error 13). Its Win32Exception names the full
    // path, and the folder stands in for C:\Users\<account name>.
    var folder = Path.Combine(Path.GetTempPath(), $"hw-2381-JaneDoe-{Guid.NewGuid():N}");
    Directory.CreateDirectory(folder);
    try
    {
        var exe = Path.Combine(folder, "HyperWhisper.WhisperWorker.exe");
        await File.WriteAllTextAsync(exe, "not a program");
        var real = new WhisperWorkerProcessLauncher(exe);
        var error = await ThrowsAsync<WhisperWorkerException>(() => Task.FromResult(real.Start()));
        Assert(error.Code == WhisperWorkerErrorCodes.StartFailed, error.Code);
        var win32 = error.InnerException as System.ComponentModel.Win32Exception;
        Assert(win32 is not null, $"inner is {error.InnerException?.GetType().Name ?? "null"}");
        Assert(win32!.Message.Contains("JaneDoe", StringComparison.Ordinal), $"the OS message no longer names the path, so this check proves nothing: {win32.Message}");
        Assert(!error.Message.Contains("JaneDoe", StringComparison.Ordinal), error.Message);
        Assert(!error.Message.Contains(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase), error.Message);
        var reason = new System.ComponentModel.Win32Exception(win32.NativeErrorCode).Message.Trim()
            .Replace("%1", "HyperWhisper.WhisperWorker.exe", StringComparison.Ordinal);
        Assert(!error.Message.Contains("%1", StringComparison.Ordinal), error.Message);
        Assert(!reason.Contains("JaneDoe", StringComparison.Ordinal), reason);
        var expected = $"The Whisper worker could not be started: {reason} (Win32 error {win32.NativeErrorCode}).";
        Assert(error.Message == expected, error.Message);
    }
    finally
    {
        Directory.Delete(folder, recursive: true);
    }
});

await CheckAsync("launcher: an Application Control block keeps its Win32 error code and OS reason, not the path (#2381)", () =>
{
    // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION, as Process.Start raises it (#2379).
    var block = new System.ComponentModel.Win32Exception(
        0x11C7, @"An error occurred trying to start process 'C:\Users\JaneDoe\AppData\Local\HyperWhisper\HyperWhisper.WhisperWorker.exe'.");
    var message = WhisperWorkerProcessLauncher.DescribeStartFailure(block, "HyperWhisper.WhisperWorker.exe");
    Assert(message.StartsWith("The Whisper worker could not be started: ", StringComparison.Ordinal), message);
    Assert(message.EndsWith(" (Win32 error 4551).", StringComparison.Ordinal), message);
    Assert(!message.Contains("JaneDoe", StringComparison.Ordinal) && !message.Contains("start process", StringComparison.Ordinal), message);
    message = WhisperWorkerProcessLauncher.DescribeStartFailure(new InvalidOperationException(@"C:\Users\JaneDoe"), "HyperWhisper.WhisperWorker.exe");
    Assert(message == "The Whisper worker could not be started (InvalidOperationException).", message);
    return Task.CompletedTask;
});

await CheckAsync("client: stale replies and stray stdout lines are ignored", async () =>
{
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = (process, command) =>
        {
            if (command is WhisperWorkerTranscribeCommand transcribe)
            {
                process.Send("ggml_vulkan: Found 1 Vulkan devices");
                process.Send(WhisperWorkerProtocol.BuildTranscribeOk(transcribe.Id - 100, "stale", "stale", null, 1));
            }
            return FakeBehavior.DefaultHandle(process, command);
        },
    });
    var logs = new List<string>();
    await using var client = new WhisperWorkerClient(launcher, info: line => { lock (logs) logs.Add(line); }, timings: fast);
    await client.SelectModelAsync(model);
    var result = await client.TranscribeAsync("/a.wav", null, options);
    Assert(result.Text == "hello", $"got '{result.Text}'");
    lock (logs)
    {
        Assert(!logs.Any(l => l.Contains("Vulkan devices")), "a stray stdout line went to the log verbatim");
    }
});

await CheckAsync("client: dispose stops the worker", async () =>
{
    var launcher = new FakeLauncher();
    var client = new WhisperWorkerClient(launcher, timings: fast);
    await client.SelectModelAsync(model);
    await client.WarmUpAsync();
    await client.DisposeAsync();
    Assert(launcher[0].HasExited && launcher[0].ShutdownReceived, "the worker outlived the client");
    await ThrowsAsync<ObjectDisposedException>(() => client.WarmUpAsync());
});

await CheckAsync("client: a silent transcribe trips the watchdog: killed, timeout, no retry, gate freed (PR #1927)", async () =>
{
    var launcher = new FakeLauncher(index => new FakeBehavior
    {
        Handle = (process, command) =>
            index == 0 && command is WhisperWorkerTranscribeCommand
                ? Task.CompletedTask // alive, never answers
                : FakeBehavior.DefaultHandle(process, command),
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with
    {
        IdleTimeout = TimeSpan.FromMinutes(1),
        TranscribeTimeoutFloor = TimeSpan.FromMilliseconds(200),
        TranscribeTimeoutPerAudioSecond = 0,
    });
    await client.SelectModelAsync(model);
    var watch = Stopwatch.StartNew();
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.TranscribeAsync("/a.wav", null, options));
    Assert(error.Code == WhisperWorkerErrorCodes.Timeout && !error.IsModelFileFault, error.Code);
    Assert(watch.Elapsed < TimeSpan.FromSeconds(3), $"the watchdog took {watch.Elapsed}");
    Assert(launcher[0].Killed, "the hung worker was not killed");
    Assert(client.StartCount == 1 && launcher[0].Commands.OfType<WhisperWorkerTranscribeCommand>().Count() == 1,
        "a timeout was retried");
    // The gate is free: the next request runs, on a fresh worker.
    var next = await client.TranscribeAsync("/a.wav", null, options).WaitAsync(TimeSpan.FromSeconds(5));
    Assert(next.Text == "hello" && client.StartCount == 2, "the request after a timeout did not run on a fresh worker");
});

await CheckAsync("client: the transcribe watchdog scales with the audio length (PR #1927)", async () =>
{
    var defaults = new WhisperWorkerClientTimings();
    var fiveMinutes = defaults.TranscribeTimeoutFor(TimeSpan.FromMinutes(5));
    Assert(fiveMinutes >= TimeSpan.FromMinutes(50), $"a 5-min chunk only gets {fiveMinutes}");
    Assert(defaults.TranscribeTimeoutFor(TimeSpan.Zero) == defaults.TranscribeTimeoutFloor, "no floor for empty audio");
    Assert(defaults.LoadTimeout >= TimeSpan.FromMinutes(5), $"load watchdog {defaults.LoadTimeout}");

    // Slower than the floor, inside the scaled budget: it must succeed.
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = async (process, command) =>
        {
            if (command is WhisperWorkerTranscribeCommand) await Task.Delay(500);
            await FakeBehavior.DefaultHandle(process, command);
        },
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with
    {
        IdleTimeout = TimeSpan.FromMinutes(1),
        TranscribeTimeoutFloor = TimeSpan.FromMilliseconds(150),
        TranscribeTimeoutPerAudioSecond = 1,
    });
    await client.SelectModelAsync(model);
    var told = await client.TranscribeAsync("/a.wav", null, options, audioDuration: TimeSpan.FromSeconds(1));
    Assert(told.Text == "hello", "a slow answer inside the scaled budget failed");
    var wav = Path.Combine(Path.GetTempPath(), $"hw-watchdog-{Guid.NewGuid():N}.wav");
    try
    {
        WhisperWav.Write(wav, new float[WhisperWav.SampleRate]); // 1 s
        var read = await client.TranscribeAsync(wav, null, options);
        Assert(read.Text == "hello", "the length read from the WAV did not scale the watchdog");
    }
    finally
    {
        File.Delete(wav);
    }
    Assert(client.StartCount == 1 && !launcher[0].Killed, "a slow but answering worker was killed");
});

await CheckAsync("client: a silent load trips the load watchdog without a retry (PR #1927)", async () =>
{
    var launcher = new FakeLauncher(index => new FakeBehavior
    {
        Handle = (process, command) =>
            index == 0 && command is WhisperWorkerLoadCommand
                ? Task.CompletedTask
                : FakeBehavior.DefaultHandle(process, command),
    });
    await using var client = new WhisperWorkerClient(launcher, timings: fast with
    {
        IdleTimeout = TimeSpan.FromMinutes(1),
        LoadTimeout = TimeSpan.FromMilliseconds(200),
    });
    await client.SelectModelAsync(model);
    var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
    Assert(error.Code == WhisperWorkerErrorCodes.Timeout, error.Code);
    Assert(launcher[0].Killed && client.StartCount == 1, "the hung load was not killed, or was retried");
    var next = await client.TranscribeAsync("/a.wav", null, options).WaitAsync(TimeSpan.FromSeconds(5));
    Assert(next.Text == "hello" && client.StartCount == 2, "the request after a load timeout did not run");
});

await CheckAsync("client: a request queued at dispose starts no worker (PR #1927)", async () =>
{
    var release = new TaskCompletionSource();
    var launcher = new FakeLauncher(_ => new FakeBehavior
    {
        Handle = async (process, command) =>
        {
            if (command is WhisperWorkerTranscribeCommand) await release.Task;
            await FakeBehavior.DefaultHandle(process, command);
        },
    });
    var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var running = client.TranscribeAsync("/a.wav", null, options);
    await WaitUntilAsync(() => launcher.Processes.Count == 1 && launcher[0].Commands.OfType<WhisperWorkerTranscribeCommand>().Any(), "the first request");
    var queued = client.TranscribeAsync("/b.wav", null, options);
    var watch = Stopwatch.StartNew();
    await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(watch.Elapsed < TimeSpan.FromSeconds(3), $"dispose waited {watch.Elapsed} on a running request");
    release.TrySetResult();
    var first = await ThrowsAsync<WhisperWorkerException>(() => running);
    Assert(first.Code == WhisperWorkerErrorCodes.Crashed, $"the running request ended as {first.Code}");
    await ThrowsAsync<ObjectDisposedException>(() => queued);
    Assert(launcher.Processes.Count == 1 && launcher.Processes.All(p => p.HasExited),
        $"{launcher.Processes.Count} workers started, alive: {launcher.Processes.Count(p => !p.HasExited)}");
});

await CheckAsync("client: an abandoned reply never becomes an UnobservedTaskException (PR #1927)", async () =>
{
    var unobserved = 0;
    EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
    {
        if (e.Exception.InnerExceptions.Any(x => x.Message.Contains("Whisper worker", StringComparison.Ordinal)))
            Interlocked.Increment(ref unobserved);
    };
    TaskScheduler.UnobservedTaskException += handler;
    try
    {
        await AbandonLoadReplyAsync();
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50);
        }
        Assert(unobserved == 0, $"{unobserved} abandoned reply fault(s) went unobserved");
    }
    finally
    {
        TaskScheduler.UnobservedTaskException -= handler;
    }

    // A cancel during the load kills the worker, and the reader then faults the
    // load's reply task that nobody waits on any more.
    async Task AbandonLoadReplyAsync()
    {
        var launcher = new FakeLauncher(_ => new FakeBehavior
        {
            Handle = (process, command) => command is WhisperWorkerLoadCommand
                ? Task.CompletedTask
                : FakeBehavior.DefaultHandle(process, command),
        });
        await using var client = new WhisperWorkerClient(launcher, timings: fast);
        await client.SelectModelAsync(model);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await ThrowsAsync<OperationCanceledException>(() => client.WarmUpAsync(cts.Token));
        await WaitUntilAsync(() => launcher[0].HasExited, "the cancelled load's worker to exit");
    }
});

// =========================================================================
// WORKER COMMAND LOOP (fake Whisper service)
// =========================================================================

await CheckAsync("worker: ready first, then load with the Windows options", async () =>
{
    var service = new FakeWhisperService();
    await using var worker = WorkerPipe.Start(service, requestThreadFactory: false);
    var ready = await worker.ReadMessageAsync();
    Assert(ready is WhisperWorkerReady { Runtime: null }, $"first line {ready}");
    await worker.SendAsync(new WhisperWorkerLoadCommand(1, "/m.bin", 2, false, "GPU"));
    var reply = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
    Assert(reply is { Id: 1, Ok: true, Runtime: "cpu", Gpu: null }, $"reply {reply}");
    var load = service.Loads.Single();
    Assert(load.ModelPath == "/m.bin" && load.GpuDevice == 2 && load.UseFlashAttention == false
        && load.VerifyModelOnLoad && load.Backend == LocalWhisperBackend.Vulkan && load.AllowCpuFallback
        && !load.FactoryOnOwnThread, $"options {load}");
    Assert(load.RuntimeOrder!.SequenceEqual([RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]), "runtime order");
});

await CheckAsync("worker: transcribe passes the decoding switches and returns raw and stripped text", async () =>
{
    var service = new FakeWhisperService();
    await using var worker = WorkerPipe.Start(service, requestThreadFactory: true);
    await worker.ReadMessageAsync();
    await worker.SendAsync(new WhisperWorkerTranscribeCommand(1, "/a.wav", null, options));
    var early = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
    Assert(early is { Id: 1, Ok: false, Code: "not_loaded" }, $"before a load: {early}");
    await worker.SendAsync(new WhisperWorkerLoadCommand(2, "/m.bin", 0, true, null));
    await worker.ReadMessageAsync();
    await worker.SendAsync(new WhisperWorkerTranscribeCommand(3, "/a.wav", "de", new(false, true, 5)));
    var reply = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
    Assert(reply is { Id: 3, Ok: true, Text: "hello", RawText: " hello [BLANK_AUDIO]", Language: "en", SegmentCount: 2 }, $"reply {reply}");
    var request = service.Requests.Single();
    Assert(request == new LocalWhisperRequest("/a.wav", "de", 5, SingleSegment: false, IncludeWordTimestamps: false,
        MaxLastTextTokensZero: true, CreateFactoryOnRequestThread: true), $"request {request}");
    // ARM64: the load makes the one factory on the rule's thread (one model copy).
    Assert(service.Loads.Single().FactoryOnOwnThread, "the ARM64 load did not use the factory thread");
});

await CheckAsync("worker: the vocabulary prompt reaches the Whisper request, and no prompt stays none (#1564)", async () =>
{
    var service = new FakeWhisperService();
    await using var worker = WorkerPipe.Start(service, requestThreadFactory: false);
    await worker.ReadMessageAsync();
    await worker.SendAsync(new WhisperWorkerLoadCommand(1, "/m.bin", 0, true, null));
    await worker.ReadMessageAsync();
    await worker.SendAsync(new WhisperWorkerTranscribeCommand(2, "/a.wav", null, new(true, false, 3, "Xylofex Quarnby")));
    var reply = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
    Assert(reply is { Id: 2, Ok: true }, $"reply {reply}");
    await worker.SendAsync(new WhisperWorkerTranscribeCommand(3, "/b.wav", null, new(true, true, 3)));
    await worker.ReadMessageAsync();
    Assert(service.Requests.Count == 2, $"{service.Requests.Count} requests");
    Assert(service.Requests[0] is { Prompt: "Xylofex Quarnby", MaxLastTextTokensZero: false }, $"prompted request {service.Requests[0]}");
    Assert(service.Requests[1] is { Prompt: null, MaxLastTextTokensZero: true }, $"plain request {service.Requests[1]}");
});

await CheckAsync("client: the prompt is sent with the transcribe", async () =>
{
    var launcher = new FakeLauncher();
    await using var client = new WhisperWorkerClient(launcher, timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1) });
    await client.SelectModelAsync(model);
    var prompted = options with { MaxLastTextTokensZero = false, Prompt = "Xylofex" };
    await client.TranscribeAsync("/tmp/a.wav", null, prompted);
    var sent = launcher[0].Commands.OfType<WhisperWorkerTranscribeCommand>().Single();
    Assert(sent.Options == prompted, $"sent {sent.Options}");
});

await CheckAsync("worker: failure codes keep the model-file / runtime split", async () =>
{
    var service = new FakeWhisperService();
    await using var worker = WorkerPipe.Start(service, requestThreadFactory: false);
    await worker.ReadMessageAsync();
    var cases = new (LocalWhisperErrorCode Code, string Wire)[]
    {
        (LocalWhisperErrorCode.ModelLoadFailed, "model_file"),
        (LocalWhisperErrorCode.RuntimeUnavailable, "runtime"),
        (LocalWhisperErrorCode.InvalidRequest, "invalid_request"),
        (LocalWhisperErrorCode.Cancelled, "cancelled"),
        (LocalWhisperErrorCode.TranscriptionFailed, "transcription"),
    };
    long id = 0;
    foreach (var (code, wire) in cases)
    {
        service.LoadResult = _ => LocalWhisperResult.Failed(code, "message");
        await worker.SendAsync(new WhisperWorkerLoadCommand(++id, "/m.bin", 0, true, null));
        var reply = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
        Assert(reply is { Ok: false } && reply.Id == id && reply.Code == wire, $"{code} became {reply.Code}");
    }
});

await CheckAsync("worker: cancel stops the running transcription; garbage gets a protocol error", async () =>
{
    var service = new FakeWhisperService
    {
        TranscribeResult = async (_, token) =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { }
            return LocalWhisperResult.Failed(LocalWhisperErrorCode.Cancelled, "Transcription was cancelled.");
        },
    };
    await using var worker = WorkerPipe.Start(service, requestThreadFactory: false);
    await worker.ReadMessageAsync();
    await worker.SendAsync(new WhisperWorkerLoadCommand(1, "/m.bin", 0, true, null));
    await worker.ReadMessageAsync();
    await worker.SendAsync(new WhisperWorkerTranscribeCommand(2, "/a.wav", null, options));
    await WaitUntilAsync(() => service.Requests.Count == 1, "the transcription to start");
    await worker.SendLineAsync("this is not json");
    var protocol = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
    Assert(protocol is { Ok: false, Code: "protocol" }, $"garbage got {protocol}");
    await worker.SendAsync(new WhisperWorkerCancelCommand(3, 2));
    var reply = (WhisperWorkerReply)(await worker.ReadMessageAsync())!;
    Assert(reply is { Id: 2, Ok: false, Code: "cancelled" }, $"reply {reply}");
});

await CheckAsync("worker: shutdown and stdin EOF both exit 0 and dispose Whisper", async () =>
{
    foreach (var viaShutdown in new[] { true, false })
    {
        var service = new FakeWhisperService();
        var worker = WorkerPipe.Start(service, requestThreadFactory: false);
        await worker.ReadMessageAsync();
        if (viaShutdown) await worker.SendAsync(new WhisperWorkerShutdownCommand());
        else worker.CloseInput();
        var exit = await worker.Exit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(exit == 0 && service.Disposed, $"exit {exit}, disposed {service.Disposed} (shutdown={viaShutdown})");
        await worker.DisposeAsync();
    }
});

// =========================================================================
// THE REAL WORKER EXE, END TO END
// =========================================================================

var workerExe = FindWorkerExe();
if (workerExe is null)
{
    Console.WriteLine("SKIP: end-to-end checks (the worker exe was not found; set HW_WHISPER_WORKER_EXE)");
}
else
{
    await CheckAsync("e2e: the worker says ready, then reports a missing model as invalid_request", async () =>
    {
        await using var client = new WhisperWorkerClient(new WhisperWorkerProcessLauncher(workerExe, Console.Error.WriteLine), timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1), ReadyTimeout = TimeSpan.FromSeconds(30) });
        await client.SelectModelAsync(new WhisperWorkerModel(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.bin")));
        var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
        Assert(error.Code == WhisperWorkerErrorCodes.InvalidRequest, $"{error.Code}: {error.Message}");
        Assert(client.IsRunning && client.StartCount == 1, "the worker did not come up, or restarted");
    });

    await CheckAsync("e2e: a damaged model file fails the load as model_file", async () =>
    {
        var garbage = Path.Combine(Path.GetTempPath(), $"broken-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(garbage, Enumerable.Range(0, 64 * 1024).Select(i => (byte)(i * 31)).ToArray());
        try
        {
            await using var client = new WhisperWorkerClient(
                new WhisperWorkerProcessLauncher(workerExe, Console.Error.WriteLine, CpuOnly()),
                timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1), ReadyTimeout = TimeSpan.FromSeconds(30) });
            await client.SelectModelAsync(new WhisperWorkerModel(garbage, FlashAttention: false));
            var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
            Assert(error.Code == WhisperWorkerErrorCodes.ModelFile && error.IsModelFileFault, $"{error.Code}: {error.Message}");
        }
        finally
        {
            File.Delete(garbage);
        }
    });

    await CheckAsync("e2e: a native runtime that cannot load fails as runtime, not model_file", async () =>
    {
        var garbage = Path.Combine(Path.GetTempPath(), $"broken-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(garbage, new byte[4096]);
        try
        {
            // The worker ships no CUDA runtime, so forcing it fails the native load.
            await using var client = new WhisperWorkerClient(
                new WhisperWorkerProcessLauncher(workerExe, Console.Error.WriteLine,
                    new Dictionary<string, string> { ["HW_WHISPER_WORKER_RUNTIMES"] = "Cuda" }),
                timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1), ReadyTimeout = TimeSpan.FromSeconds(30) });
            await client.SelectModelAsync(new WhisperWorkerModel(garbage));
            var error = await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
            Assert(error.Code == WhisperWorkerErrorCodes.Runtime && !error.IsModelFileFault, $"{error.Code}: {error.Message}");
            Assert(!client.IsRunning, "the poisoned worker kept running");
        }
        finally
        {
            File.Delete(garbage);
        }
    });

    await CheckAsync("e2e: shutdown makes the real worker exit, and idle does too", async () =>
    {
        await using var client = new WhisperWorkerClient(
            new WhisperWorkerProcessLauncher(workerExe, Console.Error.WriteLine),
            timings: fast with { IdleTimeout = TimeSpan.FromMilliseconds(500), ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownTimeout = TimeSpan.FromSeconds(5) });
        await client.SelectModelAsync(new WhisperWorkerModel(Path.Combine(Path.GetTempPath(), "missing.bin")));
        await ThrowsAsync<WhisperWorkerException>(() => client.WarmUpAsync());
        var pid = client.WorkerProcessId ?? throw new InvalidOperationException("no pid");
        await WaitUntilAsync(() => !client.IsRunning, "the idle exit", TimeSpan.FromSeconds(10));
        Assert(client.IdleShutdownCount == 1, "not an idle shutdown");
        await WaitUntilAsync(() => !ProcessAlive(pid), $"pid {pid} to exit", TimeSpan.FromSeconds(10));
    });

    var realModel = Environment.GetEnvironmentVariable("HW_WHISPER_TEST_MODEL");
    if (string.IsNullOrEmpty(realModel) || !File.Exists(realModel))
    {
        Console.WriteLine("SKIP: real-model check (set HW_WHISPER_TEST_MODEL to a ggml model)");
    }
    else
    {
        await CheckAsync("e2e: a real model transcribes the same text through the worker as in process", async () =>
        {
            var sample = Path.Combine(AppContext.BaseDirectory, "onboarding-sample.wav");
            // The app's handover: decode, quantize to 16 bits, write with WhisperWav.
            float[] samples;
            await using (var file = File.OpenRead(sample)) samples = await new WaveParser(file).GetAvgSamplesAsync();
            var handover = Path.Combine(Path.GetTempPath(), $"handover-{Guid.NewGuid():N}.wav");
            WhisperWav.Write(handover, samples);
            try
            {
                await using var client = new WhisperWorkerClient(
                    new WhisperWorkerProcessLauncher(workerExe, Console.Error.WriteLine, CpuOnly()),
                    timings: fast with { IdleTimeout = TimeSpan.FromMinutes(1), ReadyTimeout = TimeSpan.FromSeconds(30) });
                await client.SelectModelAsync(new WhisperWorkerModel(realModel, FlashAttention: false));
                var load = await client.WarmUpAsync();
                Assert(load.Runtime == "cpu" && load.Gpu is null, $"load {load}");
                var viaWorker = await client.TranscribeAsync(handover, null, new(SingleSegment: false, MaxLastTextTokensZero: true, Threads: 4));
                Assert(viaWorker.Text.Length > 0 && viaWorker.SegmentCount > 0, "no text through the worker");

                await using var local = new LocalWhisperService();
                var loaded = await local.LoadAsync(new LocalWhisperLoadOptions(realModel, LocalWhisperBackend.Vulkan,
                    RuntimeOrder: [RuntimeLibrary.Cpu], UseFlashAttention: false, VerifyModelOnLoad: true));
                Assert(loaded.IsSuccess, $"in-process load: {loaded.Failure}");
                var inProcess = await local.TranscribeAsync(new LocalWhisperRequest(sample, null, 4, SingleSegment: false, MaxLastTextTokensZero: true));
                Assert(inProcess.IsSuccess, $"in-process: {inProcess.Failure}");
                Assert(inProcess.UnstrippedText == viaWorker.RawText, "the worker's text differs from the in-process text");
                Assert(inProcess.Text == viaWorker.Text && inProcess.SegmentCount == viaWorker.SegmentCount
                    && inProcess.DetectedLanguage == viaWorker.Language, "the worker's result differs from the in-process one");
                Console.WriteLine($"  ({viaWorker.SegmentCount} segments, {viaWorker.Text.Length} chars, identical)");
            }
            finally
            {
                File.Delete(handover);
            }
        });
    }
}

await CheckAsync("no fake worker loop or handler faulted", () =>
{
    foreach (var fault in FakeProcess.Faults)
    {
        Console.WriteLine($"  fake worker fault: {fault}");
    }
    return FakeProcess.Faults.IsEmpty
        ? Task.CompletedTask
        : throw new InvalidOperationException($"{FakeProcess.Faults.Count} fake worker task(s) faulted");
});

Console.WriteLine($"{checks - failures}/{checks} tests passed");
return failures == 0 ? 0 : 1;

// =========================================================================
// HELPERS
// =========================================================================

async Task CheckAsync(string name, Func<Task> body)
{
    checks++;
    try
    {
        await body().WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine($"PASS: {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL: {name}: {exception.GetType().Name}: {exception.Message}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task<T> ThrowsAsync<T>(Func<Task> body) where T : Exception
{
    try
    {
        await body();
    }
    catch (T expected)
    {
        return expected;
    }
    catch (Exception other)
    {
        throw new InvalidOperationException($"expected {typeof(T).Name}, got {other.GetType().Name}: {other.Message}", other);
    }
    throw new InvalidOperationException($"expected {typeof(T).Name}, nothing was thrown");
}

static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
{
    var deadline = Stopwatch.StartNew();
    while (!condition())
    {
        if (deadline.Elapsed > (timeout ?? TimeSpan.FromSeconds(5))) throw new TimeoutException($"timed out waiting for {what}");
        await Task.Delay(20);
    }
}

static Dictionary<string, string> CpuOnly() => new() { ["HW_WHISPER_WORKER_RUNTIMES"] = "Cpu,CpuNoAvx" };

static bool ProcessAlive(int pid)
{
    try
    {
        using var process = Process.GetProcessById(pid);
        return !process.HasExited;
    }
    catch (ArgumentException)
    {
        return false;
    }
}

static string? FindWorkerExe()
{
    var configured = Environment.GetEnvironmentVariable("HW_WHISPER_WORKER_EXE");
    if (!string.IsNullOrEmpty(configured)) return File.Exists(configured) ? configured : null;

    // This harness runs from .../HyperWhisper.WhisperWorker.Tests/bin/<Configuration>/net10.0/;
    // the worker builds to the same place under its own project folder.
    var name = OperatingSystem.IsWindows() ? "HyperWhisper.WhisperWorker.exe" : "HyperWhisper.WhisperWorker";
    var baseDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
    var tfm = baseDir.Name;
    var configuration = baseDir.Parent?.Name;
    var testsProject = baseDir.Parent?.Parent?.Parent;
    if (configuration is null || testsProject?.Parent is null) return null;
    var candidate = Path.Combine(testsProject.Parent.FullName, "HyperWhisper.WhisperWorker", "bin", configuration, tfm, name);
    return File.Exists(candidate) ? candidate : null;
}

/// <summary>Runs a WorkerHost in process over in-memory pipes.</summary>
internal sealed class WorkerPipe : IAsyncDisposable
{
    private readonly LineReader _input = new();
    private readonly LineWriter _output = new();

    private WorkerPipe(FakeWhisperService service, bool requestThreadFactory)
    {
        var host = new WorkerHost(service, _output, TextWriter.Null,
            [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx],
            requestThreadFactory, () => service.IsLoaded ? "cpu" : null);
        Exit = Task.Run(() => host.RunAsync(_input, 4242));
    }

    public Task<int> Exit { get; }

    public static WorkerPipe Start(FakeWhisperService service, bool requestThreadFactory) => new(service, requestThreadFactory);

    public Task SendAsync(WhisperWorkerCommand command) => SendLineAsync(WhisperWorkerProtocol.BuildCommand(command));

    public Task SendLineAsync(string line) => _input.Lines.Writer.WriteAsync(line).AsTask();

    public void CloseInput() => _input.Lines.Writer.TryComplete();

    public async Task<WhisperWorkerMessage?> ReadMessageAsync()
    {
        var line = await _output.Lines.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return WhisperWorkerProtocol.TryParseMessage(line, out var message) ? message : throw new InvalidOperationException($"not a message: {line}");
    }

    public async ValueTask DisposeAsync()
    {
        CloseInput();
        try { await Exit.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    private sealed class LineReader : TextReader
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

        public override async Task<string?> ReadLineAsync()
        {
            try { return await Lines.Reader.ReadAsync(); }
            catch (ChannelClosedException) { return null; }
        }
    }

    private sealed class LineWriter : TextWriter
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override Task WriteLineAsync(string? value)
        {
            Lines.Writer.TryWrite(value ?? string.Empty);
            return Task.CompletedTask;
        }

        public override Task FlushAsync() => Task.CompletedTask;
    }
}
