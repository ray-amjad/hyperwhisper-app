using System.Collections.Concurrent;
using HyperWhisper.ModelReadiness;

namespace HyperWhisper.PortableApplication.ViewModels;

/// <summary>
/// The library's own look at the user's API keys, as macOS does it (ModelLibraryView.onAppear,
/// CloudProviderHealthManager.refreshAll): each saved key is checked once when the page opens, and
/// its answer goes to every row that runs on it.
/// </summary>
public sealed partial class ModelLibraryViewModel
{
    /// <summary>How long an answer counts, as on macOS (CloudProviderHealthManager.cacheTTL).</summary>
    public static readonly TimeSpan KeyCheckLifetime = TimeSpan.FromSeconds(60);

    /// <summary>When a key was last asked about, and the way to stop asking once it is replaced.</summary>
    private sealed record KeyCheck(DateTimeOffset At, CancellationTokenSource Replaced);

    private readonly ConcurrentDictionary<string, KeyCheck> _keyChecks = new(StringComparer.Ordinal);

    /// <summary>The clock behind <see cref="KeyCheckLifetime"/>. Tests move it.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>What is known about one key changed: its credential account and the new state.</summary>
    public event Action<string, ReadinessState>? KeyStateChanged;

    /// <summary>
    /// Checks every key whose answer is missing or old. A provider without a saved key is not asked.
    /// Never throws: what went wrong is the state of the rows.
    /// </summary>
    public async Task CheckKeysAsync(CancellationToken cancellationToken = default)
    {
        if (_readiness is not { } readiness) return;
        var now = Clock.GetUtcNow();
        var due = _allItems
            .Where(item => item is { IsLocal: false, IsCustomEndpoint: false, CredentialAccount: not null })
            // A provider's speech row first: the core owns its health check.
            .OrderBy(item => item.IsVoiceModel ? 0 : 1)
            .DistinctBy(item => item.CredentialAccount)
            .Where(item => !_keyChecks.TryGetValue(item.CredentialAccount!, out var last) || now - last.At >= KeyCheckLifetime)
            // Kept before the first answer, so a second visit does not ask again meanwhile.
            .Select(item => (item.Capability, Check: _keyChecks[item.CredentialAccount!] =
                new(now, new CancellationTokenSource())))
            .ToArray();
        // The credential store answers synchronously, so the reads leave the UI thread.
        await Task.WhenAll(due.Select(item => Task.Run(async () =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, item.Check.Replaced.Token);
            try { await readiness.CheckAsync(item.Capability, stop.Token); }
            catch (Exception)
            {
                _keyChecks.TryRemove(new(item.Capability.CredentialAccount!, item.Check));
            }
        }, CancellationToken.None)));
    }

    /// <summary>
    /// Asks the provider behind <paramref name="account"/> about <paramref name="key"/>, which was
    /// typed and not saved. Without one the saved key is asked about, and its rows and its line in
    /// the key list show the answer.
    /// </summary>
    public async Task<ReadinessState> TestKeyAsync(string account, string? key, CancellationToken cancellationToken)
    {
        if (_readiness is not { } readiness) return ReadinessState.Unknown;
        if (_allItems.Where(item => item is { IsLocal: false, IsCustomEndpoint: false } && item.CredentialAccount == account)
            .OrderBy(item => item.IsVoiceModel ? 0 : 1).FirstOrDefault()?.Capability is not { } capability)
            return ReadinessState.Unknown;
        return await Task.Run(async () => !string.IsNullOrWhiteSpace(key)
            ? await readiness.TestKeyAsync(capability, new ProviderCredential(key.Trim()), cancellationToken)
            : (await readiness.CheckAsync(capability, cancellationToken)).State, cancellationToken);
    }

    /// <summary>The next visit asks again, and the answer about a replaced key is not waited for.</summary>
    private void ForgetKeyCheck(string account, bool replaced = false)
    {
        if (_keyChecks.TryRemove(account, out var check) && replaced) check.Replaced.Cancel();
    }

    private void ApplyReadiness(HyperWhisper.ModelReadiness.ModelReadiness readiness)
    {
        if (_allItems.FirstOrDefault(item => item.Id == readiness.CapabilityKey) is not { } checkedRow) return;
        if (checkedRow.IsLocal || checkedRow.IsCustomEndpoint || checkedRow.CredentialAccount is not { } account)
        {
            checkedRow.ApplyReadiness(readiness);
            return;
        }
        // A key that is not there may be saved any moment, and the account key costs no request.
        if (readiness.State == ReadinessState.MissingCredential || account == ModelReadinessService.AccountCredential)
            ForgetKeyCheck(account);
        foreach (var row in _allItems.Where(item => item is { IsLocal: false, IsCustomEndpoint: false }
            && string.Equals(item.CredentialAccount, account, StringComparison.Ordinal)))
            row.ApplyReadiness(readiness);
        KeyStateChanged?.Invoke(account, readiness.State);
    }
}
