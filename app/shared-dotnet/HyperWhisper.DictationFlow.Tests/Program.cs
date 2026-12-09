// Replays shared-conformance/dictation-flow-vectors.json (Rust-unification piece 13) through the
// public C# bridge (SharedCoreBridge.DictationStep) that the Linux head and the shared-dotnet
// workflow drive their dictation flow with. Rust (hw-core/tests/dictation_flow_vectors.rs), Swift
// (DictationFlowVectorTests) and the Windows SmokeTests replay the same file.

using System.Text;
using System.Text.Json;
using HyperWhisper.SharedCore;

var path = Path.Combine(AppContext.BaseDirectory, "dictation-flow-vectors.json");
if (!File.Exists(path))
    throw new FileNotFoundException($"dictation-flow-vectors.json not found at {path}", path);
using var document = JsonDocument.Parse(File.ReadAllText(path));
var root = document.RootElement;
var failures = new List<string>();

// The public mirrors are cast to the generated enums by position, so their member order must
// match the core's. A name check catches a reorder that a wire round trip alone would not.
foreach (var phase in Enum.GetValues<DictationPhase>())
    Expect(SnakeCase(phase.ToString()), SharedCoreBridge.DictationPhaseWireName(phase), $"phase {phase}");
foreach (var dictationEvent in Enum.GetValues<DictationEvent>())
    Expect(dictationEvent, SharedCoreBridge.DictationEventFromWire(SnakeCase(dictationEvent.ToString())), $"event {dictationEvent}");
foreach (var action in Enum.GetValues<DictationAction>())
{
    if (action == DictationAction.ShowError) continue;
    Expect(SnakeCase(action.ToString()), SharedCoreBridge.DictationEffectWireName(new(action)), $"action {action}");
}
foreach (var error in Enum.GetValues<DictationError>())
    Expect("show_error:" + SnakeCase(error.ToString()),
        SharedCoreBridge.DictationEffectWireName(new(DictationAction.ShowError, error)), $"error {error}");

var defaults = root.GetProperty("defaults");
Expect(SharedCoreBridge.DictationDefaultConfig(), Config(Merge(defaults.GetProperty("config"), null), null), "default config");

var cases = 0;
var steps = 0;
foreach (var vector in root.GetProperty("cases").EnumerateArray())
{
    cases++;
    var name = vector.GetProperty("name").GetString()!;
    var caseConfig = Merge(defaults.GetProperty("config"), vector.TryGetProperty("config", out var c) ? c : null);
    var state = State(Merge(defaults.GetProperty("initial"), vector.TryGetProperty("initial", out var i) ? i : null));
    var index = 0;
    foreach (var row in vector.GetProperty("steps").EnumerateArray())
    {
        steps++;
        var eventName = row.GetProperty("event").GetString()!;
        var dictationEvent = SharedCoreBridge.DictationEventFromWire(eventName)
            ?? throw new InvalidOperationException($"{name}: unknown event {eventName}");
        var config = Config(caseConfig, row.TryGetProperty("config", out var rc) ? rc : null);
        var now = row.TryGetProperty("now_ms", out var n) ? n.GetUInt64() : 0UL;
        var result = SharedCoreBridge.DictationStep(state, config, dictationEvent, now);
        var label = $"{name} step {index} ({eventName})";
        Expect(
            string.Join(",", row.GetProperty("effects").EnumerateArray().Select(e => e.GetString())),
            string.Join(",", result.Effects.Select(SharedCoreBridge.DictationEffectWireName)),
            label + ": effects");
        Expect(row.GetProperty("phase").GetString(), SharedCoreBridge.DictationPhaseWireName(result.State.Phase), label + ": phase");
        if (row.TryGetProperty("toggle_held", out var th)) Expect(th.GetBoolean(), result.State.ToggleHeld, label + ": toggle_held");
        if (row.TryGetProperty("stream_lost", out var sl)) Expect(sl.GetBoolean(), result.State.StreamLost, label + ": stream_lost");
        if (row.TryGetProperty("stop_pending", out var sp)) Expect(sp.GetBoolean(), result.State.StopPending, label + ": stop_pending");
        if (row.TryGetProperty("cancel_requested", out var cr)) Expect(cr.GetBoolean(), result.State.CancelRequested, label + ": cancel_requested");
        state = result.State;
        index++;
    }
}

if (cases < 50) failures.Add($"only {cases} cases: the vector file lost rows");
foreach (var failure in failures) Console.Error.WriteLine("FAIL " + failure);
Console.WriteLine($"dictation flow vectors: {cases} cases, {steps} steps, {failures.Count} failures");
return failures.Count == 0 ? 0 : 1;

void Expect<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        failures.Add($"{label}: expected {expected}, got {actual}");
}

static Dictionary<string, JsonElement> Merge(JsonElement baseline, JsonElement? overrides)
{
    var merged = baseline.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
    if (overrides is { } extra)
        foreach (var property in extra.EnumerateObject()) merged[property.Name] = property.Value;
    return merged;
}

static DictationConfig Config(Dictionary<string, JsonElement> baseline, JsonElement? overrides)
{
    var values = new Dictionary<string, JsonElement>(baseline);
    if (overrides is { } extra)
        foreach (var property in extra.EnumerateObject()) values[property.Name] = property.Value;
    return new DictationConfig(
        values["streaming_enabled"].GetBoolean(),
        values["sound_effects"].GetBoolean(),
        values["min_recording_ms"].GetUInt64(),
        values["post_process"].GetBoolean(),
        values["insert_text"].GetBoolean(),
        values["speech_check"].GetBoolean());
}

static DictationState State(Dictionary<string, JsonElement> values) => new(
    SharedCoreBridge.DictationPhaseFromWire(values["phase"].GetString()!) ?? throw new InvalidOperationException("phase"),
    values["kind"].GetString() == "streaming" ? DictationKind.Streaming : DictationKind.Batch,
    values["toggle_held"].GetBoolean(),
    values["stream_lost"].GetBoolean(),
    values["stop_pending"].GetBoolean(),
    values["recording_started_ms"].ValueKind == JsonValueKind.Null ? null : values["recording_started_ms"].GetUInt64(),
    values["post_process"].GetBoolean(),
    values["insert_text"].GetBoolean(),
    values["speech_check"].GetBoolean(),
    values["cancel_requested"].GetBoolean());

static string SnakeCase(string name)
{
    var builder = new StringBuilder();
    foreach (var character in name)
    {
        if (char.IsUpper(character) && builder.Length > 0) builder.Append('_');
        builder.Append(char.ToLowerInvariant(character));
    }
    return builder.ToString();
}
