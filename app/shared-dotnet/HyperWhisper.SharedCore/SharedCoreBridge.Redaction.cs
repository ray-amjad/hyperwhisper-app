using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>One of the signed-in user's own directories and the token it becomes.</summary>
public sealed record PortableRedactionDirectory(string Path, string Token);

/// <summary>
/// The signed-in user's identifiers for <see cref="SharedCoreBridge.RedactUserIdentifiers(string, PortableUserIdentifiers)"/>:
/// directories (each with its token) and the bare account name. Build it once per event and
/// reuse it for every field. Blank values are allowed; the core ignores them.
/// </summary>
public sealed class PortableUserIdentifiers
{
    public PortableUserIdentifiers(
        IEnumerable<PortableRedactionDirectory> directories,
        string? userName,
        string userToken)
    {
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentNullException.ThrowIfNull(userToken);
        Hw = new HwUserIdentifiers(
            directories
                .Where(directory => directory is not null && directory.Path is not null && directory.Token is not null)
                .Select(directory => new HwRedactionDirectory(directory.Path, directory.Token))
                .ToList(),
            userName,
            userToken);
    }

    internal HwUserIdentifiers Hw { get; }
}

public static partial class SharedCoreBridge
{
    /// <summary>What a value becomes when the core cannot be reached: nothing leaves.</summary>
    public const string RedactionFailClosed = "[redacted]";

    /// <summary>
    /// <paramref name="value"/> with the user's directories and bare account name rewritten to
    /// their tokens (<c>hw_diag::identifiers</c>, pinned by
    /// <c>shared-conformance/redaction-vectors.json</c>). Total: null or empty comes back as
    /// <see cref="string.Empty"/>, and a fault in the native call returns
    /// <see cref="RedactionFailClosed"/> rather than the input, because every caller is on its
    /// way to a log or a Sentry event.
    /// </summary>
    public static string RedactUserIdentifiers(string? value, PortableUserIdentifiers identifiers)
    {
        ArgumentNullException.ThrowIfNull(identifiers);
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        try
        {
            return HyperwhisperCoreMethods.RedactUserIdentifiers(value, identifiers.Hw);
        }
        catch
        {
            return RedactionFailClosed;
        }
    }

    /// <summary>
    /// Every string in <paramref name="values"/> through
    /// <see cref="RedactUserIdentifiers(string?, PortableUserIdentifiers)"/> in one native call.
    /// Same totality: null and empty become <see cref="string.Empty"/>, and a fault returns
    /// <see cref="RedactionFailClosed"/> for every non-empty entry.
    /// </summary>
    public static IReadOnlyList<string> RedactUserIdentifiers(
        IReadOnlyList<string?> values,
        PortableUserIdentifiers identifiers)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(identifiers);
        var input = values.Select(value => value ?? string.Empty).ToList();
        try
        {
            var redacted = HyperwhisperCoreMethods.RedactUserIdentifiersBatch(input, identifiers.Hw);
            if (redacted.Count == input.Count)
            {
                return redacted;
            }
        }
        catch
        {
            // Falls through to the fail-closed list below.
        }

        return input.Select(value => value.Length == 0 ? string.Empty : RedactionFailClosed).ToList();
    }

    /// <summary>
    /// Free text with URL user-info, sensitively named URL parameters and key-shaped tokens
    /// (<c>sk-…</c>, Google, Groq, the Account Key, <c>Bearer …</c>) redacted
    /// (<c>hw_diag::credentials</c>). Fails closed like the identifier rewrite.
    /// </summary>
    public static string RedactCredentials(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        try
        {
            return HyperwhisperCoreMethods.RedactCredentials(text);
        }
        catch
        {
            return RedactionFailClosed;
        }
    }

    /// <summary>
    /// One log line with home paths, IPv4 addresses, transcript-shaped content and email
    /// addresses redacted (<c>hw_diag::log_line</c>). Fails closed.
    /// </summary>
    public static string RedactLogLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }

        try
        {
            return HyperwhisperCoreMethods.RedactLogLine(line);
        }
        catch
        {
            return RedactionFailClosed;
        }
    }

    /// <summary>
    /// True when an event extra under <paramref name="key"/> may hold content: its lower-cased
    /// name contains <c>transcript</c>, <c>text</c>, <c>prompt</c> or <c>path</c>
    /// (<c>hw_diag::extras</c>). A fault answers true: the value is redacted.
    /// </summary>
    public static bool RedactionIsContentExtraKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        try
        {
            return HyperwhisperCoreMethods.RedactionIsContentExtraKey(key);
        }
        catch
        {
            return true;
        }
    }
}
