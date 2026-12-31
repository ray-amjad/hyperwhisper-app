using System.Text.Json;
using System.Text.Json.Serialization;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.Persistence;

/// <summary>
/// The Linux head's settings store: an untyped key/value map.
///
/// <para>STORAGE (Rust-unification piece 5). Two files in the config directory:</para>
/// <list type="bullet">
/// <item><c>settings.json</c>, the legacy map, written on every <see cref="Save"/>
/// exactly as before, so an older build that is rolled back to finds every setting.</item>
/// <item><c>settings.v2.json</c>, the canonical document the shared core builds from
/// that same text (canonical keys, plus every other key kept raw), written after it.</item>
/// </list>
/// <para><see cref="Load"/> lets the core decide which file wins: the document when the
/// legacy file is still the one written with it, otherwise the legacy file (first launch
/// of this build, or an older build changed it since). A damaged legacy file keeps its
/// readable entries instead of failing; its bytes are kept in <c>settings.json.damaged</c>.
/// Load never writes <c>settings.json</c>. Nothing here deletes either file.</para>
/// </summary>
public sealed class PortableSettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IPrivateFileService _files;
    private readonly string _path;
    private readonly string _canonicalPath;
    private readonly SettingsDocumentSession _document = new(PortableSettingPlatform.Linux, carryUnknown: false);
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    public PortableSettingsService(IPrivateFileService files, IAppPaths paths)
        : this(files, Path.Combine(
            (paths ?? throw new ArgumentNullException(nameof(paths))).ConfigDirectory,
            "settings.json"))
    {
    }

    public PortableSettingsService(IPrivateFileService files, string path)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A settings path is required.", nameof(path));
        _path = Path.GetFullPath(path);
        _canonicalPath = SettingsDocumentSession.CanonicalPathFor(_path);
    }

    /// <summary>The canonical document next to the legacy file (<c>settings.v2.json</c>).</summary>
    public string CanonicalPath => _canonicalPath;

    /// <summary>What the last <see cref="Load"/> read, for diagnostics and tests.</summary>
    public PortableSettingsLoadSource? LastLoadSource { get; private set; }

    /// <summary>What the last <see cref="Load"/> or <see cref="Save"/> reported (kept raw values, damage).</summary>
    public IReadOnlyList<PortableSettingsIssue> LastIssues { get; private set; } = Array.Empty<PortableSettingsIssue>();

    public PlatformResult Load()
    {
        var result = _files.ReadAllText(_path);
        _values.Clear();
        // A document that cannot be read is ignored; the legacy file decides then. A legacy
        // file that cannot be read is passed as "" (damaged, never a fresh install), so a
        // good document still loads; with no document the read failure is returned as before.
        var canonical = _files.ReadAllText(_canonicalPath);
        var legacyText = result.IsFailure ? string.Empty : result.Value;
        // Before piece 5 a settings.json holding the JSON literal null loaded as an empty map.
        if (legacyText != null && legacyText.Trim() == "null") legacyText = "{}";
        var loaded = _document.Load(canonical.IsSuccess ? canonical.Value : null, legacyText, null);
        // A damaged settings.json keeps its bytes next to it before any later Save() replaces it.
        if (result.IsSuccess && SettingsDocumentSession.ShouldKeepDamagedCopy(loaded, result.Value))
            _ = _files.WriteAllTextAtomically(SettingsDocumentSession.DamagedCopyPathFor(_path), result.Value!);
        LastLoadSource = loaded.Source;
        LastIssues = loaded.Issues;
        if (loaded.Source == PortableSettingsLoadSource.Unreadable)
        {
            return result.IsFailure
                ? PlatformResult.Failure(result.Error!.Code, result.Error.Message)
                : PlatformResult.Failure("settings.invalid_json", "The settings file is not valid JSON.");
        }
        if (loaded.NativeJson == null) return PlatformResult.Success();
        try
        {
            var native = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(loaded.NativeJson, SerializerOptions);
            if (native != null)
                foreach (var entry in native) _values[entry.Key] = entry.Value.Clone();
        }
        catch (JsonException)
        {
            return PlatformResult.Failure("settings.invalid_json", "The settings file is not valid JSON.");
        }
        // Load never writes settings.json: short-lived reader instances (LinuxDesktopServices,
        // the transcriber factories) load too, and must not race the owner's Save(). A missing
        // or damaged settings.json is written back by the next Save(). The document is
        // recorded on first launch of this build, or after an older build changed the legacy
        // file; best effort, and a stale one is noticed by its fingerprint on the next load.
        if (loaded.CanonicalToWrite != null)
            _ = _files.WriteAllTextAtomically(_canonicalPath, loaded.CanonicalToWrite);
        return PlatformResult.Success();
    }

    public T? Get<T>(string key, T? defaultValue = default)
    {
        ValidateKey(key);
        return _values.TryGetValue(key, out var value)
            ? value.Deserialize<T>(SerializerOptions)
            : defaultValue;
    }

    public void Set<T>(string key, T value)
    {
        ValidateKey(key);
        _values[key] = JsonSerializer.SerializeToElement(value, SerializerOptions);
    }

    /// <summary>Forgets <paramref name="key"/>, so a later <see cref="Get{T}"/> returns its default.
    /// Returns whether the key was present.</summary>
    public bool Remove(string key)
    {
        ValidateKey(key);
        return _values.Remove(key);
    }

    public IReadOnlyDictionary<string, JsonElement> Snapshot()
        => _values.ToDictionary(item => item.Key, item => item.Value.Clone(), StringComparer.Ordinal);

    public void Replace(IReadOnlyDictionary<string, JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values.Clear();
        foreach (var entry in values) _values[entry.Key] = entry.Value.Clone();
    }

    /// <summary>
    /// Writes the legacy <c>settings.json</c> (as before), then the canonical document built
    /// from that same text. The answer is the legacy write's: the document is best effort,
    /// and the next <see cref="Load"/> notices a stale one by its fingerprint.
    /// </summary>
    public PlatformResult Save()
    {
        var legacy = JsonSerializer.Serialize(_values, SerializerOptions);
        var written = _files.WriteAllTextAtomically(_path, legacy);
        if (written.IsFailure) return written;
        var document = _document.DocumentFor(legacy, out var issues);
        LastIssues = issues;
        if (document != null) _ = _files.WriteAllTextAtomically(_canonicalPath, document);
        return written;
    }

    /// <summary>
    /// What settings.json on disk holds for <paramref name="key"/> right now, whatever is in
    /// memory. After a failed <see cref="Save"/> this tells which text the file was left with.
    /// A failure means that is not known (no file, or one that cannot be read).
    /// </summary>
    internal PlatformResult<T?> ReadSaved<T>(string key)
    {
        ValidateKey(key);
        var text = _files.ReadAllText(_path);
        if (text.IsFailure) return PlatformResult<T?>.Failure(text.Error!.Code, text.Error.Message);
        try
        {
            return text.Value is not null
                && JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(text.Value, SerializerOptions) is { } saved
                ? PlatformResult<T?>.Success(saved.TryGetValue(key, out var value) ? value.Deserialize<T>(SerializerOptions) : default)
                : PlatformResult<T?>.Failure("settings.not_saved", "There is no saved settings file.");
        }
        catch (JsonException)
        {
            return PlatformResult<T?>.Failure("settings.invalid_json", "The settings file is not valid JSON.");
        }
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("A settings key is required.", nameof(key));
    }
}

public sealed record PortableCustomPostProcessingEndpoint(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("endpointURL")] string EndpointUrl,
    [property: JsonPropertyName("modelName")] string ModelName)
{
    /// <summary>When Test Connection last ran on this address, model and key. Null when it never did.</summary>
    [JsonPropertyName("lastTestedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastTestedAt { get; init; }

    /// <summary>What that test said. Null when there was none, or when what it tested has changed.</summary>
    [JsonPropertyName("lastTestSuccess"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LastTestSuccess { get; init; }

    public PortableCustomPostProcessingEndpoint WithTest(bool? success) => this with
    {
        LastTestedAt = success is null ? null : DateTime.UtcNow,
        LastTestSuccess = success,
    };
}
