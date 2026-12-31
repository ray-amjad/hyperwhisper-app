using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Linux;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication.Persistence;

static class EndpointWindowTests
{
    public const string ProbeArgument = "--probe-endpoint-window";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "endpoint Save and Test Connection", "en", "1280x800");

    public static int RunProbe()
    {
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var exit = 1;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await CheckAsync("EndpointTabLmStudio", "/v1");
                await CheckAsync("EndpointTabLmStudio", "/v1/chat/completions");
                await CheckAsync("EndpointTabOllama", "");
                await CheckAsync("EndpointTabOllama", "/chat/completions");
                await CheckAsync("EndpointTabCustom", "/v1");
                await CheckAsync("EndpointTabCustom", "/v1/chat/completions");
                CheckReopenedPreset();
                await ModelsAreListedAsync();
                exit = 0;
            }
            catch (Exception exception) { Console.Error.WriteLine(exception); }
            finally { done.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(done.Token);
        return exit;
    }

    private static void CheckReopenedPreset()
    {
        var existing = new PortableCustomPostProcessingEndpoint(Guid.NewGuid(), "LMStudio",
            "http://localhost:1234/v1/chat/completions", "local-model");
        var window = new CustomEndpointWindow(existing, PlatformResult<string?>.Success(null),
            (_, _, _, _, _) => Task.FromResult<string?>(null));
        window.Show();
        try
        {
            var url = window.FindControl<TextBox>("EndpointUrlInput")!;
            window.FindControl<RadioButton>("EndpointTabOllama")!.IsChecked = true;
            if (url.Text != "http://localhost:11434" || window.FindControl<TextBox>("EndpointNameInput")!.Text != "Ollama")
                throw new InvalidOperationException("The reopened LMStudio address survived the switch to Ollama.");
            url.Text = "http://localhost:9000/v1/chat/completions";
            window.FindControl<RadioButton>("EndpointTabLmStudio")!.IsChecked = true;
            if (url.Text != "http://localhost:9000/v1/chat/completions")
                throw new InvalidOperationException("Switching presets replaced a user-entered address.");
        }
        finally { window.Close(); }
    }

    /// <summary>The Ollama tab asks the address in the form and offers what it answers; a dead one leaves the text box.</summary>
    private static async Task ModelsAreListedAsync()
    {
        foreach (var (url, ollama, expected) in new[]
        {
            ("http://h:1", true, "http://h:1/api/tags"), ("http://h:1/v1/chat/completions", true, "http://h:1/api/tags"),
            ("http://h:1/v1", false, "http://h:1/v1/models"), ("http://h:1/v1/chat/completions?a=b", false, "http://h:1/v1/models?a=b"),
        })
            if (CustomEndpointWindow.ModelListUrl(url, ollama) is var asked && asked != expected)
                throw new InvalidOperationException($"{url} lists models from {asked}, not {expected}.");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://{listener.LocalEndpoint}";
        var window = new CustomEndpointWindow((_, _, _, _, _) => Task.FromResult<string?>(null));
        window.Show();
        try
        {
            var picker = window.FindControl<ComboBox>("EndpointModelPicker")!;
            var model = window.FindControl<TextBox>("EndpointModelInput")!;
            var refresh = window.FindControl<Button>("EndpointModelsRefresh")!;
            var status = window.FindControl<TextBlock>("EndpointModelsStatus")!;
            if (refresh.IsVisible) throw new InvalidOperationException("The Custom tab offers to list models.");
            window.FindControl<TextBox>("EndpointUrlInput")!.Text = origin;

            // Opening the tab asks at once.
            var request = await AnswerAsync(() => window.FindControl<RadioButton>("EndpointTabOllama")!.IsChecked = true,
                """{"models":[{"name":"first:1b"},{"name":"second:2b"}]}""");
            if (!request.StartsWith("GET /api/tags ", StringComparison.Ordinal)) throw new InvalidOperationException("Ollama was asked for " + request);
            await UntilAsync(() => picker.IsVisible, "the models are not offered");
            if (!refresh.IsVisible || model.IsVisible || status.IsVisible || model.Text != "first:1b" || picker.SelectedItem as string != "first:1b")
                throw new InvalidOperationException($"The first model was not picked ({model.Text}, {picker.SelectedItem}).");
            await UntilAsync(() => ScrollBarLeft() is { } left && Right(refresh) <= left && Right(picker) <= left, "the scroll bar covers the model buttons");
            picker.SelectedItem = "second:2b";
            if (model.Text != "second:2b") throw new InvalidOperationException("The picked model did not reach the form.");

            // The picked model is gone from the server: it stays picked.
            await AnswerAsync(() => refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), """{"models":[{"name":"first:1b"}]}""");
            await UntilAsync(() => picker.IsVisible, "the second list is not shown");
            if (model.Text != "second:2b" || picker.SelectedItem as string != "second:2b" || picker.ItemCount != 2)
                throw new InvalidOperationException("A model the server lacks was replaced without a word.");

            listener.Stop();
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => status.Text?.Contains("Ollama", StringComparison.Ordinal) == true, "a server that is off is not named");
            if (!model.IsVisible || picker.IsVisible) throw new InvalidOperationException("The model cannot be typed while the server is off.");
        }
        finally { window.Close(); }

        double Right(Control control) => control.TranslatePoint(new(control.Bounds.Width, 0), window)?.X ?? double.MaxValue;
        double? ScrollBarLeft()
        {
            // The text boxes have scroll bars of their own.
            var form = window.FindControl<ScrollViewer>("EndpointForm")!;
            var bar = form.GetVisualDescendants().OfType<ScrollBar>().Single(item => item.TemplatedParent == form && item.Orientation == Orientation.Vertical);
            return bar is { IsVisible: true, Bounds.Width: > 0 } ? bar.TranslatePoint(default, window)?.X : null;
        }

        async Task<string> AnswerAsync(Action ask, string json)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ask();
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            return await ReplyAsync(client, 200, json, timeout.Token);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string failure)
    {
        for (var tries = 0; !condition(); tries++)
        {
            if (tries == 500) throw new InvalidOperationException(failure);
            await Task.Delay(10);
        }
    }

    /// <summary>Reads one request, answers it with JSON and closes. Returns the request line and the body.</summary>
    private static async Task<string> ReplyAsync(TcpClient client, int status, string json, CancellationToken token)
    {
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        var request = await reader.ReadLineAsync(token) ?? string.Empty;
        var length = 0;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[15..]);
        var body = new char[length];
        if (length > 0) await reader.ReadBlockAsync(body, token);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), token);
        await stream.WriteAsync(bytes, token);
        return request + "\n" + new string(body);
    }

    private static async Task CheckAsync(string tab, string path)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://{listener.LocalEndpoint}";
        string? saved = null;
        bool? verdict = null;
        var window = new CustomEndpointWindow((_, url, _, _, tested) =>
        {
            saved = url;
            verdict = tested;
            return Task.FromResult<string?>(null);
        });
        window.Show();
        window.FindControl<RadioButton>(tab)!.IsChecked = true;
        if (tab == "EndpointTabCustom") window.FindControl<TextBox>("EndpointNameInput")!.Text = "Custom";
        window.FindControl<TextBox>("EndpointUrlInput")!.Text = origin + path;
        window.FindControl<TextBox>("EndpointModelInput")!.Text = "local-model";

        var test = window.FindControl<Button>("EndpointTestButton")!;
        test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        var request = await ReplyAsync(client, 200, """{"choices":[{"message":{"content":"Hello there"}}]}""", timeout.Token);
        while (!test.IsEnabled) await Task.Delay(10, timeout.Token);
        if (!request.StartsWith("POST /v1/chat/completions ", StringComparison.Ordinal) || !request.Contains("\"local-model\"", StringComparison.Ordinal)
            || window.FindControl<TextBlock>("EndpointTestResultText")!.Text != "Hello there"
            || !window.FindControl<TextBlock>("EndpointTestSuccess")!.IsVisible)
            throw new InvalidOperationException($"{tab} {path} probe failed or requested the wrong route: {request}");

        var form = window.FindControl<ScrollViewer>("EndpointForm")!;
        var result = window.FindControl<Border>("EndpointTestResultPanel")!;
        await UntilAsync(() => result.Bounds.Height > 0 && result.TranslatePoint(new(0, result.Bounds.Height), form)?.Y <= form.Bounds.Height + 1,
            "the test's answer is below the edge of the window");

        window.FindControl<Button>("EndpointSaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (saved != origin + "/v1/chat/completions")
            throw new InvalidOperationException($"{tab} {path} saved the wrong route: {saved}");
        if (verdict != true) throw new InvalidOperationException($"{tab} {path} did not store the test result.");
        // A changed model was not tested.
        window.FindControl<TextBox>("EndpointModelInput")!.Text = "another-model";
        if (window.FindControl<TextBlock>("EndpointTestSuccess")!.IsVisible)
            throw new InvalidOperationException("The result stays on screen after the model changed.");
        window.FindControl<Button>("EndpointSaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (verdict is not null) throw new InvalidOperationException("An untested model was stored as tested.");
    }
}
