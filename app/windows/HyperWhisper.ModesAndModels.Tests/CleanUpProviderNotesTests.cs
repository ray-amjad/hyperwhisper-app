using HyperWhisper.Models;
using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class CleanUpProviderNotesTests
{
    internal static void RunAll(Action<string, Action> run)
    {
        run("clean-up provider: a missing key and a refused key both ask for a working one", () =>
        {
            That(CleanUpProviderNotes.For(true, hasKey: false, keyWasRefused: false).NeedsKey, "missing");
            That(CleanUpProviderNotes.For(true, hasKey: true, keyWasRefused: true).NeedsKey, "refused");
            That(!CleanUpProviderNotes.For(true, hasKey: true, keyWasRefused: false).NeedsKey, "a key that was not refused");
        });

        run("clean-up provider: the privacy note is only for the user's own provider", () =>
        {
            That(CleanUpProviderNotes.For(true, true, false).Privacy, "own provider");
            Equal(default, CleanUpProviderNotes.For(false, hasKey: false, keyWasRefused: true), "Cloud, on-device or an endpoint");
        });

        run("clean-up provider: only an answer changes the verdict", () =>
        {
            That(CleanUpProviderNotes.Refused(false, ProviderHealth.Unauthorized), "refused");
            That(!CleanUpProviderNotes.Refused(true, ProviderHealth.Healthy), "accepted");
            foreach (var health in new[] { ProviderHealth.Checking, ProviderHealth.Unknown, ProviderHealth.Unreachable })
            {
                That(CleanUpProviderNotes.Refused(true, health), $"{health} cleared the refusal");
                That(!CleanUpProviderNotes.Refused(false, health), $"{health} became a refusal");
            }
        });
    }
}
