using System.Text.Json;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.SharedCore;

// Replays four shared-conformance files through the shared Rust core, as this head calls it:
// mic-silence-vectors.json (#2411, through MicSilenceWatcher and the bridge's step function),
// silence-trim-vectors.json (#1503), history-retention-vectors.json (auto-delete) and
// shortcut-rules-vectors.json (the shortcut recorder rules). Rust (hw-core tests), macOS and the
// Windows smoke tests replay the same files.
static class SmallPolicyVectorTests
{
    public static void Run()
    {
        MicSilenceVectors();
        SilenceTrimVectors();
        HistoryRetentionVectors();
        ShortcutRuleVectors();
        Console.WriteLine("Small policy vector tests passed.");
    }

    private static void MicSilenceVectors()
    {
        using var document = Load("mic-silence-vectors.json");
        var json = document.RootElement;
        Check(MicSilenceWatcher.SilenceThresholdDbfs == json.GetProperty("thresholdDbfs").GetDouble(), "threshold differs from the vectors");
        Check(MicSilenceWatcher.WarnAfter == TimeSpan.FromSeconds(json.GetProperty("warnAfterSeconds").GetDouble()), "delay differs from the vectors");
        foreach (var row in json.GetProperty("heard").EnumerateArray())
        {
            var peak = Number(row.GetProperty("peakDbfs"));
            Check(MicSilenceWatcher.IsHeard(peak) == row.GetProperty("heard").GetBoolean(), $"heard({peak})");
        }

        var sequences = 0;
        foreach (var sequence in json.GetProperty("sequences").EnumerateArray())
        {
            var name = sequence.GetProperty("name").GetString();
            var state = PortableMicSilenceState.Idle;
            var now = TimeSpan.Zero;
            using var watcher = new MicSilenceWatcher(() => now, startTimer: false);
            var step = 0;
            foreach (var row in sequence.GetProperty("steps").EnumerateArray())
            {
                if (row.TryGetProperty("now", out var at)) now = TimeSpan.FromSeconds(Number(at));
                switch (row.GetProperty("event").GetString())
                {
                    case "listen":
                        state = SharedCoreBridge.MicSilenceListen(state);
                        watcher.Listen();
                        break;
                    case "start":
                        state = SharedCoreBridge.MicSilenceStart(state, now);
                        watcher.Start();
                        break;
                    case "block":
                        var peak = Number(row.GetProperty("peakDbfs"));
                        state = SharedCoreBridge.MicSilenceBlock(state, peak, now);
                        watcher.ObserveBlockPeak(peak);
                        break;
                    case "tick":
                        state = SharedCoreBridge.MicSilenceTick(state, now);
                        watcher.Tick();
                        break;
                    case "stop":
                        state = SharedCoreBridge.MicSilenceStop(state);
                        watcher.Stop();
                        break;
                    default:
                        throw new InvalidOperationException($"{name}: unknown event");
                }

                var expect = row.GetProperty("expect");
                var phase = expect.GetProperty("phase").GetString();
                var warning = expect.GetProperty("warning").GetBoolean();
                Check(state.Phase.ToString().Equals(phase, StringComparison.OrdinalIgnoreCase), $"{name}, step {step}: phase {state.Phase}, want {phase}");
                Check(state.Warning == warning, $"{name}, step {step}: core warning {state.Warning}");
                if (phase == "pending")
                    Check(state.PendingHeard == expect.GetProperty("heard").GetBoolean(), $"{name}, step {step}: pending heard");
                if (phase == "listening")
                    Check(state.Since == Number(expect.GetProperty("since")), $"{name}, step {step}: since");
                Check(watcher.IsWarning == warning, $"{name}, step {step}: watcher warning {watcher.IsWarning}");
                Check(watcher.IsArmed == (phase == "listening"), $"{name}, step {step}: watcher armed {watcher.IsArmed}");
                step++;
            }
            sequences++;
        }
        Check(sequences >= 16, $"only {sequences} mic-silence sequences were checked");
    }

    private static void SilenceTrimVectors()
    {
        using var document = Load("silence-trim-vectors.json");
        var json = document.RootElement;
        var rows = 0;
        foreach (var row in json.GetProperty("fromWindows").EnumerateArray())
        {
            var rms = row.GetProperty("windowRms").EnumerateArray().Select(Number).ToArray();
            var keep = SharedCoreBridge.TrailingSilenceTrimPoint(rms, row.GetProperty("sampleCount").GetInt64(), row.GetProperty("sampleRate").GetInt32());
            Check(keep == row.GetProperty("keep").GetInt64(), $"{row.GetProperty("name").GetString()}: kept {keep}");
            rows++;
        }
        foreach (var row in json.GetProperty("fromSamples").EnumerateArray())
        {
            var samples = row.GetProperty("segments").EnumerateArray()
                .SelectMany(segment => Enumerable.Repeat((float)Number(segment.GetProperty("value")), segment.GetProperty("count").GetInt32()))
                .ToArray();
            var keep = SharedCoreBridge.TrailingSilenceTrimPoint(samples, row.GetProperty("sampleRate").GetInt32());
            Check(keep == row.GetProperty("keep").GetInt64(), $"{row.GetProperty("name").GetString()}: kept {keep}");
            rows++;
        }
        Check(rows >= 16, $"only {rows} trim rows were checked");
    }

    private static void HistoryRetentionVectors()
    {
        using var document = Load("history-retention-vectors.json");
        var json = document.RootElement;
        foreach (var unit in new[] { PortableRetentionUnit.Minutes, PortableRetentionUnit.Hours, PortableRetentionUnit.Days })
        {
            var key = unit.ToString().ToLowerInvariant();
            Check(SharedCoreBridge.HistoryRetentionUnitSeconds(unit) == json.GetProperty("unitSeconds").GetProperty(key).GetInt64(), $"{key} seconds");
            Check(SharedCoreBridge.HistoryRetentionUnitMaximum(unit) == json.GetProperty("unitMaximum").GetProperty(key).GetInt64(), $"{key} maximum");
        }
        foreach (var row in json.GetProperty("clamp").EnumerateArray())
        {
            var unit = Unit(row.GetProperty("unit").GetString()!);
            Check(SharedCoreBridge.HistoryRetentionClampValue(unit, row.GetProperty("value").GetInt64()) == row.GetProperty("clamped").GetInt64(),
                $"clamp {row}");
        }

        var items = 0;
        foreach (var row in json.GetProperty("policies").EnumerateArray())
        {
            var name = row.GetProperty("name").GetString();
            var policy = row.GetProperty("policy");
            var enabled = policy.GetProperty("enabled").GetBoolean();
            var unit = Unit(policy.GetProperty("unit").GetString()!);
            var value = policy.GetProperty("value").GetInt64();
            var now = row.GetProperty("now").GetDouble();

            var span = SharedCoreBridge.HistoryRetentionSpan(enabled, unit, value);
            var wantSeconds = row.GetProperty("retentionSeconds");
            Check(wantSeconds.ValueKind == JsonValueKind.Null ? span is null : span == TimeSpan.FromSeconds(wantSeconds.GetInt64()), $"{name}: span {span}");

            var cutoff = SharedCoreBridge.HistoryRetentionCutoffEpochSeconds(enabled, unit, value, now);
            var wantCutoff = row.GetProperty("cutoff");
            Check(wantCutoff.ValueKind == JsonValueKind.Null ? cutoff is null : cutoff == wantCutoff.GetDouble(), $"{name}: cutoff {cutoff}");

            // The DateTimeOffset form the heads' delete queries use gives the same instant.
            var cutoffAt = SharedCoreBridge.HistoryRetentionCutoff(enabled, unit, value,
                DateTimeOffset.FromUnixTimeMilliseconds((long)(now * 1000)));
            Check(cutoffAt is null == cutoff is null, $"{name}: DateTimeOffset cutoff presence");
            if (cutoffAt is { } at)
                Check(at.ToUnixTimeMilliseconds() / 1000.0 == cutoff, $"{name}: DateTimeOffset cutoff {at:O}");

            foreach (var item in row.GetProperty("items").EnumerateArray())
            {
                var created = item.GetProperty("createdAt").GetDouble();
                var due = cutoff is { } c && SharedCoreBridge.HistoryRetentionIsDue(created, c);
                Check(due == item.GetProperty("due").GetBoolean(), $"{name}: item {created}");
                if (cutoffAt is { } instant)
                    Check((DateTimeOffset.FromUnixTimeMilliseconds((long)(created * 1000)) < instant) == due, $"{name}: item {created} by DateTimeOffset");
                items++;
            }
        }
        Check(items >= 30, $"only {items} retention items were checked");
    }

    private static void ShortcutRuleVectors()
    {
        using var document = Load("shortcut-rules-vectors.json");
        var json = document.RootElement;
        var rows = 0;
        foreach (var row in json.GetProperty("dedicatedKeys").EnumerateArray())
        {
            var key = row.GetProperty("key").GetString()!;
            Check(SharedCoreBridge.ShortcutIsDedicatedKey(key) == row.GetProperty("dedicated").GetBoolean(), $"dedicated({key})");
            rows++;
        }
        foreach (var row in json.GetProperty("verdicts").EnumerateArray())
        {
            var count = row.GetProperty("modifierCount").GetInt32();
            var key = row.GetProperty("key").GetString()!;
            var expected = row.GetProperty("verdict").GetString() switch
            {
                "accept" => PortableShortcutVerdict.Accept,
                "ignore" => PortableShortcutVerdict.Ignore,
                "singleModifier" => PortableShortcutVerdict.SingleModifier,
                "typingKey" => PortableShortcutVerdict.TypingKey,
                var other => throw new InvalidOperationException($"unknown verdict {other}"),
            };
            Check(SharedCoreBridge.ShortcutVerdict(count, key) == expected, $"verdict({count}, {key})");
            rows++;
        }
        foreach (var row in json.GetProperty("unsafeStored").EnumerateArray())
        {
            var chord = Chord(row.GetProperty("chord"));
            Check(SharedCoreBridge.ShortcutIsUnsafeStored(chord) == row.GetProperty("unsafe").GetBoolean(), $"unsafe({chord})");
            rows++;
        }
        foreach (var row in json.GetProperty("conflicts").EnumerateArray())
        {
            var name = row.GetProperty("name").GetString();
            var bindings = row.GetProperty("bindings").EnumerateArray()
                .Select(b => new PortableShortcutBinding(
                    b.GetProperty("action").GetString()!,
                    b.GetProperty("chord").ValueKind == JsonValueKind.Null ? null : Chord(b.GetProperty("chord"))))
                .ToList();
            var editing = row.GetProperty("editing").ValueKind == JsonValueKind.Null ? null : row.GetProperty("editing").GetString();
            var expected = row.GetProperty("conflict").ValueKind == JsonValueKind.Null ? null : row.GetProperty("conflict").GetString();
            var got = SharedCoreBridge.ShortcutFirstConflict(Chord(row.GetProperty("candidate")), editing, bindings);
            Check(got == expected, $"{name}: {got ?? "none"}");
            rows++;
        }
        Check(rows >= 50, $"only {rows} shortcut rows were checked");
    }

    private static PortableShortcutChord Chord(JsonElement chord) => new(
        chord.GetProperty("ctrl").GetBoolean(),
        chord.GetProperty("alt").GetBoolean(),
        chord.GetProperty("shift").GetBoolean(),
        chord.GetProperty("meta").GetBoolean(),
        chord.GetProperty("key").GetString()!);

    private static PortableRetentionUnit Unit(string name) => name switch
    {
        "minutes" => PortableRetentionUnit.Minutes,
        "hours" => PortableRetentionUnit.Hours,
        "days" => PortableRetentionUnit.Days,
        _ => throw new InvalidOperationException($"unknown unit {name}"),
    };

    /// <summary>A number, or the strings "-inf" / "nan".</summary>
    private static double Number(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString() switch
        {
            "-inf" => double.NegativeInfinity,
            "nan" => double.NaN,
            var other => throw new InvalidOperationException($"unknown special number {other}"),
        }
        : value.GetDouble();

    private static JsonDocument Load(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "shared-conformance", file)))
            directory = directory.Parent;
        Check(directory is not null, $"shared-conformance/{file} was not found above the test output");
        return JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory!.FullName, "shared-conformance", file)));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
