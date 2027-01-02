using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HyperWhisper.Linux;

// The probe's scratch session has no keyring, so the real app keeps keys in a file. This opens the
// real MainWindow over the real credential store, saves a key from the API keys window and from the
// provider-key dialog, and reads the question, the answers' effect on the disk, and the page's line.
static class KeyFileConsentRenderTests
{
    public const string ProbeArgument = "--probe-key-file-consent";

    public static async Task RunAsync()
    {
        await XvfbProbe.RunAsync(ProbeArgument, "the key file question", "en", "1280x900");
        await XvfbProbe.RunAsync(ProbeArgument, "the key file question", "de", "1280x900");
    }

    public static int RunProbe() => MainWindowProbe.Run(async context =>
    {
        var keys = Path.Combine(context.Services.Paths.ConfigDirectory, "credentials");
        int Stored() => Directory.Exists(keys) ? Directory.GetFiles(keys).Length : 0;
        var text = ((App)Application.Current!).Localization;

        var page = new CredentialsWindow(context.Shell.Credentials!);
        _ = page.ShowDialog(context.Window);
        await MainWindowProbeContext.Settle();
        context.Expect("the page says keys are in a file", Named<TextBlock>(page, "CredentialFileNotice").IsEffectivelyVisible, true);
        context.Expect("the save button", string.Join("|", Named<Button>(page, "CredentialSaveButton").GetVisualDescendants()
            .OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).Select(block => block.Text)), text["common.save"]);
        Named<TextBox>(page, "CredentialSecretInput").Text = "made-up-key";

        // Esc, Enter and the focused button all mean "do not save".
        foreach (var refuse in new Action<ConfirmWindow>[]
        {
            question => Press(question, Key.Escape), question => Press(question, Key.Enter), question => Click(question, "ConfirmNoButton"),
        })
        {
            Click(page, "CredentialSaveButton");
            await MainWindowProbeContext.Settle();
            var question = Question(page);
            var body = Named<TextBlock>(question, "ConfirmMessage");
            context.Expect("the question", body.Text, string.Join("\n\n", text["linux.keyStorage.noKeyring"],
                text["linux.keyStorage.file"], text["linux.keyStorage.install"]));
            context.Expect("the question fits its window", body.Bounds.Height > 0
                && Named<Button>(question, "ConfirmNoButton").TranslatePoint(default, question)!.Value.Y < question.ClientSize.Height, true);
            context.Expect("do not save has the focus", Named<Button>(question, "ConfirmNoButton").IsFocused, true);
            context.Expect("the buttons", $"{Named<Button>(question, "ConfirmNoButton").Content}|{Named<Button>(question, "ConfirmYesButton").Content}",
                $"{text["linux.keyStorage.doNotSave"]}|{text["linux.keyStorage.keepInFile"]}");
            refuse(question);
            await MainWindowProbeContext.Settle();
            context.Expect("files after a no", Stored(), 0);
            context.Expect("the typed key after a no", Named<TextBox>(page, "CredentialSecretInput").Text, "made-up-key");
            context.Expect("the message after a no", Named<TextBlock>(page, "CredentialStatus").Text,
                text["linux.uiStatus.credential.file_consent_required"]);
        }
        page.Close();
        context.Shell.Credentials!.Secret = string.Empty;

        // The provider-key dialog keeps its own field after a no, and closes after a yes.
        var provider = new ProviderApiKeyWindow(context.Shell.Credentials, "GroqApiKey", "Groq", string.Empty);
        _ = provider.ShowDialog(context.Window);
        await MainWindowProbeContext.Settle();
        Named<TextBox>(provider, "ProviderKeyInput").Text = "made-up-key";
        Click(provider, "ProviderKeySaveButton");
        await MainWindowProbeContext.Settle();
        Click(Question(provider), "ConfirmNoButton");
        await MainWindowProbeContext.Settle();
        context.Expect("the dialog after a no", $"{provider.IsVisible}|{Named<TextBox>(provider, "ProviderKeyInput").Text}|{Stored()}", "True|made-up-key|0");
        Click(provider, "ProviderKeySaveButton");
        await MainWindowProbeContext.Settle();
        Click(Question(provider), "ConfirmYesButton");
        await MainWindowProbeContext.Settle();
        context.Expect("the dialog after a yes", $"{provider.IsVisible}|{Stored()}", "False|1");
        context.Expect("the message after a yes", context.Shell.Credentials.Status.Message, text["linux.uiStatus.credentials.saved_file"]);

        // Remembered: the next key is saved without a question.
        context.Shell.Credentials.SelectAccount("OpenAIApiKey");
        context.Shell.Credentials.Secret = "made-up-key-2";
        await context.Shell.Credentials.SaveAsync();
        context.Expect("files after the next key", Stored(), 2);
    });

    private static ConfirmWindow Question(Window over) =>
        over.OwnedWindows.OfType<ConfirmWindow>().SingleOrDefault()
        ?? throw new InvalidOperationException($"no question over {over.GetType().Name}");

    private static void Press(Window window, Key key) =>
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    private static void Click(Window window, string name)
    {
        var button = Named<Button>(window, name);
        if (button.Command is { } command) command.Execute(null);
        else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? throw new InvalidOperationException($"{window.GetType().Name} shows no {name}");
}
