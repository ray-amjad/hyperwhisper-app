using System.Globalization;
using HyperWhisper.PortableApplication.Transcription;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

internal enum LinuxOnboardingTrialState { Idle, Recording, Transcribing }

/// <summary>
/// The one recording the user makes in setup, by button or by shortcut. Its text is shown here and
/// goes nowhere else: the recording session keeps it from the clipboard and from other apps.
/// </summary>
internal sealed class LinuxOnboardingTrialViewModel(Func<string, string> text, Func<string?> microphone) : ViewModelBase
{
    private LinuxOnboardingTrialState _state;
    private string? _result;
    private string? _error;

    public LinuxOnboardingTrialState State
    {
        get => _state;
        private set { if (Set(ref _state, value)) NotifyAll(); }
    }

    public bool IsRecording => State == LinuxOnboardingTrialState.Recording;
    /// <summary>The text is on its way; the button has nothing to start or stop.</summary>
    public bool IsTranscribing => State == LinuxOnboardingTrialState.Transcribing;
    public bool HasResult => State == LinuxOnboardingTrialState.Idle && _result is not null;
    public bool HasError => State == LinuxOnboardingTrialState.Idle && _error is not null;

    public string ButtonLabel => text(IsRecording ? "onboarding.test.stop"
        : HasResult || HasError ? "onboarding.tryIt.recordAgain" : "onboarding.tryIt.record");

    public string Heading => text(IsRecording ? "onboarding.test.status.speak"
        : HasError ? "common.error" : "onboarding.try.transcript.heading");

    public string Body => State switch
    {
        LinuxOnboardingTrialState.Recording => text("onboarding.tryIt.listening"),
        LinuxOnboardingTrialState.Transcribing => text("linux.onboarding.test.transcribing"),
        _ => _error ?? _result ?? text("onboarding.tryIt.empty"),
    };

    /// <summary>How many words came back, and through which microphone.</summary>
    public string? Meta => HasResult ? string.Format(CultureInfo.CurrentCulture, text("onboarding.tryIt.transcriptMeta"),
        _result!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length, microphone()) : null;

    /// <summary>Follows the app's recorder, so a trial started by the shortcut reads the same.</summary>
    /// <param name="workflowState">The name of a <see cref="TranscriptionWorkflowState"/>, as the
    /// recording view model publishes it.</param>
    public void Follow(string? workflowState)
    {
        var next = workflowState switch
        {
            nameof(TranscriptionWorkflowState.Recording) => LinuxOnboardingTrialState.Recording,
            nameof(TranscriptionWorkflowState.Stopping) or nameof(TranscriptionWorkflowState.Transcribing)
                => LinuxOnboardingTrialState.Transcribing,
            _ => LinuxOnboardingTrialState.Idle,
        };
        if (next == State) return;
        // A new recording starts clean, so an old text is never read as its answer.
        if (next == LinuxOnboardingTrialState.Recording) (_result, _error) = (null, null);
        State = next;
    }

    public void Complete(PortableTranscriptionResult result)
    {
        // A cancelled trial has no answer and no fault.
        if (result.Failure?.Code == PortableTranscriptionErrorCode.Cancelled) return;
        if (result.IsSuccess) (_result, _error) = (result.Text!.Trim(), null);
        else (_result, _error) = (null, result.WorkflowErrorCode == "workflow.no_speech"
            ? text("errors.noSpeechDetected")
            : result.Failure?.Message is { Length: > 0 } message ? message : text("linux.onboarding.test.failed"));
        NotifyAll();
    }

    /// <summary>The recording did not start.</summary>
    public void Fail()
    {
        (_result, _error) = (null, text("linux.onboarding.test.failed"));
        NotifyAll();
    }

    public void Clear()
    {
        (_result, _error) = (null, null);
        _state = LinuxOnboardingTrialState.Idle;
        NotifyAll();
    }

    private void NotifyAll()
    {
        foreach (var name in (string[])[nameof(State), nameof(IsRecording), nameof(IsTranscribing), nameof(HasResult),
            nameof(HasError), nameof(ButtonLabel), nameof(Heading), nameof(Body), nameof(Meta)])
            Notify(name);
    }
}
