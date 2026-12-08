using HyperWhisper.LiveStreaming;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var tests = new (string Name, Func<Task> Run)[]
{
    ("mode router covers every shared-core provider", ModeRouterProviders),
    ("mode router rejects disabled unsupported and credentialless modes", ModeRouterFailures),
    ("normal stop completes audio and preserves provider final", NormalStopCommits),
    ("controller drives shared-core audio commit and final protocol", SharedCoreProtocol),
    ("controller forwards normalized audio levels safely", AudioLevelsForwardSafely),
    ("controller relays capture block peaks for the mic silence warning (#2411)", BlockPeaksRelaySafely),
    ("transient transport failure reconnects without stopping capture", TransientFailureReconnects),
    ("reconnect decisions match shared-conformance/live-reconnect-vectors.json", ReconnectVectors),
    ("OpenAI capture uses provider-required 24 kHz PCM", OpenAiSampleRate),
    ("capture chunks are copied before asynchronous consumption", AudioOwnership),
    ("external cancellation cancels rather than commits", ExternalCancellation),
    ("capture failures remain visible beside provider outcome", CaptureFailure),
    ("bounded audio backpressure fails closed", AudioBackpressure),
    ("a network failure is not reported as a full audio buffer", NetworkFailureBeatsFullBuffer),
    ("a chunk after the audio completed is not a full buffer", LateChunkAfterStop),
    ("a buffer that fills during a hanging connect reports the timeout", HangingConnectFillsBuffer),
    ("a full buffer after a working reconnect is still a full buffer", BufferFullAfterReconnect),
    ("a buffer that fills during the reconnect back-off reports the network failure", BackOffFillKeepsNetworkFailure),
    ("a user cancel during the reconnect back-off still cancels", BackOffUserCancel),
    ("synchronous capture callbacks do not deadlock start", SynchronousCaptureCallbacks),
    ("controller safely restarts after completed session", RestartAfterCompletion),
    ("immediate transcriber completion cannot run under state lock", ImmediateCompletion),
    ("throwing capture start rolls controller state back", ThrowingCaptureStart),
    ("unsupported provider rolls controller state back", UnsupportedProviderStart),
    ("completed session cancellation cannot stop a restarted session", OldCancellationIsolation),
    ("local modes route without cloud credentials", LocalModesRoute),
    ("ephemeral preview bounds deduplicates and clears content", EphemeralPreviewLifecycle),
    ("ephemeral preview isolates throwing presentation subscribers", EphemeralPreviewSubscriberIsolation),
};

var failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {error.Message}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed");
return failures == 0 ? 0 : 1;

// The reconnect state machine is the shared core's (hw_net::live::LiveReconnect);
// this replays its golden vectors through the same wrapper the controller and
// the Windows client call.
static Task ReconnectVectors()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "shared-conformance", "live-reconnect-vectors.json")))
        directory = directory.Parent;
    if (directory is null) throw new InvalidOperationException("shared-conformance/live-reconnect-vectors.json was not found above the test output");
    using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "shared-conformance", "live-reconnect-vectors.json")));
    var root = json.RootElement;

    var presets = new Dictionary<string, PortableLiveReconnectPreset>
    {
        ["macos"] = PortableLiveReconnectPreset.MacOS,
        ["windows"] = PortableLiveReconnectPreset.Windows,
        ["sharedDotnet"] = PortableLiveReconnectPreset.SharedDotnet,
    };
    foreach (var (name, preset) in presets)
    {
        var expected = root.GetProperty("policies").GetProperty(name);
        var actual = SharedCoreBridge.LiveReconnectPolicy(preset);
        static ulong? OptU64(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetUInt64();
        static uint? OptU32(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetUInt32();
        var want = new PortableLiveReconnectPolicy(
            expected.GetProperty("maxAttempts").GetUInt32(),
            expected.GetProperty("freshBudgetPerDrop").GetBoolean(),
            OptU64(expected.GetProperty("stableResetMs")),
            expected.GetProperty("retryFailedAttempt").GetBoolean(),
            expected.GetProperty("backoffBaseMs").GetUInt32(),
            expected.GetProperty("backoff").GetString() == "linear",
            OptU32(expected.GetProperty("maxReconnectsWithoutTranscript")));
        if (actual != want) throw new InvalidOperationException($"policy {name}: {actual} != {want}");
    }

    foreach (var row in root.GetProperty("closeVerdicts").EnumerateArray())
    {
        var code = row.GetProperty("code").GetInt32();
        var verdict = SharedCoreBridge.LiveCloseVerdict(code).ToString();
        var want = row.GetProperty("verdict").GetString()!;
        if (!string.Equals(verdict, want, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"close {code}: {verdict} != {want}");
    }

    var sequences = 0;
    foreach (var seq in root.GetProperty("sequences").EnumerateArray())
    {
        var seqName = seq.GetProperty("name").GetString();
        var policy = seq.GetProperty("policy").GetString()!;
        var runs = policy == "*" ? presets.Values.ToArray() : [presets[policy]];
        foreach (var preset in runs)
        {
            using var reconnect = new PortableLiveReconnect(preset);
            var index = 0;
            foreach (var step in seq.GetProperty("steps").EnumerateArray())
            {
                int? Opt(string key) => step.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
                var nowMs = step.TryGetProperty("nowMs", out var n) ? n.GetInt64() : 0;
                var ending = step.TryGetProperty("ending", out var e) && e.GetBoolean();
                string? got = step.GetProperty("event").GetString() switch
                {
                    "connected" => Do(() => reconnect.OnConnected(nowMs)),
                    "transcript" => Do(reconnect.OnTranscript),
                    "stop" => Do(reconnect.OnStop),
                    "drop" => reconnect.OnDrop(nowMs, Opt("closeCode"), Opt("upgradeStatus"), ending).Describe(),
                    "attemptFailed" => reconnect.OnAttemptFailed(Opt("upgradeStatus"), ending).Describe(),
                    var other => throw new InvalidOperationException($"{seqName}: unknown event {other}"),
                };
                var want = step.TryGetProperty("expect", out var x) ? x.GetString() : null;
                if (got != want)
                    throw new InvalidOperationException($"{seqName} [{preset}] step {index}: got '{got}', want '{want}'");
                index++;
            }
            var attempts = seq.GetProperty("attempts").GetUInt32();
            if (reconnect.Attempts != attempts)
                throw new InvalidOperationException($"{seqName} [{preset}] attempts {reconnect.Attempts} != {attempts}");
            sequences++;
        }
    }
    if (sequences == 0) throw new InvalidOperationException("no reconnect sequences ran");
    return Task.CompletedTask;

    static string? Do(Action action)
    {
        action();
        return null;
    }
}

static async Task ModeRouterProviders()
{
    var credentials = new FakeCredentials(new Dictionary<string, string>
    {
        ["DeepgramApiKey"] = "dg",
        ["ElevenLabsApiKey"] = "el",
        ["OpenAIApiKey"] = "oa",
        ["GrokApiKey"] = "xai",
        ["GeminiTranscribeApiKey"] = "AIza",
        ["LicenseKey"] = "license",
    });
    var router = new LiveStreamingModeRouter(credentials);
    var cases = new (string Stored, LiveTranscriptionProvider Expected, string Account, bool License)[]
    {
        ("deepgram", LiveTranscriptionProvider.Deepgram, "DeepgramApiKey", false),
        ("elevenLabs", LiveTranscriptionProvider.ElevenLabs, "ElevenLabsApiKey", false),
        ("openAI", LiveTranscriptionProvider.OpenAi, "OpenAIApiKey", false),
        ("xai", LiveTranscriptionProvider.Grok, "GrokApiKey", false),
        // Both spellings must resolve: SettingsViewModel persists "geminiTranscribe",
        // but the wire/settings history also carries the hyphenated catalog id.
        ("geminiTranscribe", LiveTranscriptionProvider.GeminiTranscribe, "GeminiTranscribeApiKey", false),
        ("gemini-transcribe", LiveTranscriptionProvider.GeminiTranscribe, "GeminiTranscribeApiKey", false),
        ("hyperwhisperCloud", LiveTranscriptionProvider.HyperWhisperCloud, "LicenseKey", true),
    };
    foreach (var value in cases)
    {
        var result = await router.ResolveAsync(new(
            "mode", true, value.Stored, DeviceId: " mic ", Language: " en ",
            Vocabulary: ["Ray", " codex ", "ray", "Rust<script>", "multi\n  word", "   "],
            Model: " model ", FastFormatting: true),
            ["HyperWhisper", "Codex"]);
        True(result.IsSuccess);
        Equal(value.Expected, result.Value!.Config.Provider);
        Equal("mic", result.Value.AudioDeviceId);
        Equal("en", result.Value.Config.Language);
        Equal("model", result.Value.Config.Model);
        // Global vocabulary first, then the mode's, through the shared core:
        // trimmed, angle brackets stripped, whitespace runs collapsed, empties
        // dropped, de-duplicated case-insensitively keeping first-seen casing.
        Equal(
            "HyperWhisper|Codex|Ray|Rustscript|multi word",
            string.Join('|', result.Value.Config.Vocabulary!));
        Equal(value.License ? "license" : null, result.Value.Config.LicenseKey);
        Equal(value.License ? null : credentials.Values[value.Account], result.Value.Config.ApiKey);
        True(result.Value.Config.FastFormatting);
    }

    // The cloud tier rides through the router untouched — it is a catalog entry
    // id, not a provider id, and the protocol turns it into the WS route. It has
    // to survive Normalize() (which trims) and must default to null, because null
    // is what every already-installed client sends and null means Deepgram.
    var tiered = await router.ResolveAsync(
        new("mode", true, "hyperwhisperCloud", DeviceId: "mic", Language: "en",
            CloudTier: " geminiTranscribe "),
        []);
    True(tiered.IsSuccess);
    Equal("geminiTranscribe", tiered.Value!.Config.CloudTier);
    var untiered = await router.ResolveAsync(
        new("mode", true, "hyperwhisperCloud", DeviceId: "mic", Language: "en"), []);
    True(untiered.IsSuccess);
    Equal(null, untiered.Value!.Config.CloudTier);

    // The 100-term cap is this router's own and must survive the move into the
    // shared core: 150 distinct terms in, 100 out, in submission order.
    var capped = await router.ResolveAsync(
        new("mode", true, "deepgram", DeviceId: "mic", Language: "en",
            Vocabulary: [.. Enumerable.Range(0, 150).Select(index => $"term{index}")]),
        ["first"]);
    True(capped.IsSuccess);
    Equal(100, capped.Value!.Config.Vocabulary!.Count);
    Equal("first", capped.Value.Config.Vocabulary[0]);
    Equal("term98", capped.Value.Config.Vocabulary[99]);
}

static async Task AudioLevelsForwardSafely()
{
    var capture = new FakeCapture();
    var controller = new LiveStreamingSessionController(capture, new CollectingTranscriber());
    var levels = new List<float>();
    controller.AudioLevelChanged += (_, _) => throw new InvalidOperationException("subscriber");
    controller.AudioLevelChanged += (_, level) => levels.Add(level);
    capture.EmitLevel(.5f);
    capture.EmitLevel(float.PositiveInfinity);
    capture.EmitLevel(4);
    Equal("0.5,0,1", string.Join(',', levels.Select(value => value.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    await controller.DisposeAsync();
    capture.EmitLevel(.25f);
    Equal(3, levels.Count);
}

static async Task BlockPeaksRelaySafely()
{
    var capture = new PeakCapture();
    var controller = new LiveStreamingSessionController(capture, new CollectingTranscriber());
    HyperWhisper.Platform.Abstractions.Audio.IAudioBlockPeakSource source = controller;
    var peaks = new List<double>();
    source.BlockPeakDbfs += (_, _) => throw new InvalidOperationException("subscriber");
    source.BlockPeakDbfs += (_, peak) => peaks.Add(peak);
    capture.EmitPeak(-72.5);
    capture.EmitPeak(double.NegativeInfinity);
    Equal(2, peaks.Count);
    Equal(-72.5, peaks[0]);
    Equal(true, double.IsNegativeInfinity(peaks[1]));
    await controller.DisposeAsync();
    capture.EmitPeak(-10);
    Equal(2, peaks.Count);

    // A capture that reports no peaks leaves the relay silent rather than failing.
    await using var plain = new LiveStreamingSessionController(new FakeCapture(), new CollectingTranscriber());
    plain.BlockPeakDbfs += (_, peak) => peaks.Add(peak);
    Equal(2, peaks.Count);
}

static async Task TransientFailureReconnects()
{
    var capture = new FakeCapture();
    var transcriber = new ReconnectOnceTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    var states = new List<LiveStreamingConnectionState>();
    var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    controller.ConnectionStateChanged += (_, state) =>
    {
        states.Add(state);
        if (state == LiveStreamingConnectionState.Reconnecting) reconnecting.TrySetResult();
    };
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(2));
    True(capture.IsCapturing);
    capture.Emit([9, 0]);
    var outcome = await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    True(outcome.IsSuccess);
    Equal(2, transcriber.Calls);
    True(states.Contains(LiveStreamingConnectionState.Reconnecting));
    Equal(LiveStreamingConnectionState.Connected, states.Last());
}

static async Task ModeRouterFailures()
{
    var router = new LiveStreamingModeRouter(
        new FakeCredentials(new Dictionary<string, string>()));
    var disabled = await router.ResolveAsync(new("m", false, "deepgram"));
    Equal("streaming_disabled", disabled.Error!.Code);
    var unknown = await router.ResolveAsync(new("m", true, "somewhere"));
    Equal("streaming_provider_unsupported", unknown.Error!.Code);
    var missing = await router.ResolveAsync(new("m", true, "openAI"));
    Equal("streaming_credential_missing", missing.Error!.Code);
    var deviceFallback = await router.ResolveAsync(new(
        "m", true, "hyperwhisperCloud", ClientDeviceId: "device-1"));
    True(deviceFallback.IsSuccess);
    Equal("device-1", deviceFallback.Value!.Config.DeviceId);
}

static async Task LocalModesRoute()
{
    var router = new LiveStreamingModeRouter(new FakeCredentials(new Dictionary<string, string>()));
    var parakeet = await router.ResolveAsync(new(
        "p", true, "parakeetLocal", Model: "parakeet-v3", Language: "en"));
    True(parakeet.IsSuccess);
    Equal(LiveTranscriptionProvider.ParakeetLocal, parakeet.Value!.Config.Provider);
    Equal("parakeet-v3", parakeet.Value.Config.Model);
    var nemotron = await router.ResolveAsync(new(
        "n", true, "nemotron_local", Model: "nemotron-3.5-ml-560ms"));
    True(nemotron.IsSuccess);
    Equal(LiveTranscriptionProvider.NemotronLocal, nemotron.Value!.Config.Provider);
    Equal(16000, LiveCloudTranscriptionService.GetRequiredSampleRate(nemotron.Value.Config.Provider));
    var missing = await router.ResolveAsync(new("p", true, "parakeetLocal"));
    Equal("streaming_local_model_missing", missing.Error!.Code);
}

static Task EphemeralPreviewLifecycle()
{
    var preview = new EphemeralLiveTranscriptPreview();
    preview.Begin();
    preview.OnTranscript(new("one two", false));
    Equal("one two", preview.Snapshot.DisplayText);
    preview.OnTranscript(new("one two three", false));
    Equal("one two three", preview.Snapshot.DisplayText);
    preview.OnTranscript(new("one two", true));
    Equal("one two", preview.Snapshot.CommittedText);
    preview.OnTranscript(new("two three", true));
    Equal("one two three", preview.Snapshot.CommittedText);
    preview.OnTranscript(new(new string('x', EphemeralLiveTranscriptPreview.MaximumDisplayCharacters + 100), false));
    True(preview.Snapshot.DisplayText.Length <= EphemeralLiveTranscriptPreview.MaximumDisplayCharacters);
    preview.Complete();
    False(preview.Snapshot.IsActive);
    Equal("", preview.Snapshot.DisplayText);
    preview.Begin();
    preview.OnTranscript(new("private interim", false));
    preview.Cancel();
    Equal("", preview.Snapshot.PartialText);
    return Task.CompletedTask;
}

static Task EphemeralPreviewSubscriberIsolation()
{
    var preview = new EphemeralLiveTranscriptPreview();
    var observed = 0;
    preview.Changed += (_, _) => throw new InvalidOperationException("presentation");
    preview.Changed += (_, _) => observed++;
    preview.Begin();
    preview.OnTranscript(new("content", false));
    preview.Cancel();
    Equal(3, observed);
    return Task.CompletedTask;
}

static async Task NormalStopCommits()
{
    using var capture = new FakeCapture();
    var transcriber = new CollectingTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    capture.Emit([1, 0, 2, 0]);
    var result = await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    True(result.IsSuccess);
    Equal("final transcript", result.Transcription.Transcript);
    True(transcriber.AudioCompleted);
    False(transcriber.WasCancelled);
    Equal(1, transcriber.Chunks.Count);
    Equal(1, capture.StopCalls);
}

static async Task OpenAiSampleRate()
{
    using var capture = new FakeCapture();
    await using var controller = new LiveStreamingSessionController(capture, new CollectingTranscriber());
    True(controller.Start(Request(LiveTranscriptionProvider.OpenAi)).IsSuccess);
    Equal(24000, capture.Options!.SampleRate);
    Equal(16, capture.Options.BitsPerSample);
    Equal(1, capture.Options.ChannelCount);
    await controller.StopAsync();
}

static async Task SharedCoreProtocol()
{
    using var capture = new FakeCapture();
    var socket = new CommitGateWebSocket();
    var sharedCore = new LiveCloudTranscriptionService(new SingleSocketFactory(socket));
    await using var controller = new LiveStreamingSessionController(
        capture, new SharedCoreLiveCloudTranscriber(sharedCore));
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    capture.Emit([1, 0, 2, 0]);
    var result = await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    True(result.IsSuccess);
    Equal("verified final", result.Transcription.Transcript);
    True(socket.Sent.Any(value => value.Type == WebSocketMessageType.Binary && value.Data.SequenceEqual(new byte[] { 1, 0, 2, 0 })));
    True(socket.Sent.Any(value => value.Type == WebSocketMessageType.Text && Encoding.UTF8.GetString(value.Data).Contains("CloseStream", StringComparison.Ordinal)));
    Equal("api.deepgram.com", socket.Options!.Uri.Host);
}

static async Task AudioOwnership()
{
    using var capture = new FakeCapture();
    var transcriber = new CollectingTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.ElevenLabs)).IsSuccess);
    byte[] bytes = [4, 0, 8, 0];
    capture.Emit(bytes);
    bytes[0] = 99;
    await controller.StopAsync();
    Equal((byte)4, transcriber.Chunks.Single()[0]);
}

static async Task ExternalCancellation()
{
    using var capture = new FakeCapture();
    var transcriber = new CollectingTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    using var cancellation = new CancellationTokenSource();
    True(controller.Start(Request(LiveTranscriptionProvider.Grok), cancellation.Token).IsSuccess);
    cancellation.Cancel();
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    Equal(LiveTranscriptionFailureCode.Cancelled, result.Transcription.Failure!.Code);
    True(transcriber.WasCancelled);
}

static async Task CaptureFailure()
{
    using var capture = new FakeCapture();
    await using var controller = new LiveStreamingSessionController(capture, new CollectingTranscriber());
    True(controller.Start(Request(LiveTranscriptionProvider.HyperWhisperCloud)).IsSuccess);
    capture.Fail(new PlatformError("microphone_disconnected", "The microphone was disconnected."));
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    Equal("microphone_disconnected", result.CaptureFailure!.Code);
    False(result.IsSuccess);
}

static async Task AudioBackpressure()
{
    using var capture = new FakeCapture();
    var transcriber = new BlockingTranscriber { ReadsFirstChunk = true };
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    capture.Emit([1, 0]);
    await transcriber.FirstChunkRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
    for (var i = 0; i < 140; i++) capture.Emit([1, 0]);
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    Equal("streaming_audio_buffer_full", result.CaptureFailure!.Code);
    Equal(LiveTranscriptionFailureCode.Cancelled, result.Transcription.Failure!.Code);
}

// #1253: the transport ends with a Network failure while capture keeps running, so
// nothing drains the channel and it fills before the worker stops capture.
static async Task NetworkFailureBeatsFullBuffer()
{
    using var capture = new FakeCapture();
    await using var controller = new LiveStreamingSessionController(capture, new NetworkFailureTranscriber());
    controller.ConnectionStateChanged += (_, state) =>
    {
        if (state == LiveStreamingConnectionState.Error)
            for (var i = 0; i < 140; i++) capture.Emit([1, 0]);
    };
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    var result = await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    Equal<string?>(null, result.CaptureFailure?.Code);
    Equal(LiveTranscriptionFailureCode.Network, result.Transcription.Failure!.Code);
    Equal("connection lost", result.Transcription.Failure.Message);
}

// #1253 black-hole repro: connect hangs, so no attempt reads audio and capture fills
// the buffer before the 15 s connect timeout can fire.
static async Task HangingConnectFillsBuffer()
{
    using var capture = new FakeCapture();
    await using var controller = new LiveStreamingSessionController(capture, new BlockingTranscriber());
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    for (var i = 0; i < 140; i++) capture.Emit([1, 0]);
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    Equal<string?>(null, result.CaptureFailure?.Code);
    Equal(LiveTranscriptionFailureCode.Timeout, result.Transcription.Failure!.Code);
    Equal("The streaming connection timed out.", result.Transcription.Failure.Message);
}

// Attempt 1 fails with Network; attempt 2 reads audio, then falls behind. The old
// network failure must not relabel that genuine full buffer.
static async Task BufferFullAfterReconnect()
{
    using var capture = new FakeCapture();
    var transcriber = new NetworkThenBlockingTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    await transcriber.SecondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(2));
    capture.Emit([1, 0]);
    await transcriber.Blocking.FirstChunkRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
    for (var i = 0; i < 140; i++) capture.Emit([1, 0]);
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    Equal("streaming_audio_buffer_full", result.CaptureFailure!.Code);
    Equal(LiveTranscriptionFailureCode.Cancelled, result.Transcription.Failure!.Code);
}

// #1253: attempt 1 fails with a reconnectable Network failure and the buffer fills
// during the back-off delay. The controller's own cancel must not escape as a
// cancelled completion; the outcome reports the Network failure.
static async Task BackOffFillKeepsNetworkFailure()
{
    using var capture = new FakeCapture();
    var transcriber = new ReconnectOnceTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    controller.ConnectionStateChanged += (_, state) =>
    {
        if (state == LiveStreamingConnectionState.Reconnecting) reconnecting.TrySetResult();
    };
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(2));
    for (var i = 0; i < 140; i++) capture.Emit([1, 0]);
    var result = await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
    Equal(1, transcriber.Calls);
    Equal<string?>(null, result.CaptureFailure?.Code);
    Equal(LiveTranscriptionFailureCode.Network, result.Transcription.Failure!.Code);
    Equal("temporary", result.Transcription.Failure.Message);
}

// A user cancel during the back-off keeps its behaviour: the completion is cancelled.
static async Task BackOffUserCancel()
{
    using var capture = new FakeCapture();
    var transcriber = new ReconnectOnceTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    controller.ConnectionStateChanged += (_, state) =>
    {
        if (state == LiveStreamingConnectionState.Reconnecting) reconnecting.TrySetResult();
    };
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var cancelled = false;
    try { await controller.CancelAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
    catch (OperationCanceledException) { cancelled = true; }
    True(cancelled);
    True(controller.Completion!.IsCanceled);
    Equal(1, transcriber.Calls);
}

static async Task LateChunkAfterStop()
{
    using var capture = new FakeCapture();
    var transcriber = new GatedTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    capture.Emit([1, 0]);
    var stop = controller.StopAsync();
    await transcriber.Drained.Task.WaitAsync(TimeSpan.FromSeconds(2));
    capture.Emit([2, 0]);
    transcriber.Release.TrySetResult();
    var result = await stop.WaitAsync(TimeSpan.FromSeconds(2));
    Equal<string?>(null, result.CaptureFailure?.Code);
    True(result.IsSuccess);
}

static async Task SynchronousCaptureCallbacks()
{
    using var capture = new FakeCapture { EmitAndStopDuringStart = true };
    var transcriber = new CollectingTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    True(result.IsSuccess);
    Equal((byte)7, transcriber.Chunks.Single()[0]);
}

static async Task RestartAfterCompletion()
{
    using var capture = new FakeCapture();
    var transcriber = new CollectingTranscriber();
    await using var controller = new LiveStreamingSessionController(capture, transcriber);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    capture.Emit([1, 0]);
    await controller.StopAsync();
    True(controller.Start(Request(LiveTranscriptionProvider.ElevenLabs)).IsSuccess);
    capture.Emit([2, 0]);
    var second = await controller.StopAsync();
    True(second.IsSuccess);
    Equal(2, transcriber.Chunks.Count);
}

static async Task ImmediateCompletion()
{
    using var capture = new FakeCapture { StopWaitsForCallback = true };
    await using var controller = new LiveStreamingSessionController(capture, new ImmediateTranscriber());
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    var result = await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
    True(result.IsSuccess);
    False(controller.IsRunning);
}

static async Task ThrowingCaptureStart()
{
    using var capture = new ThrowingCapture();
    await using var controller = new LiveStreamingSessionController(capture, new ImmediateTranscriber());
    var result = controller.Start(Request(LiveTranscriptionProvider.Deepgram));
    Equal("streaming_capture_start_failed", result.Error!.Code);
    False(controller.IsRunning);
    Equal<Task<LiveStreamingSessionOutcome>?>(null, controller.Completion);
}

static async Task UnsupportedProviderStart()
{
    using var capture = new FakeCapture();
    await using var controller = new LiveStreamingSessionController(capture, new ImmediateTranscriber());
    var invalid = controller.Start(Request((LiveTranscriptionProvider)999));
    Equal("streaming_provider_unsupported", invalid.Error!.Code);
    False(controller.IsRunning);
    Equal<Task<LiveStreamingSessionOutcome>?>(null, controller.Completion);
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram)).IsSuccess);
    await controller.Completion!.WaitAsync(TimeSpan.FromSeconds(2));
}

static async Task OldCancellationIsolation()
{
    using var capture = new FakeCapture();
    await using var controller = new LiveStreamingSessionController(capture, new CollectingTranscriber());
    using var oldCancellation = new CancellationTokenSource();
    True(controller.Start(Request(LiveTranscriptionProvider.Deepgram), oldCancellation.Token).IsSuccess);
    capture.Emit([1, 0]);
    await controller.StopAsync();
    True(controller.Start(Request(LiveTranscriptionProvider.ElevenLabs)).IsSuccess);
    oldCancellation.Cancel();
    True(controller.IsRunning);
    capture.Emit([2, 0]);
    True((await controller.StopAsync()).IsSuccess);
}

static LiveStreamingSessionRequest Request(LiveTranscriptionProvider provider) =>
    new(new LiveTranscriptionConfig(provider, ApiKey: "secret", LicenseKey: "license"), "mic");

static void True(bool value)
{
    if (!value) throw new InvalidOperationException("Expected true.");
}

static void False(bool value) => True(!value);

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, received {actual}.");
}

sealed class FakeCredentials(IReadOnlyDictionary<string, string> values) : ILiveStreamingCredentialSource
{
    public IReadOnlyDictionary<string, string> Values { get; } = values;
    public Task<string?> GetCredentialAsync(string account, CancellationToken cancellationToken = default) =>
        Task.FromResult(Values.TryGetValue(account, out var value) ? value : null);
}

sealed class PeakCapture : IStreamingAudioCapture, HyperWhisper.Platform.Abstractions.Audio.IAudioBlockPeakSource
{
    public event EventHandler<ReadOnlyMemory<byte>>? AudioChunkAvailable { add { } remove { } }
    public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
    public event EventHandler<PlatformError?>? CaptureStopped { add { } remove { } }
    public event EventHandler<double>? BlockPeakDbfs;
    public bool IsCapturing => false;
    public TimeSpan Duration => TimeSpan.Zero;
    public PlatformResult Start(AudioRecordingOptions options) => PlatformResult.Success();
    public void Stop() { }
    public void EmitPeak(double peak) => BlockPeakDbfs?.Invoke(this, peak);
    public void Dispose() { }
}

sealed class FakeCapture : IStreamingAudioCapture
{
    public event EventHandler<ReadOnlyMemory<byte>>? AudioChunkAvailable;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<PlatformError?>? CaptureStopped;
    public bool IsCapturing { get; private set; }
    public TimeSpan Duration { get; private set; }
    public AudioRecordingOptions? Options { get; private set; }
    public int StopCalls { get; private set; }
    public bool EmitAndStopDuringStart { get; init; }
    public bool StopWaitsForCallback { get; init; }

    public PlatformResult Start(AudioRecordingOptions options)
    {
        Options = options;
        IsCapturing = true;
        if (EmitAndStopDuringStart)
        {
            Emit([7, 0]);
            Stop();
        }
        return PlatformResult.Success();
    }

    public void Emit(byte[] value)
    {
        Duration += TimeSpan.FromMilliseconds(10);
        AudioChunkAvailable?.Invoke(this, value);
        AudioLevelChanged?.Invoke(this, 0.5f);
    }

    public void EmitLevel(float value) => AudioLevelChanged?.Invoke(this, value);

    public void Fail(PlatformError error)
    {
        IsCapturing = false;
        CaptureStopped?.Invoke(this, error);
    }

    public void Stop()
    {
        if (!IsCapturing) return;
        StopCalls++;
        IsCapturing = false;
        if (StopWaitsForCallback)
        {
            var callback = Task.Run(() => CaptureStopped?.Invoke(this, null));
            if (!callback.Wait(TimeSpan.FromSeconds(1)))
                throw new InvalidOperationException("Capture callback was blocked by the controller state lock.");
        }
        else CaptureStopped?.Invoke(this, null);
    }

    public void Dispose() => Stop();
}

sealed class ReconnectOnceTranscriber : ILiveCloudTranscriber
{
    public int Calls { get; private set; }
    public async Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        if (Calls == 1)
            return new(null, new LiveTranscriptionFailure(
                LiveTranscriptionFailureCode.Network, "temporary", config.Provider), 0, 0);
        var chunks = 0;
        await foreach (var _ in audio.WithCancellation(cancellationToken)) chunks++;
        return new("reconnected final", null, chunks, 1);
    }
}

sealed class CollectingTranscriber : ILiveCloudTranscriber
{
    public List<byte[]> Chunks { get; } = [];
    public bool AudioCompleted { get; private set; }
    public bool WasCancelled { get; private set; }

    public async Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await foreach (var chunk in audio.WithCancellation(cancellationToken))
                Chunks.Add(chunk.ToArray());
            AudioCompleted = true;
            return new("final transcript", null, Chunks.Count, 1);
        }
        catch (OperationCanceledException)
        {
            WasCancelled = true;
            return new(null, new LiveTranscriptionFailure(
                LiveTranscriptionFailureCode.Cancelled, "cancelled", config.Provider), Chunks.Count, 0);
        }
    }
}

// Waits on its token like a hanging connect; with ReadsFirstChunk it is a transport
// that read audio and then fell behind.
sealed class BlockingTranscriber : ILiveCloudTranscriber
{
    public bool ReadsFirstChunk { get; init; }
    public TaskCompletionSource FirstChunkRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (ReadsFirstChunk)
            {
                await using var reader = audio.GetAsyncEnumerator(cancellationToken);
                await reader.MoveNextAsync();
                FirstChunkRead.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable");
        }
        catch (OperationCanceledException)
        {
            return new(null, new LiveTranscriptionFailure(
                LiveTranscriptionFailureCode.Cancelled, "cancelled", config.Provider), 0, 0);
        }
    }
}

sealed class NetworkFailureTranscriber : ILiveCloudTranscriber
{
    public Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new LiveTranscriptionResult(null, new LiveTranscriptionFailure(
            LiveTranscriptionFailureCode.Network, "connection lost", config.Provider, IsTerminal: true), 0, 0));
}

sealed class NetworkThenBlockingTranscriber : ILiveCloudTranscriber
{
    private int _calls;
    public BlockingTranscriber Blocking { get; } = new() { ReadsFirstChunk = true };
    public TaskCompletionSource SecondAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default)
    {
        if (++_calls == 1)
            return Task.FromResult(new LiveTranscriptionResult(null, new LiveTranscriptionFailure(
                LiveTranscriptionFailureCode.Network, "connection lost", config.Provider), 0, 0));
        SecondAttempt.TrySetResult();
        return Blocking.TranscribeAsync(config, audio, cancellationToken);
    }
}

sealed class GatedTranscriber : ILiveCloudTranscriber
{
    public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default)
    {
        var chunks = 0;
        await foreach (var _ in audio) chunks++;
        Drained.TrySetResult();
        await Release.Task;
        return new("gated final", null, chunks, 1);
    }
}

sealed class ImmediateTranscriber : ILiveCloudTranscriber
{
    public Task<LiveTranscriptionResult> TranscribeAsync(
        LiveTranscriptionConfig config,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new LiveTranscriptionResult("immediate final", null, 0, 1));
}

sealed class ThrowingCapture : IStreamingAudioCapture
{
    public event EventHandler<ReadOnlyMemory<byte>>? AudioChunkAvailable { add { } remove { } }
    public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
    public event EventHandler<PlatformError?>? CaptureStopped { add { } remove { } }
    public bool IsCapturing => false;
    public TimeSpan Duration => TimeSpan.Zero;
    public PlatformResult Start(AudioRecordingOptions options) =>
        throw new IOException("simulated capture adapter failure");
    public void Stop() { }
    public void Dispose() { }
}

sealed class SingleSocketFactory(CommitGateWebSocket socket) : IStreamingWebSocketFactory
{
    public IStreamingWebSocket Create() => socket;
}

sealed class CommitGateWebSocket : IStreamingWebSocket
{
    private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _receiveIndex;
    public StreamingWebSocketConnectOptions? Options { get; private set; }
    public List<(byte[] Data, WebSocketMessageType Type)> Sent { get; } = [];

    public Task ConnectAsync(StreamingWebSocketConnectOptions options, CancellationToken cancellationToken)
    {
        Options = options;
        return Task.CompletedTask;
    }

    public Task SendAsync(ReadOnlyMemory<byte> data, WebSocketMessageType messageType, CancellationToken cancellationToken)
    {
        var owned = data.ToArray();
        Sent.Add((owned, messageType));
        if (messageType == WebSocketMessageType.Text &&
            Encoding.UTF8.GetString(owned).Contains("CloseStream", StringComparison.Ordinal))
            _committed.TrySetResult();
        return Task.CompletedTask;
    }

    public async Task<StreamingWebSocketFrame> ReceiveAsync(CancellationToken cancellationToken)
    {
        await _committed.Task.WaitAsync(cancellationToken);
        return Interlocked.Increment(ref _receiveIndex) == 1
            ? new StreamingWebSocketFrame(
                Encoding.UTF8.GetBytes("{\"type\":\"Results\",\"is_final\":true,\"channel\":{\"alternatives\":[{\"transcript\":\"verified final\"}]}}"),
                WebSocketMessageType.Text)
            : new StreamingWebSocketFrame([], WebSocketMessageType.Close,
                CloseStatus: WebSocketCloseStatus.NormalClosure);
    }

    public Task CloseAsync(WebSocketCloseStatus status, CancellationToken cancellationToken) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
