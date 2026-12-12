using System.Text.Json.Nodes;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>The three desktop apps, as the settings contract names them.</summary>
public enum PortableSettingPlatform
{
    Macos,
    Windows,
    Linux,
}

/// <summary>One value of an enum setting and each platform's spelling of it.</summary>
public sealed record PortableSettingSpelling(string Canonical, string? Macos, string? Windows, string? Linux);

/// <summary>
/// One row of the shared settings registry (<c>hw_settings::SettingSpec</c>).
///
/// <para>Values are <see cref="JsonNode"/>s: a JSON bool, a whole number
/// (<c>long</c>), a fraction (<c>double</c>), a string, or <c>null</c> for
/// "not set". A <c>*Default</c> of <c>null</c> together with a <c>null</c>
/// native key means the platform does not have the setting; use
/// <see cref="HasOn"/> to tell the two apart.</para>
/// </summary>
public sealed record PortableSettingSpec(
    string Key,
    string Group,
    string Type,
    string Access,
    bool Nullable,
    double? Min,
    double? Max,
    IReadOnlyList<PortableSettingSpelling> Allowed,
    IReadOnlyList<PortableSettingPlatform> IntEnumPlatforms,
    string? MacosKey,
    string? WindowsKey,
    string? LinuxKey,
    JsonNode? MacosDefault,
    JsonNode? WindowsDefault,
    JsonNode? LinuxDefault,
    string? BackupCategory,
    string? BackupKey,
    bool DefaultDrift,
    bool SpellingDrift,
    string Note,
    IReadOnlyList<PortableSettingPlatform> CaseInsensitiveRead,
    IReadOnlyList<PortableSettingPlatform> TrimmedRead,
    IReadOnlyList<PortableSettingReadAlias> ReadAliases,
    IReadOnlyList<PortableSettingPlatform> NullAsFalse)
{
    /// <summary>The platform's native key, or null when it lacks the setting.</summary>
    public string? NativeKey(PortableSettingPlatform platform) => platform switch
    {
        PortableSettingPlatform.Macos => MacosKey,
        PortableSettingPlatform.Windows => WindowsKey,
        _ => LinuxKey,
    };

    /// <summary>The platform's default (canonical form); null may mean "not set".</summary>
    public JsonNode? Default(PortableSettingPlatform platform) => platform switch
    {
        PortableSettingPlatform.Macos => MacosDefault,
        PortableSettingPlatform.Windows => WindowsDefault,
        _ => LinuxDefault,
    };

    public bool HasOn(PortableSettingPlatform platform) => NativeKey(platform) is not null;
}

/// <summary>
/// The result of a settings-contract check. <see cref="ErrorCode"/> is one of
/// <c>unknownKey</c>, <c>notOnPlatform</c>, <c>wrongType</c>,
/// <c>outOfRange</c>, <c>notAllowed</c>, <c>nullNotAllowed</c>.
/// </summary>
/// <para><see cref="Allowed"/> is set for <c>notAllowed</c> (the values the
/// caller may pass), <see cref="Min"/> / <see cref="Max"/> for
/// <c>outOfRange</c>.</para>
public sealed record PortableSettingOutcome(
    bool Ok,
    JsonNode? Value,
    string? ErrorCode,
    string? Message,
    IReadOnlyList<string>? Allowed = null,
    double? Min = null,
    double? Max = null);

/// <summary>A value a platform's reader accepts from its store beyond its own spelling.</summary>
public sealed record PortableSettingReadAlias(PortableSettingPlatform Platform, string Stored, string Canonical);

public static partial class SharedCoreBridge
{
    /// <summary>
    /// Every setting the three apps share, from the Rust settings contract
    /// (Rust-unification piece 4). Contract only: the app's own settings store
    /// stays where it is.
    /// </summary>
    public static IReadOnlyList<PortableSettingSpec> SettingsRegistry() =>
        HyperwhisperCoreMethods.SettingsRegistry().Select(ToPortable).ToList();

    /// <summary>The canonical key a platform's native key name belongs to.</summary>
    public static string? SettingsKeyForNative(PortableSettingPlatform platform, string nativeKey) =>
        HyperwhisperCoreMethods.SettingsKeyForNative(ToNative(platform), nativeKey);

    /// <summary>A canonical value for <paramref name="key"/>, normalised, or why it is refused.</summary>
    public static PortableSettingOutcome SettingsValidate(string key, JsonNode? value) =>
        Run(() => HyperwhisperCoreMethods.SettingsValidate(key, ToNative(value)));

    /// <summary>A canonical value in <paramref name="platform"/>'s own spelling.</summary>
    public static PortableSettingOutcome SettingsToNative(PortableSettingPlatform platform, string key, JsonNode? value) =>
        Run(() => HyperwhisperCoreMethods.SettingsToNative(ToNative(platform), key, ToNative(value)));

    /// <summary>A value as <paramref name="platform"/> stores it, in canonical form.</summary>
    public static PortableSettingOutcome SettingsToCanonical(PortableSettingPlatform platform, string key, JsonNode? value) =>
        Run(() => HyperwhisperCoreMethods.SettingsToCanonical(ToNative(platform), key, ToNative(value)));

    private static PortableSettingOutcome Run(Func<HwSettingValue> call)
    {
        try
        {
            return new PortableSettingOutcome(true, ToPortable(call()), null, null);
        }
        catch (HwSettingException ex)
        {
            var name = ex.GetType().Name;
            var code = char.ToLowerInvariant(name[0]) + name[1..];
            return ex switch
            {
                HwSettingException.NotAllowed e => new PortableSettingOutcome(
                    false, null, code, $"{e.@key} must be one of {string.Join(", ", e.@allowed)}", e.@allowed.ToList()),
                HwSettingException.OutOfRange e => new PortableSettingOutcome(
                    false, null, code,
                    $"{e.@key} must be between {Bound(e.@min, "-inf")} and {Bound(e.@max, "inf")}",
                    null, e.@min, e.@max),
                HwSettingException.UnknownKey e => new PortableSettingOutcome(false, null, code, $"unknown setting {e.@key}"),
                HwSettingException.NotOnPlatform e => new PortableSettingOutcome(
                    false, null, code, $"{e.@key} does not exist on {ToPortable(e.@platform).ToString().ToLowerInvariant()}"),
                HwSettingException.WrongType e => new PortableSettingOutcome(
                    false, null, code, $"{e.@key} must be a {TypeName(e.@expected)}"),
                HwSettingException.NullNotAllowed e => new PortableSettingOutcome(false, null, code, $"{e.@key} must have a value"),
                _ => new PortableSettingOutcome(false, null, code, code),
            };
        }
    }

    private static string Bound(double? bound, string none) =>
        bound is { } b ? b.ToString(System.Globalization.CultureInfo.InvariantCulture) : none;

    private static string TypeName(HwSettingType type) => type switch
    {
        HwSettingType.Bool => "bool",
        HwSettingType.Int => "int",
        HwSettingType.Float => "float",
        HwSettingType.Enum => "enum",
        HwSettingType.String => "string",
        _ => "list",
    };

    private static HwSettingPlatform ToNative(PortableSettingPlatform platform) => platform switch
    {
        PortableSettingPlatform.Macos => HwSettingPlatform.Macos,
        PortableSettingPlatform.Windows => HwSettingPlatform.Windows,
        PortableSettingPlatform.Linux => HwSettingPlatform.Linux,
        _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null),
    };

    private static PortableSettingPlatform ToPortable(HwSettingPlatform platform) => platform switch
    {
        HwSettingPlatform.Macos => PortableSettingPlatform.Macos,
        HwSettingPlatform.Windows => PortableSettingPlatform.Windows,
        _ => PortableSettingPlatform.Linux,
    };

    private static HwSettingValue ToNative(JsonNode? value)
    {
        if (value is null)
            return new HwSettingValue.Null();
        if (value is not JsonValue scalar)
            throw new ArgumentException("A setting value must be a JSON scalar.", nameof(value));
        if (scalar.TryGetValue<bool>(out var b))
            return new HwSettingValue.Bool(b);
        if (scalar.TryGetValue<string>(out var s))
            return new HwSettingValue.Text(s);
        if (scalar.TryGetValue<long>(out var l))
            return new HwSettingValue.Int(l);
        if (scalar.TryGetValue<int>(out var i))
            return new HwSettingValue.Int(i);
        if (scalar.TryGetValue<double>(out var d))
            return new HwSettingValue.Float(d);
        // Any other CLR number (float, decimal, short, ulong, ...): read it
        // through its JSON text.
        if (scalar.GetValueKind() == System.Text.Json.JsonValueKind.Number)
        {
            var text = scalar.ToJsonString();
            if (long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var whole))
                return new HwSettingValue.Int(whole);
            return new HwSettingValue.Float(double.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
        }
        throw new ArgumentException("A setting value must be a bool, number or string.", nameof(value));
    }

    private static JsonNode? ToPortable(HwSettingValue? value) => value switch
    {
        HwSettingValue.Bool b => JsonValue.Create(b.v),
        HwSettingValue.Int i => JsonValue.Create(i.v),
        HwSettingValue.Float f => JsonValue.Create(f.v),
        HwSettingValue.Text t => JsonValue.Create(t.v),
        _ => null,
    };

    private static PortableSettingSpec ToPortable(HwSettingSpec spec) => new(
        spec.key,
        spec.group,
        TypeName(spec.kind),
        spec.access switch
        {
            HwSettingAccess.Setting => "setting",
            HwSettingAccess.Secret => "secret",
            HwSettingAccess.OsPermission => "osPermission",
            _ => "notSettable",
        },
        spec.nullable,
        spec.min,
        spec.max,
        spec.allowed.Select(a => new PortableSettingSpelling(a.canonical, a.macos, a.windows, a.linux)).ToList(),
        spec.intEnumPlatforms.Select(ToPortable).ToList(),
        spec.macosKey,
        spec.windowsKey,
        spec.linuxKey,
        ToPortable(spec.macosDefault),
        ToPortable(spec.windowsDefault),
        ToPortable(spec.linuxDefault),
        spec.backupCategory,
        spec.backupKey,
        spec.defaultDrift,
        spec.spellingDrift,
        spec.note,
        spec.caseInsensitiveReadPlatforms.Select(ToPortable).ToList(),
        spec.trimmedReadPlatforms.Select(ToPortable).ToList(),
        spec.readAliases.Select(r => new PortableSettingReadAlias(ToPortable(r.platform), r.stored, r.canonical)).ToList(),
        spec.nullAsFalsePlatforms.Select(ToPortable).ToList());
}
