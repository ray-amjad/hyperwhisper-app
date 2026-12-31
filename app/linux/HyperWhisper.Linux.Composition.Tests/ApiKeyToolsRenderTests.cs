using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.ViewModels;

// The eye and Test Connection beside an API key field, in the two windows that have one: the small
// window for one provider, and the key list, which also shows what is known about each key.
static class ApiKeyToolsRenderTests
{
    public const string ProbeArgument = "--probe-api-key-tools";

    public static Task RunAsync() => XvfbProbe.RunAsync(ProbeArgument, "the API key tools probe", "en", "1280x900");

    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var failures = new List<string>();
            var asked = new List<string>();
            var answer = new TaskCompletionSource<ReadinessState>();
            var credentials = new CredentialManagementViewModel(new OneKeyStore())
            {
                KeyTester = (account, key, _) => { asked.Add($"{account}:{key ?? "<saved>"}"); return answer.Task; },
            };
            credentials.ApplyKeyState("GroqApiKey", ReadinessState.Unauthorized);
            void Expect<T>(string label, T actual, T expected)
            {
                Console.WriteLine($"{label}: {actual}");
                if (!EqualityComparer<T>.Default.Equals(actual, expected)) failures.Add($"{label} is {actual}, expected {expected}");
            }

            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    foreach (var (window, field) in new (Window, string)[]
                    {
                        (new ProviderApiKeyWindow(credentials, "OpenAIApiKey", "OpenAI", string.Empty), "ProviderKeyInput"),
                        (new CredentialsWindow(credentials), "CredentialSecretInput"),
                    })
                    {
                        asked.Clear();
                        answer = new();
                        credentials.SelectAccount("OpenAIApiKey");
                        window.Show();
                        await Settle();
                        var name = window.GetType().Name;
                        var input = Named<TextBox>(window, field);
                        var eye = Named<Button>(window, "KeyRevealButton");
                        var test = Named<Button>(window, "KeyTestButton");
                        var result = Named<TextBlock>(window, "KeyTestResult");
                        void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                        Expect($"{name} test without a key", test.IsEnabled, false);
                        input.Text = "typed";
                        await Settle();
                        Expect($"{name} hidden at first", input.RevealPassword, false);
                        Press(eye);
                        Expect($"{name} shown", input.RevealPassword, true);
                        Expect($"{name} eye while shown", ToolTip.GetTip(eye) as string, "Hide");
                        // What the field does when it loses the focus.
                        input.RevealPassword = false;
                        Expect($"{name} eye while hidden", ToolTip.GetTip(eye) as string, "Show");
                        Press(eye);
                        Press(eye);
                        Expect($"{name} hidden again", input.RevealPassword, false);

                        Press(test);
                        await Settle();
                        Expect($"{name} asked", string.Join(",", asked), "OpenAIApiKey:typed");
                        Expect($"{name} while asking", (test.Content as string, test.IsEnabled), ("Testing…", false));
                        // The answer comes after the key was changed: it is about the old one.
                        input.Text = "typed again";
                        answer.SetResult(ReadinessState.Healthy);
                        await Settle();
                        Expect($"{name} old answer shown", result.IsVisible, false);

                        answer = new();
                        answer.SetResult(ReadinessState.Unauthorized);
                        Press(test);
                        await Settle();
                        Expect($"{name} refused", (result.IsVisible, result.Text),
                            (true, "Provider rejected this key. Double-check it's still valid."));
                        answer = new();
                        answer.SetResult(ReadinessState.Healthy);
                        Press(test);
                        await Settle();
                        Expect($"{name} accepted", (result.IsVisible, result.Text), (true, "Connected"));

                        if (window is CredentialsWindow)
                        {
                            var badges = window.GetVisualDescendants().OfType<TextBlock>()
                                .Where(block => block.Name == "CredentialBadge").Select(block => block.Text).ToArray();
                            Expect("badges", badges.Length, credentials.Items.Count);
                            Expect("the refused key", badges.Count(text => text == "Invalid key"), 1);
                            Expect("keys that are not there", badges.Count(text => text == "Not set"), badges.Length - 1);
                            credentials.SelectAccount("GroqApiKey");
                            await Settle();
                            asked.Clear();
                            Press(test);
                            await Settle();
                            Expect("nothing typed", string.Join(",", asked), "GroqApiKey:<saved>");
                            credentials.SelectAccount("MetaApiKey");
                            await Settle();
                            Expect("Meta can be tested", test.IsVisible, false);
                        }
                        window.Close();
                    }
                    exit = failures.Count == 0 ? 0 : 1;
                }
                catch (Exception exception) { Console.Error.WriteLine(exception); exit = 2; }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            foreach (var failure in failures) Console.Error.WriteLine($"FAIL {failure}");
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"{window.GetType().Name} shows no {name}");

    private static async Task Settle()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(150);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private sealed class OneKeyStore : ICredentialStore
    {
        public PlatformResult<byte[]?> Read(string resource, string account) =>
            PlatformResult<byte[]?>.Success(account == "GroqApiKey" ? [1] : null);
        public PlatformResult Write(string resource, string account, ReadOnlySpan<byte> value) => PlatformResult.Success();
        public PlatformResult Delete(string resource, string account) => PlatformResult.Success();
    }
}
