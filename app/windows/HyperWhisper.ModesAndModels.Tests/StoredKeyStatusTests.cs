using HyperWhisper.Models;
using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class StoredKeyStatusTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("key list: only an accepted key is green, and a refused one is red", () =>
        {
            Equal(("provider.status.valid", "SuccessBrush"), StoredKeyStatus.For(ProviderHealth.Healthy, true), "accepted");
            Equal(("provider.status.unauthorized", "ErrorBrush"), StoredKeyStatus.For(ProviderHealth.Unauthorized, true), "refused");
            foreach (var health in new[] { ProviderHealth.Unknown, ProviderHealth.Checking, ProviderHealth.Unreachable })
                That(StoredKeyStatus.For(health, true).Brush != "SuccessBrush", $"{health} is green");
        });

        run("key list: a key that cannot be checked says so", () =>
            Equal("provider.status.notTested", StoredKeyStatus.For(ProviderHealth.Healthy, false).NoteKey, "note"));
    }
}
