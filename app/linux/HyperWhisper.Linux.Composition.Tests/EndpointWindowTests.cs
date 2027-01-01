using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
            (_, _, _, _) => Task.FromResult<string?>(null));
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

    private static async Task CheckAsync(string tab, string path)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://{listener.LocalEndpoint}";
        string? saved = null;
        var window = new CustomEndpointWindow((_, url, _, _) =>
        {
            saved = url;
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
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        var request = await reader.ReadLineAsync(timeout.Token);
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
        while (!test.IsEnabled) await Task.Delay(10, timeout.Token);
        if (request?.StartsWith("GET /v1/models ", StringComparison.Ordinal) != true
            || !window.FindControl<TextBlock>("EndpointTestSuccess")!.IsVisible)
            throw new InvalidOperationException($"{tab} {path} probe failed or requested the wrong route: {request}");

        window.FindControl<Button>("EndpointSaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (saved != origin + "/v1/chat/completions")
            throw new InvalidOperationException($"{tab} {path} saved the wrong route: {saved}");
    }
}
