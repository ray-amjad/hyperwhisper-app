using System.Net;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.ViewModels;

/// <summary>Several models arrive at once, each with its own progress, cancel and failure text.</summary>
static class DownloadTests
{
    public static async Task RunAsync(string root)
    {
        var handler = new GatedHandler();
        var manager = new PortableModelManager(new TestPaths(Path.Combine(root, "several")), new HttpClient(handler));
        using var library = new ModelLibraryViewModel(manager)
        {
            Localize = key => key == "settings.models.download.failed" ? "Fehlgeschlagen: {0}" : key,
        };
        ManagedModelViewModel Row(string id) => library.Items.Single(row => row.ModelId == id);
        var (tiny, small, other) = (Row("tiny"), Row("tiny.en"), Row("base"));

        library.Selected = tiny;
        library.DownloadCommand.Execute(null);
        Check(!library.DownloadCommand.CanExecute(null), "a download that runs can be started again");
        library.Selected = small;
        Check(library.DownloadCommand.CanExecute(null), "a second model cannot be downloaded meanwhile");
        var second = library.DownloadAsync(small);
        var third = library.DownloadAsync(other);
        await WaitFor(() => handler.Waiting == 3);
        Check(new[] { tiny, small, other }.All(row => row is { IsDownloading: true, CanCancelRow: true, CanDownload: false, CanDelete: false, PrimaryActionText: "0%" }),
            "a row does not show its download");
        await library.DownloadAsync(small);
        Check(handler.Waiting == 3, "a model was asked for twice");

        // Cancel ends one download, whatever row is selected.
        library.Selected = tiny;
        library.CancelDownload(small);
        await second;
        Check(small is { IsDownloading: false, CanDownload: true, HasNotice: false } && tiny.IsDownloading && other.IsDownloading,
            "cancelling one download touched another");
        handler.Fail("ggml-base.bin");
        await third;
        Check(other is { IsDownloading: false, CanDownload: true, HasNotice: true } && other.Notice!.StartsWith("Fehlgeschlagen: ", StringComparison.Ordinal),
            $"a failed download says: {other.Notice}");
        handler.Finish("ggml-tiny.bin");
        await WaitFor(() => tiny.Installed);
        Check(tiny is { IsDownloading: false, CanDelete: true, PrimaryActionText: "Installed" }, "the finished model is not installed");
        Check(library.InstalledCountText() == "1 Installed", library.LibrarySummary);

        // The model is there and will not load: it can be fetched again, and counts as missing.
        var changes = 0;
        library.InstalledModelsChanged += (_, _) => changes++;
        var path = manager.GetInstalledPath(tiny.Model!);
        LocalModelHealth.MarkBroken(path);
        Check(tiny is { IsDamaged: true, Installed: false, CanDownload: true, CanDelete: true, StatusGlyphKey: "HwIconWarning", PrimaryActionText: "Download again" }
            && changes == 1, $"a damaged model shows {tiny.PrimaryActionText}, {tiny.StatusGlyphKey}");
        var again = library.DownloadAsync(tiny);
        await WaitFor(() => handler.Waiting == 1);
        handler.Finish("ggml-tiny.bin");
        await again;
        Check(tiny is { IsDamaged: false, Installed: true, StatusGlyphKey: "HwIconCheck" }, "a new download left the model damaged");
    }

    private static string InstalledCountText(this ModelLibraryViewModel library) => library.LibrarySummary.Split(", ")[^1];

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
        Check(condition(), "it did not happen within 10 s");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Holds every request until the test says how it ends. A finished one is a whole ggml file.</summary>
    private sealed class GatedHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, TaskCompletionSource<bool>> _open = [];
        public int Waiting { get { lock (_open) return _open.Count; } }
        public void Finish(string file) => End(file, true);
        public void Fail(string file) => End(file, false);
        private void End(string file, bool good)
        {
            TaskCompletionSource<bool> gate;
            lock (_open) { gate = _open[file]; _open.Remove(file); }
            gate.SetResult(good);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var file = Path.GetFileName(request.RequestUri!.AbsolutePath);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_open) _open[file] = gate;
            bool good;
            try { good = await gate.Task.WaitAsync(cancellationToken); }
            finally { lock (_open) _open.Remove(file); }
            if (!good) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var bytes = PortableModelCatalog.Whisper.Single(model => model.StorageName == file).ApproximateSizeBytes;
            var content = new byte[bytes];
            "lmgg"u8.CopyTo(content);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        }
    }
}
