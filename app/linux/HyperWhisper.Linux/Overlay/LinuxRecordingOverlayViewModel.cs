using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace HyperWhisper.Linux.Overlay;

public sealed class LinuxRecordingOverlayViewModel : INotifyPropertyChanged
{
    private LinuxRecordingOverlaySnapshot _snapshot = HiddenSnapshot;

    public event PropertyChangedEventHandler? PropertyChanged;
    public LinuxRecordingOverlaySnapshot Snapshot => _snapshot;
    public LinuxRecordingOverlayState State => _snapshot.State;
    public bool IsVisible => _snapshot.IsVisible;
    public string StatusText => _snapshot.StatusText;
    public string ModeText => _snapshot.ModeText;
    public string DurationText => _snapshot.DurationText;
    public double AudioLevel => _snapshot.AudioLevel;
    /// <summary>"Copied!" for a moment, then "Copy".</summary>
    public string CopyText => _snapshot.CopyText;
    /// <summary>The text is on the clipboard and nowhere else.</summary>
    public bool IsNotPasted => IsCopied || IsSecureField;
    public bool IsRetry => State == LinuxRecordingOverlayState.Retry;
    /// <summary>The live face's status line is the "No sound from {mic}" warning (#2411).</summary>
    public bool IsMicSilent => _snapshot.MicSilent;
    public string StatusForeground => _snapshot.MicSilent ? MicSilentForeground : "#E6FFFFFF";
    internal const string MicSilentForeground = "#FFFFC107";
    public bool IsRecording => State == LinuxRecordingOverlayState.Recording;
    public bool IsTranscribing => State == LinuxRecordingOverlayState.Transcribing;
    public bool IsPasted => State == LinuxRecordingOverlayState.Pasted;
    public bool IsCopied => State == LinuxRecordingOverlayState.Copied;
    public bool IsSecureField => State == LinuxRecordingOverlayState.SecureField;
    public bool IsCancelConfirmation => State == LinuxRecordingOverlayState.CancelConfirmation;
    public bool IsError => State == LinuxRecordingOverlayState.Error;
    public bool IsModeChanged => State == LinuxRecordingOverlayState.ModeChanged;
    public bool IsCancelled => State == LinuxRecordingOverlayState.Cancelled;

    internal static LinuxRecordingOverlaySnapshot HiddenSnapshot =>
        new(LinuxRecordingOverlayState.Hidden, false, string.Empty, string.Empty, "00:00");

    internal void Apply(LinuxRecordingOverlaySnapshot snapshot)
    {
        if (_snapshot == snapshot) return;
        _snapshot = snapshot;
        OnPropertyChanged(nameof(Snapshot));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ModeText));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(AudioLevel));
        OnPropertyChanged(nameof(CopyText));
        OnPropertyChanged(nameof(IsNotPasted));
        OnPropertyChanged(nameof(IsRetry));
        OnPropertyChanged(nameof(IsMicSilent));
        OnPropertyChanged(nameof(StatusForeground));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsTranscribing));
        OnPropertyChanged(nameof(IsPasted));
        OnPropertyChanged(nameof(IsCopied));
        OnPropertyChanged(nameof(IsSecureField));
        OnPropertyChanged(nameof(IsCancelConfirmation));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsModeChanged));
        OnPropertyChanged(nameof(IsCancelled));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
