namespace HyperWhisper.Services;

/// <summary>Why a recording for a cloud mode must not start.</summary>
internal enum CloudStartBlock
{
    None,

    /// <summary>The computer has no network connection.</summary>
    Offline,

    /// <summary>The provider's API key, or the HyperWhisper Cloud account, is missing.</summary>
    MissingCredential,
}

/// <summary>
/// The checks before the microphone opens. They use no window and no network, so
/// HyperWhisper.RecordingDelivery.Tests runs them on any system.
/// </summary>
internal static class RecordingStartRules
{
    /// <summary>
    /// How long to wait between looks for a microphone, as on macOS: 3.2 seconds in all.
    /// After sleep, a USB or Bluetooth microphone can take that long to come back.
    /// </summary>
    internal static IReadOnlyList<TimeSpan> MicrophoneRetryDelays { get; } =
        new[] { 150, 250, 400, 600, 800, 1000 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();

    /// <summary>
    /// A cloud mode that cannot reach its provider would lose the user's words after they
    /// spoke them, so it is refused first. Being offline is named first: a key cannot help.
    /// </summary>
    internal static CloudStartBlock BlockFor(bool cloudMode, bool online, bool credentialPresent)
    {
        if (!cloudMode) return CloudStartBlock.None;
        if (!online) return CloudStartBlock.Offline;
        return credentialPresent ? CloudStartBlock.None : CloudStartBlock.MissingCredential;
    }

    /// <summary>
    /// Looks for a microphone again after each delay until one is there, the user gave up,
    /// or the delays are used up. True when one was found.
    /// </summary>
    internal static async Task<bool> WaitForMicrophoneAsync(
        Func<bool> lookAgain, Func<bool> abandoned, Func<TimeSpan, Task>? delay = null)
    {
        foreach (var wait in MicrophoneRetryDelays)
        {
            await (delay ?? Task.Delay)(wait);
            if (abandoned()) return false;
            if (lookAgain()) return true;
        }

        return false;
    }
}
