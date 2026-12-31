using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Audio;

/// <summary>
/// Which microphone a recording goes on with when its own is gone: the chosen one when it is there, else
/// the automatic pick (the macOS DeviceAudioRecorder rule). A sink monitor is never offered, so a lost
/// microphone cannot turn into a recording of what the computer plays.
/// </summary>
/// <param name="devices">The microphones that are connected now.</param>
/// <param name="automaticPick">The pick for "Default", which this project cannot see.</param>
public sealed class PulseMicrophoneFailover(
    Func<PlatformResult<IReadOnlyList<AudioInputDevice>>> devices,
    Func<IReadOnlyList<AudioInputDevice>, AudioInputDevice?> automaticPick)
{
    private readonly HashSet<string> _silent = new(StringComparer.Ordinal);

    internal void Reset() { lock (_silent) _silent.Clear(); }

    /// <summary>This one opened and then gave nothing, so another is tried first.</summary>
    internal void Avoid(string? id) { if (id is not null) lock (_silent) _silent.Add(id); }

    /// <summary>False only when the list could be read and does not have it.</summary>
    internal bool IsConnected(string id)
    {
        var present = devices();
        return present.IsFailure || present.Value!.Any(device => device.Id == id);
    }

    internal PlatformResult<IPulseAudioRecordSession> Open(
        IPulseAudioApi api, AudioRecordingOptions options, Action<AudioInputDevice> opened)
    {
        var present = devices();
        if (present.IsFailure) return PlatformResult<IPulseAudioRecordSession>.Failure(present.Error!.Code, present.Error.Message);
        AudioInputDevice[] usable;
        lock (_silent)
        {
            usable = [.. present.Value!.Where(device => !_silent.Contains(device.Id))];
            // Every one was silent once. The next try starts over.
            if (usable.Length == 0) _silent.Clear();
        }
        AudioInputDevice?[] order = [usable.FirstOrDefault(device => device.Id == options.DeviceId), automaticPick(usable)];
        foreach (var device in order.OfType<AudioInputDevice>().Distinct())
        {
            var session = api.OpenRecord(options with { DeviceId = device.Id });
            if (session.IsFailure) continue;
            opened(device);
            return session;
        }
        return PlatformResult<IPulseAudioRecordSession>.Failure("audio_device_missing", "No microphone is available.");
    }
}
