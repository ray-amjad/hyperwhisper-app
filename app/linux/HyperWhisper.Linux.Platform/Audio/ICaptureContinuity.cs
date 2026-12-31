using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Audio;

/// <summary>A recorder that goes on with another microphone, and says when it no longer can.</summary>
public interface ICaptureContinuity
{
    /// <summary>The recording goes on with this microphone. Raised on any thread.</summary>
    event EventHandler<AudioInputDevice>? MicrophoneReplaced;

    /// <summary>The capture ended by itself. What was recorded is complete on disk, and Stop still has
    /// to be called. Raised once per recording, on any thread.</summary>
    event EventHandler<PlatformError>? CaptureLost;
}
