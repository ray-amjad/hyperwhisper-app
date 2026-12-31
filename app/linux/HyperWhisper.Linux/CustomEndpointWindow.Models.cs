using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HyperWhisper.PortableApplication;

namespace HyperWhisper.Linux;

/// <summary>
/// The LM Studio and Ollama tabs ask the server which models it has and offer them in a picker. The
/// text box stays the one place that holds the model: the picker writes to it, and it is what the
/// user types in when the server is off, and on the Custom tab.
/// </summary>
public partial class CustomEndpointWindow
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan }; // Each request sets its own limit.

    private CancellationTokenSource? _listing;
    private IReadOnlyList<string> _listed = [];
    private bool _fillingModels;

    private void WatchForm()
    {
        if (this.FindControl<ComboBox>("EndpointModelPicker") is { } picker)
        {
            picker.ItemTemplate = new FuncDataTemplate<string>((id, _) => new TextBlock
            {
                Text = id is null || _listed.Contains(id, StringComparer.Ordinal) ? id : LF("linux.modes.model.notInstalled", id),
            });
            picker.SelectionChanged += (_, _) =>
            {
                if (!_fillingModels && picker.SelectedItem is string id && Field("EndpointModelInput") is { } model) model.Text = id;
            };
        }
        foreach (var name in new[] { "EndpointUrlInput", "EndpointModelInput", "EndpointApiKeyInput" })
            if (Field(name) is { } field)
                field.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty && !_isLoading) OnFieldChanged(name); };
        Closed += (_, _) => { _listing?.Cancel(); _testing?.Cancel(); _isClosed = true; };
    }

    private bool _isClosed;

    private void OnFieldChanged(string name)
    {
        // The list belongs to the old address. The refresh button asks the new one.
        if (name == "EndpointUrlInput") ShowModelTextBox(string.Empty);
        ResetTestResult();
    }

    /// <summary>Ollama lists its models outside the OpenAI-compatible routes.</summary>
    internal static string ModelListUrl(string url, bool ollama)
    {
        var models = EndpointRoutes(url, ollama, false).Models;
        if (!ollama) return models;
        var end = models.IndexOfAny(['?', '#']);
        var (path, suffix) = end < 0 ? (models, "") : (models[..end], models[end..]);
        return path[..^"/v1/models".Length] + "/api/tags" + suffix;
    }

    private void OnRefreshModels(object? sender, RoutedEventArgs e) => _ = ListModelsAsync();

    /// <summary>After a tab change. The old radio button is still ticked inside its event.</summary>
    private void ListModelsOfTab() => Dispatcher.UIThread.Post(() =>
    {
        // A model picked from the other server's list is not on this one.
        if (!Checked("EndpointTabCustom") && Field("EndpointModelInput") is { } model
            && _listed.Contains(model.Text ?? string.Empty, StringComparer.Ordinal)) model.Text = string.Empty;
        _ = ListModelsAsync();
    });

    private async Task ListModelsAsync()
    {
        _listing?.Cancel();
        ShowModelTextBox(string.Empty);
        var ollama = Checked("EndpointTabOllama");
        var local = ollama || Checked("EndpointTabLmStudio");
        SetVisible("EndpointModelsRefresh", local);
        if (!local || _isClosed) return;

        var listing = _listing = new CancellationTokenSource();
        SetModelsStatus(L("linux.endpoint.models.fetching"));
        IReadOnlyList<string>? models;
        try
        {
            models = await LocalModelList.FetchAsync(Http,
                ModelListUrl((Field("EndpointUrlInput")?.Text ?? string.Empty).Trim(), ollama),
                Field("EndpointApiKeyInput")?.Text, listing.Token);
        }
        catch (OperationCanceledException) { return; }
        if (listing != _listing || listing.IsCancellationRequested) return;
        if (models is null)
            ShowModelTextBox(LF("linux.endpoint.models.unavailable", L(ollama ? "linux.endpoint.tab.ollama" : "linux.endpoint.tab.lmstudio")));
        else if (models.Count == 0) ShowModelTextBox(L("linux.endpoint.models.none"));
        else ShowModelPicker(models);
    }

    private void ShowModelTextBox(string status)
    {
        _listing?.Cancel();
        SetVisible("EndpointModelPicker", false);
        SetVisible("EndpointModelInput", true);
        SetModelsStatus(status);
    }

    private void ShowModelPicker(IReadOnlyList<string> models)
    {
        if (this.FindControl<ComboBox>("EndpointModelPicker") is not { } picker || Field("EndpointModelInput") is not { } model) return;
        _listed = models;
        var current = (model.Text ?? string.Empty).Trim();
        if (current.Length == 0) model.Text = current = models[0];
        _fillingModels = true;
        // A model the server does not have stays picked and says so, rather than being replaced.
        picker.ItemsSource = models.Contains(current, StringComparer.Ordinal) ? models : [current, .. models];
        picker.SelectedItem = current;
        _fillingModels = false;
        SetModelsStatus(string.Empty);
        SetVisible("EndpointModelInput", false);
        SetVisible("EndpointModelPicker", true);
    }

    private void SetModelsStatus(string text)
    {
        if (this.FindControl<TextBlock>("EndpointModelsStatus") is not { } status) return;
        status.Text = text;
        status.IsVisible = text.Length > 0;
    }
}
