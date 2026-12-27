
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

    /// <summary>
    /// Raised by every <see cref="Failure"/>, once the code and message are both written. PropertyChanged
    /// says nothing when the same failure is written again, so what must act per failure listens here (#1272).
    /// </summary>
    public event EventHandler? FailureWritten;

    public void Busy(string message) { IsBusy = true; ErrorCode = null; Message = message; }
    public void Success(string message) { IsBusy = false; ErrorCode = null; Message = message; }
    public void Failure(string code, string message)
    {
        IsBusy = false; ErrorCode = code; Message = message;
        FailureWritten?.Invoke(this, EventArgs.Empty);
    }
    public void Clear() { IsBusy = false; ErrorCode = null; Message = string.Empty; }
}
