using System.Net;
using System.Text;
using HyperWhisper.CloudPostProcessing;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.LocalApi;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.SharedCore;
using HyperWhisper.TranscriptionRouting;
using Microsoft.Data.Sqlite;

// The Linux routers end to end: the workflow's recording id reaches both HyperWhisper Cloud
// requests of one recording, and no other request. A stub handler answers every call.
static class RecordingIdCleanUpTests
{
    private const string Header = "X-HyperWhisper-Recording-Id";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hyperwhisper-recording-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var database = new ApplicationDb(new StaticPaths(root));
            await database.MigrateAsync();
            var settings = new PortableSettingsService(new MissingPrivateFiles(), Path.Combine(root, "settings.json"));
            var history = new HistoryRepository(database);
            var audio = Path.Combine(root, "recording.wav");
            await File.WriteAllBytesAsync(audio, [1, 2, 3, 4]);
            var cloud = new CloudStub();
            using var cleanUp = new LinuxPostProcessingRouter(
                new LinuxLocalPostProcessor(root, settings, database),
                new CloudPostProcessingService(new Credentials(), new HttpClient(cloud)),
                settings,
                database);
            using var transcriber = new ModeAwareTranscriptionRouter(
                new NoLocalEngine(), new NoLocalEngine(),
                new SharedCoreBatchCloudClient(new CloudTranscriptionService(cloud, new Credentials(), () => true)));
            using var workflow = new TranscriptionWorkflow(
                new StatusTestRecorder(root), new StatusTestDevices(), transcriber, history, cleanUp);

            var mode = CloudMode("hyperwhispercloud");
            var result = await workflow.TranscribeFileAsync(audio, new(SelectedMode: mode));
            Check(result.IsSuccess && result.PostProcessedText == "Hello Ray", $"the cloud run failed: {result.Failure?.Message}");
            Check(cloud.Sends.Select(send => send.Path).SequenceEqual(["/transcribe", "/post-process"]),
                $"unexpected requests: {string.Join(",", cloud.Sends)}");
            Check(cloud.Sends[0].Id is not null && cloud.Sends[0].Id == cloud.Sends[1].Id,
                "the transcription and its clean-up sent different ids");
            Check((await history.ListAsync()).Single().RecordingId is null, "the saved text did not retire the id");

            // An own-key clean-up of a Cloud transcription carries nothing.
            cloud.Sends.Clear();
            await workflow.TranscribeFileAsync(audio, new(SelectedMode: CloudMode("openai")));
            Check(cloud.Sends.Count == 2 && cloud.Sends[0].Id is not null && cloud.Sends[1] is { Host: "api.openai.com", Id: null },
                $"an own-key clean-up carried the id: {string.Join(",", cloud.Sends)}");

            // Text with no recording: the Local API /post-process route.
            var modes = new ModeRepository(database);
            await modes.UpsertAsync(mode);
            cloud.Sends.Clear();
            await new LinuxLocalApiPostProcessor(cleanUp, modes).ProcessAsync(
                new PostProcessRequest("raw words", mode.Id.ToString("D"), null, null, null, null), CancellationToken.None);
            Check(cloud.Sends.Single() is { Path: "/post-process", Id: null }, "a clean-up with no recording carried an id");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static Mode CloudMode(string cleanUp) => new()
    {
        Id = Guid.NewGuid(), Name = $"Cloud {cleanUp}", Language = "en", ProviderType = "cloud", CloudProvider = "hyperwhisper",
        PostProcessingMode = 1, PostProcessingProvider = cleanUp,
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CloudStub : HttpMessageHandler
    {
        public List<(string Host, string Path, string? Id)> Sends { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Sends.Add((uri.Host, uri.AbsolutePath, request.Headers.TryGetValues(Header, out var values) ? values.Single() : null));
            var body = uri.AbsolutePath switch
            {
                "/transcribe" => "{\"text\":\"raw words\"}",
                "/post-process" => "{\"corrected\":\"Hello Ray\"}",
                _ => "{\"choices\":[{\"message\":{\"content\":\"<<CLEANED>>Hello Ray<<END>>\"},\"finish_reason\":\"stop\"}]}",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Credentials : IPostProcessingCredentialSource, ICloudCredentialSource
    {
        public ValueTask<PostProcessingCredential?> GetCredentialAsync(
            CloudPostProcessingProvider provider, Guid? customEndpointId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PostProcessingCredential?>(new(ApiKey: "unused", LicenseKey: "unused-licence"));

        public ValueTask<CloudCredential?> GetCredentialAsync(CloudTranscriptionProvider provider, CancellationToken cancellationToken) =>
            ValueTask.FromResult<CloudCredential?>(new("unused", "unused-licence", "unused-device"));
    }

    private sealed class NoLocalEngine : IRecordedAudioTranscriber
    {
        public TranscriptionBackendCapability Capability { get; } = new(true, "Local");
        public Task<PortableTranscriptionResult> TranscribeAsync(string audioPath, string? language, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A cloud mode ran the local engine.");
    }
}
