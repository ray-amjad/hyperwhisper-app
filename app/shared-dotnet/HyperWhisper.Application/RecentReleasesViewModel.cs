using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using HyperWhisper.PortableApplication.Releases;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed record ReleaseCard(string Version, string Date, bool IsLatest, IReadOnlyList<IReadOnlyList<ReleaseNoteRun>> Bullets)
{
    public bool HasNotes => Bullets.Count > 0;
}

/// <summary>Home's Recent Updates list: the five newest releases and what changed in them.</summary>
public sealed class RecentReleasesViewModel : ViewModelBase
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(6);
    // An offline launch must not ask again on every visit to Home.
    private static readonly TimeSpan WaitAfterFailure = TimeSpan.FromSeconds(30);

    private readonly ReleaseFeedClient _feed;
    private readonly TimeProvider _time;
    private readonly CancellationToken _lifetime;
    private long? _loadedAt;
    private long? _failedAt;
    private Task _load = Task.CompletedTask;
    private bool _isLoading;
    private bool _hasError;

    public RecentReleasesViewModel(ReleaseFeedClient feed, TimeProvider? time = null, CancellationToken lifetime = default)
    {
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _time = time ?? TimeProvider.System;
        _lifetime = lifetime;
        RetryCommand = new AsyncCommand(_ => LoadAsync());
    }

    public ObservableCollection<ReleaseCard> Items { get; } = [];
    public bool IsLoading { get => _isLoading; private set { if (Set(ref _isLoading, value)) Notify(nameof(ShowLoading)); } }
    public bool HasError { get => _hasError; private set => Set(ref _hasError, value); }
    public bool ShowLoading => IsLoading && Items.Count == 0;
    public bool IsEmpty => _loadedAt is not null && Items.Count == 0;
    public ICommand RetryCommand { get; }

    /// <summary>Home is on screen. Reads the list unless a recent read still stands.</summary>
    public Task EnsureLoadedAsync()
    {
        if (_loadedAt is { } loaded && _time.GetElapsedTime(loaded) < KeepFor) return Task.CompletedTask;
        if (_failedAt is { } failed && _time.GetElapsedTime(failed) < WaitAfterFailure) return Task.CompletedTask;
        return LoadAsync();
    }

    // A second caller waits for the read that is under way.
    private Task LoadAsync() => IsLoading ? _load : _load = ReadAsync();

    private async Task ReadAsync()
    {
        HasError = false;
        IsLoading = true;
        try
        {
            var releases = await _feed.GetReleaseNotesAsync(_lifetime);
            if (releases is null)
            {
                _failedAt = _time.GetTimestamp();
                // A list that is already on screen is still true; only an empty page reports the failure.
                HasError = Items.Count == 0;
                return;
            }
            _failedAt = null;
            _loadedAt = _time.GetTimestamp();
            Items.Clear();
            foreach (var (release, index) in releases.Select((release, index) => (release, index)))
                Items.Add(new(release.Version.ToString(), release.PublishedAt.LocalDateTime.ToString("MMM d, yyyy", CultureInfo.CurrentCulture), index == 0, release.Bullets));
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsLoading = false;
            Notify(nameof(IsEmpty));
        }
    }
}
