using Avalonia.Threading;

namespace HyperWhisper.Linux.Overlay;

internal sealed class AvaloniaLinuxOverlayDispatcher : ILinuxOverlayDispatcher
{
    public void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}

internal static class LinuxRecordingOverlayFactory
{
    public static LinuxRecordingOverlayController Create(
        Func<string, string> text,
        Action? stop = null,
        Action? confirmCancel = null,
        Action? dismissCancel = null,
        LinuxRecordingOverlayActions? stayActions = null)
    {
        var viewModel = new LinuxRecordingOverlayViewModel();
        var window = new LinuxRecordingOverlayWindow(viewModel, new JsonLinuxOverlayPlacementStore());
        if (stop is not null) window.StopRequested += (_, _) => stop();
        if (confirmCancel is not null) window.ConfirmCancelRequested += (_, _) => confirmCancel();
        if (dismissCancel is not null) window.DismissCancelRequested += (_, _) => dismissCancel();
        var controller = new LinuxRecordingOverlayController(viewModel, new AvaloniaLinuxOverlayDispatcher(), window, text);
        window.CloseRequested += (_, _) => { controller.Hide(); stayActions?.Close(); };
        if (stayActions is not null)
        {
            window.CopyRequested += (_, _) => stayActions.Copy();
            window.RetryRequested += (_, _) => stayActions.Retry();
        }
        return controller;
    }
}
