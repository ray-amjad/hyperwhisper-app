using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperWhisper.Data.Entities;
using HyperWhisper.Linux;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.PortableApplication.ViewModels;

// After a HyperWhisper Cloud fallback the History detail names both providers in one long badge. It
// was drawn on one line and cut at the pane edge, losing the part that says who failed. This renders
// the real window and checks that the whole text is inside the pane.
static class HistoryFallbackProviderRenderTests
{
    public const string ProbeArgument = "--probe-history-fallback-provider";
    private const string Provider = "HyperWhisper Cloud · deepgram/nova-3-general (fallback from elevenlabs/scribe_v2_medical)";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the History fallback provider probe", "en", "1440x900");

    public static int RunProbe()
    {
        try
        {
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var services = new LinuxDesktopServices();
            Directory.CreateDirectory(services.Paths.ConfigDirectory);
            File.WriteAllText(Path.Combine(services.Paths.ConfigDirectory, "settings.json"),
                """{"selectedModeId":"00000000-0000-0000-0000-000000000001","onboarding.skipped":true,"onboarding.completed":true}""");
            var window = new MainWindow(services);
            var exit = 2;
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    window.Show();
                    await (Task)typeof(MainWindow).GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null)!;
                    exit = await RunAsync(window, services) ? 0 : 1;
                }
                catch (Exception exception) { Console.Error.WriteLine(exception); }
                finally { done.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            return exit;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 2; }
    }

    private static async Task<bool> RunAsync(MainWindow window, LinuxDesktopServices services)
    {
        var shell = (ApplicationShellViewModel)window.DataContext!;
        var history = new HistoryRepository(new ApplicationDb(services.Paths), services.Paths);
        await history.AddAsync(new Transcript
        {
            Text = "seeded", Status = TranscriptStatus.Completed, Date = DateTime.UtcNow, TranscriptionProvider = Provider,
        });
        shell.Navigate("history");
        TextBlock? text = null;
        for (var waited = 0; waited < 20_000 && text is not { Text: Provider, IsEffectivelyVisible: true }; waited += 200)
        {
            await Task.Delay(200);
            text = window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.Name == "HistoryDetailProviderText");
        }
        await Task.Delay(500);
        var pane = text?.GetVisualAncestors().OfType<WrapPanel>().FirstOrDefault();
        if (text is not { Text: Provider } || pane is null)
        {
            Console.Error.WriteLine($"FAIL the provider badge is not on screen: \"{text?.Text}\"");
            return false;
        }
        var right = text.TranslatePoint(new Point(text.Bounds.Width, 0), pane)!.Value.X;
        var lineWidth = text.TextLayout.TextLines.Max(line => line.Width);
        Console.WriteLine($"provider badge: {text.TextLayout.TextLines.Count} lines, widest {lineWidth:0} px, right edge {right:0} of {pane.Bounds.Width:0} px");
        if (right <= pane.Bounds.Width && lineWidth <= text.Bounds.Width + 1) return true;
        Console.Error.WriteLine("FAIL the provider badge is cut at the pane edge");
        return false;
    }
}
