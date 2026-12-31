using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using HyperWhisper.PortableApplication.Releases;

namespace HyperWhisper.Linux;

/// <summary>The bullets of a release, with the bold words the notes were written with.</summary>
public sealed class ReleaseNotesView : StackPanel
{
    public static readonly StyledProperty<IReadOnlyList<IReadOnlyList<ReleaseNoteRun>>?> BulletsProperty =
        AvaloniaProperty.Register<ReleaseNotesView, IReadOnlyList<IReadOnlyList<ReleaseNoteRun>>?>(nameof(Bullets));

    static ReleaseNotesView() => BulletsProperty.Changed.AddClassHandler<ReleaseNotesView>((view, _) => view.Rebuild());

    public ReleaseNotesView() => Spacing = 6;

    public IReadOnlyList<IReadOnlyList<ReleaseNoteRun>>? Bullets
    {
        get => GetValue(BulletsProperty);
        set => SetValue(BulletsProperty, value);
    }

    private void Rebuild()
    {
        Children.Clear();
        foreach (var bullet in Bullets ?? [])
        {
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            foreach (var run in bullet)
                text.Inlines!.Add(new Run(run.Text) { FontWeight = run.IsBold ? FontWeight.SemiBold : FontWeight.Normal });
            Grid.SetColumn(text, 1);
            Children.Add(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("14,*"),
                Children = { new TextBlock { Text = "•", FontSize = 13 }, text },
            });
        }
    }
}
