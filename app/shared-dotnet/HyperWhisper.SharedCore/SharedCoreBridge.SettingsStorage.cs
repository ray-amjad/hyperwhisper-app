using System.Text.Json;
using System.Text.Json.Nodes;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>Where <see cref="SharedCoreBridge.SettingsStorageLoad"/> took the settings from.</summary>
public enum PortableSettingsLoadSource
{
    /// <summary>No file: a fresh install.</summary>
    Fresh,
    /// <summary>The canonical document (<c>settings.v2.json</c>).</summary>
    Canonical,
    /// <summary>The legacy <c>settings.json</c>, first launch of this build.</summary>
    LegacyMigrated,
    /// <summary>The legacy file, changed by an older build after the document was written.</summary>
    LegacyChanged,
    /// <summary>The previous-good legacy backup (Windows <c>settings.json.bak</c>).</summary>
    LegacyBackup,
    /// <summary>The readable entries of a damaged legacy file.</summary>
    LegacySalvaged,
    /// <summary>A legacy file exists but nothing in it could be read.</summary>
    Unreadable,
}

/// <summary>Something worth logging that did not stop a settings load or save.</summary>
public sealed record PortableSettingsIssue(string Key, string Message);

/// <summary>The answer of <see cref="SharedCoreBridge.SettingsStorageLoad"/>.</summary>
/// <param name="NativeJson">The settings as a JSON object in the platform's own shape.</param>
/// <param name="DocumentJson">The canonical document.</param>
/// <param name="WriteCanonical">Write <paramref name="DocumentJson"/> to the document file.</param>
/// <param name="RewriteLegacy">The legacy file is missing or damaged: save normally.</param>
public sealed record PortableSettingsLoad(
    PortableSettingsLoadSource Source,
    string NativeJson,
    string DocumentJson,
    bool WriteCanonical,
    bool RewriteLegacy,
    IReadOnlyList<PortableSettingsIssue> Issues);

/// <summary>A document call's answer: the new document or value, or why it was refused.</summary>
public sealed record PortableSettingsDocumentOutcome(
    bool Ok,
    string? DocumentJson,
    JsonNode? Value,
    string? ErrorCode,
    string? Message);

public static partial class SharedCoreBridge
{
    /// <summary>The newest canonical settings document schema the core reads and writes.</summary>
    public static uint SettingsDocumentSchemaVersion() => HyperwhisperCoreMethods.SettingsDocumentSchemaVersion();

    /// <summary>
    /// Decide which settings file to read (Rust-unification piece 5) and return the
    /// settings in the platform's native shape and as the canonical document. Never
    /// throws for damaged files: they are reported in <see cref="PortableSettingsLoad.Issues"/>.
    /// </summary>
    public static PortableSettingsLoad SettingsStorageLoad(
        PortableSettingPlatform platform,
        string? canonicalText,
        string? legacyText,
        string? legacyBackupText)
    {
        var r = HyperwhisperCoreMethods.SettingsStorageLoad(ToNative(platform), canonicalText, legacyText, legacyBackupText);
        return new PortableSettingsLoad(
            ToPortable(r.@source),
            r.@nativeJson,
            r.@documentJson,
            r.@writeCanonical,
            r.@rewriteLegacy,
            r.@issues.Select(i => new PortableSettingsIssue(i.@key, i.@message)).ToList());
    }

    /// <summary>
    /// The canonical document to write next to a legacy file the app has just written
    /// (<paramref name="legacyText"/> is exactly that file's text). A typed store passes
    /// <paramref name="carryUnknown"/> so keys it has no property for are kept.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="legacyText"/> is not a JSON object.</exception>
    public static (string DocumentJson, IReadOnlyList<PortableSettingsIssue> Issues) SettingsStorageSave(
        PortableSettingPlatform platform,
        string legacyText,
        string? previousDocumentJson,
        bool carryUnknown)
    {
        try
        {
            var r = HyperwhisperCoreMethods.SettingsStorageSave(ToNative(platform), legacyText, previousDocumentJson, carryUnknown);
            return (r.@documentJson, r.@issues.Select(i => new PortableSettingsIssue(i.@key, i.@message)).ToList());
        }
        catch (HwSettingsDocumentException ex)
        {
            throw new InvalidOperationException(DocumentErrorMessage(ex), ex);
        }
    }

    /// <summary>The native settings object (JSON) a canonical document stands for.</summary>
    public static PortableSettingsDocumentOutcome SettingsDocumentToNative(string documentJson) =>
        RunDocument(() => new PortableSettingsDocumentOutcome(true, null, JsonNode.Parse(HyperwhisperCoreMethods.SettingsDocumentToNative(documentJson)), null, null));

    /// <summary>Validate-on-write: the document with <paramref name="key"/> set, or why it was refused.</summary>
    public static PortableSettingsDocumentOutcome SettingsDocumentPatch(string documentJson, string key, JsonNode? value) =>
        RunDocument(() => new PortableSettingsDocumentOutcome(true, HyperwhisperCoreMethods.SettingsDocumentPatch(documentJson, key, ToNative(value)), null, null, null));

    /// <summary>The stored value of <paramref name="key"/>, else the registry's default.</summary>
    public static PortableSettingsDocumentOutcome SettingsDocumentGet(string documentJson, string key) =>
        RunDocument(() => new PortableSettingsDocumentOutcome(true, null, ToPortable(HyperwhisperCoreMethods.SettingsDocumentGet(documentJson, key)), null, null));

    private static PortableSettingsDocumentOutcome RunDocument(Func<PortableSettingsDocumentOutcome> call)
    {
        try
        {
            return call();
        }
        catch (HwSettingsDocumentException ex)
        {
            return new PortableSettingsDocumentOutcome(false, null, null, DocumentErrorCode(ex), DocumentErrorMessage(ex));
        }
    }

    private static string DocumentErrorCode(HwSettingsDocumentException ex) => ex switch
    {
        HwSettingsDocumentException.Invalid => "invalid",
        HwSettingsDocumentException.NewerSchema => "newerSchema",
        HwSettingsDocumentException.UnknownKey => "unknownKey",
        HwSettingsDocumentException.NotOnPlatform => "notOnPlatform",
        HwSettingsDocumentException.WrongType => "wrongType",
        HwSettingsDocumentException.OutOfRange => "outOfRange",
        HwSettingsDocumentException.NotAllowed => "notAllowed",
        HwSettingsDocumentException.NullNotAllowed => "nullNotAllowed",
        _ => "unknown",
    };

    private static string DocumentErrorMessage(HwSettingsDocumentException ex) => ex switch
    {
        HwSettingsDocumentException.Invalid e => $"invalid settings document: {e.@message}",
        HwSettingsDocumentException.NewerSchema e => $"settings document schema {e.@found} is newer than this build reads ({e.@supported})",
        HwSettingsDocumentException.UnknownKey e => $"unknown setting {e.@key}",
        HwSettingsDocumentException.NotOnPlatform e => $"{e.@key} does not exist on {ToPortable(e.@platform).ToString().ToLowerInvariant()}",
        HwSettingsDocumentException.WrongType e => $"{e.@key} must be a {TypeName(e.@expected)}",
        HwSettingsDocumentException.OutOfRange e => $"{e.@key} must be between {Bound(e.@min, "-inf")} and {Bound(e.@max, "inf")}",
        HwSettingsDocumentException.NotAllowed e => $"{e.@key} must be one of {string.Join(", ", e.@allowed)}",
        HwSettingsDocumentException.NullNotAllowed e => $"{e.@key} must have a value",
        _ => ex.Message,
    };

    private static PortableSettingsLoadSource ToPortable(HwSettingsLoadSource source) => source switch
    {
        HwSettingsLoadSource.Fresh => PortableSettingsLoadSource.Fresh,
        HwSettingsLoadSource.Canonical => PortableSettingsLoadSource.Canonical,
        HwSettingsLoadSource.LegacyMigrated => PortableSettingsLoadSource.LegacyMigrated,
        HwSettingsLoadSource.LegacyChanged => PortableSettingsLoadSource.LegacyChanged,
        HwSettingsLoadSource.LegacyBackup => PortableSettingsLoadSource.LegacyBackup,
        HwSettingsLoadSource.LegacySalvaged => PortableSettingsLoadSource.LegacySalvaged,
        _ => PortableSettingsLoadSource.Unreadable,
    };
}

/// <summary>
/// One settings store's link to its canonical document (Rust-unification piece 5).
///
/// <para>The app keeps its own file I/O and its own legacy <c>settings.json</c>. It
/// passes the text of its files to <see cref="Load"/>, deserializes the
/// <see cref="SettingsSessionLoad.NativeJson"/> it gets back exactly as it would its
/// legacy file, and writes what it is told to. On every save it writes the legacy
/// file as before, then asks <see cref="DocumentFor"/> for the document to write to
/// <see cref="CanonicalPathFor"/>.</para>
///
/// <para>If the core cannot be called (the native library is missing), the session
/// falls back to the legacy file alone, the way the app read it before this piece,
/// and writes no document. Settings never fail to load because of the core.</para>
/// </summary>
public sealed class SettingsDocumentSession
{
    private readonly PortableSettingPlatform _platform;
    private readonly bool _carryUnknown;
    private readonly object _gate = new();
    private string? _document;

    /// <param name="carryUnknown">
    /// True for a typed store (Windows <c>SettingsData</c>) that drops keys it has no
    /// property for: the document keeps them. False for an untyped store (Linux) that
    /// already holds every key, so a key it removes stays removed.
    /// </param>
    public SettingsDocumentSession(PortableSettingPlatform platform, bool carryUnknown)
    {
        _platform = platform;
        _carryUnknown = carryUnknown;
    }

    /// <summary>
    /// Where a damaged legacy file's bytes are kept before anything rewrites it
    /// (<c>settings.json</c> → <c>settings.json.damaged</c>): salvage keeps only the
    /// members before the damage, so the rest stays recoverable by hand.
    /// </summary>
    public static string DamagedCopyPathFor(string legacyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyPath);
        return legacyPath + ".damaged";
    }

    /// <summary>
    /// True when <paramref name="loaded"/> found a legacy file that exists but could not be
    /// read whole, so the app should keep a copy of its bytes (<see cref="DamagedCopyPathFor"/>)
    /// before a later write replaces it.
    /// </summary>
    public static bool ShouldKeepDamagedCopy(SettingsSessionLoad loaded, string? legacyText) =>
        !string.IsNullOrEmpty(legacyText)
        && (loaded.RewriteLegacy || loaded.Source == PortableSettingsLoadSource.Unreadable);

    /// <summary><c>settings.json</c> → <c>settings.v2.json</c>, in the same folder.</summary>
    public static string CanonicalPathFor(string legacyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyPath);
        var dir = Path.GetDirectoryName(legacyPath) ?? string.Empty;
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(legacyPath) + ".v2.json");
    }

    /// <summary>
    /// Decide where the settings come from. <paramref name="legacyText"/> is null when
    /// the legacy file does not exist; pass <c>""</c> when it exists but could not be
    /// read, so it is never mistaken for a fresh install.
    /// </summary>
    public SettingsSessionLoad Load(string? canonicalText, string? legacyText, string? legacyBackupText)
    {
        PortableSettingsLoad loaded;
        try
        {
            loaded = SharedCoreBridge.SettingsStorageLoad(_platform, canonicalText, legacyText, legacyBackupText);
        }
        catch (Exception ex) when (IsCoreUnavailable(ex))
        {
            return LegacyOnly(legacyText, legacyBackupText, ex);
        }

        lock (_gate)
        {
            _document = loaded.DocumentJson;
        }

        return new SettingsSessionLoad(
            loaded.Source,
            loaded.Source == PortableSettingsLoadSource.Unreadable ? null : loaded.NativeJson,
            loaded.WriteCanonical ? loaded.DocumentJson : null,
            loaded.RewriteLegacy,
            loaded.Issues,
            CoreAvailable: true);
    }

    /// <summary>
    /// The canonical document to write next to the legacy text the app has just
    /// written, or null when it cannot be built (the core is missing, or the text is
    /// not a JSON object). Never throws: the legacy file is already safe on disk.
    /// </summary>
    public string? DocumentFor(string legacyText, out IReadOnlyList<PortableSettingsIssue> issues)
    {
        issues = Array.Empty<PortableSettingsIssue>();
        try
        {
            lock (_gate)
            {
                var (document, list) = SharedCoreBridge.SettingsStorageSave(_platform, legacyText, _document, _carryUnknown);
                _document = document;
                issues = list;
                return document;
            }
        }
        catch (InvalidOperationException ex)
        {
            issues = new[] { new PortableSettingsIssue(string.Empty, ex.Message) };
            return null;
        }
        catch (Exception ex) when (IsCoreUnavailable(ex))
        {
            issues = new[] { new PortableSettingsIssue(string.Empty, $"shared core unavailable: {ex.Message}") };
            return null;
        }
    }

    /// <summary>The core could not be called, or failed inside: read the legacy file alone.</summary>
    private static bool IsCoreUnavailable(Exception ex) =>
        ex is UniffiException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException;

    /// <summary>The pre-piece-5 read: the legacy file if it parses, else its backup.</summary>
    private static SettingsSessionLoad LegacyOnly(string? legacyText, string? legacyBackupText, Exception ex)
    {
        var issues = new[] { new PortableSettingsIssue(string.Empty, $"shared core unavailable, read the legacy file only: {ex.Message}") };
        if (IsObject(legacyText))
            return new SettingsSessionLoad(PortableSettingsLoadSource.LegacyMigrated, legacyText, null, false, issues, false);
        if (IsObject(legacyBackupText))
            return new SettingsSessionLoad(PortableSettingsLoadSource.LegacyBackup, legacyBackupText, null, true, issues, false);
        return legacyText is null
            ? new SettingsSessionLoad(PortableSettingsLoadSource.Fresh, null, null, false, issues, false)
            : new SettingsSessionLoad(PortableSettingsLoadSource.Unreadable, null, null, false, issues, false);
    }

    private static bool IsObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>What <see cref="SettingsDocumentSession.Load"/> decided.</summary>
/// <param name="NativeJson">The settings to deserialize, in the app's own shape; null for none (fresh or unreadable).</param>
/// <param name="CanonicalToWrite">A document to write to the canonical file now, or null.</param>
/// <param name="RewriteLegacy">The legacy file is missing or damaged: rewrite it (and then the document).</param>
/// <param name="CoreAvailable">False when the core could not be called and only the legacy file was read.</param>
public sealed record SettingsSessionLoad(
    PortableSettingsLoadSource Source,
    string? NativeJson,
    string? CanonicalToWrite,
    bool RewriteLegacy,
    IReadOnlyList<PortableSettingsIssue> Issues,
    bool CoreAvailable);
