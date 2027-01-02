using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HyperWhisper.LocalApi;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;
using HyperWhisper.TranscriptionRouting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Child mode for "process signals end the app" (issue #957): the harness
// re-launches itself with this flag to host a real listener in a process it
// can send a signal to.
if (args is [SignalChild.Mode, var signalRoot, var signalScenario])
{
    await SignalChild.HostUntilSignalledAsync(signalRoot, signalScenario);
    return;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("route parity", RouteParity),
    ("bearer auth and public health", Auth),
    ("origin guard runs on every route", OriginGuard),
    ("error codes match the shared closed set", ErrorCodeParity),
    ("bounded multipart transcription", Multipart),
    ("Windows JSON transcription contract", JsonTranscriptionContract),
    ("audio_base64 keeps the shared mime table and passes the raw mime_type on", Base64DeclaredMimeType),
    ("Windows JSON file source is private and bounded", JsonFileSecurity),
    ("Windows post-process application context contract", PostProcessContextContract),
    ("Windows endpoint contract snapshots and overrides", EndpointContractSnapshots),
    ("path traversal rejected", Traversal),
    ("request cancellation propagates", Cancellation),
    ("health reports actual bound port", HealthReportsBoundPort),
    ("bind fallback", BindFallback),
    ("private token persistence", TokenPersistence),
    ("private token regeneration invalidates old credential", TokenRegeneration),
    ("real loopback lifecycle", RealLoopbackLifecycle),
    ("real occupied-port fallback", RealOccupiedPortFallback),
    ("fallback failure is structured", FallbackFailure),
    ("fallback cancellation is structured", FallbackCancellation),
    ("cancelled stop cleans discovery", CancelledStopCleanup),
    ("double dispose is safe", DoubleDispose)
    ,("application backend errors are structured", ApplicationBackendErrors)
    ,("shutdown failure still cleans discovery", ShutdownFailureCleanup)
    ,("failed-start cleanup survives shutdown failure", FailedStartCleanup)
    ,("host options validate eagerly", HostOptionsValidation)
    ,("application backend resolves modes and vocabulary", ApplicationBackendModeRouting)
    ,("recording toggle records with the selected mode", ApplicationBackendToggleUsesSelectedMode)
    ,("a running /transcribe request holds its model, and lets go however it ends", TranscribeHoldsItsModel)
    ,("application backend validates mode catalogs", ApplicationBackendModeValidation)
    ,("mode wire contract matches the shared core", ApplicationBackendModeContract)
    ,("/transcribe runs the deterministic text passes", ApplicationBackendTextPasses)
    ,("/transcribe reports the cloud model that will run", ApplicationBackendCloudModelLabel)
    ,("/transcribe never runs another vendor's cloud model", ApplicationBackendForeignCloudModel)
    ,("legacy engine aliases fold onto a HyperWhisper Cloud tier", ApplicationBackendLegacyEngineAliases)
    ,("a written cloudProvider folds on create and on patch", ApplicationBackendModeWriteFoldsLegacyProvider)
    ,("PATCH clears nullable mode fields and leaves omitted fields alone", ModePatchNulls)
    ,("switching back from cloud restores the local model", RestoreLocalModel)
    ,("a mode body's model lands in the field of its engine", ApplicationBackendModelRoutesByEngine)
    ,("a local mode matches the catalog's capability keys", ApplicationBackendLocalModeMatchesCatalogKeys)
    ,("size limits and rejection messages match the shared core", SharedSizeLimits)
    ,("transcription failure table comes from the shared core", SharedTranscriptionFailures)
    ,("transcription failure code and message reach the wire", PortableTranscriptionFailuresReachTheWire)
    ,("a deleted mode_id is MODE_NOT_FOUND and an unknown Parakeet model is MODEL_NOT_FOUND, before any work", MissingModeAndModelAreNotFound)
    ,("a JSON route called with a non-JSON Content-Type is 400 INVALID_REQUEST", JsonContentTypeTests.JsonRoutesRefuseANonJsonContentType)
    ,("exactly one default mode, and its name is fixed", DefaultModeInvariant)
    ,("mode writes refresh the app and survive a page save", ModeWritesReachTheApp)
    ,("SIGTERM and SIGINT end a process hosting the Local API", SignalsEndTheProcess)
    ,("/recordings filters, counts and pages in SQL with the old match rule", () => InTokyo(RecordingsQueryRunsInSql))
    ,("/recordings reads since and until as UTC in every time zone", () => InTokyo(RecordingsSinceUntilAreUtc))
    ,("a non-WAV upload to a Parakeet mode reaches the daemon as a WAV whose wait scales", ParakeetNonWaveUploadIsConverted)
    ,("a Parakeet upload converts whatever the caller named it", ParakeetUploadConvertsWhateverItsName)
    ,("a busy workflow refuses a Parakeet upload before converting it", ParakeetUploadRefusedBusyBeforeConversion)
    ,("a converted upload whose first delete fails is still deleted", ConvertedUploadDeleteIsRetried)
    ,("a Cloud mode posted with no cloudProvider stores and runs on HyperWhisper Cloud; an empty or whitespace one is refused", ApplicationBackendBlankCloudProviderRunsHyperWhisperCloud)
    ,("head hooks are off by default and run after the guard and the bearer check", HeadHooks)
};
foreach (var test in tests)
{
    await test.Run();
    Console.WriteLine($"PASS {test.Name}");
}
Console.WriteLine($"{tests.Length}/{tests.Length} portable Local API tests passed.");

static async Task RouteParity()
{
    await using var fixture = await Fixture.Create();
    var endpoints = fixture.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        .Select(x => x.RoutePattern.RawText).Where(x => x is not null).ToHashSet(StringComparer.Ordinal);
    string[] expected = ["/health", "/models", "/modes", "/modes/{id}", "/recording/toggle", "/recording/cancel", "/transcribe", "/post-process", "/recordings", "/recordings/search", "/recordings/{id}"];
    foreach (var route in expected) Assert(endpoints.Contains(route), $"missing route {route}");
}

static async Task Auth()
{
    await using var fixture = await Fixture.Create();
    Assert((await fixture.Client.GetAsync("/health")).StatusCode == HttpStatusCode.OK, "health must be public");
    Assert((await fixture.Client.GetAsync("/models")).StatusCode == HttpStatusCode.Unauthorized, "missing bearer accepted");
    fixture.Client.DefaultRequestHeaders.Authorization = new("Bearer", "wrong");
    Assert((await fixture.Client.GetAsync("/models")).StatusCode == HttpStatusCode.Unauthorized, "wrong bearer accepted");
    fixture.Client.DefaultRequestHeaders.Authorization = new("Bearer", Fixture.Token);
    Assert((await fixture.Client.GetAsync("/models")).StatusCode == HttpStatusCode.OK, "valid bearer rejected");
}

/// <summary>
/// The DNS-rebind guard, on every route (issue #289).
///
/// The rejection is HTTP 403 with `INVALID_REQUEST`, exactly what macOS
/// returns, and it comes ahead of the bearer check — a rebound page must not
/// learn whether its token guess was right. `/health` is unauthenticated and is
/// still guarded, which is the case this head missed entirely.
/// </summary>
static async Task OriginGuard()
{
    await using var fixture = await Fixture.Create();
    fixture.Authenticate();

    // Every route, authenticated or not, sees the guard.
    foreach (var route in new[] { "/health", "/models", "/modes", "/recordings" })
    {
        using var rebound = new HttpRequestMessage(HttpMethod.Get, route);
        rebound.Headers.Host = "attacker.example";
        var response = await fixture.Client.SendAsync(rebound);
        Assert(response.StatusCode == HttpStatusCode.Forbidden, $"rebound Host reached {route}");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert(!document.RootElement.GetProperty("ok").GetBoolean()
            && document.RootElement.GetProperty("error").GetProperty("code").GetString() == LocalApiErrorCodes.InvalidRequest,
            $"guard rejection on {route} did not use the shared envelope");
    }

    // The guard runs BEFORE the bearer check: no token, still 403 not 401.
    using (var unauthenticated = new HttpRequestMessage(HttpMethod.Get, "/models"))
    {
        unauthenticated.Headers.Host = "attacker.example";
        Assert((await fixture.Client.SendAsync(unauthenticated)).StatusCode == HttpStatusCode.Forbidden,
            "an unauthenticated rebound request learned that its token was wrong");
    }

    // A cross-site Origin is rejected even when the Host header is right.
    using (var crossSite = new HttpRequestMessage(HttpMethod.Get, "/health"))
    {
        crossSite.Headers.Add("Origin", "https://attacker.example");
        Assert((await fixture.Client.SendAsync(crossSite)).StatusCode == HttpStatusCode.Forbidden, "cross-site Origin was accepted");
    }
    using (var crossSite = new HttpRequestMessage(HttpMethod.Get, "/health"))
    {
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert((await fixture.Client.SendAsync(crossSite)).StatusCode == HttpStatusCode.Forbidden, "cross-site Sec-Fetch-Site was accepted");
    }

    // A loopback caller on the bound port is allowed, by either name.
    foreach (var host in new[] { $"127.0.0.1:{Fixture.ConfiguredPort}", $"localhost:{Fixture.ConfiguredPort}" })
    {
        using var allowed = new HttpRequestMessage(HttpMethod.Get, "/health");
        allowed.Headers.Host = host;
        Assert((await fixture.Client.SendAsync(allowed)).StatusCode == HttpStatusCode.OK, $"loopback Host {host} was rejected");
    }

    // The right host on the WRONG port is a rebind against another listener.
    using (var wrongPort = new HttpRequestMessage(HttpMethod.Get, "/health"))
    {
        wrongPort.Headers.Host = $"127.0.0.1:{Fixture.ConfiguredPort + 1}";
        Assert((await fixture.Client.SendAsync(wrongPort)).StatusCode == HttpStatusCode.Forbidden, "the wrong port was accepted");
    }
}

/// <summary>
/// The head's constants are the shared closed set, no more and no less
/// (issue #289). A code outside it does not read as "unknown" to a macOS or MCP
/// client — its `Codable` enum fails, and the whole envelope becomes
/// undecodable, message included.
/// </summary>
static Task ErrorCodeParity()
{
    var shared = uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiAllErrorCodes()
        .Select(uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiErrorCodeWireValue).ToArray();
    Assert(shared.Length == 15, $"the shared closed set is {shared.Length} codes, not 15");
    Assert(LocalApiErrorCodes.All.SequenceEqual(shared, StringComparer.Ordinal),
        $"head codes drifted from the shared set: {string.Join(',', LocalApiErrorCodes.All)}");

    // The four codes this head used to emit are still out of the set, and so is
    // INTERNAL_ERROR — which stays declared, and unused, on purpose.
    foreach (var outside in new[] { "PAYLOAD_TOO_LARGE", "CANCELLED", "UNAUTHORIZED", "RECORDING_NOT_FOUND", LocalApiErrorCodes.InternalError })
    {
        Assert(!shared.Contains(outside, StringComparer.Ordinal), $"{outside} entered the closed set");
        Assert(uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiErrorCodeFromWireValue(outside) is null,
            $"{outside} decoded as a closed-set code");
    }
    return Task.CompletedTask;
}

/// <summary>
/// The `(code, message, hint)` table for a transcription failure is the shared
/// core's (issue #356 item 4). This head has no call site for it yet — routing
/// `PortableTranscriptionErrorCode` through it is the next phase — so what this
/// pins is the boundary itself: the regenerated C# binding compiles, the FFI
/// checksum matches the loaded `libhyperwhisper_core.so`, and the four cases
/// this head has to reach land on the codes the plan says they do.
/// </summary>
static Task SharedTranscriptionFailures()
{
    static uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureParams Params(
        string? provider = null, string? detail = null, string? hint = null) =>
        new(provider, detail, null, null, null, null, hint);

    static uniffi.hyperwhisper_core.HwLocalApiFailure Map(
        uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason reason,
        uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureParams parameters) =>
        uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiMapTranscriptionError(reason, parameters);

    static string Wire(uniffi.hyperwhisper_core.HwLocalApiErrorCode code) =>
        uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiErrorCodeWireValue(code);

    // The four `PortableTranscriptionErrorCode` values, and the code each one
    // reaches. All four collapse into a single fixed ENGINE_UNAVAILABLE string
    // on this head today, which is what the next phase removes.
    var portable = new[]
    {
        (uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.InvalidRequest, LocalApiErrorCodes.InvalidRequest),
        (uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.EngineUnavailable, LocalApiErrorCodes.EngineUnavailable),
        (uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.TranscriptionFailed, LocalApiErrorCodes.TranscriptionFailed),
        (uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.Cancelled, LocalApiErrorCodes.Timeout)
    };
    foreach (var (reason, expected) in portable)
    {
        var failure = Map(reason, Params(detail: "the workflow said so"));
        Assert(failure.httpStatus == 200, $"{reason} carries HTTP {failure.httpStatus}, not the mandated 200");
        Assert(Wire(failure.code) == expected, $"{reason} maps to {Wire(failure.code)}, not {expected}");
        Assert(LocalApiErrorCodes.All.Contains(Wire(failure.code), StringComparer.Ordinal),
            $"{reason} left the closed set with {Wire(failure.code)}");
        Assert(failure.message.Length > 0, $"{reason} produced an empty message");
    }

    // The interpolation slots render, and the hint is the crate's on a row that
    // does not name a product surface.
    var network = Map(
        uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.NetworkUnavailable,
        Params(detail: "connection reset", hint: "a hint this head made up"));
    Assert(network.message == "Network error: connection reset", $"network message drifted: {network.message}");
    Assert(network.hint == "Check connectivity and retry.", $"network hint drifted: {network.hint}");

    // `EngineUnavailable` interpolates BOTH slots mid-sentence. That is what
    // made Windows's `detail` bug visible: a head that passes a finished
    // sentence there stutters the provider name and repeats the row's own hint
    // inside the message (issue #356 item 4, review round 1). `detail` is raw
    // failure text — macOS's associated value, Windows's `ex.Message`, this
    // head's `PortableTranscriptionFailure.Message` — never a composed one.
    var engine = Map(
        uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.EngineUnavailable,
        Params(provider: "AssemblyAI", detail: "503 from the edge"));
    Assert(engine.message == "AssemblyAI is unavailable: 503 from the edge", $"engine message drifted: {engine.message}");
    Assert(engine.hint == "Try again later, or pick a different engine.", $"engine hint drifted: {engine.hint}");
    Assert(!engine.message.Contains(engine.hint!, StringComparison.Ordinal),
        "the EngineUnavailable message repeats its own hint; the detail slot is carrying a composed sentence");

    // And it is the head's on the three rows that do — the API-key location is
    // a different menu on every platform.
    var apiKey = Map(
        uniffi.hyperwhisper_core.HwLocalApiTranscriptionFailureReason.ApiKeyMissing,
        Params(provider: "OpenAI", hint: "Add the API key in the Model Library API keys manager."));
    Assert(apiKey.message == "API key for OpenAI is missing.", $"api-key message drifted: {apiKey.message}");
    Assert(apiKey.hint == "Add the API key in the Model Library API keys manager.",
        $"the platform hint did not pass through: {apiKey.hint}");

    return Task.CompletedTask;
}

/// <summary>
/// The two size caps and the two rejection messages are the shared core's, not
/// this head's (issue #375). macOS reads them from `hw-localapi` directly; this
/// head keeps literals and this test is what pins them.
///
/// Why literals rather than a call to `LocalApiMaxRequestBytes()`:
/// `PortableLocalApiOptions` is a positional record, and a C# optional-parameter
/// default must be a compile-time constant, which a method call is not. That is
/// not unanswerable — the parameters could become `long?`/`int?` defaulting to
/// `null` and resolve to `?? (long)LocalApiMaxRequestBytes()` in the body — and
/// it was considered and rejected on its merits, not on the compiler's:
///
/// - It changes the public property types on a shipped record, so every reader
///   of `options.MaxRequestBytes` (Kestrel's `Limits.MaxRequestBodySize`, the
///   `FormOptions` block, `Validate()`, five comparisons) and every construction
///   site changes with it, for zero behaviour change.
/// - Worse, it makes constructing a plain options record depend on the native
///   Rust library being loadable. Today `PortableLocalApiOptions` is pure data
///   and a caller that never starts a server never P/Invokes; afterwards, a
///   missing `libhyperwhisper_core.so` becomes a `DllNotFoundException` thrown
///   from a constructor.
///
/// Every value asserted below is read out of PRODUCTION: the record's own
/// defaults, the host constructor's defaults as the compiler recorded them, and
/// the messages taken off the wire from the real server. Retyping a number or a
/// string into this file would pin nothing — the copy would agree with Rust
/// while `PortableLocalApi.cs` quietly drifted.
///
/// Scope: this pins the shipped DEFAULTS, and the defaults are what ships — the
/// only construction site outside tests, `MainWindow.axaml.cs:890`, stops at the
/// port argument and passes no size arguments. A host that deliberately
/// overrides them is using a supported knob rather than drifting; what must hold
/// for such a host is that enforcement tracks the value it passed, which is what
/// the boundary assertions in part 3 check at the fixture's own small caps.
/// </summary>
static async Task SharedSizeLimits()
{
    var maxRequest = (long)uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiMaxRequestBytes();
    var maxUpload = (long)uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiMaxUploadBytes();
    Assert(maxUpload <= maxRequest, $"the shared upload cap {maxUpload} is above the request cap {maxRequest}");

    // 1. The options record's own defaults (PortableLocalApi.cs:18-19).
    //    Constructing the record is how those two literals get read.
    var defaults = new PortableLocalApiOptions(Fixture.Token);
    Assert(defaults.MaxRequestBytes == maxRequest,
        $"PortableLocalApiOptions.MaxRequestBytes is {defaults.MaxRequestBytes}, the shared core says {maxRequest}");
    Assert(defaults.MaxUploadBytes == maxUpload,
        $"PortableLocalApiOptions.MaxUploadBytes is {defaults.MaxUploadBytes}, the shared core says {maxUpload}");

    // 2. The second copy of both numbers, at LocalApiHost.cs:59-60. They are
    //    optional-parameter defaults with no property behind them, so read them
    //    back off the metadata where the compiler put them.
    //
    //    Every lookup below goes through an assertion rather than an indexer or
    //    `.Single()`. A rename used to surface here as a KeyNotFoundException and
    //    a second overload as an InvalidOperationException — exceptions that say
    //    nothing about what this test wanted, from a test whose whole job is to
    //    report drift in a sentence.
    var hostConstructors = typeof(PortableLocalApiHost).GetConstructors();
    Assert(hostConstructors.Length == 1,
        $"PortableLocalApiHost has {hostConstructors.Length} public constructors; this test reads the shipped size caps off the defaults of the single one. Point it at the intended overload rather than deleting the check.");
    var hostParameters = hostConstructors[0].GetParameters();
    var hostRequestBytes = ConstructorDefault(hostParameters, "maxRequestBytes");
    var hostUploadBytes = ConstructorDefault(hostParameters, "maxUploadBytes");
    Assert(hostRequestBytes == maxRequest,
        $"PortableLocalApiHost's maxRequestBytes default is {hostRequestBytes}, the shared core says {maxRequest}");
    Assert(hostUploadBytes == maxUpload,
        $"PortableLocalApiHost's maxUploadBytes default is {hostUploadBytes}, the shared core says {maxUpload}");

    // 3. The message strings, at all FIVE production sites that send one. They
    //    are literals inside PortableLocalApi.cs with no symbol to import, so the
    //    only honest way to read them is to make the production server say them.
    //    The fixture caps the request at Fixture.MaxRequestBytes and the upload
    //    at 4, so every rejection below costs a few kilobytes at most — and
    //    because those are per-host overrides rather than the shared constants,
    //    a refusal at 5 bytes also proves enforcement follows the configured
    //    option and not a hard-wired number.
    var requestTooLarge = uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiRequestTooLargeFailure();
    var uploadTooLarge = uniffi.hyperwhisper_core.HyperwhisperCoreMethods.LocalApiUploadTooLargeFailure();
    await using var fixture = await Fixture.Create(maxUpload: 4);
    fixture.Authenticate();

    // Over MaxRequestBytes: PortableLocalApi.cs:185 answers from Content-Length
    // alone. There is no Kestrel under TestServer, so the explicit check runs
    // rather than being pre-empted by server.Limits.MaxRequestBodySize.
    //
    // Exactly one byte over, not "comfortably over": the comparison is `>` and
    // the boundary is the thing that has to match macOS's `drain`, which pins
    // the same edge in `exactlyTheCapIsAccepted`.
    using var oversizedRequest = JsonContent(TranscribeBodyOfExactly(Fixture.MaxRequestBytes + 1));
    using var requestResponse = await fixture.Client.PostAsync("/transcribe", oversizedRequest);
    var requestMessage = await FailureMessage(requestResponse);
    await AssertBusinessFailure(requestResponse, LocalApiErrorCodes.InvalidRequest, "oversized request body");
    Assert(requestMessage == requestTooLarge.message,
        $"the request-limit message is \"{requestMessage}\", the shared core says \"{requestTooLarge.message}\"");

    // And the accepting side of that boundary. A body of exactly the cap is
    // taken by the size guard; it may well fail further in for some other
    // reason, so assert only that the size guard is not what answered. A `>=`
    // here would refuse a body every other head accepts.
    using var atCapRequest = JsonContent(TranscribeBodyOfExactly(Fixture.MaxRequestBytes));
    using var atCapResponse = await fixture.Client.PostAsync("/transcribe", atCapRequest);
    var atCapBody = await atCapResponse.Content.ReadAsStringAsync();
    Assert(!atCapBody.Contains(requestTooLarge.message, StringComparison.Ordinal),
        $"a body of exactly {Fixture.MaxRequestBytes} bytes was refused for its size; the cap is inclusive on every head");

    // Over MaxUploadBytes on the multipart part: PortableLocalApi.cs:193. The
    // accepting side of this boundary is the `Multipart` test, which sends
    // exactly four bytes and asserts the backend received them.
    using var oversizedUpload = new MultipartFormDataContent();
    oversizedUpload.Add(new ByteArrayContent([1, 2, 3, 4, 5]), "audio", "clip.wav");
    using var uploadResponse = await fixture.Client.PostAsync("/transcribe", oversizedUpload);
    var uploadMessage = await FailureMessage(uploadResponse);
    await AssertBusinessFailure(uploadResponse, LocalApiErrorCodes.InvalidRequest, "oversized multipart upload");
    Assert(uploadMessage == uploadTooLarge.message,
        $"the multipart upload-limit message is \"{uploadMessage}\", the shared core says \"{uploadTooLarge.message}\"");

    // Over the base64 expansion of MaxUploadBytes: PortableLocalApi.cs:245.
    // Twelve encoded characters against a ceiling of (4 + 2) / 3 * 4 == 8.
    using var oversizedBase64 = JsonContent(
        $$"""{"audio_base64":{{JsonSerializer.Serialize(Convert.ToBase64String(new byte[9]))}},"engine":"whisper","model":"base"}""");
    using var base64Response = await fixture.Client.PostAsync("/transcribe", oversizedBase64);
    var base64Message = await FailureMessage(base64Response);
    await AssertBusinessFailure(base64Response, LocalApiErrorCodes.InvalidRequest, "oversized base64 upload");
    Assert(base64Message == uploadTooLarge.message,
        $"the base64 upload-limit message is \"{base64Message}\", the shared core says \"{uploadTooLarge.message}\"");

    // Over MaxUploadBytes AFTER the decode: PortableLocalApi.cs:251. Its message
    // had no coverage at all, because the :245 pre-check answers first for any
    // payload big enough to be obviously oversized. Reaching :251 needs a string
    // the pre-check lets through: five bytes encode to exactly eight characters,
    // and the ceiling at maxUpload 4 is exactly eight — so this squeezes past
    // :245 and is refused by :251 with the decoded length.
    using var decodedTooLarge = JsonContent(
        $$"""{"audio_base64":{{JsonSerializer.Serialize(Convert.ToBase64String(new byte[5]))}},"engine":"whisper","model":"base"}""");
    using var decodedResponse = await fixture.Client.PostAsync("/transcribe", decodedTooLarge);
    var decodedMessage = await FailureMessage(decodedResponse);
    await AssertBusinessFailure(decodedResponse, LocalApiErrorCodes.InvalidRequest, "oversized decoded audio");
    Assert(decodedMessage == uploadTooLarge.message,
        $"the decoded upload-limit message is \"{decodedMessage}\", the shared core says \"{uploadTooLarge.message}\"");

    // Over MaxUploadBytes on the `file` path: PortableLocalApi.cs:340-341.
    // `JsonFileSecurity` already proves this refuses, but never checked what it
    // says. macOS used to leave `file` uncapped; that divergence was raised as
    // an open question and resolved as "cap macOS", so macOS now refuses the
    // same file with the same message (`TranscribeEndpoint.uploadCapRefusal`).
    // Both heads read it off `localApiUploadTooLargeFailure()`, and this is the
    // assertion that keeps the .NET half of that agreement honest.
    var oversizedPath = Path.Combine(fixture.AllowedRoot, "oversized-for-limits.wav");
    await File.WriteAllBytesAsync(oversizedPath, new byte[5]);
    using var oversizedFile = JsonContent(
        $$"""{"file":{{JsonSerializer.Serialize(oversizedPath)}},"engine":"whisper","model":"base"}""");
    using var fileResponse = await fixture.Client.PostAsync("/transcribe", oversizedFile);
    var fileMessage = await FailureMessage(fileResponse);
    await AssertBusinessFailure(fileResponse, LocalApiErrorCodes.InvalidRequest, "oversized file path");
    Assert(fileMessage == uploadTooLarge.message,
        $"the file-path upload-limit message is \"{fileMessage}\", the shared core says \"{uploadTooLarge.message}\"");
}

/// <summary>
/// One constructor default of <c>PortableLocalApiHost</c>, as a long.
///
/// Every failure mode reports what actually went wrong instead of throwing a
/// lookup exception: a renamed parameter lists the parameters that do exist, a
/// parameter that lost its default says so, and a retyped default names the type
/// it found. `LocalApiHost.cs:59-60` is the anchor.
/// </summary>
static long ConstructorDefault(System.Reflection.ParameterInfo[] parameters, string name)
{
    var parameter = parameters.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
    Assert(parameter is not null,
        $"PortableLocalApiHost has no '{name}' constructor parameter — it was renamed or removed. Its parameters are: {string.Join(", ", parameters.Select(candidate => candidate.Name))}. Update the anchor in SharedSizeLimits rather than deleting the check.");
    Assert(parameter!.HasDefaultValue,
        $"PortableLocalApiHost's '{name}' parameter no longer has a default value — this test reads the shipped cap off that default.");
    return parameter!.DefaultValue switch
    {
        long value => value,
        int value => value,
        _ => throw new InvalidOperationException(
            $"PortableLocalApiHost's '{name}' default is of type {parameter!.DefaultValue?.GetType().Name ?? "null"}, not an integer this test can compare against the shared core."),
    };
}

/// <summary>
/// A syntactically valid `/transcribe` JSON body of exactly <paramref name="bytes"/>
/// bytes, padded in the `model` field. All-ASCII, so the character count is the
/// `Content-Length` the size guard at `PortableLocalApi.cs:185` compares.
/// </summary>
static string TranscribeBodyOfExactly(int bytes)
{
    const string head = "{\"audio_base64\":\"AAAA\",\"engine\":\"whisper\",\"model\":\"";
    const string tail = "\"}";
    var padding = bytes - head.Length - tail.Length;
    if (padding < 0) throw new ArgumentOutOfRangeException(nameof(bytes), $"a body of {bytes} bytes is shorter than the {head.Length + tail.Length}-byte envelope");
    return head + new string('m', padding) + tail;
}

static async Task Multipart()
{
    await using var fixture = await Fixture.Create(maxUpload: 4);
    fixture.Authenticate();
    using var okay = new MultipartFormDataContent();
    okay.Add(new ByteArrayContent([1, 2, 3, 4]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "audio", "clip.wav");
    Assert((await fixture.Client.PostAsync("/transcribe", okay)).StatusCode == HttpStatusCode.OK, "valid upload failed");
    Assert(fixture.Backend.Upload?.Content.Length == 4, "backend did not receive bounded upload");
    using var large = new MultipartFormDataContent();
    large.Add(new ByteArrayContent([1, 2, 3, 4, 5]), "audio", "clip.wav");
    await AssertBusinessFailure(await fixture.Client.PostAsync("/transcribe", large), LocalApiErrorCodes.InvalidRequest, "large upload");
}

static async Task EndpointContractSnapshots()
{
    await using var fixture = await Fixture.Create();

    using (var health = JsonDocument.Parse(await fixture.Client.GetStringAsync("/health")))
    {
        AssertProperties(health.RootElement,
            "ok", "app_version", "api_version", "port", "pid", "providers", "post_processing_providers", "local_models");
        Assert(health.RootElement.GetProperty("api_version").GetInt32() == 1, "health API version drifted");
    }

    fixture.Authenticate();
    using (var models = JsonDocument.Parse(await fixture.Client.GetStringAsync("/models")))
        AssertProperties(models.RootElement, "ok", "models");
    using (var modes = JsonDocument.Parse(await fixture.Client.GetStringAsync("/modes")))
        AssertProperties(modes.RootElement, "ok", "modes");

    using (var postResponse = await fixture.Client.PostAsync("/post-process", JsonContent(
        """{"text":"hello","prompt":"Be concise","provider":"groq","model":"llama"}""")))
    using (var post = JsonDocument.Parse(await postResponse.Content.ReadAsStreamAsync()))
    {
        Assert(postResponse.StatusCode == HttpStatusCode.OK, "post-process override contract failed");
        AssertProperties(post.RootElement, "ok", "text", "provider", "model", "preset", "latency_ms", "post_processed");
        Assert(fixture.Backend.PostProcess is { Prompt: "Be concise", Provider: "groq", Model: "llama" },
            "post-process provider/model overrides were lost");
    }

    using (var recordings = JsonDocument.Parse(await fixture.Client.GetStringAsync(
        "/recordings?q=ray&since=2026-01-01T00:00:00Z&until=2026-01-02T00:00:00Z&limit=999")))
    {
        AssertProperties(recordings.RootElement, "ok", "total", "returned", "recordings");
        Assert(fixture.Backend.RecordingQuery is { Search: "ray", Limit: 500 }
            && fixture.Backend.RecordingQuery.Since is not null
            && fixture.Backend.RecordingQuery.Until is not null,
            "recording search/date/limit overrides drifted");
    }

    // `total` is the full match count and `returned` is the page, the meaning
    // macOS (a separate count fetch) and Windows (`matches.Count`) publish. The
    // snapshot above cannot see the difference because the fake returns no rows,
    // which is how the portable head shipped `total = returned = rows.Count`.
    var paged = new FakeBackend
    {
        Recordings =
        [
            new("11111111-1111-1111-1111-111111111111", "first", DateTime.UnixEpoch, 1.5, "hyper", "complete"),
            new("22222222-2222-2222-2222-222222222222", "second", DateTime.UnixEpoch, 2.5, "hyper", "complete"),
            new("33333333-3333-3333-3333-333333333333", "third", DateTime.UnixEpoch, 3.5, "hyper", "complete"),
        ],
    };
    await using var pagedFixture = await Fixture.Create(backend: paged);
    pagedFixture.Authenticate();
    foreach (var route in new[] { "/recordings?limit=2", "/recordings/search?limit=2" })
    {
        using var response = JsonDocument.Parse(await pagedFixture.Client.GetStringAsync(route));
        AssertProperties(response.RootElement, "ok", "total", "returned", "recordings");
        var total = response.RootElement.GetProperty("total").GetInt32();
        var returned = response.RootElement.GetProperty("returned").GetInt32();
        var recordings = response.RootElement.GetProperty("recordings");
        Assert(total == 3, $"{route} total is not the filtered match count: {total}");
        Assert(returned == 2, $"{route} returned is not the page size: {returned}");
        Assert(total > returned, $"{route} reported total == returned, so a client never pages");
        Assert(recordings.GetArrayLength() == returned, $"{route} returned does not match the page it sent");
        // The value of `total` changed; the response shape must not have.
        AssertProperties(recordings[0],
            "id", "text", "date", "duration", "mode", "status", "postProcessedText",
            "transcribedText", "transcriptionProvider", "postProcessingProvider", "audioFilePath");
    }

    // A page the limit did not truncate still reports them equal.
    using (var whole = JsonDocument.Parse(await pagedFixture.Client.GetStringAsync("/recordings?limit=10")))
    {
        Assert(whole.RootElement.GetProperty("total").GetInt32() == 3
            && whole.RootElement.GetProperty("returned").GetInt32() == 3,
            "an untruncated page should report total == returned");
    }
}

// Issue #1087. `/recordings` loaded the whole Transcripts table and filtered it
// in LINQ; filter, count and limit now run in SQL. The match rule must not
// move: `Contains(q, OrdinalIgnoreCase)` over Text and TranscribedText only,
// and `total` is every match, not the page. The reference below is the
// pre-#1087 code, verbatim except the UTC parse of #1196, so every case is
// also checked against it.
static async Task RecordingsQueryRunsInSql()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(new ModeRepository(database), history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    string[] texts =
    [
        "abc one", "xABCx two", "aBc three", "plain", "100% sure", "1000 sure", "snake_case", "snakeXcase",
        @"back\slash", "backslash", "école", "ÉCOLE", "ecole", "straße", "日本語のテスト", "kis", "kıs",
    ];
    for (var i = 0; i < texts.Length; i++)
        await history.AddAsync(new() { Text = texts[i], Date = day.AddHours(i), Status = HyperWhisper.Data.Entities.TranscriptStatus.Completed });
    await history.AddAsync(new() { Text = "raw only", TranscribedText = "raw ABC", Date = day.AddHours(30), RecordingId = Guid.NewGuid() });
    await history.AddAsync(new() { Text = "post only", PostProcessedText = "abc is not searched here", Date = day.AddHours(31) });

    async Task<(int Total, string[] Texts)> Get(string url)
    {
        using var document = JsonDocument.Parse(await fixture.Client.GetStringAsync(url));
        var root = document.RootElement;
        var page = root.GetProperty("recordings").EnumerateArray().Select(item => item.GetProperty("text").GetString()!).ToArray();
        Assert(root.GetProperty("returned").GetInt32() == page.Length, $"{url}: returned is not the page length");
        return (root.GetProperty("total").GetInt32(), page);
    }

    async Task<(int Total, string[] Texts)> Reference(string? q, string? sinceText, string? untilText, int limit)
    {
        _ = DateTime.TryParse(sinceText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var since);
        _ = DateTime.TryParse(untilText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var until);
        IEnumerable<HyperWhisper.Data.Entities.Transcript> rows = await history.ListAsync();
        if (!string.IsNullOrWhiteSpace(q)) rows = rows.Where(item => item.Text.Contains(q, StringComparison.OrdinalIgnoreCase) || (item.TranscribedText?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        if (since != default) rows = rows.Where(item => item.Date >= since);
        if (until != default) rows = rows.Where(item => item.Date <= until);
        var matches = rows.ToList();
        return (matches.Count, matches.Take(limit).Select(item => item.Text).ToArray());
    }

    (string? Q, string? Since, string? Until, int Limit, int ExpectedTotal)[] cases =
    [
        ("ABC", null, null, 1, 4),            // case-insensitive, TranscribedText too, never PostProcessedText; total past limit
        ("abc", null, null, 50, 4),
        ("%", null, null, 50, 1),             // LIKE metacharacters are literal
        ("_", null, null, 50, 1),
        ("e_c", null, null, 50, 1),           // not snakeXcase
        ("\\", null, null, 50, 1),
        ("ÉCOLE", null, null, 50, 2),         // non-ASCII folds like OrdinalIgnoreCase, not like ASCII-only LIKE
        ("é", null, null, 50, 2),
        ("STRASSE", null, null, 50, 0),       // ordinal, so no ß expansion
        ("日本", null, null, 50, 1),
        ("kis", null, null, 50, 1),           // dotless ı is not i under OrdinalIgnoreCase
        (" abc", null, null, 50, 1),          // the term is not trimmed: only "raw ABC"
        ("\0", null, null, 50, 0),            // SQLite cuts a LIKE pattern at NUL, so "%\0%" must not become "%" (#1198)
        ("   ", null, null, 3, texts.Length + 2),
        (null, "2026-01-01T02:00:00Z", "2026-01-01T04:00:00Z", 50, 3), // since/until are inclusive
        ("abc", "2026-01-01T01:00:00Z", "2026-01-01T02:00:00Z", 50, 2),
        ("ABC", "2026-01-01T01:00:00Z", null, 1, 3),
        (null, null, "2026-01-01T00:00:00Z", 50, 1),
    ];
    foreach (var (q, since, until, limit, expectedTotal) in cases)
    {
        var url = $"/recordings/search?limit={limit}"
            + (q is null ? "" : $"&q={Uri.EscapeDataString(q)}")
            + (since is null ? "" : $"&since={Uri.EscapeDataString(since)}")
            + (until is null ? "" : $"&until={Uri.EscapeDataString(until)}");
        var actual = await Get(url);
        var expected = await Reference(q, since, until, limit);
        Assert(actual.Total == expected.Total && actual.Texts.SequenceEqual(expected.Texts),
            $"{url}: [{string.Join('|', actual.Texts)}] total {actual.Total} differs from the pre-#1087 rule [{string.Join('|', expected.Texts)}] total {expected.Total}");
        // since/until are read as UTC (#1196), so the totals hold in every time zone.
        Assert(actual.Total == expectedTotal, $"{url}: total {actual.Total}, expected {expectedTotal}");
    }

    var newest = await Get("/recordings?q=ABC&limit=1");
    Assert(newest.Texts is ["raw only"], "the page is not the newest match first");
    Assert(!(await fixture.Client.GetStringAsync("/recordings?q=ABC&limit=1")).Contains("recordingId", StringComparison.OrdinalIgnoreCase),
        "a recording answer holds the internal recording id");
}

// Issue #1196. History dates are stored in UTC, so `since`/`until` must be read
// as UTC too. Parsing with AssumeUniversal alone gave local clock digits, and
// on a UTC+9 machine `since=00:00Z` filtered from 09:00 UTC. Under UTC it
// passes either way, and CI runs with TZ unset, so InTokyo forces the zone.
static async Task RecordingsSinceUntilAreUtc()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(new ModeRepository(database), history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    await history.AddAsync(new() { Text = "aug31 20z", Date = new DateTime(2026, 8, 31, 20, 0, 0, DateTimeKind.Utc) });
    await history.AddAsync(new() { Text = "sep01 03z", Date = new DateTime(2026, 9, 1, 3, 0, 0, DateTimeKind.Utc) });
    await history.AddAsync(new() { Text = "sep01 12z", Date = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc) });

    async Task<string[]> Texts(string query)
    {
        using var document = JsonDocument.Parse(await fixture.Client.GetStringAsync($"/recordings?{query}"));
        return document.RootElement.GetProperty("recordings").EnumerateArray()
            .Select(item => item.GetProperty("text").GetString()!).Order(StringComparer.Ordinal).ToArray();
    }

    (string Query, string[] Expected)[] cases =
    [
        ("since=2026-09-01T00:00:00Z", ["sep01 03z", "sep01 12z"]),
        ("until=2026-09-01T06:00:00Z", ["aug31 20z", "sep01 03z"]),
        ("since=2026-09-01T00:00:00Z&until=2026-09-01T06:00:00Z", ["sep01 03z"]),
        ($"since={Uri.EscapeDataString("2026-09-01T09:00:00+09:00")}", ["sep01 03z", "sep01 12z"]),
        ("since=2026-09-01T00:00:00", ["sep01 03z", "sep01 12z"]), // no designator is UTC, not local
    ];
    foreach (var (query, expected) in cases)
    {
        var actual = await Texts(query);
        Assert(actual.SequenceEqual(expected),
            $"/recordings?{query} under {TimeZoneInfo.Local.Id}: [{string.Join('|', actual)}], expected [{string.Join('|', expected)}]");
    }
}

// Runs a #1196 test with the process local zone forced to UTC+9, whatever TZ
// the caller has, so the UTC-parse checks can never pass vacuously under UTC.
static async Task InTokyo(Func<Task> test)
{
    var previous = Environment.GetEnvironmentVariable("TZ");
    Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
    TimeZoneInfo.ClearCachedData();
    if (OperatingSystem.IsWindows()) ForceWindowsLocalZone("Tokyo Standard Time");
    try
    {
        Assert(TimeZoneInfo.Local.BaseUtcOffset == TimeSpan.FromHours(9),
            $"could not force the local zone to Asia/Tokyo: it is {TimeZoneInfo.Local.Id} {TimeZoneInfo.Local.BaseUtcOffset}");
        await test();
    }
    finally
    {
        Environment.SetEnvironmentVariable("TZ", previous);
        TimeZoneInfo.ClearCachedData();
    }
}

// Issue #356: the shared table folds an alias it does not know, and any
// ";codecs=" parameter, into "audio/wav". That stays as it is, because Linux
// reads ContentType and FileName. The caller's raw mime_type rides along in the
// additive DeclaredMimeType, which only the Windows backend reads.
static async Task Base64DeclaredMimeType()
{
    await using var fixture = await Fixture.Create();
    fixture.Authenticate();
    (string? Mime, string FileName, string ContentType)[] cases =
    [
        ("audio/webm;codecs=opus", "local-api-upload.wav", "audio/wav"),
        ("audio/aac", "local-api-upload.wav", "audio/wav"),
        ("audio/webm", "local-api-upload.webm", "audio/webm"),
        ("audio/x-m4a", "local-api-upload.m4a", "audio/mp4"),
        (null, "local-api-upload.wav", "audio/wav"),
    ];
    foreach (var (mime, fileName, contentType) in cases)
    {
        var mimeField = mime is null ? "" : $",\"mime_type\":{JsonSerializer.Serialize(mime)}";
        using var body = new StringContent(
            $"{{\"audio_base64\":\"AQIDBA==\",\"engine\":\"whisper\",\"model\":\"base\"{mimeField}}}",
            Encoding.UTF8, "application/json");
        using var response = await fixture.Client.PostAsync("/transcribe", body);
        var upload = fixture.Backend.Upload;
        Assert(response.StatusCode == HttpStatusCode.OK && upload is not null, $"mime_type '{mime}' was not transcribed");
        Assert(upload!.FileName == fileName && upload.ContentType == contentType,
            $"mime_type '{mime}' changed the shared name/type: {upload.FileName} {upload.ContentType}");
        Assert(upload.DeclaredMimeType == mime,
            $"mime_type '{mime}' reached the backend as DeclaredMimeType '{upload.DeclaredMimeType}'");
    }
}

// Windows reads the local zone from the OS, not from TZ, so a runner in UTC
// stays in UTC. Plant the zone in the runtime's own local-zone cache instead.
// It is process-only, never touches the machine's zone, and the caller's
// ClearCachedData drops it again. If the runtime renames the cache, the
// offset Assert in InTokyo fails loudly rather than passing under UTC.
static void ForceWindowsLocalZone(string windowsZoneId)
{
    if (TimeZoneInfo.Local.BaseUtcOffset == TimeZoneInfo.FindSystemTimeZoneById(windowsZoneId).BaseUtcOffset) return;
    const System.Reflection.BindingFlags privateStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    const System.Reflection.BindingFlags privateInstance = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    var cache = typeof(TimeZoneInfo).GetField("s_cachedData", privateStatic)?.GetValue(null);
    var local = cache?.GetType().GetField("_localTimeZone", privateInstance);
    local?.SetValue(cache, TimeZoneInfo.FindSystemTimeZoneById(windowsZoneId));
}

static void AssertProperties(JsonElement element, params string[] expected)
{
    var actual = element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
    Assert(actual.SequenceEqual(expected.Order(StringComparer.Ordinal)),
        $"contract properties drifted: {string.Join(',', actual)}");
}

static async Task JsonTranscriptionContract()
{
    await using var fixture = await Fixture.Create();
    fixture.Authenticate();
    const string body = """
    {
      "audio_base64":"AQIDBA==",
      "mime_type":"audio/wav",
      "engine":"whisperLocal",
      "model":"base",
      "language":"en",
      "applicationContext":{
        "processName":"code",
        "windowTitle":"Contract test",
        "category":"Code Editor",
        "browserTabTitle":null,
        "browserHost":null,
        "focusedElementType":"text",
        "focusedContent":"bounded context",
        "textFormat":"code",
        "appType":"code",
        "appTypeConfidence":"strong",
        "appTypeSource":"localApi",
        "screenOCRText":"visible words"
      }
    }
    """;
    using var response = await fixture.Client.PostAsync("/transcribe", new StringContent(body, Encoding.UTF8, "application/json"));
    Assert(response.StatusCode == HttpStatusCode.OK, "Windows JSON transcription request failed");
    using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    var root = json.RootElement;
    string[] exact = ["ok", "text", "engine", "model", "language", "timings", "latency_ms"];
    Assert(root.EnumerateObject().Select(item => item.Name).Order().SequenceEqual(exact.Order()), "transcription response drifted from Windows shape");
    Assert(root.GetProperty("text").GetString() == "hello" && !root.TryGetProperty("result", out _), "legacy nested response leaked into Windows contract");
    Assert(root.GetProperty("timings").GetProperty("load_ms").GetInt32() == 1, "Windows timing fields changed");
    Assert(fixture.Backend.Upload?.Content.Span.SequenceEqual(new byte[] { 1, 2, 3, 4 }) == true, "base64 audio bytes changed");
    Assert(fixture.Backend.Upload?.Engine == "whisperLocal" && fixture.Backend.Upload.Model == "base", "engine/model overrides were lost");
    var context = fixture.Backend.Upload?.ApplicationContext?.ToSnapshot();
    Assert(context?.ProcessName == "code" && context.ScreenOcrText == "visible words", "applicationContext was not propagated");

    using var timestampRequest = new StringContent(
        """{"audio_base64":"AQIDBA==","engine":"whisperLocal","model":"base","timestamp_granularities":["segment","word"]}""",
        Encoding.UTF8,
        "application/json");
    using var timestampResponse = await fixture.Client.PostAsync("/transcribe", timestampRequest);
    using var timestampJson = JsonDocument.Parse(await timestampResponse.Content.ReadAsStreamAsync());
    Assert(timestampResponse.StatusCode == HttpStatusCode.OK
        && fixture.Backend.Upload?.TimestampGranularities?.SequenceEqual(["segment", "word"]) == true,
        "timestamp granularities were not propagated to the backend");
    Assert(timestampJson.RootElement.GetProperty("raw_text").GetString() == "hello"
        && timestampJson.RootElement.GetProperty("segments")[0].GetProperty("text").GetString() == "hello"
        && timestampJson.RootElement.GetProperty("words")[0].GetProperty("word").GetString() == "hello",
        "timestamp response omitted the mac-compatible raw/segment/word shape");

    using var both = new StringContent("""{"file":"/tmp/a.wav","audio_base64":"AQ==","engine":"whisper","model":"base"}""", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PostAsync("/transcribe", both)).StatusCode == HttpStatusCode.BadRequest, "file plus base64 was accepted");
    using var missingEngine = new StringContent("""{"audio_base64":"AQ=="}""", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PostAsync("/transcribe", missingEngine)).StatusCode == HttpStatusCode.BadRequest, "request without mode_id/engine was accepted");
    using var invalid = new StringContent("""{"audio_base64":"%%%","engine":"whisper","model":"base"}""", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PostAsync("/transcribe", invalid)).StatusCode == HttpStatusCode.BadRequest, "invalid base64 was accepted");
    var tooManyBytes = Convert.ToBase64String(new byte[1025]);
    using var oversized = JsonContent($$"""{"audio_base64":{{JsonSerializer.Serialize(tooManyBytes)}},"engine":"whisper","model":"base"}""");
    await AssertBusinessFailure(await fixture.Client.PostAsync("/transcribe", oversized), LocalApiErrorCodes.InvalidRequest, "oversized base64 audio");
}

static async Task JsonFileSecurity()
{
    await using var fixture = await Fixture.Create(maxUpload: 4);
    fixture.Authenticate();
    var allowed = Path.Combine(fixture.AllowedRoot, "clip.wav");
    await File.WriteAllBytesAsync(allowed, [1, 2, 3, 4]);
    using var valid = JsonContent($$"""{"file":{{JsonSerializer.Serialize(allowed)}},"engine":"whisper","model":"base"}""");
    Assert((await fixture.Client.PostAsync("/transcribe", valid)).StatusCode == HttpStatusCode.OK, "allowed private file failed");
    Assert(fixture.Backend.Upload?.Content.Span.SequenceEqual(new byte[] { 1, 2, 3, 4 }) == true, "allowed file bytes changed");

    var outside = Path.Combine(Path.GetTempPath(), $"hyperwhisper-outside-{Guid.NewGuid():N}.wav");
    await File.WriteAllBytesAsync(outside, [1]);
    try
    {
        using var external = JsonContent($$"""{"file":{{JsonSerializer.Serialize(outside)}},"engine":"whisper","model":"base"}""");
        var externalResponse = await fixture.Client.PostAsync("/transcribe", external);
        Assert(externalResponse.StatusCode == HttpStatusCode.BadRequest && await HasFailureEnvelope(externalResponse), "outside file was accepted or leaked details");
        using var relative = JsonContent("""{"file":"../secret.wav","engine":"whisper","model":"base"}""");
        Assert((await fixture.Client.PostAsync("/transcribe", relative)).StatusCode == HttpStatusCode.BadRequest, "relative traversal was accepted");
        await File.WriteAllBytesAsync(allowed, [1, 2, 3, 4, 5]);
        using var large = JsonContent($$"""{"file":{{JsonSerializer.Serialize(allowed)}},"engine":"whisper","model":"base"}""");
        await AssertBusinessFailure(await fixture.Client.PostAsync("/transcribe", large), LocalApiErrorCodes.InvalidRequest, "oversized file");
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(fixture.AllowedRoot, "link.wav");
            File.CreateSymbolicLink(link, outside);
            using var symlink = JsonContent($$"""{"file":{{JsonSerializer.Serialize(link)}},"engine":"whisper","model":"base"}""");
            Assert((await fixture.Client.PostAsync("/transcribe", symlink)).StatusCode == HttpStatusCode.BadRequest, "symlink escape was accepted");
        }
    }
    finally { File.Delete(outside); }
}

/// <summary>
/// The four optional head hooks on <see cref="PortableLocalApiOptions"/>
/// (issue #356, Windows on the shared server). Linux sets none of them, so the
/// first half pins that they default to null; the second half pins where each
/// one runs when a head does set it.
/// </summary>
static async Task HeadHooks()
{
    var defaults = new PortableLocalApiOptions(Fixture.Token);
    Assert(defaults.AuthorizedRequestGate is null && defaults.IsAdditionalAllowedFile is null
        && defaults.VerifyOpenedFile is null && defaults.OriginRejected is null, "a head hook is on by default");

    var gateCalls = new List<string>();
    var rejected = 0;
    var outside = Path.Combine(Path.GetTempPath(), $"hyperwhisper-extra-{Guid.NewGuid():N}.wav");
    var refusedByHandle = Path.Combine(Path.GetTempPath(), $"hyperwhisper-refused-{Guid.NewGuid():N}.wav");
    await File.WriteAllBytesAsync(outside, [1, 2]);
    await File.WriteAllBytesAsync(refusedByHandle, [1, 2]);
    try
    {
        await using var fixture = await Fixture.Create(adjust: options => options with
        {
            AuthorizedRequestGate = async context =>
            {
                gateCalls.Add($"{context.Request.Method} {context.Request.Path}");
                if (context.Request.Method != "DELETE") return true;
                context.Response.StatusCode = 200;
                await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(context.Response,
                    """{"ok":false,"error":{"code":"ENGINE_UNAVAILABLE","message":"gated"}}""");
                return false;
            },
            IsAdditionalAllowedFile = path => path == outside || path == refusedByHandle,
            VerifyOpenedFile = stream => stream.Name != refusedByHandle,
            OriginRejected = _ => rejected++,
        });

        // /health is public and never reaches the gate.
        Assert((await fixture.Client.GetAsync("/health")).StatusCode == HttpStatusCode.OK, "health failed with hooks set");
        Assert(gateCalls.Count == 0, "the gate ran on /health");

        // An unauthenticated request stops at the bearer check, before the gate.
        Assert((await fixture.Client.DeleteAsync("/modes/x")).StatusCode == HttpStatusCode.Unauthorized, "gate ran before auth");
        Assert(gateCalls.Count == 0, "the gate saw an unauthenticated request");

        // A rebound request stops at the guard, and the guard reports it.
        using (var rebound = new HttpRequestMessage(HttpMethod.Get, "/models"))
        {
            rebound.Headers.Host = "attacker.example";
            Assert((await fixture.Client.SendAsync(rebound)).StatusCode == HttpStatusCode.Forbidden, "rebound request passed");
        }
        Assert(rejected == 1 && gateCalls.Count == 0, "OriginRejected was not told, or the gate saw a rebound request");

        fixture.Authenticate();
        Assert((await fixture.Client.GetAsync("/models")).StatusCode == HttpStatusCode.OK, "the gate refused a read");
        await AssertBusinessFailure(await fixture.Client.DeleteAsync("/modes/x"), LocalApiErrorCodes.EngineUnavailable, "gated delete");
        Assert(gateCalls.SequenceEqual(["GET /models", "DELETE /modes/x"]), $"gate calls were {string.Join(", ", gateCalls)}");

        // A file outside the roots that the head allows is read.
        using (var extra = JsonContent($$"""{"file":{{JsonSerializer.Serialize(outside)}},"engine":"whisper","model":"base"}"""))
            Assert((await fixture.Client.PostAsync("/transcribe", extra)).StatusCode == HttpStatusCode.OK, "an extra allowed file was refused");
        Assert(fixture.Backend.Upload?.Content.Span.SequenceEqual(new byte[] { 1, 2 }) == true, "extra file bytes changed");

        // The opened-file check refuses with the outside-the-roots answer.
        using (var refused = JsonContent($$"""{"file":{{JsonSerializer.Serialize(refusedByHandle)}},"engine":"whisper","model":"base"}"""))
        {
            var response = await fixture.Client.PostAsync("/transcribe", refused);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert(response.StatusCode == HttpStatusCode.BadRequest
                && document.RootElement.GetProperty("error").GetProperty("code").GetString() == LocalApiErrorCodes.FileNotAllowed,
                "a file the opened-file check refused was read");
        }
    }
    finally
    {
        File.Delete(outside);
        File.Delete(refusedByHandle);
    }
}

static async Task PostProcessContextContract()
{
    await using var fixture = await Fixture.Create();
    fixture.Authenticate();
    const string body = """
    {"text":"raw words","preset":"hyper","provider":"openai","model":"gpt-test",
     "applicationContext":{"processName":"terminal","appType":"terminal","screenOCRText":"prompt context"}}
    """;
    using var response = await fixture.Client.PostAsync("/post-process", new StringContent(body, Encoding.UTF8, "application/json"));
    Assert(response.StatusCode == HttpStatusCode.OK, "Windows post-process request failed");
    using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    // `post_processed` is part of the shape (issue #499). macOS declares it a
    // non-optional `Bool`, so a client sharing that decoder throws `keyNotFound`
    // on a body without it — which is what this head and Windows both sent.
    string[] exact = ["ok", "text", "provider", "model", "preset", "latency_ms", "post_processed"];
    Assert(json.RootElement.EnumerateObject().Select(item => item.Name).Order().SequenceEqual(exact.Order()), "post-process response drifted from Windows shape");
    Assert(json.RootElement.GetProperty("post_processed").ValueKind == JsonValueKind.True,
        "post_processed must be a real boolean and must be true when an LLM ran");
    Assert(fixture.Backend.PostProcess?.ApplicationContext?.ToSnapshot().AppType == "terminal", "post-process applicationContext was lost");

    // Drive the OTHER half through the real endpoint. Asserting only `true`
    // cannot distinguish a head that forwards `PostProcessResult.PostProcessed`
    // from one that writes a constant — and a wrongly-constant `true` is worse
    // than the missing key this issue is about, because it claims a rewrite
    // that never happened.
    fixture.Backend.PostProcessApplied = false;
    using (var skipped = await fixture.Client.PostAsync("/post-process", JsonContent("""{"text":"raw words","preset":"hyper"}""")))
    using (var skippedJson = JsonDocument.Parse(await skipped.Content.ReadAsStreamAsync()))
    {
        Assert(skipped.StatusCode == HttpStatusCode.OK, "a skipped post-process must still be HTTP 200");
        Assert(skippedJson.RootElement.EnumerateObject().Select(item => item.Name).Order().SequenceEqual(exact.Order()),
            "a skipped post-process must carry the same key set");
        Assert(skippedJson.RootElement.GetProperty("post_processed").ValueKind == JsonValueKind.False,
            "post_processed must be false when no LLM ran, not dropped and not true");
        Assert(skippedJson.RootElement.GetProperty("ok").GetBoolean(),
            "graceful degradation keeps ok:true for a provider failure — post_processed is the only signal");
    }
    fixture.Backend.PostProcessApplied = true;

    // The one exception (issue #1487, Ray inbox #298): no account key on a
    // HyperWhisper Cloud run is a configuration fault, refused with the same
    // MISSING_API_KEY envelope /transcribe gives for that mode.
    fixture.Backend.PostProcessCloudAccountMissing = true;
    using (var noKey = await fixture.Client.PostAsync("/post-process", JsonContent("""{"text":"raw words","prompt":"Translate to French"}""")))
    {
        await AssertBusinessFailure(noKey, LocalApiErrorCodes.MissingApiKey, "a Cloud run with no account key");
    }
    fixture.Backend.PostProcessCloudAccountMissing = false;

    using var conflicting = JsonContent("""{"text":"raw","preset":"hyper","prompt":"custom"}""");
    Assert((await fixture.Client.PostAsync("/post-process", conflicting)).StatusCode == HttpStatusCode.BadRequest,
        "mutually exclusive preset and prompt were accepted");
    using var missingSelector = JsonContent("""{"text":"raw","provider":"openai","model":"gpt-test"}""");
    Assert((await fixture.Client.PostAsync("/post-process", missingSelector)).StatusCode == HttpStatusCode.BadRequest,
        "post-process request without mode_id/preset/prompt was accepted");
}

static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

static async Task Traversal()
{
    await using var fixture = await Fixture.Create();
    fixture.Authenticate();
    using var form = new MultipartFormDataContent();
    form.Add(new ByteArrayContent([1]), "audio", "../secret.wav");
    Assert((await fixture.Client.PostAsync("/transcribe", form)).StatusCode == HttpStatusCode.BadRequest, "traversal filename accepted");
    using var windowsForm = new MultipartFormDataContent();
    windowsForm.Add(new ByteArrayContent([1]), "audio", "directory\\secret.wav");
    Assert((await fixture.Client.PostAsync("/transcribe", windowsForm)).StatusCode == HttpStatusCode.BadRequest, "Windows path filename accepted");
}

static async Task Cancellation()
{
    var backend = new FakeBackend { BlockTranscription = true };
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();
    using var form = new MultipartFormDataContent();
    form.Add(new ByteArrayContent([1]), "audio", "clip.wav");
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    try { _ = await fixture.Client.PostAsync("/transcribe", form, cts.Token); } catch (OperationCanceledException) { }
    await backend.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
}

static async Task BindFallback()
{
    var attempts = new List<int>();
    var result = await LocalApiBindFallback.BindAsync(1234, (port, _) =>
    {
        attempts.Add(port);
        return port == 1234 ? Task.FromException(new SocketException((int)SocketError.AddressAlreadyInUse)) : Task.CompletedTask;
    });
    Assert(result == 0 && attempts.SequenceEqual([1234, 0]), "did not fall back to ephemeral loopback port");
}

static async Task HealthReportsBoundPort()
{
    await using var app = PortableLocalApi.Build([], new PortableLocalApiOptions(Fixture.Token, 0), new FakeBackend());
    await app.StartAsync();
    var address = new Uri(app.Urls.Single());
    using var client = new HttpClient { BaseAddress = address };
    using var response = await client.GetAsync("/health");
    using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    Assert(address.Port != 0 && body.RootElement.GetProperty("port").GetInt32() == address.Port,
        "health returned the configured sentinel instead of the actual listener port");
}

static Task TokenPersistence()
{
    var files = new FakePrivateFiles();
    var store = new LocalApiTokenStore(files, "/config/local-api-token");
    var token = store.LoadOrCreate();
    Assert(token.Length == 43 && files.Restricted, "token was not generated into private storage");
    Assert(store.LoadOrCreate() == token, "stored token was not reused");
    files.Value = "weak";
    Assert(store.LoadOrCreate() != "weak", "malformed token was reused");
    return Task.CompletedTask;
}

static Task TokenRegeneration()
{
    var files = new FakePrivateFiles();
    var store = new LocalApiTokenStore(files, "/config/local-api-token");
    var original = store.LoadOrCreate();
    var replacement = store.Regenerate();
    Assert(original != replacement, "token regeneration retained the old credential");
    Assert(replacement == store.LoadOrCreate(), "replacement token was not persisted");
    Assert(!LocalApiTokenStore.Authorize($"Bearer {original}", replacement), "old token still matched replacement");
    Assert(LocalApiTokenStore.Authorize($"Bearer {replacement}", replacement), "replacement token was not accepted");
    return Task.CompletedTask;
}

static async Task RealLoopbackLifecycle()
{
    if (!OperatingSystem.IsLinux()) return;
    using var temp = new TempPaths();
    var files = new DiskPrivateFiles();
    await using var host = new PortableLocalApiHost(files, temp, new FakeBackend(), "1.2.3", preferredPort: 0);
    var state = await host.StartAsync();
    Assert(state.IsRunning && state.Port > 0, "real host did not start");
    var address = new Uri(state.BaseAddress!);
    Assert(address.Host == IPAddress.Loopback.ToString(), "listener was not IPv4 loopback-only");
    Assert(File.Exists(host.DiscoveryPath), "discovery was not written");
    Assert((File.GetUnixFileMode(host.DiscoveryPath) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0, "discovery is not 0600-equivalent");
    using var document = JsonDocument.Parse(await File.ReadAllTextAsync(host.DiscoveryPath));
    var root = document.RootElement;
    Assert(root.GetProperty("port").GetInt32() == state.Port, "discovery has wrong port");
    Assert(root.GetProperty("pid").GetInt32() == Environment.ProcessId, "discovery has wrong pid");
    Assert(root.GetProperty("app_version").GetString() == "1.2.3", "discovery has wrong version");
    var token = root.GetProperty("token").GetString()!;
    Assert(token.Length == 43, "discovery token is malformed");
    using var client = new HttpClient { BaseAddress = address };
    Assert((await client.GetAsync("/models")).StatusCode == HttpStatusCode.Unauthorized, "real listener accepted unauthenticated request");
    client.DefaultRequestHeaders.Authorization = new("Bearer", token);
    Assert((await client.GetAsync("/models")).StatusCode == HttpStatusCode.OK, "real listener rejected discovery token");
    Assert((await host.StartAsync()).Port == state.Port, "start was not idempotent");
    Assert(!(await host.StopAsync()).IsRunning && !File.Exists(host.DiscoveryPath), "stop did not clean discovery");
    Assert(!(await host.StopAsync()).IsRunning, "stop was not idempotent");
}

/// <summary>
/// Issue #957. `CreateSlimBuilder` registers `ConsoleLifetime`, which takes
/// SIGINT/SIGTERM/SIGQUIT, cancels the process exit and only stops the web
/// host — so the Linux app ignored `kill -TERM` while the Local API was on.
/// A child process hosts a real listener, gets the signal, and must exit; an
/// idle `Task.Delay` stands in for the Avalonia main loop. The child runs the
/// real `PortableLocalApiHost`, so its discovery file (port, pid, live token)
/// must be gone once the signal has ended it — also when the signal lands
/// during the discovery write or during StopAsync's drain, and the cleanup
/// must not outlive a normal StopAsync.
/// </summary>
static async Task SignalsEndTheProcess()
{
    static void AssertEmbeddedLifetime(Microsoft.AspNetCore.Builder.WebApplication app, string when)
    {
        var lifetimes = app.Services.GetServices<IHostLifetime>().ToArray();
        Assert(lifetimes.Length == 1, $"{when}: the embedded host registers {lifetimes.Length} IHostLifetime services, not 1");
        var lifetime = lifetimes[0].GetType().FullName;
        Assert(lifetime == "HyperWhisper.LocalApi.EmbeddedHostLifetime", $"{when}: the embedded host owns process signals through {lifetime}");
    }
    var options = new PortableLocalApiOptions(Fixture.Token, 0);
    await using (var app = PortableLocalApi.Build([], options, new FakeBackend()))
        AssertEmbeddedLifetime(app, "no configure callback");
    await using (var app = PortableLocalApi.Build([], options, new FakeBackend(), builder => builder.Host.UseConsoleLifetime()))
        AssertEmbeddedLifetime(app, "a callback that registers ConsoleLifetime");
    await using (var app = PortableLocalApi.Build([], options, new FakeBackend(), builder => builder.WebHost.UseTestServer()))
        AssertEmbeddedLifetime(app, "a callback that calls UseTestServer");
    if (!OperatingSystem.IsLinux()) return;
    await RunSignalChild("live", "SIGTERM", 15, discoveryRemains: false);
    await RunSignalChild("live", "SIGINT", 2, discoveryRemains: false);
    await RunSignalChild("write", "SIGTERM during the discovery write", 15, discoveryRemains: false);
    await RunSignalChild("drain", "SIGTERM during StopAsync's drain", 15, discoveryRemains: false);
    await RunSignalChild("stopped", "SIGTERM after a normal StopAsync", 15, discoveryRemains: true);
}

/// <summary>
/// The parent owns the child's data directory, so it is deleted however
/// the child ends — a signal, a crash before READY, or a timeout.
/// </summary>
static async Task RunSignalChild(string scenario, string name, int signal, bool discoveryRemains)
{
    var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-local-api-signal-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
        using var child = SignalChild.Start(root, scenario);
        try
        {
            string? line = null;
            using (var readyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                try
                {
                    do line = await child.StandardOutput.ReadLineAsync(readyDeadline.Token);
                    while (line is not null && !line.StartsWith("READY ", StringComparison.Ordinal));
                }
                catch (OperationCanceledException) { Assert(false, $"{name}: the child was not ready within 30 s"); }
            }
            Assert(line is not null, $"{name}: the child exited before it was ready");
            var ready = line!.Split(' ', 3);
            var discovery = ready[2];
            Assert(File.Exists(discovery), $"{name}: the discovery path was not on disk before the signal");
            if (ready[1] != "-")
            {
                using var client = new HttpClient { BaseAddress = new Uri(ready[1]) };
                Assert((await client.GetAsync("/health")).StatusCode == HttpStatusCode.OK, $"{name}: the child listener did not answer /health");
            }
            Assert(SignalChild.Send(child.Id, signal) == 0, $"{name}: kill() failed");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await child.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { Assert(false, $"{name} did not end a process hosting the Local API within 10 s"); }
            Assert(File.Exists(discovery) == discoveryRemains, discoveryRemains
                ? $"{name}: a signal cleanup outlived StopAsync and deleted a file it no longer owns"
                : $"{name} left the discovery file and its bearer token on disk");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); }
        }
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}

static async Task RealOccupiedPortFallback()
{
    using var occupied = new TcpListener(IPAddress.Loopback, 0);
    occupied.Start();
    var preferred = ((IPEndPoint)occupied.LocalEndpoint).Port;
    using var temp = new TempPaths();
    await using var host = new PortableLocalApiHost(new DiskPrivateFiles(), temp, new FakeBackend(), "1.0", preferred);
    var state = await host.StartAsync();
    Assert(state.IsRunning && state.Port != preferred, "occupied preferred port did not fall back");
}

static async Task FallbackFailure()
{
    using var temp = new TempPaths();
    var calls = 0;
    await using var host = new PortableLocalApiHost(new DiskPrivateFiles(), temp, new FakeBackend(), "1.0", 1234, applicationStarter: (_, _, _) =>
    {
        calls++;
        return calls == 1
            ? Task.FromException<Microsoft.AspNetCore.Builder.WebApplication>(new SocketException((int)SocketError.AddressAlreadyInUse))
            : Task.FromException<Microsoft.AspNetCore.Builder.WebApplication>(new InvalidOperationException("fallback failed"));
    });
    var state = await host.StartAsync();
    Assert(!state.IsRunning && state.Failure?.Code == "local_api.bind" && calls == 2, "fallback failure escaped structured state");
}

static async Task FallbackCancellation()
{
    using var temp = new TempPaths();
    using var cts = new CancellationTokenSource();
    var calls = 0;
    await using var host = new PortableLocalApiHost(new DiskPrivateFiles(), temp, new FakeBackend(), "1.0", 1234, applicationStarter: (_, _, _) =>
    {
        calls++;
        if (calls == 1) return Task.FromException<Microsoft.AspNetCore.Builder.WebApplication>(new SocketException((int)SocketError.AddressAlreadyInUse));
        cts.Cancel();
        return Task.FromCanceled<Microsoft.AspNetCore.Builder.WebApplication>(cts.Token);
    });
    var state = await host.StartAsync(cts.Token);
    Assert(!state.IsRunning && state.Failure?.Code == "local_api.cancelled" && calls == 2, "fallback cancellation escaped structured state");
}

static async Task CancelledStopCleanup()
{
    using var temp = new TempPaths();
    await using var host = new PortableLocalApiHost(new DiskPrivateFiles(), temp, new FakeBackend(), "1.0", 0);
    Assert((await host.StartAsync()).IsRunning, "host did not start");
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var state = await host.StopAsync(cts.Token);
    Assert(state.Failure?.Code == "local_api.cancelled" && !File.Exists(host.DiscoveryPath), "cancelled stop left discovery behind");
}

static async Task DoubleDispose()
{
    using var temp = new TempPaths();
    var host = new PortableLocalApiHost(new DiskPrivateFiles(), temp, new FakeBackend(), "1.0", 0);
    Assert((await host.StartAsync()).IsRunning, "host did not start");
    await host.DisposeAsync();
    await host.DisposeAsync();
    Assert(!File.Exists(host.DiscoveryPath), "double dispose left discovery behind");
}

static async Task ModeWritesReachTheApp()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    var files = new DiskPrivateFiles();
    var settings = new PortableSettingsService(files, paths);
    using var shell = new ApplicationShellViewModel(database, settings);
    await shell.InitializeAsync();
    var hyper = shell.Modes.Items.Single();
    var repository = new ModeRepository(database);
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    Task? reload = null;
    var backend = new ApplicationLocalApiBackend(repository, history, workflow, new EmptyCatalog(), files, paths, "1.0",
        modesChanged: () => reload = shell.ReloadModesAsync());

    async Task AssertReloaded(string step)
    {
        await (reload ?? throw new InvalidOperationException($"{step} did not notify the app"));
        reload = null;
        var stored = await repository.ListAsync();
        Assert(stored.Select(m => (m.Id, m.Name, m.Language, m.CustomInstructions, m.IsDefault))
            .SequenceEqual(shell.Modes.Items.Select(m => (m.Id, m.Name, m.Language, m.CustomInstructions, m.IsDefault))),
            $"{step} left the Modes page out of sync");
        Assert(shell.History.AvailableRetryModes.Select(m => m.Id).Order().SequenceEqual(stored.Select(m => m.Id).Order()),
            $"{step} left stale retry choices");
    }

    using var create = JsonDocument.Parse(ModeBody("ApiMode"));
    await backend.CreateModeAsync(create.RootElement, default);
    await AssertReloaded("POST");
    var created = shell.Modes.Items.Single(mode => mode.Name == "ApiMode");

    var id = hyper.Id.ToString("D");
    await backend.PatchModeAsync(id, JsonSerializer.SerializeToElement(new { language = "ja", customInstructions = "Keep names" }), default);
    await AssertReloaded("PATCH");
    var editor = shell.Modes.CreateEditor(shell.Modes.Selected);
    Assert(editor.Language == "ja", "the editor missed the API patch");
    editor.CustomVocabulary = "Kubernetes";
    await editor.SaveAsync();
    var saved = (await repository.ListAsync()).Single(mode => mode.Id == hyper.Id);
    Assert(saved.Language == "ja" && saved.CustomInstructions == "Keep names" && (saved.CustomVocabulary ?? []).SequenceEqual(["Kubernetes"]),
        "the page save reverted the API patch");

    Assert(await backend.DeleteModeAsync(id, default), "the API delete failed");
    await AssertReloaded("DELETE");
    Assert(shell.Modes.Selected?.Id == created.Id && settings.Get<string>("selectedModeId") == created.Id.ToString("D"),
        "the remembered selection still names the deleted mode");
    await shell.Modes.CreateEditor(shell.Modes.Selected).SaveAsync();
    Assert((await repository.ListAsync()).Single() is { IsDefault: true } remaining && remaining.Id == created.Id,
        "a page save brought the deleted mode back or moved the default");
    await backend.PatchModeAsync(id, JsonSerializer.SerializeToElement(new { language = "en" }), default);
    await backend.DeleteModeAsync(id, default);
    Assert(reload is null, "a missing-mode write notified the app");
}

// Issue #536. `PATCH /modes/{id}` is the documented write path, and its rules
// listed only non-empty / unique / normalize — so it could rename the default
// mode and flag a second one, leaving the editor showing a disabled Name field
// reading the new name above a caption saying it cannot be changed.
static async Task DefaultModeInvariant()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    // The full required body, not `{"name":…}`: `POST /modes` requires seven
    // keys (issue #356 Decision B), and a body missing them answers HTTP 200
    // carrying a failure envelope — which a status check alone reads as success.
    using var seed = new StringContent(ModeBody("Hyper"), Encoding.UTF8, "application/json");
    var seedResponse = await fixture.Client.PostAsync("/modes", seed);
    Assert(seedResponse.StatusCode == HttpStatusCode.OK && !await HasFailureEnvelope(seedResponse),
        "seed mode create failed");
    var theDefault = (await modes.ListAsync()).Single();
    Assert(theDefault.IsDefault, "the first mode in an empty store must be the default");

    using var second = new StringContent(ModeBody("Mine"), Encoding.UTF8, "application/json");
    var secondResponse = await fixture.Client.PostAsync("/modes", second);
    Assert(secondResponse.StatusCode == HttpStatusCode.OK && !await HasFailureEnvelope(secondResponse),
        "second mode create failed");
    var mine = (await modes.ListAsync()).Single(item => item.Id != theDefault.Id);
    Assert(!mine.IsDefault, "a second mode created with no isDefault took the flag");

    // 1. Renaming the default is refused.
    using var rename = new StringContent("{\"name\":\"Zebra\"}", Encoding.UTF8, "application/json");
    var renameResponse = await fixture.Client.PatchAsync($"/modes/{theDefault.Id:D}", rename);
    Assert(await HasFailureEnvelope(renameResponse), "the default mode was renamed through PATCH /modes");
    Assert((await modes.ListAsync()).Single(item => item.Id == theDefault.Id).Name == "Hyper",
        "the refused rename was written anyway");

    // 2. Every other mode still renames.
    using var ordinaryRename = new StringContent("{\"name\":\"Renamed\"}", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PatchAsync($"/modes/{mine.Id:D}", ordinaryRename)).StatusCode == HttpStatusCode.OK,
        "an ordinary mode could not be renamed");

    // 3. isDefault:true MOVES the flag rather than producing two defaults.
    using var promote = new StringContent("{\"isDefault\":true}", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PatchAsync($"/modes/{mine.Id:D}", promote)).StatusCode == HttpStatusCode.OK,
        "promoting a mode to default failed");
    var afterPromote = await modes.ListAsync();
    Assert(afterPromote.Count(item => item.IsDefault) == 1 && afterPromote.Single(item => item.IsDefault).Id == mine.Id,
        "two modes claim to be the default, so neither of them can be renamed");

    // 4. …and the mode that lost the flag becomes renameable again.
    using var nowAllowed = new StringContent("{\"name\":\"Free\"}", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PatchAsync($"/modes/{theDefault.Id:D}", nowAllowed)).StatusCode == HttpStatusCode.OK,
        "a mode that is no longer the default is still locked");

    // 5. Clearing the only default is refused.
    using var demote = new StringContent("{\"isDefault\":false}", Encoding.UTF8, "application/json");
    Assert(await HasFailureEnvelope(await fixture.Client.PatchAsync($"/modes/{mine.Id:D}", demote)),
        "the last default flag was cleared, leaving the app with no default mode");

    // 5b. Clearing the flag on a mode that does NOT hold it is a no-op, not a
    // promotion. Nothing here is refused — `theDefault` still carries the flag,
    // so the guard has no reason to object — which makes this the combination a
    // repair pass can silently get backwards: name the patched mode as the
    // shared plan's `preferred` and it takes the flag it just asked to give up,
    // moving the default off the mode that really holds it.
    using var demoteAnOrdinaryMode = new StringContent("{\"isDefault\":false}", Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PatchAsync($"/modes/{theDefault.Id:D}", demoteAnOrdinaryMode)).StatusCode == HttpStatusCode.OK,
        "clearing isDefault on a mode that is not the default was refused");
    var afterNoOp = await modes.ListAsync();
    Assert(afterNoOp.Count(item => item.IsDefault) == 1,
        "clearing isDefault on an ordinary mode did not leave exactly one default");
    Assert(afterNoOp.Single(item => item.IsDefault).Id == mine.Id,
        "clearing isDefault on an ordinary mode moved the default onto it");

    // 6. Deleting the default moves the flag instead of leaving none.
    Assert((await fixture.Client.DeleteAsync($"/modes/{mine.Id:D}")).StatusCode == HttpStatusCode.OK,
        "deleting the default mode failed");
    var afterDelete = await modes.ListAsync();
    Assert(afterDelete.Count == 1 && afterDelete.Single().IsDefault,
        "deleting the default mode left the remaining mode without the flag");
}

/// <summary>
/// A long MP3 sent to a Parakeet mode reaches the transcriber as a WAV whose
/// duration the daemon's own reader can see, so the reply wait scales instead
/// of staying at the fixed floor (issue #1572).
/// </summary>
/// <remarks>
/// Uses the REAL ffmpeg conversion (`DurableAudioImportService` over
/// `FfmpegAudioNormalizationService`, the Linux Transcribe File path) and the
/// REAL `WaveFileDuration` / `ComputeResponseTimeout` from
/// `ParakeetDaemonTranscriber`. Before the fix the transcriber received the
/// staged `local-api-<guid>.mp3`, whose duration reads as null, and the wait
/// was the 180 s floor for a 10-minute file.
/// </remarks>
static async Task ParakeetNonWaveUploadIsConverted()
{
    const double seconds = 600;
    var floor = ParakeetDaemonTimeouts.Default.Transcription;
    var sourceDirectory = Path.Combine(Path.GetTempPath(), $"hyperwhisper-1572-{Guid.NewGuid():N}");
    Directory.CreateDirectory(sourceDirectory);
    try
    {
        var mp3 = Path.Combine(sourceDirectory, "long.mp3");
        using (var ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            ArgumentList = { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi",
                "-i", $"sine=frequency=440:duration={seconds}", "-ac", "1", "-ar", "16000", "-b:a", "16k", mp3 },
            RedirectStandardError = true,
        })!)
        {
            var stderr = await ffmpeg.StandardError.ReadToEndAsync();
            await ffmpeg.WaitForExitAsync();
            Assert(ffmpeg.ExitCode == 0 && File.Exists(mp3), $"ffmpeg could not make the fixture MP3: {stderr}");
        }
        var mp3Bytes = await File.ReadAllBytesAsync(mp3);
        // The defect, measured: the daemon's own reader cannot see an MP3's length.
        Assert(ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, WaveFileDuration.TryReadSeconds(mp3)) == floor,
            "the fixture MP3 already scaled the wait; the test would prove nothing");

        using var paths = new TempPaths();
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);
        string[] Leftovers() => [.. Directory.EnumerateFiles(paths.RecordingsDirectory)
            .Select(Path.GetFileName)
            .Where(name => name!.StartsWith("local-api-", StringComparison.Ordinal)
                || name.StartsWith("import-", StringComparison.Ordinal)
                || name.StartsWith(".normalize-", StringComparison.Ordinal))!];
        static AudioUpload Upload(string name, byte[] bytes, string engine) =>
            new(name, "audio/mpeg", bytes, null, engine, null, "en");

        // 1. A long MP3 in a Parakeet mode: converted, the wait scales, the upload is gone.
        var probe = new WaveProbeTranscriber();
        using (var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), probe, history))
        {
            var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
                audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths));
            var result = await backend.TranscribeAsync(Upload("meeting.mp3", mp3Bytes, "parakeet"), CancellationToken.None);
            Assert(result.Text == "probed", "the converted upload did not transcribe");
            Assert(probe.Path is not null && probe.Path.EndsWith(".wav", StringComparison.Ordinal)
                && Path.GetFileName(probe.Path).StartsWith("import-", StringComparison.Ordinal),
                $"the Parakeet transcriber did not receive the converted WAV: {probe.Path}");
            Assert(probe.Seconds is { } read && Math.Abs(read - seconds) < 1,
                $"the converted WAV's duration did not read as {seconds} s: {probe.Seconds}");
            var wait = ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, probe.Seconds);
            Assert(wait > floor && wait == ParakeetDaemonTranscriber.ComputeResponseTimeout(floor, seconds),
                $"the Parakeet wait did not scale with a {seconds} s upload: {wait}");
            // The staged upload this backend created is deleted; the WAV is the
            // history audio, as the raw upload was before and as Transcribe File keeps it.
            var completed = (await history.ListAsync()).Single();
            Assert(completed.AudioFilePath == probe.Path && File.Exists(probe.Path),
                "the completed history row does not hold the converted WAV");
            Assert(Leftovers().SequenceEqual([Path.GetFileName(probe.Path)]),
                $"conversion left files behind: {string.Join(", ", Leftovers())}");
            await history.DeleteAsync(completed.Id);
            File.Delete(probe.Path!);
        }

        // 2. An undecodable "MP3": AUDIO_DECODE_FAILED at once, the transcriber never
        // runs, and nothing the backend or the converter created is left behind.
        var untouched = new WaveProbeTranscriber();
        using (var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), untouched, history))
        {
            var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
                audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths));
            var failure = await AssertThrowsAsync<LocalApiFailureException>(() =>
                backend.TranscribeAsync(Upload("broken.mp3", [1, 2, 3, 4, 5, 6, 7, 8], "parakeet"), CancellationToken.None).AsTask());
            Assert(failure.Code == LocalApiErrorCodes.AudioDecodeFailed && failure.HttpStatus == 200,
                $"a failed conversion did not answer AUDIO_DECODE_FAILED: {failure.Code} {failure.HttpStatus}");
            Assert(untouched.Path is null, "a failed conversion still reached the transcriber");
            Assert(Leftovers().Length == 0, $"a failed conversion left files behind: {string.Join(", ", Leftovers())}");
            Assert(!(await history.ListAsync()).Any(), "a failed conversion wrote a history row");
        }

        // 3. Cancelled mid-conversion: ffmpeg's caller sees the cancellation and the
        // staged upload is deleted.
        using (var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new WaveProbeTranscriber(), history))
        {
            var blocking = new BlockingNormalizer();
            var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
                audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths, normalizer: blocking));
            using var cancel = new CancellationTokenSource();
            var call = backend.TranscribeAsync(Upload("slow.m4a", mp3Bytes, "parakeet"), cancel.Token).AsTask();
            await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert(Leftovers().Length == 1, "the upload was not staged before conversion");
            cancel.Cancel();
            await AssertThrowsAsync<OperationCanceledException>(() => call);
            Assert(Leftovers().Length == 0, $"a cancelled conversion left the staged upload: {string.Join(", ", Leftovers())}");
        }

        // 4. Narrow scope: a WAV (by content, even under an odd name) in a Parakeet
        // mode and an MP3 in a Whisper mode both reach the transcriber unconverted.
        var wave = new byte[44 + 3200];
        "RIFF"u8.CopyTo(wave); "WAVE"u8.CopyTo(wave.AsSpan(8));
        foreach (var (name, bytes, engine) in new[] { ("clip.audio", wave, "parakeet"), ("song.mp3", mp3Bytes, "whisper") })
        {
            var passthrough = new WaveProbeTranscriber();
            using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), passthrough, history);
            var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
                audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths));
            var upload = new AudioUpload(name, "audio/mpeg", bytes, null, engine, engine == "whisper" ? "base" : null, "en");
            _ = await backend.TranscribeAsync(upload, CancellationToken.None);
            Assert(passthrough.Path is not null && Path.GetFileName(passthrough.Path).StartsWith("local-api-", StringComparison.Ordinal)
                && passthrough.Path.EndsWith(Path.GetExtension(name), StringComparison.Ordinal),
                $"{name} in a {engine} mode was converted: {passthrough.Path}");
            Assert(!Leftovers().Any(item => item.StartsWith("import-", StringComparison.Ordinal)), $"{name} produced a converted WAV");
        }
    }
    finally { Directory.Delete(sourceDirectory, recursive: true); }
}

/// <summary>
/// The caller's file name does not decide whether a Parakeet upload converts:
/// an MP3 posted as a browser `FormData` `blob` or with no name, and Opus,
/// AAC and MP4 audio, all reach the transcriber as a WAV whose length reads
/// correctly (#1572 review round 2).
/// </summary>
/// <remarks>
/// Real ffmpeg, as in <see cref="ParakeetNonWaveUploadIsConverted"/>. Before
/// the fix each of these was staged under the caller's extension (or
/// <c>.audio</c>/none) and `FfmpegAudioNormalizationService`'s Transcribe File
/// allowlist refused it as AUDIO_DECODE_FAILED before ffmpeg ran. Bytes ffmpeg
/// cannot decode must still fail with that code at once, under any name, and
/// leave nothing behind.
/// </remarks>
static async Task ParakeetUploadConvertsWhateverItsName()
{
    const double seconds = 5;
    var sourceDirectory = Path.Combine(Path.GetTempPath(), $"hyperwhisper-1572-names-{Guid.NewGuid():N}");
    Directory.CreateDirectory(sourceDirectory);
    try
    {
        async Task<byte[]> Encode(string file, params string[] codec)
        {
            var output = Path.Combine(sourceDirectory, file);
            var start = new System.Diagnostics.ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
            foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi",
                "-i", $"sine=frequency=440:duration={seconds}", "-ac", "1", "-ar", "48000" }) start.ArgumentList.Add(argument);
            foreach (var argument in codec) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(output);
            using var ffmpeg = System.Diagnostics.Process.Start(start)!;
            var stderr = await ffmpeg.StandardError.ReadToEndAsync();
            await ffmpeg.WaitForExitAsync();
            Assert(ffmpeg.ExitCode == 0 && File.Exists(output), $"ffmpeg could not make the fixture {file}: {stderr}");
            return await File.ReadAllBytesAsync(output);
        }
        var mp3 = await Encode("fixture.mp3", "-c:a", "libmp3lame", "-b:a", "32k");
        var opus = await Encode("fixture.opus", "-c:a", "libopus", "-b:a", "24k");
        var aac = await Encode("fixture.aac", "-c:a", "aac", "-b:a", "32k", "-f", "adts");
        var mp4 = await Encode("fixture.mp4", "-c:a", "aac", "-b:a", "32k");

        using var paths = new TempPaths();
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);
        string[] Leftovers() => [.. Directory.EnumerateFiles(paths.RecordingsDirectory)
            .Select(Path.GetFileName)
            .Where(name => name!.StartsWith("local-api-", StringComparison.Ordinal)
                || name.StartsWith("import-", StringComparison.Ordinal)
                || name.StartsWith(".normalize-", StringComparison.Ordinal))!];

        foreach (var (name, contentType, bytes) in new[]
        {
            ("blob", "application/octet-stream", mp3),
            ("", "audio/mpeg", mp3),
            ("voice.opus", "audio/ogg", opus),
            ("rec.aac", "audio/aac", aac),
            ("clip.mp4", "video/mp4", mp4),
        })
        {
            var probe = new WaveProbeTranscriber();
            using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), probe, history);
            var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
                audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths));
            var result = await backend.TranscribeAsync(
                new AudioUpload(name, contentType, bytes, null, "parakeet", null, "en"), CancellationToken.None);
            Assert(result.Text == "probed", $"'{name}' did not transcribe");
            Assert(probe.Path is not null && probe.Path.EndsWith(".wav", StringComparison.Ordinal)
                && Path.GetFileName(probe.Path).StartsWith("import-", StringComparison.Ordinal),
                $"'{name}' did not reach the Parakeet transcriber as the converted WAV: {probe.Path}");
            Assert(probe.Seconds is { } read && Math.Abs(read - seconds) < 0.5,
                $"'{name}' converted to a WAV whose duration did not read as {seconds} s: {probe.Seconds}");
            var completed = (await history.ListAsync()).Single();
            Assert(completed.AudioFilePath == probe.Path && Leftovers().SequenceEqual([Path.GetFileName(probe.Path)]),
                $"'{name}' left files other than the history WAV: {string.Join(", ", Leftovers())}");
            await history.DeleteAsync(completed.Id);
            File.Delete(probe.Path!);
        }

        // Bytes ffmpeg cannot decode still fail at once with AUDIO_DECODE_FAILED,
        // under an odd extension and under no useful name, and leave nothing.
        var garbage = new byte[4096];
        new Random(1572).NextBytes(garbage);
        foreach (var name in new[] { "junk.xyz", "blob", "voice.opus" })
        {
            var untouched = new WaveProbeTranscriber();
            using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), untouched, history);
            var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
                audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths));
            var failure = await AssertThrowsAsync<LocalApiFailureException>(() => backend.TranscribeAsync(
                new AudioUpload(name, "application/octet-stream", garbage, null, "parakeet", null, "en"), CancellationToken.None).AsTask());
            Assert(failure.Code == LocalApiErrorCodes.AudioDecodeFailed && failure.HttpStatus == 200,
                $"undecodable '{name}' did not answer AUDIO_DECODE_FAILED: {failure.Code} {failure.HttpStatus}");
            Assert(untouched.Path is null, $"undecodable '{name}' reached the transcriber");
            Assert(Leftovers().Length == 0, $"undecodable '{name}' left files behind: {string.Join(", ", Leftovers())}");
            Assert(!(await history.ListAsync()).Any(), $"undecodable '{name}' wrote a history row");
        }
    }
    finally { Directory.Delete(sourceDirectory, recursive: true); }
}

/// <summary>
/// While dictation records, an MP3 to a Parakeet mode is refused busy at once,
/// with the same answer the workflow gives, and ffmpeg never runs (#1572 review).
/// </summary>
/// <remarks>
/// The expected answer is measured, not written down: the same busy workflow is
/// asked through a backend with NO converter, which is exactly the pre-#1572
/// path, and the two refusals must match field for field.
/// </remarks>
static async Task ParakeetUploadRefusedBusyBeforeConversion()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    var transcriber = new WaveProbeTranscriber();
    using var workflow = new TranscriptionWorkflow(new TestRecorder(paths), new TestDevices(), transcriber, history);
    workflow.RefreshDevices();
    var started = await workflow.StartRecordingAsync(CancellationToken.None);
    Assert(started.IsSuccess && workflow.Snapshot.State == TranscriptionWorkflowState.Recording, "the workflow did not start recording");

    static AudioUpload Mp3() => new("meeting.mp3", "audio/mpeg", new byte[] { 0xFF, 0xFB, 0x90, 0x64, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, null, "parakeet", null, "en");
    var unconverted = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    var expected = await AssertThrowsAsync<LocalApiFailureException>(() => unconverted.TranscribeAsync(Mp3(), CancellationToken.None).AsTask());

    var normalizer = new FakeWaveNormalizer();
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
        audioImport: new DurableAudioImportService(new DiskPrivateFiles(), paths, normalizer: normalizer));
    var busy = await AssertThrowsAsync<LocalApiFailureException>(() => backend.TranscribeAsync(Mp3(), CancellationToken.None).AsTask());
    Assert(busy.Code == expected.Code && busy.HttpStatus == expected.HttpStatus && busy.Message == expected.Message && busy.Hint == expected.Hint,
        $"the busy refusal changed: {busy.Code} {busy.HttpStatus} '{busy.Message}' vs {expected.Code} {expected.HttpStatus} '{expected.Message}'");
    Assert(normalizer.Calls == 0, "a busy workflow still converted the upload");
    Assert(transcriber.Path is null, "a busy workflow still transcribed");
    Assert(workflow.Snapshot.State == TranscriptionWorkflowState.Recording, "the busy refusal disturbed the running recording");
    Assert(!Directory.EnumerateFiles(paths.RecordingsDirectory, "local-api-*").Any(), "a busy refusal left the staged upload behind");

    // Once the workflow is idle the same upload converts as before.
    await workflow.CancelAsync();
    var result = await backend.TranscribeAsync(Mp3(), CancellationToken.None);
    Assert(result.Text == "probed" && normalizer.Calls == 1 && transcriber.Path is not null
        && Path.GetFileName(transcriber.Path).StartsWith("import-", StringComparison.Ordinal),
        $"an idle workflow did not convert the upload: {normalizer.Calls} {transcriber.Path}");
}

/// <summary>
/// The staged <c>local-api-*</c> upload a conversion replaced is deleted even
/// when the first delete fails, on success and on failure (#1572 review).
/// </summary>
static async Task ConvertedUploadDeleteIsRetried()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    var upload = new AudioUpload("meeting.mp3", "audio/mpeg", new byte[] { 0xFF, 0xFB, 0x90, 0x64, 0, 0, 0, 0, 0, 0, 0, 0 }, null, "parakeet", null, "en");
    foreach (var success in new[] { true, false })
    {
        var files = new FirstUploadDeleteFails();
        var transcriber = new StaticTranscriber(success);
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), files, paths, "1.0",
            audioImport: new DurableAudioImportService(files, paths, normalizer: new FakeWaveNormalizer()));
        if (success) _ = await backend.TranscribeAsync(upload, CancellationToken.None);
        else _ = await AssertThrowsAsync<LocalApiFailureException>(() => backend.TranscribeAsync(upload, CancellationToken.None).AsTask());
        Assert(files.UploadDeletes == 2, $"the failed upload delete was not retried (success={success}): {files.UploadDeletes} attempts");
        Assert(!Directory.EnumerateFiles(paths.RecordingsDirectory, "local-api-*").Any(),
            $"a converted upload was orphaned after a failed delete (success={success})");
    }
}

static async Task ApplicationBackendErrors()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    using var invalid = new StringContent("{", Encoding.UTF8, "application/json");
    var invalidResponse = await fixture.Client.PostAsync("/modes", invalid);
    Assert(invalidResponse.StatusCode == HttpStatusCode.BadRequest && await HasFailureEnvelope(invalidResponse), "invalid JSON did not return LocalApiFailure");
    // An unrecognised key is IGNORED, on every head (issue #356 item 2,
    // Decision A). This assertion used to be its inverse — 400 + an envelope —
    // and this head was the only one of the three that rejected. `openapi.yaml`
    // documents five keys as "Windows only. macOS ignores this key", so a
    // cross-platform client is invited to send keys a head does not implement.
    using var unknownField = new StringContent(ModeBody("Bad", extra: "\"notAField\":1"), Encoding.UTF8, "application/json");
    var unknownResponse = await fixture.Client.PostAsync("/modes", unknownField);
    Assert(unknownResponse.StatusCode == HttpStatusCode.OK, "an unrecognised mode key was not ignored");

    using var first = new StringContent(ModeBody("Only"), Encoding.UTF8, "application/json");
    Assert((await fixture.Client.PostAsync("/modes", first)).StatusCode == HttpStatusCode.OK, "first mode create failed");
    // A collision is HTTP 200 `MODE_NAME_TAKEN`, which is what macOS and
    // Windows send. This head threw a plain `ArgumentException` and answered
    // 400 `INVALID_REQUEST`; `MODE_NAME_TAKEN` was declared here and never
    // emitted (issue #356 item 5).
    using var duplicate = new StringContent(ModeBody("only"), Encoding.UTF8, "application/json");
    var duplicateResponse = await fixture.Client.PostAsync("/modes", duplicate);
    Assert(await FailureMessage(duplicateResponse) == "A mode named 'only' already exists", "duplicate mode did not carry the shared message");
    await AssertBusinessFailure(duplicateResponse, LocalApiErrorCodes.ModeNameTaken, "duplicate mode name");
    // The ignored-key create above left a second mode behind; drop it so the
    // last-mode assertion below still describes the last mode.
    var ignored = (await modes.ListAsync()).Single(item => item.Name == "Bad");
    Assert((await fixture.Client.DeleteAsync($"/modes/{ignored.Id:D}")).StatusCode == HttpStatusCode.OK, "delete of the ignored-key mode failed");
    var mode = (await modes.ListAsync()).Single();
    var deleteResponse = await fixture.Client.DeleteAsync($"/modes/{mode.Id:D}");
    Assert(deleteResponse.StatusCode == HttpStatusCode.BadRequest && await HasFailureEnvelope(deleteResponse), "last-mode delete was not structured failure");

    var toggleResponse = await fixture.Client.PostAsync("/recording/toggle", content: null);
    await AssertBusinessFailure(toggleResponse, LocalApiErrorCodes.EngineUnavailable, "recording start failure");

    using var post = new StringContent("{\"text\":\"hello\",\"preset\":\"hyper\"}", Encoding.UTF8, "application/json");
    var postResponse = await fixture.Client.PostAsync("/post-process", post);
    await AssertBusinessFailure(postResponse, LocalApiErrorCodes.EngineUnavailable, "unavailable post-process");

    using var form = new MultipartFormDataContent();
    form.Add(new ByteArrayContent([1, 2, 3]), "audio", "clip.wav");
    var transcribeResponse = await fixture.Client.PostAsync("/transcribe", form);
    await AssertBusinessFailure(transcribeResponse, LocalApiErrorCodes.EngineUnavailable, "unavailable transcription");
    Assert(!Directory.EnumerateFiles(paths.RecordingsDirectory, "local-api-*").Any(), "failed transcription retained staged audio");

    using (var successWorkflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new StaticTranscriber(success: true), history))
    {
        var successBackend = new ApplicationLocalApiBackend(modes, history, successWorkflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
        _ = await successBackend.TranscribeAsync(new AudioUpload("success.wav", "audio/wav", new byte[] { 4, 5, 6 }, null, null, null, "en"), CancellationToken.None);
        var completed = (await history.ListAsync()).Single(item => item.Status == HyperWhisper.Data.Entities.TranscriptStatus.Completed);
        Assert(completed.AudioFilePath is not null && File.Exists(completed.AudioFilePath), "successful history points at deleted audio");
    }

    using (var failedWorkflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new StaticTranscriber(success: false), history))
    {
        var failedBackend = new ApplicationLocalApiBackend(modes, history, failedWorkflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
        // `LocalApiFailureException`, not `InvalidOperationException`: the
        // backend now hands the middleware the envelope the shared table wrote
        // instead of throwing the one CLR type that collapsed every
        // transcription failure onto ENGINE_UNAVAILABLE (issue #356 item 4).
        try { _ = await failedBackend.TranscribeAsync(new AudioUpload("failed.wav", "audio/wav", new byte[] { 7, 8, 9 }, null, null, null, "en"), CancellationToken.None); }
        catch (LocalApiFailureException) { }
        var failed = (await history.ListAsync()).Single(item => item.Status == HyperWhisper.Data.Entities.TranscriptStatus.Failed);
        Assert(failed.AudioFilePath is not null && File.Exists(failed.AudioFilePath), "retryable failed history points at deleted audio");
    }
}

/// <summary>
/// A deleted <c>mode_id</c> and an unknown Parakeet-family model are the
/// caller's mistakes, answered as Windows answers them and before any work
/// (issue #1935).
/// </summary>
/// <remarks>
/// This head answered a deleted <c>mode_id</c> on <c>/transcribe</c> and
/// <c>/post-process</c> with HTTP 400 <c>INVALID_REQUEST</c> and a generic
/// message, while <c>GET /modes/&lt;id&gt;</c> answered <c>MODE_NOT_FOUND</c>
/// for the same id. <c>engine: parakeet</c> with an unknown model reached the
/// daemon transcriber, which refused it as <c>INVALID_REQUEST</c> only after
/// the upload was staged and a failed History row written.
/// </remarks>
static async Task MissingModeAndModelAreNotFound()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    var transcriber = new FixedTextTranscriber("ran");
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
        postProcessor: new ModeLookupPostProcessor(modes));
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    async Task AssertNoWork(string what)
    {
        Assert(transcriber.Request is null, $"{what}: the transcriber ran");
        Assert(!Directory.EnumerateFiles(paths.RecordingsDirectory, "local-api-*").Any(), $"{what}: an upload was staged");
        Assert((await history.ListAsync()).Count == 0, $"{what}: a History row was written");
    }

    async Task AssertNotFound(HttpResponseMessage response, string code, string message, string what)
    {
        await AssertBusinessFailure(response, code, what);
        var actual = await FailureMessage(response);
        Assert(actual == message, $"{what}: expected \"{message}\", got \"{actual}\"");
    }

    static MultipartFormDataContent Clip(params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]), "audio", "clip.wav");
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        return form;
    }

    var deleted = Guid.NewGuid().ToString("D");

    using (var form = Clip(("mode_id", deleted)))
        await AssertNotFound(await fixture.Client.PostAsync("/transcribe", form),
            LocalApiErrorCodes.ModeNotFound, $"No mode with id '{deleted}'", "multipart /transcribe, deleted mode_id");
    await AssertNoWork("multipart /transcribe, deleted mode_id");

    using (var json = new StringContent($"{{\"audio_base64\":\"AQID\",\"mode_id\":\" {deleted} \"}}", Encoding.UTF8, "application/json"))
        await AssertNotFound(await fixture.Client.PostAsync("/transcribe", json),
            LocalApiErrorCodes.ModeNotFound, $"No mode with id '{deleted}'", "JSON /transcribe, deleted mode_id");
    await AssertNoWork("JSON /transcribe, deleted mode_id");

    // The GET route answered this code for the same id already; all three agree now.
    await AssertBusinessFailure(await fixture.Client.GetAsync($"/modes/{deleted}"), LocalApiErrorCodes.ModeNotFound, "GET /modes, deleted id");

    // Through the middleware, the post-processor's refusal is the same envelope.
    using (var post = new StringContent($"{{\"text\":\"hello\",\"mode_id\":\"{deleted}\"}}", Encoding.UTF8, "application/json"))
        await AssertNotFound(await fixture.Client.PostAsync("/post-process", post),
            LocalApiErrorCodes.ModeNotFound, $"No mode with id '{deleted}'", "/post-process, deleted mode_id");

    // A malformed id is still a malformed request, on both heads.
    using (var form = Clip(("mode_id", "not-a-guid")))
    {
        var malformed = await fixture.Client.PostAsync("/transcribe", form);
        Assert(malformed.StatusCode == HttpStatusCode.BadRequest && await FailureCode(malformed) == LocalApiErrorCodes.InvalidRequest,
            "a malformed mode_id is no longer HTTP 400 INVALID_REQUEST");
    }

    using (var form = Clip(("engine", "parakeet"), ("model", "nope")))
        await AssertNotFound(await fixture.Client.PostAsync("/transcribe", form),
            LocalApiErrorCodes.ModelNotFound, "Parakeet-family model 'nope' is not recognized", "engine parakeet, unknown model");
    await AssertNoWork("engine parakeet, unknown model");

    // A stored local Parakeet mode with an unknown model, overridden by nothing.
    using (var body = new StringContent(ModeBody("Stored Parakeet"), Encoding.UTF8, "application/json"))
        Assert((await fixture.Client.PostAsync("/modes", body)).StatusCode == HttpStatusCode.OK, "mode create failed");
    var stored = (await modes.ListAsync()).Single(item => item.Name == "Stored Parakeet");
    stored.ProviderType = "local";
    stored.LocalEngine = "parakeet";
    stored.LocalParakeetModel = stored.Model = "gone-model";
    await modes.UpsertAsync(stored);
    using (var form = Clip(("mode_id", stored.Id.ToString("D"))))
        await AssertNotFound(await fixture.Client.PostAsync("/transcribe", form),
            LocalApiErrorCodes.ModelNotFound, "Parakeet-family model 'gone-model' is not recognized", "stored Parakeet mode, unknown model");
    await AssertNoWork("stored Parakeet mode, unknown model");

    // Control: a catalog model in any case still runs, so the check refuses
    // only what the daemon would refuse.
    using (var form = Clip(("engine", "parakeet"), ("model", "Parakeet-V2")))
    {
        var ran = await fixture.Client.PostAsync("/transcribe", form);
        using var document = JsonDocument.Parse(await ran.Content.ReadAsStringAsync());
        Assert(ran.StatusCode == HttpStatusCode.OK && document.RootElement.GetProperty("ok").GetBoolean(), "a catalog Parakeet model was refused");
    }
    Assert(transcriber.Request is not null, "a catalog Parakeet model did not reach the transcriber");
}

/// <summary>
/// A transcription that failed reaches the wire as the code and the message it
/// actually carried (issue #356 item 4).
/// </summary>
/// <remarks>
/// WHAT THIS WOULD HAVE CAUGHT. `ApplicationLocalApiBackend` threw
/// `new InvalidOperationException(result.Failure?.Message ?? ...)` and the
/// middleware's `catch (InvalidOperationException)` bound no variable, so all
/// four `PortableTranscriptionErrorCode` values and every message
/// `TranscriptionWorkflow` produced collapsed into HTTP 200
/// `ENGINE_UNAVAILABLE` plus "The requested application capability is
/// unavailable." A caller whose audio failed to transcribe was told the app has
/// no capability, and a cancelled caller was told the same. Nothing in this
/// suite asserted otherwise, which is why it survived: the only transcription
/// assertion used `UnavailableTranscriber`, whose `BackendUnavailable` really
/// is `ENGINE_UNAVAILABLE`, so the collapsed answer looked right.
///
/// That case stays exactly where it is, in `ApplicationBackendErrors`, as the
/// regression guard that this change did not shift the mapping.
/// </remarks>
static async Task PortableTranscriptionFailuresReachTheWire()
{
    static MultipartFormDataContent Clip()
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]), "audio", "clip.wav");
        return form;
    }

    static async Task Assert357(
        IRecordedAudioTranscriber transcriber,
        IAudioInputDeviceService devices,
        Func<HttpClient, Task<HttpResponseMessage>> call,
        string code,
        string message,
        string what)
    {
        using var paths = new TempPaths();
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), devices, transcriber, history);
        // Without this the workflow has no selected device and every
        // `/recording/*` call short-circuits on `BackendUnavailable` before it
        // ever reaches the recorder.
        workflow.RefreshDevices();
        var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
        await using var fixture = await Fixture.Create(backend: backend);
        fixture.Authenticate();
        var response = await call(fixture.Client);
        await AssertBusinessFailure(response, code, what);
        var actual = await FailureMessage(response);
        Assert(actual == message, $"{what}: expected \"{message}\", got \"{actual}\"");
    }

    // A transcription that RAN and failed: TRANSCRIPTION_FAILED, and the
    // generic row passes the workflow's own text through verbatim. This used to
    // be ENGINE_UNAVAILABLE plus a fixed string that named neither.
    await Assert357(
        new StaticTranscriber(success: false),
        new NoDevices(),
        async client => { using var form = Clip(); return await client.PostAsync("/transcribe", form); },
        LocalApiErrorCodes.TranscriptionFailed,
        "expected failure",
        "failed transcription");

    // A cancelled transcription: TIMEOUT. `CANCELLED` was never in the closed
    // fourteen and `TIMEOUT` is the documented code for running out of time,
    // which is the split the middleware's own `OperationCanceledException` arm
    // already made.
    await Assert357(
        new CancelledTranscriber(),
        new NoDevices(),
        async client => { using var form = Clip(); return await client.PostAsync("/transcribe", form); },
        LocalApiErrorCodes.Timeout,
        "Transcription was cancelled.",
        "cancelled transcription");

    // No account key on a HyperWhisper Cloud run: MISSING_API_KEY, the exact
    // envelope /post-process sends for the same mode (issue #1487, review R2-1).
    // This head used to answer ENGINE_UNAVAILABLE here.
    var cloudAccount = LocalApiFailureException.CloudAccountRequired();
    await Assert357(
        new CloudAccountRequiredTranscriber(),
        new NoDevices(),
        async client => { using var form = Clip(); return await client.PostAsync("/transcribe", form); },
        LocalApiErrorCodes.MissingApiKey,
        cloudAccount.Message,
        "a Cloud transcription with no account key");

    // The `/recording/*` routes reach the same table through
    // `ThrowWorkflowFailure`, which did a partial two-way split of the SAME
    // enum — `BackendUnavailable` became HTTP 200 ENGINE_UNAVAILABLE and
    // everything else HTTP 400 INVALID_REQUEST — and dropped the message on
    // both arms. A recorder that will not start is a TRANSCRIPTION_FAILED and
    // now says why. `ApplicationBackendErrors` keeps the `BackendUnavailable`
    // half of this route, unchanged.
    await Assert357(
        new StaticTranscriber(success: true),
        new TestDevices(),
        client => client.PostAsync("/recording/toggle", content: null),
        LocalApiErrorCodes.TranscriptionFailed,
        "unavailable",
        "recording start failure");
}

// Issue #2406. `/recording/toggle` sends no mode id, and the backend fell back
// to the DB `IsDefault` row, so a user who had picked another mode in the app
// got the default one from the Local API while the in-app button used theirs.
// The selected mode now wins; a selection that names no saved mode, or none at
// all, still falls back to `IsDefault`. A `/transcribe` upload with no mode id
// is not a recording and keeps `IsDefault`.
static async Task TranscribeHoldsItsModel()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var inFlight = new LocalApiInFlightModes();
    foreach (var (end, engine) in new (Func<PortableTranscriptionResult>, string?)[]
    {
        (() => PortableTranscriptionResult.Success("done", "Test"), "whisper"),
        (() => PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "failed", "Test"), "whisper"),
        (() => throw new OperationCanceledException(), "whisper"),
        // No engine and no saved mode: the request runs the default local model.
        (() => PortableTranscriptionResult.Success("done", "Test"), null),
    })
    {
        IReadOnlyList<HyperWhisper.Data.Entities.Mode> during = [];
        var transcriber = new CallbackTranscriber(() => { during = inFlight.Current; return end(); });
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(new ModeRepository(database), history, workflow, new EmptyCatalog(),
            new DiskPrivateFiles(), paths, "1.0", inFlightModes: inFlight);
        try { _ = await backend.TranscribeAsync(new("a.wav", "audio/wav", new byte[] { 1, 2 }, null, engine, engine is null ? null : "tiny", "en"), CancellationToken.None); }
        catch (Exception ex) when (ex is LocalApiFailureException or OperationCanceledException) { }
        Assert(during is [{ ProviderType: "local" } mode] && mode.ModelType == (engine is null ? null : "tiny"),
            $"the running request was not registered with its model: {during.Count}");
        Assert(inFlight.Current.Count == 0, "a finished request still holds its model");
    }
}

static async Task ApplicationBackendToggleUsesSelectedMode()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    var defaultMode = new HyperWhisper.Data.Entities.Mode
    {
        Name = "Hyper", IsDefault = true, SortOrder = 1, ProviderType = "cloud",
        CloudProvider = "elevenlabs", Language = "auto",
    };
    var selectedMode = new HyperWhisper.Data.Entities.Mode
    {
        Name = "Smoke Upper", SortOrder = 2, ProviderType = "cloud",
        CloudProvider = "deepgram", Language = "auto",
    };
    await modes.UpsertAsync(defaultMode);
    await modes.UpsertAsync(selectedMode);

    var transcriber = new CapturingTranscriber();
    using var workflow = new TranscriptionWorkflow(new TestRecorder(paths), new TestDevices(), transcriber, history);
    workflow.RefreshDevices();
    Guid? selection = selectedMode.Id;
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0",
        selectedModeId: () => selection);

    async Task<Guid?> ToggleTwiceAsync()
    {
        var started = await backend.ToggleRecordingAsync(CancellationToken.None);
        Assert(started.IsRecording, "the first toggle did not start a recording");
        _ = await backend.ToggleRecordingAsync(CancellationToken.None);
        return transcriber.Request?.ModeId;
    }

    Assert(await ToggleTwiceAsync() == selectedMode.Id, "the toggle recorded with the IsDefault mode, not the selected one");

    // The selection is read at START, like the in-app button: changing it
    // mid-recording does not move the recording to another mode.
    _ = await backend.ToggleRecordingAsync(CancellationToken.None);
    selection = defaultMode.Id;
    _ = await backend.ToggleRecordingAsync(CancellationToken.None);
    Assert(transcriber.Request?.ModeId == selectedMode.Id, "a selection change mid-recording moved the recording to another mode");

    selection = Guid.NewGuid();
    Assert(await ToggleTwiceAsync() == defaultMode.Id, "a selection naming a deleted mode did not fall back to IsDefault");
    selection = null;
    Assert(await ToggleTwiceAsync() == defaultMode.Id, "no selection did not fall back to IsDefault");

    // A /transcribe upload with no mode_id is not a recording: it keeps the
    // IsDefault rule whatever is selected in the app.
    selection = selectedMode.Id;
    _ = await backend.TranscribeAsync(new AudioUpload("upload.wav", "audio/wav", new byte[] { 2 }, null, null, null, null), CancellationToken.None);
    Assert(transcriber.Request?.ModeId == defaultMode.Id, "a /transcribe upload with no mode_id used the selected mode, not IsDefault");

    // A backend composed without a selection source keeps the old rule.
    var unselected = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    _ = await unselected.ToggleRecordingAsync(CancellationToken.None);
    _ = await unselected.ToggleRecordingAsync(CancellationToken.None);
    Assert(transcriber.Request?.ModeId == defaultMode.Id, "a backend with no selection source did not use IsDefault");
}

static async Task ApplicationBackendModeRouting()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    var vocabulary = new VocabularyRepository(database);
    var defaultMode = new HyperWhisper.Data.Entities.Mode
    {
        Name = "Default cloud", IsDefault = true, SortOrder = 1, ProviderType = "cloud",
        CloudProvider = "groq", Language = "fr", PostProcessingMode = 1,
        PostProcessingProvider = "openai",
    };
    var selectedMode = new HyperWhisper.Data.Entities.Mode
    {
        Name = "Selected local", SortOrder = 2, ProviderType = "local", LocalEngine = "whisper",
        Model = "tiny.en", ModelType = "tiny.en", Language = "en",
    };
    await modes.UpsertAsync(defaultMode);
    await modes.UpsertAsync(selectedMode);
    await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = " Ray ", SortOrder = 1 });
    await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = "HyperWhisper", SortOrder = 2 });
    // Sanitized and de-duplicated by the shared core on the way out: angle
    // brackets stripped, whitespace runs collapsed, "ray" folds into " Ray ".
    await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = "Rust<script>", SortOrder = 10 });
    await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = "multi\n  word", SortOrder = 11 });
    await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = "ray", SortOrder = 12 });

    var transcriber = new CapturingTranscriber();
    using var workflow = new TranscriptionWorkflow(new TestRecorder(paths), new TestDevices(), transcriber, history);
    workflow.RefreshDevices();
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0", vocabulary: vocabulary);

    var defaultResult = await backend.TranscribeAsync(new AudioUpload("default.wav", "audio/wav", new byte[] { 1 }, null, null, null, null), CancellationToken.None);
    Assert(transcriber.Request?.ModeId == defaultMode.Id && transcriber.Request.SelectedMode?.Name == "Default cloud", "omitted mode_id did not select the persisted default");
    Assert(transcriber.Request!.Language == "fr", "default mode language was not used");
    Assert(transcriber.Request.SelectedMode?.PostProcessingMode == 0, "/transcribe applied the saved mode's post-processing");
    Assert(defaultResult.Language == "fr", "response did not report the resolved default-mode language");
    Assert(defaultResult.Engine == "groq", "response did not use the Windows cloud engine label");
    Assert(transcriber.Request.Vocabulary?.SequenceEqual(["Ray", "HyperWhisper", "Rustscript", "multi word"]) == true, "global vocabulary was not normalized through the shared core on the way to transcription");

    _ = await backend.TranscribeAsync(new AudioUpload("selected.wav", "audio/wav", new byte[] { 2 }, selectedMode.Id.ToString("D"), null, null, "de"), CancellationToken.None);
    Assert(transcriber.Request?.ModeId == selectedMode.Id && transcriber.Request.SelectedMode?.Name == "Selected local", "explicit mode_id did not select the exact persisted mode");
    Assert(transcriber.Request!.Language == "de", "explicit language did not override mode language");
    var apiContext = new LocalApiApplicationContext("terminal", "Shell", null, null, null, null, null,
        "command", "terminal", "strong", "localApi", null);
    _ = await backend.TranscribeAsync(new AudioUpload(
        "transient.wav", "audio/wav", new byte[] { 2 }, null,
        "parakeet", "parakeet-v3", "ja", apiContext), CancellationToken.None);
    Assert(transcriber.Request?.SelectedMode is { ProviderType: "local", LocalEngine: "parakeet", LocalParakeetModel: "parakeet-v3" },
        "engine/model did not construct a transient Windows-compatible mode");
    Assert(transcriber.Request?.ApplicationContext?.AppType == "terminal", "transcription applicationContext did not reach the workflow");
    _ = await backend.TranscribeAsync(new AudioUpload(
        "meta.wav", "audio/wav", new byte[] { 2 }, null,
        "MeTa", null, "en"), CancellationToken.None);
    Assert(transcriber.Request?.SelectedMode is
        {
            ProviderType: "cloud",
            CloudProvider: "meta",
            CloudTranscriptionModel: "muse-voice-transcribe-1.0",
        }, "case-insensitive Meta Local API routing lost the exact direct model default");

    // ONE ALIAS TABLE (issue #356 item 3). Every spelling below comes from the
    // union `resolve_engine_alias` now owns, and every one of them is a
    // spelling at least one other head accepted and this one did not — or the
    // reverse. The normalisation is trim, THEN lowercase.
    foreach (var spelling in new[] { "qwen3_asr", " QWEN3-ASR ", "qwen", "\tQwen3\n" })
    {
        var aliased = await backend.TranscribeAsync(new AudioUpload(
            "alias.wav", "audio/wav", new byte[] { 2 }, null, spelling, null, "en"), CancellationToken.None);
        Assert(transcriber.Request?.SelectedMode is { ProviderType: "local", LocalEngine: "parakeet", LocalParakeetModel: "qwen3-asr-0.6b" },
            $"engine spelling {spelling.Replace("\t", "\\t", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)} did not resolve through the shared alias table");
        // ...AND THE ROUND TRIP IS CLOSED ON THE RESPONSE SIDE TOO (issue #356
        // item 3, review round 1). This head answered `qwen3_asr`, a spelling
        // `openapi.yaml` does not list for this field — it publishes `qwen3Asr`
        // and nothing else, and macOS has always emitted that. The label is now
        // `EngineId::wire_label`, which is what that export was added for.
        Assert(aliased.Engine == "qwen3Asr", $"the response engine label is \"{aliased.Engine}\", not the published qwen3Asr");
    }
    _ = await backend.TranscribeAsync(new AudioUpload(
        "libwhisper.wav", "audio/wav", new byte[] { 2 }, null, " libWhisper ", "tiny.en", "en"), CancellationToken.None);
    Assert(transcriber.Request?.SelectedMode is { ProviderType: "local", LocalEngine: "whisper", ModelType: "tiny.en" },
        "the whisper aliases did not resolve through the shared alias table");

    // A REAL ENGINE ID THIS BUILD CANNOT SERVE IS `ENGINE_UNAVAILABLE`, not an
    // unknown-engine rejection. The resolver answers identity, never
    // availability, so `nemotron` and `appleSpeech` — macOS-only engines —
    // reach this head as recognised ids and are refused for the right reason.
    foreach (var absent in new[] { "nemotron", "nemotron-local", "applespeech", "speech-analyzer" })
    {
        LocalApiFailureException? refusal = null;
        try
        {
            _ = await backend.TranscribeAsync(new AudioUpload(
                "absent.wav", "audio/wav", new byte[] { 2 }, null, absent, null, "en"), CancellationToken.None);
        }
        catch (LocalApiFailureException ex) { refusal = ex; }
        Assert(refusal?.Code == LocalApiErrorCodes.EngineUnavailable, $"engine '{absent}' was not refused as {LocalApiErrorCodes.EngineUnavailable}");
    }
    // An engine that is neither cloud nor one of the five is unchanged: the
    // wording of that refusal is item 4's table, not this phase's.
    await AssertThrowsAsync<ArgumentException>(() => backend.TranscribeAsync(new AudioUpload(
        "junk.wav", "audio/wav", new byte[] { 2 }, null, "vosk", null, "en"), CancellationToken.None).AsTask());
    var stagedBeforeInvalid = Directory.EnumerateFiles(paths.RecordingsDirectory, "local-api-*").Count();
    // A missing mode is MODE_NOT_FOUND now, as on Windows (issue #1935); it was an ArgumentException.
    var missingMode = await AssertThrowsAsync<LocalApiFailureException>(() => backend.TranscribeAsync(new AudioUpload("bad.wav", "audio/wav", new byte[] { 3 }, Guid.NewGuid().ToString("D"), null, null, null), CancellationToken.None).AsTask());
    Assert(missingMode.Code == LocalApiErrorCodes.ModeNotFound, $"a missing mode was {missingMode.Code}, not {LocalApiErrorCodes.ModeNotFound}");
    Assert(Directory.EnumerateFiles(paths.RecordingsDirectory, "local-api-*").Count() == stagedBeforeInvalid, "invalid mode retained an orphaned upload");
    await using (var fixture = await Fixture.Create(backend: backend))
    {
        fixture.Authenticate();
        using var invalidMode = new MultipartFormDataContent();
        invalidMode.Add(new ByteArrayContent([4]), "audio", "invalid-mode.wav");
        invalidMode.Add(new StringContent("not-a-guid"), "mode_id");
        var response = await fixture.Client.PostAsync("/transcribe", invalidMode);
        Assert(response.StatusCode == HttpStatusCode.BadRequest && await HasFailureEnvelope(response), "invalid mode_id did not return a structured API failure");
    }

    _ = await backend.ToggleRecordingAsync(CancellationToken.None);
    defaultMode.IsDefault = false;
    selectedMode.IsDefault = true;
    await modes.UpsertAsync(defaultMode);
    await modes.UpsertAsync(selectedMode);
    await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = "late mutation", SortOrder = 3 });
    _ = await backend.ToggleRecordingAsync(CancellationToken.None);
    Assert(transcriber.Request?.ModeId == defaultMode.Id, "recording stop did not retain the mode captured at start");
    Assert(transcriber.Request!.Vocabulary?.SequenceEqual(["Ray", "HyperWhisper", "Rustscript", "multi word"]) == true, "recording stop did not retain vocabulary captured at start");
}

/// <summary>
/// The `/modes` write contract, over HTTP, against the shared core (issue #356
/// items 2 and 5).
///
/// Every case here was a divergence or an outright bug before this change: an
/// unknown key was rejected on this head alone, no key was required where the
/// published contract requires seven, `sortOrder` had no bound at all, a
/// wrong-typed boolean was reported as a missing app capability, an
/// out-of-`Int32` `sortOrder` was an unhandled HTTP 500 with no envelope, and a
/// name collision answered the wrong code at the wrong status.
/// </summary>
static async Task ApplicationBackendModeContract()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    async Task<HttpResponseMessage> Post(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await fixture.Client.PostAsync("/modes", content);
    }
    async Task<HttpResponseMessage> Patch(string id, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await fixture.Client.PatchAsync($"/modes/{id}", content);
    }

    // --- Decision B: the required seven, on create only. -------------------
    // `{"name":"Only"}` created a mode here (and on Windows) before #356.
    var partial = await Post("""{"name":"Only"}""");
    // HTTP 200, NOT 400 (issue #356, review round 1). `openapi.yaml`'s own
    // `info.description` — which this PR does not change — says expected
    // business failures return 200 with the envelope, and that "HTTP 4xx is
    // reserved for protocol failures: malformed JSON (400), missing or invalid
    // bearer token (401), or a rejected Host/Origin header (403)". A body that
    // is well-formed JSON and merely incomplete is none of those three. This is
    // a status change on this head and on Windows, both of which answered 200
    // for these bodies before #356 only because they accepted them.
    Assert(partial.StatusCode == HttpStatusCode.OK, $"a create body missing six required keys answered {(int)partial.StatusCode}, not the 200 the published envelope rule mandates");
    Assert(await HasFailureEnvelope(partial), "the missing-required-keys refusal had no failure envelope");
    var partialMessage = await FailureMessage(partial);
    foreach (var key in new[] { "preset", "language", "model", "punctuation", "capitalization", "profanityFilter" })
        Assert(partialMessage?.Contains(key, StringComparison.Ordinal) == true, $"the missing-key message does not name '{key}': {partialMessage}");
    Assert(partialMessage?.Contains("name", StringComparison.Ordinal) == false, $"'name' WAS sent and is reported missing: {partialMessage}");
    Assert(await FailureCode(partial) == LocalApiErrorCodes.InvalidRequest, "the missing-required-keys refusal used a code outside the closed set");
    Assert((await modes.ListAsync()).Count == 0, "a refused create still wrote a mode");
    // The same body is fine as a PATCH: `ModePatch` has no `required` list,
    // because "any field omitted is left untouched" is what a patch means.

    // --- Decision A: an unrecognised key is ignored. -----------------------
    var withUnknown = await Post(ModeBody("Ignored", extra: "\"notAField\":1,\"anotherOne\":{\"deep\":true}"));
    Assert(withUnknown.StatusCode == HttpStatusCode.OK, "an unrecognised mode key was rejected");
    var created = (await modes.ListAsync()).Single();
    Assert(created.Name == "Ignored", "the ignored-key create stored the wrong name");

    foreach (var key in new[] { "name", "punctuation", "sortOrder" })
    {
        var invalid = await Patch(created.Id.ToString("D"), $$"""{"{{key}}":null}""");
        Assert(invalid.StatusCode == HttpStatusCode.BadRequest && await FailureCode(invalid) == LocalApiErrorCodes.InvalidRequest,
            $"PATCH accepted null for {key}");
    }

    // --- The wrong-typed boolean. -----------------------------------------
    // `GetBoolean()` raised `InvalidOperationException`, which this head's
    // middleware answers with HTTP 200 ENGINE_UNAVAILABLE — a caller who sent a
    // string where a bool belongs was told the app had no capability.
    var wrongType = await Post(ModeBody("Typed", extra: null).Replace("\"punctuation\":true", "\"punctuation\":\"yes\"", StringComparison.Ordinal));
    Assert(wrongType.StatusCode == HttpStatusCode.BadRequest, $"a wrong-typed boolean answered {(int)wrongType.StatusCode}");
    Assert(await FailureCode(wrongType) == LocalApiErrorCodes.InvalidRequest,
        $"a wrong-typed boolean answered {await FailureCode(wrongType)}, not {LocalApiErrorCodes.InvalidRequest}");

    // --- Decision C: `sortOrder` is bounded to the Int16 range. ------------
    // Outside Int32 first: `GetInt32()` raised `FormatException`, which NO catch
    // in the middleware handled, so this was a bare HTTP 500 with no envelope.
    var huge = await Post(ModeBody("Huge", extra: "\"sortOrder\":99999999999"));
    await AssertBusinessFailure(huge, LocalApiErrorCodes.InvalidRequest, "sortOrder outside Int32");
    Assert(await FailureMessage(huge) == "Mode 'sortOrder' must be between -32768 and 32767",
        $"the out-of-Int32 sortOrder message is \"{await FailureMessage(huge)}\"");
    // And inside Int32 but outside Int16, which this head accepted and stored.
    var big = await Post(ModeBody("Big", extra: "\"sortOrder\":99999"));
    await AssertBusinessFailure(big, LocalApiErrorCodes.InvalidRequest, "sortOrder outside Int16");
    // The boundary is inclusive, the same way macOS's `Int16(exactly:)` is.
    Assert((await Post(ModeBody("Edge", extra: "\"sortOrder\":32767"))).StatusCode == HttpStatusCode.OK,
        "sortOrder 32767 was refused; the bound is inclusive on every head");

    // ...and the bound is applied to the REQUEST, never to a stored value.
    // `sortOrder` is the one bound #356 introduced, and this head could store an
    // out-of-range value before it existed (so could backup import, which writes
    // the column with no bound at all). Validating the merged entity would make
    // an unrelated `PATCH {"isDefault":true}` fail forever, naming a field the
    // client never sent — and macOS and Windows both bound only the patch's own
    // value, so it would re-open the divergence this issue closes.
    Assert((await Post(ModeBody("Legacy", extra: "\"sortOrder\":1"))).StatusCode == HttpStatusCode.OK, "the legacy-sortOrder fixture could not be created");
    var legacy = (await modes.ListAsync()).Single(item => item.Name == "Legacy");
    legacy.SortOrder = 99999;
    await modes.UpsertAsync(legacy);
    var unrelated = await Patch(legacy.Id.ToString("D"), """{"isDefault":true}""");
    Assert(unrelated.StatusCode == HttpStatusCode.OK && !await HasFailureEnvelope(unrelated),
        "a PATCH that never mentions sortOrder was refused because the STORED sortOrder is out of range");
    Assert((await modes.ListAsync()).Single(item => item.Name == "Legacy").SortOrder == 99999,
        "the unrelated patch rewrote a stored sortOrder it was never given");
    // A patch that DOES send it is still bounded.
    await AssertBusinessFailure(await Patch(legacy.Id.ToString("D"), """{"sortOrder":99999}"""), LocalApiErrorCodes.InvalidRequest, "patch sortOrder outside Int16");

    // --- A null term never reaches the FFI. -------------------------------
    // `FfiConverterSequenceString.AllocationSize` sums
    // `Encoding.UTF8.GetByteCount(item)` with no per-element null guard, so one
    // null in `customVocabulary` threw `ArgumentNullException` before Rust saw
    // the call. On Windows that is a bare HTTP 500 with no body; here the
    // middleware's `catch (ArgumentException)` turned it into a vague 400. It is
    // now refused where the array is PARSED, with the same message a non-array
    // gets, and the value never exists.
    var nullTerm = await Post(ModeBody("Null term", extra: "\"customVocabulary\":[\"ok\",null]"));
    Assert(nullTerm.StatusCode == HttpStatusCode.BadRequest, $"a null vocabulary term answered {(int)nullTerm.StatusCode}");
    Assert(await FailureCode(nullTerm) == LocalApiErrorCodes.InvalidRequest, "a null vocabulary term answered outside the closed set");
    // The middleware's `catch (ArgumentException)` replaces the message with
    // this head's generic one, which is what every other wrong-typed value in a
    // mode body gets. What matters is that the request is REFUSED with an
    // envelope rather than crashing inside the FFI converter.
    Assert(await FailureMessage(nullTerm) == "The request contains invalid or conflicting values.",
        $"the null-term message is \"{await FailureMessage(nullTerm)}\"");
    Assert((await modes.ListAsync()).All(item => item.Name != "Null term"), "a refused vocabulary still wrote a mode");
    // A non-string element was already refused and still is.
    var numberTerm = await Post(ModeBody("Number term", extra: "\"customVocabulary\":[\"ok\",7]"));
    Assert(numberTerm.StatusCode == HttpStatusCode.BadRequest && await FailureCode(numberTerm) == LocalApiErrorCodes.InvalidRequest,
        "a numeric vocabulary term is no longer refused as a wrong-typed value");
    // And a clean list is still accepted.
    Assert((await Post(ModeBody("Good terms", extra: "\"customVocabulary\":[\"ok\",\"fine\"]"))).StatusCode == HttpStatusCode.OK,
        "a valid customVocabulary was refused");
    // A null already IN STORAGE — backup import and the GUI write this column
    // too — must not take an unrelated PATCH down either.
    var good = (await modes.ListAsync()).Single(item => item.Name == "Good terms");
    good.CustomVocabulary = ["ok", null!];
    await modes.UpsertAsync(good);
    var storedNull = await Patch(good.Id.ToString("D"), """{"language":"fr"}""");
    Assert(storedNull.StatusCode == HttpStatusCode.OK && !await HasFailureEnvelope(storedNull),
        "a PATCH failed because a STORED vocabulary term is null");

    var badMode = await Post(ModeBody("Bad post-processing", extra: "\"postProcessingMode\":7"));
    await AssertBusinessFailure(badMode, LocalApiErrorCodes.InvalidRequest, "postProcessingMode out of range");
    Assert(await FailureMessage(badMode) == "Mode 'postProcessingMode' must be 0, 1, or 2", "postProcessingMode message drifted from the shared core");

    var blank = await Post(ModeBody("   "));
    await AssertBusinessFailure(blank, LocalApiErrorCodes.InvalidRequest, "blank mode name");
    Assert(await FailureMessage(blank) == "Mode 'name' cannot be empty", "the empty-name message is not macOS's and Windows's");

    // --- Decision D: one collision rule, and the split hint. ---------------
    var edge = (await modes.ListAsync()).Single(item => item.Name == "Edge");
    var collide = await Post(ModeBody("  IGNORED  "));
    await AssertBusinessFailure(collide, LocalApiErrorCodes.ModeNameTaken, "create colliding on the shared comparison key");
    Assert(await FailureHint(collide) == "Choose a different name or PATCH the existing mode instead.", "the create collision lost its hint");
    var collidePatch = await Patch(edge.Id.ToString("D"), """{"name":"ignored"}""");
    await AssertBusinessFailure(collidePatch, LocalApiErrorCodes.ModeNameTaken, "patch colliding on the shared comparison key");
    Assert(await FailureHint(collidePatch) is null, "the patch collision grew a hint macOS and Windows do not send");
    // Renaming a mode to its own name is not a collision: the head filters its
    // own record out before it asks.
    Assert((await Patch(edge.Id.ToString("D"), """{"name":"EDGE"}""")).StatusCode == HttpStatusCode.OK, "a mode collided with itself");

    // ...and the collision check runs ONLY on a real rename, because duplicate
    // names are producible outside these two endpoints: nothing in the GUI or in
    // backup import checks, and #356 WIDENED the comparison key, which enlarges
    // the set of already-stored pairs that collide. A read-modify-write client
    // that PATCHes the whole object back must not be told its own unchanged name
    // is taken — that mode would be patchable only by omitting `name` entirely.
    Assert((await Post(ModeBody("Twin"))).StatusCode == HttpStatusCode.OK, "the twin fixture could not be created");
    Assert((await Post(ModeBody("Twin duplicate"))).StatusCode == HttpStatusCode.OK, "the twin fixture could not be created");
    var duplicate = (await modes.ListAsync()).Single(item => item.Name == "Twin duplicate");
    duplicate.Name = "Twin";
    await modes.UpsertAsync(duplicate);
    var twin = (await modes.ListAsync()).Single(item => item.Name == "Twin" && item.Id != duplicate.Id);
    var readModifyWrite = await Patch(twin.Id.ToString("D"), """{"name":"Twin","sortOrder":5}""");
    Assert(readModifyWrite.StatusCode == HttpStatusCode.OK && !await HasFailureEnvelope(readModifyWrite),
        "a read-modify-write PATCH was refused as a collision with the duplicate of its own unchanged name");
    Assert((await modes.ListAsync()).Single(item => item.Id == twin.Id).SortOrder == 5, "the read-modify-write PATCH did not apply");
    // A body that never mentions `name` was the only way through before, and
    // still works.
    Assert((await Patch(twin.Id.ToString("D"), """{"sortOrder":6}""")).StatusCode == HttpStatusCode.OK, "a nameless PATCH was refused");
    // A REAL rename onto a taken name is still refused.
    await AssertBusinessFailure(await Patch(twin.Id.ToString("D"), """{"name":"Edge"}"""), LocalApiErrorCodes.ModeNameTaken, "a real rename onto a taken name");
}

// Issue #530. /transcribe reached `TranscriptionWorkflow` with no
// `OutputOptions` and no `VocabularyReplacements`, so two things were wrong at
// once: filler words were stripped even for a user who had turned "Remove
// filler words" OFF (the workflow's `BuildDefaultOutputOptions` hard-codes
// `RemoveFillerWords: true`), and the user's word/replacement rules never ran
// at all. The Windows head applies all three passes here (issues #495, #498).
//
// Drives the REAL workflow and the REAL `SpeechOutputProcessor`, so the shared
// Rust core does the filler removal, the break commands and the hardened
// replacement. Asserting the request fields alone would still pass if the
// processor stopped honouring them.
static async Task ApplicationBackendTextPasses()
{
    // "um" is a filler; "new line" is a dictated break command; "eta" is the
    // vocabulary rule from the issue. English, because the shared core strips
    // fillers for English only.
    const string Raw = "um the eta is fine new line thanks";

    static async Task<(TranscriptionResult Result, TranscriptionWorkflowRequest Request)> Transcribe(
        TempPaths paths, bool removeFillerWords)
    {
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);
        var vocabulary = new VocabularyRepository(database);
        await modes.UpsertAsync(new HyperWhisper.Data.Entities.Mode
        {
            Name = "English local", IsDefault = true, SortOrder = 1, ProviderType = "local",
            LocalEngine = "whisper", Model = "tiny.en", ModelType = "tiny.en", Language = "en",
            // The Mode that made both settings look identical in issue #498:
            // /transcribe declines the AI rewrite, so this must not also
            // suppress the deterministic passes.
            PostProcessingMode = 1, PostProcessingProvider = "openai",
        });
        await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem
        {
            Word = "eta", Replacement = "estimated time of arrival", SortOrder = 1,
        });
        // A prompt-hint-only row must not become a replacement rule.
        await vocabulary.AddAsync(new HyperWhisper.Data.Entities.VocabularyItem { Word = "Deepgram", SortOrder = 2 });

        var transcriber = new FixedTextTranscriber(Raw);
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(
            modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0",
            vocabulary: vocabulary,
            outputOptions: _ => new HyperWhisper.SpeechOutput.SpeechOutputProcessingOptions(
                RemoveFillerWords: removeFillerWords));
        var result = await backend.TranscribeAsync(
            new AudioUpload("text.wav", "audio/wav", new byte[] { 1 }, null, null, null, null),
            CancellationToken.None);
        return (result, transcriber.Request!);
    }

    using (var paths = new TempPaths())
    {
        var (on, request) = await Transcribe(paths, removeFillerWords: true);
        Assert(request.OutputOptions?.RemoveFillerWords == true,
            "the composed output options never reached the workflow");
        Assert(request.VocabularyReplacements?.Count == 1
            && request.VocabularyReplacements[0].Word == "eta",
            "the vocabulary replacement rules never reached the workflow");
        Assert(request.Vocabulary?.Contains("Deepgram") == true,
            "the prompt hints stopped reaching the workflow");
        Assert(!on.Text.Contains("um ", StringComparison.Ordinal),
            "/transcribe did not remove filler words with the setting on");
        Assert(on.Text.Contains("estimated time of arrival", StringComparison.Ordinal),
            "/transcribe did not apply the user's vocabulary replacement (issue #530)");
        Assert(!on.Text.Contains("new line", StringComparison.OrdinalIgnoreCase)
            && on.Text.Contains('\n'),
            "/transcribe did not honour the dictated break command");
    }

    using (var paths = new TempPaths())
    {
        var (off, request) = await Transcribe(paths, removeFillerWords: false);
        Assert(request.OutputOptions?.RemoveFillerWords == false,
            "the user's disabled filler-word setting never reached the workflow");
        Assert(off.Text.StartsWith("um ", StringComparison.Ordinal),
            "/transcribe stripped filler words even with the setting off (issue #530)");
        // The other two passes are NOT gated on that setting.
        Assert(off.Text.Contains("estimated time of arrival", StringComparison.Ordinal)
            && off.Text.Contains('\n'),
            "turning filler removal off also disabled the other deterministic passes");
    }
}

/// <summary>
/// The `model` field of a `/transcribe` response is the model that will ACTUALLY
/// run, not the raw `cloudTranscriptionModel` column (issue #533).
/// </summary>
/// <remarks>
/// Every case asserts the label against the value
/// <see cref="ModeAwareTranscriptionRouter.BuildCloudRequest"/> would put on the
/// wire for the SAME resolved Mode, rather than against a hand-copied constant.
/// That is the whole point of the fix: the label is the dispatched model by
/// construction, so a catalog change that moves a tier default moves both at
/// once and this test cannot rot into asserting a stale string.
///
/// The bare `mode_id` cases matter as much as the `engine` ones. Overrides are
/// applied only when the request carries an `engine`, so a fix planted there
/// would leave a plain `mode_id` request still answering `""`.
/// </remarks>
static async Task ApplicationBackendCloudModelLabel()
{
    // What BuildCloudRequest really sends: the routed model for anything that
    // terminates at the HyperWhisper Cloud proxy, the body model otherwise.
    static string Dispatched(TranscriptionWorkflowRequest request, HyperWhisper.Data.Entities.Mode mode)
    {
        Assert(ModeAwareTranscriptionRouter.TryMapProvider(mode.CloudProvider, out var provider),
            $"the test mode carries an unroutable cloudProvider '{mode.CloudProvider}'");
        var wire = ModeAwareTranscriptionRouter.BuildCloudRequest("/tmp/none.wav", request, mode, provider);
        return (wire.RoutedModel ?? wire.Model) ?? string.Empty;
    }

    static async Task<(string Label, string Dispatched)> Transcribe(
        string? modeId, string? engine, string? model,
        Action<HyperWhisper.Data.Entities.Mode>? seedStoredMode = null)
    {
        using var paths = new TempPaths();
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);

        var stored = new HyperWhisper.Data.Entities.Mode
        {
            Name = "Stored", IsDefault = true, SortOrder = 1, Language = "en",
            ProviderType = "cloud", Model = "cloud", CloudProvider = "hyperwhisper",
        };
        seedStoredMode?.Invoke(stored);
        await modes.UpsertAsync(stored);

        var transcriber = new FixedTextTranscriber("ok");
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(
            modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");
        var result = await backend.TranscribeAsync(
            new AudioUpload("a.wav", "audio/wav", new byte[] { 1 },
                modeId == "stored" ? stored.Id.ToString() : modeId, engine, model, null),
            CancellationToken.None);
        var request = transcriber.Request!;
        return (result.Model, Dispatched(request, request.SelectedMode!));
    }

    // 1. `engine: "cloud"` with no model — the case in the issue. The transient
    //    mode carries the seeded `elevenLabsScribeV2` tier and no model at all,
    //    which used to project as "".
    var (label, dispatched) = await Transcribe(null, "cloud", null);
    Assert(label.Length > 0, "/transcribe still reports an empty model for HyperWhisper Cloud (issue #533)");
    Assert(label == dispatched, $"the reported model '{label}' is not the dispatched model '{dispatched}'");

    // 2. The `hyperwhisper` spelling of the same engine resolves identically.
    var (aliasLabel, aliasDispatched) = await Transcribe(null, "hyperwhisper", null);
    Assert(aliasLabel == label && aliasLabel == aliasDispatched,
        "the 'cloud' and 'hyperwhisper' engine spellings disagreed about the model");

    // 3. A bare `mode_id` with the model column unset — no override runs at all,
    //    so this is the form a fix in ApplyTranscriptionOverrides would miss.
    var (bare, bareDispatched) = await Transcribe("stored", null, null);
    Assert(bare == label && bare == bareDispatched,
        "the bare mode_id form disagreed with the engine form about the same Mode");

    // 4. An id the tier cannot serve heals to the tier default, exactly as the
    //    send path heals it — a live-only id is an HTTP 400 if forwarded, and a
    //    BYOK leftover belongs to another vendor entirely.
    foreach (var stale in new[] { "gemini-3.5-transcribe-live", "whisper-1", "" })
    {
        var (healed, healedDispatched) = await Transcribe(
            "stored", null, null, mode => mode.CloudTranscriptionModel = stale);
        Assert(healed == label && healed == healedDispatched,
            $"a stored model of '{stale}' did not heal to the tier's dispatched model");
    }

    // 5. A model that really is in the tier survives.
    var (pinned, pinnedDispatched) = await Transcribe(
        "stored", null, null, mode => mode.CloudTranscriptionModel = label);
    Assert(pinned == label && pinned == pinnedDispatched, "a valid in-tier model was not preserved");

    // 6. A legacy accuracy-tier spelling still resolves. `deepgramNova3`'s
    //    migrateFrom aliases reach it through CanonicalCloudSttTier, where an
    //    exact-id lookup would answer "".
    var (legacy, legacyDispatched) = await Transcribe(
        "stored", null, null, mode => mode.CloudAccuracyTier = "medium");
    Assert(legacy.Length > 0 && legacy == legacyDispatched,
        "a legacy accuracy-tier spelling produced no model id");

    // 7. A BYOK provider with no stored model reports its own default rather
    //    than "". Its model travels in the adapter's own request body, so the
    //    label has to be that body's value.
    var (byok, byokDispatched) = await Transcribe(null, "openai", null);
    Assert(byok.Length > 0 && byok == byokDispatched,
        "a BYOK engine with no model still reported an empty string");

    // 8. An explicit model is echoed verbatim on both heads' contract.
    var (explicitModel, _) = await Transcribe(null, "openai", "gpt-4o-transcribe");
    Assert(explicitModel == "gpt-4o-transcribe", "an explicit model was not echoed back");

    // 9. Azure MAI is the exception among the BYOK-NAMED providers: it routes
    //    through our own proxy and validates the id against its tier before
    //    putting it in X-STT-Model, so a stale value in the shared column RUNS
    //    as the tier default and must be reported that way, not echoed.
    var (azureStale, azureStaleDispatched) = await Transcribe(
        "stored", "microsoftazurespeech", null,
        mode => mode.CloudTranscriptionModel = "whisper-1");
    Assert(azureStale != "whisper-1" && azureStale == azureStaleDispatched,
        "Azure MAI reported a stale model the proxy would not have run");
    var (azurePinned, azurePinnedDispatched) = await Transcribe(
        "stored", "microsoftazurespeech", null,
        mode => mode.CloudTranscriptionModel = "mai-transcribe-1.5");
    Assert(azurePinned == "mai-transcribe-1.5" && azurePinned == azurePinnedDispatched,
        "Azure MAI dropped a sub-model that is really in its tier");
}

/// <summary>
/// `{mode_id, engine}` must not run the BASELINE MODE's model when that model
/// belongs to a different vendor (issue #566).
/// </summary>
/// <remarks>
/// This is a wrong-transcription test, not a labelling one. Every case reads the
/// model out of the request
/// <see cref="ModeAwareTranscriptionRouter.BuildCloudRequest"/> would really
/// send, so an assertion here is about what goes on the wire; the response label
/// is checked alongside it only to prove the two still agree.
///
/// The alias case is the reason #565 could not fix this in passing. A guard that
/// compares raw catalog strings judges AssemblyAI `universal` foreign and
/// silently upgrades it to Universal-3.5 Pro — a different model at a different
/// rate — which is the failure #528's second correction exists to prevent.
/// </remarks>
static async Task ApplicationBackendForeignCloudModel()
{
    static string Dispatched(TranscriptionWorkflowRequest request, HyperWhisper.Data.Entities.Mode mode)
    {
        Assert(ModeAwareTranscriptionRouter.TryMapProvider(mode.CloudProvider, out var provider),
            $"the test mode carries an unroutable cloudProvider '{mode.CloudProvider}'");
        var wire = ModeAwareTranscriptionRouter.BuildCloudRequest("/tmp/none.wav", request, mode, provider);
        return (wire.RoutedModel ?? wire.Model) ?? string.Empty;
    }

    // A SAVED mode on `storedProvider` pinned to `storedModel`, transcribed with
    // `{mode_id: <that mode>, engine: <engine>}` and no explicit model — the
    // exact request form in the issue.
    static async Task<(string Label, string Wire)> Mixed(
        string storedProvider, string? storedModel, string engine, string? storedTier = null)
    {
        using var paths = new TempPaths();
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);

        var stored = new HyperWhisper.Data.Entities.Mode
        {
            Name = "Stored", IsDefault = true, SortOrder = 1, Language = "en",
            ProviderType = "cloud", Model = "cloud",
            CloudProvider = storedProvider, CloudTranscriptionModel = storedModel,
        };
        if (storedTier is not null) stored.CloudAccuracyTier = storedTier;
        await modes.UpsertAsync(stored);

        var transcriber = new FixedTextTranscriber("ok");
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(
            modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");
        var result = await backend.TranscribeAsync(
            new AudioUpload("a.wav", "audio/wav", new byte[] { 1 },
                stored.Id.ToString(), engine, null, null),
            CancellationToken.None);
        var request = transcriber.Request!;
        return (result.Model, Dispatched(request, request.SelectedMode!));
    }

    static string DefaultFor(string engine)
    {
        Assert(ModeAwareTranscriptionRouter.TryMapProvider(engine, out var provider),
            $"the test engine '{engine}' is not routable");
        return ModeAwareTranscriptionRouter.DefaultCloudModelId(provider);
    }

    // 1. THE ISSUE. A Deepgram mode asked to run on OpenAI kept `nova-3-general`
    //    and `BuildCloudRequest` put it in the OpenAI request body verbatim.
    var (openAiLabel, openAiWire) = await Mixed("deepgram", "nova-3-general", "openai");
    Assert(openAiWire != "nova-3-general",
        "an OpenAI request still carries Deepgram's model id (issue #566)");
    Assert(openAiWire == DefaultFor("openai"),
        $"the foreign model was dropped but '{openAiWire}' is not OpenAI's default");
    Assert(openAiLabel == openAiWire,
        $"the reported model '{openAiLabel}' is not the dispatched model '{openAiWire}'");

    // 2. The same in the other direction, so the test cannot pass by accident on
    //    one vendor's default happening to look right.
    foreach (var (storedProvider, storedModel, engine) in new[]
    {
        ("openai", "gpt-4o-transcribe", "deepgram"),
        ("elevenlabs", "scribe_v2", "mistral"),
        ("deepgram", "nova-3-general", "grok"),
        ("assemblyai", "universal-3-5-pro", "soniox"),
    })
    {
        var (label, wire) = await Mixed(storedProvider, storedModel, engine);
        Assert(wire != storedModel,
            $"engine '{engine}' still ran {storedProvider}'s '{storedModel}' (issue #566)");
        Assert(wire == DefaultFor(engine),
            $"engine '{engine}' fell back to '{wire}' rather than its own default");
        // `wire == DefaultFor(engine)` alone would be tautological — the guard
        // and the assertion would call the same function. This second check is
        // the independent one: whatever the guard chose has to pass the
        // membership test for the provider the caller asked for. Grok was
        // exempt until 2026-09-19, because its catalogued model id WAS the empty
        // string; Grok Voice Transcribe 2.0 gave it a real one, so no vendor in
        // this loop is exempt any more.
        Assert(ModeAwareTranscriptionRouter.TryMapProvider(engine, out var target)
                && ModeAwareTranscriptionRouter.CloudModelBelongsToProvider(target, wire),
            $"engine '{engine}' fell back to '{wire}', which is not one of its own models");
        Assert(label == wire, $"engine '{engine}' reported '{label}' but dispatched '{wire}'");
    }

    // 3. ALIAS-RESOLVING, the half a raw string compare gets wrong. `universal`
    //    is a legacy AssemblyAI id that `hw-catalog` resolves to `universal-2`,
    //    a real AssemblyAI model — so it is NOT foreign and must survive. A
    //    guard built on the exact catalog scan would replace it with
    //    Universal-3.5 Pro, a different model at a different rate.
    var (aliasLabel, aliasWire) = await Mixed("hyperwhisper", "universal", "assemblyai");
    Assert(aliasWire == "universal",
        $"a legacy AssemblyAI alias was judged foreign and became '{aliasWire}' (issue #566)");
    Assert(aliasWire != DefaultFor("assemblyai"), "the alias case degenerated into the default case");
    Assert(aliasLabel == aliasWire, "the alias case reported a model it would not have dispatched");

    // 4. Re-asserting the SAME provider keeps the caller's pinned sub-model.
    var (pinnedLabel, pinnedWire) = await Mixed("deepgram", "nova-3-medical", "deepgram");
    Assert(pinnedWire == "nova-3-medical" && pinnedLabel == pinnedWire,
        "re-asserting the mode's own engine dropped its saved sub-model");

    // 5. HyperWhisper Cloud validates the inherited model against the tier. The tier
    //    is seeded explicitly in both halves: leaving it to the entity default
    //    would make the first assertion pass for a reason that has nothing to do
    //    with the behaviour being pinned.
    //
    //    a. A BYOK leftover that the tier does not serve heals to the tier's model.
    var (cloudLabel, cloudWire) = await Mixed(
        "deepgram", "nova-3-general", "cloud", storedTier: "elevenLabsScribeV2");
    Assert(cloudWire == "scribe_v2" && cloudLabel == cloudWire,
        $"engine 'cloud' dispatched '{cloudWire}' rather than the Scribe v2 tier's model");
    //    b. An id the tier DOES serve is kept, even across a provider switch.
    var (cloudPinnedLabel, cloudPinnedWire) = await Mixed(
        "deepgram", "nova-3-medical", "cloud", storedTier: "deepgramNova3");
    Assert(cloudPinnedWire == "nova-3-medical" && cloudPinnedLabel == cloudPinnedWire,
        "engine 'cloud' dropped a sub-model that really is in the mode's tier");

    // 6. Meta keeps its own arm, above the two-part test: `metaMuse` has exactly
    //    one model, so a stored id that is not it can only be stale or foreign
    //    and there is nothing to preserve. Both directions are pinned, because
    //    the meta-to-meta one is the case the "re-asserting the engine" half
    //    would otherwise let through.
    //
    //    The literal is deliberate. It is the deleted hard-coded string, so this
    //    is the assertion that the removal changed nothing on the wire, and that
    //    a catalog change moving Meta's default cannot ship as a silent swap.
    foreach (var storedProvider in new[] { "deepgram", "meta" })
    {
        var (metaLabel, metaWire) = await Mixed(storedProvider, "nova-3-general", "meta");
        Assert(metaWire == "muse-voice-transcribe-1.0" && metaLabel == metaWire,
            $"a {storedProvider} mode run with engine 'meta' dispatched '{metaWire}'");
    }

    // 7. An explicit `model` still wins over everything above — the caller asked
    //    for it by name, and `openapi.yaml` says it is echoed unvalidated.
    using (var paths = new TempPaths())
    {
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);
        var stored = new HyperWhisper.Data.Entities.Mode
        {
            Name = "Stored", IsDefault = true, SortOrder = 1, Language = "en",
            ProviderType = "cloud", Model = "cloud",
            CloudProvider = "deepgram", CloudTranscriptionModel = "nova-3-general",
        };
        await modes.UpsertAsync(stored);
        var transcriber = new FixedTextTranscriber("ok");
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(
            modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");
        var result = await backend.TranscribeAsync(
            new AudioUpload("a.wav", "audio/wav", new byte[] { 1 },
                stored.Id.ToString(), "openai", "gpt-4o-mini-transcribe", null),
            CancellationToken.None);
        var wire = Dispatched(transcriber.Request!, transcriber.Request!.SelectedMode!);
        Assert(wire == "gpt-4o-mini-transcribe" && result.Model == wire,
            $"an explicit model was overridden by the guard and became '{wire}'");
    }
}

/// <summary>
/// `engine: "googlespeech"` / `"microsoftazurespeech"` must fold onto a
/// HyperWhisper Cloud TIER, the way Windows and macOS fold them (issue #575).
/// </summary>
/// <remarks>
/// <para>
/// Both strings are <c>legacyCloudProviderAliases</c> in
/// <c>cloud-stt-catalog.json</c>, and the native heads have always run the
/// request's <c>engine</c> through <c>normalizeCloudProvider</c> before acting
/// on it. This head re-cased them instead, so one documented request routed to
/// a different vendor on the portable head than on the other two.
/// </para>
/// <para>
/// The assertions read what the SEND PATH would really dispatch
/// (<see cref="ModeAwareTranscriptionRouter.BuildCloudRequest"/>), not just the
/// response labels, because the divergence is about which vendor runs. The
/// <c>BaseUrl</c> assertion is the sharpest of them: the unfolded route left it
/// empty, and hw-net's routed builder rejects an empty <c>base_url</c> before
/// any I/O (<c>hyperwhisper_cloud.rs</c>, <c>missing_base_url_errors</c>), so
/// those two engine values could not transcribe on this head at all.
/// </para>
/// <para>
/// The tier ids are written out as literals rather than read back from
/// <c>CloudSttNormalizeCloudProvider</c>. Deriving them from the same call the
/// fix makes would assert nothing; pinning them means a catalog change that
/// moves either fold cannot ship as a silent re-route. Same reasoning as the
/// Meta literal in <see cref="ApplicationBackendForeignCloudModel"/>.
/// </para>
/// </remarks>
static async Task ApplicationBackendLegacyEngineAliases()
{
    // One `{mode_id?, engine, model?}` request against a saved baseline mode,
    // returning the response labels beside the mode the send path received.
    static async Task<(string Engine, string Model, HyperWhisper.Data.Entities.Mode Mode, CloudTranscriptionRequest Wire)> Run(
        string? engine,
        string? model = null,
        bool useStoredMode = false,
        Action<HyperWhisper.Data.Entities.Mode>? seed = null)
    {
        using var paths = new TempPaths();
        var database = new ApplicationDb(paths);
        await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
        var history = new HistoryRepository(database);
        var modes = new ModeRepository(database);
        var stored = new HyperWhisper.Data.Entities.Mode
        {
            Name = "Stored", IsDefault = true, SortOrder = 1, Language = "en",
            ProviderType = "cloud", Model = "cloud",
            CloudProvider = "deepgram", CloudTranscriptionModel = "nova-3-general",
        };
        seed?.Invoke(stored);
        await modes.UpsertAsync(stored);

        var transcriber = new FixedTextTranscriber("ok");
        using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), transcriber, history);
        var backend = new ApplicationLocalApiBackend(
            modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");
        var result = await backend.TranscribeAsync(
            new AudioUpload("a.wav", "audio/wav", new byte[] { 1 },
                useStoredMode ? stored.Id.ToString() : null, engine, model, null),
            CancellationToken.None);
        var request = transcriber.Request!;
        var mode = request.SelectedMode!;
        Assert(ModeAwareTranscriptionRouter.TryMapProvider(mode.CloudProvider, out var provider),
            $"engine '{engine}' produced an unroutable cloudProvider '{mode.CloudProvider}'");
        return (result.Engine, result.Model, mode,
            ModeAwareTranscriptionRouter.BuildCloudRequest("/tmp/none.wav", request, mode, provider));
    }

    // 1. THE ISSUE, in every spelling `openapi.yaml` accepts. Each alias folds
    //    onto HyperWhisper Cloud plus its own tier, and the response says
    //    `hyperwhisper` — the same answer Windows `ApplyEngineModel` and macOS
    //    `applyEngineModel` give.
    //    The MODEL is pinned as a literal too, not only the tier. A run that
    //    resolved Azure MAI to `mai-transcribe-1.5` instead of the tier default
    //    `mai-transcribe-2`, or Gemini to the live variant, would satisfy every
    //    inequality in this file while costing several times as much; the Meta
    //    literal in `ApplicationBackendForeignCloudModel` is pinned for the
    //    same reason.
    foreach (var (alias, tier, routed, model) in new[]
    {
        ("googlespeech", "geminiTranscribe", "gemini-transcribe", "gemini-3.5-transcribe"),
        ("googleSpeech", "geminiTranscribe", "gemini-transcribe", "gemini-3.5-transcribe"),
        ("microsoftazurespeech", "azureMaiTranscribe", "azure-mai", "mai-transcribe-2"),
        ("microsoftAzureSpeech", "azureMaiTranscribe", "azure-mai", "mai-transcribe-2"),
    })
    {
        var run = await Run(alias);
        Assert(run.Mode.CloudProvider == "hyperwhisper",
            $"engine '{alias}' still routes to cloudProvider '{run.Mode.CloudProvider}' (issue #575)");
        Assert(run.Mode.CloudAccuracyTier == tier,
            $"engine '{alias}' folded but left the tier at '{run.Mode.CloudAccuracyTier}' rather than '{tier}'");
        Assert(run.Wire.Provider == CloudTranscriptionProvider.HyperWhisperCloud,
            $"engine '{alias}' dispatched to {run.Wire.Provider}, not HyperWhisper Cloud");
        Assert(run.Wire.RoutedProvider == routed,
            $"engine '{alias}' asked the backend for '{run.Wire.RoutedProvider}' rather than '{routed}'");
        // The unfolded route left BaseUrl null, and the routed builder refuses
        // an empty one before any I/O — so this engine value could not
        // transcribe at all on this head.
        Assert(!string.IsNullOrEmpty(run.Wire.BaseUrl),
            $"engine '{alias}' produced a request with no base URL, which hw-net rejects before sending");
        Assert(run.Engine == "hyperwhisper",
            $"engine '{alias}' answered engine '{run.Engine}', which no other head reports");
        Assert(run.Model == (run.Wire.RoutedModel ?? run.Wire.Model),
            $"engine '{alias}' reported '{run.Model}' but dispatched '{run.Wire.RoutedModel}'");
        Assert(run.Wire.RoutedModel == model,
            $"engine '{alias}' dispatched '{run.Wire.RoutedModel}' rather than the tier default '{model}'");
    }

    // 2. The mixed `{mode_id, engine}` form folds too, and the baseline's
    //    Deepgram model does not survive onto a Gemini run.
    var mixed = await Run("googlespeech", useStoredMode: true);
    Assert(mixed.Mode.CloudProvider == "hyperwhisper" && mixed.Mode.CloudAccuracyTier == "geminiTranscribe",
        "the {mode_id, engine} form did not fold the legacy alias");
    Assert(mixed.Wire.RoutedModel == "gemini-3.5-transcribe",
        $"a Gemini Transcribe run dispatched '{mixed.Wire.RoutedModel}' — the baseline's Deepgram id survived, or the tier default moved");

    // 3. THE #528 CORRECTION, first half: an explicit `model` inside the folded
    //    tier is kept. `azureMaiTranscribe` has two models at different rates,
    //    so writing the tier default here would change what runs and what it
    //    costs.
    var pinned = await Run("microsoftazurespeech", model: "mai-transcribe-1.5");
    Assert(pinned.Wire.RoutedModel == "mai-transcribe-1.5" && pinned.Model == "mai-transcribe-1.5",
        $"a sub-model pinned inside the folded tier became '{pinned.Wire.RoutedModel}' (issue #528)");

    // 4. THE #528 CORRECTION, second half — the one the issue names. A mode
    //    ALREADY on this tier with a pinned sub-model, re-asserting the engine
    //    and sending no model, keeps its sub-model: the INFERRED tier must not
    //    overwrite it.
    var reasserted = await Run("microsoftazurespeech", useStoredMode: true, seed: mode =>
    {
        mode.CloudProvider = "hyperwhisper";
        mode.CloudAccuracyTier = "azureMaiTranscribe";
        mode.CloudTranscriptionModel = "mai-transcribe-1.5";
    });
    Assert(reasserted.Wire.RoutedModel == "mai-transcribe-1.5" && reasserted.Model == "mai-transcribe-1.5",
        $"an inferred tier overwrote the caller's pinned sub-model with '{reasserted.Wire.RoutedModel}' (issue #528)");

    // 5. A stale id the folded tier cannot serve still heals to that tier's
    //    default, because `DispatchedCloudModelId` validates against the NEW
    //    tier. This is why the arm can safely leave the column alone in 4.
    var stale = await Run("microsoftazurespeech", useStoredMode: true, seed: mode =>
        mode.CloudTranscriptionModel = "nova-3-general");
    Assert(stale.Wire.RoutedModel == "mai-transcribe-2" && stale.Model == stale.Wire.RoutedModel,
        $"a foreign id in an Azure MAI run healed to '{stale.Wire.RoutedModel}', not the tier default");

    // 6. CONTROL. A provider id that is NOT a legacy alias is untouched by the
    //    fold: it stays on its own vendor, keeps its own model and does not
    //    acquire a tier. Without this the test would pass for a fix that folded
    //    everything onto HyperWhisper Cloud.
    var control = await Run("deepgram");
    Assert(control.Mode.CloudProvider == "deepgram" && control.Engine == "deepgram",
        $"a non-alias engine was folded to '{control.Mode.CloudProvider}'");
    Assert(control.Wire.Provider == CloudTranscriptionProvider.Deepgram && control.Wire.Model == "nova-3-general",
        $"the control engine dispatched {control.Wire.Provider}/'{control.Wire.Model}'");

    // 7. `engine: "cloud"` keeps its own meaning. It is NOT a catalog alias, so
    //    it must reach HyperWhisper Cloud without inferring any tier — the
    //    baseline mode's tier is what runs.
    var fresh = await Run("hyperwhisper");
    Assert(fresh.Mode.CloudTranscriptionModel == "" && fresh.Wire.RoutedModel == "scribe_v2",
        "the empty Cloud default and the tier's wire model must stay distinct");
    var switched = await Run("hyperwhisper", useStoredMode: true, seed: mode =>
        mode.CloudAccuracyTier = "elevenLabsScribeV2");
    Assert(switched.Mode.CloudTranscriptionModel == "" && switched.Wire.RoutedModel == "scribe_v2",
        "switching from Deepgram kept a foreign model or changed the tier's wire model");
    var legacy = await Run("hyperwhisper", useStoredMode: true, seed: mode =>
    {
        mode.CloudProvider = "hyperwhisper";
        mode.CloudTranscriptionModel = "default";
    });
    Assert(legacy.Mode.CloudTranscriptionModel == "default", "reasserting Cloud rewrote its legacy id");
    var plain = await Run("cloud", useStoredMode: true, seed: mode =>
        mode.CloudAccuracyTier = "elevenLabsScribeV2");
    Assert(plain.Mode.CloudProvider == "hyperwhisper" && plain.Mode.CloudAccuracyTier == "elevenLabsScribeV2",
        $"engine 'cloud' moved the mode's tier to '{plain.Mode.CloudAccuracyTier}'");
}

/// <summary>
/// A written `cloudProvider` folds on create and on patch, the way both native
/// heads fold it (issue #575, second half).
/// </summary>
/// <remarks>
/// macOS <c>ModesEndpoint.swift:129</c>/<c>:516</c> and Windows
/// <c>ModesEndpoints.cs:114</c>/<c>:485</c> both normalize a caller-supplied
/// <c>cloudProvider</c>; this head stored the raw string, so a mode written
/// through the Local API behaved differently from a folded one — and, on this
/// head, could not transcribe at all (see
/// <see cref="ApplicationBackendLegacyEngineAliases"/>).
///
/// The create/patch asymmetry pinned below is not this head's invention: both
/// native heads prefer the INFERRED tier on create and an EXPLICIT one on patch.
/// </remarks>
static async Task ApplicationBackendModeWriteFoldsLegacyProvider()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var modes = new ModeRepository(database);
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");

    static (string Provider, string Tier, string Id) Read(JsonElement mode) =>
        (mode.GetProperty("cloudProvider").GetString() ?? "<null>",
         mode.GetProperty("cloudAccuracyTier").GetString() ?? "<null>",
         mode.GetProperty("id").GetString()!);

    // 1. CREATE folds both aliases, in both spellings, and writes the tier.
    //    Names are indexed because they are unique case-insensitively and the
    //    two spellings of one alias are exactly a case-only pair.
    (string Alias, string Tier)[] aliases =
    [
        ("googlespeech", "geminiTranscribe"),
        ("googleSpeech", "geminiTranscribe"),
        ("microsoftazurespeech", "azureMaiTranscribe"),
        ("microsoftAzureSpeech", "azureMaiTranscribe"),
    ];
    for (var index = 0; index < aliases.Length; index++)
    {
        var (alias, tier) = aliases[index];
        var created = Read(await backend.CreateModeAsync(
            Json(ModeBody($"fold-{index}-{alias}", model: "cloud", extra:
                $$""" "providerType":"cloud","cloudProvider":{{JsonSerializer.Serialize(alias)}} """)),
            CancellationToken.None));
        Assert(created.Provider == "hyperwhisper",
            $"POST /modes stored cloudProvider '{created.Provider}' for '{alias}' (issue #575)");
        Assert(created.Tier == tier,
            $"POST /modes stored tier '{created.Tier}' for '{alias}' rather than '{tier}'");
    }

    // 2. CREATE prefers the inferred tier over one in the same body, which is
    //    what both native heads do (`normalized.AccuracyTier ?? dto...`).
    var conflicting = Read(await backend.CreateModeAsync(
        Json(ModeBody("fold-create-conflict", model: "cloud", extra:
            """ "providerType":"cloud","cloudProvider":"googlespeech","cloudAccuracyTier":"deepgramNova3" """)),
        CancellationToken.None));
    Assert(conflicting.Tier == "geminiTranscribe",
        $"a create body's own tier beat the fold and stored '{conflicting.Tier}'");

    // 3. A NON-alias id passes through, lowercased — the cross-platform storage
    //    spelling `normalize_cloud_provider` exists to produce. Windows persists
    //    camelCase and macOS parses case-sensitively, so the lowercase form is
    //    the one both parsers accept.
    var passthrough = Read(await backend.CreateModeAsync(
        Json(ModeBody("fold-passthrough", model: "cloud", extra:
            """ "providerType":"cloud","cloudProvider":"geminiTranscribe","cloudAccuracyTier":"deepgramNova3" """)),
        CancellationToken.None));
    Assert(passthrough.Provider == "geminitranscribe",
        $"a non-alias provider was stored as '{passthrough.Provider}' rather than lowercased");
    Assert(passthrough.Tier == "deepgramNova3",
        $"a non-alias provider inferred a tier and overwrote the caller's '{passthrough.Tier}'");

    // 4. PATCH folds too, and with no `cloudAccuracyTier` in the patch the
    //    inferred tier lands.
    var patched = Read((await backend.PatchModeAsync(
        passthrough.Id, Json(""" {"cloudProvider":"microsoftazurespeech"} """), CancellationToken.None))!.Value);
    Assert(patched.Provider == "hyperwhisper" && patched.Tier == "azureMaiTranscribe",
        $"PATCH stored '{patched.Provider}'/'{patched.Tier}' for a legacy alias (issue #575)");

    // 5. An EXPLICIT tier in the same PATCH wins over the inferred one, so a
    //    client sending the pair lands as it wrote it. This is the half that is
    //    opposite to create, and it matches both native heads.
    var pair = Read((await backend.PatchModeAsync(
        passthrough.Id, Json(""" {"cloudProvider":"googlespeech","cloudAccuracyTier":"deepgramNova3"} """),
        CancellationToken.None))!.Value);
    Assert(pair.Provider == "hyperwhisper" && pair.Tier == "deepgramNova3",
        $"an explicit tier in the same PATCH lost to the fold and stored '{pair.Tier}'");

    // 6. A mode ALREADY STORED with the raw alias — written by this head before
    //    the fold, or by an install predating the catalog's cloud tiers — must
    //    still accept an unrelated PATCH. That is why the two legacy ids stay in
    //    `CloudProviders`: dropping them would make such a mode un-patchable
    //    forever, naming a field the client never sent.
    var legacy = new HyperWhisper.Data.Entities.Mode
    {
        Id = Guid.NewGuid(), Name = "Legacy raw", SortOrder = 50, Language = "en",
        Preset = "hyper", ProviderType = "cloud", Model = "cloud",
        CloudProvider = "googleSpeech", CloudAccuracyTier = "elevenLabsScribeV2",
        CloudPostProcessingModel = "anthropic:claude-haiku-4-5",
    };
    await modes.UpsertAsync(legacy);
    var renamed = (await backend.PatchModeAsync(
        legacy.Id.ToString(), Json(""" {"name":"Legacy renamed"} """), CancellationToken.None))!.Value;
    Assert(renamed.GetProperty("name").GetString() == "Legacy renamed",
        "an unrelated PATCH on a mode stored with the raw alias was refused");
    // AND it is NOT repaired on read. GET reports the column as stored, because
    // the GUI dictation path reads that same column through the same router — so
    // a read-time rewrite would have the API answer `hyperwhisper` for a Mode the
    // app still routes to `GoogleChirp`, which is a reporting lie rather than a
    // fix. (On this head that route reaches hw-net with a null `BaseUrl` and is
    // rejected before any I/O, so the Mode does not dictate at all. The repair is
    // a one-time STORAGE fold at startup, which Windows and macOS both have and
    // this head does not; it is filed, not done here, because it rewrites user
    // rows outside any API request.)
    Assert(renamed.GetProperty("cloudProvider").GetString() == "googleSpeech",
        "a stored raw alias was rewritten on read, so /modes now reports a provider the mode does not dispatch on");

    // 7. THE GET-ECHO SHAPE, pinned because it is the sharp edge of rule 5. A
    //    client that fetches a Mode, edits one field and PATCHes the whole
    //    document back is sending an explicit `cloudAccuracyTier` — the Mode's
    //    current one — so the provider folds and the OLD tier stays. That is the
    //    documented rule applied faithfully, not a special case, and it is the
    //    reason `local-api.mdx` tells callers to patch only the keys they are
    //    changing and to repair a legacy Mode with `cloudProvider` alone.
    var echoSource = (await backend.GetModeAsync(legacy.Id.ToString(), CancellationToken.None))!.Value;
    Assert(echoSource.GetProperty("cloudAccuracyTier").GetString() == "elevenLabsScribeV2",
        "the echo fixture no longer carries the tier this case is about");
    var echoed = (await backend.PatchModeAsync(legacy.Id.ToString(), echoSource, CancellationToken.None))!.Value;
    Assert(echoed.GetProperty("cloudProvider").GetString() == "hyperwhisper",
        "echoing a whole GET document back did not fold the provider");
    Assert(echoed.GetProperty("cloudAccuracyTier").GetString() == "elevenLabsScribeV2",
        "the echoed tier lost to the inferred one, which contradicts the documented patch rule");

    // 8. An explicit null still clears the column rather than folding.
    var cleared = (await backend.PatchModeAsync(
        legacy.Id.ToString(), Json(""" {"cloudProvider":null,"providerType":"local","localEngine":"whisper","model":"base"} """),
        CancellationToken.None))!.Value;
    Assert(cleared.GetProperty("cloudProvider").ValueKind == JsonValueKind.Null,
        "an explicit null cloudProvider was not cleared");
}

static async Task ModePatchNulls()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(new ModeRepository(database), history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    var created = await backend.CreateModeAsync(Json(ModeBody("Nullable", model: "cloud", extra: """
        "customInstructions":"brief","userSystemPrompt":"formal","languageModel":"example",
        "cloudTranscriptionModel":"example","cloudTranscriptionDomain":"medical","cloudProvider":"deepgram",
        "postProcessingMode":1,"postProcessingProvider":"openai","englishSpelling":"british","geminiCustomPrompt":"names"
        """)), default);
    var id = created.GetProperty("id").GetString()!;
    async Task<JsonElement> Patch(string body) => (await backend.PatchModeAsync(id, Json(body), default))!.Value;
    var repeated = await Patch("""{"postProcessingMode":1,"postProcessingProvider":null}""");
    Assert(repeated.GetProperty("postProcessingMode").GetInt32() == 1
        && repeated.GetProperty("postProcessingProvider").ValueKind == JsonValueKind.Null,
        "repeating the enabled mode prevented clearing its provider");
    await Patch("""{"postProcessingProvider":"openai"}""");
    var tier = await Patch("""{"cloudAccuracyTier":null}""");
    Assert(tier.GetProperty("cloudAccuracyTier").ValueKind == JsonValueKind.Null &&
        tier.GetProperty("cloudPostProcessingModel").ValueKind == JsonValueKind.String, "null and omission were confused");
    var model = await Patch("""{"cloudPostProcessingModel":null}""");
    Assert(model.GetProperty("cloudPostProcessingModel").ValueKind == JsonValueKind.Null, "cloud model did not clear");
    var folded = await Patch("""{"cloudProvider":"googlespeech","cloudAccuracyTier":null}""");
    Assert(folded.GetProperty("cloudAccuracyTier").ValueKind == JsonValueKind.Null, "inference overrode explicit null");
    string[] fields = ["customInstructions", "userSystemPrompt", "languageModel", "cloudTranscriptionModel",
        "cloudTranscriptionDomain", "cloudProvider", "postProcessingProvider", "englishSpelling", "geminiCustomPrompt"];
    await Patch(JsonSerializer.Serialize(fields.ToDictionary(key => key, _ => (string?)null)));
    await Patch("""{"language":"fr","unknownField":null}""");
    var saved = (await backend.GetModeAsync(id, default))!.Value;
    foreach (var key in fields.Append("cloudAccuracyTier").Append("cloudPostProcessingModel"))
        Assert(created.GetProperty(key).ValueKind == JsonValueKind.String && saved.GetProperty(key).ValueKind == JsonValueKind.Null,
            $"cleared {key} did not survive a later PATCH and GET");
    Assert(saved.GetProperty("language").GetString() == "fr", "an unknown null field blocked an unrelated edit");
    await AssertThrowsAsync<ArgumentException>(() => Patch("""{"postProcessingMode":2}"""));
    foreach (var key in new[] { "cloudAccuracyTier", "cloudPostProcessingModel" })
        await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(
            Json(ModeBody("Invalid", extra: $$""" "{{key}}":null """)), default).AsTask());
}

static async Task RestoreLocalModel()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(new ModeRepository(database), history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");
    foreach (var (engine, model) in new[] { ("whisper", "medium"), ("parakeet", "parakeet-v2") })
    {
        var created = await backend.CreateModeAsync(Json(ModeBody(engine, model: model,
            extra: $$""" "localEngine":"{{engine}}" """)), default);
        var id = created.GetProperty("id").GetString()!;
        foreach (var cloudPatch in new[] { """{"providerType":"cloud"}""", """{"model":"cloud"}""" })
        {
            var cloud = (await backend.PatchModeAsync(id, Json(cloudPatch), default))!.Value;
            Assert(cloud.GetProperty("model").GetString() == "cloud", "cloud sentinel missing");
            var local = (await backend.PatchModeAsync(id, Json("""{"providerType":"local"}"""), default))!.Value;
            var saved = (await backend.GetModeAsync(id, default))!.Value;
            foreach (var mode in new[] { local, saved })
                Assert(mode.GetProperty("providerType").GetString() == "local" && mode.GetProperty("model").GetString() == model,
                    $"returning from cloud lost {model}");
        }
    }
    var legacy = new HyperWhisper.Data.Entities.Mode { Name = "Legacy", ProviderType = "local", Model = "tiny" };
    await new ModeRepository(database).UpsertAsync(legacy);
    await backend.PatchModeAsync(legacy.Id.ToString(), Json("""{"model":"cloud"}"""), default);
    var restored = (await backend.PatchModeAsync(legacy.Id.ToString(), Json("""{"providerType":"local"}"""), default))!.Value;
    Assert(restored.GetProperty("model").GetString() == "tiny", "the cloud sentinel overwrote the only local id");

    var cloudOnly = await backend.CreateModeAsync(Json(ModeBody("No previous model", model: "cloud")), default);
    var cloudId = cloudOnly.GetProperty("id").GetString()!;
    await AssertThrowsAsync<ArgumentException>(() => backend.PatchModeAsync(cloudId,
        Json("""{"providerType":"local"}"""), default).AsTask());
    var named = (await backend.PatchModeAsync(cloudId, Json("""{"providerType":"local","model":"small"}"""), default))!.Value;
    Assert(named.GetProperty("model").GetString() == "small", "an explicit model did not override the cloud sentinel");
}

// Issue #1687. `model` was written into `Model` and `ModelType` (the Whisper
// field) for every engine, and `NormalizeMode` then put the stored Parakeet
// model back into `Model`. So a PATCH that changed a Parakeet mode's model
// answered ok, kept the old model, and overwrote the Whisper model.
static async Task ApplicationBackendModelRoutesByEngine()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var modes = new ModeRepository(database);
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");

    HyperWhisper.Data.Entities.Mode LocalMode(string name, int sortOrder, string engine, string? parakeet, string whisper) => new()
    {
        Id = Guid.NewGuid(), Name = name, SortOrder = sortOrder, Language = "en", Preset = "hyper",
        ProviderType = "local", LocalEngine = engine, LocalParakeetModel = parakeet,
        Model = engine == "parakeet" ? parakeet : whisper, ModelType = whisper,
        IsDefault = sortOrder == 0, CloudAccuracyTier = "elevenLabsScribeV2",
        CloudPostProcessingModel = "anthropic:claude-haiku-5-5",
    };
    async Task<HyperWhisper.Data.Entities.Mode> Stored(Guid id) => (await modes.ListAsync()).Single(item => item.Id == id);

    // 1. The issue's case: a Parakeet mode on v3 (its Whisper model is `small`).
    var parakeet = LocalMode("Parakeet", 0, "parakeet", "parakeet-v3", "small");
    await modes.UpsertAsync(parakeet);
    var patched = (await backend.PatchModeAsync(parakeet.Id.ToString(), Json(""" {"model":"parakeet-v2"} """), CancellationToken.None))!.Value;
    var row = await Stored(parakeet.Id);
    Assert(row.LocalParakeetModel == "parakeet-v2",
        $"PATCH model on a Parakeet mode left localParakeetModel '{row.LocalParakeetModel}' (issue #1687)");
    Assert(row.Model == "parakeet-v2", $"PATCH model on a Parakeet mode left Model '{row.Model}'");
    Assert(row.ModelType == "small", $"PATCH model on a Parakeet mode overwrote the Whisper model with '{row.ModelType}'");
    Assert(patched.GetProperty("localParakeetModel").GetString() == "parakeet-v2",
        "the PATCH answer does not report the Parakeet model the mode now uses");

    // 2. Engine and model in one PATCH on a Whisper Small mode: the model goes
    //    to the engine the same PATCH asks for, and the Whisper model stays.
    var whisper = LocalMode("Whisper", 1, "whisper", null, "small");
    await modes.UpsertAsync(whisper);
    var switched = (await backend.PatchModeAsync(whisper.Id.ToString(), Json(""" {"model":"parakeet-v2","localEngine":"parakeet"} """), CancellationToken.None))!.Value;
    var fetched = (await backend.GetModeAsync(whisper.Id.ToString(), default))!.Value;
    var listed = (await backend.GetModesAsync(default)).Single(item => item.GetProperty("id").GetGuid() == whisper.Id);
    foreach (var mode in new[] { switched, fetched, listed })
        Assert(mode.GetProperty("model").GetString() == "parakeet-v2", "the API returned the inactive Whisper model");
    row = await Stored(whisper.Id);
    Assert(row.LocalEngine == "parakeet" && row.LocalParakeetModel == "parakeet-v2",
        $"PATCH localEngine+model stored '{row.LocalEngine}'/'{row.LocalParakeetModel}' (issue #1687)");
    Assert(row.ModelType == "small", $"PATCH localEngine+model overwrote the Whisper model with '{row.ModelType}'");

    // 3. An explicit localParakeetModel wins over model, whatever the key order.
    _ = await backend.PatchModeAsync(parakeet.Id.ToString(), Json(""" {"localParakeetModel":"parakeet-v3","model":"qwen3-asr-0.6b"} """), CancellationToken.None);
    row = await Stored(parakeet.Id);
    Assert(row.LocalParakeetModel == "parakeet-v3", $"model beat an explicit localParakeetModel: '{row.LocalParakeetModel}'");

    // 4. A null model on a Parakeet mode keeps its Parakeet model.
    _ = await backend.PatchModeAsync(parakeet.Id.ToString(), Json(""" {"model":null} """), CancellationToken.None);
    row = await Stored(parakeet.Id);
    Assert(row.LocalParakeetModel == "parakeet-v3" && row.Model == "parakeet-v3",
        $"a null model changed the Parakeet mode to '{row.LocalParakeetModel}'/'{row.Model}'");

    // 5. A Whisper id on a Parakeet mode is refused, not silently dropped.
    await AssertThrowsAsync<ArgumentException>(() =>
        backend.PatchModeAsync(parakeet.Id.ToString(), Json(""" {"model":"medium"} """), CancellationToken.None).AsTask());
    row = await Stored(parakeet.Id);
    Assert(row.LocalParakeetModel == "parakeet-v3" && row.ModelType == "small", "a refused PATCH changed the stored mode");

    // 6. Unchanged: a Whisper mode's model still goes to the Whisper field.
    var other = LocalMode("Whisper two", 2, "whisper", null, "base");
    await modes.UpsertAsync(other);
    _ = await backend.PatchModeAsync(other.Id.ToString(), Json(""" {"model":"medium"} """), CancellationToken.None);
    row = await Stored(other.Id);
    Assert(row.ModelType == "medium" && row.Model == "medium", $"PATCH model on a Whisper mode stored '{row.ModelType}'/'{row.Model}'");

    // 7. Create routes the same way: a Parakeet body's model is its Parakeet model.
    var created = await backend.CreateModeAsync(Json(ModeBody("Created parakeet", model: "parakeet-v2",
        extra: """ "providerType":"local","localEngine":"parakeet" """)), CancellationToken.None);
    row = await Stored(Guid.Parse(created.GetProperty("id").GetString()!));
    Assert(row.LocalParakeetModel == "parakeet-v2" && row.Model == "parakeet-v2",
        $"POST a Parakeet mode with model stored '{row.LocalParakeetModel}'/'{row.Model}'");
}

// The Linux catalog advertises capability keys (`local/parakeet/parakeet-v3`),
// and the catalog check compared them with the bare id a mode stores. So the
// real app refused every local mode write, even a rename (found while proving
// issue #1687).
static async Task ApplicationBackendLocalModeMatchesCatalogKeys()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var modes = new ModeRepository(database);
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new KeyedCatalog(), new DiskPrivateFiles(), paths, "1.0");

    var parakeet = new HyperWhisper.Data.Entities.Mode
    {
        Id = Guid.NewGuid(), Name = "Parakeet", SortOrder = 0, IsDefault = false, Language = "en", Preset = "hyper",
        ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", Model = "parakeet-v3",
        ModelType = "small", CloudAccuracyTier = "elevenLabsScribeV2", CloudPostProcessingModel = "anthropic:claude-haiku-5-5",
    };
    await modes.UpsertAsync(parakeet);
    var renamed = (await backend.PatchModeAsync(parakeet.Id.ToString(), Json(""" {"name":"Parakeet renamed"} """), CancellationToken.None))!.Value;
    Assert(renamed.GetProperty("name").GetString() == "Parakeet renamed", "a rename of a local mode was refused");
    var patched = (await backend.PatchModeAsync(parakeet.Id.ToString(), Json(""" {"model":"parakeet-v2"} """), CancellationToken.None))!.Value;
    Assert(patched.GetProperty("localParakeetModel").GetString() == "parakeet-v2",
        "PATCH model on a Parakeet mode did not land against the keyed catalog (issue #1687)");

    _ = await backend.CreateModeAsync(Json(ModeBody("Whisper small", model: "small",
        extra: """ "providerType":"local","localEngine":"whisper" """)), CancellationToken.None);
    // The check still bites: `large-v3` is a known Whisper id the catalog does
    // not advertise, and a cloud key ending in `-large-v3` is no match.
    await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(Json(ModeBody("Whisper large", model: "large-v3",
        extra: """ "providerType":"local","localEngine":"whisper" """)), CancellationToken.None).AsTask());
}

static async Task ApplicationBackendModeValidation()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var modes = new ModeRepository(database);
    var history = new HistoryRepository(database);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), new UnavailableTranscriber(), history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new FullCatalog(), new DiskPrivateFiles(), paths, "1.0");
    // Both Gemini ids: `gemini` (multimodal) and `geminiTranscribe` (BYOK Gemini
    // 3.5 Transcribe). The camelCase spelling is what Windows persists, so the
    // create path must ACCEPT it as well as the lowercase one macOS writes.
    //
    // What it STORES is a different question since issue #575: the value goes
    // through `normalize_cloud_provider` first, so `geminiTranscribe` is stored
    // lowercased and the two legacy aliases here (`microsoftAzureSpeech`,
    // `googleSpeech`) are stored as `hyperwhisper` plus a tier. This list is
    // still the right input set — it is the set of spellings a cross-platform
    // client sends — and `ApplicationBackendModeWriteFoldsLegacyProvider` is
    // where the stored result is pinned.
    string[] providers = ["openai", "groq", "deepgram", "assemblyai", "elevenlabs", "mistral", "soniox", "hyperwhisper", "gemini", "geminiTranscribe", "geminitranscribe", "grok", "microsoftAzureSpeech", "googleSpeech", "meta"];
    // Mode names are unique case-insensitively, so index them: two spellings of
    // the same provider id are a legitimate pair of cases to accept.
    // Every body here carries the documented seven now (issue #356 Decision B).
    // The catalog rules under test are unchanged; only the required-key floor
    // moved, and it moved on this head from nothing to `openapi.yaml`'s list.
    for (var index = 0; index < providers.Length; index++)
        _ = await backend.CreateModeAsync(
            Json(ModeBody($"cloud-{index}-{providers[index]}", extra: $$"""
                "providerType":"cloud","cloudProvider":{{JsonSerializer.Serialize(providers[index])}}
                """)),
            CancellationToken.None);
    await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(Json(ModeBody("Unknown cloud", extra: """ "providerType":"cloud","cloudProvider":"azure" """)), CancellationToken.None).AsTask());
    await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(Json(ModeBody("Unknown engine", extra: """ "providerType":"local","localEngine":"vosk" """)), CancellationToken.None).AsTask());
    await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(Json(ModeBody("Wrong whisper", extra: """ "providerType":"local","localEngine":"whisper" """, model: "parakeet-v3")), CancellationToken.None).AsTask());
    await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(Json(ModeBody("Wrong parakeet", extra: """ "providerType":"local","localEngine":"parakeet","localParakeetModel":"base" """)), CancellationToken.None).AsTask());
    _ = await backend.CreateModeAsync(Json(ModeBody("Valid whisper", extra: """ "providerType":"local","localEngine":"whisper" """, model: "large-v3")), CancellationToken.None);
    _ = await backend.CreateModeAsync(Json(ModeBody("Valid parakeet", extra: """ "providerType":"local","localEngine":"parakeet","localParakeetModel":"parakeet-v3" """)), CancellationToken.None);
    // The required-key floor is enforced on the create path itself, not only
    // over HTTP: a body that would have created a mode called "Default" before
    // #356 now fails, and fails as a request error rather than a catalog one.
    await AssertThrowsAsync<LocalApiFailureException>(() => backend.CreateModeAsync(Json("{}"), CancellationToken.None).AsTask());
    // A null vocabulary term is refused at the PARSE, so it never reaches
    // `FfiConverterSequenceString.AllocationSize`. Over HTTP the two answers are
    // indistinguishable — `ArgumentNullException` IS an `ArgumentException`, and
    // the middleware collapses both into the same 400 — so the exception TYPE is
    // the only thing that says which side of the FFI boundary failed.
    var nullTerm = await AssertThrowsAsync<ArgumentException>(() =>
        backend.CreateModeAsync(Json(ModeBody("Null vocab", extra: "\"customVocabulary\":[\"ok\",null]")), CancellationToken.None).AsTask());
    Assert(nullTerm is not ArgumentNullException,
        "a null vocabulary term reached the FFI converter and threw inside it rather than being refused at the parse");
    Assert(nullTerm.Message == "'customVocabulary' must be an array of strings.",
        $"the null-term parse failure says \"{nullTerm.Message}\"");
    Assert((await modes.ListAsync()).Count(item => item.IsDefault) == 1, "create operations did not preserve exactly one default mode");
}

static JsonElement Json(string value)
{
    using var document = JsonDocument.Parse(value);
    return document.RootElement.Clone();
}

/// <summary>
/// A create body carrying the seven keys <c>openapi.yaml</c> marks
/// <c>required</c> (issue #356 item 2, Decision B), plus whatever else the case
/// under test needs.
/// </summary>
/// <remarks>
/// This head required NO key before #356: <c>POST /modes {}</c> answered 200 and
/// created a mode called "Default". Windows required only <c>name</c>. macOS has
/// required all seven since it shipped, because its <c>ModeDTO</c> declares them
/// non-optional, and that is the set the published contract carries — so two
/// heads are catching up to the third rather than the doc being weakened.
/// </remarks>
/// <summary>
/// Issues #1689 and #1709: <c>openapi.yaml</c> lets <c>POST /modes</c> omit
/// <c>cloudProvider</c>, and macOS and Windows read that omission as HyperWhisper
/// Cloud. This head refused the write ("Cloud provider is invalid."), and had it
/// stored, its router would have failed every transcription with "The selected
/// cloud transcription provider is not supported."
/// </summary>
/// <remarks>
/// Driven end to end: the body goes through the real HTTP pipeline into the real
/// backend and database, and the stored mode is then dictated through
/// <c>POST /transcribe</c> into the real <see cref="ModeAwareTranscriptionRouter"/>,
/// with only the network client faked. The stored value stays null — the rule is
/// a READ rule — so <c>GET /modes</c> keeps answering without a provider.
/// </remarks>
static async Task ApplicationBackendBlankCloudProviderRunsHyperWhisperCloud()
{
    using var paths = new TempPaths();
    var database = new ApplicationDb(paths);
    await using (var context = database.CreateContext()) await context.Database.EnsureCreatedAsync();
    var history = new HistoryRepository(database);
    var modes = new ModeRepository(database);
    var cloud = new RecordingBatchCloud();
    using var router = new ModeAwareTranscriptionRouter(new UnavailableTranscriber(), new UnavailableTranscriber(), cloud);
    using var workflow = new TranscriptionWorkflow(new NoRecorder(), new NoDevices(), router, history);
    var backend = new ApplicationLocalApiBackend(modes, history, workflow, new EmptyCatalog(), new DiskPrivateFiles(), paths, "1.0");
    await using var fixture = await Fixture.Create(backend: backend);
    fixture.Authenticate();

    // The issue's body, verbatim.
    using (var body = new StringContent(
        """{"name":"S8 Cloud","preset":"hyper","language":"en","model":"cloud","punctuation":true,"capitalization":true,"profanityFilter":false,"postProcessingMode":0}""",
        Encoding.UTF8, "application/json"))
    {
        var response = await fixture.Client.PostAsync("/modes", body);
        Assert(response.StatusCode == HttpStatusCode.OK, $"POST /modes with no cloudProvider answered {(int)response.StatusCode}");
        var created = await response.Content.ReadAsStringAsync();
        using var envelope = JsonDocument.Parse(created);
        Assert(!(envelope.RootElement.TryGetProperty("ok", out var ok) && !ok.GetBoolean()),
            $"POST /modes with no cloudProvider was refused: {created}");
    }

    // Only an OMITTED provider is the blank case. An empty or whitespace string is
    // refused exactly as before #1709: stored verbatim, another head could read it
    // as an id rather than as blank and route the mode to a BYOK provider.
    foreach (var (name, provider) in new[] { ("S8 Empty", ""), ("S8 Spaces", "   ") })
    {
        using var body = new StringContent(
            ModeBody(name, extra: $$""" "cloudProvider":{{JsonSerializer.Serialize(provider)}} """, model: "cloud"),
            Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/modes", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert(response.StatusCode == HttpStatusCode.BadRequest,
            $"POST /modes with cloudProvider {JsonSerializer.Serialize(provider)} answered {(int)response.StatusCode}: {text}");
        Assert(text.Contains("\"INVALID_REQUEST\"", StringComparison.Ordinal),
            $"POST /modes with cloudProvider {JsonSerializer.Serialize(provider)} did not answer INVALID_REQUEST: {text}");
        Assert((await modes.ListAsync()).All(mode => mode.Name != name),
            $"POST /modes with cloudProvider {JsonSerializer.Serialize(provider)} stored a mode");
        // The 400 is the cloud-provider check itself (the pre-#1709 refusal), not some other rule.
        var refused = await AssertThrowsAsync<ArgumentException>(() => backend.CreateModeAsync(
            Json(ModeBody(name, extra: $$""" "cloudProvider":{{JsonSerializer.Serialize(provider)}} """, model: "cloud")),
            CancellationToken.None).AsTask());
        Assert(refused.Message == "Cloud provider is invalid.",
            $"cloudProvider {JsonSerializer.Serialize(provider)} was refused for another reason: {refused.Message}");
    }

    var stored = (await modes.ListAsync()).Single(mode => mode.Name == "S8 Cloud");
    Assert(stored.ProviderType == "cloud", $"the posted mode stored providerType '{stored.ProviderType}', not cloud");
    Assert(string.IsNullOrEmpty(stored.CloudProvider),
        $"the blank provider must stay blank in storage (a read rule only), got '{stored.CloudProvider}'");

    // GET /modes still answers without a provider, as macOS and Windows do.
    using (var listed = JsonDocument.Parse(await fixture.Client.GetStringAsync("/modes")))
    {
        var text = listed.RootElement.GetRawText();
        Assert(text.Contains("S8 Cloud", StringComparison.Ordinal), "GET /modes does not list the posted mode");
        Assert(!text.Contains("\"cloudProvider\":\"hyperwhisper\"", StringComparison.Ordinal),
            "GET /modes now reports a cloudProvider the caller never stored");
    }

    // The router's own parse, through the shared rule.
    Assert(ModeAwareTranscriptionRouter.TryMapProvider(
            SharedCoreBridge.EffectiveModeCloudProvider(stored.CloudProvider), out var mapped)
        && mapped == CloudTranscriptionProvider.HyperWhisperCloud,
        $"the router maps the posted mode to {mapped}, not HyperWhisperCloud");

    // And the real dispatch: dictate with that mode over HTTP.
    using var upload = new MultipartFormDataContent();
    upload.Add(new ByteArrayContent([1, 2, 3, 4]), "audio", "s8.wav");
    upload.Add(new StringContent(stored.Id.ToString("D")), "mode_id");
    var transcribed = await fixture.Client.PostAsync("/transcribe", upload);
    var transcribedBody = await transcribed.Content.ReadAsStringAsync();
    Assert(cloud.LastRequest is not null,
        $"the blank-provider mode never reached the cloud client: {(int)transcribed.StatusCode} {transcribedBody}");
    Assert(cloud.LastRequest!.Provider == CloudTranscriptionProvider.HyperWhisperCloud,
        $"the blank-provider mode was dispatched to {cloud.LastRequest.Provider}, not HyperWhisperCloud");
    Assert(transcribed.StatusCode == HttpStatusCode.OK && transcribedBody.Contains("cloud words", StringComparison.Ordinal),
        $"/transcribe did not return the cloud transcript: {(int)transcribed.StatusCode} {transcribedBody}");
}

static string ModeBody(string name, string? extra = null, string model = "base") =>
    $$"""
    {"name":{{JsonSerializer.Serialize(name)}},"preset":"hyper","language":"en","model":{{JsonSerializer.Serialize(model)}},"punctuation":true,"capitalization":true,"profanityFilter":false{{(extra is null ? "" : "," + extra)}}}
    """;

static async Task<T> AssertThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T caught) { return caught; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task ShutdownFailureCleanup()
{
    using var paths = new TempPaths();
    async Task<Microsoft.AspNetCore.Builder.WebApplication> Start(int port, string token, CancellationToken cancellationToken)
    {
        var app = PortableLocalApi.Build([], new PortableLocalApiOptions(token, port), new FakeBackend(), builder =>
            builder.Services.AddHostedService<ThrowOnStopService>());
        await app.StartAsync(cancellationToken);
        return app;
    }
    await using var host = new PortableLocalApiHost(new DiskPrivateFiles(), paths, new FakeBackend(), "1.0", 0, applicationStarter: Start);
    Assert((await host.StartAsync()).IsRunning && File.Exists(host.DiscoveryPath), "throwing host did not start");
    var stopped = await host.StopAsync();
    Assert(stopped.Failure?.Code == "local_api.shutdown" && !File.Exists(host.DiscoveryPath), "host exception escaped or left discovery behind");
}

static async Task FailedStartCleanup()
{
    using var paths = new TempPaths();
    async Task<Microsoft.AspNetCore.Builder.WebApplication> Start(int port, string token, CancellationToken cancellationToken)
    {
        var app = PortableLocalApi.Build([], new PortableLocalApiOptions(token, port), new FakeBackend(), builder =>
            builder.Services.AddHostedService<ThrowOnStopService>());
        await app.StartAsync(cancellationToken);
        return app;
    }
    await using var host = new PortableLocalApiHost(new FailDiscoveryPrivateFiles(), paths, new FakeBackend(), "1.0", 0, applicationStarter: Start);
    var state = await host.StartAsync();
    Assert(!state.IsRunning && state.Failure?.Code == "local_api.discovery", "failed discovery cleanup escaped or changed failure");
    Assert(!File.Exists(host.DiscoveryPath), "failed start left discovery behind");
}

static Task HostOptionsValidation()
{
    using var paths = new TempPaths();
    AssertThrows<ArgumentOutOfRangeException>(() => new PortableLocalApiHost(new DiskPrivateFiles(), paths, new FakeBackend(), "1.0", -1));
    AssertThrows<ArgumentOutOfRangeException>(() => new PortableLocalApiHost(new DiskPrivateFiles(), paths, new FakeBackend(), "1.0", 65_536));
    AssertThrows<ArgumentOutOfRangeException>(() => new PortableLocalApiHost(new DiskPrivateFiles(), paths, new FakeBackend(), "1.0", 0, maxRequestBytes: 0));
    AssertThrows<ArgumentOutOfRangeException>(() => new PortableLocalApiHost(new DiskPrivateFiles(), paths, new FakeBackend(), "1.0", 0, maxRequestBytes: 10, maxUploadBytes: 11));
    return Task.CompletedTask;
}

static void AssertThrows<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task<bool> HasFailureEnvelope(HttpResponseMessage response)
{
    using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    return document.RootElement.TryGetProperty("ok", out var ok) && !ok.GetBoolean() && document.RootElement.TryGetProperty("error", out _);
}

/// <summary>
/// The `error.message` of a failure envelope. `AssertBusinessFailure` checks the
/// status and the code only, so a message that drifted from the shared core's
/// would go unnoticed — the gap `SharedSizeLimits` closes (issue #375).
///
/// Reads the buffered string rather than the content stream, so it composes
/// with `AssertBusinessFailure` on the same response.
/// </summary>
static async Task<string?> FailureMessage(HttpResponseMessage response)
{
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return document.RootElement.GetProperty("error").GetProperty("message").GetString();
}

/// <summary>The `error.code` of a failure envelope, whatever the status.</summary>
static async Task<string?> FailureCode(HttpResponseMessage response)
{
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return document.RootElement.GetProperty("error").GetProperty("code").GetString();
}

/// <summary>
/// The `error.hint` of a failure envelope, or null when it was OMITTED. A hint
/// that is absent must not be written as `null` (issue #289), so this reads a
/// missing member and a null member as the same answer on purpose — the
/// assertion that matters is the presence split between create and patch.
/// </summary>
static async Task<string?> FailureHint(HttpResponseMessage response)
{
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return document.RootElement.GetProperty("error").TryGetProperty("hint", out var hint) ? hint.GetString() : null;
}

/// <summary>
/// A business outcome: HTTP 200, the failure envelope, and a code from the
/// closed set (issue #289). This head used to answer 404/413/503/408 here, and
/// a client that trusted the status never read the code.
/// </summary>
static async Task AssertBusinessFailure(HttpResponseMessage response, string code, string what)
{
    Assert(response.StatusCode == HttpStatusCode.OK, $"{what}: business failures must be HTTP 200, got {(int)response.StatusCode}");
    using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    Assert(document.RootElement.TryGetProperty("ok", out var ok) && !ok.GetBoolean(), $"{what}: missing ok:false");
    Assert(document.RootElement.TryGetProperty("error", out var error), $"{what}: missing error object");
    var actual = error.GetProperty("code").GetString();
    Assert(actual == code, $"{what}: expected {code}, got {actual}");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static class SignalChild
{
    public const string Mode = "--host-local-api-until-signalled";

    public static System.Diagnostics.Process Start(string root, string scenario)
    {
        var host = Environment.ProcessPath!;
        var info = new System.Diagnostics.ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        // `dotnet run` starts the apphost; the coverage script starts `dotnet <dll>`.
        if (Path.GetFileNameWithoutExtension(host) == "dotnet") info.ArgumentList.Add(typeof(SignalChild).Assembly.Location);
        info.ArgumentList.Add(Mode);
        info.ArgumentList.Add(root);
        info.ArgumentList.Add(scenario);
        return System.Diagnostics.Process.Start(info)!;
    }

    /// <summary>
    /// Prints `READY &lt;base address or -&gt; &lt;discovery path&gt;` at the
    /// moment the parent must send its signal.
    /// </summary>
    public static async Task HostUntilSignalledAsync(string root, string scenario)
    {
        using var paths = new TempPaths(root);
        var discovery = Path.Combine(root, "local-api.json");
        var backend = new FakeBackend();
        Func<int, string, CancellationToken, Task<Microsoft.AspNetCore.Builder.WebApplication>>? starter = scenario != "drain" ? null : async (port, token, cancellationToken) =>
        {
            var app = PortableLocalApi.Build([], new PortableLocalApiOptions(token, port), backend, builder => builder.Services.AddHostedService(_ => new SlowDrain(discovery)));
            await app.StartAsync(cancellationToken);
            return app;
        };
        IPrivateFileService files = scenario == "write" ? new BlockingDiscoveryWrite() : new DiskPrivateFiles();
        var host = new PortableLocalApiHost(files, paths, backend, "1.0", 0, applicationStarter: starter);
        var state = await host.StartAsync();
        if (!state.IsRunning) throw new InvalidOperationException($"child host did not start: {state.Failure}");
        if (host.DiscoveryPath != discovery) throw new InvalidOperationException($"unexpected discovery path {host.DiscoveryPath}");
        switch (scenario)
        {
            case "live":
                Console.WriteLine($"READY {state.BaseAddress} {discovery}");
                break;
            case "drain":
                _ = host.StopAsync(); // SlowDrain prints READY and holds the drain open
                break;
            case "stopped":
                if ((await host.StopAsync()).IsRunning) throw new InvalidOperationException("child host did not stop");
                // Stands in for a file the next host instance would own.
                File.WriteAllText(discovery, "{}");
                Console.WriteLine($"READY - {discovery}");
                break;
            default:
                throw new InvalidOperationException($"unknown scenario {scenario}");
        }
        // Bounded, so a parent killed mid-test cannot orphan a live listener.
        await Task.Delay(TimeSpan.FromMinutes(2));
    }

    /// <summary>Holds StartAsync inside the discovery write, after the file is on disk.</summary>
    private sealed class BlockingDiscoveryWrite : DiskPrivateFiles
    {
        public override PlatformResult WriteAllTextAtomically(string path, string contents)
        {
            var result = base.WriteAllTextAtomically(path, contents);
            if (path.EndsWith("local-api.json", StringComparison.Ordinal))
            {
                Console.WriteLine($"READY - {path}");
                Thread.Sleep(TimeSpan.FromMinutes(2));
            }
            return result;
        }
    }

    /// <summary>Holds StopAsync inside the web host's drain.</summary>
    private sealed class SlowDrain(string discovery) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Console.WriteLine($"READY - {discovery}");
            await Task.Delay(TimeSpan.FromMinutes(2), CancellationToken.None);
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    public static extern int Send(int pid, int signal);
}

sealed class Fixture : IAsyncDisposable
{
    public const string Token = "test-only-local-token-with-enough-entropy";
    /// <summary>
    /// Never bound — `UseTestServer` replaces Kestrel — but it is what the
    /// origin guard checks the `Host` header against.
    /// </summary>
    public const int ConfiguredPort = 51671;
    /// <summary>
    /// The request cap every fixture server runs with. Small on purpose, so an
    /// over-limit request costs four kilobytes rather than fifty megabytes.
    /// Named rather than inlined so `SharedSizeLimits` can hit the boundary
    /// exactly without retyping the number (issue #375).
    /// </summary>
    public const int MaxRequestBytes = 4096;
    public required Microsoft.AspNetCore.Builder.WebApplication App { get; init; }
    public required HttpClient Client { get; init; }
    public required FakeBackend Backend { get; init; }
    public required string AllowedRoot { get; init; }
    public void Authenticate() => Client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
    public static async Task<Fixture> Create(int maxUpload = 1024, ILocalApiBackend? backend = null,
        Func<PortableLocalApiOptions, PortableLocalApiOptions>? adjust = null)
    {
        backend ??= new FakeBackend();
        var allowedRoot = Path.Combine(Path.GetTempPath(), $"hyperwhisper-local-api-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(allowedRoot);
        var options = new PortableLocalApiOptions(Token, ConfiguredPort, MaxRequestBytes, maxUpload, AllowedFileRoots: [allowedRoot]);
        if (adjust is not null) options = adjust(options);
        var app = PortableLocalApi.Build([], options, backend, builder => builder.WebHost.UseTestServer());
        await app.StartAsync();
        var client = app.GetTestClient();
        // `TestServer` has no socket, so `Connection.LocalPort` is 0 and the
        // origin guard falls back to the configured port (issue #289). The
        // default client would send `Host: localhost` with no port, which the
        // guard only accepts on port 80 — so address it the way a real caller
        // does and the `Host` header follows.
        client.BaseAddress = new Uri($"http://127.0.0.1:{ConfiguredPort}");
        return new() { App = app, Client = client, Backend = backend as FakeBackend ?? new FakeBackend(), AllowedRoot = allowedRoot };
    }
    public async ValueTask DisposeAsync() { Client.Dispose(); await App.DisposeAsync(); if (Directory.Exists(AllowedRoot)) Directory.Delete(AllowedRoot, true); }
}

sealed class FakeBackend : ILocalApiBackend
{
    public AudioUpload? Upload { get; private set; }
    public PostProcessRequest? PostProcess { get; private set; }
    public RecordingQuery? RecordingQuery { get; private set; }
    public bool BlockTranscription { get; init; }
    public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask<HealthSnapshot> GetHealthAsync(CancellationToken ct) => ValueTask.FromResult(new HealthSnapshot("1.0", [], [], new { }));
    public ValueTask<IReadOnlyList<ModelEntry>> GetModelsAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<ModelEntry>>([]);
    public ValueTask<IReadOnlyList<JsonElement>> GetModesAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<JsonElement>>([]);
    public ValueTask<JsonElement?> GetModeAsync(string id, CancellationToken ct) => ValueTask.FromResult<JsonElement?>(null);
    public ValueTask<JsonElement> CreateModeAsync(JsonElement mode, CancellationToken ct) => ValueTask.FromResult(mode);
    public ValueTask<JsonElement?> PatchModeAsync(string id, JsonElement patch, CancellationToken ct) => ValueTask.FromResult<JsonElement?>(null);
    public ValueTask<bool> DeleteModeAsync(string id, CancellationToken ct) => ValueTask.FromResult(false);
    public ValueTask<RecordingState> ToggleRecordingAsync(CancellationToken ct) => ValueTask.FromResult(new RecordingState(true, "recording"));
    public ValueTask<RecordingState> CancelRecordingAsync(CancellationToken ct) => ValueTask.FromResult(new RecordingState(false, "idle"));
    public async ValueTask<TranscriptionResult> TranscribeAsync(AudioUpload upload, CancellationToken ct)
    {
        Upload = upload;
        if (BlockTranscription)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); } catch (OperationCanceledException) { CancellationObserved.TrySetResult(); throw; }
        }
        return upload.TimestampGranularities is { Count: > 0 }
            ? new("hello", "fake", "fake", "en", 1, 1, 2, "hello",
                [new(0, 0, 0.5, "hello")], [new("hello", 0, 0.5, 0.9)])
            : new("hello", "fake", "fake", "en", 1, 1, 2);
    }
    /// <summary>
    /// What <see cref="PostProcessAsync"/> reports as `post_processed`. Settable
    /// so a test can drive BOTH halves of the flag through the real endpoint: a
    /// fake that hard-codes `true` cannot tell a head that forwards the value
    /// from one that writes a constant (issue #499).
    /// </summary>
    public bool PostProcessApplied { get; set; } = true;
    /// <summary>
    /// Makes <see cref="PostProcessAsync"/> refuse the way a head's adapter does
    /// for a HyperWhisper Cloud run with no account key (issue #1487).
    /// </summary>
    public bool PostProcessCloudAccountMissing { get; set; }
    public ValueTask<PostProcessResult> PostProcessAsync(PostProcessRequest request, CancellationToken ct)
    {
        PostProcess = request;
        if (PostProcessCloudAccountMissing) throw LocalApiFailureException.CloudAccountRequired();
        return ValueTask.FromResult(new PostProcessResult(request.Text, "fake", "fake", "hyper", 1, PostProcessApplied));
    }
    /// <summary>
    /// The full match set this fake holds. <see cref="GetRecordingsAsync"/> pages it
    /// with the query's limit, so a caller can set more rows than the limit and get
    /// a page smaller than the total — the shape that catches a head reporting the
    /// page size as <c>total</c>.
    /// </summary>
    public IReadOnlyList<RecordingEntry> Recordings { get; init; } = [];
    public ValueTask<RecordingPage> GetRecordingsAsync(RecordingQuery query, CancellationToken ct)
    { RecordingQuery = query; return ValueTask.FromResult(new RecordingPage(Recordings.Take(query.Limit).ToList(), Recordings.Count)); }
    public ValueTask<RecordingEntry?> GetRecordingAsync(string id, CancellationToken ct) => ValueTask.FromResult<RecordingEntry?>(null);
}

sealed class FakePrivateFiles : IPrivateFileService
{
    private string? _value;
    public string? Value { set => _value = value; }
    public bool Restricted { get; private set; }
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents) => PlatformResult.Failure("unused", "unused");
    public PlatformResult WriteAllTextAtomically(string path, string contents) { _value = contents; Restricted = true; return PlatformResult.Success(); }
    public PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(null);
    public PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(_value);
    public PlatformResult Delete(string path) { _value = null; return PlatformResult.Success(); }
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(Restricted);
}

sealed class TempPaths : IAppPaths, IDisposable
{
    public TempPaths() : this(Path.Combine(Path.GetTempPath(), $"hyperwhisper-local-api-tests-{Guid.NewGuid():N}")) { }
    public TempPaths(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        Directory.CreateDirectory(DataDirectory);
    }
    public string DataDirectory { get; }
    public string ConfigDirectory => DataDirectory;
    public string CacheDirectory => DataDirectory;
    public string StateDirectory => DataDirectory;
    public string LogsDirectory => DataDirectory;
    public string ModelsDirectory => DataDirectory;
    public string RecordingsDirectory => DataDirectory;
    public string RuntimeDirectory => DataDirectory;
    public string TemporaryDirectory => DataDirectory;
    public void Dispose()
    {
        if (!Directory.Exists(DataDirectory)) return;
        // Windows (this suite runs there since #356) holds each SQLite file open
        // in Microsoft.Data.Sqlite's connection pool after the last DbContext is
        // disposed, so the recursive delete fails with "the process cannot
        // access the file". Linux lets the unlink through regardless. Draining
        // the pool releases the handles; the retry covers a handle the OS has
        // not finished closing yet. Same fix as HyperWhisper.Backup.Application.Tests.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(DataDirectory, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(200);
            }
        }
    }
}

class DiskPrivateFiles : IPrivateFileService
{
    public virtual PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, contents.ToArray());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return PlatformResult.Success();
    }
    public virtual PlatformResult WriteAllTextAtomically(string path, string contents) => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));
    public virtual PlatformResult<byte[]?> ReadAllBytes(string path) => PlatformResult<byte[]?>.Success(File.Exists(path) ? File.ReadAllBytes(path) : null);
    public virtual PlatformResult<string?> ReadAllText(string path) => PlatformResult<string?>.Success(File.Exists(path) ? File.ReadAllText(path) : null);
    public virtual PlatformResult Delete(string path) { if (File.Exists(path)) File.Delete(path); return PlatformResult.Success(); }
    public virtual PlatformResult<bool> IsRestrictedToCurrentUser(string path)
    {
        if (!File.Exists(path)) return PlatformResult<bool>.Success(false);
        if (OperatingSystem.IsWindows()) return PlatformResult<bool>.Success(true);
        var forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return PlatformResult<bool>.Success((File.GetUnixFileMode(path) & forbidden) == 0);
    }
}

sealed class FailDiscoveryPrivateFiles : DiskPrivateFiles
{
    public override PlatformResult WriteAllTextAtomically(string path, string contents)
        => path.EndsWith("local-api.json", StringComparison.Ordinal)
            ? PlatformResult.Failure("expected", "expected")
            : base.WriteAllTextAtomically(path, contents);
}

/// <summary>Fails the first delete of a staged <c>local-api-*</c> upload, then deletes normally.</summary>
sealed class FirstUploadDeleteFails : DiskPrivateFiles
{
    public int UploadDeletes { get; private set; }
    public override PlatformResult Delete(string path)
    {
        if (!Path.GetFileName(path).StartsWith("local-api-", StringComparison.Ordinal)) return base.Delete(path);
        return ++UploadDeletes == 1 ? PlatformResult.Failure("expected", "expected delete failure") : base.Delete(path);
    }
}

sealed class EmptyCatalog : ILocalApiCapabilityCatalog
{
    public IReadOnlyList<ModelEntry> Models => [];
    public IReadOnlyList<ProviderStatus> TranscriptionProviders => [];
    public IReadOnlyList<ProviderStatus> PostProcessingProviders => [];
    public object LocalModels { get; } = new { };
}

// The ids the Linux head's `LinuxLocalApiCatalog` really advertises: capability
// keys, not bare model ids. `large-v3` is left out on purpose.
sealed class KeyedCatalog : ILocalApiCapabilityCatalog
{
    public IReadOnlyList<ModelEntry> Models { get; } =
    [
        new("local/localWhisper/small", "voice", "local", "Small", true),
        new("local/parakeet/parakeet-v2", "voice", "local", "Parakeet v2", true),
        new("local/streaming/parakeetLocal/parakeet-v2", "voice", "local", "Parakeet v2", true),
        new("local/parakeet/parakeet-v3", "voice", "local", "Parakeet v3", true),
        new("cloud/stt/groqWhisper/whisper-large-v3", "voice", "groq", "Whisper Large v3", true),
    ];
    public IReadOnlyList<ProviderStatus> TranscriptionProviders => [];
    public IReadOnlyList<ProviderStatus> PostProcessingProviders => [];
    public object LocalModels { get; } = new { };
}

sealed class FullCatalog : ILocalApiCapabilityCatalog
{
    public IReadOnlyList<ModelEntry> Models { get; } =
    [
        .. new[] { "tiny", "tiny.en", "base", "base.en", "small", "small.en", "medium", "medium.en", "large-v3-turbo", "large-v2", "large-v3",
            "parakeet-v2", "parakeet-v3", "qwen3-asr-0.6b", "nemotron-3.5-ml-560ms" }
            .Select(id => new ModelEntry(id, "voice", "local", id, true)),
    ];
    public IReadOnlyList<ProviderStatus> TranscriptionProviders => [];
    public IReadOnlyList<ProviderStatus> PostProcessingProviders => [];
    public object LocalModels { get; } = new { };
}

sealed class NoRecorder : IAudioRecorder
{
    public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
    public bool IsRecording => false;
    public TimeSpan Duration => TimeSpan.Zero;
    public PlatformResult Start(AudioRecordingOptions options) => PlatformResult.Failure("unavailable", "unavailable");
    public PlatformResult<string> Stop() => PlatformResult<string>.Failure("unavailable", "unavailable");
    public void Dispose() { }
}

sealed class NoDevices : IAudioInputDeviceService
{
    public event EventHandler? DevicesChanged { add { } remove { } }
    public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices() => PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([]);
    public void Dispose() { }
}

sealed class UnavailableTranscriber : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(false, "Unavailable", "Not configured");
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => Task.FromResult(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.BackendUnavailable, "Not configured"));
}

sealed class CallbackTranscriber(Func<PortableTranscriptionResult> run) : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "Callback");
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => Task.FromResult(run());
}

sealed class StaticTranscriber(bool success) : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "Static");
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => Task.FromResult(success
            ? PortableTranscriptionResult.Success("portable result", "Static")
            : PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.TranscriptionFailed, "expected failure", "Static"));
}

/// <summary>
/// The one `PortableTranscriptionErrorCode` no other fake produces. `Cancelled`
/// and `TranscriptionFailed` answered the same code as `BackendUnavailable`
/// until the shared table was wired in (issue #356 item 4).
/// </summary>
sealed class CancelledTranscriber : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "Cancelling");
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => Task.FromResult(PortableTranscriptionResult.Failed(PortableTranscriptionErrorCode.Cancelled, "Transcription was cancelled.", "Cancelling"));
}

/// <summary>What the cloud router returns for a HyperWhisper Cloud mode with no account key.</summary>
sealed class CloudAccountRequiredTranscriber : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "HyperWhisper Cloud");
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => Task.FromResult(PortableTranscriptionResult.Failed(
            PortableTranscriptionErrorCode.CloudAccountRequired, "A HyperWhisper account key is required.", "HyperWhisper Cloud"));
}

/// <summary>Returns one fixed transcript and remembers the request it ran under.</summary>
sealed class FixedTextTranscriber(string text) : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "FixedText");
    public TranscriptionWorkflowRequest? Request { get; private set; }
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => TranscribeAsync(audioPath, new TranscriptionWorkflowRequest(Language: language), cancellationToken);
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, TranscriptionWorkflowRequest request, CancellationToken cancellationToken = default)
    {
        Request = request;
        return Task.FromResult(PortableTranscriptionResult.Success(text, "FixedText"));
    }
}

/// <summary>
/// Records the path it was handed and reads its duration with the Parakeet
/// daemon transcriber's own WAV reader, while the file still exists (#1572).
/// </summary>
sealed class WaveProbeTranscriber : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "WaveProbe");
    public string? Path { get; private set; }
    public double? Seconds { get; private set; }
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
    {
        Path = audioPath;
        Seconds = WaveFileDuration.TryReadSeconds(audioPath);
        return Task.FromResult(PortableTranscriptionResult.Success("probed", "WaveProbe"));
    }
}

/// <summary>Blocks until the call is cancelled, so a test can cancel mid-conversion.</summary>
sealed class BlockingNormalizer : HyperWhisper.AudioNormalization.IAudioNormalizationService
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<PlatformResult<string>> NormalizeAsync(
        string sourcePath, string destinationDirectory,
        IProgress<HyperWhisper.AudioNormalization.AudioNormalizationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }
}

/// <summary>Counts its calls and writes a tiny owner-only WAV, so no ffmpeg runs.</summary>
sealed class FakeWaveNormalizer : HyperWhisper.AudioNormalization.IAudioNormalizationService
{
    public int Calls { get; private set; }
    public Task<PlatformResult<string>> NormalizeAsync(
        string sourcePath, string destinationDirectory,
        IProgress<HyperWhisper.AudioNormalization.AudioNormalizationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        var wave = new byte[44 + 320];
        "RIFF"u8.CopyTo(wave); "WAVE"u8.CopyTo(wave.AsSpan(8));
        var path = Path.Combine(destinationDirectory, $"import-{Guid.NewGuid():N}.wav");
        new DiskPrivateFiles().WriteAllBytesAtomically(path, wave);
        return Task.FromResult(PlatformResult<string>.Success(path));
    }
}

sealed class CapturingTranscriber : IRecordedAudioTranscriber
{
    public TranscriptionBackendCapability Capability { get; } = new(true, "Capturing");
    public TranscriptionWorkflowRequest? Request { get; private set; }
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default)
        => TranscribeAsync(audioPath, new TranscriptionWorkflowRequest(Language: language), cancellationToken);
    public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, TranscriptionWorkflowRequest request, CancellationToken cancellationToken = default)
    {
        Request = request;
        return Task.FromResult(PortableTranscriptionResult.Success("captured", "Capturing"));
    }
}

sealed class TestDevices : IAudioInputDeviceService
{
    public event EventHandler? DevicesChanged { add { } remove { } }
    public PlatformResult<IReadOnlyList<AudioInputDevice>> GetAvailableDevices()
        => PlatformResult<IReadOnlyList<AudioInputDevice>>.Success([new("default", "Default", true)]);
    public void Dispose() { }
}

sealed class TestRecorder(TempPaths paths) : IAudioRecorder
{
    private bool _recording;
    public event EventHandler<float>? AudioLevelChanged { add { } remove { } }
    public bool IsRecording => _recording;
    public TimeSpan Duration => TimeSpan.FromSeconds(1);
    public PlatformResult Start(AudioRecordingOptions options) { _recording = true; return PlatformResult.Success(); }
    public PlatformResult<string> Stop()
    {
        _recording = false;
        var path = Path.Combine(paths.RecordingsDirectory, $"recording-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, [1, 2, 3]);
        return PlatformResult<string>.Success(path);
    }
    public void Dispose() { }
}

sealed class ThrowOnStopService : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.FromException(new InvalidOperationException("expected stop failure"));
}

sealed class RecordingBatchCloud : IBatchCloudTranscriptionClient
{
    public CloudTranscriptionRequest? LastRequest { get; private set; }
    public Task<CloudTranscriptionResult> TranscribeAsync(CloudTranscriptionRequest request, CancellationToken token = default)
    {
        LastRequest = request;
        return Task.FromResult(CloudTranscriptionResult.Success(new("cloud words", null, null, "upstream"), 1));
    }
}

/// <summary>
/// The Linux post-processor's mode lookup in miniature: an id no stored mode
/// has is refused with <see cref="LocalApiFailureException.ModeNotFound"/>
/// (issue #1935). The real adapter is pinned in the Linux Composition tests.
/// </summary>
sealed class ModeLookupPostProcessor(ModeRepository modes) : ILocalApiPostProcessor
{
    public async ValueTask<PostProcessResult> ProcessAsync(PostProcessRequest request, CancellationToken cancellationToken)
    {
        var id = Guid.Parse(request.ModeId!.Trim());
        if (!(await modes.ListAsync(cancellationToken)).Any(item => item.Id == id))
            throw LocalApiFailureException.ModeNotFound(request.ModeId.Trim());
        throw new InvalidOperationException("Post-processing is not configured.");
    }
}
