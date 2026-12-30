using Avalonia.Controls;
using Avalonia.VisualTree;
using HyperWhisper.Linux.Overlay;

// Issue #1272: a shell failure written twice toasted once, because UiStatus raises nothing for an
// equal write. Issue #1260: a failed Copy account key click toasted never. Each step dismisses the
// toast and fails the same way again.
static class ShellToastRepeatRenderTests
{
    public const string ProbeArgument = "--probe-shell-toast-repeat";

    public static Task RunAsync() =>
        XvfbProbe.RunAsync(ProbeArgument, "the #1272 and #1260 repeated toast probe", "en", "1440x900");

    public static int RunProbe() => MainWindowProbe.Run(async probe =>
    {
        // The three sites of #1272 are bare writes like this one.
        foreach (var (code, message) in new[]
                 { ("tray.action_failed", "The tray action failed."), ("models.navigation_unavailable", "That page is not available."),
                     ("interaction.close_cancel_failed", "The recording could not be cancelled.") })
            await Twice(code, message, () => probe.Shell.Status.Failure(code, message));

        // A page change right after the failure clears the status, not the toast.
        probe.Shell.Status.Failure("tray.action_failed", "Cleared at once.");
        probe.Shell.Status.Clear();
        await MainWindowProbeContext.Settle(600);
        var cleared = probe.Private<LinuxErrorToastWindow?>("_errorToast");
        probe.Expect("cleared at once: toast", cleared is { IsVisible: true } ? Message(cleared) : null, "Cleared at once.");
        cleared?.DismissImmediately();

        // An account key in memory and no clipboard tool on the PATH, then the real click handler.
        var account = probe.Shell.Account!;
        account.GetType().GetProperty("StoredAccountKey")!.SetValue(account, "placeholder");
        Environment.SetEnvironmentVariable("PATH", probe.Services.Paths.ConfigDirectory);
        var copied = await probe.Services.TextInjection.CopyToClipboardAsync("x");
        if (copied.IsSuccess) throw new InvalidOperationException("the copy worked without a clipboard tool");
        await Twice("Copy account key", copied.Error!.Message, () => probe.Click("OnCopyAccountKey"));

        async Task Twice(string step, string message, Action fail)
        {
            foreach (var time in new[] { "first", "second" })
            {
                fail();
                await MainWindowProbeContext.Settle(600);
                var toast = probe.Private<LinuxErrorToastWindow?>("_errorToast");
                probe.Expect($"{step}, {time} time: toast", toast is { IsVisible: true } ? Message(toast) : null, message);
                toast?.DismissImmediately();
            }
        }
    });

    private static string? Message(LinuxErrorToastWindow toast) =>
        toast.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Name == "ToastMessage")?.Text;
}
