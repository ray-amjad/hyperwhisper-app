using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>What a local model's row says about its files: arriving, damaged, or why they did not arrive.</summary>
public sealed partial class ManagedModelViewModel
{
    private bool _downloading;
    private bool _damaged;
    private string? _notice;

    public bool IsDownloading
    {
        get => _downloading;
        internal set { if (Set(ref _downloading, value)) NotifyFiles(); }
    }

    public bool CanCancelRow => IsDownloading;

    /// <summary>The files are there and the model would not load: it can be downloaded again or removed.</summary>
    public bool IsDamaged
    {
        get => _damaged;
        internal set { if (Set(ref _damaged, value)) NotifyFiles(); }
    }

    /// <summary>Why the last download did not finish. It takes the place of the line under the name.</summary>
    public string? Notice
    {
        get => _notice;
        internal set { if (Set(ref _notice, value)) Notify(nameof(HasNotice)); }
    }

    public bool HasNotice => Notice is not null;

    private string LocalActionText => IsDownloading ? $"{(int)(Progress * 100)}%"
        : Installed ? "Installed" : IsDamaged ? "Download again" : "Download";

    private void NotifyFiles()
    {
        Notify(nameof(CanCancelRow));
        Notify(nameof(CanDownload));
        Notify(nameof(CanDelete));
        Notify(nameof(PrimaryActionText));
        Notify(nameof(StatusGlyphKey));
        Notify(nameof(GaugeBrushKey));
    }
}

/// <summary>Downloads: any number at once, each with its own progress and its own cancel.</summary>
public sealed partial class ModelLibraryViewModel
{
    private readonly Dictionary<string, CancellationTokenSource> _downloads = new(StringComparer.Ordinal);

    /// <summary>Translates a shared text key. Without it the messages stay English.</summary>
    public Func<string, string>? Localize { get; init; }

    public Task DownloadAsync() => DownloadAsync(Selected);

    /// <summary>Downloads the row's model. Other downloads go on. Never throws.</summary>
    public async Task DownloadAsync(ManagedModelViewModel? target)
    {
        if (target?.Model is not { } model || target.Installed || _downloads.ContainsKey(model.Id)) return;
        var rows = RowsFor(model).ToArray();
        using var download = new CancellationTokenSource();
        _downloads.Add(model.Id, download);
        foreach (var row in rows)
        {
            row.Notice = null;
            row.Progress = 0;
            row.IsDownloading = true;
            row.Status = "Downloading…";
        }
        RaiseCommands();
        var progress = new Progress<ModelDownloadProgress>(value =>
        {
            // A late report must not write over the result.
            foreach (var row in rows.Where(row => row.IsDownloading))
            {
                row.Progress = value.Fraction ?? 0;
                row.Status = value.TotalBytes is { } total ? $"{value.BytesReceived / 1_000_000d:F0} / {total / 1_000_000d:F0} MB" : $"{value.BytesReceived / 1_000_000d:F0} MB";
            }
        });
        ModelManagementFailure? failure;
        try { failure = (await _manager.DownloadAsync(model, progress, download.Token)).Failure; }
        catch (Exception) { failure = new(ModelManagementError.Network, "The model download failed unexpectedly."); }
        _downloads.Remove(model.Id);
        foreach (var row in rows)
        {
            row.IsDownloading = false;
            row.Progress = 0;
            if (failure is null) row.ApplyReadiness(new(row.Id, ReadinessState.Installed));
            row.Status = failure is null ? "Installed" : failure.Message;
            row.Notice = failure is null or { Code: ModelManagementError.Cancelled } ? null : FailureText(failure);
        }
        if (failure is null) Status.Success("Model installed");
        else Status.Failure($"models.{failure.Code.ToString().ToLowerInvariant()}", failure.Message);
        RaiseCommands();
    }

    /// <summary>
    /// Downloads these models one after the other. The rows show the progress; a cancelled download
    /// ends the rest, and a failed one does not.
    /// </summary>
    public async Task DownloadAsync(IReadOnlyList<ManagedModel> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        foreach (var model in models)
        {
            if (RowsFor(model).FirstOrDefault(row => !row.Installed) is not { IsDownloading: false } row) continue;
            await DownloadAsync(row);
            if (Status.ErrorCode == "models.cancelled") return;
        }
    }

    public void CancelDownload(ManagedModelViewModel? target)
    {
        if (target?.Model is { } model && _downloads.TryGetValue(model.Id, out var download)) download.Cancel();
    }

    private void CancelDownloads()
    {
        foreach (var download in _downloads.Values.ToArray()) download.Cancel();
    }

    private string FailureText(ModelManagementFailure failure) => failure is { Code: ModelManagementError.DiskSpace, Arguments: { } arguments }
        ? Format("settings.models.localLlm.diskSpace", failure.Message, [.. arguments])
        : Format("settings.models.download.failed", failure.Message, failure.Message);

    private string Format(string key, string fallback, params object[] arguments)
    {
        try { return Localize is { } localize ? string.Format(System.Globalization.CultureInfo.CurrentCulture, localize(key), arguments) : fallback; }
        catch (FormatException) { return fallback; }
    }

    private void OnModelHealthChanged(string path) => OnUi(() =>
    {
        foreach (var row in _allItems.Where(row => row.Model is not null))
        {
            if (!string.Equals(_manager.GetInstalledPath(row.Model!), path, StringComparison.Ordinal)) continue;
            row.IsDamaged = LocalModelHealth.IsBroken(path);
            // The download that cleared the mark reports its own result.
            if (row.IsDownloading) continue;
            row.ApplyReadiness(new(row.Id, _manager.IsInstalled(row.Model!) ? ReadinessState.Installed : ReadinessState.Downloadable));
        }
        RaiseCommands();
    });
}
