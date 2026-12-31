using HyperWhisper.Models;
using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class ApiKeyTestTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("key test: the typed key is tested without spaces round it, and the answer is shown", () =>
        {
            foreach (var (health, text) in new[]
            {
                (ProviderHealth.Healthy, "onboarding.configure.test.healthy"),
                (ProviderHealth.Unauthorized, "onboarding.configure.test.unauthorized"),
                (ProviderHealth.Unreachable, "onboarding.configure.test.unreachable"),
                (ProviderHealth.Unknown, "onboarding.configure.test.unreachable"),
            })
            {
                string? sent = null;
                using var test = new ApiKeyTest((key, _) => { sent = key; return Task.FromResult(health); });
                test.Edit("  sk-1 ");
                test.RunAsync().GetAwaiter().GetResult();
                Equal("sk-1", sent, "key sent");
                Equal(text, test.Status?.TextKey, health.ToString());
            }
        });

        run("key test: an empty box cannot be tested", () =>
        {
            var calls = 0;
            using var test = new ApiKeyTest((_, _) => { calls++; return Task.FromResult(ProviderHealth.Healthy); });
            test.Edit("   ");
            That(!test.CanTest, "the button is on for an empty box");
            test.RunAsync().GetAwaiter().GetResult();
            Equal(0, calls, "requests");
        });

        run("key test: an edit clears the answer", () =>
        {
            using var test = new ApiKeyTest((_, _) => Task.FromResult(ProviderHealth.Healthy));
            test.Edit("sk-1");
            test.RunAsync().GetAwaiter().GetResult();
            test.Edit("sk-12");
            Equal(ProviderHealth.Unknown, test.Result, "result");
            Equal(null, test.Status, "status");
            That(test.CanTest, "the new key cannot be tested");
        });

        run("key test: an edit during a test drops the late answer", () =>
        {
            var answer = new TaskCompletionSource<ProviderHealth>();
            CancellationToken seen = default;
            using var test = new ApiKeyTest((_, ct) => { seen = ct; return answer.Task; });
            test.Edit("sk-1");
            var running = test.RunAsync();
            That(!test.CanTest, "a second test can start");
            Equal("onboarding.configure.test.testing", test.Status?.TextKey, "while it runs");
            test.Edit("sk-2");
            That(seen.IsCancellationRequested, "the old request still runs");
            answer.SetResult(ProviderHealth.Healthy);
            running.GetAwaiter().GetResult();
            Equal(ProviderHealth.Unknown, test.Result, "result");
        });

        run("key test: a request that fails says the provider could not be reached", () =>
        {
            using var test = new ApiKeyTest((_, _) => throw new InvalidOperationException());
            test.Edit("sk-1");
            test.RunAsync().GetAwaiter().GetResult();
            Equal(ProviderHealth.Unreachable, test.Result, "result");
        });
    }
}
