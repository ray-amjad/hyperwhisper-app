using System.Text.Json;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>
/// The cloud transcription preflight and the final error mapping, decided by
/// the shared core (<c>hw_net::preflight</c>, Rust-unification piece 11 part 2).
/// The app gathers the facts (is a key stored, is the account present) and
/// keeps its own error wording; the core decides which check blocks and which
/// error kind a provider failure becomes.
/// </summary>
/// <remarks>
/// Both .NET heads call it: Windows' <c>TranscriptionProviderFactory</c> and
/// <c>RustCoreMapping.MapTranscriptionError</c>, shared-dotnet's
/// <c>CloudTranscriptionService</c>. macOS calls the same functions from
/// <c>TranscriptionProviderRouter.swift</c> and <c>RustRetry.swift</c>. The
/// contract is <c>shared-conformance/cloud-preflight-vectors.json</c>.
/// </remarks>
public static partial class SharedCoreBridge
{
    /// <summary>
    /// Plan a cloud transcription from the credential facts. A null
    /// <paramref name="provider"/> means the mode's provider id did not parse;
    /// a null <paramref name="accountPresent"/> means the caller does not gate
    /// on the HyperWhisper account.
    /// </summary>
    internal static HwCloudPreflight CloudPreflightPlan(
        HwProvider? provider,
        bool apiKeyPresent,
        bool? accountPresent = null) =>
        HyperwhisperCoreMethods.CloudPreflightPlan(new HwCloudPreflightFacts(
            @provider: provider,
            @apiKeyPresent: apiKeyPresent,
            @accountPresent: accountPresent,
            @health: HwCloudPreflightHealth.NotChecked,
            @providerReady: null,
            @online: null));

    /// <summary>
    /// The user-facing kind (plus status, Retry-After and detail) of a final
    /// provider error. <paramref name="httpStatus"/> outside 0–65535 counts as
    /// unknown.
    /// </summary>
    internal static HwCloudErrorMapping CloudErrorMap(
        HwTranscriptionException error,
        int? httpStatus,
        bool insufficientCredits = false) =>
        HyperwhisperCoreMethods.CloudErrorMap(
            error,
            httpStatus is >= 0 and <= ushort.MaxValue ? (ushort)httpStatus.Value : null,
            insufficientCredits);

    /// <summary>
    /// The core provider for a shared-dotnet provider; null for a value this
    /// build does not define (the preflight's unknown provider).
    /// </summary>
    internal static HwProvider? CoreProvider(CloudTranscriptionProvider provider) => provider switch
    {
        CloudTranscriptionProvider.OpenAi => HwProvider.Openai,
        CloudTranscriptionProvider.Groq => HwProvider.Groq,
        CloudTranscriptionProvider.ElevenLabs => HwProvider.Elevenlabs,
        CloudTranscriptionProvider.Mistral => HwProvider.Mistral,
        CloudTranscriptionProvider.Grok => HwProvider.Grok,
        CloudTranscriptionProvider.Deepgram => HwProvider.Deepgram,
        CloudTranscriptionProvider.AssemblyAi => HwProvider.Assemblyai,
        CloudTranscriptionProvider.Soniox => HwProvider.Soniox,
        CloudTranscriptionProvider.Gemini => HwProvider.Gemini,
        CloudTranscriptionProvider.GeminiTranscribe => HwProvider.GeminiTranscribe,
        CloudTranscriptionProvider.AzureMai => HwProvider.AzureMai,
        CloudTranscriptionProvider.GoogleChirp => HwProvider.GoogleChirp,
        CloudTranscriptionProvider.HyperWhisperCloud => HwProvider.HyperWhisperCloud,
        CloudTranscriptionProvider.Meta => HwProvider.Meta,
        _ => null,
    };

    /// <summary>
    /// Replay <c>cloud-preflight-vectors.json</c> through the binding and return
    /// one line per mismatch (empty = all pass). <paramref name="platform"/> is
    /// the vector file's native column (<c>windows</c> or <c>dotnet</c>);
    /// <paramref name="nativeError"/> and <paramref name="nativeBlock"/> name
    /// the error case the calling app builds, so the app's own mapping is
    /// checked against that column too. <paramref name="nativeError"/> also
    /// returns the HTTP status and Retry-After the app reports, which must be
    /// the core's (both .NET heads pass them through unchanged).
    /// </summary>
    internal static IReadOnlyList<string> ReplayCloudPreflightVectors(
        string json,
        string platform,
        Func<HwTranscriptionException, int?, bool, (string Code, int? Status, int? RetryAfter)> nativeError,
        Func<HwCloudBlockReason, string> nativeBlock)
    {
        var mismatches = new List<string>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        foreach (var c in root.GetProperty("preflight").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var f = c.GetProperty("facts");
            var plan = HyperwhisperCoreMethods.CloudPreflightPlan(new HwCloudPreflightFacts(
                @provider: f.GetProperty("provider").ValueKind == JsonValueKind.Null
                    ? null
                    : VectorProvider(f.GetProperty("provider").GetString()!),
                @apiKeyPresent: f.GetProperty("apiKeyPresent").GetBoolean(),
                @accountPresent: OptBool(f.GetProperty("accountPresent")),
                @health: VectorHealth(f.GetProperty("health").GetString()!),
                @providerReady: OptBool(f.GetProperty("providerReady")),
                @online: OptBool(f.GetProperty("online"))));
            var expect = c.GetProperty("expect");
            string got, want;
            if (expect.TryGetProperty("ready", out var ready))
                want = $"ready {ready.GetProperty("provider").GetString()} {ready.GetProperty("credential").GetString()}";
            else
            {
                var blocked = expect.GetProperty("blocked");
                var provider = blocked.GetProperty("provider");
                want = $"blocked {(provider.ValueKind == JsonValueKind.Null ? "-" : provider.GetString())} {blocked.GetProperty("reason").GetString()}";
            }
            got = plan switch
            {
                HwCloudPreflight.Ready r => $"ready {VectorName(r.@provider)} {(r.@credential == HwCloudCredential.ApiKey ? "apiKey" : "account")}",
                HwCloudPreflight.Blocked b => $"blocked {(b.@provider is { } p ? VectorName(p) : "-")} {Camel(b.@reason.ToString())}",
                _ => "?",
            };
            if (got != want) mismatches.Add($"preflight '{name}': got {got}, want {want}");
        }

        foreach (var c in root.GetProperty("errors").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var error = VectorError(c.GetProperty("error"));
            int? http = c.GetProperty("httpStatus").ValueKind == JsonValueKind.Null ? null : c.GetProperty("httpStatus").GetInt32();
            var insufficient = c.GetProperty("insufficientCredits").GetBoolean();
            var mapping = CloudErrorMap(error, http, insufficient);
            var e = c.GetProperty("expect");
            var got = $"{Camel(mapping.@kind.ToString())} {mapping.@status?.ToString() ?? "-"} {mapping.@retryAfterSecs?.ToString() ?? "-"} {mapping.@detail ?? "-"}";
            var want = $"{e.GetProperty("kind").GetString()} {OptNumber(e.GetProperty("status"))} {OptNumber(e.GetProperty("retryAfterSecs"))} {(e.GetProperty("detail").ValueKind == JsonValueKind.Null ? "-" : e.GetProperty("detail").GetString())}";
            if (got != want) mismatches.Add($"error '{name}': got {got}, want {want}");
            var native = nativeError(error, http, insufficient);
            var wantNative = c.GetProperty("native").GetProperty(platform).GetString();
            if (native.Code != wantNative) mismatches.Add($"error '{name}': {platform} builds {native.Code}, want {wantNative}");
            var nativeNumbers = $"{native.Status?.ToString() ?? "-"} {native.RetryAfter?.ToString() ?? "-"}";
            var wantNumbers = $"{OptNumber(e.GetProperty("status"))} {OptNumber(e.GetProperty("retryAfterSecs"))}";
            // shared-dotnet never reads the HyperWhisper Cloud credit context,
            // so it has no credit-context status (402) to report.
            var readsCreditContext = platform != "dotnet" || !insufficient;
            if (readsCreditContext && nativeNumbers != wantNumbers) mismatches.Add($"error '{name}': {platform} reports status/retry-after {nativeNumbers}, want {wantNumbers}");
        }

        foreach (var row in root.GetProperty("blockErrors").EnumerateArray())
        {
            var want = row.GetProperty(platform);
            if (want.ValueKind == JsonValueKind.Null) continue;
            var reasonName = row.GetProperty("reason").GetString()!;
            var reason = Enum.GetValues<HwCloudBlockReason>().Single(r => Camel(r.ToString()) == reasonName);
            var got = nativeBlock(reason);
            if (got != want.GetString()) mismatches.Add($"block '{reasonName}': {platform} builds {got}, want {want.GetString()}");
        }
        return mismatches;
    }

    private static bool? OptBool(JsonElement v) => v.ValueKind == JsonValueKind.Null ? null : v.GetBoolean();

    private static string OptNumber(JsonElement v) => v.ValueKind == JsonValueKind.Null ? "-" : v.GetUInt64().ToString();

    private static string Camel(string pascal) => char.ToLowerInvariant(pascal[0]) + pascal[1..];

    private static readonly (string Name, HwProvider Provider)[] VectorProviders =
    [
        ("hyperWhisperCloud", HwProvider.HyperWhisperCloud), ("openai", HwProvider.Openai),
        ("groq", HwProvider.Groq), ("elevenlabs", HwProvider.Elevenlabs), ("mistral", HwProvider.Mistral),
        ("grok", HwProvider.Grok), ("deepgram", HwProvider.Deepgram), ("soniox", HwProvider.Soniox),
        ("assemblyai", HwProvider.Assemblyai), ("gemini", HwProvider.Gemini), ("azureMai", HwProvider.AzureMai),
        ("googleChirp", HwProvider.GoogleChirp), ("geminiTranscribe", HwProvider.GeminiTranscribe),
        ("geminiTranscribeLive", HwProvider.GeminiTranscribeLive), ("meta", HwProvider.Meta),
    ];

    private static HwProvider VectorProvider(string name) => VectorProviders.Single(p => p.Name == name).Provider;

    private static string VectorName(HwProvider provider) => VectorProviders.Single(p => p.Provider == provider).Name;

    private static HwCloudPreflightHealth VectorHealth(string name) =>
        Enum.GetValues<HwCloudPreflightHealth>().Single(h => Camel(h.ToString()) == name);

    private static HwTranscriptionException VectorError(JsonElement e) => e.GetProperty("type").GetString() switch
    {
        "unauthorized" => new HwTranscriptionException.Unauthorized(),
        "quotaExceeded" => new HwTranscriptionException.QuotaExceeded(),
        "fileTooLarge" => new HwTranscriptionException.FileTooLarge(),
        "rateLimited" => new HwTranscriptionException.RateLimited(
            e.GetProperty("retryAfterSecs").ValueKind == JsonValueKind.Null ? null : e.GetProperty("retryAfterSecs").GetUInt64()),
        "providerUnavailable" => new HwTranscriptionException.ProviderUnavailable(e.GetProperty("status").GetUInt16()),
        "noSpeech" => new HwTranscriptionException.NoSpeech(),
        "badRequest" => new HwTranscriptionException.BadRequest(e.GetProperty("status").GetUInt16(), e.GetProperty("message").GetString()!),
        "parse" => new HwTranscriptionException.Parse(e.GetProperty("message").GetString()!),
        var other => throw new InvalidDataException($"unknown error type {other}"),
    };
}
