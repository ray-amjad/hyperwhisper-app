using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Localization;
using HyperWhisper.LocalApi;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using System.Globalization;

// The Model Library's "Cannot Delete Model" alert, as on macOS: every saved mode that runs on the
// model is listed, then the Local API requests running it.
static class ModelInUseTests
{
    private static readonly ManagedModel Base = PortableModelCatalog.Whisper.Single(model => model.Id == "base");
    private static readonly ManagedModel Tiny = PortableModelCatalog.Whisper.Single(model => model.Id == "tiny");
    private static readonly ManagedModel Parakeet = PortableModelCatalog.Parakeet.Single(model => model.Id == "parakeet-v3");
    private static readonly ManagedModel Gemma = PortableModelCatalog.LocalLlm[0];

    public static Task MessageNamesWhatUsesTheModel()
    {
        var root = Directory.CreateTempSubdirectory("hyperwhisper-model-in-use-").FullName;
        try
        {
            using var english = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
            string? Message(ManagedModel model, Mode[] saved, params Mode[] requests) =>
                LinuxModelInUse.Message(model, saved, requests, root, english.GetRequired);
            static Mode Whisper(string name, string? type, string? model = null) =>
                new() { Name = name, ProviderType = "local", ModelType = type, Model = model };
            void Equal(string? expected, string? actual, string what)
            {
                if (actual != expected) throw new InvalidOperationException($"{what}: expected [{expected}], got [{actual}]");
            }

            const string voice = "This model cannot be deleted because it's used by:\n\n{0}\n\nUpdate these modes to use a different model before deleting.";
            const string cleanUp = "This model is currently used for post-processing by:\n\n{0}\n\nEdit those modes to select a different model before removing it.";
            const string request = "A Local API request is using this model right now. Try again when it finishes.";

            Equal(voice.Replace("{0}", "• Notes\n• Mail\n• Unknown"),
                Message(Base, [Whisper("Notes", "base"), Whisper("Other", "tiny"), Whisper("Mail", null, "BASE "), Whisper(" ", "base")]),
                "every mode on the model, in order");
            Equal(null, Message(Base, [Whisper("Other", "tiny")]), "no mode on the model");

            // ModelType wins over the legacy Model column, as in the transcriber.
            Equal(null, Message(Base, [Whisper("Moved", "tiny", "base")]), "a stale legacy model");
            // A cloud mode keeps its last local model and runs none.
            Equal(null, Message(Base, [new() { Name = "Cloud", ProviderType = "cloud", ModelType = "base", CloudTranscriptionModel = "base" }]),
                "a cloud mode");

            var parakeet = new Mode { Name = "Fast", ProviderType = "local", LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3", ModelType = "base" };
            Equal(voice.Replace("{0}", "• Fast"), Message(Parakeet, [parakeet]), "a Parakeet mode");
            Equal(null, Message(Base, [parakeet]), "a Parakeet mode's leftover Whisper model");

            // A mode that names no model runs the first file in the folder.
            File.WriteAllText(Path.Combine(root, Tiny.StorageName), "x");
            File.WriteAllText(Path.Combine(root, Base.StorageName), "x");
            Equal(voice.Replace("{0}", "• Blank"), Message(Base, [Whisper("Blank", null)]), "the default model");
            Equal(null, Message(Tiny, [Whisper("Blank", null)]), "not the default model");

            Mode CleanUp(int mode, string provider) => new()
            {
                Name = "Tidy", ProviderType = "cloud", PostProcessingMode = mode,
                PostProcessingProvider = provider, LocalPostProcessingModel = Gemma.Id,
            };
            Equal(cleanUp.Replace("{0}", "• Tidy"), Message(Gemma, [CleanUp(2, "local_llm")]), "local clean-up");
            Equal(null, Message(Gemma, [CleanUp(0, "local_llm")]), "clean-up that is off");
            Equal(null, Message(Gemma, [CleanUp(1, "openai")]), "clean-up in the cloud");

            var api = Whisper("__local_api_transient__", "base");
            Equal(request, Message(Base, [Whisper("Other", "tiny")], api), "only a Local API request");
            Equal(voice.Replace("{0}", "• Notes"), Message(Base, [Whisper("Notes", "base")], api), "a saved mode wins over a request");
            return Task.CompletedTask;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>A /post-process request holds its model while it runs and lets go however it ends.</summary>
    public static async Task PostProcessRequestHoldsItsModel()
    {
        var root = Directory.CreateTempSubdirectory("hyperwhisper-model-in-use-pp-").FullName;
        try
        {
            var database = new ApplicationDb(new StaticPaths(root));
            await database.MigrateAsync();
            var inFlight = new LocalApiInFlightModes();
            var processor = new HoldingPostProcessor();
            var adapter = new LinuxLocalApiPostProcessor(processor, new ModeRepository(database), inFlight);
            string? Message() => LinuxModelInUse.Message(Gemma, [], inFlight.Current, root, key => key);

            foreach (var end in (Action<TaskCompletionSource<PortablePostProcessingResult>>[])
                [
                    run => run.SetResult(PortablePostProcessingResult.Applied("done", "Local LLM", Gemma.Id, "local_llm")),
                    run => run.SetResult(PortablePostProcessingResult.Skipped("raw")),
                    run => run.SetCanceled(),
                ])
            {
                processor.Run = new();
                var call = adapter.ProcessAsync(
                    new PostProcessRequest("raw", null, null, null, "localLLM", Gemma.Id), CancellationToken.None).AsTask();
                await processor.Started.WaitAsync(TimeSpan.FromSeconds(10));
                if (Message() != "linux.models.delete.inUse.localApi")
                    throw new InvalidOperationException("a running /post-process request does not hold its model");
                end(processor.Run);
                try { _ = await call; } catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { }
                if (Message() is not null)
                    throw new InvalidOperationException("a finished /post-process request still holds its model");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class HoldingPostProcessor : ITranscriptionPostProcessor
    {
        public SemaphoreSlim Started { get; } = new(0);
        public TaskCompletionSource<PortablePostProcessingResult> Run { get; set; } = new();

        public Task<PortablePostProcessingResult> ProcessAsync(
            string transcript, Mode mode, CancellationToken cancellationToken = default)
        {
            Started.Release();
            return Run.Task;
        }
    }
}
