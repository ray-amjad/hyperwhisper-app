using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-model-library-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    var paths = new TestPaths(root);
    var manager = new PortableModelManager(paths, new HttpClient(new RejectNetworkHandler()));
    var credentials = new TestCredentials();
    var probe = new CountingProbe();
    var local = new CountingLocalSource();
    var readiness = new ModelReadinessService(credentials, probe, local);
    using (var bundled = new ModelLibraryViewModel(manager))
    {
        Assert(bundled.Items.Count > PortableModelCatalog.All.Count
            && bundled.Items.Any(item => item.Deployment == nameof(ModelDeployment.Cloud)),
            "default construction did not load the bundled unified catalog");
        // The streaming capabilities are still loaded and still selectable, but they are NOT rows
        // in the table: Windows builds that table from four blocks and none has a streaming
        // surface, so a streaming row there read as a duplicate of the batch row for the same
        // model (Parakeet v2, Parakeet v3 and Nemotron 3.5 Streaming each appeared twice).
        Assert(!bundled.Items.Any(item => item.Capability.Surface == ModelSurface.StreamingTranscription),
            "a streaming capability leaked into the library table");
        var localLive = bundled.StreamingItems.Where(item => item.Capability.Deployment == ModelDeployment.Local
            && item.Capability.Surface == ModelSurface.StreamingTranscription).ToArray();
        Assert(localLive.Length == 3
            && localLive.Count(item => item.ProviderId == "parakeetLocal") == 2
            && localLive.Single(item => item.ProviderId == "nemotronLocal").Capability.SupportedLanguages.Count == 32,
            "local live model rows or Nemotron production locales were not exposed");
        // No local model may appear twice. Identity is the model id, not the display name:
        // Windows shows "Medium" twice on purpose, for whisper medium and medium.en, and tells
        // them apart with the EN tag. What it never does is list one model id twice, which is
        // what the batch + streaming capability pair did for the three streaming-capable local
        // models. Windows draws exactly 20 offline rows, one per local catalog model.
        Assert(bundled.Items.Count(item => item.IsLocal) == PortableModelCatalog.All.Count,
            "the offline row count no longer matches the local catalog, one row per model");
        var duplicateIds = bundled.Items.Where(item => item.IsLocal).GroupBy(item => item.ModelId)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        Assert(duplicateIds.Length == 0,
            "the library table repeats a local model id: " + string.Join(", ", duplicateIds));

        // PR #3182: the Cohere row is filed under the "parakeet" runtime and drew the NVIDIA mark
        // beside "Cohere". It takes Cohere's own logo; the Parakeet rows keep theirs.
        var cohereRow = bundled.Items.Single(item => item.ModelId == "cohere-transcribe-2.0-nano");
        Assert(cohereRow.ProviderName == "Cohere" && cohereRow.ProviderAssetName == "providerCohere"
            && cohereRow.ProviderChipColor == "#F2F3F5",
            $"the Cohere row's provider is {cohereRow.ProviderName}/{cohereRow.ProviderAssetName}/{cohereRow.ProviderChipColor}");
        var parakeetRow = bundled.Items.Single(item => item.ModelId == "parakeet-v3");
        Assert(parakeetRow.ProviderAssetName == "providerParakeet", "the Parakeet v3 row lost the Parakeet mark");
        // ShippedNames is only worth anything if it is exactly the PNGs Linux links in from the
        // Windows Assets folder (verify_onboarding.ps1 C7 checks the Windows copy of the list).
        var providerPngs = Directory.GetFiles(ProviderAssetsDirectory(), "*.png")
            .Select(Path.GetFileNameWithoutExtension).OrderBy(name => name, StringComparer.Ordinal);
        Assert(providerPngs.SequenceEqual(HyperWhisper.PortableApplication.ProviderAssets.ShippedNames.OrderBy(name => name, StringComparer.Ordinal)),
            "ProviderAssets.ShippedNames is not exactly the PNGs in app/windows/HyperWhisper/Assets/Providers");

        // #2203: a multi-word query matches when EVERY word matches some searched field, as on
        // macOS (#1447) and Windows (#2169). Before, the whole query had to sit in one field.
        string Found(string query)
        {
            bundled.SearchText = query;
            return string.Join(", ", bundled.Items.Select(item => $"{item.DisplayName} [{item.ModelId}]"));
        }
        var allRows = bundled.Items.Count;
        bundled.SearchText = "nemotron multilingual";
        Assert(bundled.Items.Count == 1 && bundled.Items[0].ModelId.StartsWith("nemotron-", StringComparison.Ordinal),
            "\"nemotron multilingual\" did not find the Nemotron row only: " + Found("nemotron multilingual"));
        bundled.SearchText = "whisper base.en";
        Assert(bundled.Items.Count == 1 && bundled.Items[0].ModelId == "base.en" && bundled.Items[0].IsLocal,
            "\"whisper base.en\" did not find the Whisper Base English row only: " + Found("whisper base.en"));
        bundled.SearchText = "  WHISPER   Base.EN ";
        Assert(bundled.Items.Count == 1 && bundled.Items[0].ModelId == "base.en",
            "search words were not trimmed, split on runs of whitespace and matched case-insensitively");
        bundled.SearchText = "base.en";
        Assert(bundled.Items.Any(item => item.ModelId == "base.en")
            && bundled.Items.All(item => item.ModelId.Contains("base.en", StringComparison.OrdinalIgnoreCase)
                || item.DisplayName.Contains("base.en", StringComparison.OrdinalIgnoreCase)),
            "a one-word query no longer matches a single field: " + Found("base.en"));
        bundled.SearchText = "nemotron zzqx";
        Assert(bundled.Items.Count == 0, "a query with a junk word still matched rows: " + Found("nemotron zzqx"));
        bundled.SearchText = "zzqx";
        Assert(bundled.Items.Count == 0, "a junk query matched rows");
        bundled.SearchText = "   ";
        Assert(bundled.Items.Count == allRows, "a blank query filtered rows");
        bundled.SearchText = string.Empty;
        Assert(bundled.Items.Count == allRows, "clearing the search did not restore every row");
    }
    var capabilities = new ModelCapability[]
    {
        new("local/localWhisper/base", "Whisper Base", "localWhisper", "base",
            ModelDeployment.Local, ModelWorkload.Voice, ModelSurface.BatchTranscription,
            true, true, [], false, Runtime: "whisper.cpp", ApproximateSizeBytes: 147_000_000,
            RequiresCredential: false),
        new("cloud/stt/groq/whisper", "Groq Whisper", "groq", "base",
            ModelDeployment.Cloud, ModelWorkload.Voice, ModelSurface.BatchTranscription,
            true, true, [], false, ByokEligible: true, CredentialAccount: "GroqApiKey"),
        new("cloud/streaming/hyperwhisper", "HyperWhisper Live", "hyperwhisper", "default",
            ModelDeployment.Cloud, ModelWorkload.Voice, ModelSurface.StreamingTranscription,
            true, true, [], true, CloudTierEligible: true, CredentialAccount: "LicenseKey"),
    };

    using var viewModel = new ModelLibraryViewModel(manager, readiness, capabilities);
    Assert(probe.CheckCount == 0 && local.CheckCount == 0,
        "constructing the model library performed an implicit readiness or network probe");
    // Two of the three fixture capabilities are table rows. The third has a streaming surface,
    // and Windows draws no streaming row at all, so it is reachable through StreamingItems
    // instead of the table.
    Assert(viewModel.Items.Count == 2, "unified local/cloud rows were not exposed");
    Assert(viewModel.StreamingItems.Count == 1,
        "the streaming capability was dropped instead of moved off the table");

    var localRow = viewModel.Items.Single(item => item.Id == "local/localWhisper/base");
    Assert(localRow.RuntimeBadge == "Local · whisper.cpp"
        && localRow.Readiness == ReadinessState.Downloadable
        && localRow.Size.Contains("147", StringComparison.Ordinal),
        "local runtime, readiness, or size metadata was not exposed");

    var cloudRow = viewModel.Items.Single(item => item.ProviderId == "groq");
    Assert(cloudRow.CredentialNavigationActionId == "navigate.credentials:GroqApiKey"
        && cloudRow.AccountNavigationActionId is null && cloudRow.Model is null,
        "BYOK credential navigation action was not provider-scoped");
    var accountRow = viewModel.StreamingItems.Single(item => item.ProviderId == "hyperwhisper");
    Assert(accountRow.CredentialNavigationActionId == "navigate.account"
        && accountRow.AccountNavigationActionId == "navigate.account",
        "cloud-tier account navigation action was not exposed");

    viewModel.SearchText = "groq";
    Assert(viewModel.Items.Count == 1 && viewModel.Items[0] == cloudRow,
        "provider search did not filter unified rows");
    viewModel.SearchText = string.Empty;
    viewModel.DeploymentFilter = ModelDeployment.Cloud;
    viewModel.SurfaceFilter = ModelSurface.BatchTranscription;
    Assert(viewModel.Items.Count == 1 && viewModel.Items[0] == cloudRow,
        "deployment and surface filters were not composed");
    // A surface filter cannot conjure a streaming row back into the table.
    viewModel.SurfaceFilter = ModelSurface.StreamingTranscription;
    Assert(viewModel.Items.Count == 0,
        "filtering by the streaming surface put a streaming row back in the table");
    viewModel.DeploymentFilter = null;
    viewModel.SurfaceFilter = null;
    viewModel.Sort = ModelLibrarySort.Name;
    Assert(viewModel.Items.Select(item => item.DisplayName).SequenceEqual(
        viewModel.Items.Select(item => item.DisplayName).Order(StringComparer.OrdinalIgnoreCase)),
        "name sorting was not deterministic");

    var liveCapability = new ModelCapability(
        "local/streaming/parakeetLocal/base", "Whisper Base Live Fixture", "parakeetLocal", "base",
        ModelDeployment.Local, ModelWorkload.Voice, ModelSurface.StreamingTranscription,
        false, false, ["en"], true, Runtime: "test", RequiresCredential: false);
    var privateFiles = new MemoryPrivateFiles();
    var settingsPath = Path.Combine(root, "settings.json");
    var settings = new SettingsViewModel(new PortableSettingsService(privateFiles, settingsPath))
        { StreamingLanguage = "fr" };
    using (var liveViewModel = new ModelLibraryViewModel(manager, capabilities: [liveCapability], streamingSettings: settings))
    {
        // The library no longer pre-selects a row, the way Windows does not, so a test that
        // exercises the selected-row action picks its row first.
        // Streaming capabilities are not rows in the Windows-shaped table (Windows draws none),
        // so the live action picks its row from StreamingItems rather than Items.
        Assert(liveViewModel.Items.Count == 0, "a streaming capability leaked into the library table");
        liveViewModel.Selected = liveViewModel.StreamingItems[0];
        liveViewModel.Selected!.Installed = true;
        await liveViewModel.UseForLiveStreamingAsync();
        Assert(settings.StreamingEnabled && settings.StreamingProvider == "parakeetLocal"
            && settings.StreamingModel == "base" && settings.StreamingLanguage == "auto",
            "local live model action did not configure provider, model, or safe language fallback");
        var persisted = new SettingsViewModel(new PortableSettingsService(privateFiles, settingsPath));
        persisted.Load();
        Assert(persisted.StreamingEnabled && persisted.StreamingProvider == "parakeetLocal"
            && persisted.StreamingModel == "base" && persisted.StreamingLanguage == "auto",
            "local live model action was not durable across settings reload");
    }

    viewModel.Selected = cloudRow;
    await viewModel.RefreshSelectedReadinessAsync();
    Assert(probe.CheckCount == 0 && cloudRow.Readiness == ReadinessState.MissingCredential,
        "missing credential readiness invoked a provider or produced the wrong state");

    credentials.Credential = new ProviderCredential("test-value-not-logged");
    await viewModel.RefreshSelectedReadinessAsync();
    Assert(probe.CheckCount == 1 && cloudRow.Readiness == ReadinessState.Healthy,
        "explicit provider readiness refresh did not update the selected row");
    readiness.NotifyCredentialChanged("GroqApiKey");
    Assert(probe.CheckCount == 1 && cloudRow.Readiness == ReadinessState.Unknown
        && cloudRow.Status.Contains("refresh", StringComparison.OrdinalIgnoreCase),
        "credential invalidation did not refresh row state without an implicit network probe");

    viewModel.Selected = localRow;
    await viewModel.RefreshSelectedReadinessAsync();
    Assert(local.CheckCount == 1 && probe.CheckCount == 1
        && localRow.Readiness == ReadinessState.Installed,
        "local readiness did not use the local adapter independently of provider health");

    var concurrencyRoot = Path.Combine(root, "concurrency");
    var concurrencyHandler = new BlockingNetworkHandler();
    var concurrencyManager = new PortableModelManager(
        new TestPaths(concurrencyRoot), new HttpClient(concurrencyHandler));
    using (var concurrencyViewModel = new ModelLibraryViewModel(concurrencyManager))
    {
        // Not Items[0]: the recommended order ties cloud rows ahead of local ones, the way
        // Windows falls back to its own cloud-first input order, so the first row is a cloud
        // row with no downloadable model behind it. This test needs a row that can download.
        concurrencyViewModel.Selected ??= concurrencyViewModel.Items.First(item => item.CanDownload);
        var downloadTarget = concurrencyViewModel.Selected!;
        var download = concurrencyViewModel.DownloadAsync();
        await concurrencyHandler.Started.Task;
        // Same reason as above: the next row in recommended order is a cloud metadata row, and
        // this check is about a SECOND downloadable row, not about whatever sorts next.
        var otherRow = concurrencyViewModel.Items.First(
            item => item.Id != downloadTarget.Id && item.Model is not null);
        Assert(otherRow.Status == "Not installed",
            "a second local download row was not available in the recommended order");
        concurrencyViewModel.Selected = otherRow;
        concurrencyViewModel.Dispose();
        await download;
        Assert(downloadTarget.Status.Contains("cancel", StringComparison.OrdinalIgnoreCase)
            && otherRow.Status == "Not installed" && !otherRow.Installed,
            "selection change redirected an in-flight download result to another unified row");
    }

    // Issue #762: the page subtitle's installed count must follow every writer of a row's
    // Installed, not only the filter/sort rebuild. No filter, search or sort is touched below.
    var countRoot = Path.Combine(root, "installed-count");
    var countManager = new PortableModelManager(new TestPaths(countRoot), new HttpClient(new TinyArtifactHandler()));
    var countLocal = new SettableLocalSource();
    var countReadiness = new ModelReadinessService(credentials, probe, countLocal);
    using (var countViewModel = new ModelLibraryViewModel(countManager, countReadiness))
    {
        Assert(InstalledCount(countViewModel) == 0, "a fresh profile did not start at 0 Installed: " + countViewModel.LibrarySummary);
        // The smallest catalog model: every local model now has to arrive at its exact
        // catalog size to count as installed (#1632), so the handler streams that many bytes.
        countViewModel.Selected = countViewModel.Items.Single(item => item.ModelId == "tiny");
        await countViewModel.DownloadAsync();
        Assert(countViewModel.Selected!.Installed && InstalledCount(countViewModel) == 1,
            "a successful download left the installed count stale: " + countViewModel.LibrarySummary);
        await countViewModel.DeleteAsync();
        Assert(!countViewModel.Selected!.Installed && InstalledCount(countViewModel) == 0,
            "a delete left the installed count stale: " + countViewModel.LibrarySummary);

        // A readiness refresh that finds the model on disk flips Installed through ApplyReadiness.
        countLocal.Installed = true;
        await countViewModel.RefreshSelectedReadinessAsync();
        Assert(countViewModel.Selected!.Installed && InstalledCount(countViewModel) == 1,
            "a readiness refresh to Installed left the installed count stale: " + countViewModel.LibrarySummary);
        countLocal.Installed = false;
        await countViewModel.RefreshVisibleReadinessAsync();
        Assert(!countViewModel.Selected!.Installed && InstalledCount(countViewModel) == 0,
            "a readiness refresh to Downloadable left the installed count stale: " + countViewModel.LibrarySummary);
    }

    Console.WriteLine("Model library application tests passed (15/15).");
}
finally
{
    Directory.Delete(root, true);
}

static string ProviderAssetsDirectory([System.Runtime.CompilerServices.CallerFilePath] string testFile = "")
    => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "..", "windows", "HyperWhisper", "Assets", "Providers"));

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static int InstalledCount(ModelLibraryViewModel viewModel)
{
    var match = System.Text.RegularExpressions.Regex.Match(viewModel.LibrarySummary, @", (\d+) Installed$");
    if (!match.Success) throw new InvalidOperationException("unexpected library summary: " + viewModel.LibrarySummary);
    return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
}

sealed class SettableLocalSource : ILocalModelReadinessSource
{
    public bool Installed { get; set; }
    public ValueTask<bool> IsInstalledAsync(ModelCapability model, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Installed);
}

/// <summary>
/// Answers every artifact request with a few bytes. Parakeet's fixed-file artifacts carry no
/// exact size or checksum, so the real manager accepts them and the download succeeds.
/// </summary>
sealed class TinyArtifactHandler : HttpMessageHandler
{
    // Serves a catalog artifact at its exact size (a ggml header, then zeros), so the
    // byte-exact installed check accepts it; anything else gets a 4-byte stub.
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var model = PortableModelCatalog.All.FirstOrDefault(m => m.Artifacts.Any(a => a.DownloadUri == request.RequestUri));
        var artifact = model?.Artifacts.First(a => a.DownloadUri == request.RequestUri);
        HttpContent content = artifact?.ExactSizeBytes is { } length
            ? new StreamContent(new ZeroStream(model!.Kind == ManagedModelKind.Whisper ? "lmgg"u8.ToArray() : [], length))
            : new ByteArrayContent("stub"u8.ToArray());
        if (artifact?.ExactSizeBytes is { } declared) content.Headers.ContentLength = declared;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
    }
}

sealed class ZeroStream(byte[] header, long length) : Stream
{
    private long _position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = (int)Math.Min(count, length - _position);
        Array.Clear(buffer, offset, read);
        for (var i = 0; i < read && _position + i < header.Length; i++) buffer[offset + i] = header[_position + i];
        _position += read;
        return read;
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class TestCredentials : IProviderCredentialSource
{
    public ProviderCredential? Credential { get; set; }
    public ValueTask<ProviderCredential?> GetCredentialAsync(string account, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Credential);
}

sealed class CountingProbe : IProviderHealthProbe
{
    public int CheckCount { get; private set; }
    public ValueTask<ProviderHealthResponse> CheckAsync(ProviderHealthRequest request, CancellationToken cancellationToken = default)
    {
        CheckCount++;
        return ValueTask.FromResult(new ProviderHealthResponse(ProviderHealthOutcome.Healthy));
    }
}

sealed class CountingLocalSource : ILocalModelReadinessSource
{
    public int CheckCount { get; private set; }
    public ValueTask<bool> IsInstalledAsync(ModelCapability model, CancellationToken cancellationToken = default)
    {
        CheckCount++;
        return ValueTask.FromResult(true);
    }
}

sealed class RejectNetworkHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Unexpected network access.");
}

sealed class MemoryPrivateFiles : IPrivateFileService
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    public PlatformResult WriteAllBytesAtomically(string path, ReadOnlySpan<byte> contents)
    { _files[path] = contents.ToArray(); return PlatformResult.Success(); }
    public PlatformResult WriteAllTextAtomically(string path, string contents)
        => WriteAllBytesAtomically(path, System.Text.Encoding.UTF8.GetBytes(contents));
    public PlatformResult<byte[]?> ReadAllBytes(string path)
        => PlatformResult<byte[]?>.Success(_files.TryGetValue(path, out var bytes) ? bytes.ToArray() : null);
    public PlatformResult<string?> ReadAllText(string path)
        => PlatformResult<string?>.Success(_files.TryGetValue(path, out var bytes)
            ? System.Text.Encoding.UTF8.GetString(bytes) : null);
    public PlatformResult Delete(string path) { _files.Remove(path); return PlatformResult.Success(); }
    public PlatformResult<bool> IsRestrictedToCurrentUser(string path) => PlatformResult<bool>.Success(true);
}

sealed class BlockingNetworkHandler : HttpMessageHandler
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Unreachable blocking model response.");
    }
}

sealed class TestPaths(string root) : IAppPaths
{
    public string DataDirectory => Path.Combine(root, "data");
    public string ConfigDirectory => Path.Combine(root, "config");
    public string CacheDirectory => Path.Combine(root, "cache");
    public string StateDirectory => Path.Combine(root, "state");
    public string LogsDirectory => Path.Combine(root, "logs");
    public string ModelsDirectory => Path.Combine(root, "models");
    public string RecordingsDirectory => Path.Combine(root, "recordings");
    public string RuntimeDirectory => Path.Combine(root, "runtime");
    public string TemporaryDirectory => Path.Combine(root, "tmp");
}
