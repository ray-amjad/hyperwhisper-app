namespace HyperWhisper.Services.AppShell;

/// <summary>
/// Whether Home warns that the selected mode cannot run, as macOS's shouldShowAPIKeyPrompt:
/// only a missing key for the speech provider blocks a dictation. A missing text clean-up key
/// does not, and HyperWhisper Cloud needs an account, not a key.
/// </summary>
public static class MissingKeyNotice
{
    /// <summary>The provider whose key is missing, or null when there is nothing to warn about.</summary>
    public static string? Provider(bool isCloudMode, bool needsOwnKey, bool hasKey, string providerName) =>
        isCloudMode && needsOwnKey && !hasKey ? providerName : null;
}
