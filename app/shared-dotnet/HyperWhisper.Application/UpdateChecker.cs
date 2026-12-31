using HyperWhisper.PortableApplication.Persistence;

namespace HyperWhisper.PortableApplication.Releases;

public enum UpdateCheckOutcome { Failed, UpToDate, Available }

public sealed record UpdateCheck(UpdateCheckOutcome Outcome, Version? Latest = null);

/// <summary>
/// Compares the running version with the newest announced one. It tells and never installs: a Linux
/// package belongs to the user's package tools.
/// </summary>
public sealed class UpdateChecker(ReleaseFeedClient feed, PortableSettingsService settings, string currentVersion)
{
    public const string SkippedVersionKey = "linux.update.skippedVersion";
    /// <summary>How often a running app looks again, as Sparkle does on the Mac.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly ReleaseFeedClient _feed = feed ?? throw new ArgumentNullException(nameof(feed));
    private readonly PortableSettingsService _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    private readonly Version? _current = ReleaseFeedParser.ParseVersion(currentVersion);

    /// <param name="onDemand">The user asked, so a version skipped before is offered again.</param>
    public async Task<UpdateCheck> CheckAsync(bool onDemand, CancellationToken cancellationToken = default)
    {
        var latest = await _feed.GetLatestVersionAsync(cancellationToken).ConfigureAwait(false);
        if (latest is null || _current is null) return new(UpdateCheckOutcome.Failed);
        if (latest <= _current) return new(UpdateCheckOutcome.UpToDate, latest);
        if (!onDemand && ReleaseFeedParser.ParseVersion(_settings.Get<string>(SkippedVersionKey)) is { } skipped && latest <= skipped)
            return new(UpdateCheckOutcome.UpToDate, latest);
        return new(UpdateCheckOutcome.Available, latest);
    }

    /// <summary>Automatic checks stay quiet about this version and older ones.</summary>
    public void Skip(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        _settings.Set(SkippedVersionKey, version.ToString());
        _ = _settings.Save();
    }
}
