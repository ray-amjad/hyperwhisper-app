// The app's side of the rules HyperWhisper.ModesAndModels.Tests covers on their own.

using System.IO;
using System.Net;
using System.Net.Http;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Views.Pages.Settings;
using HyperWhisper.Views.Windows;

namespace HyperWhisper.SmokeTests;

internal static class ModesAndModelsChecks
{
    public static void RunAll(Action<string, Action> run, Func<System.Windows.Application> ensureApplication)
    {
        run("signed out: the account page links to the portal for a lost key", () =>
        {
            ensureApplication();
            var button = new CloudAccountSettingsPage().RecoverKeyButton;
            Assert(button.Content as string == Loc.S("settings.license.recovery.button"), $"the button says {button.Content}");
            for (System.Windows.DependencyObject? at = button; at != null; at = System.Windows.LogicalTreeHelper.GetParent(at))
                if (at is System.Windows.FrameworkElement { Name: "UnlicensedView" }) return;
            Assert(false, "the button is not on the signed-out view");
        });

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

        run("HTTP 415: a routed upload is sent once more as a 16 kHz mono WAV", () => WithStereoWav(audio =>
        {
            var handler = new RefuseFormatOnce();
            using var client = new HttpClient(handler);
            // Off this thread: an earlier check left WPF's context on it, and waiting here would block the reply.
            var text = Task.Run(() => HyperWhisperRoutedTranscriptionClient.TranscribeAsync(
                client, "azure-mai", "Routed test", audio, "en", null, CancellationToken.None,
                identity: ("key", true))).GetAwaiter().GetResult();
            Assert(text == "hello", $"got '{text}'");
            Assert(handler.Uploads.Count == 2, $"{handler.Uploads.Count} upload(s)");
            Assert(handler.Uploads[1].Type == "audio/wav" && handler.Uploads[1].Bytes != handler.Uploads[0].Bytes,
                $"the second upload was {handler.Uploads[1]}");
        }));

        run("restore: a mode names its on-device speech and clean-up models as the Model Library does", () =>
        {
            var mode = new Mode
            {
                ProviderType = "local", LocalEngine = "whisper", ModelType = "base",
                PostProcessingMode = 2, PostProcessingProvider = "local",
                LocalPostProcessingModel = LocalLlmModelInfo.GetDefault().Id,
            };
            Assert(RestoredModeDownloads.LibraryIds(mode)
                    .SequenceEqual(["whisper-base", $"local-llm-{LocalLlmModelInfo.GetDefault().Id}"]),
                string.Join(", ", RestoredModeDownloads.LibraryIds(mode)));

            mode.ProviderType = "cloud";
            mode.PostProcessingMode = 0;
            Assert(RestoredModeDownloads.LibraryIds(mode).Count == 0, "a cloud mode with no clean-up names a local model");
        });

        run("mode editor: clean-up on the user's own provider says where the text goes, Cloud does not", () =>
        {
            ensureApplication();
            foreach (var (provider, own) in new[] { ("anthropic", true), ("hyperwhispercloud", false) })
            {
                var window = new ModeEditorWindow(new Mode
                {
                    Name = "Check", ProviderType = "cloud", CloudProvider = "hyperwhisper",
                    PostProcessingMode = 1, PostProcessingProvider = provider,
                });
                window.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
                Assert(window.CleanUpPrivacyNote.Visibility
                       == (own ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed), provider);
                Assert(!own || window.CleanUpPrivacyText.Text.Contains("Anthropic"), window.CleanUpPrivacyText.Text);
                window.Close();
            }
        });

        run("mode editor: a mode whose own model is not here can still be saved, a switch to one cannot", () =>
        {
            ensureApplication();
            var service = new WhisperModelService();
            var missing = WhisperModelInfo.AllModels.Where(model => !service.IsModelDownloaded(model)).Take(2).ToList();
            if (missing.Count < 2 || !HyperWhisper.Utilities.PlatformHelper.SupportsWhisperTranscription) return;

            var window = new ModeEditorWindow(new Mode
            {
                Id = Guid.NewGuid(), Name = "Missing model check", ProviderType = "local", LocalEngine = "whisper",
                ModelType = missing[0].Type, Language = missing[0].IsEnglishOnly ? "en" : "auto", PostProcessingMode = 0,
            });
            window.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
            Assert(window.SaveModeButton.IsEnabled, "the mode's own missing model blocks Save");
            window.LocalModelCombo.SelectedItem = window.LocalModelCombo.Items
                .Cast<System.Windows.Controls.ComboBoxItem>()
                .Single(item => item.Tag as string == $"whisper:{missing[1].Type}");
            Assert(!window.SaveModeButton.IsEnabled, "a switch to another missing model can be saved");
            window.Close();
        });

        run("mode card: every preset the editor offers has a name on the card", () =>
        {
            var converter = new HyperWhisper.Converters.ModePresetDisplayConverter();
            foreach (var preset in Enum.GetValues<PresetType>())
            {
                var name = converter.Convert(preset.ToStringValue(), typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture) as string;
                Assert(!string.IsNullOrWhiteSpace(name) && !name!.Contains('.'), $"{preset}: {name}");
            }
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

    /// <summary>A 48 kHz stereo WAV, which is not the 16 kHz mono one the retry sends.</summary>
    private static void WithStereoWav(Action<string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), $"hw-415-{Guid.NewGuid():N}.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(48000, 16, 2)))
            writer.Write(new byte[96000], 0, 96000);
        try { check(path); }
        finally { File.Delete(path); }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class RefuseFormatOnce : HttpMessageHandler
    {
        public readonly List<(string? Type, long Bytes)> Uploads = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            Uploads.Add((request.Content.Headers.ContentType?.MediaType, body.Length));
            return Uploads.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.UnsupportedMediaType) { Content = new StringContent("{\"error\":\"unsupported audio format\"}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"text\":\"hello\"}") };
        }
    }

    private sealed class Refuse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }
}
