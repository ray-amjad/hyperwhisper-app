using HyperWhisper.ModelReadiness;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>One line of the key list: a provider, whether its key is saved, and what is known about it.</summary>
public sealed class CredentialAccount(string account, string displayName, bool isPresent) : ViewModelBase
{
    private ReadinessState _state;

    public string Account { get; } = account;
    public string DisplayName { get; } = displayName;
    public bool IsPresent { get; } = isPresent;

    /// <summary>The provider's last answer about the saved key; Unknown until it was asked.</summary>
    public ReadinessState State
    {
        get => _state;
        internal set { if (Set(ref _state, value)) Notify(nameof(Badge)); }
    }

    /// <summary>Meta has no way to check a key without transcribing, so its line only says "Saved".</summary>
    public bool CanTest => Account != "MetaApiKey";

    /// <summary>What the line says at its end.</summary>
    public CredentialBadge Badge => !IsPresent ? CredentialBadge.NotSet : !CanTest ? CredentialBadge.Saved : State switch
    {
        ReadinessState.Healthy => CredentialBadge.Valid,
        ReadinessState.Unauthorized => CredentialBadge.Invalid,
        ReadinessState.Checking => CredentialBadge.Checking,
        ReadinessState.Unreachable or ReadinessState.RateLimited or ReadinessState.Malformed => CredentialBadge.Unreachable,
        _ => CredentialBadge.Untested,
    };
}

public enum CredentialBadge { NotSet, Saved, Untested, Checking, Valid, Invalid, Unreachable }

public sealed partial class CredentialManagementViewModel
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ReadinessState> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// Asks the provider about a key before it is saved: credential account, and the typed key, or
    /// null for the saved one. Null where nothing can ask.
    /// </summary>
    public Func<string, string?, CancellationToken, Task<ReadinessState>>? KeyTester { get; set; }

    /// <summary>A provider answered about a key. The list keeps the answer until the key changes.</summary>
    public void ApplyKeyState(string account, ReadinessState state)
    {
        // "Missing" is what the store says, and Refresh reads the store itself.
        if (state == ReadinessState.MissingCredential) state = ReadinessState.Unknown;
        if (Items.FirstOrDefault(item => string.Equals(item.Account, account, StringComparison.Ordinal))
            is not { IsPresent: true } item) return;
        _states[account] = state;
        item.State = state;
    }
}
