using System.Net;
using System.Security.Cryptography;
using System.Diagnostics;
using HyperWhisper.ModelManagement;
using HyperWhisper.Platform.Abstractions;

var failures = 0;
await CheckAsync("a load that ended the app is remembered, one that was only interrupted is not", () =>
{
    var model = Path.Combine(Path.GetTempPath(), $"hw-load-{Guid.NewGuid():N}.bin");
    var note = model + ".loading";
    File.WriteAllBytes(model, [1]);
    try
    {
        Assert(!LocalModelLoadGuard.NeverCameBack(model), "a model that was never loaded is blamed");
        using (LocalModelLoadGuard.Enter(model))
        {
            Assert(File.Exists(note), "a running load leaves no note");
            Assert(!LocalModelLoadGuard.NeverCameBack(model), "a load that still runs is taken for a crash");
            LocalModelLoadGuard.Enter(model).Dispose();
            Assert(File.Exists(note), "the first of two loads to finish took the note of the other");
        }
        Assert(!File.Exists(note), "a finished load left its note");

        _ = LocalModelLoadGuard.Enter(model);
        var crashed = File.ReadAllText(note);
        LocalModelLoadGuard.ForgetOpenLoads();
        Assert(!File.Exists(note), "quitting during a load blames the model");
        File.WriteAllText(note, crashed);
        Assert(LocalModelLoadGuard.NeverCameBack(model), "the file that ended the app is not remembered");
        if (OperatingSystem.IsLinux())
        {
            File.WriteAllText(note, crashed[..crashed.LastIndexOf(' ')] + " another-start-of-the-computer");
            Assert(!LocalModelLoadGuard.NeverCameBack(model), "a computer that lost power blames the model");
        }
        File.WriteAllText(note, crashed);
        File.WriteAllBytes(model, [1, 2]);
        Assert(!LocalModelLoadGuard.NeverCameBack(model), "a new download is blamed for the old file");
    }
    finally { File.Delete(model); File.Delete(note); }
    return Task.CompletedTask;
});
await CheckAsync("catalog matches authoritative Windows registries", () =>
{
    Assert(PortableModelCatalog.Whisper.Count == 11, "Whisper catalog count changed");
    Assert(PortableModelCatalog.Parakeet.Count == 4, "Parakeet catalog count changed");
    Assert(PortableModelCatalog.LocalLlm.Count == 5, "local LLM catalog count changed");
    Assert(PortableModelCatalog.All.Count == 20, "combined catalog count changed");
    Assert(PortableModelCatalog.Whisper.All(m => m.Artifacts.Single().ExactSizeBytes == m.ApproximateSizeBytes),
        "Whisper byte-exact sizes are not enforced");
    Assert(PortableModelCatalog.Parakeet.Single(m => m.Id == "parakeet-v3").SupportedLanguages.Count == 26,
        "Parakeet v3 languages changed");
    var nemotron = PortableModelCatalog.Parakeet.Single(m => m.Id == "nemotron-3.5-ml-560ms");
    Assert(nemotron.SupportsStreaming && nemotron.SupportedLanguages.Count == 32
        && nemotron.SupportedLanguages.Contains("en-US") && nemotron.SupportedLanguages.Contains("zh-CN")
        && !nemotron.SupportedLanguages.Contains("mt-MT"),
        "Nemotron production locale metadata changed");
    Assert(PortableModelCatalog.Parakeet.Count(m => m.SupportsStreaming) == 3,
        "local streaming model metadata changed");
    Assert(PortableModelCatalog.Parakeet.Where(m => m.Layout == ManagedModelLayout.FixedFiles)
            .All(m => m.Artifacts.All(a => a.ExactSizeBytes > 0) && m.Artifacts.Sum(a => a.ExactSizeBytes) == m.ApproximateSizeBytes),
        "flat Parakeet/Nemotron file sizes are not pinned");
    Assert(PortableModelCatalog.Parakeet.Single(m => m.Id == "parakeet-v2").Artifacts
            .Single(a => a.RelativePath == "encoder.int8.onnx").ExactSizeBytes == 652_184_296,
        "Parakeet v2 encoder size drifted from the Windows table");
    // The sizes are only right at the commit they were measured at: main was re-exported on
    // 2026-11-07 and every download from it failed the size check.
    Assert(PortableModelCatalog.Parakeet.Where(m => m.Layout == ManagedModelLayout.FixedFiles)
            .SelectMany(m => m.Artifacts)
            .All(a => System.Text.RegularExpressions.Regex.IsMatch(a.DownloadUri.AbsolutePath, "/resolve/[0-9a-f]{40}/")),
        "a flat Parakeet/Nemotron file is not downloaded from a pinned commit");
    Assert(PortableModelCatalog.LocalLlm.Count(m => m.IsRecommended) == 1, "recommended LLM must be unique");
    Assert(PortableModelCatalog.All.SelectMany(m => m.Artifacts).All(a => a.DownloadUri.Scheme == "https"),
        "catalog contains a non-HTTPS artifact");
    return Task.CompletedTask;
});

// shared-conformance/local-model-vectors.json pins, per platform, what each head downloaded
// before the registry moved into the shared core. The Linux list is this catalog's: every
// artifact URL, exact size and hash must be the vector's, and so must the bridge's raw rows for
// all three platforms (Rust, Swift and the Windows SmokeTests replay the same file).
await CheckAsync("catalog matches shared-conformance local-model-vectors", () =>
{
    using var vectors = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "local-model-vectors.json")));
    var platforms = vectors.RootElement.GetProperty("platforms");
    static long? OptLong(System.Text.Json.JsonElement e) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Null ? null : e.GetInt64();
    static string? OptString(System.Text.Json.JsonElement e) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Null ? null : e.GetString();

    var checkedRows = 0;
    foreach (var (name, platform) in new[]
             {
                 ("macos", HyperWhisper.SharedCore.PortableLocalPlatform.Macos),
                 ("windows", HyperWhisper.SharedCore.PortableLocalPlatform.Windows),
                 ("linux", HyperWhisper.SharedCore.PortableLocalPlatform.Linux),
             })
    {
        var expected = platforms.GetProperty(name).EnumerateArray().ToList();
        var actual = HyperWhisper.SharedCore.SharedCoreBridge.LocalModelDownloads(platform);
        Assert(actual.Select(m => m.Id).SequenceEqual(expected.Select(e => e.GetProperty("id").GetString()!)),
            $"{name}: the registry's model list is not the vector's");
        foreach (var (model, row) in actual.Zip(expected))
        {
            var at = $"{name} {model.Id}";
            Assert(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(model.Engine.ToString()) == row.GetProperty("engine").GetString(), $"{at}: engine");
            Assert(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(model.Layout.ToString()) == row.GetProperty("layout").GetString(), $"{at}: layout");
            Assert(model.Repo == row.GetProperty("repo").GetString(), $"{at}: repo");
            Assert(model.Revision == row.GetProperty("revision").GetString(), $"{at}: revision");
            Assert(model.TotalBytes == row.GetProperty("totalBytes").GetInt64(), $"{at}: total bytes");
            Assert(model.TotalBytesExact == row.GetProperty("totalBytesExact").GetBoolean(), $"{at}: exact");
            var files = row.GetProperty("files").EnumerateArray().ToList();
            Assert(model.Files.Count == files.Count, $"{at}: file count");
            foreach (var (file, f) in model.Files.Zip(files))
            {
                Assert(file.Path == f.GetProperty("path").GetString(), $"{at}: path");
                Assert(file.Url == f.GetProperty("url").GetString(), $"{at}: url {file.Path}");
                Assert(file.ExactBytes == OptLong(f.GetProperty("bytes")), $"{at}: bytes {file.Path}");
                Assert(file.Sha256 == OptString(f.GetProperty("sha256")), $"{at}: sha256 {file.Path}");
            }
            checkedRows++;
        }
    }
    Assert(checkedRows >= 57, $"only {checkedRows} registry rows were checked");

    // The catalog this head downloads from carries exactly the Linux rows.
    var linux = platforms.GetProperty("linux").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
    Assert(PortableModelCatalog.All.Select(m => m.Id).SequenceEqual(linux.Keys), "catalog order is not the registry's");
    foreach (var model in PortableModelCatalog.All)
    {
        var row = linux[model.Id];
        Assert(model.ApproximateSizeBytes == row.GetProperty("totalBytes").GetInt64(), $"{model.Id}: size");
        var expectedRepo = model.Kind == ManagedModelKind.Whisper ? null : row.GetProperty("repo").GetString();
        Assert(model.HuggingFaceRepository == expectedRepo, $"{model.Id}: repository");
        var files = row.GetProperty("files").EnumerateArray().ToList();
        Assert(model.Artifacts.Count == files.Count, $"{model.Id}: artifact count");
        foreach (var (artifact, f) in model.Artifacts.Zip(files))
        {
            Assert(artifact.RelativePath == f.GetProperty("path").GetString(), $"{model.Id}: path");
            Assert(artifact.DownloadUri.AbsoluteUri == f.GetProperty("url").GetString(), $"{model.Id}: url");
            Assert(artifact.ExactSizeBytes == OptLong(f.GetProperty("bytes")), $"{model.Id}: exact size");
            Assert(artifact.Sha256 is null, $"{model.Id}: Linux verifies no hash today");
        }
    }

    foreach (var lookup in vectors.RootElement.GetProperty("lookups").EnumerateArray())
    {
        var platform = lookup.GetProperty("platform").GetString() switch
        {
            "macos" => HyperWhisper.SharedCore.PortableLocalPlatform.Macos,
            "windows" => HyperWhisper.SharedCore.PortableLocalPlatform.Windows,
            _ => HyperWhisper.SharedCore.PortableLocalPlatform.Linux,
        };
        var query = lookup.GetProperty("query").GetString()!;
        Assert(HyperWhisper.SharedCore.SharedCoreBridge.LocalModelDownload(platform, query)?.Id
               == OptString(lookup.GetProperty("expectedId")), $"lookup {platform} '{query}'");
    }
    return Task.CompletedTask;
});

await CheckAsync("strict containment rejects traversal and non-HTTPS URLs", async () =>
{
    using var scope = new Scope(new StaticHandler([1, 2, 3, 4]));
    var traversal = TestModel("../escaped.gguf", [1, 2, 3, 4]);
    var result = await scope.Manager.DownloadAsync(traversal);
    Assert(result.Failure?.Code == ModelManagementError.InvalidRequest, "traversal was not rejected");
    Assert(!File.Exists(Path.Combine(scope.Root, "escaped.gguf")), "traversal wrote outside model root");

    var insecure = traversal with
    {
        StorageName = "safe.gguf",
        Artifacts = [traversal.Artifacts[0] with { DownloadUri = new Uri("http://example.invalid/model") }]
    };
    result = await scope.Manager.DownloadAsync(insecure);
    Assert(result.Failure?.Code == ModelManagementError.InvalidRequest, "HTTP artifact was not rejected");

    var invalidRepository = new ManagedModel("tree", "Tree", ManagedModelKind.Parakeet,
        ManagedModelLayout.HuggingFaceTree, "tree", 100, false, [], [], "owner/repo?redirect=1");
    result = await scope.Manager.DownloadAsync(invalidRepository);
    Assert(result.Failure?.Code == ModelManagementError.InvalidRequest,
        "invalid Hugging Face repository identifier was accepted");
});

await CheckAsync("streamed checksum download finalizes privately and deletes safely", async () =>
{
    byte[] payload = [.. "GGUF"u8.ToArray(), 1, 2, 3, 4];
    using var scope = new Scope(new StaticHandler(payload));
    var model = TestModel("verified.gguf", payload);
    var updates = new List<ModelDownloadProgress>();
    var result = await scope.Manager.DownloadAsync(model, new InlineProgress<ModelDownloadProgress>(updates.Add));
    Assert(result.IsSuccess, result.Failure?.Message ?? "download failed");
    Assert(scope.Manager.IsInstalled(model), "download was not detected as installed");
    Assert(updates.Count > 0 && updates.Any(p => p.Fraction == 1), "completion progress missing");
    if (!OperatingSystem.IsWindows())
    {
        var mode = File.GetUnixFileMode(result.Value!);
        Assert(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), $"unexpected file mode {mode}");
    }
    Assert(scope.Manager.Delete(model).IsSuccess, "safe delete failed");
    Assert(!File.Exists(result.Value), "model survived deletion");
});

await CheckAsync("checksum failure is structured and removes partial files", async () =>
{
    byte[] payload = [.. "GGUF"u8.ToArray(), 9, 8, 7, 6];
    using var scope = new Scope(new StaticHandler(payload));
    var model = TestModel("bad.gguf", payload) with
    {
        Artifacts = [TestModel("bad.gguf", payload).Artifacts[0] with { Sha256 = new string('0', 64) }]
    };
    var result = await scope.Manager.DownloadAsync(model);
    Assert(result.Failure?.Code == ModelManagementError.Validation, "checksum failure was not structured");
    Assert(!Directory.EnumerateFileSystemEntries(scope.Paths.ModelsDirectory, "*.partial", SearchOption.AllDirectories).Any(),
        "partial file survived checksum failure");
});

await CheckAsync("declared length mismatch is rejected and cleaned", async () =>
{
    byte[] payload = [.. "GGUF"u8.ToArray(), 1, 2, 3, 4];
    using var scope = new Scope(new StaticHandler(payload, payload.Length + 5));
    var result = await scope.Manager.DownloadAsync(TestModel("short.gguf", payload));
    Assert(result.Failure?.Code == ModelManagementError.Validation, "short transfer was accepted");
    Assert(!Directory.EnumerateFileSystemEntries(scope.Paths.ModelsDirectory, "*.partial", SearchOption.AllDirectories).Any(),
        "partial file survived short transfer");
});

await CheckAsync("cancellation is structured and removes partial files", async () =>
{
    using var scope = new Scope(new CancellingHandler());
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
    var result = await scope.Manager.DownloadAsync(TestModel("cancel.gguf", [.. "GGUF"u8.ToArray(), 1]), cancellationToken: cancellation.Token);
    Assert(result.Failure?.Code == ModelManagementError.Cancelled, "cancellation escaped result contract");
    Assert(!Directory.EnumerateFileSystemEntries(scope.Paths.ModelsDirectory, "*.partial", SearchOption.AllDirectories).Any(),
        "partial file survived cancellation");
});

await CheckAsync("fixed-file installed state requires every non-empty artifact", () =>
{
    using var scope = new Scope(new StaticHandler([1]));
    var source = PortableModelCatalog.Parakeet[0];
    var model = source with
    {
        Id = "fixture",
        StorageName = "fixture",
        ApproximateSizeBytes = 4,
        Artifacts = source.Artifacts.Select(a => a with { ExactSizeBytes = 1, Sha256 = null }).ToArray()
    };
    var directory = scope.Manager.GetInstalledPath(model);
    Directory.CreateDirectory(directory);
    foreach (var artifact in model.Artifacts) File.WriteAllBytes(Path.Combine(directory, artifact.RelativePath), [1]);
    Assert(scope.Manager.IsInstalled(model), "complete fixed model not detected");
    File.Delete(Path.Combine(directory, model.Artifacts[0].RelativePath));
    Assert(!scope.Manager.IsInstalled(model), "incomplete fixed model accepted");
    return Task.CompletedTask;
});

await CheckAsync("a Whisper file cut short is not installed (#1632)", () =>
{
    using var scope = new Scope(new StaticHandler([1]));
    var model = PortableModelCatalog.Whisper.Single(m => m.Id == "base");
    var path = scope.Manager.GetInstalledPath(model);
    // Sparse files: the check reads the length and the 4-byte ggml magic only.
    void WriteSized(long length)
    {
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write);
        output.Write("lmgg"u8);
        output.SetLength(length);
    }
    WriteSized(147_951_465);
    Assert(scope.Manager.IsInstalled(model), "exact-size Whisper Base not detected");
    WriteSized(142_033_406); // the #1598 repro: Base cut to 96%
    Assert(!scope.Manager.IsInstalled(model), "Whisper Base cut to 96% counted as installed");
    WriteSized(147_951_464);
    Assert(!scope.Manager.IsInstalled(model), "Whisper Base one byte short counted as installed");
    return Task.CompletedTask;
});

await CheckAsync("a Parakeet encoder cut short is not installed (#1632)", () =>
{
    using var scope = new Scope(new StaticHandler([1]));
    foreach (var model in PortableModelCatalog.Parakeet.Where(m => m.Layout == ManagedModelLayout.FixedFiles))
    {
        var directory = scope.Manager.GetInstalledPath(model);
        Directory.CreateDirectory(directory);
        foreach (var artifact in model.Artifacts)
        {
            using var output = new FileStream(Path.Combine(directory, artifact.RelativePath), FileMode.Create, FileAccess.Write);
            output.SetLength(artifact.ExactSizeBytes!.Value);
        }
        Assert(scope.Manager.IsInstalled(model), $"exact-size {model.Id} not detected");
        var encoder = Path.Combine(directory, "encoder.int8.onnx");
        using (var output = new FileStream(encoder, FileMode.Open, FileAccess.Write))
            output.SetLength(output.Length - 1_000_000);
        Assert(!scope.Manager.IsInstalled(model), $"{model.Id} with a truncated encoder counted as installed");
    }
    return Task.CompletedTask;
});

await CheckAsync("existing symlinks cannot redirect model writes", async () =>
{
    if (OperatingSystem.IsWindows()) return;
    byte[] payload = [.. "GGUF"u8.ToArray(), 1, 2, 3, 4];
    using var scope = new Scope(new StaticHandler(payload));
    var outside = Path.Combine(scope.Root, "outside");
    Directory.CreateDirectory(outside);
    Directory.CreateSymbolicLink(Path.Combine(scope.Paths.ModelsDirectory, "LLM"), outside);
    var result = await scope.Manager.DownloadAsync(TestModel("redirect.gguf", payload));
    Assert(result.Failure?.Code == ModelManagementError.InvalidRequest, "symlink redirect was accepted");
    Assert(!File.Exists(Path.Combine(outside, "redirect.gguf")), "download escaped through symlink");
});

await CheckAsync("tree downloads follow pagination and validate required shape", async () =>
{
    using var scope = new Scope(new TreeHandler());
    var model = new ManagedModel("tree-fixture", "Tree fixture", ManagedModelKind.Parakeet,
        ManagedModelLayout.HuggingFaceTree, "tree-fixture", 4, false, ["en"], [], "owner/repository");
    var result = await scope.Manager.DownloadAsync(model);
    Assert(result.IsSuccess, result.Failure?.Message ?? "tree download failed");
    Assert(scope.Manager.IsInstalled(model), "completed tree was not detected");
    Assert(File.Exists(Path.Combine(result.Value!, "tokenizer", "config.json")), "nested tokenizer file missing");
});

await CheckAsync("tree pagination rejects cycles", async () =>
{
    using var scope = new Scope(new InvalidTreeHandler(InvalidTreeMode.Cycle));
    var result = await scope.Manager.DownloadAsync(TreeFixture());
    Assert(result.Failure?.Code == ModelManagementError.Validation, "pagination cycle was accepted");
});

await CheckAsync("tree pagination rejects cross-host next links", async () =>
{
    using var scope = new Scope(new InvalidTreeHandler(InvalidTreeMode.CrossHost));
    var result = await scope.Manager.DownloadAsync(TreeFixture());
    Assert(result.Failure?.Code == ModelManagementError.Validation, "cross-host next link was accepted");
});

await CheckAsync("tree manifests reject oversized aggregate declarations", async () =>
{
    using var scope = new Scope(new InvalidTreeHandler(InvalidTreeMode.Oversize));
    var result = await scope.Manager.DownloadAsync(TreeFixture());
    Assert(result.Failure?.Code == ModelManagementError.Validation, "oversized tree was accepted");
});

await CheckAsync("streaming ceiling applies without Content-Length", async () =>
{
    byte[] payload = [.. "GGUF"u8.ToArray(), 1, 2];
    using var scope = new Scope(new NoLengthHandler(payload));
    var model = new ManagedModel("unbounded", "Unbounded fixture", ManagedModelKind.LocalLlm,
        ManagedModelLayout.SingleFile, "unbounded.gguf", 4, false, [],
        [new("unbounded.gguf", new Uri("https://models.example.test/model"))]);
    var result = await scope.Manager.DownloadAsync(model);
    Assert(result.Failure?.Code == ModelManagementError.Validation, "oversized lengthless stream was accepted");
});

await CheckAsync("multi-file progress is aggregate and monotonic", async () =>
{
    using var scope = new Scope(new StaticHandler([1]));
    var model = FixedFixture();
    var updates = new List<ModelDownloadProgress>();
    var result = await scope.Manager.DownloadAsync(model, new InlineProgress<ModelDownloadProgress>(updates.Add));
    Assert(result.IsSuccess, result.Failure?.Message ?? "fixed download failed");
    Assert(updates.Select(p => p.BytesReceived).SequenceEqual(updates.Select(p => p.BytesReceived).Order()),
        "progress bytes moved backwards");
    Assert(updates.Where(p => p.Fraction < 1).Select(p => p.BytesReceived).Distinct().Count() == 4,
        "progress reset between artifacts");
});

await CheckAsync("failed directory promotion restores previous install", async () =>
{
    using var scope = new Scope(new StaticHandler([1]), (_, _) => throw new IOException("injected promotion failure"));
    var model = FixedFixture();
    var final = scope.Manager.GetInstalledPath(model);
    Directory.CreateDirectory(final);
    var marker = Path.Combine(final, "previous-install.marker");
    File.WriteAllText(marker, "preserve");
    var result = await scope.Manager.DownloadAsync(model);
    Assert(result.Failure?.Code == ModelManagementError.Storage, "promotion fault was not structured");
    Assert(File.ReadAllText(marker) == "preserve", "previous install was not restored");
    Assert(!Directory.EnumerateDirectories(Path.GetDirectoryName(final)!, "*.replaced").Any(), "backup directory leaked");
});

await CheckAsync("a download that cannot fit is refused before it starts", async () =>
{
    byte[] payload = [.. "GGUF"u8.ToArray(), .. new byte[96]];
    var model = TestModel("roomy.gguf", payload);
    foreach (var (free, fits) in new[] { (110L, true), (109L, false) })
    {
        using var scope = new Scope(new StaticHandler(payload), freeBytes: _ => free);
        var result = await scope.Manager.DownloadAsync(model);
        Assert(result.IsSuccess == fits, $"{free} free bytes for 100: success is {result.IsSuccess}");
        Assert(fits || result.Failure is { Code: ModelManagementError.DiskSpace, Arguments.Count: 3 },
            $"a full disk reads as {result.Failure?.Code}");
        Assert(fits || !scope.Manager.IsInstalled(model), "a refused model is installed");
    }
    using var unknown = new Scope(new StaticHandler(payload), freeBytes: _ => throw new IOException("no answer"));
    Assert((await unknown.Manager.DownloadAsync(model)).IsSuccess, "a disk that gives no answer stopped the download");
});

await CheckAsync("a crash leaves nothing behind: old partial files go, a model moved aside comes back", () =>
{
    using var scope = new Scope(new StaticHandler([1]));
    var models = scope.Paths.ModelsDirectory;
    var whisper = PortableModelCatalog.Whisper.Single(model => model.Id == "base");
    var parakeet = PortableModelCatalog.Parakeet.Single(model => model.Id == "parakeet-v3");
    var id = Guid.NewGuid().ToString("N");
    var started = DateTime.UtcNow;
    string Entry(string folder, string name, bool directory, TimeSpan age)
    {
        var path = Path.Combine(models, folder, name);
        Directory.CreateDirectory(directory ? path : Path.GetDirectoryName(path)!);
        if (directory) File.WriteAllText(Path.Combine(path, "part"), "x"); else File.WriteAllText(path, "x");
        if (directory) Directory.SetLastWriteTimeUtc(path, started - age); else File.SetLastWriteTimeUtc(path, started - age);
        return path;
    }
    var old = TimeSpan.FromHours(1);
    var gone = new[]
    {
        Entry("", $".{whisper.StorageName}.{id}.partial", false, old),
        Entry("Parakeet", $".{parakeet.StorageName}.{id}.partial", true, old),
        Entry("LLM", $".{PortableModelCatalog.LocalLlm[0].StorageName}.{id}.partial", false, old),
    };
    var kept = new[]
    {
        Entry("", $".{whisper.StorageName}.{Guid.NewGuid():N}.partial", false, -TimeSpan.FromSeconds(1)), // a running download
        Entry("", $".{whisper.StorageName}.mine.partial", false, old),
        Entry("", $".notes.{id}.partial", false, old),
        Entry("", whisper.StorageName, false, old),
    };
    var aside = Entry("Parakeet", $".{parakeet.StorageName}.{id}.replaced", true, old);
    Assert(scope.Manager.RemoveLeftovers(started) == 4, "not exactly the four leftovers were handled");
    foreach (var path in gone) Assert(!Path.Exists(path), $"{Path.GetFileName(path)} is still there");
    foreach (var path in kept) Assert(Path.Exists(path), $"{Path.GetFileName(path)} was removed");
    Assert(!Path.Exists(aside) && File.Exists(Path.Combine(models, "Parakeet", parakeet.StorageName, "part")),
        "the model that was moved aside did not come back");
    // With the model in place, the one moved aside is only waste.
    Entry("Parakeet", $".{parakeet.StorageName}.{id}.replaced", true, old);
    Assert(scope.Manager.RemoveLeftovers(started) == 1 && !Path.Exists(aside), "a replaced model stayed on disk");
    return Task.CompletedTask;
});

await CheckAsync("a model that would not load is not installed until it is downloaded again or removed", async () =>
{
    byte[] payload = [.. "GGUF"u8.ToArray(), 1, 2, 3, 4];
    var requests = 0;
    using var scope = new Scope(new CountingHandler(payload, () => requests++));
    var model = TestModel("damaged.gguf", payload);
    var path = (await scope.Manager.DownloadAsync(model)).Value!;
    var told = new List<string>();
    LocalModelHealth.Changed += told.Add;
    try
    {
        LocalModelHealth.MarkBroken(path);
        LocalModelHealth.MarkBroken(path);
        Assert(!scope.Manager.IsInstalled(model), "a model that would not load counts as installed");
        Assert((await scope.Manager.DownloadAsync(model)).IsSuccess && requests == 2, "the damaged file was not downloaded again");
        Assert(scope.Manager.IsInstalled(model) && !LocalModelHealth.IsBroken(path), "the new file is still called damaged");
        LocalModelHealth.MarkBroken(path);
        Assert(scope.Manager.Delete(model).IsSuccess && !LocalModelHealth.IsBroken(path), "a removed model is still called damaged");
        Assert(told.SequenceEqual([path, path, path, path]), $"told {told.Count} times");
    }
    finally { LocalModelHealth.Changed -= told.Add; }
});

Console.WriteLine($"{20 - failures}/20 tests passed");
return failures == 0 ? 0 : 1;

async Task CheckAsync(string name, Func<Task> run)
{
    try { await run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception exception) { failures++; Console.Error.WriteLine($"FAIL {name}: {exception.Message}"); }
}

static ManagedModel TestModel(string storageName, byte[] payload)
{
    var hash = Convert.ToHexString(SHA256.HashData(payload));
    return new(storageName, "Fixture", ManagedModelKind.LocalLlm, ManagedModelLayout.SingleFile,
        storageName, payload.Length, false, [],
        [new(storageName, new Uri("https://models.example.test/model"), payload.Length, hash)]);
}

static ManagedModel TreeFixture() => new("tree-fixture", "Tree fixture", ManagedModelKind.Parakeet,
    ManagedModelLayout.HuggingFaceTree, "tree-fixture", 4, false, ["en"], [], "owner/repository");

static ManagedModel FixedFixture()
{
    var source = PortableModelCatalog.Parakeet[0];
    return source with
    {
        Id = "fixed-fixture",
        StorageName = "fixed-fixture",
        ApproximateSizeBytes = 4,
        Artifacts = source.Artifacts.Select(a => a with { ExactSizeBytes = 1, Sha256 = null }).ToArray()
    };
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class Scope : IDisposable
{
    public Scope(HttpMessageHandler handler, Action<string, string>? beforeDirectoryPromotion = null, Func<string, long>? freeBytes = null)
    {
        Root = Path.Combine(Path.GetTempPath(), $"hw-model-tests-{Guid.NewGuid():N}");
        Paths = new TestPaths(Root);
        Client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        Manager = new PortableModelManager(Paths, Client, beforeDirectoryPromotion, freeBytes);
    }
    public string Root { get; }
    public TestPaths Paths { get; }
    public HttpClient Client { get; }
    public PortableModelManager Manager { get; }
    public void Dispose() { Client.Dispose(); if (Directory.Exists(Root)) Directory.Delete(Root, true); }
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

sealed class StaticHandler(byte[] payload, long? declaredLength = null) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = new ByteArrayContent(payload);
        content.Headers.ContentLength = declaredLength ?? payload.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

sealed class CountingHandler(byte[] payload, Action asked) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        asked();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }
}

sealed class CancellingHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new UnreachableException();
    }
}

sealed class TreeHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.AbsolutePath.Contains("/api/models/", StringComparison.Ordinal))
        {
            var second = uri.Query.Contains("page=2", StringComparison.Ordinal);
            var json = second
                ? "[{\"type\":\"file\",\"path\":\"decoder.int8.onnx\",\"size\":1},{\"type\":\"file\",\"path\":\"tokenizer/config.json\",\"size\":1}]"
                : "[{\"type\":\"file\",\"path\":\"conv_frontend.onnx\",\"size\":1},{\"type\":\"file\",\"path\":\"encoder.int8.onnx\",\"size\":1}]";
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            if (!second)
                response.Headers.TryAddWithoutValidation("Link", "<https://huggingface.co/api/models/owner/repository/tree/main?page=2>; rel=\"next\"");
            return Task.FromResult(response);
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
    }
}

enum InvalidTreeMode { Cycle, CrossHost, Oversize }

sealed class InvalidTreeHandler(InvalidTreeMode mode) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var size = mode == InvalidTreeMode.Oversize ? 6 : 1;
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"[{{\"type\":\"file\",\"path\":\"encoder.int8.onnx\",\"size\":{size}}}]")
        };
        if (mode == InvalidTreeMode.Cycle)
            response.Headers.TryAddWithoutValidation("Link", $"<{request.RequestUri}>; rel=\"next\"");
        else if (mode == InvalidTreeMode.CrossHost)
            response.Headers.TryAddWithoutValidation("Link", "<https://example.invalid/api/models/owner/repository/tree/main?page=2>; rel=\"next\"");
        return Task.FromResult(response);
    }
}

sealed class NoLengthHandler(byte[] payload) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(payload)) });
}

sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
