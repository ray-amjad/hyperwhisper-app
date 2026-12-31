using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HyperWhisper.Telemetry;
using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Platform.Desktop;

namespace HyperWhisper.Linux;

public partial class App : Application
{
    private LinuxDesktopServices? _platformServices;
    private readonly LinuxSentryService _telemetry = new();
    public AvaloniaLocalizationBridge Localization { get; } = new(
        AvaloniaLocalizationBridge.ResolveStartupCulture(
            Environment.GetEnvironmentVariable("HYPERWHISPER_UI_CULTURE")));

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["Localization"] = Localization;
        Resources["LocalizedFormatConverter"] = new LocalizedFormatConverter(Localization);
        Resources["CredentialBadgeConverter"] = new CredentialBadgeConverter(Localization);
        Resources["LocalTimeConverter"] = new LocalTimeConverter();
        Resources["ShortDurationConverter"] = new ShortDurationConverter();
        Resources["IconKeyConverter"] = new IconKeyConverter();
        Resources["ProviderLogoConverter"] = new ProviderLogoConverter();
        Resources["LanguageDisplayNameConverter"] = new LanguageDisplayNameConverter(Localization);
        Resources["OptionLabelConverter"] = new OptionLabelConverter(Localization);
        Resources["CloudPostProcessingLabelConverter"] = new CloudPostProcessingLabelConverter();
        Resources["PostProcessingModelLabelConverter"] = new PostProcessingModelLabelConverter();
        Resources["LocalModelLabelConverter"] = new LocalModelLabelConverter();
        Resources["CloudSttModelLabelConverter"] = new CloudSttModelLabelConverter();
        Resources["CloudVendorLabelConverter"] = new CloudVendorLabelConverter();
        Resources["CloudTierModelLabelConverter"] = new CloudTierModelLabelConverter();
        Resources["MaxRecordingDurationLabelConverter"] = new MaxRecordingDurationLabelConverter(Localization);
        Resources["ModeProviderLineConverter"] = new ModeProviderLineConverter(
            (OptionLabelConverter)Resources["OptionLabelConverter"]!);
        Resources["ProviderNeedsKeyConverter"] = new ProviderNeedsKeyConverter(
            Localization, (OptionLabelConverter)Resources["OptionLabelConverter"]!);
        Resources["PrivacyNoticeConverter"] = new PrivacyNoticeConverter(
            Localization, (OptionLabelConverter)Resources["OptionLabelConverter"]!);
        Resources["ModeKeyPromptConverter"] = new ModeKeyPromptConverter(
            Localization, (OptionLabelConverter)Resources["OptionLabelConverter"]!);
        Resources["StatusBarModelConverter"] = new StatusBarModelConverter();
        Resources["HistoryGroupHeaderConverter"] = new HistoryGroupHeaderConverter(Localization);
        Resources["TranscriptStatusConverter"] = new TranscriptStatusConverter();
        Resources["TranscriptFontConverter"] = new TranscriptFontConverter();
        Resources["VocabularySourceConverter"] = new VocabularySourceConverter(Localization);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            SubscribeUnhandledExceptions();
            _platformServices = new LinuxDesktopServices(_telemetry);
            // Kept from here on, so files another launch hands over while this one starts are safe.
            var openedFiles = new LinuxOpenedFileQueue(
                action => Dispatcher.UIThread.Post(action), TimeSpan.FromMilliseconds(250), Console.Error.WriteLine);
            openedFiles.Add(Program.OpenedFiles);
            if (!Program.IsSmokeTest) _platformServices.SingleInstance.FilesReceived = openedFiles.Add;
            var acquired = _platformServices.SingleInstance.TryAcquire();
            if (acquired.IsFailure)
            {
                Console.Error.WriteLine($"HyperWhisper single-instance startup failed: {acquired.Error!.Code}");
                _platformServices.Dispose();
                ShutdownFromMainLoop(desktop, 1);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var isInstance = acquired.Value;
            if (!isInstance && Program.OpenedFiles.Count > 0)
            {
                var delivery = _platformServices.SingleInstance.HandOver(Program.OpenedFiles);
                isInstance = delivery == OpenedFileDelivery.TookOver;
                if (!isInstance)
                {
                    _platformServices.Dispose();
                    if (delivery == OpenedFileDelivery.HandedOver) ShutdownFromMainLoop(desktop, 0);
                    else
                    {
                        // Or the toast, as the last window, would end the process with exit code 0.
                        desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                        LinuxOpenedFilesNotice.Show(Program.OpenedFiles, Localization, () => ShutdownFromMainLoop(desktop, 1));
                    }
                    base.OnFrameworkInitializationCompleted();
                    return;
                }
            }
            if (!isInstance)
            {
                // A smoke run that hands off renders nothing, so it must fail rather than exit 0.
                var exitCode = 0;
                if (Program.IsSmokeTest)
                {
                    Console.Error.WriteLine("HyperWhisper smoke test failed: another instance is already running.");
                    exitCode = 1;
                }
                else if (_platformServices.SingleInstance.SignalExistingInstance() is { IsFailure: true } signal)
                {
                    Console.Error.WriteLine($"HyperWhisper single-instance handoff failed: {signal.Error!.Code}");
                    exitCode = 1;
                }
                _platformServices.Dispose();
                ShutdownFromMainLoop(desktop, exitCode);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var window = new MainWindow(_platformServices);
            desktop.MainWindow = window;
            _platformServices.SingleInstance.ActivationRequested += (_, _) => Dispatcher.UIThread.Post(window.ShowFromTray);
            // A SIGTERM from a logout or a package upgrade runs the tray's Quit, so OnClosing restores
            // the sink and the mic (#1038). Disposed last, so its watchdog also covers this handler.
            var shutdownSignals = Program.IsSmokeTest ? null : LinuxShutdownSignals.Register(() => Dispatcher.UIThread.Post(window.Quit));
            if (!Program.IsSmokeTest) window.TranscribeOpenedFiles(openedFiles, () => shutdownSignals?.WasSignalled == true);
            desktop.Exit += (_, _) =>
            {
                UnsubscribeUnhandledExceptions();
                _platformServices.Dispose();
                _telemetry.Dispose();
                shutdownSignals?.Dispose();
            };

            if (Program.IsSmokeTest)
            {
                window.Opened += async (_, _) =>
                {
                    var exitCode = await window.RunSmokeTestAsync();
                    Console.Error.WriteLine($"Smoke result: {exitCode}");
                    ShutdownFromMainLoop(desktop, exitCode);
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    // OnFrameworkInitializationCompleted, and the first window Opened, can run before the
    // dispatcher enters its main loop. A synchronous Shutdown there makes MainLoop throw
    // "Dispatcher shut down" and the process aborts with SIGABRT (exit 134, #956) and loses the
    // exit code, so post the shutdown and let the loop run it.
    private static void ShutdownFromMainLoop(IClassicDesktopStyleApplicationLifetime desktop, int exitCode) =>
        Dispatcher.UIThread.Post(() => desktop.Shutdown(exitCode));

    private void SubscribeUnhandledExceptions()
    {
        Dispatcher.UIThread.UnhandledException += OnUiUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void UnsubscribeUnhandledExceptions()
    {
        Dispatcher.UIThread.UnhandledException -= OnUiUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }

    private void OnUiUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs args)
    {
        _platformServices?.TextLog.Write("Application", "Unhandled UI exception", args.Exception);
        _telemetry.Capture(args.Exception, "Unhandled UI exception");
    }

    private void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is not Exception exception) return;
        _platformServices?.TextLog.Write("Application", "Unhandled application exception", exception);
        _telemetry.Capture(exception, "Unhandled application exception", args.IsTerminating);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        _platformServices?.TextLog.Write("Application", "Unobserved task exception", args.Exception);
        _telemetry.Capture(args.Exception, "Unobserved task exception");
        args.SetObserved();
    }
}
