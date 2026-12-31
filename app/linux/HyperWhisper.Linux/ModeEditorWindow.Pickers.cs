using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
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
        (nameof(ModesViewModel.PostProcessingProviders), "ModePostProcessingProvider", modes => modes.PostProcessingProviderRow),
        (nameof(ModesViewModel.PostProcessingModels), "ModePostProcessingModel", modes => modes.SelectedPostProcessingModel),
        (nameof(ModesViewModel.LocalPostProcessingModels), "ModeLocalPostProcessingModel", modes => modes.SelectedLocalPostProcessingModel),
    ];

    private static readonly LocalModelLabelConverter ModelNames = new();
    private static readonly CloudVendorLabelConverter VendorNames = new();
    private static readonly CloudSttModelLabelConverter CloudModelNames = new();

    /// <summary>
    /// The model pickers name each model, and say which ones still need a download. That depends on
    /// this computer, so a row template built here can ask the view model where a converter cannot.
    /// </summary>
    private void AttachModelRows(ModesViewModel modes)
    {
        void Apply()
        {
            SetRows("ModeTranscriptionModel", modes.IsVoiceModelMissing);
            SetRows("ModeLocalPostProcessingModel", modes.IsLocalLlmMissing);
        }

        void SetRows(string name, Func<string?, bool> missing)
        {
            if (this.FindControl<ComboBox>(name) is not { } combo) return;
            combo.ItemTemplate = new FuncDataTemplate<string>((id, _) =>
            {
                var label = ModelNames.Convert(id, typeof(string), null, CultureInfo.InvariantCulture) as string ?? id;
                return new TextBlock { Text = missing(id) ? LF("linux.modes.model.notInstalled", label) : label };
            });
        }

        // "(Recommended)" marks the company of the recommended engine, and "(Popular)" the models most
        // people pick with their own key.
        if (this.FindControl<ComboBox>("ModeCloudAccuracyTier") is { } vendors)
            vendors.ItemTemplate = new FuncDataTemplate<string>((key, _) =>
            {
                var name = VendorNames.Convert(key, typeof(string), null, CultureInfo.InvariantCulture) as string ?? key;
                return new TextBlock
                {
                    Text = string.Equals(key, ModesViewModel.RecommendedCloudVendor, StringComparison.OrdinalIgnoreCase)
                        ? LF("mode.editor.engine.recommendedLabel", name) : name,
                };
            });
        if (this.FindControl<ComboBox>("ModeCloudTranscriptionModel") is { } models)
            models.ItemTemplate = new FuncDataTemplate<string>((id, _) =>
            {
                var name = CloudModelNames.Convert(id, typeof(string), null, CultureInfo.InvariantCulture) as string ?? id;
                return new TextBlock { Text = modes.IsPopularCloudModel(id) ? LF("mode.editor.cloudModel.popularLabel", name) : name };
            });

        // A saved endpoint shows its own name; the last row adds a new one.
        if (this.FindControl<ComboBox>("ModePostProcessingProvider") is { } providers)
            providers.ItemTemplate = new FuncDataTemplate<string>((id, _) => new TextBlock
            {
                Text = modes.CustomEndpointLabel(id)
                    ?? (id == "custom" ? L("linux.models.endpoints.add") : ProviderName(id)),
            });

        Apply();
        if (modes.Environment is not { } environment) return;
        // A download can finish while the dialog is open.
        void Changed(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Apply);
        environment.InstalledModelsChanged += Changed;
        Closed += (_, _) => environment.InstalledModelsChanged -= Changed;
    }

    private static string ProviderName(string? id) =>
        id is not null && L("provider." + id) is var name && name != "provider." + id ? name : id ?? string.Empty;

    /// <summary>The "Open Model Library" link closed the dialog. MainWindow opens the page.</summary>
    public bool OpenModelLibrary { get; private set; }

    private void OnOpenModelLibrary(object? sender, RoutedEventArgs e)
    {
        OpenModelLibrary = true;
        CancelAndClose();
    }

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
