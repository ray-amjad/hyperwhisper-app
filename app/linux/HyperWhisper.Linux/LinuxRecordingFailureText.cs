using HyperWhisper.Linux.Platform.Audio;

namespace HyperWhisper.Linux;

/// <summary>The recording failures whose text the shared catalog already has, in every language.</summary>
internal static class LinuxRecordingFailureText
{
    public static string? KeyFor(string code) => code switch
    {
        PulseAudioRecorder.MicrophoneLostCode => "errors.noMicrophone",
        _ => null,
    };
}
