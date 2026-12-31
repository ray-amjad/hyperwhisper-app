using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>What the key list says about a stored key, next to "Configured" (macOS APIKeysManagerModal).</summary>
internal static class StoredKeyStatus
{
    /// <param name="health">The last check of this key.</param>
    /// <param name="canBeChecked">False when the provider has no way to check a key without transcribing.</param>
    /// <returns>The text key of the note and the colour of the line.</returns>
    internal static (string NoteKey, string Brush) For(ProviderHealth health, bool canBeChecked) =>
        !canBeChecked
            ? ("provider.status.notTested", "TextSecondaryBrush")
            : health switch
            {
                ProviderHealth.Healthy => ("provider.status.valid", "SuccessBrush"),
                ProviderHealth.Unauthorized => ("provider.status.unauthorized", "ErrorBrush"),
                ProviderHealth.Unreachable => ("provider.status.unreachable", "WarningBrush"),
                ProviderHealth.Checking => ("provider.status.checking", "TextSecondaryBrush"),
                _ => ("provider.status.notTested", "TextSecondaryBrush"),
            };
}
