namespace HyperWhisper.Linux.Overlay;

public enum LinuxRecordingOverlayState
{
    Hidden,
    Recording,
    Transcribing,
    Pasted,
    Copied,
    SecureField,
    Retry,
    CancelConfirmation,
    Error,
    ModeChanged,
    Cancelled,
}

public enum LinuxRecordingOverlayCompletion
{
    Pasted,
    Copied,
    SecureField,
    /// <summary>The transcript is saved, but neither the paste nor the clipboard write landed (#1703).</summary>
    CopyFailed,
    /// <summary>A setup trial: the window shows the text, and nothing was pasted or copied.</summary>
    ShownInApp,
}

public enum LinuxRecordingOverlayError
{
    MicrophoneUnavailable,
    RecordingFailed,
    TranscriptionFailed,
    NoSpeechDetected,
    ProviderUnavailable,
    PermissionDenied,
    Unknown,
}

/// <summary>A bounded display-only mode label, never transcript or audio content.</summary>
public readonly record struct LinuxOverlayModeLabel
{
    public const int MaximumCharacters = 64;
    private LinuxOverlayModeLabel(string value) => Value = value;
    public string Value { get; }

    public static LinuxOverlayModeLabel Create(string? value)
    {
        var sanitized = new string((value ?? string.Empty)
            .Where(character => !char.IsControl(character))
            .Take(MaximumCharacters)
            .ToArray()).Trim();
        return new(sanitized.Length == 0 ? "Default" : sanitized);
    }

    public override string ToString() => Value;
}

/// <summary>
/// A bounded display-only microphone name for the "No sound from {mic}" warning (#2411): the
/// device the capture opened, never audio content. Empty when the device has no name.
/// </summary>
public readonly record struct LinuxOverlayMicrophoneLabel
{
    public const int MaximumCharacters = 96;
    private LinuxOverlayMicrophoneLabel(string value) => Value = value;
    public string Value { get; }

    public static LinuxOverlayMicrophoneLabel Create(string? value) =>
        new(new string((value ?? string.Empty)
            .Where(character => !char.IsControl(character))
            .Take(MaximumCharacters)
            .ToArray()).Trim());

    public override string ToString() => Value;
}

public sealed record LinuxRecordingOverlaySnapshot(
    LinuxRecordingOverlayState State,
    bool IsVisible,
    string StatusText,
    string ModeText,
    string DurationText,
    double AudioLevel = 0,
    bool MicSilent = false,
    string CopyText = "");

internal interface ILinuxRecordingOverlaySurface : IDisposable
{
    void ShowBestEffort();
    void HideBestEffort();
    /// <summary>Hides the surface if the pointer may have given it the keyboard focus (#3349); true if it did.</summary>
    bool ReleaseFocusBestEffort();
}

internal interface ILinuxOverlayDispatcher
{
    void Post(Action action);
}

internal interface ILinuxOverlayDelay
{
    Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken);
}

internal sealed class SystemLinuxOverlayDelay : ILinuxOverlayDelay
{
    public Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, cancellationToken);
}

/// <summary>
/// What the batch transcribing face says (macOS RecordingDialogLoadingStatus, #3151): "Loading
/// model…" while a local model cold load is in flight, then "Transcribing…", then "Enhancing…" while
/// the mode's clean-up runs, which outranks a load as on macOS. The controller only ever rewrites its
/// batch transcribing face, never a status of another kind.
/// </summary>
internal static class LinuxTranscribingStatus
{
    internal const string TranscribingKey = "recording.state.transcribing";
    internal const string LoadingModelKey = "recording.state.loadingModel";

    internal const string CleaningUpKey = "recording.state.enhancing";

    internal static string LocalizationKey(bool isModelLoading, bool isCleaningUp = false) =>
        isCleaningUp ? CleaningUpKey : isModelLoading ? LoadingModelKey : TranscribingKey;
}
