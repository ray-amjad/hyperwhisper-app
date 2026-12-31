using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

// Keeps the mode editor's pickers in step with lists that change under them.
public partial class ModeEditorWindow
{
    /// <summary>The list a picker shows, the picker, and the row the view model has selected.</summary>
    private static readonly (string List, string Combo, Func<ModesViewModel, string?> Selected)[] ListPickers =
    [
        (nameof(ModesViewModel.Languages), "ModeLanguageInput", modes => modes.SelectedLanguage),
        (nameof(ModesViewModel.PostProcessingModels), "ModePostProcessingModel", modes => modes.SelectedPostProcessingModel),
    ];

    /// <summary>
    /// Re-applies a selection after its list changed, for the reason
    /// <see cref="OnModesPropertyChanged"/> gives: the notification that follows a list change
    /// arrives while the binding still writes, and the picker would stay empty.
    /// </summary>
    private void OnPickerListChanged(object? sender, PropertyChangedEventArgs e)
    {
        foreach (var picker in ListPickers)
        {
            if (picker.List != e.PropertyName) continue;
            Dispatcher.UIThread.Post(() =>
            {
                if (_modes is null || _closing) return;
                if (this.FindControl<ComboBox>(picker.Combo) is { } combo && picker.Selected(_modes) is { } selected
                    && !Equals(combo.SelectedItem, selected))
                    combo.SelectedItem = selected;
            }, DispatcherPriority.Background);
        }
    }
}
