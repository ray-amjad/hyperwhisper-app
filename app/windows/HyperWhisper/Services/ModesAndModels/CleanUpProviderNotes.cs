using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>
/// The two notes under clean-up with "Your provider" in the mode editor (macOS
/// ModePostProcessingSettings): the key does not work, and where the text goes.
/// </summary>
internal readonly record struct CleanUpProviderNotes(bool NeedsKey, bool Privacy)
{
    /// <param name="usesOwnProvider">Clean-up is on, with a built-in provider and the user's own key.</param>
    /// <param name="keyWasRefused">The last check that got an answer refused the key.</param>
    internal static CleanUpProviderNotes For(bool usesOwnProvider, bool hasKey, bool keyWasRefused) =>
        usesOwnProvider ? new(NeedsKey: !hasKey || keyWasRefused, Privacy: true) : default;

    /// <summary>
    /// Whether the key counts as refused after a check. A check that is running, or that got no
    /// answer, changes nothing, so the note does not flicker.
    /// </summary>
    internal static bool Refused(bool before, ProviderHealth health) => health switch
    {
        ProviderHealth.Unauthorized => true,
        ProviderHealth.Healthy => false,
        _ => before,
    };
}
