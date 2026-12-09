using System.Text;

// This one file is compiled twice: into HyperWhisper.SharedCore (used when the native
// core cannot be loaded) and, linked, into the Windows app (used when Application Control
// blocks HyperWhisper.SharedCore.dll itself, #933). It names no type from either the
// shared core or its bindings, so it keeps working when both are unavailable.
#if HYPERWHISPER_WINDOWS_APP
namespace HyperWhisper.Services;
#else
namespace HyperWhisper.SharedCore;
#endif

/// <summary>
/// The managed fallback for the identifier rewrite (<c>hw_diag::identifiers</c>), used only
/// when the shared core cannot run. It follows the same rules over UTF-16: blank values,
/// bare roots and bare drives are not rules, trailing <c>\</c> and <c>/</c> are trimmed,
/// the longest identifier wins at a position, a directory must end a path segment, the
/// account name must be a whole word (<see cref="char.IsLetterOrDigit(char)"/>), matching
/// is <see cref="StringComparison.OrdinalIgnoreCase"/>, and the scan only moves forward.
/// The identifier rows of <c>shared-conformance/redaction-vectors.json</c> pin it, except
/// rows whose decision is <c>new</c> (Rust-only Unicode case mappings).
/// </summary>
#if HYPERWHISPER_WINDOWS_APP
internal
#else
public
#endif
static class ManagedIdentifierFallback
{
    /// <summary>
    /// <paramref name="value"/> with every bounded, case-insensitive occurrence of a
    /// directory or the account name replaced by its token. Total: never throws for any
    /// input (null and empty come back as <see cref="string.Empty"/>).
    /// </summary>
    public static string Redact(
        string? value,
        IEnumerable<KeyValuePair<string?, string>> directories,
        string? userName,
        string userToken)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var rules = new List<(string Identifier, string Token, bool WholeWord)>();
        foreach (var (path, token) in directories)
        {
            if (string.IsNullOrWhiteSpace(path) || token is null)
            {
                continue;
            }

            var trimmed = path.TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(trimmed) || IsBareDrive(trimmed))
            {
                continue;
            }

            rules.Add((trimmed, token, false));
        }

        if (!string.IsNullOrWhiteSpace(userName) && userToken is not null)
        {
            rules.Add((userName, userToken, true));
        }

        if (rules.Count == 0)
        {
            return value;
        }

        // OrderByDescending is stable: equal lengths keep directories before the name.
        var ordered = rules.OrderByDescending(rule => rule.Identifier.Length).ToList();
        var output = new StringBuilder(value.Length);
        var index = 0;
        while (index < value.Length)
        {
            var matched = false;
            foreach (var rule in ordered)
            {
                var length = rule.Identifier.Length;
                if (length > value.Length - index
                    || !value.AsSpan(index, length).Equals(rule.Identifier, StringComparison.OrdinalIgnoreCase)
                    || !IsBounded(value, index, length, rule.WholeWord))
                {
                    continue;
                }

                output.Append(rule.Token);
                index += length;
                matched = true;
                break;
            }

            if (!matched)
            {
                output.Append(value[index]);
                index++;
            }
        }

        return output.ToString();
    }

    private static bool IsBareDrive(string trimmed)
        => trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':';

    private static bool IsBounded(string value, int start, int length, bool wholeWord)
    {
        var end = start + length;
        if (!wholeWord)
        {
            return end == value.Length || value[end] is '\\' or '/';
        }

        var beforeOk = start == 0 || !char.IsLetterOrDigit(value[start - 1]);
        var afterOk = end == value.Length || !char.IsLetterOrDigit(value[end]);
        return beforeOk && afterOk;
    }
}
