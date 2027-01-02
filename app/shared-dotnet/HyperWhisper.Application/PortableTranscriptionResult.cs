using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.PortableApplication.Transcription;

public enum PortableTranscriptionErrorCode
{
    InvalidRequest,
    BackendUnavailable,
    TranscriptionFailed,
    Cancelled,
    /// <summary>No account key for a HyperWhisper Cloud run (issue #1487).</summary>
    CloudAccountRequired,
}

/// <summary>What the user can fix in the app. An error message offers the button to that page.</summary>
public enum PortableTranscriptionFailureCause
{
    None,
    /// <summary>The provider refused the user's API key, there is none, or its quota is used up.</summary>
    ApiKey,
    /// <summary>HyperWhisper Cloud has no account key, refused it, or it has no credits left.</summary>
    CloudAccount,
    /// <summary>The on-device model is not downloaded.</summary>
    ModelNotDownloaded,
}

public sealed record PortableTranscriptionFailure(
    PortableTranscriptionErrorCode Code,
    string Message)
{
    public PortableTranscriptionFailureCause Cause { get; init; }
}

/// <summary>Why a mode's clean-up did not run. The mode is the one of that job.</summary>
public sealed record PostProcessingFailure(string Code, string Message, Mode Mode);

public sealed record PortableTranscriptionResult(
    string? Text,
    string? Provider,
    PortableTranscriptionFailure? Failure,
    string? RawText = null,
    string? PostProcessedText = null,
    string? PostProcessingProvider = null,
    TextInjectionOutcome? InjectionOutcome = null,
    TranscriptionTimestamps? Timestamps = null,
    // Another provider answered than the one the mode asks for.
    bool ServedByFallback = false)
{
    public bool IsSuccess => Failure is null && !string.IsNullOrWhiteSpace(Text);

    /// <summary>
    /// The workflow's own code for a refusal or failure, such as <c>workflow.no_speech</c>. Read it
    /// here rather than from the workflow's snapshot: another job may already have replaced that.
    /// </summary>
    public string? WorkflowErrorCode { get; init; }

    /// <summary>The language the engine heard, when it says so. Null when it does not.</summary>
    public string? DetectedLanguage { get; init; }

    /// <summary>
    /// The mode asks for a clean-up and it did not run, so the text is what was said. The message is
    /// for the log. Null when it ran, or when the mode has none.
    /// </summary>
    public PostProcessingFailure? PostProcessingFailure { get; init; }

    /// <summary>The failed History row of a recording that can be tried again as it is.</summary>
    public Guid? FailedTranscriptId { get; init; }

    /// <summary>
    /// HyperWhisper Cloud's own name for the model that answered ("deepgram/nova-3-general"),
    /// which the row's label follows (<see cref="TranscriptionLabels.ForAnswer"/>).
    /// </summary>
    public string? AnsweredBy { get; init; }

    /// <summary>Credits the server charged even though it detected no speech.</summary>
    public double? CreditsCharged { get; init; }

    public static PortableTranscriptionResult Success(string text, string provider) =>
        new(text, provider, null);

    public static PortableTranscriptionResult Failed(
        PortableTranscriptionErrorCode code,
        string message,
        string? provider = null,
        PortableTranscriptionFailureCause cause = PortableTranscriptionFailureCause.None) =>
        new(null, provider, new PortableTranscriptionFailure(code, message) { Cause = cause });
}
