using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HyperWhisper.PortableApplication.Releases;

/// <summary>A piece of a release note line; the feed's <c>**bold**</c> is kept, other markup is dropped.</summary>
public sealed record ReleaseNoteRun(string Text, bool IsBold);

/// <summary>One published version, as the Home page's Recent Updates list shows it.</summary>
public sealed record ReleaseNote(Version Version, DateTimeOffset PublishedAt, IReadOnlyList<IReadOnlyList<ReleaseNoteRun>> Bullets);

/// <summary>
/// Reads the two public places a Linux version is announced in: the file behind the website's
/// download button, and the notes of the GitHub releases. It only reads. Nothing in either answer is
/// ever opened, downloaded or run.
/// </summary>
public sealed class ReleaseFeedClient : IDisposable
{
    public static Uri LatestVersionUri { get; } = new("https://www.hyperwhisper.com/linux-latest.json");
    public static Uri ReleaseNotesUri { get; } = new("https://api.github.com/repos/ray-amjad/hyperwhisper-app/releases?per_page=100");
    public const int MaximumReleases = 5;

    private const int MaximumLatestBytes = 64 * 1024;
    private const int MaximumNotesBytes = 8 * 1024 * 1024;
    private readonly HttpClient _http;

    /// <param name="handler">A test's own transport. Null uses the network.</param>
    public ReleaseFeedClient(HttpMessageHandler? handler = null)
    {
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(10);
        // GitHub refuses a request without a User-Agent. It names the app and nothing about the user.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(new ProductHeaderValue("HyperWhisper")));
    }

    /// <summary>The newest announced version, or null when it could not be read.</summary>
    public async Task<Version?> GetLatestVersionAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync(LatestVersionUri, MaximumLatestBytes, ReleaseFeedParser.ParseLatestVersion, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>The newest Linux releases, newest first, or null when they could not be read.</summary>
    public async Task<IReadOnlyList<ReleaseNote>?> GetReleaseNotesAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync(ReleaseNotesUri, MaximumNotesBytes, ReleaseFeedParser.ParseReleases, cancellationToken)
            .ConfigureAwait(false);

    private async Task<T?> ReadAsync<T>(Uri uri, int limit, Func<string, T?> parse, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            // HttpClient.Timeout ends with the headers, so the body gets its own limit.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var body = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > limit) return null;
                body.Write(buffer, 0, read);
            }
            return parse(System.Text.Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
            or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}

public static partial class ReleaseFeedParser
{
    private const string LinuxTagPrefix = "linux/v";
    private const int MaximumBullets = 20;
    private const int MaximumBulletLength = 600;

    /// <summary>"1.15.0", or a build's "1.15.0-dev+abc", as major.minor.patch. Anything else is null.</summary>
    public static Version? ParseVersion(string? text)
    {
        var match = VersionPattern().Match(text ?? string.Empty);
        return match.Success && Version.TryParse(match.Groups["core"].Value, out var version) ? version : null;
    }

    public static Version? ParseLatestVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.String
                ? ParseVersion(version.GetString())
                : null;
    }

    public static IReadOnlyList<ReleaseNote>? ParseReleases(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
        var releases = new List<ReleaseNote>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || IsTrue(item, "draft") || IsTrue(item, "prerelease")) continue;
            // The list holds the macOS and Windows releases too.
            if (Text(item, "tag_name") is not { } tag || !tag.StartsWith(LinuxTagPrefix, StringComparison.Ordinal)) continue;
            if (ParseVersion(tag[LinuxTagPrefix.Length..]) is not { } version) continue;
            if (!DateTimeOffset.TryParse(Text(item, "published_at"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var published)) continue;
            releases.Add(new(version, published, ParseNotes(Text(item, "body"))));
        }
        return releases.OrderByDescending(release => release.Version).Take(ReleaseFeedClient.MaximumReleases).ToArray();
    }

    /// <summary>
    /// The bullets of a release's Markdown notes. Section headings, code blocks and the Install
    /// section are left out: the installed app has no use for how to install it.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<ReleaseNoteRun>> ParseNotes(string? markdown)
    {
        var bullets = new List<string>();
        var inCode = false;
        var inInstall = false;
        var continues = false;
        foreach (var raw in (markdown ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd();
            var text = line.TrimStart();
            if (text.StartsWith("```", StringComparison.Ordinal)) { inCode = !inCode; continues = false; continue; }
            if (inCode) continue;
            if (text.StartsWith('#'))
            {
                inInstall = text.Trim('#', ' ').Equals("Install", StringComparison.OrdinalIgnoreCase);
                continues = false;
                continue;
            }
            if (inInstall) continue;
            if (text.Length == 0) { continues = false; continue; }
            if (text.StartsWith("- ", StringComparison.Ordinal) || text.StartsWith("* ", StringComparison.Ordinal))
                bullets.Add(text[2..].Trim());
            else if (continues) bullets[^1] += " " + text;
            else bullets.Add(text);
            continues = true;
        }
        return bullets.Where(bullet => bullet.Length > 0).Take(MaximumBullets).Select(ParseRuns).ToArray();
    }

    private static IReadOnlyList<ReleaseNoteRun> ParseRuns(string bullet)
    {
        if (bullet.Length > MaximumBulletLength) bullet = bullet[..MaximumBulletLength].TrimEnd() + "…";
        bullet = LinkPattern().Replace(bullet, "${text}").Replace("`", string.Empty, StringComparison.Ordinal);
        var runs = new List<ReleaseNoteRun>();
        var parts = bullet.Split("**");
        for (var index = 0; index < parts.Length; index++)
            // An unclosed ** marks nothing as bold.
            if (parts[index].Length > 0)
                runs.Add(new(parts[index], index % 2 == 1 && (index < parts.Length - 1 || parts.Length % 2 == 1)));
        return runs;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsTrue(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"^(?<core>\d{1,5}\.\d{1,5}\.\d{1,5})(?:[-+][0-9A-Za-z.+-]*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\[(?<text>[^\]]+)\]\([^)\s]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();
}
