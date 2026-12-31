using System.Net;
using System.Text;
using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.ModelLibrary;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Releases;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;
using HyperWhisper.Statistics;

// What Home, the update check and a restore decide without a window: release notes, versions, the
// missing-key banner, the models a restored mode needs, and the words of this year.
static class HomeAccountTests
{
    public static async Task RunAsync(Func<string, IAppPaths> pathsAt, string root)
    {
        Directory.CreateDirectory(root);
        VersionsAreNumbersOnly();
        NotesKeepWhatAUserReads();
        ReleasesAreLinuxNewestFirst();
        await FeedFailuresAreQuietAsync();
        await ChecksRespectTheSkippedVersionAsync(root);
        await ReleaseListLoadsOnceAndRecoversAsync();
        RestoredModesNameTheirMissingModels();
        AutomaticChecksSwitchKeepsItsOldValue(root);
        await SeveralModelsDownloadInOrderAsync(pathsAt(Path.Combine(root, "several-models")));

        var database = new ApplicationDb(pathsAt(Path.Combine(root, "db")));
        await database.InitializeAsync();
        await KeyPromptFollowsTheSelectedModeAsync(new ModeRepository(database));
        await ThisYearLeavesOutLastYearAsync(database, root);
        Console.WriteLine("Home and account tests passed.");
    }

    private static void VersionsAreNumbersOnly()
    {
        foreach (var (text, expected) in new (string?, string?)[]
        {
            ("1.15.0", "1.15.0"), ("1.15.0-dev+abc.1", "1.15.0"), ("1.15.0+abc", "1.15.0"), ("1.9.10", "1.9.10"),
            ("1.15", null), ("v1.15.0", null), ("1.15.0 ", null), ("1.15.0\n", null), ("1.15.0/../x", null), ("", null), (null, null), ("1.999999.0", null),
        })
            Check(ReleaseFeedParser.ParseVersion(text)?.ToString() == expected, $"version \"{text}\" became {ReleaseFeedParser.ParseVersion(text)}");
        Check(ReleaseFeedParser.ParseLatestVersion("{\"version\":\"1.2.3\"}") == new Version(1, 2, 3), "the latest version was not read");
        foreach (var other in new[] { "[]", "{}", "{\"version\":5}", "{\"version\":\"soon\"}" })
            Check(ReleaseFeedParser.ParseLatestVersion(other) is null, $"{other} gave a version");
    }

    private static void NotesKeepWhatAUserReads()
    {
        var notes = ReleaseFeedParser.ParseNotes("""
            # Highlights

            - **Faster start**: opens with `--quiet`, see [the guide](https://example.invalid/x)
              and a second line
            * Plain one

            ```bash
            - sudo rm
            ```
            # Install
            - sudo apt install hyperwhisper
            # Bug Fixes
            - Unclosed **bold stays plain
            """);
        Check(string.Join('/', notes.Select(bullet => string.Concat(bullet.Select(run => run.IsBold ? $"<{run.Text}>" : run.Text))))
            == "<Faster start>: opens with --quiet, see the guide and a second line/Plain one/Unclosed bold stays plain",
            string.Join('/', notes.Select(bullet => string.Concat(bullet.Select(run => run.IsBold ? $"<{run.Text}>" : run.Text)))));
        Check(ReleaseFeedParser.ParseNotes(null).Count == 0 && ReleaseFeedParser.ParseNotes("# Install\r\nrun it\r\n").Count == 0, "empty notes gave a bullet");
        Check(ReleaseFeedParser.ParseNotes(string.Concat(Enumerable.Repeat("- x\n", 500))).Count == 20, "the list has no upper limit");
        Check(ReleaseFeedParser.ParseNotes("- " + new string('x', 5000))[0][0].Text.Length == 601, "a bullet has no upper limit");
    }

    private static string Release(string tag, string flags = "", string body = "- note") =>
        $$"""{"tag_name":"{{tag}}","published_at":"2026-12-01T10:00:00Z","body":"{{body}}"{{flags}}}""";

    private static void ReleasesAreLinuxNewestFirst()
    {
        var json = "[" + string.Join(',', Release("macos/v9.0.0"), Release("linux/v1.9.0"), Release("linux/v1.10.0"),
            Release("linux/v2.0.0", ",\"draft\":true"), Release("linux/v2.1.0", ",\"prerelease\":true"), Release("linux/vnext"),
            "{\"tag_name\":\"linux/v3.0.0\"}", "5", Release("linux/v1.1.0"), Release("linux/v1.2.0"), Release("linux/v1.3.0"), Release("linux/v1.4.0")) + "]";
        Check(string.Join(' ', ReleaseFeedParser.ParseReleases(json)!.Select(item => item.Version)) == "1.10.0 1.9.0 1.4.0 1.3.0 1.2.0",
            string.Join(' ', ReleaseFeedParser.ParseReleases(json)!.Select(item => item.Version)));
        Check(ReleaseFeedParser.ParseReleases("{\"message\":\"rate limited\"}") is null, "an error object read as an empty list");
    }

    private static async Task FeedFailuresAreQuietAsync()
    {
        using var http = new Http();
        using var feed = new ReleaseFeedClient(http);
        foreach (var answer in new Func<HttpResponseMessage>[]
        {
            () => new(HttpStatusCode.Forbidden), () => Text("<html>"), () => Text(""),
            () => Text("{\"version\":\"1.2.3\"" + new string(' ', 70 * 1024) + "}"),
            () => throw new HttpRequestException("offline"),
        })
        {
            http.Answer = _ => answer();
            Check(await feed.GetLatestVersionAsync() is null, "a bad answer gave a version");
        }
        http.Answer = _ => Text("{\"version\":\"1.2.3\"}");
        Check(await feed.GetLatestVersionAsync() == new Version(1, 2, 3), "a good answer was refused");
        // What a server learns: the address and the app's name, nothing about the user or the build.
        Check(http.Requests[^1] is { Method.Method: "GET", Content: null } request && request.RequestUri == ReleaseFeedClient.LatestVersionUri
            && request.Headers.UserAgent.ToString() == "HyperWhisper" && request.Headers.Count() == 1, "the request says more than the app's name");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await feed.GetLatestVersionAsync(cancelled.Token); Check(false, "a cancelled read answered"); }
        catch (OperationCanceledException) { }
    }

    private static async Task ChecksRespectTheSkippedVersionAsync(string root)
    {
        using var http = new Http { Answer = _ => Text("{\"version\":\"1.16.0\"}") };
        using var feed = new ReleaseFeedClient(http);
        var settings = Settings(root, "updates.json");
        var checker = new UpdateChecker(feed, settings, "1.15.0+abc");
        Check(await checker.CheckAsync(false) == new UpdateCheck(UpdateCheckOutcome.Available, new Version(1, 16, 0)), "a newer version was not offered");
        checker.Skip(new Version(1, 16, 0));
        Check((await checker.CheckAsync(false)).Outcome == UpdateCheckOutcome.UpToDate, "a skipped version was offered again");
        Check((await checker.CheckAsync(true)).Outcome == UpdateCheckOutcome.Available, "a skipped version was hidden from a user who asked");
        http.Answer = _ => Text("{\"version\":\"1.16.1\"}");
        Check((await checker.CheckAsync(false)).Outcome == UpdateCheckOutcome.Available, "a version after the skipped one was hidden");
        Check((await new UpdateChecker(feed, settings, "1.16.1").CheckAsync(true)).Outcome == UpdateCheckOutcome.UpToDate, "the running version was offered");
        Check((await new UpdateChecker(feed, settings, "2.0.0-dev").CheckAsync(true)).Outcome == UpdateCheckOutcome.UpToDate, "an older version was offered");
        Check((await new UpdateChecker(feed, settings, "unknown").CheckAsync(true)).Outcome == UpdateCheckOutcome.Failed, "an unknown version compared");
        http.Answer = _ => new(HttpStatusCode.InternalServerError);
        Check((await checker.CheckAsync(true)).Outcome == UpdateCheckOutcome.Failed, "a failed read looked like no update");
    }

    private static async Task ReleaseListLoadsOnceAndRecoversAsync()
    {
        using var http = new Http { Answer = _ => throw new HttpRequestException("offline") };
        using var feed = new ReleaseFeedClient(http);
        var time = new Clock();
        var releases = new RecentReleasesViewModel(feed, time);
        await releases.EnsureLoadedAsync();
        Check(releases is { HasError: true, IsLoading: false, IsEmpty: false }, "a failed read shows no error");
        await releases.EnsureLoadedAsync();
        Check(http.Requests.Count == 1, "every visit to Home asks again while offline");
        http.Answer = _ => Text("[" + Release("linux/v1.2.0", body: "") + "," + Release("linux/v1.3.0") + "]");
        releases.RetryCommand.Execute(null);
        await Until(() => releases.Items.Count == 2);
        Check(!releases.HasError && releases.Items[0] is { Version: "1.3.0", IsLatest: true, HasNotes: true }
            && releases.Items[1] is { IsLatest: false, HasNotes: false }, "the cards are wrong after Retry");
        await releases.EnsureLoadedAsync();
        Check(http.Requests.Count == 2, "a fresh list was read again");
        http.Answer = _ => throw new HttpRequestException("offline");
        time.Advance(TimeSpan.FromHours(7));
        await releases.EnsureLoadedAsync();
        Check(http.Requests.Count == 3 && releases.Items.Count == 2 && !releases.HasError, "a failed refresh took the list away");
        http.Answer = _ => Text("[]");
        time.Advance(TimeSpan.FromHours(7));
        await releases.EnsureLoadedAsync();
        // Two callers, one read, and both wait for it.
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        using var slowHttp = new SlowHttp(answer.Task);
        using var slowFeed = new ReleaseFeedClient(slowHttp);
        var slow = new RecentReleasesViewModel(slowFeed, time);
        var first = slow.EnsureLoadedAsync();
        var second = slow.EnsureLoadedAsync();
        Check(!second.IsCompleted, "a second caller did not wait for the read");
        answer.SetResult(Text("[" + Release("linux/v1.2.0") + "]"));
        await second;
        Check(slow.Items.Count == 1 && first.IsCompleted, "the shared read gave no list");
        Check(releases.IsEmpty, "an empty list shows nothing at all");
    }

    private static void RestoredModesNameTheirMissingModels()
    {
        var llm = PortableModelCatalog.LocalLlm[0].Id;
        Mode[] modes =
        [
            new() { ProviderType = "local", LocalEngine = "whisper", Model = "tiny", PostProcessingMode = 0 },
            new() { ProviderType = "local", LocalEngine = "whisper", Model = "tiny", PostProcessingMode = 2, PostProcessingProvider = "local_llm", LocalPostProcessingModel = llm },
            new() { ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", Model = "base", PostProcessingMode = 0 },
            // Nothing to fetch for these three.
            new() { ProviderType = "cloud", Model = "base", PostProcessingMode = 1, LocalPostProcessingModel = llm },
            new() { ProviderType = "local", LocalEngine = "apple", Model = "apple-speech", PostProcessingMode = 0 },
            new() { ProviderType = "local", LocalEngine = "whisper", Model = "small", PostProcessingMode = 0 },
        ];
        var missing = RestoredLocalModels.Missing(modes, model => model.Id == "small");
        Check(missing.ModeCount == 3 && string.Join(' ', missing.Models.Select(model => model.Id)) == $"tiny {llm} parakeet-v3",
            $"{missing.ModeCount}: {string.Join(' ', missing.Models.Select(model => model.Id))}");
        Check(RestoredLocalModels.Missing(modes, _ => true) is { ModeCount: 0, Models.Count: 0 }, "installed models were offered");
    }

    private static void AutomaticChecksSwitchKeepsItsOldValue(string root)
    {
        var settings = Settings(root, "auto-update.json");
        settings.Set("autoUpdateEnabled", false);
        _ = settings.Save();
        var view = new SettingsViewModel(settings);
        view.Load();
        Check(!view.AutoUpdateEnabled, "a value saved by an older version was lost");
        view.AutoUpdateEnabled = true;
        view.Save();
        Check(settings.Get("general.checkForUpdatesAutomatically", false), "the switch is not saved under the shared key");
        view = new SettingsViewModel(settings);
        view.Load();
        Check(view.AutoUpdateEnabled, "the old key won over the new one");
    }

    private static async Task SeveralModelsDownloadInOrderAsync(IAppPaths paths)
    {
        using var http = new Http { Answer = _ => new(HttpStatusCode.NotFound) };
        using var client = new HttpClient(http, disposeHandler: false);
        using var library = new ModelLibraryViewModel(new PortableModelManager(paths, client));
        var models = PortableModelCatalog.Whisper.Take(2).ToArray();
        var selected = library.Selected = library.Items.First(item => item.Model is not null && models.All(model => model.Id != item.Model.Id));
        var another = false;
        http.Answer = _ => { another |= library.DownloadCommand.CanExecute(null); return new(HttpStatusCode.NotFound); };
        await library.DownloadAsync(models);
        Check(!another, "another download can start while several run");
        string Url(ManagedModel model) => http.Requests.FindIndex(request => request.RequestUri!.AbsolutePath.Contains(model.StorageName, StringComparison.Ordinal)).ToString();
        Check(string.CompareOrdinal(Url(models[0]), "-1") > 0 && int.Parse(Url(models[0])) < int.Parse(Url(models[1])),
            $"the downloads were asked for in the wrong order: {string.Join(' ', http.Requests.Select(request => request.RequestUri))}");
        Check(ReferenceEquals(library.Selected, selected), "the downloads changed the selected row");
    }

    private static async Task KeyPromptFollowsTheSelectedModeAsync(ModeRepository repository)
    {
        var store = new Store();
        var modes = new ModesViewModel(repository);
        var prompt = new ModeKeyPromptViewModel(modes, new(new SecureStoreProviderCredentialSource(store), new NoProbe(), new NoLocalModels()));
        async Task<string?> For(Mode mode)
        {
            modes.Items.Clear();
            modes.Items.Add(mode);
            modes.Selected = mode;
            await prompt.RefreshAsync();
            return prompt.Provider;
        }
        var openAi = new Mode { ProviderType = "cloud", CloudProvider = "openai" };
        Check(await For(openAi) == "openai" && prompt is { IsVisible: true, CredentialAccount: "OpenAIApiKey" }, "a missing key was not named");
        store.Values["OpenAIApiKey"] = "sk"u8.ToArray();
        await prompt.RefreshAsync();
        Check(!prompt.IsVisible, "the banner stayed after the key was added");
        store.Values.Clear();
        Check(await For(new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper" }) is null, "HyperWhisper Cloud was asked for a provider key");
        Check(await For(new Mode { ProviderType = "local", CloudProvider = "openai" }) is null, "an on-device mode was asked for a key");
        Check(await For(new Mode { ProviderType = "cloud", CloudProvider = "hyperwhisper", PostProcessingMode = 1, PostProcessingProvider = "anthropic" }) is null,
            "a clean-up key, which does not stop a dictation, was asked for");
        store.Fails = true;
        Check(await For(openAi) is null, "a key store that cannot be read counted as a missing key");
        store.Fails = false;
        // Two providers without a key: while the second is read, the first is not named.
        await For(openAi);
        store.Gate = new(false);
        var next = For(new Mode { ProviderType = "cloud", CloudProvider = "groq" });
        Check(prompt.Provider is null, "the banner named the previous mode's provider while the key was read");
        store.Gate.Set();
        Check(await next == "groq", "the second provider was not named");
        // The newest read wins over a slow one.
        store.Gate = new(false);
        _ = For(openAi);
        var local = new Mode { ProviderType = "local" };
        modes.Items.Add(local);
        modes.Selected = local;
        store.Gate.Set();
        await Task.Delay(100);
        Check(prompt.Provider is null, "a slow read of the old mode came back late");
    }

    private static async Task ThisYearLeavesOutLastYearAsync(ApplicationDb database, string root)
    {
        var history = new HistoryRepository(database);
        // Noon on 2 January is this year in every time zone, and today is never before it but on 1 January.
        foreach (var (text, date) in new[]
        {
            ("one two three", DateTime.UtcNow),
            ("last year said four", new DateTime(DateTime.Now.Year - 1, 6, 1, 12, 0, 0, DateTimeKind.Utc)),
        })
            await history.AddAsync(new Transcript { Text = text, Duration = 10, Date = date, Status = TranscriptStatus.Completed });
        var home = new HomeViewModel(history, new VocabularyRepository(database), new ModeRepository(database),
            new HomeStatisticsService(new StatisticsTranscriptProvider(database)), Settings(root, "year.json"));
        var notified = false;
        home.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(home.ThisYear);
        await home.RefreshAsync();
        Check(home.ThisYear.WordCount == 3 && home.AllTime.WordCount == 7 && notified, $"this year {home.ThisYear.WordCount}, all time {home.AllTime.WordCount}");
    }

    private static PortableSettingsService Settings(string root, string file) =>
        new(new MicrophonePickerTests.DiskPrivateFiles(), Path.Combine(root, file));

    private static async Task Until(Func<bool> condition)
    {
        for (var tries = 0; !condition(); tries++)
        {
            Check(tries < 200, "timed out");
            await Task.Delay(10);
        }
    }

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8) };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Home and account: " + message);
    }

    private sealed class Http : HttpMessageHandler
    {
        public required Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; }
        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public Http() => Answer = _ => new(HttpStatusCode.NotFound);
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(Answer(request));
        }
    }

    private sealed class SlowHttp(Task<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer;
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = 1;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
    }

    private sealed class Store : ICredentialStore
    {
        public Dictionary<string, byte[]> Values { get; } = [];
        public bool Fails { get; set; }
        public ManualResetEventSlim? Gate { get; set; }
        public PlatformResult<byte[]?> Read(string resource, string account)
        {
            Gate?.Wait();
            return Fails ? PlatformResult<byte[]?>.Failure("credential.read_failed", "simulated")
                : PlatformResult<byte[]?>.Success(Values.TryGetValue(account, out var value) ? [.. value] : null);
        }
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
        public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
    }

    private sealed class NoProbe : IProviderHealthProbe
    {
        public ValueTask<ProviderHealthResponse> CheckAsync(ProviderHealthRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the banner asked a provider");
    }

    private sealed class NoLocalModels : ILocalModelReadinessSource
    {
        public ValueTask<bool> IsInstalledAsync(ModelCapability model, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
    }
}
