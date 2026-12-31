using Avalonia.Threading;
using HyperWhisper.Data.Entities;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// What the next dictation needs is made ready when its mode is selected: the Whisper model, the
/// local text model, the connection to HyperWhisper Cloud. When memory runs short, idle models go.
/// </summary>
public partial class MainWindow
{
    /// <summary>macOS TranscriptionPipeline.keepaliveInterval.</summary>
    private static readonly TimeSpan CloudKeepAlive = TimeSpan.FromSeconds(45);

    private string? _whisperWarmKey;
    private string? _textModelWarmKey;
    private DispatcherTimer? _cloudTimer;
    private DispatcherTimer? _memoryTimer;

    private Mode? NextMode => _viewModel.Modes.Selected
        ?? _viewModel.Modes.Items.FirstOrDefault(item => item.IsDefault) ?? _viewModel.Modes.Items.FirstOrDefault();

    /// <summary>Called when a mode is selected or saved, beside the Parakeet prewarm.</summary>
    private void WarmMode(Mode? mode)
    {
        StartWarmth();
        if (mode is null) return;
        WarmCloud(mode, force: false);

        var whisper = !string.Equals(mode.ProviderType, "cloud", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mode.LocalEngine, "parakeet", StringComparison.OrdinalIgnoreCase)
            ? mode.ModelType ?? mode.Model : null;
        if (string.IsNullOrWhiteSpace(whisper)) _whisperWarmKey = null;
        else if (whisper != _whisperWarmKey)
        {
            _whisperWarmKey = whisper;
            _ = WarmAsync(token => _platformServices.PrewarmLocalWhisperAsync(mode, token),
                () => { if (_whisperWarmKey == whisper) _whisperWarmKey = null; });
        }

        var textModel = LinuxLocalPostProcessor.ModelFileFor(mode);
        if (textModel is null) _textModelWarmKey = null;
        else if (textModel != _textModelWarmKey)
        {
            _textModelWarmKey = textModel;
            _ = WarmAsync(token => _postProcessor.PrewarmAsync(mode, token),
                () => { if (_textModelWarmKey == textModel) _textModelWarmKey = null; });
        }
    }

    /// <summary>
    /// Off the UI thread and never shown. After a failure the next change tries again, and the
    /// dictation loads the model itself, as before.
    /// </summary>
    private async Task WarmAsync(Func<CancellationToken, Task<bool>> warm, Action failed)
    {
        bool ready;
        try { ready = await Task.Run(() => warm(_lifetime.Token)); }
        catch (Exception) { ready = false; }
        if (!ready) failed();
    }

    private void WarmCloud(Mode mode, bool force)
    {
        if (Program.IsSmokeTest || _closing || _shuttingDown) return;
        _ = WarmAsync(token => _platformServices.WarmUpCloudAsync(mode, force, token), static () => { });
    }

    private void StartWarmth()
    {
        if (_memoryTimer is not null || Program.IsSmokeTest) return;
        _recordingSession.RecordingStarting = mode => WarmCloud(mode, force: false);
        if (_viewModel.Models is { } models) models.InstalledModelsChanged += OnInstalledModelsChangedForWarmth;
        // Only while the window is in front, as on macOS: somebody is about to use the app.
        _cloudTimer = new DispatcherTimer(CloudKeepAlive, DispatcherPriority.Background, (_, _) =>
        {
            if (IsActive && NextMode is { } mode) WarmCloud(mode, force: true);
        });
        var pressure = new LinuxMemoryPressure(LinuxMemoryPressure.ReadKernel,
            async idle => { if (await _platformServices.UnloadIdleSpeechModelsAsync(idle) > 0) ForgetSpeechModels(); },
            async () => { if (await _postProcessor.UnloadIfIdleAsync()) Dispatcher.UIThread.Post(() => _textModelWarmKey = null); },
            () => _recordingSession.IsRecordingOrFinishing);
        var checking = false;
        _memoryTimer = new DispatcherTimer(LinuxMemoryPressure.Interval, DispatcherPriority.Background, async (_, _) =>
        {
            if (checking) return;
            checking = true;
            try { await Task.Run(pressure.CheckAsync); }
            finally { checking = false; }
        });
        _cloudTimer.Start();
        _memoryTimer.Start();
    }

    private void ForgetSpeechModels() => Dispatcher.UIThread.Post(() => { _whisperWarmKey = null; _parakeetPrewarmKey = null; });

    // The model of the selected mode has just arrived.
    private void OnInstalledModelsChangedForWarmth(object? sender, EventArgs e) => PrewarmSelectedParakeetMode();

    private void StopWarmth()
    {
        _cloudTimer?.Stop();
        _memoryTimer?.Stop();
        _recordingSession.RecordingStarting = null;
        if (_viewModel.Models is { } models) models.InstalledModelsChanged -= OnInstalledModelsChangedForWarmth;
    }
}
