using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Input;
using HyperWhisper.ModelReadiness;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed partial class CredentialManagementViewModel : ViewModelBase
{
    private const string Resource = "HyperWhisper";
    private readonly ICredentialStore _store;
    private CredentialAccount? _selected;
    private string _secret = string.Empty;
    public CredentialManagementViewModel(ICredentialStore store)
    {
        _store = store;
        SaveCommand = new AsyncCommand(_ => SaveAsync());
        DeleteCommand = new AsyncCommand(_ => DeleteAsync());
        Refresh();
    }
    public ObservableCollection<CredentialAccount> Items { get; } = new();
    public CredentialAccount? Selected
    {
        get => _selected;
        set
        {
            // A failed write keeps the typed key in Secret (#1388); a key typed for one account
            // must never be saved under another, so moving to a different account empties it.
            var previous = _selected?.Account;
            if (Set(ref _selected, value) && !string.Equals(previous, value?.Account, StringComparison.Ordinal))
            {
                Secret = string.Empty;
                Status.Clear();
            }
        }
    }
    public string Secret { get => _secret; set => Set(ref _secret, value); }
    public UiStatus Status { get; } = new();

    /// <summary>A key was saved or removed. The argument is its credential account.</summary>
    public event Action<string>? KeyChanged;
    public ICommand SaveCommand { get; }
    public ICommand DeleteCommand { get; }
    public void Refresh()
    {
        // Read the account before Clear(): the dialog's two-way SelectedItem binding pushes null
        // into Selected while the list is empty. Save and Delete must stay on the account they acted
        // on, or the next Delete removes a different provider's key (#2324).
        var previous = _selected?.Account;
        Items.Clear();
        foreach (var pair in Accounts)
        {
            var read = _store.Read(Resource, pair.Account);
            var present = read.IsSuccess && read.Value is { Length: > 0 } bytes;
            if (read.Value is { } sensitive) CryptographicOperations.ZeroMemory(sensitive);
            if (!present) _states.TryRemove(pair.Account, out _);
            Items.Add(new(pair.Account, pair.Name, present) { State = _states.GetValueOrDefault(pair.Account) });
        }
        Selected = Items.FirstOrDefault(item => string.Equals(item.Account, previous, StringComparison.Ordinal))
            ?? Items.FirstOrDefault();
    }
    public void SelectAccount(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        Selected = Items.FirstOrDefault(item => string.Equals(item.Account, account, StringComparison.Ordinal));
    }
    public Task SaveAsync()
    {
        if (Selected is null || string.IsNullOrWhiteSpace(Secret)) { Status.Failure("credentials.value_required", "Select a credential and enter its value."); return Task.CompletedTask; }
        var account = Selected.Account;
        var bytes = Encoding.UTF8.GetBytes(Secret.Trim());
        try
        {
            var result = _store.Write(Resource, Selected.Account, bytes);
            if (result.IsFailure) Status.Failure(result.Error!.Code, result.Error.Message);
            else
            {
                Secret = string.Empty;
                _states.TryRemove(account, out _);
                Refresh();
                Status.Success("Credential saved securely", "credentials.saved");
                KeyChanged?.Invoke(account);
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return Task.CompletedTask;
    }
    public Task DeleteAsync()
    {
        if (Selected is null) { Status.Failure("credentials.selection_required", "Select a credential."); return Task.CompletedTask; }
        var account = Selected.Account;
        var result = _store.Delete(Resource, account);
        Secret = string.Empty;
        if (result.IsFailure) Status.Failure(result.Error!.Code, result.Error.Message);
        else
        {
            Refresh();
            Status.Success("Credential deleted", "credentials.deleted");
            KeyChanged?.Invoke(account);
        }
        return Task.CompletedTask;
    }
    private static readonly (string Account, string Name)[] Accounts =
    [
        ("OpenAIApiKey", "OpenAI API key"), ("AnthropicApiKey", "Anthropic API key"),
        ("CerebrasApiKey", "Cerebras API key"), ("GroqApiKey", "Groq API key"),
        ("DeepgramApiKey", "Deepgram API key"), ("AssemblyAIApiKey", "AssemblyAI API key"),
        ("ElevenLabsApiKey", "ElevenLabs API key"), ("MistralApiKey", "Mistral API key"),
        ("SonioxApiKey", "Soniox API key"), ("GeminiApiKey", "Gemini API key"),
        ("GeminiTranscribeApiKey", "Gemini 3.5 Transcribe API key"),
        ("GrokApiKey", "SpaceXAI/Grok API key"),
        ("MetaApiKey", "Meta Model API key")
    ];
}
