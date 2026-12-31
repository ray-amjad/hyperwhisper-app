using System.Security.Cryptography;
using HyperWhisper.LocalPostProcessing;
using HyperWhisper.SharedCore;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("prompt protocol matches Windows markers", PromptProtocol),
    ("completion wrappers are normalized", CompletionWrappers),
    ("prompt leakage is rejected", PromptLeakage),
    ("post-processing applies fake completion", AppliesCompletion),
    ("post-processing preserves transcript on failure", PreservesTranscript),
    ("marker debris keeps the transcript (#2559)", MarkerDebrisKeepsTranscript),
    ("Gemma 4 prompt uses its turn format (#2559)", Gemma4PromptFormat),
    ("cancellation is structured", CancellationIsStructured),
    ("prompt budget boundary", PromptBudget),
    ("ARM64 inference uses every core (#2559)", Arm64UsesEveryCore),
    ("model store downloads and validates atomically", ModelDownload),
    ("model checksum mismatch is rejected", ModelChecksumMismatch),
    ("model download cancellation is structured", ModelDownloadCancellation),
    ("model path traversal is rejected", ModelPathTraversal),
    ("packaged runtime resolver fails closed", RuntimeResolver),
    ("a changed backend still runs after a prewarm loaded another", ChangedBackendAfterPrewarm),
    ("prewarm and unload reach the engine, and a missing model is no error", PrewarmAndUnload),
};
if (Environment.GetEnvironmentVariable("HYPERWHISPER_TEST_GGUF") is { Length: > 0 })
{
    tests.Add(("actual GGUF inference", ActualGgufInference));
    tests.Add(("actual GGUF prewarm, answer, unload and answer again", ActualGgufPrewarm));
    tests.Add(("turn close on a prefill batch boundary still answers (#2559)", TurnCloseOnBatchBoundary));
}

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
Console.WriteLine($"{tests.Count - failures}/{tests.Count} tests passed");
return failures == 0 ? 0 : 1;

static Task PromptProtocol()
{
    Equal("context\n\n--TRANSCRIPT--\nhello\n--ENDTRANSCRIPT--",
        LocalPostProcessingProtocol.BuildUserMessage("context", "hello"));
    return Task.CompletedTask;
}

static Task CompletionWrappers()
{
    var wrapped = SharedCoreBridge.EvaluateLocalCompletion(
        "raw", "preamble <<CLEANED>>\nHello, world.\n<<END>> ignored");
    True(wrapped.Accepted);
    Equal("Hello, world.", wrapped.Text);
    var plain = SharedCoreBridge.EvaluateLocalCompletion("raw", "Plain text<<END>>");
    True(plain.Accepted);
    Equal("Plain text", plain.Text);
    return Task.CompletedTask;
}

static Task PromptLeakage()
{
    foreach (var content in new[] {
        "<<CLEANED>><SYSTEM_INFO>sample</SYSTEM_INFO><<END>>",
        "<screen_context>sample</screen_context>", "--TRANSCRIPT--raw--ENDTRANSCRIPT--", "   " })
    {
        var result = SharedCoreBridge.EvaluateLocalCompletion("raw", content);
        False(result.Accepted);
        Equal("raw", result.Text);
    }
    return Task.CompletedTask;
}

static async Task AppliesCompletion()
{
    var model = await TemporaryModel();
    await using var service = new LocalPostProcessingService(
        new FakeEngine(LocalLlmGenerationResult.Success(
            "<<CLEANED>>Hello, Ray.<<END>>", "fake/cpu")));
    var result = await service.ProcessAsync(new(
        model, LocalLlmBackend.Cpu, "system", "context", "hello ray"));
    True(result.IsSuccess);
    Equal("Hello, Ray.", result.Text);
    Equal("fake/cpu", result.Runtime);
    File.Delete(model);
}

static async Task MarkerDebrisKeepsTranscript()
{
    var model = await TemporaryModel();
    await using var service = new LocalPostProcessingService(
        new FakeEngine(LocalLlmGenerationResult.Success("<<", "fake/cpu")));
    var result = await service.ProcessAsync(new(
        model, LocalLlmBackend.Cpu, "system", "context", "um so the quick brown fox"));
    True(!result.IsSuccess);
    Equal("um so the quick brown fox", result.Text);
    Equal(LocalPostProcessingErrorCode.RejectedResponse, result.Failure!.Code);
    File.Delete(model);

    True(SharedCoreBridge.EvaluateLocalCompletion("question mark", "?").Accepted);
    True(SharedCoreBridge.EvaluateLocalCompletion("thumbs up", "\U0001F44D").Accepted);
    False(SharedCoreBridge.EvaluateLocalCompletion("thumbs up", "<< </>").Accepted);
}

static Task Gemma4PromptFormat()
{
    True(LocalLlmPromptFormatter.IsGemma4Template("{{- '<|turn>system\\n' -}}{{- '<turn|>\\n' -}}"));
    True(!LocalLlmPromptFormatter.IsGemma4Template("<start_of_turn>user\n{{ content }}<end_of_turn>"));
    Equal("<|turn>system\nRULES<turn|>\n<|turn>user\nhi<turn|>\n<|turn>model\n",
        LocalLlmPromptFormatter.FormatGemma4(" RULES\n", "hi\n"));
    Equal("<turn|>", LocalLlmPromptFormatter.Gemma4AntiPrompts[0]);
    True(!LocalLlmPromptFormatter.Gemma4AntiPrompts.Contains("</s>"));
    return Task.CompletedTask;
}

static async Task PreservesTranscript()
{
    var model = await TemporaryModel();
    await using var service = new LocalPostProcessingService(
        new FakeEngine(LocalLlmGenerationResult.Failed(
            LocalPostProcessingErrorCode.ModelLoadFailed, "failed")));
    var result = await service.ProcessAsync(new(
        model, LocalLlmBackend.Vulkan, "system", "", "original"));
    False(result.IsSuccess);
    Equal("original", result.Text);
    Equal(LocalPostProcessingErrorCode.ModelLoadFailed, result.Failure!.Code);
    File.Delete(model);
}

static async Task CancellationIsStructured()
{
    var model = await TemporaryModel();
    await using var service = new LocalPostProcessingService(new CancellingEngine());
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var result = await service.ProcessAsync(new(
        model, LocalLlmBackend.Cpu, "system", "", "original"), cancellation.Token);
    Equal(LocalPostProcessingErrorCode.Cancelled, result.Failure!.Code);
    File.Delete(model);
}

static Task PromptBudget()
{
    LLamaSharpLocalLlmEngine.EnsurePromptFits(1, 7_679);
    Throws<ArgumentOutOfRangeException>(() =>
        LLamaSharpLocalLlmEngine.EnsurePromptFits(1, 7_680));
    return Task.CompletedTask;
}

static async Task ModelDownload()
{
    var directory = Path.Combine(Path.GetTempPath(), $"hw-llm-{Guid.NewGuid():N}");
    var bytes = FakeGguf(64);
    var hash = Convert.ToHexString(SHA256.HashData(bytes));
    var model = new LocalLlmModelDescriptor(
        "fake", "fake.gguf", new Uri("https://example.invalid/fake.gguf"), bytes.Length, hash);
    var store = new LocalLlmModelStore(directory, new ByteSource(bytes));
    var downloaded = await store.DownloadAsync(model);
    True(downloaded.IsSuccess);
    Equal(store.GetModelPath(model), downloaded.ModelPath);
    var validated = await store.ValidateAsync(model);
    True(validated.IsValid);
    if (!OperatingSystem.IsWindows())
    {
        Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(store.GetModelPath(model)));
    }
    Directory.Delete(directory, recursive: true);
}

static async Task ModelChecksumMismatch()
{
    var directory = Path.Combine(Path.GetTempPath(), $"hw-llm-{Guid.NewGuid():N}");
    var bytes = FakeGguf(64);
    var model = new LocalLlmModelDescriptor(
        "fake", "fake.gguf", new Uri("https://example.invalid/fake.gguf"), bytes.Length,
        new string('0', 64));
    var store = new LocalLlmModelStore(directory, new ByteSource(bytes));
    var result = await store.DownloadAsync(model);
    False(result.IsSuccess);
    Equal(LocalPostProcessingErrorCode.ModelInvalid, result.Failure!.Code);
    False(File.Exists(store.GetModelPath(model)));
    Directory.Delete(directory, recursive: true);
}

static async Task ModelDownloadCancellation()
{
    var directory = Path.Combine(Path.GetTempPath(), $"hw-llm-{Guid.NewGuid():N}");
    var model = new LocalLlmModelDescriptor(
        "fake", "fake.gguf", new Uri("https://example.invalid/fake.gguf"), 8);
    var store = new LocalLlmModelStore(directory, new CancelledSource());
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var result = await store.DownloadAsync(model, cancellationToken: cancellation.Token);
    False(result.IsSuccess);
    Equal(LocalPostProcessingErrorCode.Cancelled, result.Failure!.Code);
    Directory.Delete(directory, recursive: true);
}

static Task ModelPathTraversal()
{
    var model = new LocalLlmModelDescriptor(
        "bad", "../bad.gguf", new Uri("https://example.invalid/bad"), 8);
    var store = new LocalLlmModelStore(Path.GetTempPath(), new ByteSource(FakeGguf(8)));
    Throws<ArgumentException>(() => store.GetModelPath(model));
    return Task.CompletedTask;
}

static Task RuntimeResolver()
{
    var empty = Path.Combine(Path.GetTempPath(), $"hw-runtimes-{Guid.NewGuid():N}");
    Directory.CreateDirectory(empty);
    False(PackagedLlamaRuntime.IsAvailable(LocalLlmBackend.Cpu, empty));
    False(PackagedLlamaRuntime.IsAvailable(LocalLlmBackend.Vulkan, empty));
    False(PackagedLlamaRuntime.IsAvailable(LocalLlmBackend.Cuda, empty));
    Directory.Delete(empty);
    True(PackagedLlamaRuntime.IsAvailable(LocalLlmBackend.Cpu));
    return Task.CompletedTask;
}

static async Task ActualGgufInference()
{
    var path = Environment.GetEnvironmentVariable("HYPERWHISPER_TEST_GGUF")!;
    await using var engine = new LLamaSharpLocalLlmEngine();
    var backend = Enum.TryParse<LocalLlmBackend>(
        Environment.GetEnvironmentVariable("HYPERWHISPER_TEST_BACKEND"),
        ignoreCase: true,
        out var selected) ? selected : LocalLlmBackend.Cpu;
    var result = await engine.GenerateAsync(new(
        path,
        backend,
        "Continue the story briefly.",
        "Once upon a time",
        AllowCpuFallback: true,
        Timeout: TimeSpan.FromSeconds(30),
        MaxOutputTokens: 16));
    if (!result.IsSuccess)
    {
        throw new InvalidOperationException(
            $"Actual inference failed: {result.Failure?.Code} {result.Failure?.Message}");
    }
    True(result.Completion!.Length > 0);
    True(result.Runtime!.Contains(backend.ToString(), StringComparison.OrdinalIgnoreCase));
    if (Environment.GetEnvironmentVariable("HYPERWHISPER_EXPECT_FALLBACK") == "1")
    {
        True(result.Runtime.Contains("cpu-fallback", StringComparison.Ordinal));
    }

    var incompatibleBackend = backend == LocalLlmBackend.Cpu
        ? LocalLlmBackend.Vulkan
        : LocalLlmBackend.Cpu;
    var incompatible = await engine.GenerateAsync(new(
        path, incompatibleBackend, "system", "message", true, TimeSpan.FromSeconds(1)));
    Equal(LocalPostProcessingErrorCode.RuntimeUnavailable, incompatible.Failure!.Code);
}

static async Task<string> TemporaryModel()
{
    var path = Path.Combine(Path.GetTempPath(), $"hw-fake-{Guid.NewGuid():N}.gguf");
    await File.WriteAllBytesAsync(path, FakeGguf(8));
    return path;
}

static byte[] FakeGguf(int length)
{
    var bytes = new byte[length];
    "GGUF"u8.CopyTo(bytes);
    bytes[4] = 3;
    return bytes;
}

// LLamaSharp 0.27 ended the stream with no output when the last token of a
// 512-token prefill batch was end-of-generation, which Gemma 4's <turn|> is.
// Pads the user turn until its <turn|> is exactly that token, then asks for an
// answer. Runs only for a Gemma 4 GGUF.
static async Task TurnCloseOnBatchBoundary()
{
    var path = Environment.GetEnvironmentVariable("HYPERWHISPER_TEST_GGUF")!;
    const string system = "Reply with the single word OK.";
    const int batchSize = 512;
    string? user = null;
    using (var weights = LLama.LLamaWeights.LoadFromFile(new LLama.Common.ModelParams(path) { GpuLayerCount = 0 }))
    {
        weights.Metadata.TryGetValue(LocalLlmPromptFormatter.ChatTemplateMetadataKey, out var template);
        if (!LocalLlmPromptFormatter.IsGemma4Template(template))
        {
            Console.WriteLine("SKIP turn close on a prefill batch boundary: not a Gemma 4 GGUF");
            return;
        }
        for (var words = 1; words < 2 * batchSize && user is null; words++)
        {
            var candidate = string.Join(" ", Enumerable.Repeat("note", words));
            var tokens = weights.Tokenize(
                LocalLlmPromptFormatter.FormatGemma4(system, candidate), true, true, System.Text.Encoding.UTF8);
            var lastClose = Array.FindLastIndex(tokens, t => t.IsEndOfGeneration(weights.Vocab));
            if (lastClose % batchSize == batchSize - 1)
            {
                user = candidate;
            }
        }
    }
    True(user is not null);

    await using var engine = new LLamaSharpLocalLlmEngine();
    var result = await engine.GenerateAsync(new(
        path,
        LocalLlmBackend.Cpu,
        system,
        user!,
        AllowCpuFallback: true,
        Timeout: TimeSpan.FromMinutes(5),
        MaxOutputTokens: 16));
    if (!result.IsSuccess)
    {
        throw new InvalidOperationException(
            $"Inference failed: {result.Failure?.Code} {result.Failure?.Message}");
    }
    True(result.Completion!.Trim().Length > 0);
}

static Task Arm64UsesEveryCore()
{
    Equal<int?>(8, LLamaSharpLocalLlmEngine.CpuThreadCount(System.Runtime.InteropServices.Architecture.Arm64, 8));
    Equal<int?>(null, LLamaSharpLocalLlmEngine.CpuThreadCount(System.Runtime.InteropServices.Architecture.X64, 16));
    return Task.CompletedTask;
}

static void True(bool value)
{
    if (!value) throw new InvalidOperationException("Expected true.");
}

static void False(bool value) => True(!value);

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static Task ChangedBackendAfterPrewarm()
{
    Equal(LocalLlmBackend.Vulkan, LLamaSharpLocalLlmEngine.UsableBackend(LocalLlmBackend.Vulkan, LocalLlmBackend.Vulkan, false)!.Value);
    Equal(LocalLlmBackend.Cpu, LLamaSharpLocalLlmEngine.UsableBackend(LocalLlmBackend.Vulkan, LocalLlmBackend.Cpu, false)!.Value);
    Equal(LocalLlmBackend.Cpu, LLamaSharpLocalLlmEngine.UsableBackend(LocalLlmBackend.Cpu, LocalLlmBackend.Vulkan, true)!.Value);
    Equal(true, LLamaSharpLocalLlmEngine.UsableBackend(LocalLlmBackend.Cpu, LocalLlmBackend.Vulkan, false) is null);
    return Task.CompletedTask;
}

static async Task PrewarmAndUnload()
{
    var fake = new ResidentEngine();
    await using (var service = new LocalPostProcessingService(fake))
    {
        Equal(true, await service.PrewarmAsync("/models/a.gguf", LocalLlmBackend.Vulkan, true));
        Equal(("/models/a.gguf", LocalLlmBackend.Vulkan), fake.Loaded!.Value);
        Equal(true, await service.UnloadIfIdleAsync());
        Equal(false, await service.UnloadIfIdleAsync());
    }
    await using var engine = new LLamaSharpLocalLlmEngine(_ => true);
    Equal(false, await engine.PrewarmAsync("/no/such/model.gguf", LocalLlmBackend.Cpu, true));
    Equal(false, await engine.UnloadIfIdleAsync());
}

static async Task ActualGgufPrewarm()
{
    var path = Environment.GetEnvironmentVariable("HYPERWHISPER_TEST_GGUF")!;
    await using var engine = new LLamaSharpLocalLlmEngine();
    var request = new LocalLlmGenerationRequest(path, LocalLlmBackend.Cpu, "Answer briefly.", "Say hello.",
        true, TimeSpan.FromMinutes(5), 8);
    Equal(true, await engine.PrewarmAsync(path, LocalLlmBackend.Cpu, true));
    Equal(true, (await engine.GenerateAsync(request)).IsSuccess);
    Equal(true, await engine.UnloadIfIdleAsync());
    Equal(true, (await engine.GenerateAsync(request)).IsSuccess);
}

file sealed class ResidentEngine : ILocalLlmEngine
{
    public (string, LocalLlmBackend)? Loaded { get; private set; }
    public ValueTask<LocalLlmGenerationResult> GenerateAsync(
        LocalLlmGenerationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<bool> PrewarmAsync(string modelPath, LocalLlmBackend backend, bool allowCpuFallback,
        CancellationToken cancellationToken = default)
    { Loaded = (modelPath, backend); return ValueTask.FromResult(true); }
    public ValueTask<bool> UnloadIfIdleAsync()
    { var had = Loaded is not null; Loaded = null; return ValueTask.FromResult(had); }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

file sealed class FakeEngine(LocalLlmGenerationResult result) : ILocalLlmEngine
{
    public ValueTask<LocalLlmGenerationResult> GenerateAsync(
        LocalLlmGenerationRequest request,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(result);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

file sealed class CancellingEngine : ILocalLlmEngine
{
    public ValueTask<LocalLlmGenerationResult> GenerateAsync(
        LocalLlmGenerationRequest request,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(LocalLlmGenerationResult.Failed(
            LocalPostProcessingErrorCode.Cancelled, "cancelled"));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

file sealed class ByteSource(byte[] bytes) : ILocalLlmModelSource
{
    public ValueTask<Stream> OpenReadAsync(Uri uri, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false));
}

file sealed class CancelledSource : ILocalLlmModelSource
{
    public ValueTask<Stream> OpenReadAsync(Uri uri, CancellationToken cancellationToken = default) =>
        ValueTask.FromCanceled<Stream>(cancellationToken);
}
