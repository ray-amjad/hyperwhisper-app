using HyperWhisper.Linux.Platform.Files;
using HyperWhisper.Linux.Platform.Input;
using HyperWhisper.Linux.Platform.Audio;
using HyperWhisper.Linux.Platform.Injection;
using HyperWhisper.Linux.Platform.Security;
using HyperWhisper.Linux.Platform.Desktop;
using HyperWhisper.Linux.Platform.SystemIntegration;
using HyperWhisper.Linux.Overlay;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.SharedCore;
using HyperWhisper.PortableApplication;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.Telemetry;
using HyperWhisper.Diagnostics;
using HyperWhisper.PortableApplication.Audio;
using HyperWhisper.SileroVad;
using HyperWhisper.TranscriptionRouting;

namespace HyperWhisper.Linux;

internal sealed partial class LinuxDesktopServices : IDisposable
{
    private bool _disposed;
    private readonly bool _ownsTelemetry;
    private readonly IRecordedAudioTranscriber _localWhisper;
    private readonly IRecordedAudioTranscriber _localParakeet;
    private readonly IDisposable? _voiceActivityDetector;

    public LinuxDesktopServices(LinuxSentryService? telemetry = null)
    {
        Telemetry = telemetry ?? new LinuxSentryService();
        _ownsTelemetry = telemetry is null;
        var paths = new LinuxAppPaths();
        Paths = paths;
        RecordingFolder = new LinuxRecordingFolder(paths);
        TextLog = new DiagnosticTextLog(Path.Combine(Paths.LogsDirectory, "diagnostics"));
        PrivateFiles = new LinuxPrivateFileService();
        CredentialStore = new LinuxCredentialStore();
        DeviceIdentity = new LinuxDeviceIdentityProvider();
        GlobalShortcuts = new LinuxGlobalShortcutService();
        PushToTalk = new LinuxPushToTalkMonitor();
        AudioDevices = new PulseAudioInputDeviceService();
        // A device list of its own: the shared one tells the app about every change it finds.
        var connected = new PulseAudioInputDeviceService();
        var recorder = new PulseAudioRecorder(Paths, new PulseMicrophoneFailover(
            connected.GetAvailableDevices, MicrophoneSelection.AutomaticPick));
        AudioRecorder = recorder;
        // #1005: the Silero ONNX session maps libonnxruntime (+17 MB RSS), so it loads when a batch
        // trim first needs it, not at startup.
        var detector = new LazySileroVoiceActivityDetector(
            Path.Combine(AppContext.BaseDirectory, "parakeet-engine", "silero_vad.onnx"));
        _voiceActivityDetector = detector;
        AudioPreprocessor = new PortableWaveVoiceActivityTrimmer(detector, ShareVoiceActivityTrimming);
        AudioTranscriber = LinuxModeAwareTranscriptionFactory.Create(
            Paths, PrivateFiles, CredentialStore, DeviceIdentity, out _localWhisper, out _localParakeet);
        AudioPlayback = new FfmpegDecodingAudioPlaybackService(new PulseAudioPlaybackService(), Paths);
        TextInjection = new LinuxTextInjectionService();
        InsertionContext = new AtSpiInsertionContextProvider();
        ApplicationContext = new LinuxApplicationContextProvider();
        ScreenOcr = new LinuxScreenOcrService();
        Tray = new LinuxStatusNotifierItemService();
        Autostart = new LinuxAutostartService();
        SingleInstance = new LinuxSingleInstanceCoordinator(Paths);
        MicrophoneVolume = new LinuxMicrophoneVolumeService();
        MicrophoneKeepWarm = new LinuxMicrophoneKeepWarmService();
        AudioDeviceWatcher = new PulseAudioDeviceWatcher();
        AudioDeviceWatcher.DevicesMayHaveChanged += (_, _) => recorder.CheckMicrophone();
        SoundEffects = new LinuxSoundEffectsService();
        AudioEnvironment = new LinuxAudioEnvironmentService();
    }

    public IAppPaths Paths { get; }
    public LinuxRecordingFolder RecordingFolder { get; }
    /// <summary>The readable log that Export Logs hands to support.</summary>
    public DiagnosticTextLog TextLog { get; }
    /// <summary>The transport for reading announced versions. Null uses the network; the test harness
    /// puts its own here, so no window it opens asks a real server.</summary>
    internal static HttpMessageHandler? ReleaseTransport { get; set; }
    public IPrivateFileService PrivateFiles { get; }
    public ICredentialStore CredentialStore { get; }
    public IGlobalShortcutService GlobalShortcuts { get; }
    public IPushToTalkMonitor PushToTalk { get; }
    public IAudioInputDeviceService AudioDevices { get; }
    public IAudioRecorder AudioRecorder { get; }
    public IRecordedAudioTranscriber AudioTranscriber { get; }
    public IBatchAudioPreprocessor AudioPreprocessor { get; }
    public IAudioPlaybackService AudioPlayback { get; }
    public ITextInjectionService TextInjection { get; }
    public IInsertionContextProvider InsertionContext { get; }
    public IApplicationContextProvider ApplicationContext { get; }
    public IScreenOcrService ScreenOcr { get; }
    public LinuxStatusNotifierItemService Tray { get; }
    public IAutostartService Autostart { get; }
    public LinuxSingleInstanceCoordinator SingleInstance { get; }
    public IDeviceIdentityProvider DeviceIdentity { get; }
    public IMicrophoneVolumeService MicrophoneVolume { get; }
    public IMicrophoneKeepWarmService MicrophoneKeepWarm { get; }
    /// <summary>Raises when a microphone is plugged in or out, or the OS default input moves; the
    /// window answers with a device refresh. Started by the window after start-up.</summary>
    public PulseAudioDeviceWatcher AudioDeviceWatcher { get; }
    public ISoundEffectsService SoundEffects { get; }
    public IAudioEnvironmentService AudioEnvironment { get; }
    public LinuxSentryService Telemetry { get; }
    public TranscriptionBackendCapability LocalWhisperCapability => _localWhisper.Capability;
    public TranscriptionBackendCapability LocalParakeetCapability => _localParakeet.Capability;

    /// <summary>
    /// Loads the batch Parakeet daemon for a mode before its first dictation (#1791). The
    /// daemon is the one <see cref="AudioTranscriber"/> routes to, so dictation and the
    /// Local API both reuse it.
    /// </summary>
    public Task<bool> PrewarmLocalParakeetAsync(
        HyperWhisper.Data.Entities.Mode mode, string? language, CancellationToken cancellationToken) =>
        _localParakeet is ParakeetDaemonTranscriber daemon
            ? daemon.PrewarmAsync(mode, language, cancellationToken)
            : Task.FromResult(false);

    public bool ProbeSharedCore() =>
        !SharedCoreBridge.ContainsCjk("HyperWhisper")
        && SharedCoreBridge.ContainsCjk("音声")
        && string.Equals(SharedCoreBridge.NormalizeAppType("Terminal"), "terminal", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        GlobalShortcuts.Dispose();
        PushToTalk.Dispose();
        AudioRecorder.Dispose();
        AudioDevices.Dispose();
        if (AudioTranscriber is IDisposable transcriber) transcriber.Dispose();
        _voiceActivityDetector?.Dispose();
        AudioPlayback.Dispose();
        TextInjection.Dispose();
        ApplicationContext.Dispose();
        Tray.Dispose();
        SingleInstance.Dispose();
        AudioDeviceWatcher.Dispose();
        MicrophoneKeepWarm.Dispose();
        SoundEffects.Dispose();
        if (_ownsTelemetry) Telemetry.Dispose();
    }

    private bool ShareVoiceActivityTrimming()
    {
        var settings = new HyperWhisper.PortableApplication.Persistence.PortableSettingsService(PrivateFiles, Paths);
        return settings.Load().IsFailure || settings.Get("audio.enableVoiceActivityTrimming", true);
    }
}

/// <summary>Creates the Silero session on first use, and falls back to the PCM energy detector when
/// the packaged ONNX runtime or model cannot load.</summary>
internal sealed class LazySileroVoiceActivityDetector(string modelPath) : IVoiceActivityDetector, IDisposable
{
    private readonly Lazy<IVoiceActivityDetector> _detector = new(() => Create(modelPath));
    private bool _disposed;

    public ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _detector.Value.ResetAsync(cancellationToken);
    }

    public ValueTask<PlatformResult<bool>> ContainsSpeechAsync(
        ReadOnlyMemory<float> mono16KhzPcm,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _detector.Value.ContainsSpeechAsync(mono16KhzPcm, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_detector.IsValueCreated && _detector.Value is IDisposable disposable) disposable.Dispose();
    }

    private static IVoiceActivityDetector Create(string modelPath)
    {
        try
        {
            return new SileroVoiceActivityDetector(new OnnxSileroInferenceSession(modelPath));
        }
        // Any load fault falls back. This runs inside a dictation's trim, where an escaping exception
        // would be cached by the Lazy and rethrown on every later trim.
        catch (Exception)
        {
            return new PcmEnergyVoiceActivityDetector();
        }
    }
}
