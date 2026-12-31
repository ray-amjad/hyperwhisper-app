using HyperWhisper.Data.Entities;
using HyperWhisper.ModelManagement;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.TranscriptionRouting;

/// <summary>A damaged Parakeet model, an idle daemon that is stopped, and the early Cloud connection.</summary>
static class ModelResidencyTests
{
    private const string Ready = "{\"status\":\"ready\",\"provider\":\"cpu\"}\n{\"text\":\"words\"}\n";

    public static async Task RunAsync(string root)
    {
        await DamagedModelIsNamedAsync(root);
        await IdleDaemonIsStoppedAsync(root);
        await OnlyCloudModesWarmUpAsync();
    }

    private static async Task DamagedModelIsNamedAsync(string root)
    {
        var (executable, models, model, audio) = await InstallAsync(root, "damaged");
        var mode = new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" };

        async Task<bool> StartAsync(string stdout, string stderr)
        {
            using var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable),
                new RecordingLauncher(new FakeProcess(stdout, stderr: stderr)), models);
            return (await service.TranscribeAsync(audio, new TranscriptionWorkflowRequest(SelectedMode: mode))).IsSuccess;
        }

        Check(!await StartAsync("", "error while loading shared libraries: libonnxruntime.so: cannot open shared object file\n")
            && !LocalModelHealth.IsBroken(model), "a missing library was blamed on the model");
        Check(!await StartAsync("", $"Load model from {model}/encoder.int8.onnx failed:Protobuf parsing failed.\n")
            && LocalModelHealth.IsBroken(model), "a damaged model file was not marked");
        Check(await StartAsync(Ready, "") && !LocalModelHealth.IsBroken(model), "a model that works stayed marked as damaged");
    }

    private static async Task IdleDaemonIsStoppedAsync(string root)
    {
        var (executable, models, _, audio) = await InstallAsync(root, "idle");
        var launcher = new CountingLauncher(() => new FakeProcess(Ready));
        using var service = new ParakeetDaemonTranscriber(new StaticRuntime(executable), launcher, models);
        var request = new TranscriptionWorkflowRequest(
            SelectedMode: new Mode { LocalEngine = "parakeet", LocalParakeetModel = "parakeet-v3" });
        Check(!await service.UnloadIfIdleAsync(TimeSpan.Zero), "a daemon that never ran was stopped");
        Check((await service.TranscribeAsync(audio, request)).IsSuccess, "the first dictation failed");
        Check(!await service.UnloadIfIdleAsync(TimeSpan.FromMinutes(10)), "a model that was just used was freed");
        Check(await service.UnloadIfIdleAsync(TimeSpan.Zero), "an idle model was not freed");
        Check((await service.TranscribeAsync(audio, request)).IsSuccess && launcher.Starts == 2,
            "the dictation after it did not start the daemon again");
    }

    private static async Task OnlyCloudModesWarmUpAsync()
    {
        var cloud = new RecordingCloud();
        using var router = new ModeAwareTranscriptionRouter(new FakeTranscriber("whisper"), new FakeTranscriber("parakeet"), cloud);
        foreach (var (type, provider) in new[]
        {
            ("local", "hyperwhisper"), ("cloud", "groq"), ("cloud", "deepgram"),
        })
            Check(!await router.WarmUpCloudAsync(new Mode { ProviderType = type, CloudProvider = provider }) && cloud.WarmUps.Count == 0,
                $"{type}/{provider} opened a connection to HyperWhisper Cloud");
        foreach (var provider in new[] { "hyperwhisper", null })
            Check(await router.WarmUpCloudAsync(new Mode { ProviderType = "cloud", CloudProvider = provider }, force: provider is null),
                $"the mode with provider '{provider}' did not warm up");
        Check(cloud.WarmUps.SequenceEqual([false, true]), "force did not reach the client");
    }

    private static async Task<(string Executable, string Models, string Model, string Audio)> InstallAsync(string root, string name)
    {
        var folder = Path.Combine(root, "residency-" + name);
        var models = Path.Combine(folder, "models");
        var model = Path.Combine(models, "Parakeet", "parakeet-v3");
        Directory.CreateDirectory(model);
        foreach (var file in new[] { "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt" })
            await File.WriteAllBytesAsync(Path.Combine(model, file), [1]);
        var executable = Path.Combine(folder, "parakeet-engine");
        await File.WriteAllBytesAsync(executable, [1]);
        var audio = Path.Combine(folder, "audio.wav");
        await File.WriteAllBytesAsync(audio, [1]);
        return (executable, models, model, audio);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
