using System.Net;
using System.Text;
using System.Text.Json;
using HyperWhisper.CloudPostProcessing;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Windows-parity model registry", TestModelRegistry),
    ("retired model redirects match shared-conformance", TestRedirectVectors),
    ("model picker rows match shared-conformance", TestModelListVectors),
    ("streamed reply lines match shared-conformance", TestStreamLineVectors),
    ("OpenAI request and shared evaluation", TestOpenAi),
    ("Anthropic request and shared evaluation", TestAnthropic),
    ("OpenAI-compatible provider routes", TestOpenAiCompatibleRoutes),
    ("missing credentials fail closed", TestMissingCredential),
    ("custom endpoint validation", TestCustomValidation),
    ("custom Groq request policy", TestCustomGroq),
    ("HyperWhisper Cloud catalog route", TestHyperWhisperCloud),
    ("a retired Cloud model runs its engine's default (#3009, 2026-12)", TestHyperWhisperCloudRetiredGeminiModel),
    ("HyperWhisper Cloud with no account key fails closed", TestHyperWhisperCloudDevice),
    ("HyperWhisper Cloud base URL is switchable", TestHyperWhisperCloudBaseUrl),
    ("HyperWhisper Cloud sends the transcript once", TestHyperWhisperCloudTranscriptOnce),
    ("saved endpoints are repaired, not dropped", TestExistingEndpointRepair),
    ("endpoint copy names increment", TestCopyName),
    ("truncated completion is rejected", TestTruncatedCompletion),
    ("HTTP failure is redacted", TestHttpFailureRedaction),
    ("cancellation is graceful", TestCancellation),
    ("credential decoding is strict and cleared", TestCredentialSecurity),
    ("oversized response is rejected", TestOversizedResponse),
    ("stale model falls back deterministically", TestModelFallback),
    ("applied routes report the model that ran", TestResolvedModelIsReported),
    ("applied routes report the provider id apart from the label", TestProviderIdIsReported),
    ("redirect does not replay credentials", TestRedirectFailure),
    ("saved Mistral Medium 3.5 ids run mistral-small-latest", TestMistralMediumSendsApiId),
};

var failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failed++;
        Console.WriteLine($"FAIL {test.Name}: {exception.Message}");
    }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} tests passed");
return failed == 0 ? 0 : 1;

static Task TestModelRegistry()
{
    var expected = new Dictionary<CloudPostProcessingProvider, int>
    {
        // 11 → 8: gpt-5 / -mini / -nano deleted 2026-09-25 (#1018); Migrate sends them to gpt-5.6-luna.
        // 8 → 9: gpt-6-luna added 2026-10.
        // 9 → 6: gpt-4.1, gpt-5.1 and gpt-5.4-nano removed 2026-10-16; Migrate redirects them.
        // 6 → 5: gpt-4.1-mini removed (#1907); Migrate sends it to gpt-6-luna.
        // 5 → 2: 2026-12 lineup review: gpt-5.6-luna → gpt-6-luna; gpt-5.2, gpt-5.4 and
        // gpt-5.4-mini → gpt-6.1-terra (added).
        [CloudPostProcessingProvider.OpenAi] = 2,
        // 4 → 2: claude-sonnet-5 and claude-sonnet-4-6 → claude-sonnet-5-5 (2026-12).
        [CloudPostProcessingProvider.Anthropic] = 2,
        // 3 → 4: Groq qwen/qwen3.8-27b added 2026-09-11. Cerebras stays 2 — the
        // dead gemma-4-31b was REPLACED by qwen-3.8-27b, not joined by it.
        // 4 → 3: qwen/qwen3.6-27b removed 2026-10; Migrate sends it to qwen/qwen3.8-27b.
        // 3 → 2: qwen/qwen3.8-27b → openai/gpt-oss-120b (2026-12).
        [CloudPostProcessingProvider.Groq] = 2,
        // 3 → 2: grok-4.5 and grok-4.6 → grok-4.7 (added 2026-12).
        [CloudPostProcessingProvider.Grok] = 2,
        // 11 → 10: gemini-3-flash-preview removed 2026-10; Migrate sends it to gemini-3.8-flash.
        // 10 → 7: gemini-3.5-flash, gemini-3.7-flash and gemini-3.1-flash-lite removed 2026-10-16.
        // 7 → 5: gemini-2.5-flash and gemini-2.5-pro removed 2026-11-03; Google deprecated both 11-02.
        // 5 → 2: gemini-3.6-flash, gemini-3.1-pro-preview → gemini-3.8-flash and
        // gemini-2.5-flash-lite → gemini-3.5-flash-lite (2026-12).
        [CloudPostProcessingProvider.Gemini] = 2,
        // 2 → 1: qwen-3.8-27b → gpt-oss-120b (2026-12).
        [CloudPostProcessingProvider.Cerebras] = 1,
        // 2 → 1: mistral-medium-3-5 → mistral-small-latest (2026-12).
        [CloudPostProcessingProvider.Mistral] = 1,
    };
    foreach (var item in expected)
        Assert(PostProcessingModelCatalog.ForProvider(item.Key).Count == item.Value, $"{item.Key} model parity mismatch");
    // #1018: the retired OpenAI ids resolve to gpt-6-luna (gpt-5.6-luna until 2026-12).
    foreach (var retired in new[] { "gpt-4.1-nano", "gpt-5-nano", "gpt-5-mini", "gpt-5", "gpt-5.6-luna" })
    {
        Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.OpenAi, retired) == "gpt-6-luna",
            $"{retired} did not resolve to gpt-6-luna");
        Assert(PostProcessingModelCatalog.ForProvider(CloudPostProcessingProvider.OpenAi).All(model => model.Id != retired),
            $"{retired} is still listed");
    }
    // #1019: the retired Gemma ids resolve to gemini-3.8-flash (not the gated 2.5 Flash,
    // and not the provider first row).
    foreach (var retired in new[] { "gemma-3-12b-it", "gemma-3-27b-it" })
        Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Gemini, retired) == "gemini-3.8-flash",
            $"{retired} did not resolve to gemini-3.8-flash");
    // 2026-12 lineup review: the BYOK text row gemini-2.5-flash-lite is retired (its speech
    // row stays); a saved text mode runs gemini-3.5-flash-lite.
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Gemini, "gemini-2.5-flash-lite") == "gemini-3.5-flash-lite",
        "gemini-2.5-flash-lite did not resolve to gemini-3.5-flash-lite");
    // 2026-10: Claude 4.5 rows retired; each alias goes straight to its 5.5 successor.
    foreach (var (retired, successor) in new[]
    {
        ("claude-haiku-4-5", "claude-haiku-5-5"), ("claude-haiku-4.5", "claude-haiku-5-5"),
        ("claude-haiku-4-5-latest", "claude-haiku-5-5"), ("claude-3-5-haiku-latest", "claude-haiku-5-5"),
        ("claude-sonnet-4-5", "claude-sonnet-5-5"), ("claude-sonnet-4-5-latest", "claude-sonnet-5-5"),
        ("claude-sonnet-4-0", "claude-sonnet-5-5"),
        ("claude-haiku-4-5-20251001", "claude-haiku-5-5"), ("claude-sonnet-4-5-20250929", "claude-sonnet-5-5"),
        // 2026-12 lineup review.
        ("claude-sonnet-5", "claude-sonnet-5-5"), ("claude-sonnet-4-6", "claude-sonnet-5-5"),
        ("claude-sonnet-4-6-latest", "claude-sonnet-5-5"),
    })
    {
        Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Anthropic, retired) == successor,
            $"{retired} did not resolve to {successor}");
        Assert(PostProcessingModelCatalog.ForProvider(CloudPostProcessingProvider.Anthropic).All(model => model.Id != retired),
            $"{retired} is still listed");
    }
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Groq, "qwen/qwen3.6-27b") == "openai/gpt-oss-120b",
        "qwen/qwen3.6-27b did not resolve to openai/gpt-oss-120b");
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Gemini, "gemini-3-flash-preview") == "gemini-3.8-flash",
        "gemini-3-flash-preview did not resolve to gemini-3.8-flash");
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.OpenAi, "gpt-6-luna") == "gpt-6-luna",
        "gpt-6-luna is not a selectable row");
    // 2026-12 lineup review: the two new rows are selectable and the defaults stay put.
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.OpenAi, "gpt-6.1-terra") == "gpt-6.1-terra",
        "gpt-6.1-terra is not a selectable row");
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Grok, "grok-4.7") == "grok-4.7",
        "grok-4.7 is not a selectable row");
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.OpenAi, null) == "gpt-6-luna",
        "the OpenAI default is not gpt-6-luna");
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Grok, null) == "grok-4.3",
        "the Grok default is not grok-4.3");
    foreach (var (provider, retired, successor) in new[]
    {
        (CloudPostProcessingProvider.OpenAi, "gpt-5.2", "gpt-6.1-terra"),
        (CloudPostProcessingProvider.OpenAi, "gpt-5.4", "gpt-6.1-terra"),
        (CloudPostProcessingProvider.OpenAi, "gpt-5.4-mini", "gpt-6.1-terra"),
        (CloudPostProcessingProvider.Grok, "grok-4.5", "grok-4.7"),
        (CloudPostProcessingProvider.Grok, "grok-4.6", "grok-4.7"),
        (CloudPostProcessingProvider.Gemini, "gemini-3.6-flash", "gemini-3.8-flash"),
        (CloudPostProcessingProvider.Gemini, "gemini-3.1-pro-preview", "gemini-3.8-flash"),
        (CloudPostProcessingProvider.Groq, "qwen/qwen3.8-27b", "openai/gpt-oss-120b"),
        (CloudPostProcessingProvider.Cerebras, "qwen-3.8-27b", "gpt-oss-120b"),
        (CloudPostProcessingProvider.Mistral, "mistral-medium-3-5", "mistral-small-latest"),
        (CloudPostProcessingProvider.Mistral, "mistral-medium-3.5", "mistral-small-latest"),
        (CloudPostProcessingProvider.Mistral, "open-mistral-nemo", "mistral-small-latest"),
    })
    {
        Assert(PostProcessingModelCatalog.ResolveModel(provider, retired) == successor,
            $"{retired} did not resolve to {successor}");
        Assert(PostProcessingModelCatalog.ForProvider(provider).All(model => model.Id != retired),
            $"{retired} is still listed");
    }
    // 2026-10-16 model sync: OpenAI removes gpt-5.1 / gpt-5.4-nano 2027-04-01 and gpt-4.1
    // 2027-01-14; Google shuts gemini-3.1-flash-lite down 2027-05-07 and deprecated
    // 3.5 / 3.7 Flash 2026-10-08. Each goes to a listed successor.
    foreach (var (provider, retired, successor) in new[]
    {
        (CloudPostProcessingProvider.OpenAi, "gpt-5.1", "gpt-6-luna"),
        (CloudPostProcessingProvider.OpenAi, "gpt-5.4-nano", "gpt-6-luna"),
        (CloudPostProcessingProvider.OpenAi, "gpt-4.1", "gpt-6-luna"),
        // #1907: OpenAI removes gpt-4.1-mini 2027-01-14 too, and names gpt-6-luna.
        (CloudPostProcessingProvider.OpenAi, "gpt-4.1-mini", "gpt-6-luna"),
        (CloudPostProcessingProvider.Gemini, "gemini-3.1-flash-lite", "gemini-3.5-flash-lite"),
        (CloudPostProcessingProvider.Gemini, "gemini-3.1-flash-lite-preview", "gemini-3.5-flash-lite"),
        (CloudPostProcessingProvider.Gemini, "gemini-2.0-flash-lite", "gemini-3.5-flash-lite"),
        (CloudPostProcessingProvider.Gemini, "gemini-3.5-flash", "gemini-3.8-flash"),
        (CloudPostProcessingProvider.Gemini, "gemini-3.7-flash", "gemini-3.8-flash"),
        // 2026-11-03 model sync: Google deprecated 2.5 Pro / 2.5 Flash 2026-11-02, routed 12-01.
        (CloudPostProcessingProvider.Gemini, "gemini-2.5-pro", "gemini-3.8-flash"),
        (CloudPostProcessingProvider.Gemini, "gemini-2.5-flash", "gemini-3.5-flash-lite"),
    })
    {
        Assert(PostProcessingModelCatalog.ResolveModel(provider, retired) == successor,
            $"{retired} did not resolve to {successor}");
        Assert(PostProcessingModelCatalog.ForProvider(provider).All(model => model.Id != retired),
            $"{retired} is still listed");
    }
    // An unknown Gemini id falls back to the first row, which is 3.8 Flash (the macOS default).
    Assert(PostProcessingModelCatalog.ResolveModel(CloudPostProcessingProvider.Gemini, "no-such-model") == "gemini-3.8-flash",
        "Gemini fallback is not gemini-3.8-flash");
    return Task.CompletedTask;
}

// Replays shared-conformance/pp-model-redirect-vectors.json through THIS head's
// Migrate (#1083), which asks the shared core's table (hw_catalog::model_redirect). macOS and Windows replay the same file through theirs:
//   app/macos/hyperwhisperTests/PostProcessingModelResolutionTests.swift
//   app/windows/HyperWhisper.SmokeTests/Program.cs
// Each row is checked twice. Migrate itself must name `to`, because ResolveModel
// falls back to the provider's first row, so a missing arm whose target IS the
// first row (gpt-6-luna, claude-haiku-5-5, ...) would still pass through
// ResolveModel alone. ResolveModel must then land on that same live row.
static Task TestRedirectVectors()
{
    var repoRoot = new DirectoryInfo(AppContext.BaseDirectory);
    while (repoRoot is not null && !Directory.Exists(Path.Combine(repoRoot.FullName, "shared-conformance")))
        repoRoot = repoRoot.Parent;
    Assert(repoRoot is not null, "the repo root is locatable from the test output directory");
    var path = Path.Combine(repoRoot!.FullName, "shared-conformance", "pp-model-redirect-vectors.json");
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    var vectors = document.RootElement.GetProperty("vectors");
    Assert(vectors.GetArrayLength() >= 40, "pp-model-redirect-vectors.json looks truncated");

    var migrate = typeof(PostProcessingModelCatalog).GetMethod("Migrate",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
        ?? throw new InvalidOperationException("PostProcessingModelCatalog.Migrate not found");
    var checkedRows = 0;
    foreach (var row in vectors.EnumerateArray())
    {
        var providerName = row.GetProperty("provider").GetString()!;
        var from = row.GetProperty("from").GetString()!;
        if (row.TryGetProperty("platforms", out var platforms)
            && platforms.EnumerateArray().All(item => item.GetString() != "linux"))
        {
            // The shared core honours the `platforms` filter: a row Linux does not
            // carry leaves the id alone here.
            Assert((string?)migrate.Invoke(null, [from]) == from, $"Linux redirects {from}, a row it does not carry");
            continue;
        }
        var to = row.GetProperty("to").GetString()!;
        Assert(Enum.TryParse<CloudPostProcessingProvider>(providerName, ignoreCase: true, out var provider),
            $"{from}: provider '{providerName}' is not a Linux BYOK provider");
        Assert((string?)migrate.Invoke(null, [from]) == to, $"Migrate does not redirect {from} to {to}");
        Assert(PostProcessingModelCatalog.ForProvider(provider).Any(model => model.Id == to),
            $"{from}: target {to} is not a live {provider} row");
        Assert(PostProcessingModelCatalog.ForProvider(provider).All(model => model.Id != from),
            $"retired {from} is still a {provider} row");
        Assert(PostProcessingModelCatalog.ResolveModel(provider, from) == to, $"{from} did not resolve to {to}");
        checkedRows++;
    }
    Console.WriteLine($"  read {path}: {checkedRows} Linux redirect rows checked");
    return Task.CompletedTask;
}

static string SharedConformancePath(string name)
{
    var repoRoot = new DirectoryInfo(AppContext.BaseDirectory);
    while (repoRoot is not null && !Directory.Exists(Path.Combine(repoRoot.FullName, "shared-conformance")))
        repoRoot = repoRoot.Parent;
    Assert(repoRoot is not null, "the repo root is locatable from the test output directory");
    return Path.Combine(repoRoot!.FullName, "shared-conformance", name);
}

// Replays shared-conformance/pp-model-list.json (order.linux) through THIS head's
// picker API. macOS and Windows replay their own `order` through theirs.
static Task TestModelListVectors()
{
    var path = SharedConformancePath("pp-model-list.json");
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    var names = document.RootElement.GetProperty("rows").EnumerateArray().ToDictionary(
        row => $"{row.GetProperty("provider").GetString()}:{row.GetProperty("id").GetString()}",
        row => row.GetProperty("displayName").GetString()!);
    var order = document.RootElement.GetProperty("order").GetProperty("linux").EnumerateArray()
        .Select(item => item.GetString()!).ToList();
    // 12 rows since the 2026-12 lineup review.
    Assert(order.Count >= 12, "pp-model-list.json order.linux looks truncated");
    var byProvider = order.GroupBy(key => key[..key.IndexOf(':')]);
    var providers = 0;
    foreach (var group in byProvider)
    {
        Assert(Enum.TryParse<CloudPostProcessingProvider>(group.Key, ignoreCase: true, out var provider),
            $"provider '{group.Key}' is not a Linux BYOK provider");
        var expected = group.Select(key => $"{key[(key.IndexOf(':') + 1)..]}|{names[key]}").ToList();
        var actual = PostProcessingModelCatalog.ForProvider(provider).Select(model => $"{model.Id}|{model.DisplayName}").ToList();
        Assert(expected.SequenceEqual(actual), $"{provider} rows differ: [{string.Join(", ", actual)}]");
        Assert(PostProcessingModelCatalog.ResolveModel(provider, null) == expected[0].Split('|')[0],
            $"{provider} fallback is not its first row");
        Assert(SharedCoreBridge.PostProcessingDefaultModelId(PostProcessingRedirectHead.Linux, group.Key) == expected[0].Split('|')[0],
            $"{provider} shared default is not its first row");
        providers++;
    }
    Assert(providers == 7, $"Linux shows {providers} BYOK providers, expected 7");
    Assert(PostProcessingModelCatalog.ForProvider(CloudPostProcessingProvider.HyperWhisperCloud).Count == 0, "HyperWhisper Cloud has BYOK rows");
    Assert(PostProcessingModelCatalog.ForProvider(CloudPostProcessingProvider.Custom).Count == 0, "Custom has BYOK rows");
    Console.WriteLine($"  read {path}: {order.Count} Linux rows across {providers} providers checked");
    return Task.CompletedTask;
}

// Replays shared-conformance/llm-stream-vectors.json through the bridge's SSE line parser.
static Task TestStreamLineVectors()
{
    var path = SharedConformancePath("llm-stream-vectors.json");
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    var lines = document.RootElement.GetProperty("lines");
    Assert(lines.GetArrayLength() >= 30, "llm-stream-vectors.json looks truncated");
    foreach (var vector in lines.EnumerateArray())
    {
        var name = vector.GetProperty("name").GetString();
        var expect = vector.GetProperty("expect").GetString();
        var got = SharedCoreBridge.ParseLlmStreamLine(vector.GetProperty("line").GetString()!);
        var want = expect switch
        {
            "ignore" => new LlmStreamLine(LlmStreamLineKind.Ignore, null, null),
            "done" => new LlmStreamLine(LlmStreamLineKind.Done, null, null),
            "chunk" => new LlmStreamLine(LlmStreamLineKind.Chunk,
                vector.GetProperty("content").GetString(), vector.GetProperty("finishReason").GetString()),
            _ => throw new InvalidOperationException($"{name}: unknown expect {expect}"),
        };
        Assert(got == want, $"{name}: got {got}");
    }
    Console.WriteLine($"  read {path}: {lines.GetArrayLength()} lines checked");
    return Task.CompletedTask;
}

static async Task TestOpenAi()
{
    RequestSnapshot? seen = null;
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, OpenAiResponse("<<CLEANED>>Hello Ray<<END>>"));
    });
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.OpenAi, "sk-test-secret"));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi, "gpt-6.1-terra"));
    var snapshot = seen ?? throw new InvalidOperationException("OpenAI request was not captured");
    Assert(result.WasApplied && result.Text == "Hello Ray", "OpenAI response was not accepted");
    Assert(snapshot.Uri == "https://api.openai.com/v1/chat/completions", "OpenAI endpoint mismatch");
    Assert(snapshot.Authorization == "Bearer sk-test-secret", "OpenAI auth mismatch");
    Assert(snapshot.Body.Contains("--TRANSCRIPT--\\nraw words\\n--ENDTRANSCRIPT--", StringComparison.Ordinal), "transcript was not wrapped");
}

static async Task TestAnthropic()
{
    RequestSnapshot? seen = null;
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, "{\"content\":[{\"type\":\"text\",\"text\":\"<<CLEANED>>Claude result<<END>>\"}],\"stop_reason\":\"end_turn\"}");
    });
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.Anthropic, "sk-ant-secret"));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.Anthropic, "claude-haiku-4-5"));
    var snapshot = seen ?? throw new InvalidOperationException("Anthropic request was not captured");
    Assert(result.WasApplied && result.Text == "Claude result", "Anthropic response was not accepted");
    Assert(snapshot.Headers["x-api-key"] == "sk-ant-secret", "Anthropic API key header mismatch");
    Assert(snapshot.Headers["anthropic-version"] == "2023-06-01", "Anthropic version missing");
    Assert(snapshot.Body.Contains("\"max_tokens\":8192", StringComparison.Ordinal), "Anthropic max token cap missing");
    Assert(snapshot.Body.Contains("\"cache_control\":{\"type\":\"ephemeral\"}", StringComparison.Ordinal), "Anthropic prompt caching missing");
}

static async Task TestOpenAiCompatibleRoutes()
{
    var expected = new Dictionary<CloudPostProcessingProvider, string>
    {
        [CloudPostProcessingProvider.Groq] = "https://api.groq.com/openai/v1/chat/completions",
        [CloudPostProcessingProvider.Grok] = "https://api.x.ai/v1/chat/completions",
        [CloudPostProcessingProvider.Gemini] = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        [CloudPostProcessingProvider.Cerebras] = "https://api.cerebras.ai/v1/chat/completions",
        [CloudPostProcessingProvider.Mistral] = "https://api.mistral.ai/v1/chat/completions",
    };
    foreach (var route in expected)
    {
        RequestSnapshot? seen = null;
        var handler = new StubHandler(async request =>
        {
            seen = await RequestSnapshot.FromAsync(request);
            return Json(HttpStatusCode.OK, OpenAiResponse("done"));
        });
        using var service = Service(handler, ApiKey(route.Key, "provider-secret"));
        var result = await service.ProcessAsync(Request(route.Key));
        Assert(result.WasApplied, $"{route.Key} response was not accepted");
        Assert(seen?.Uri == route.Value, $"{route.Key} endpoint mismatch");
    }
}

static async Task TestMissingCredential()
{
    var handler = new StubHandler(_ => throw new InvalidOperationException("HTTP should not run"));
    using var service = Service(handler, new MemoryCredentialSource());
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.Cerebras));
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.MissingCredential, "missing credential was not rejected");
    Assert(handler.CallCount == 0, "request ran without a credential");
}

static async Task TestCustomValidation()
{
    var handler = new StubHandler(_ => throw new InvalidOperationException("HTTP should not run"));
    using var service = Service(handler, new MemoryCredentialSource());
    foreach (var url in new[] { "file:///etc/passwd", "https://user:pass@example.test/v1", "https://example.test/v1#secret" })
    {
        var request = Request(CloudPostProcessingProvider.Custom) with
        {
            CustomEndpoint = new(Guid.NewGuid(), url, "model"),
        };
        var result = await service.ProcessAsync(request);
        Assert(result.Failure?.Code == CloudPostProcessingFailureCode.InvalidRequest, $"unsafe URL accepted: {url}");
    }
}

static async Task TestCustomGroq()
{
    RequestSnapshot? seen = null;
    var id = Guid.NewGuid();
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, OpenAiResponse("custom result"));
    });
    var credentials = new MemoryCredentialSource();
    credentials.Set(CloudPostProcessingProvider.Custom, "custom-secret", id);
    using var service = Service(handler, credentials);
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.Custom) with
    {
        CustomEndpoint = new(id, "https://api.groq.com/openai/v1/chat/completions", "private-model"),
    });
    var snapshot = seen ?? throw new InvalidOperationException("custom request was not captured");
    Assert(result.WasApplied && result.Text == "custom result", "custom result failed");
    Assert(snapshot.Body.Contains("\"max_completion_tokens\":4096", StringComparison.Ordinal), "Groq cap missing on custom route");
    Assert(snapshot.Authorization == "Bearer custom-secret", "custom auth mismatch");
}

static async Task TestHyperWhisperCloud()
{
    RequestSnapshot? seen = null;
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, "{\"corrected\":\"cloud result\"}");
    });
    var credentials = new MemoryCredentialSource();
    credentials.SetLicense("license-secret", "device-safe");
    using var service = Service(handler, credentials);
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud) with
    {
        HyperWhisperCloudModel = "groq:openai/gpt-oss-120b",
    });
    var snapshot = seen ?? throw new InvalidOperationException("cloud request was not captured");
    Assert(result.WasApplied && result.Text == "cloud result", "cloud response failed");
    Assert(snapshot.Headers["X-LLM-Provider"] == "groq", "cloud provider header mismatch");
    Assert(snapshot.Headers["X-LLM-Model"] == "openai/gpt-oss-120b", "cloud model header mismatch");
    Assert(snapshot.Body.Contains("\"license_key\":\"license-secret\"", StringComparison.Ordinal), "license auth missing");
    Assert(!snapshot.Body.Contains("device-safe", StringComparison.Ordinal), "device id sent with license");
}

// #3009: gemini-2.5-flash left cloud-pp-catalog.json. A mode that stored it keeps the
// Gemini engine and runs that engine's default (gemini-3.8-flash), not another vendor.
// 2026-12 lineup review: gemini-2.5-flash-lite and gpt-5.6-luna left it the same way.
static async Task TestHyperWhisperCloudRetiredGeminiModel()
{
    foreach (var (stored, provider, model) in new[]
    {
        ("gemini:gemini-2.5-flash", "gemini", "gemini-3.8-flash"),
        ("gemini:gemini-2.5-flash-lite", "gemini", "gemini-3.8-flash"),
        ("openai:gpt-5.6-luna", "openai", "gpt-6-luna"),
    })
    {
        RequestSnapshot? seen = null;
        var handler = new StubHandler(async request =>
        {
            seen = await RequestSnapshot.FromAsync(request);
            return Json(HttpStatusCode.OK, "{\"corrected\":\"cloud result\"}");
        });
        var credentials = new MemoryCredentialSource();
        credentials.SetLicense("license-secret", "device-safe");
        using var service = Service(handler, credentials);
        var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud) with
        {
            HyperWhisperCloudModel = stored,
        });
        var snapshot = seen ?? throw new InvalidOperationException($"{stored}: cloud request was not captured");
        Assert(result.WasApplied, $"{stored}: cloud response failed");
        Assert(snapshot.Headers["X-LLM-Provider"] == provider, $"{stored}: provider header was '{snapshot.Headers["X-LLM-Provider"]}'");
        Assert(snapshot.Headers["X-LLM-Model"] == model, $"{stored}: model header was '{snapshot.Headers["X-LLM-Model"]}'");
        Assert(result.Model == model, $"{stored}: result reported {result.Model}");
    }
}

static async Task TestHyperWhisperCloudDevice()
{
    // Issue #1487: the backend answers 401 "License required" to a device-id
    // request, so a device identity without an account key is refused before
    // any request goes out, and the Local API reports MISSING_API_KEY for it.
    var handler = new StubHandler(_ => throw new InvalidOperationException("HTTP should not run"));
    var credentials = new MemoryCredentialSource();
    credentials.SetLicense(null, "device-safe");
    using var service = Service(handler, credentials);
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud));
    Assert(!result.WasApplied, "a device-only cloud request was applied");
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.MissingCredential, "no account key was not a missing credential");
    Assert(handler.CallCount == 0, "a request went out with no account key");
}

static async Task TestHyperWhisperCloudBaseUrl()
{
    // Before #282 the host was hardcoded to production with no switch, so every
    // dev run on this head billed production credits.
    RequestSnapshot? seen = null;
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, "{\"corrected\":\"staged\"}");
    });
    var credentials = new MemoryCredentialSource();
    credentials.SetLicense("license-secret", null);
    using var service = new CloudPostProcessingService(
        credentials,
        new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) },
        "https://transcribe-staging-v2.hyperwhisper.com");
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud));
    Assert(result.WasApplied, "staging cloud request failed");
    Assert(seen?.Uri == "https://transcribe-staging-v2.hyperwhisper.com/post-process",
        $"cloud base URL was not honoured: {seen?.Uri}");
}

static async Task TestHyperWhisperCloudTranscriptOnce()
{
    // macOS sent the transcript once, this head sent it twice — different input
    // tokens, different credit cost, different prompt for one recording.
    RequestSnapshot? seen = null;
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, "{\"corrected\":\"once\"}");
    });
    var credentials = new MemoryCredentialSource();
    credentials.SetLicense("license-secret", null);
    using var service = Service(handler, credentials);
    await service.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud));
    var body = seen?.Body ?? throw new InvalidOperationException("cloud request was not captured");
    var occurrences = body.Split("raw words").Length - 1;
    Assert(occurrences == 1, $"transcript appears {occurrences} times, expected 1");
    Assert(!body.Contains("--TRANSCRIPT--", StringComparison.Ordinal),
        "hosted route must not receive the wrapper markers");
}

static Task TestExistingEndpointRepair()
{
    // Tightening validation must never delete a saved endpoint or silently stop
    // a user's post-processing — it surfaces a repair prompt instead.
    var verdict = LlmPostProcessing.ValidateExistingCustomEndpoint(
        "llm.example.test/v1/chat/completions", "llama3");
    Assert(verdict.Status == PortableEndpointStatus.NeedsRepair, "schemeless endpoint was not flagged");
    Assert(verdict.IsUsable, "saved endpoint stopped working");
    Assert(verdict.Suggestion == "https://llm.example.test/v1/chat/completions", "no repair suggested");

    // Strict mode, used when saving, still refuses it.
    var strict = LlmPostProcessing.NormalizeCustomEndpoint(
        "llm.example.test/v1/chat/completions", "llama3");
    Assert(strict.Status == PortableEndpointStatus.Invalid, "strict mode accepted a schemeless URL");
    Assert(!strict.IsUsable, "strict mode handed back a callable URL");
    return Task.CompletedTask;
}

static Task TestCopyName()
{
    Assert(LlmPostProcessing.NextCopyName("Ollama") == "Ollama (copy)", "first copy name wrong");
    Assert(LlmPostProcessing.NextCopyName("Ollama (copy)") == "Ollama (copy 2)", "second copy name wrong");
    Assert(LlmPostProcessing.NextCopyName("Ollama (copy 2)") == "Ollama (copy 3)", "third copy name wrong");
    return Task.CompletedTask;
}

static async Task TestTruncatedCompletion()
{
    var handler = new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
        OpenAiResponse("partial", "length"))));
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.OpenAi, "secret"));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi));
    Assert(!result.WasApplied && result.Text == "raw words", "truncated output replaced transcript");
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.RejectedResponse, "wrong truncation failure");
}

static async Task TestHttpFailureRedaction()
{
    const string secret = "secret-that-must-never-escape";
    var handler = new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.Unauthorized,
        "{\"error\":\"credential secret-that-must-never-escape rejected\"}")));
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.OpenAi, secret));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi));
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.RequestFailed, "HTTP failure code mismatch");
    Assert(!JsonSerializer.Serialize(result).Contains(secret, StringComparison.Ordinal), "failure leaked credential");
}

static async Task TestCancellation()
{
    var handler = new StubHandler(async (_, token) =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return Json(HttpStatusCode.OK, OpenAiResponse("never"));
    });
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.OpenAi, "secret"));
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi), cancellation.Token);
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.Cancelled, "cancellation did not degrade gracefully");
}

static async Task TestCredentialSecurity()
{
    var validBytes = Encoding.UTF8.GetBytes("  sk-valid  ");
    var store = new ByteStore(validBytes);
    var source = new CredentialStorePostProcessingCredentialSource(store, new DeviceIdentity());
    var credential = await source.GetCredentialAsync(CloudPostProcessingProvider.OpenAi, null);
    Assert(credential?.ApiKey == "sk-valid", "credential was not trimmed");
    Assert(validBytes.All(value => value == 0), "credential bytes were not cleared");

    var invalidBytes = new byte[] { 0xc3, 0x28 };
    store.Bytes = invalidBytes;
    credential = await source.GetCredentialAsync(CloudPostProcessingProvider.OpenAi, null);
    Assert(credential?.ApiKey is null, "invalid UTF-8 credential was accepted");
    Assert(invalidBytes.All(value => value == 0), "invalid credential bytes were not cleared");
}

static async Task TestOversizedResponse()
{
    var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(new byte[2 * 1024 * 1024 + 1]),
    }));
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.OpenAi, "secret"));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi));
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.RejectedResponse, "oversized response was not rejected");
}

static async Task TestModelFallback()
{
    RequestSnapshot? seen = null;
    var handler = new StubHandler(async request =>
    {
        seen = await RequestSnapshot.FromAsync(request);
        return Json(HttpStatusCode.OK, OpenAiResponse("fallback"));
    });
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.Cerebras, "secret"));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.Cerebras, "retired-model"));
    Assert(result.WasApplied, "fallback request failed");
    Assert(seen?.Body.Contains("\"model\":\"gpt-oss-120b\"", StringComparison.Ordinal) == true, "default model was not selected");
    // Issue #314: the result must name the model that RAN, not the retired id
    // the caller asked for. This is the exact silent substitution the issue is
    // about, and it is what the Local API `model` field is built from.
    Assert(result.Model == "gpt-oss-120b", "result reported the requested model, not the substituted one");
}

// Issue #314: every applied route names the model that actually ran, and no
// failed route names one at all — the invariant the Linux Local API endpoint
// relies on instead of a `WasApplied` cross-check.
// Issue #1158: the Linux Local API `provider` and the transcript row get a
// provider id — the spelling a Mode stores and macOS/Windows emit — and the
// display label stays a separate field for UI.
static async Task TestProviderIdIsReported()
{
    using var openAi = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, OpenAiResponse("<<CLEANED>>ok<<END>>")))),
        ApiKey(CloudPostProcessingProvider.OpenAi, "sk-test"));
    var openAiResult = await openAi.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi, "gpt-6.1-terra"));
    Assert(openAiResult.WasApplied && openAiResult.ProviderId == "openai",
        $"OpenAI run reported provider id '{openAiResult.ProviderId}', not 'openai'");
    Assert(openAiResult.ProviderLabel == "OpenAI · gpt-6.1-terra" && openAiResult.Provider == openAiResult.ProviderLabel,
        $"OpenAI run lost its display label: '{openAiResult.ProviderLabel}'");

    var byok = new Dictionary<CloudPostProcessingProvider, string>
    {
        [CloudPostProcessingProvider.Anthropic] = "anthropic",
        [CloudPostProcessingProvider.Groq] = "groq",
        [CloudPostProcessingProvider.Grok] = "grok",
        [CloudPostProcessingProvider.Gemini] = "gemini",
        [CloudPostProcessingProvider.Cerebras] = "cerebras",
        [CloudPostProcessingProvider.Mistral] = "mistral",
    };
    foreach (var (provider, id) in byok)
    {
        var body = provider == CloudPostProcessingProvider.Anthropic
            ? "{\"content\":[{\"type\":\"text\",\"text\":\"done\"}],\"stop_reason\":\"end_turn\"}"
            : OpenAiResponse("done");
        using var service = Service(
            new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, body))),
            ApiKey(provider, "provider-secret"));
        var result = await service.ProcessAsync(Request(provider));
        Assert(result.WasApplied && result.ProviderId == id,
            $"{provider} run reported provider id '{result.ProviderId}', not '{id}'");
        Assert(result.ProviderLabel?.Contains(" · ", StringComparison.Ordinal) == true,
            $"{provider} run lost its display label");
    }

    var endpointId = Guid.NewGuid();
    var customCredentials = new MemoryCredentialSource();
    customCredentials.Set(CloudPostProcessingProvider.Custom, "custom-secret", endpointId);
    using var custom = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, OpenAiResponse("custom result")))),
        customCredentials);
    var customResult = await custom.ProcessAsync(Request(CloudPostProcessingProvider.Custom) with
    {
        CustomEndpoint = new(endpointId, "https://endpoint.invalid/v1/chat/completions", "private-model"),
    });
    Assert(customResult.WasApplied && customResult.ProviderId == $"custom:{endpointId:D}",
        $"custom run reported provider id '{customResult.ProviderId}'");
    Assert(customResult.ProviderLabel == "Custom endpoint · private-model", "custom run lost its display label");

    var cloudCredentials = new MemoryCredentialSource();
    cloudCredentials.SetLicense("license-secret", "device-safe");
    using var cloud = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, "{\"corrected\":\"cloud result\"}"))),
        cloudCredentials);
    var cloudResult = await cloud.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud) with
    {
        HyperWhisperCloudModel = "groq:openai/gpt-oss-120b",
    });
    Assert(cloudResult.WasApplied && cloudResult.ProviderId == "hyperwhispercloud",
        $"cloud run reported provider id '{cloudResult.ProviderId}'");
    Assert(cloudResult.ProviderLabel?.StartsWith("HyperWhisper Cloud · ", StringComparison.Ordinal) == true,
        "cloud run lost its display label");

    // A failed run names no provider at all, so nothing downstream can store one.
    using var failing = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.InternalServerError, "{}"))),
        ApiKey(CloudPostProcessingProvider.OpenAi, "sk-test"));
    var failed = await failing.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi));
    Assert(!failed.WasApplied && failed.ProviderId is null && failed.Provider is null,
        "a failed run reported a provider");

    // A custom endpoint with no id has no stored spelling to report.
    Assert(CloudPostProcessingResult.IdFor(CloudPostProcessingProvider.Custom) is null
        && CloudPostProcessingResult.IdFor(CloudPostProcessingProvider.Custom, Guid.Empty) is null,
        "a custom endpoint with no id produced a provider id");
}

static async Task TestResolvedModelIsReported()
{
    using var byok = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, OpenAiResponse("<<CLEANED>>ok<<END>>")))),
        ApiKey(CloudPostProcessingProvider.OpenAi, "sk-test"));
    var byokResult = await byok.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi, "gpt-6.1-terra"));
    Assert(byokResult.Model == "gpt-6.1-terra", "BYOK route did not report its model");

    var id = Guid.NewGuid();
    var customCredentials = new MemoryCredentialSource();
    customCredentials.Set(CloudPostProcessingProvider.Custom, "custom-secret", id);
    using var custom = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, OpenAiResponse("custom result")))),
        customCredentials);
    var customResult = await custom.ProcessAsync(Request(CloudPostProcessingProvider.Custom) with
    {
        CustomEndpoint = new(id, "https://endpoint.invalid/v1/chat/completions", "private-model"),
    });
    Assert(customResult.Model == "private-model", "custom route did not report its endpoint model");

    var cloudCredentials = new MemoryCredentialSource();
    cloudCredentials.SetLicense("license-secret", "device-safe");
    using var cloud = Service(
        new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, "{\"corrected\":\"cloud result\"}"))),
        cloudCredentials);
    var cloudResult = await cloud.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud) with
    {
        HyperWhisperCloudModel = "groq:openai/gpt-oss-120b",
    });
    // The `X-LLM-Model` value we sent, matching what macOS and Windows report.
    Assert(cloudResult.Model == "openai/gpt-oss-120b", "cloud route did not report its X-LLM-Model value");

    // ONE VOCABULARY. The backend sets an `X-LLM-Provider` RESPONSE header on
    // EVERY 200 — `servedLLMName(provider, model)`, a provider-prefixed DISPLAY
    // label, not a model id: the pair (groq, "openai/gpt-oss-120b") is served as
    // "groq-gpt-oss-120b". Reporting that as `model` would make the field speak
    // the catalog vocabulary for BYOK/local/custom runs and the backend's display
    // vocabulary for hosted ones. It is IGNORED here on purpose; a backend-side
    // reroute is invisible in this field until the backend exposes a served MODEL
    // ID of its own. See the open question on #314.
    using var served = Service(
        new StubHandler(_ =>
        {
            var message = Json(HttpStatusCode.OK, "{\"corrected\":\"cloud result\"}");
            message.Headers.TryAddWithoutValidation("X-LLM-Provider", " cerebras-gpt-oss-120b ");
            return Task.FromResult(message);
        }),
        cloudCredentials);
    var servedResult = await served.ProcessAsync(Request(CloudPostProcessingProvider.HyperWhisperCloud) with
    {
        HyperWhisperCloudModel = "groq:openai/gpt-oss-120b",
    });
    Assert(servedResult.Model == "openai/gpt-oss-120b",
        "cloud route reported the backend's served display label as the model id");

    using var failing = Service(
        new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))),
        ApiKey(CloudPostProcessingProvider.OpenAi, "sk-test"));
    var failed = await failing.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi, "gpt-6.1-terra"));
    Assert(!failed.WasApplied && failed.Model is null, "a failed run reported a model that never produced text");
}

static async Task TestRedirectFailure()
{
    var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
    {
        Headers = { Location = new Uri("https://attacker.invalid/steal") },
    }));
    using var service = Service(handler, ApiKey(CloudPostProcessingProvider.OpenAi, "secret"));
    var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.OpenAi));
    Assert(result.Failure?.Code == CloudPostProcessingFailureCode.RequestFailed, "redirect was accepted");
    Assert(handler.CallCount == 1, "credential-bearing request was replayed");
}

static CloudPostProcessingRequest Request(CloudPostProcessingProvider provider, string? model = null) =>
    new("raw words", "system prompt", "system info", provider, model);

static MemoryCredentialSource ApiKey(CloudPostProcessingProvider provider, string key)
{
    var source = new MemoryCredentialSource();
    source.Set(provider, key);
    return source;
}

static CloudPostProcessingService Service(StubHandler handler, IPostProcessingCredentialSource credentials) =>
    new(credentials, new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) });

static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
{
    Content = new StringContent(content, Encoding.UTF8, "application/json"),
};

static string OpenAiResponse(string content, string reason = "stop") =>
    JsonSerializer.Serialize(new { choices = new[] { new { message = new { content }, finish_reason = reason } } });

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// #2200: a mode saved on the old dotted id sent Mistral's own API id on the wire. The
// 2026-12 lineup review retired Mistral Medium 3.5, so both spellings now run
// mistral-small-latest.
static async Task TestMistralMediumSendsApiId()
{
    foreach (var saved in new[] { "mistral-medium-3.5", "mistral-medium-3-5" })
    {
        RequestSnapshot? sent = null;
        using var service = Service(
            new StubHandler(async request =>
            {
                sent = await RequestSnapshot.FromAsync(request);
                return Json(HttpStatusCode.OK, OpenAiResponse("<<CLEANED>>ok<<END>>"));
            }),
            ApiKey(CloudPostProcessingProvider.Mistral, "mistral-test"));
        var result = await service.ProcessAsync(Request(CloudPostProcessingProvider.Mistral, saved));
        Assert(sent is not null, $"{saved}: no Mistral request was sent");
        Assert(sent!.Uri.StartsWith("https://api.mistral.ai/", StringComparison.Ordinal), $"Mistral request went to {sent.Uri}");
        Assert(sent.Body.Contains("\"model\":\"mistral-small-latest\"", StringComparison.Ordinal), $"{saved}: Mistral body did not carry mistral-small-latest: {sent.Body}");
        Assert(result.Model == "mistral-small-latest", $"{saved}: Mistral route reported {result.Model}");
    }
}

sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handle;
    public int CallCount { get; private set; }

    public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : this((request, _) => handle(request)) { }
    public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) => _handle = handle;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CallCount++;
        return _handle(request, cancellationToken);
    }
}

sealed record RequestSnapshot(string Uri, string? Authorization, Dictionary<string, string> Headers, string Body)
{
    public static async Task<RequestSnapshot> FromAsync(HttpRequestMessage request)
    {
        var headers = request.Headers.ToDictionary(item => item.Key, item => string.Join(",", item.Value), StringComparer.OrdinalIgnoreCase);
        return new(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), headers,
            request.Content is null ? "" : await request.Content.ReadAsStringAsync());
    }
}

sealed class MemoryCredentialSource : IPostProcessingCredentialSource
{
    private readonly Dictionary<(CloudPostProcessingProvider, Guid?), PostProcessingCredential> _items = [];
    public void Set(CloudPostProcessingProvider provider, string key, Guid? id = null) => _items[(provider, id)] = new(ApiKey: key);
    public void SetLicense(string? license, string? device) => _items[(CloudPostProcessingProvider.HyperWhisperCloud, null)] = new(LicenseKey: license, DeviceId: device);
    public ValueTask<PostProcessingCredential?> GetCredentialAsync(CloudPostProcessingProvider provider, Guid? customEndpointId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_items.GetValueOrDefault((provider, customEndpointId)));
    }
}

sealed class ByteStore(byte[] bytes) : ICredentialStore
{
    public byte[] Bytes { get; set; } = bytes;
    public PlatformResult<byte[]?> Read(string resource, string account) => PlatformResult<byte[]?>.Success(Bytes);
    public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
    public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
}

sealed class DeviceIdentity : IDeviceIdentityProvider
{
    public PlatformResult<HyperWhisper.Platform.Abstractions.DeviceIdentity> GetDeviceIdentity() =>
        PlatformResult<HyperWhisper.Platform.Abstractions.DeviceIdentity>.Success(new("device-id", DeviceIdentitySource.StoredFallback));
}
