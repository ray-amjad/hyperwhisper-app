using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// Tests a typed API key before it is saved (macOS ProviderAPIKeySheet). An edit clears the
/// answer, and drops the answer of a test that is still running for the old text.
/// </summary>
internal sealed class ApiKeyTest(Func<string, CancellationToken, Task<ProviderHealth>> probe) : IDisposable
{
    private string _key = "";
    private CancellationTokenSource? _running;

    /// <summary>Unknown until a test has answered for the key as it is typed now.</summary>
    internal ProviderHealth Result { get; private set; } = ProviderHealth.Unknown;

    internal bool IsTesting => _running != null;
    internal bool CanTest => _key.Length > 0 && !IsTesting;

    internal event Action? Changed;

    internal void Edit(string? key)
    {
        var typed = key?.Trim() ?? "";
        if (typed == _key) return;
        _key = typed;
        Reset();
        Changed?.Invoke();
    }

    /// <summary>Never throws: a test that cannot run counts as "could not reach the provider".</summary>
    internal async Task RunAsync()
    {
        if (!CanTest) return;
        Result = ProviderHealth.Unknown;
        var run = _running = new CancellationTokenSource();
        Changed?.Invoke();

        ProviderHealth answer;
        try
        {
            answer = await probe(_key, run.Token);
        }
        catch (Exception)
        {
            answer = ProviderHealth.Unreachable;
        }

        if (!ReferenceEquals(_running, run)) return;
        _running = null;
        run.Dispose();
        Result = answer == ProviderHealth.Unknown ? ProviderHealth.Unreachable : answer;
        Changed?.Invoke();
    }

    /// <summary>The line under the key box, and the colour it has. Null when there is nothing to say.</summary>
    internal (string TextKey, string Brush)? Status => IsTesting
        ? ("onboarding.configure.test.testing", "TextSecondaryBrush")
        : Result switch
        {
            ProviderHealth.Healthy => ("onboarding.configure.test.healthy", "SuccessBrush"),
            ProviderHealth.Unauthorized => ("onboarding.configure.test.unauthorized", "ErrorBrush"),
            ProviderHealth.Unreachable => ("onboarding.configure.test.unreachable", "WarningBrush"),
            _ => null,
        };

    private void Reset()
    {
        var running = _running;
        _running = null;
        Result = ProviderHealth.Unknown;
        running?.Cancel();
        running?.Dispose();
    }

    public void Dispose() => Reset();
}
