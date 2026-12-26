using HyperWhisper.Linux.Localization;
using HyperWhisper.Linux.Overlay;

namespace HyperWhisper.Linux;

/// <summary>Tells the user which opened files nobody transcribes: on stderr, and in a toast, because a
/// file manager shows no stderr.</summary>
internal static class LinuxOpenedFilesNotice
{
    private const int NamesShown = 3;

    /// <param name="gone">Runs once, when the toast is gone. Null: no toast.</param>
    internal static void Show(IReadOnlyList<string> files, AvaloniaLocalizationBridge localization, Action? gone)
    {
        var names = string.Join(", ", files.Take(NamesShown).Select(LinuxOpenedFileArguments.DisplayName))
            + (files.Count > NamesShown ? ", …" : string.Empty);
        Console.Error.WriteLine($"HyperWhisper did not transcribe {files.Count} opened file(s): {names}");
        if (gone is null) return;

        var toast = new LinuxErrorToastWindow();
        toast.ShowError(localization["linux.error.opened_files_not_transcribed"], guidanceText: names);
        // ShowError swallows a failure to show; waiting for it would keep the process forever.
        if (!toast.IsVisible) { gone(); return; }
        toast.PropertyChanged += (_, change) =>
        {
            if (change.Property != Avalonia.Visual.IsVisibleProperty || toast.IsVisible) return;
            gone();
            toast.Close();
        };
    }
}
