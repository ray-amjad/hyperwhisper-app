using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux;

/// <summary>
/// Refuses to start a recording when no audio input device is selected (#627).
/// </summary>
/// <remarks>
/// With no selected device the recorder would fall back to the server's default source, which on
/// a box whose only sources are sink monitors IS a monitor, so desktop audio would be transcribed
/// while the UI says no microphone is available. <c>SelectedAudioDevice</c> is null exactly when
/// the enumerated list is empty, so there is no id here that the user could have chosen.
/// </remarks>
public static class LinuxRecordingInputDeviceGate
{
    /// <summary>The failure code the batch workflow already uses, so both report one error.</summary>
    public const string NoDeviceCode = "workflow.no_audio_device";

    public static PlatformResult Check(string? selectedDeviceId) =>
        string.IsNullOrWhiteSpace(selectedDeviceId)
            ? PlatformResult.Failure(NoDeviceCode, "No audio input device is available.")
            : PlatformResult.Success();
}

public static class LinuxRecordingAudioRestorer
{
    public static async ValueTask RestoreAsync(
        IMicrophoneVolumeService microphoneVolume,
        IAudioEnvironmentSession? environment,
        IMicrophoneKeepWarmService keepWarm,
        string? deviceId)
    {
        _ = microphoneVolume.Restore();
        if (environment is not null)
        {
            try { await environment.RestoreAsync(CancellationToken.None); } catch { }
            try { await environment.DisposeAsync(); } catch { }
        }
        keepWarm.ResumeAfterRecording(deviceId);
    }
}
