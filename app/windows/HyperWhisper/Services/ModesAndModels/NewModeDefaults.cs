using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>A local speech model that is installed and runs on this PC.</summary>
internal sealed record InstalledSpeechModel(string Engine, string ModelId, bool EnglishOnly);

/// <summary>What the editor opens a new mode on. No model means HyperWhisper Cloud.</summary>
internal sealed record NewModeSeed(InstalledSpeechModel? LocalModel, string Language, bool CleanUp);

/// <summary>The seeds of a new mode (macOS ModeEditorDefaults).</summary>
internal static class NewModeDefaults
{
    /// <summary>
    /// Whether this PC counts as signed in to HyperWhisper Cloud. Trial with a stored key is
    /// the short time after start-up in which the key is still being checked.
    /// </summary>
    internal static bool CountsAsSignedIn(LicenseStatus status, bool hasStoredKey) =>
        hasStoredKey && status is (LicenseStatus.Active or LicenseStatus.Trial);

    /// <summary>
    /// HyperWhisper Cloud needs an account key on every request. Without one, a new mode opens
    /// on the first installed local model, with clean-up off, so its first dictation works.
    /// With one, or with no local model, it opens on HyperWhisper Cloud.
    /// </summary>
    /// <param name="signedIn"><see cref="CountsAsSignedIn"/>.</param>
    /// <param name="installed">In the order they are offered: Parakeet and its family, then Whisper.</param>
    internal static NewModeSeed For(bool signedIn, IReadOnlyList<InstalledSpeechModel> installed)
    {
        if (signedIn || installed.Count == 0) return new NewModeSeed(null, "auto", CleanUp: true);

        var model = installed[0];
        return new NewModeSeed(model, model.EnglishOnly ? "en" : "auto", CleanUp: false);
    }
}
