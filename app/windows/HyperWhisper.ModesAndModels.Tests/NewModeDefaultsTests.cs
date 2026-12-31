using HyperWhisper.Models;
using HyperWhisper.Services;
using static HyperWhisper.ModesAndModels.Tests.TestAssert;

namespace HyperWhisper.ModesAndModels.Tests;

internal static class NewModeDefaultsTests
{
    private static readonly InstalledSpeechModel Parakeet = new("parakeet", "parakeet-v3", EnglishOnly: false);
    private static readonly InstalledSpeechModel TinyEnglish = new("whisper", "tiny.en", EnglishOnly: true);

    internal static void RunAll(Action<string, Action> run)
    {
        run("new mode: signed out with a local model it starts on this PC, clean-up off", () =>
        {
            var seed = NewModeDefaults.For(signedIn: false, [Parakeet, TinyEnglish]);
            Equal(Parakeet, seed.LocalModel, "model");
            Equal("auto", seed.Language, "language");
            That(!seed.CleanUp, "clean-up is on, and Cloud clean-up needs an account");
        });

        run("new mode: an English-only model starts on English", () =>
            Equal("en", NewModeDefaults.For(signedIn: false, [TinyEnglish]).Language, "language"));

        run("new mode: signed in, or with no local model, it starts on Cloud with clean-up", () =>
        {
            foreach (var seed in new[]
            {
                NewModeDefaults.For(signedIn: true, [Parakeet]),
                NewModeDefaults.For(signedIn: false, []),
            })
            {
                Equal(null, seed.LocalModel, "model");
                Equal("auto", seed.Language, "language");
                That(seed.CleanUp, "clean-up is off");
            }
        });

        run("new mode: only an active key, or one still being checked, counts as signed in", () =>
        {
            That(NewModeDefaults.CountsAsSignedIn(LicenseStatus.Active, hasStoredKey: true), "an active key");
            That(NewModeDefaults.CountsAsSignedIn(LicenseStatus.Trial, hasStoredKey: true), "a key being checked at start-up");
            That(!NewModeDefaults.CountsAsSignedIn(LicenseStatus.Trial, hasStoredKey: false), "no key");
            That(!NewModeDefaults.CountsAsSignedIn(LicenseStatus.Active, hasStoredKey: false), "active without a readable key");
            That(!NewModeDefaults.CountsAsSignedIn(LicenseStatus.Expired, hasStoredKey: true), "an expired key");
            That(!NewModeDefaults.CountsAsSignedIn(LicenseStatus.Invalid, hasStoredKey: true), "a refused key");
        });
    }
}
