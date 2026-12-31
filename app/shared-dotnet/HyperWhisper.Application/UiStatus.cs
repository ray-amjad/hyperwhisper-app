
namespace HyperWhisper.PortableApplication.ViewModels;

public sealed class UiStatus : ViewModelBase
{
    private bool _isBusy;
    private string _message = "Ready";
    private string? _errorCode;
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string? ErrorCode { get => _errorCode; private set { if (Set(ref _errorCode, value)) Notify(nameof(HasError)); } }
    public bool HasError => ErrorCode != null;
    /// <summary>The last failure before translation, for the log: support reads English.</summary>
    public string? FailureMessage { get; private set; }

    /// <summary>
    /// Raised by every <see cref="Failure"/>, once the code and message are both written. PropertyChanged
    /// says nothing when the same failure is written again, so what must act per failure listens here (#1272).
    /// </summary>
    public event EventHandler? FailureWritten;

    /// <summary>The head can translate a status code while retaining the original message as a fallback.</summary>
    public Func<string, string, string>? Localize { get; set; }
    private string Text(string? code, string message) => code is null ? message : Localize?.Invoke(code, message) ?? message;

    public void Busy(string message, string? code = null) { IsBusy = true; ErrorCode = null; Message = Text(code, message); }
    public void Success(string message, string? code = null) { IsBusy = false; ErrorCode = null; Message = Text(code, message); }
    public void Failure(string code, string message, string? detail = null)
    {
        IsBusy = false; ErrorCode = code; FailureMessage = message;
        Message = Text(code, message) + (detail is null ? "" : " " + detail);
        FailureWritten?.Invoke(this, EventArgs.Empty);
    }
    public void Clear() { IsBusy = false; ErrorCode = null; Message = string.Empty; }
}
