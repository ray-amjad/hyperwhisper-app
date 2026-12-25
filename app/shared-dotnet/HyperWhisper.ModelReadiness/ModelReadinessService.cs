using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace HyperWhisper.ModelReadiness;

public sealed class ModelReadinessService
{
    private readonly IProviderCredentialSource _credentials;
    private readonly IProviderHealthProbe _probe;
    private readonly ILocalModelReadinessSource _local;
    private readonly TimeSpan _timeout;
    // Account -> keyed digest of the key its provider last rejected. The digest ties the verdict to
    // that exact key, so a replaced key is never still called rejected, whichever path stored it.
    private readonly ConcurrentDictionary<string, byte[]> _rejectedKeys = new(StringComparer.Ordinal);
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
            return Publish(capability.Key, installed ? ReadinessState.Installed : ReadinessState.Downloadable);
        }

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

        // Meta documents no content-free key validation endpoint. A saved key
        // is configured, but only the first user-requested transcription can
        // validate it. Never upload hidden audio or call the inference route
        // from a readiness screen.
        if (capability.ProviderId.Equals("meta", StringComparison.OrdinalIgnoreCase))
            return Publish(capability.Key, ReadinessState.Healthy,
                "Key saved; validated on first transcription.");

        Publish(capability.Key, ReadinessState.Checking);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            var response = await _probe.CheckAsync(new ProviderHealthRequest(
                capability.ProviderId, capability.ModelId, capability.Surface, credential, capability.Endpoint),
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
            return Publish(capability.Key, state, detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Publish(capability.Key, ReadinessState.Unreachable, "Provider health check timed out.");
        }
        catch (HttpRequestException)
        {
            return Publish(capability.Key, ReadinessState.Unreachable, "Provider could not be reached.");
        }
    }

    /// <summary>
    /// What is already known about the key stored under <paramref name="account"/>, with no provider
    /// request and no published event: <see cref="ReadinessState.MissingCredential"/> when none is
    /// stored, <see cref="ReadinessState.Unauthorized"/> when the last <see cref="CheckAsync"/>
    /// probe saw this same key rejected, and <see cref="ReadinessState.Unknown"/> otherwise. A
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
        return _rejectedKeys.TryGetValue(account, out var rejected)
            && CryptographicOperations.FixedTimeEquals(rejected, Digest(credential))
                ? ReadinessState.Unauthorized
                : ReadinessState.Unknown;
    }

    private void RememberVerdict(ModelCapability capability, ProviderCredential credential, ReadinessState state)
    {
        if (!capability.RequiresCredential) return;
        if (state == ReadinessState.Unauthorized) _rejectedKeys[capability.CredentialAccount!] = Digest(credential);
        else if (state == ReadinessState.Healthy) _rejectedKeys.TryRemove(capability.CredentialAccount!, out _);
    }

    private byte[] Digest(ProviderCredential credential)
        => HMACSHA256.HashData(_digestSecret, Encoding.UTF8.GetBytes(credential.Value));

    /// <summary>Allows a credential store to invalidate only rows backed by the changed account.</summary>
    public void NotifyCredentialChanged(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        CredentialInvalidated?.Invoke(this, account);
    }

    private ModelReadiness Publish(string key, ReadinessState state, string? detail = null)
    {
        var readiness = new ModelReadiness(key, state, detail);
        ReadinessChanged?.Invoke(this, new ModelReadinessChangedEventArgs(readiness));
        return readiness;
    }
}
