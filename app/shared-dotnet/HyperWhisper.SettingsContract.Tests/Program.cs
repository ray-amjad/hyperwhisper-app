// The shared settings contract (hw-settings, Rust-unification piece 4), checked
// from .NET on Linux:
//
// 1. shared-conformance/settings-contract-vectors.json replays through
//    SharedCoreBridge (the same exports the Windows head and Linux load): the
//    registry rows, and every validate / toNative / toCanonical case.
// 2. Linux's REAL defaults: an empty PortableSettingsService, a
//    SettingsViewModel over it, Save(). Every key the view model writes is
//    either a registry row whose Linux default matches, or a named exclusion;
//    every registry Linux key it does not write is a named exclusion.
//
// 3. Settings storage (piece 5): SettingsStorageChecks.cs replays
//    settings-storage-vectors.json and runs the Linux PortableSettingsService
//    and the Windows SettingsDocumentSession flow against temp directories.
//
// The Windows defaults are checked by the SmokeTests replay (SettingsData is
// in the WPF head), macOS by SettingsContractVectorTests.swift, and Rust by
// hw-core's tests/settings_contract_vectors.rs.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.SharedCore;

var failures = new List<string>();
void Check(bool condition, string message)
{
    if (!condition) failures.Add(message);
}

var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "settings-contract-vectors.json")))!;
var registry = SharedCoreBridge.SettingsRegistry();

// ---- 1a. the registry the library carries is the one the vectors pin -------
var pinned = doc["settings"]!.AsArray();
Check(pinned.Count == registry.Count, $"registry has {registry.Count} rows, vectors {pinned.Count}");
foreach (var (row, spec) in pinned.Zip(registry))
{
    var key = row!["key"]!.GetValue<string>();
    Check(key == spec.Key, $"row order: vectors {key}, registry {spec.Key}");
    foreach (var platform in Enum.GetValues<PortableSettingPlatform>())
    {
        var name = platform.ToString().ToLowerInvariant();
        var nativeKey = row["nativeKeys"]![name]?.GetValue<string>();
        Check(nativeKey == spec.NativeKey(platform), $"{key}: {name} native key");
        var hasDefault = row["defaults"]!.AsObject().ContainsKey(name);
        Check(hasDefault == spec.HasOn(platform), $"{key}: {name} presence");
        if (hasDefault)
            Check(JsonNode.DeepEquals(Plain(row["defaults"]![name]), Plain(spec.Default(platform))),
                $"{key}: {name} default {row["defaults"]![name]?.ToJsonString()} vs {spec.Default(platform)?.ToJsonString()}");
    }
    Check(row["defaultDrift"]!.GetValue<bool>() == spec.DefaultDrift, $"{key}: defaultDrift");
    // The whole row (type, range, values, read rules, access, backup, ...), as
    // the Rust test writes it. Only the derived `decision` text is left out.
    var expected = Plain(row)!.AsObject();
    expected.Remove("decision");
    var actual = RowJson(spec);
    Check(JsonNode.DeepEquals(expected, actual), $"{key}: row {expected.ToJsonString()} vs bridge {actual.ToJsonString()}");
}

// ---- 1b. validation and normalisation cases --------------------------------
var cases = 0;
foreach (var c in doc["validate"]!.AsArray())
{
    var outcome = SharedCoreBridge.SettingsValidate(c!["key"]!.GetValue<string>(), CaseValue(c["value"]));
    Check(JsonNode.DeepEquals(Expect(outcome), c["expect"]), $"validate {c.ToJsonString()} got {Expect(outcome).ToJsonString()}");
    cases++;
}
foreach (var (block, call) in new (string, Func<PortableSettingPlatform, string, JsonNode?, PortableSettingOutcome>)[]
         {
             ("toNative", SharedCoreBridge.SettingsToNative),
             ("toCanonical", SharedCoreBridge.SettingsToCanonical),
         })
{
    foreach (var c in doc[block]!.AsArray())
    {
        var platform = Enum.Parse<PortableSettingPlatform>(c!["platform"]!.GetValue<string>(), ignoreCase: true);
        var outcome = call(platform, c["key"]!.GetValue<string>(), CaseValue(c["value"]));
        Check(JsonNode.DeepEquals(Expect(outcome), c["expect"]), $"{block} {c.ToJsonString()} got {Expect(outcome).ToJsonString()}");
        cases++;
    }
}
Check(cases >= 40, $"only {cases} cases ran");

// ---- 1c. the bridge's own surface: messages and any CLR number --------------
var refused = SharedCoreBridge.SettingsValidate("advanced.typingSpeedWPM", JsonValue.Create(0));
Check(refused.Message == "advanced.typingSpeedWPM must be between 1 and 300", $"outOfRange message: {refused.Message}");
refused = SharedCoreBridge.SettingsToNative(PortableSettingPlatform.Windows, "shortcuts.pushToTalkMode", JsonValue.Create("fn"));
Check(refused.Message == "shortcuts.pushToTalkMode must be one of disabled, modifier, custom", $"notAllowed message: {refused.Message}");
foreach (var (number, expected) in new (JsonNode, string)[]
         {
             (JsonValue.Create(60m), "{\"int\":60}"),
             (JsonValue.Create((short)60), "{\"int\":60}"),
             (JsonValue.Create(60UL), "{\"int\":60}"),
             (JsonValue.Create(60.0f), "{\"int\":60}"),
         })
{
    var outcome = SharedCoreBridge.SettingsValidate("advanced.typingSpeedWPM", number);
    Check(outcome.Ok && JsonNode.DeepEquals(Expect(outcome)["ok"], JsonNode.Parse(expected)),
        $"validate typingSpeedWPM {number.ToJsonString()} ({number.GetValue<object>().GetType().Name}) got {Expect(outcome).ToJsonString()}");
}
var half = SharedCoreBridge.SettingsValidate("sound.soundEffectsVolume", JsonValue.Create(0.5f));
Check(half.Ok && JsonNode.DeepEquals(Expect(half)["ok"], JsonNode.Parse("{\"float\":0.5}")), $"validate a float32 0.5 got {Expect(half).ToJsonString()}");

// ---- 2. Linux's real defaults ----------------------------------------------
// Registry Linux keys SettingsViewModel.Save() does not write, and why.
var notWrittenBySettings = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["general.checkForUpdatesAutomatically"] = "backup-only on Linux; updates come from the package manager",
    // Streaming mode was removed. The registry (the shared core) still carries its rows until the
    // core's own live code goes, but the Linux head no longer stores any of them.
    ["streaming.enabled"] = "streaming mode was removed; the key is cleaned from old profiles",
    ["streaming.provider"] = "as above",
    ["streaming.language"] = "as above",
    ["streaming.deepgramModel"] = "as above",
    ["streaming.cloudTier"] = "as above",
    ["streaming.fastFormatting"] = "as above",
    ["streaming.shortcut"] = "as above",
    ["advanced.maxRecordingDuration"] = "backup-only on Linux",
    ["advanced.typingSpeedWPM"] = "HomeViewModel owns it (default 40, pinned by hw-backup's Linux table)",
    ["audio.inputDeviceName"] = "MicrophonePickerViewModel owns it; absent follows the system input",
    ["selectedModeId"] = "ModesViewModel owns it",
    ["customEndpoints"] = "ModesViewModel owns it",
};
// Keys SettingsViewModel.Save() writes that the contract leaves out, and why.
var linuxOnlyOutsideContract = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["autoUpdateEnabled"] = "legacy Linux preference; only its value can supply a missing shared export default",
    ["linux.waylandPasteWithoutFocusCheck"] = "Wayland-only opt-out of the AT-SPI focus check; device-local, never in a backup",
    ["pushToTalkShortcutModifiers"] = "the custom push-to-talk shortcut has a different shape per platform",
    ["pushToTalkShortcutKey"] = "as above",
    ["autoDeleteTimeUnit"] = "minutes, hours or days; the registry has storage.autoDeleteDaysOld only, and says why",
    ["autoDeleteValue"] = "as above",
};

var store = new PortableSettingsService(new MemoryPrivateFiles(), Path.Combine(Path.GetTempPath(), "hw-settings-contract", "settings.json"));
var viewModel = new SettingsViewModel(store);
viewModel.Save();
var written = store.Snapshot();
Check(written.Count > 30, $"SettingsViewModel.Save() wrote only {written.Count} keys");

var covered = new HashSet<string>(StringComparer.Ordinal);
var checkedDefaults = 0;
foreach (var spec in registry.Where(s => s.LinuxKey is not null))
{
    var parts = spec.LinuxKey!.Split('+');
    if (parts.Any(p => !written.ContainsKey(p)))
    {
        if (spec.Access is "secret" or "osPermission")
            continue;
        Check(notWrittenBySettings.ContainsKey(spec.LinuxKey), $"{spec.Key}: Linux key {spec.LinuxKey} is not written by SettingsViewModel and not excluded");
        continue;
    }
    covered.UnionWith(parts);
    JsonNode? native = parts.Length == 1
        ? JsonNode.Parse(written[parts[0]].GetRawText())
        : JsonValue.Create(string.Join("+", parts.Select(p => written[p].GetString())));
    var canonical = SharedCoreBridge.SettingsToCanonical(PortableSettingPlatform.Linux, spec.Key, native);
    Check(canonical.Ok, $"{spec.Key}: Linux default {native?.ToJsonString()} is refused: {canonical.ErrorCode}");
    if (canonical.Ok)
        Check(JsonNode.DeepEquals(canonical.Value, spec.LinuxDefault),
            $"{spec.Key}: Linux writes {canonical.Value?.ToJsonString()}, registry says {spec.LinuxDefault?.ToJsonString()}");
    checkedDefaults++;
}
foreach (var key in written.Keys.Where(k => !covered.Contains(k)))
    Check(linuxOnlyOutsideContract.ContainsKey(key), $"SettingsViewModel writes {key}, which is neither a registry row nor a named exclusion");
foreach (var key in notWrittenBySettings.Keys)
    Check(registry.Any(s => s.LinuxKey == key), $"exclusion {key} is not a registry Linux key");
Check(checkedDefaults >= 38, $"only {checkedDefaults} Linux defaults were checked");

// ---- 3. settings storage (piece 5) -----------------------------------------
var storageCases = SettingsStorageChecks.Run(Check);

if (failures.Count > 0)
{
    foreach (var failure in failures) Console.Error.WriteLine("FAIL: " + failure);
    Console.Error.WriteLine($"{failures.Count} settings contract check(s) failed.");
    return 1;
}
Console.WriteLine($"Settings contract: {registry.Count} rows, {cases} cases, {checkedDefaults} Linux defaults checked; settings storage: {storageCases} cases.");
return 0;

// A vector default is plain JSON; a bridge value is a typed JsonValue. Compare
// through their JSON text so 10.0 and 10.0 match whatever their backing type.
static JsonNode? Plain(JsonNode? node) => node is null ? null : JsonNode.Parse(node.ToJsonString());

static JsonNode? CaseValue(JsonNode? value)
{
    if (value is null) return null;
    var (tag, inner) = value.AsObject().Single();
    return tag switch
    {
        "bool" => JsonValue.Create(inner!.GetValue<bool>()),
        "int" => JsonValue.Create(inner!.GetValue<long>()),
        "float" => JsonValue.Create(inner!.GetValue<double>()),
        "text" => JsonValue.Create(inner!.GetValue<string>()),
        _ => throw new InvalidOperationException("unknown value tag " + tag),
    };
}

// A bridge row in the vector file's shape (without `decision`).
static JsonObject RowJson(PortableSettingSpec spec)
{
    static string Name(PortableSettingPlatform p) => p.ToString().ToLowerInvariant();
    static JsonArray Names(IEnumerable<PortableSettingPlatform> ps) => new(ps.Select(p => (JsonNode?)JsonValue.Create(Name(p))).ToArray());
    var nativeKeys = new JsonObject();
    var defaults = new JsonObject();
    foreach (var p in Enum.GetValues<PortableSettingPlatform>())
    {
        if (!spec.HasOn(p)) continue;
        nativeKeys[Name(p)] = spec.NativeKey(p);
        defaults[Name(p)] = Plain(spec.Default(p));
    }
    var row = new JsonObject
    {
        ["key"] = spec.Key,
        ["group"] = spec.Group,
        ["type"] = spec.Type,
        ["access"] = spec.Access,
        ["nullable"] = spec.Nullable,
        ["min"] = spec.Min,
        ["max"] = spec.Max,
        ["allowed"] = new JsonArray(spec.Allowed.Select(a => (JsonNode?)new JsonObject
        {
            ["canonical"] = a.Canonical, ["macos"] = a.Macos, ["windows"] = a.Windows, ["linux"] = a.Linux,
        }).ToArray()),
        ["intEnumPlatforms"] = Names(spec.IntEnumPlatforms),
        ["caseInsensitiveRead"] = Names(spec.CaseInsensitiveRead),
        ["trimmedRead"] = Names(spec.TrimmedRead),
        ["readAliases"] = new JsonArray(spec.ReadAliases.Select(r => (JsonNode?)new JsonObject
        {
            ["platform"] = Name(r.Platform), ["stored"] = r.Stored, ["canonical"] = r.Canonical,
        }).ToArray()),
        ["nullAsFalse"] = Names(spec.NullAsFalse),
        ["nativeKeys"] = nativeKeys,
        ["defaults"] = defaults,
        ["backup"] = spec.BackupCategory is null ? null : $"{spec.BackupCategory}.{spec.BackupKey}",
        ["defaultDrift"] = spec.DefaultDrift,
        ["spellingDrift"] = spec.SpellingDrift,
        ["note"] = spec.Note,
    };
    return Plain(row)!.AsObject();
}

static JsonNode Expect(PortableSettingOutcome outcome)
{
    if (!outcome.Ok)
    {
        var error = new JsonObject { ["error"] = outcome.ErrorCode };
        if (outcome.ErrorCode == "notAllowed")
            error["allowed"] = new JsonArray((outcome.Allowed ?? []).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        if (outcome.ErrorCode == "outOfRange")
        {
            error["min"] = outcome.Min;
            error["max"] = outcome.Max;
        }
        return JsonNode.Parse(error.ToJsonString())!;
    }
    JsonNode? typed = outcome.Value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<bool>(out var b) => new JsonObject { ["bool"] = b },
        JsonValue v when v.TryGetValue<string>(out var s) => new JsonObject { ["text"] = s },
        JsonValue v when v.TryGetValue<long>(out var l) => new JsonObject { ["int"] = l },
        JsonValue v when v.TryGetValue<double>(out var d) => new JsonObject { ["float"] = d },
        _ => throw new InvalidOperationException("unexpected value " + outcome.Value.ToJsonString()),
    };
    // Round-trip through text so a typed double and a parsed number compare equal.
    return JsonNode.Parse(new JsonObject { ["ok"] = typed }.ToJsonString())!;
}

file sealed class MemoryPrivateFiles : IPrivateFileService
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
    {
        _files[path] = contents.ToArray();
        return PlatformResult.Success();
    }
    public PlatformResult WriteAllTextAtomically(string path, string contents)
        => WriteAllBytesAtomically(path, Encoding.UTF8.GetBytes(contents));
    public PlatformResult<byte[]?> ReadAllBytes(string path)
        => PlatformResult<byte[]?>.Success(_files.TryGetValue(path, out var value) ? value.ToArray() : null);
    public PlatformResult<string?> ReadAllText(string path)
        => PlatformResult<string?>.Success(_files.TryGetValue(path, out var value) ? Encoding.UTF8.GetString(value) : null);
    public PlatformResult Delete(string path)
    {
        _files.Remove(path);
        return PlatformResult.Success();
    }
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
}
