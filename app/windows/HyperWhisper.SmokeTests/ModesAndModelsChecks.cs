// The app's side of the rules HyperWhisper.ModesAndModels.Tests covers on their own.

using System.Net;
using System.Net.Http;
using HyperWhisper.Data.Entities;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Views.Windows;

namespace HyperWhisper.SmokeTests;

internal static class ModesAndModelsChecks
{
    public static void RunAll(Action<string, Action> run)
    {
        run("new mode: the editor opens on the installed local model, clean-up off", () =>
        {
            var mode = new Mode();
            ModeEditorWindow.ApplyNewModeSeed(mode, new NewModeSeed(
                new InstalledSpeechModel("whisper", "tiny.en", EnglishOnly: true), "en", CleanUp: false));
            Assert(mode.ProviderType == "local", $"provider type {mode.ProviderType}");
            Assert(mode.LocalEngine == "whisper", $"engine {mode.LocalEngine}");
            Assert(mode.Language == "en", $"language {mode.Language}");
            Assert(mode.PostProcessingMode == 0, "clean-up is on");
        });

        run("clean-up key health: a repeated verdict replaces Checking, and a new key starts untested", () =>
        {
            var vault = new Program.InMemoryCredentialBackend();
            vault.Write("anthropic", "anthropic", "placeholder");
            using var health = new CloudProviderHealthService(
                () => DateTime.UtcNow, new HttpClient(new Refuse()), new ApiKeyService(vault));
            const PostProcessingProvider provider = PostProcessingProvider.Anthropic;
            health.RefreshAsync(provider, force: true).GetAwaiter().GetResult();

            var seen = new List<ProviderHealth>();
            health.PostProcessingProviderStatusChanged += (_, p) => seen.Add(health.GetStatus(p));
            health.RefreshAsync(provider, force: true).GetAwaiter().GetResult();
            Assert(seen.SequenceEqual([ProviderHealth.Checking, ProviderHealth.Unauthorized]), string.Join(", ", seen));

            health.RegisterApiKeyChange(provider, "replacement");
            Assert(health.GetStatus(provider) == ProviderHealth.Unknown, "the new key inherited the old verdict");
        });

        run("clean-up key slots: Mistral and Grok are shared with speech, Deepgram is not", () =>
        {
            PostProcessingProvider Sharing(TranscriptionApiKeyType type) =>
                PostProcessingProviderExtensions.GetApiKeyProviderSharing(type.GetSettingName());
            Assert(Sharing(TranscriptionApiKeyType.Mistral) == PostProcessingProvider.Mistral, "Mistral");
            Assert(Sharing(TranscriptionApiKeyType.Grok) == PostProcessingProvider.Grok, "Grok");
            Assert(Sharing(TranscriptionApiKeyType.Deepgram) == PostProcessingProvider.None, "Deepgram");
        });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Refuse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }
}
