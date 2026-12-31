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

public sealed record PortableTranscriptionFailure(
    PortableTranscriptionErrorCode Code,
    string Message);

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
        string? provider = null) =>
        new(null, provider, new PortableTranscriptionFailure(code, message));
}
