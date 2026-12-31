using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using HyperWhisper.PortableApplication.Releases;

namespace HyperWhisper.Linux;

internal enum UpdateChoice { Later, Skip, Download }

/// <summary>"A new version is available", with what is new in it. Closing it any other way means Later.</summary>
internal sealed partial class UpdateWindow : Window
{
    public UpdateChoice Choice { get; private set; }

    public UpdateWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Opened += (_, _) => Activate();
        // Set here, not in the XAML, for the localization test (see ConfirmWindow).
        SizeToContent = SizeToContent.Height;
    }

    public UpdateWindow(string version, string current, IReadOnlyList<IReadOnlyList<ReleaseNoteRun>> notes) : this()
    {
        this.FindControl<TextBlock>("UpdateVersionText")!.Text = version;
        this.FindControl<TextBlock>("UpdateCurrentText")!.Text = current;
        this.FindControl<ReleaseNotesView>("UpdateNotesList")!.Bullets = notes;
        this.FindControl<StackPanel>("UpdateNotes")!.IsVisible = notes.Count > 0;
    }

    private void OnSkip(object? sender, RoutedEventArgs e) => Finish(UpdateChoice.Skip);
    private void OnLater(object? sender, RoutedEventArgs e) => Finish(UpdateChoice.Later);
    private void OnDownload(object? sender, RoutedEventArgs e) => Finish(UpdateChoice.Download);

    private void Finish(UpdateChoice choice)
    {
        Choice = choice;
        Close();
    }
}
