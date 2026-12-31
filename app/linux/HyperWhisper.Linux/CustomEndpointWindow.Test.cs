using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Persistence;

namespace HyperWhisper.Linux;

/// <summary>Test Connection, and the verdict that is stored with the endpoint.</summary>
public partial class CustomEndpointWindow
{
    private sealed record Form(string Url, string Model, string ApiKey);

    private Form? _tested;
    private bool _testedSuccess;
    /// <summary>The endpoint has a key the field does not show, because it is blank or could not be read.</summary>
    private bool _hasStoredKey;
    private CancellationTokenSource? _testing;

    private Form CurrentForm()
    {
        var url = (Field("EndpointUrlInput")?.Text ?? string.Empty).Trim();
        return new(url.Length == 0 ? url : Routes(url).Chat,
            (Field("EndpointModelInput")?.Text ?? string.Empty).Trim(), (Field("EndpointApiKeyInput")?.Text ?? string.Empty).Trim());
    }

    /// <summary>
    /// The verdict to store with what is being saved, or null when that was not tested. A blank key
    /// field keeps the stored key, so a test without a key says nothing about it.
    /// </summary>
    private bool? VerdictForSave()
    {
        var form = CurrentForm();
        return _tested == form && !(form.ApiKey.Length == 0 && _hasStoredKey) ? _testedSuccess : null;
    }

    private void ShowStoredVerdict(PortableCustomPostProcessingEndpoint endpoint, PlatformResult<string?> storedKey)
    {
        _hasStoredKey = storedKey.IsFailure || !string.IsNullOrEmpty(storedKey.Value);
        if (endpoint is { LastTestSuccess: { } success, LastTestedAt: { } at })
            ShowTestResult(success, LF("linux.endpoint.test.previous", at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
    }

    /// <summary>Asks the entered model for a short answer, as macOS and Windows do.</summary>
    private async void OnTestConnection(object? sender, RoutedEventArgs e)
    {
        var form = CurrentForm();
        if (form.Url.Length == 0 || form.Model.Length == 0)
        {
            ShowTestResult(false, L(form.Url.Length == 0 ? "linux.endpoint.validation.url" : "linux.endpoint.validation.model"));
            return;
        }
        ResetTestResult();
        SetVisible("EndpointTesting", true);
        var button = this.FindControl<Button>("EndpointTestButton");
        if (button is not null) button.IsEnabled = false;
        var testing = _testing = new CancellationTokenSource();
        try
        {
            var result = await CustomEndpointTest.RunAsync(Http, form.Url, form.Model, form.ApiKey, testing.Token);
            // The form changed meanwhile, so this is no longer about what it shows.
            if (CurrentForm() != form) return;
            (_tested, _testedSuccess) = (form, result.Success);
            ShowTestResult(result.Success, Describe(result));
            // The answer opens below the button, which is the last thing the form shows.
            Dispatcher.UIThread.Post(() => this.FindControl<Border>("EndpointTestResultPanel")?.BringIntoView(), DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) { /* The window closed. */ }
        finally
        {
            SetVisible("EndpointTesting", false);
            if (button is not null) button.IsEnabled = true;
        }
    }

    private static string Describe(EndpointTestResult result) => result.Outcome switch
    {
        EndpointTestOutcome.Refused => LF("linux.endpoint.test.httpError", result.Status,
            result.Detail.Length > 0 ? result.Detail : L("linux.endpoint.test.unknownError")),
        EndpointTestOutcome.WrongFormat => L("linux.endpoint.test.wrongFormat"),
        EndpointTestOutcome.TimedOut => L("linux.endpoint.test.timedOut"),
        _ => result.Detail,
    };
}
