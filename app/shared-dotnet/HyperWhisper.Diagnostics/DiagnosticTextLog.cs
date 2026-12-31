using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HyperWhisper.Diagnostics;

/// <summary>
/// The readable log a support mail needs: when, how bad, where, and the failure's own words. It stays
/// on this computer until the user exports it, so it is written with error reports off too, as the
/// macOS and Windows logs are. Every line goes through <see cref="DiagnosticText.Redact"/> first.
/// </summary>
public sealed class DiagnosticTextLog
{
    public const string FileName = "hyperwhisper.log";
    internal const string PreviousFileName = "hyperwhisper.log.1";
    private readonly string _directory;
    private readonly string _path;
    private readonly int _maximumBytes;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    public DiagnosticTextLog(string directory, int maximumBytes = 256 * 1024, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 4096);
        _directory = Path.GetFullPath(directory);
        _path = Path.Combine(_directory, FileName);
        _maximumBytes = maximumBytes;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Never throws: a log that cannot be written must not stop what it describes.</summary>
    /// <param name="area">A fixed word from the code, such as "Transcription".</param>
    public void Write(DiagnosticSeverity severity, string area, string message)
    {
        var stamp = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var line = Encoding.UTF8.GetBytes($"{stamp} {severity} {area}: {DiagnosticText.Redact(message)}\n");
        try
        {
            lock (_gate)
            {
                OwnerOnlyPermissions.CreateDirectory(_directory);
                var length = File.Exists(_path) ? new FileInfo(_path).Length : 0;
                if (length > 0 && length + line.Length > _maximumBytes)
                    File.Move(_path, Path.Combine(_directory, PreviousFileName), overwrite: true);
                using var stream = new FileStream(_path, OwnerOnlyPermissions.CreateFileOptions(
                    FileMode.Append, FileAccess.Write, FileShare.Read));
                stream.Write(line);
                OwnerOnlyPermissions.ApplyFile(_path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    public void Write(string area, string what, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Write(DiagnosticSeverity.Error, area, $"{what}: {exception}");
    }
}

/// <summary>Takes out of a log line what could name the user, their files or their keys.</summary>
public static partial class DiagnosticText
{
    private const int MaximumLength = 2000;
    private const int MatchTimeout = 250;

    public static string Redact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        if (text.Length > MaximumLength) text = text[..MaximumLength];
        try { return RedactShort(text); }
        // A text that cannot be checked in time is not written at all.
        catch (RegexMatchTimeoutException) { return "[a line that could not be checked]"; }
    }

    private static string RedactShort(string text)
    {
        text = LineBreaks().Replace(text.Trim(), " | ");
        text = Links().Replace(text, "${scheme}${host}");
        text = Emails().Replace(text, "[email]");
        text = Secrets().Replace(text, "${name}[removed]");
        // A quoted piece is a mode, a word or a file the user named.
        text = Quoted().Replace(text, "${before}[name]");
        text = Paths().Replace(text, "[path]");
        text = MediaFiles().Replace(text, "[file]");
        text = KnownTokens().Replace(text, "[removed]");
        text = LongNames().Replace(text, RemoveIfSecret);
        return text;
    }

    [GeneratedRegex(@"\s*[\r\n]+\s*", RegexOptions.None, MatchTimeout)]
    private static partial Regex LineBreaks();

    // Keeps the host and drops the account, the path and the query.
    [GeneratedRegex(@"(?<scheme>\b(?:https?|wss?)://)(?:[^\s/@]*@)?(?<host>[^\s/?#""'<>)\]]+)[^\s""'<>)\]]*", RegexOptions.IgnoreCase, MatchTimeout)]
    private static partial Regex Links();

    [GeneratedRegex(@"(?<![^\s@<>""'():;,])[^\s@<>""'():;,]+@[^\s@<>""'():;,]+\.[^\s@<>""'():;,]+", RegexOptions.None, MatchTimeout)]
    private static partial Regex Emails();

    [GeneratedRegex(@"(?<name>\bbearer\s+|\b(?:api[-_ ]?key|authorization|token|password|secret)[""']?\s*[:=]\s*(?:bearer\s+)?)[^\s,;]+", RegexOptions.IgnoreCase, MatchTimeout)]
    private static partial Regex Secrets();

    [GeneratedRegex(@"(?<before>^|[^\p{L}\p{N}])(?:""[^""]*""|'[^']*'(?!\p{L})|“[^”]*”|„[^“”]*[“”]|«[^»]*»|「[^」]*」)", RegexOptions.None, MatchTimeout)]
    private static partial Regex Quoted();

    // From the slash to the first file extension, so a folder with a space goes whole; else to the next space.
    [GeneratedRegex(@"(?<![\p{L}\p{N}/])(?:file://)?~?/(?=[^\s/])(?:[^|]*?\.[A-Za-z0-9]{1,8}(?![A-Za-z0-9.])|[^\s|]+)", RegexOptions.None, MatchTimeout)]
    private static partial Regex Paths();

    [GeneratedRegex(@"(?<![^\s|\[\]])[^\s|\[\]]+\.(?:wav|mp3|m4a|m4b|mp4|m4v|mov|mkv|webm|ogg|oga|opus|flac|aac|aiff?|caf|wma|hwbackup)\b", RegexOptions.IgnoreCase, MatchTimeout)]
    private static partial Regex MediaFiles();

    // Keys by their usual first letters, and ids.
    [GeneratedRegex(@"\b(?:(?:sk|rk|pk|gsk|xai|hf|ghp|key)[-_]|AIza)[A-Za-z0-9_\-]{8,}|\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b", RegexOptions.None, MatchTimeout)]
    private static partial Regex KnownTokens();

    [GeneratedRegex(@"[A-Za-z0-9_\-+=.]{13,}", RegexOptions.None, MatchTimeout)]
    private static partial Regex LongNames();

    // A long unbroken piece with a digit in it is a key, a token or a hash. A model's name, such as
    // gpt-4o-mini-transcribe, has only short pieces and stays.
    private static string RemoveIfSecret(Match match)
    {
        var name = match.Value.TrimEnd('.');
        return name.Split('-', '_', '+', '=', '.').Any(piece => piece.Length >= 13 && piece.Any(char.IsAsciiDigit))
            ? "[removed]" + match.Value[name.Length..] : match.Value;
    }
}
