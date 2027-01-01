namespace HyperWhisper.LocalPostProcessing;

/// <summary>
/// The local post-processing wire contract shared with the Windows host.
/// Prompt construction keeps dynamic context in the user message so the static
/// system prompt remains cacheable.
/// </summary>
public static class LocalPostProcessingProtocol
{
    public static string WrapTranscript(string transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        return $"--TRANSCRIPT--\n{transcript}\n--ENDTRANSCRIPT--";
    }

    public static string BuildUserMessage(string dynamicSystemInfo, string transcript)
    {
        ArgumentNullException.ThrowIfNull(dynamicSystemInfo);
        ArgumentNullException.ThrowIfNull(transcript);
        return dynamicSystemInfo + "\n\n" + WrapTranscript(transcript);
    }
}
