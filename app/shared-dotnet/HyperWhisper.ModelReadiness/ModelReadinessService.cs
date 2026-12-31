using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace HyperWhisper.ModelReadiness;

public sealed class ModelReadinessService
{
    /// <summary>The credential account of every row that runs on the HyperWhisper Cloud account.</summary>
    public const string AccountCredential = "LicenseKey";

    private readonly IProviderCredentialSource _credentials;
    private readonly IProviderHealthProbe _probe;
    private readonly ILocalModelReadinessSource _local;
    private readonly TimeSpan _timeout;
    // Rejected keys, each as its account and keyed digest. The digest ties the verdict to that exact
    // key, so a replaced key is never still called rejected, whichever path stored it, and a slow
    // check of the old key cannot clear or overwrite the verdict on the new one.
    private readonly ConcurrentDictionary<(string Account, string Digest), byte> _rejectedKeys = new();
    // How often each account's key was replaced. An answer about an earlier key is not published.
    private readonly Dictionary<string, int> _replacements = new(StringComparer.Ordinal);
    private readonly byte[] _digestSecret = RandomNumberGenerator.GetBytes(32);

    public ModelReadinessService(
        IProviderCredentialSource credentials,
        IProviderHealthProbe probe,
        ILocalModelReadinessSource local,
        TimeSpan? timeout = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _timeout = timeout ?? TimeSpan.FromSeconds(5);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(timeout), "Health timeout must be between zero and 30 seconds.");
    }

    public event EventHandler<ModelReadinessChangedEventArgs>? ReadinessChanged;
    public event EventHandler<string>? CredentialInvalidated;

    public async ValueTask<ModelReadiness> CheckAsync(
        ModelCapability capability,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capability);
        if (capability.Deployment == ModelDeployment.Local)
        {
            var installed = await _local.IsInstalledAsync(capability, cancellationToken).ConfigureAwait(false);
            return this.Publish(capability.Key, installed ? ReadinessState.Installed : ReadinessState.Downloadable);
        }

        var replacements = Replacements(capability.CredentialAccount);
        ModelReadiness Publish(string key, ReadinessState state, string? detail = null) =>
            this.Publish(key, state, detail, () => Replacements(capability.CredentialAccount) == replacements);

        if (capability.RequiresCredential && string.IsNullOrWhiteSpace(capability.CredentialAccount))
            return Publish(capability.Key, ReadinessState.Unsupported, "No credential mapping is available.");

        ProviderCredential credential;
        if (capability.RequiresCredential)
        {
            var stored = await _credentials.GetCredentialAsync(capability.CredentialAccount!, cancellationToken)
                .ConfigureAwait(false);
            if (stored is null || !stored.IsPresent)
                return Publish(capability.Key, ReadinessState.MissingCredential);
            credential = stored;
        }
        else
        {
            credential = new ProviderCredential(string.Empty);
        }

        // These rows run on the HyperWhisper Cloud account. The account page checks that key; no
        // provider is asked about it, as on macOS, where they are never checked either.
        if (string.Equals(capability.CredentialAccount, AccountCredential, StringComparison.Ordinal))
            return Publish(capability.Key, ReadinessState.Healthy);

        // Meta documents no content-free key validation endpoint. A saved key
        // is configured, but only the first user-requested transcription can
        // validate it. Never upload hidden audio or call the inference route
        // from a readiness screen.
        if (!CanProbe(capability))
            return Publish(capability.Key, ReadinessState.Healthy,
                "Key saved; validated on first transcription.");

        Publish(capability.Key, ReadinessState.Checking);
        var (state, detail) = await ProbeAsync(capability, credential, cancellationToken).ConfigureAwait(false);
        return Publish(capability.Key, state, detail);
    }

    /// <summary>False for a provider that can only judge a key by transcribing with it.</summary>
    public static bool CanProbe(ModelCapability capability)
        => !capability.ProviderId.Equals("meta", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Asks the provider about a key the user typed and has not saved. Nothing is stored and no row
    /// changes; <see cref="ReadinessState.Unknown"/> when the provider has no such check.
    /// </summary>
    public async ValueTask<ReadinessState> TestKeyAsync(
        ModelCapability capability, ProviderCredential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(credential);
        if (!credential.IsPresent) return ReadinessState.MissingCredential;
        if (!CanProbe(capability)) return ReadinessState.Unknown;
        return (await ProbeAsync(capability, credential, cancellationToken, keyIsSaved: false).ConfigureAwait(false)).State;
    }

    private async ValueTask<(ReadinessState State, string? Detail)> ProbeAsync(
        ModelCapability capability, ProviderCredential credential, CancellationToken cancellationToken,
        bool keyIsSaved = true)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            var response = await _probe.CheckAsync(new ProviderHealthRequest(
                capability.ProviderId, capability.ModelId, capability.Surface, credential, capability.Endpoint, keyIsSaved),
                timeout.Token).ConfigureAwait(false);
            var detail = ReadinessText.BoundAndRedact(response.Detail, credential);
            var state = response.Outcome switch
            {
                ProviderHealthOutcome.Healthy => ReadinessState.Healthy,
                ProviderHealthOutcome.Unauthorized => ReadinessState.Unauthorized,
                ProviderHealthOutcome.RateLimited => ReadinessState.RateLimited,
                ProviderHealthOutcome.Unreachable => ReadinessState.Unreachable,
                ProviderHealthOutcome.Malformed => ReadinessState.Malformed,
                ProviderHealthOutcome.Unsupported => ReadinessState.Unsupported,
                _ => ReadinessState.Unknown,
            };
            RememberVerdict(capability, credential, state);
            return (state, detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (ReadinessState.Unreachable, "Provider health check timed out.");
        }
        catch (HttpRequestException)
        {
            return (ReadinessState.Unreachable, "Provider could not be reached.");
        }
    }

    /// <summary>
    /// What is already known about the key stored under <paramref name="account"/>, with no provider
    /// request and no published event: <see cref="ReadinessState.MissingCredential"/> when none is
    /// stored, <see cref="ReadinessState.Unauthorized"/> when the last verdict a
    /// <see cref="CheckAsync"/> probe got on this same key was a rejection, and <see cref="ReadinessState.Unknown"/> otherwise. A
    /// store that could not be read is Unknown too: that is no evidence of a missing key.
    /// </summary>
    public async ValueTask<ReadinessState> KnownKeyStateAsync(
        string account,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        var read = await _credentials.ReadCredentialAsync(account, cancellationToken).ConfigureAwait(false);
        if (!read.Readable) return ReadinessState.Unknown;
        if (read.Credential is not { IsPresent: true } credential) return ReadinessState.MissingCredential;
        return _rejectedKeys.ContainsKey((account, Digest(credential)))
            ? ReadinessState.Unauthorized
            : ReadinessState.Unknown;
    }

    private void RememberVerdict(ModelCapability capability, ProviderCredential credential, ReadinessState state)
    {
        if (!capability.RequiresCredential) return;
        if (state is not (ReadinessState.Unauthorized or ReadinessState.Healthy)) return;
        var key = (capability.CredentialAccount!, Digest(credential));
        if (state == ReadinessState.Unauthorized) _rejectedKeys[key] = 0;
        else _rejectedKeys.TryRemove(key, out _);
    }

    private string Digest(ProviderCredential credential)
        => Convert.ToHexString(HMACSHA256.HashData(_digestSecret, Encoding.UTF8.GetBytes(credential.Value)));

    /// <summary>Allows a credential store to invalidate only rows backed by the changed account.</summary>
    public void NotifyCredentialChanged(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        lock (_replacements) _replacements[account] = _replacements.GetValueOrDefault(account) + 1;
        CredentialInvalidated?.Invoke(this, account);
    }

    private int Replacements(string? account)
    {
        if (account is null) return 0;
        lock (_replacements) return _replacements.GetValueOrDefault(account);
    }

    private ModelReadiness Publish(string key, ReadinessState state, string? detail = null, Func<bool>? isCurrent = null)
    {
        var readiness = new ModelReadiness(key, state, detail);
        if (isCurrent?.Invoke() == false) return readiness;
        ReadinessChanged?.Invoke(this, new ModelReadinessChangedEventArgs(readiness));
        return readiness;
    }
}
