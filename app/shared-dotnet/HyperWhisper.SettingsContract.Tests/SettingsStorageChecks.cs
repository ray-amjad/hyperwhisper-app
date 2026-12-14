// Settings storage on the shared contract (Rust-unification piece 5), checked
// from .NET on Linux:
//
// 1. shared-conformance/settings-storage-vectors.json replays through
//    SharedCoreBridge: every load / save / patch / get case, compared whole.
// 2. The Linux head's real PortableSettingsService against a temp directory:
//    fresh install, migrating a legacy file, a damaged file, an unreadable
//    file, and rollback (the old reader still reads settings.json, and a
//    change an older build makes there wins on the next launch).
// 3. The Windows head's flow through SettingsDocumentSession (SettingsService
//    itself is in the WPF head): migrate, save, reload, rollback.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.SharedCore;

static class SettingsStorageChecks
{
    public static int Run(Action<bool, string> check)
    {
        var vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "settings-storage-vectors.json")))!;
        var cases = ReplayVectors(vectors, check);
        cases += LinuxService(vectors, check);
        cases += WindowsSession(vectors, check);
        return cases;
    }

    // ---------------------------------------------------------------- vectors

    private static int ReplayVectors(JsonNode vectors, Action<bool, string> check)
    {
        var count = 0;
        foreach (var c in vectors["load"]!.AsArray())
        {
            count++;
            var r = SharedCoreBridge.SettingsStorageLoad(
                Platform(c!["platform"]), Text(c["canonicalText"]), Text(c["legacyText"]), Text(c["legacyBackupText"]));
            var actual = new JsonObject
            {
                ["source"] = SourceName(r.Source),
                ["writeCanonical"] = r.WriteCanonical,
                ["rewriteLegacy"] = r.RewriteLegacy,
                ["document"] = JsonNode.Parse(r.DocumentJson),
                ["native"] = JsonNode.Parse(r.NativeJson),
                ["issueKeys"] = new JsonArray(r.Issues.Select(i => i.Key).OrderBy(k => k, StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray()),
            };
            Compare(check, $"load '{c["name"]}'", c["expect"], actual);
        }

        foreach (var c in vectors["save"]!.AsArray())
        {
            count++;
            JsonNode actual;
            try
            {
                var (document, _) = SharedCoreBridge.SettingsStorageSave(
                    Platform(c!["platform"]), Text(c["legacyText"])!, Text(c["previousDocument"]), c["carryUnknown"]!.GetValue<bool>());
                actual = new JsonObject { ["document"] = JsonNode.Parse(document) };
            }
            catch (InvalidOperationException)
            {
                actual = new JsonObject { ["error"] = new JsonObject { ["kind"] = "invalid" } };
            }
            Compare(check, $"save '{c!["name"]}'", c!["expect"], actual);
        }

        foreach (var c in vectors["patch"]!.AsArray())
        {
            count++;
            var r = SharedCoreBridge.SettingsDocumentPatch(Text(c!["document"])!, c["key"]!.GetValue<string>(), c["value"]?.DeepClone());
            Compare(check, $"patch '{c["name"]}'", c["expect"], Outcome(r, c["key"]!.GetValue<string>(), c["expect"], check));
        }

        foreach (var c in vectors["get"]!.AsArray())
        {
            count++;
            var r = SharedCoreBridge.SettingsDocumentGet(Text(c!["document"])!, c["key"]!.GetValue<string>());
            JsonNode actual = r.Ok
                ? new JsonObject { ["value"] = TypedValue(r.Value) }
                : new JsonObject { ["error"] = new JsonObject { ["kind"] = r.ErrorCode, ["key"] = c["key"]!.GetValue<string>() } };
            Compare(check, $"get '{c["name"]}'", c["expect"], actual);
        }

        return count;
    }

    /// <summary>A patch outcome in the vectors' shape. A refusal's allowed list is read from its message.</summary>
    private static JsonNode Outcome(PortableSettingsDocumentOutcome r, string key, JsonNode? expect, Action<bool, string> check)
    {
        if (r.Ok) return new JsonObject { ["document"] = JsonNode.Parse(r.DocumentJson!) };
        var error = new JsonObject { ["kind"] = r.ErrorCode, ["key"] = key };
        if (expect?["error"]?["allowed"] is JsonArray allowed)
        {
            foreach (var value in allowed)
                check(r.Message!.Contains(value!.GetValue<string>(), StringComparison.Ordinal), $"patch {key}: message '{r.Message}' does not list {value}");
            error["allowed"] = allowed.DeepClone();
        }
        return new JsonObject { ["error"] = error };
    }

    /// <summary>The Rust runner writes an int as {"int": n} and a float as {"float": x}.</summary>
    private static JsonNode? TypedValue(JsonNode? value)
    {
        if (value is JsonValue v && v.GetValueKind() == JsonValueKind.Number)
        {
            return v.TryGetValue<long>(out var l)
                ? new JsonObject { ["int"] = l }
                : new JsonObject { ["float"] = v.GetValue<double>() };
        }
        return value?.DeepClone();
    }

    // ---------------------------------------------------------- Linux service

    private static int LinuxService(JsonNode vectors, Action<bool, string> check)
    {
        var count = 0;
        var files = new DiskFiles();
        string Case(string name) => Text(vectors["load"]!.AsArray().First(c => c!["name"]!.GetValue<string>() == name)!["legacyText"])!;

        // Fresh install: nothing written by Load; a save writes both files; the next
        // launch reads the document and sees the same values.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            var s = new PortableSettingsService(files, legacy);
            check(s.Load().IsSuccess, "linux fresh: load failed");
            check(s.LastLoadSource == PortableSettingsLoadSource.Fresh, $"linux fresh: source {s.LastLoadSource}");
            check(!File.Exists(legacy) && !File.Exists(s.CanonicalPath), "linux fresh: Load wrote a file");
            s.Set("general.launchMinimized", true);
            s.Set("streaming.provider", "grok");
            check(s.Save().IsSuccess, "linux fresh: save failed");
            check(File.Exists(legacy) && File.Exists(s.CanonicalPath), "linux fresh: save did not write both files");
            check(s.CanonicalPath.EndsWith("settings.v2.json", StringComparison.Ordinal), $"linux canonical path {s.CanonicalPath}");
            var again = new PortableSettingsService(files, legacy);
            check(again.Load().IsSuccess && again.LastLoadSource == PortableSettingsLoadSource.Canonical, $"linux fresh: reload source {again.LastLoadSource}");
            check(again.Get("general.launchMinimized", false) && again.Get<string>("streaming.provider") == "grok", "linux fresh: reload lost a value");
            var doc = JsonNode.Parse(File.ReadAllText(again.CanonicalPath))!;
            check(doc["values"]?["streaming.provider"]?.GetValue<string>() == "xai", "linux fresh: document does not hold the canonical provider");
        }

        // Migrate a real-shaped legacy file: settings.json is not touched by Load, the
        // document is written, and every key reads as the old reader read it.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            var text = Case("linux migrate full profile");
            File.WriteAllText(legacy, text);
            var s = new PortableSettingsService(files, legacy);
            check(s.Load().IsSuccess, "linux migrate: load failed");
            check(s.LastLoadSource == PortableSettingsLoadSource.LegacyMigrated, $"linux migrate: source {s.LastLoadSource}");
            check(File.ReadAllText(legacy) == text, "linux migrate: Load rewrote settings.json");
            check(File.Exists(s.CanonicalPath), "linux migrate: no document written");
            var old = OldLinuxReader(text);
            var now = s.Snapshot();
            check(old.Keys.OrderBy(k => k).SequenceEqual(now.Keys.OrderBy(k => k)), "linux migrate: key set changed");
            var normalised = new Dictionary<string, string>
            {
                ["localWhisperBackend"] = "cuda12", ["pushToTalkModifier"] = "RightMeta", ["streaming.cloudTier"] = "geminiTranscribe",
                ["audioEnvironmentPolicy"] = "mute", ["themeMode"] = "dark", ["streaming.provider"] = "grok",
            };
            foreach (var (key, value) in old)
            {
                if (normalised.TryGetValue(key, out var spelled))
                    check(now[key].GetString() == spelled, $"linux migrate: {key} reads {now[key]}, expected {spelled}");
                else
                    check(Same(JsonNode.Parse(value.GetRawText()), JsonNode.Parse(now[key].GetRawText())), $"linux migrate: {key} changed from {value} to {now[key]}");
            }
            // The next launch reads the document and sees the same map.
            var again = new PortableSettingsService(files, legacy);
            check(again.Load().IsSuccess && again.LastLoadSource == PortableSettingsLoadSource.Canonical, $"linux migrate: reload source {again.LastLoadSource}");
            check(Same(Map(now), Map(again.Snapshot())), "linux migrate: reload changed a value");
        }

        // A damaged file keeps its readable entries (today: settings.invalid_json and
        // nothing loaded). Load leaves settings.json alone and keeps its bytes in
        // settings.json.damaged; the next Save() writes it readable for an older build.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            var torn = Case("linux torn legacy, salvage");
            File.WriteAllText(legacy, torn);
            var s = new PortableSettingsService(files, legacy);
            check(s.Load().IsSuccess, "linux salvage: load failed");
            check(s.LastLoadSource == PortableSettingsLoadSource.LegacySalvaged, $"linux salvage: source {s.LastLoadSource}");
            check(s.Get("general.launchMinimized", false), "linux salvage: lost a readable key");
            check(!s.Snapshot().ContainsKey("streaming.provider"), "linux salvage: took the torn value");
            check(File.ReadAllText(legacy) == torn, "linux salvage: Load rewrote settings.json");
            var damaged = SettingsDocumentSession.DamagedCopyPathFor(legacy);
            check(File.Exists(damaged) && File.ReadAllText(damaged) == torn, "linux salvage: the damaged bytes were not kept");
            check(s.Save().IsSuccess, "linux salvage: save failed");
            var rewritten = OldLinuxReader(File.ReadAllText(legacy));
            check(rewritten.ContainsKey("general.launchMinimized"), "linux salvage: settings.json not written readable by Save");
            check(File.ReadAllText(damaged) == torn, "linux salvage: Save touched the damaged copy");
        }

        // A settings.json holding the JSON literal null loads as an empty map, as before.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            File.WriteAllText(legacy, "null");
            var s = new PortableSettingsService(files, legacy);
            check(s.Load().IsSuccess && s.Snapshot().Count == 0, "linux null: expected an empty map, as before");
            check(File.ReadAllText(legacy) == "null", "linux null: Load rewrote settings.json");
        }

        // A short-lived reader instance never writes settings.json, even when it is missing
        // and the document holds the settings; the owner's next Save() writes it.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            var owner = new PortableSettingsService(files, legacy);
            check(owner.Load().IsSuccess, "linux reader: owner load failed");
            owner.Set("general.launchMinimized", true);
            check(owner.Save().IsSuccess, "linux reader: owner save failed");
            File.Delete(legacy);
            var reader = new PortableSettingsService(files, legacy);
            check(reader.Load().IsSuccess && reader.Get("general.launchMinimized", false), "linux reader: the document was not read");
            check(!File.Exists(legacy), "linux reader: Load wrote settings.json");
        }

        // Unreadable: the same failure as before, and nothing is written or deleted.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            File.WriteAllText(legacy, "{{{");
            var s = new PortableSettingsService(files, legacy);
            var r = s.Load();
            check(r.IsFailure && r.Error!.Code == "settings.invalid_json", "linux unreadable: expected settings.invalid_json");
            check(File.ReadAllText(legacy) == "{{{" && !File.Exists(s.CanonicalPath), "linux unreadable: a file was written");
        }

        // Rollback: after this build saves, the old reader finds every value in
        // settings.json; a change the old build makes there wins on the next launch.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            File.WriteAllText(legacy, Case("linux migrate full profile"));
            var s = new PortableSettingsService(files, legacy);
            check(s.Load().IsSuccess, "linux rollback: load failed");
            s.Set("general.launchMinimized", false);
            s.Remove("someFutureLinuxKey");
            check(s.Save().IsSuccess, "linux rollback: save failed");
            var oldView = OldLinuxReader(File.ReadAllText(legacy));
            check(Same(Map(s.Snapshot()), Map(oldView)), "linux rollback: the old reader sees different values");
            // The "older build" turns launchMinimized back on and writes only settings.json.
            oldView["general.launchMinimized"] = JsonSerializer.SerializeToElement(true);
            File.WriteAllText(legacy, JsonSerializer.Serialize(oldView, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
            var forward = new PortableSettingsService(files, legacy);
            check(forward.Load().IsSuccess, "linux rollback: forward load failed");
            check(forward.LastLoadSource == PortableSettingsLoadSource.LegacyChanged, $"linux rollback: forward source {forward.LastLoadSource}");
            check(forward.Get("general.launchMinimized", false), "linux rollback: the older build's change was lost");
            check(!forward.Snapshot().ContainsKey("someFutureLinuxKey"), "linux rollback: a removed key came back");
        }

        // A damaged document is ignored: the legacy file decides.
        using (var dir = new TempDir())
        {
            count++;
            var legacy = Path.Combine(dir.Path, "settings.json");
            File.WriteAllText(legacy, "{\"general.launchMinimized\": true}");
            File.WriteAllText(SettingsDocumentSession.CanonicalPathFor(legacy), "{\"schemaVersion\": 1, \"platf");
            var s = new PortableSettingsService(files, legacy);
            check(s.Load().IsSuccess && s.Get("general.launchMinimized", false), "linux damaged document: legacy value not read");
            check(s.LastLoadSource == PortableSettingsLoadSource.LegacyMigrated, $"linux damaged document: source {s.LastLoadSource}");
        }

        return count;
    }

    // -------------------------------------------------------- Windows session

    private static int WindowsSession(JsonNode vectors, Action<bool, string> check)
    {
        var count = 0;
        var full = Text(vectors["load"]!.AsArray().First(c => c!["name"]!.GetValue<string>() == "windows migrate full profile")!["legacyText"])!;

        // First launch migrates; the save that follows writes settings.json from the
        // native view (as SettingsService does) and the document from the same text;
        // the next launch reads the document and gets the same native view.
        count++;
        var session = new SettingsDocumentSession(PortableSettingPlatform.Windows, carryUnknown: true);
        var first = session.Load(null, full, null);
        check(first.Source == PortableSettingsLoadSource.LegacyMigrated && first.CanonicalToWrite != null, $"windows migrate: {first.Source}");
        // SettingsData has no property for SomeFutureWindowsKey: its serialization drops it.
        var typed = JsonNode.Parse(first.NativeJson!)!.AsObject();
        typed.Remove("SomeFutureWindowsKey");
        var written = typed.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var document = session.DocumentFor(written, out _);
        check(document != null, "windows save: no document");
        var next = new SettingsDocumentSession(PortableSettingPlatform.Windows, carryUnknown: true).Load(document, written, null);
        check(next.Source == PortableSettingsLoadSource.Canonical, $"windows reload: {next.Source}");
        var reread = JsonNode.Parse(next.NativeJson!)!;
        check(reread["SomeFutureWindowsKey"] is not null, "windows reload: the document dropped a key SettingsData does not know");
        reread.AsObject().Remove("SomeFutureWindowsKey");
        check(Same(typed, reread), "windows reload: native view changed");

        // Rollback: settings.json alone still carries every SettingsData value, and an
        // older build's edit to it wins over the stale document.
        count++;
        var oldBuild = JsonNode.Parse(written)!.AsObject();
        oldBuild["AutoPasteEnabled"] = true;
        var oldText = oldBuild.ToJsonString();
        var forward = new SettingsDocumentSession(PortableSettingPlatform.Windows, carryUnknown: true).Load(document, oldText, null);
        check(forward.Source == PortableSettingsLoadSource.LegacyChanged, $"windows rollback: {forward.Source}");
        check(JsonNode.Parse(forward.NativeJson!)!["AutoPasteEnabled"]!.GetValue<bool>(), "windows rollback: the older build's change was lost");

        // A torn settings.json with a good document: the document wins and the legacy
        // file is to be rewritten.
        count++;
        var torn = new SettingsDocumentSession(PortableSettingPlatform.Windows, carryUnknown: true).Load(document, written[..(written.Length / 2)], null);
        check(torn.Source == PortableSettingsLoadSource.Canonical && torn.RewriteLegacy, $"windows torn: {torn.Source} rewrite={torn.RewriteLegacy}");

        return count;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>How PortableSettingsService.Load read settings.json before piece 5.</summary>
    private static Dictionary<string, JsonElement> OldLinuxReader(string text) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .ToDictionary(e => e.Key, e => e.Value.Clone(), StringComparer.Ordinal);

    private static JsonObject Map(IReadOnlyDictionary<string, JsonElement> values)
    {
        var o = new JsonObject();
        foreach (var (k, v) in values) o[k] = JsonNode.Parse(v.GetRawText());
        return o;
    }

    private static PortableSettingPlatform Platform(JsonNode? node) => node!.GetValue<string>() switch
    {
        "windows" => PortableSettingPlatform.Windows,
        "linux" => PortableSettingPlatform.Linux,
        _ => PortableSettingPlatform.Macos,
    };

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string SourceName(PortableSettingsLoadSource s)
    {
        var name = s.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static void Compare(Action<bool, string> check, string label, JsonNode? expected, JsonNode? actual) =>
        check(Same(expected, actual), $"{label}:\n  expected {expected?.ToJsonString()}\n  actual   {actual?.ToJsonString()}");

    /// <summary>JSON equality where numbers compare by value (10 == 10.0).</summary>
    private static bool Same(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.ContainsKey(p.Key) && Same(p.Value, y[p.Key]));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(p => Same(p.First, p.Second));
            case (JsonValue x, JsonValue y):
                if (x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number)
                    return x.GetValue<double>() == y.GetValue<double>();
                return x.ToJsonString() == y.ToJsonString();
            default:
                return false;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir() => System.IO.Directory.CreateDirectory(Path);
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hw-settings-storage-" + Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            try { System.IO.Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class DiskFiles : IPrivateFileService
    {
        public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
        {
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, contents.ToArray());
            File.Move(tmp, path, overwrite: true);
            return PlatformResult.Success();
        }
        public PlatformResult WriteAllTextAtomically(string path, string contents)
            => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));
        public PlatformResult<byte[]?> ReadAllBytes(string path)
            => PlatformResult<byte[]?>.Success(File.Exists(path) ? File.ReadAllBytes(path) : null);
        public PlatformResult<string?> ReadAllText(string path)
            => PlatformResult<string?>.Success(File.Exists(path) ? File.ReadAllText(path) : null);
        public PlatformResult Delete(string path)
        {
            File.Delete(path);
            return PlatformResult.Success();
        }
        public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
    }
}
