using System.Globalization;

namespace HyperWhisper.PortableApplication;

/// <summary>
/// What the mode editor says about a transcription model used with the user's own API key: one
/// sentence, the vendor's price per minute, and whether it is a usual choice. The rows are the ones
/// macOS shows (CloudTranscriptionCatalog.swift); a test compares the two lists.
/// </summary>
public static class CloudModelNotes
{
    /// <param name="Provider">The provider's key in the shared models catalog.</param>
    /// <param name="DollarsPerMinute">Null when the vendor does not charge by audio time.</param>
    public sealed record Note(string Provider, string ModelId, string Description, bool IsPopular, double? DollarsPerMinute)
    {
        /// <summary>"Description - $0.0045/min", as macOS writes it. English on every platform.</summary>
        public string Text => string.Join(" - ", new[]
        {
            Description,
            DollarsPerMinute is { } price ? price.ToString("'$'0.0000'/min'", CultureInfo.InvariantCulture) : string.Empty,
        }.Where(part => part.Length > 0));
    }

    public static IReadOnlyList<Note> All { get; } =
    [
        new("openai", "gpt-4o-mini-transcribe-2025-12-15", "Latest dated snapshot of GPT-4o Mini Transcribe. Lowest word error rate among OpenAI transcription models.", false, 0.003),
        new("openai", "gpt-4o-transcribe", "Advanced speech-to-text powered by GPT-4o. Deprecated by OpenAI — retires 2027-02-26, use GPT Transcribe.", false, 0.006),
        new("openai", "gpt-4o-mini-transcribe", "Fast speech-to-text powered by GPT-4o Mini. Deprecated by OpenAI — retires 2027-02-26, use the 2025-12-15 snapshot.", false, 0.003),
        new("openai", "whisper-1", "General-purpose speech recognition model. Deprecated by OpenAI — retires 2027-02-26, use GPT Transcribe.", false, 0.006),
        new("openai", "gpt-transcribe", "OpenAI's flat-rate transcription model billed per audio minute.", true, 0.0045),
        new("groq", "whisper-large-v3-turbo", "Groq's ultra-fast Whisper implementation. Optimized for speed with high accuracy. Excellent for real-time transcription.", true, 0.00066667),
        new("groq", "whisper-large-v3", "Groq's standard Whisper v3 model. High accuracy with good performance.", false, 0.00185),
        new("deepgram", "nova-3-general", "The leading model for general transcription from Deepgram.", true, 0.0043),
        new("deepgram", "nova-3-medical", "Optimized audio with medical oriented vocabulary.", false, 0.0043),
        new("deepgram", "nova-2-general", "General-purpose transcription with high accuracy for diverse audio sources.", false, 0.0043),
        new("deepgram", "nova-2-medical", "Medical domain vocabulary for clinical conversations and healthcare settings.", true, 0.0043),
        new("assemblyAI", "dictation", "", true, 0.01033333),
        new("assemblyAI", "universal-2", "Multi-language model supporting 99 languages with automatic detection. Supports keyterms prompting (up to 200 terms).", true, 0.0025),
        new("assemblyAI", "universal-3-5-pro", "AssemblyAI's most accurate model. Natively covers 18 languages. Keyterms prompting up to 1000 terms.", true, 0.0035),
        new("assemblyAI", "universal-2-medical", "Universal-2 with Medical Mode add-on for clinical/medical vocabulary. Limited to English, Spanish, German, and French. Billed as a separate add-on on top of Universal-2 pricing.", false, 0.0025),
        new("assemblyAI", "universal-3-5-pro-medical", "Universal-3.5 Pro with Medical Mode add-on for clinical/medical vocabulary. Limited to English, Spanish, German, and French. Billed as a separate add-on on top of Universal-3.5 Pro pricing.", false, 0.0035),
        new("assemblyAI", "assemblyai-stt-3-7", "AssemblyAI's newest flagship model. Natively covers 32 languages. Keyterms prompting up to 1000 terms.", false, null),
        new("assemblyAI", "assemblyai-stt-3-7-medical", "STT-3.7 with Medical Mode add-on for clinical/medical vocabulary. Limited to English, Spanish, German, and French. Medical add-on billed separately.", false, null),
        new("elevenLabs", "scribe_v2", "ElevenLabs' latest Scribe model with improved accuracy. Supports custom vocabulary with keyterm prompting.", true, null),
        new("elevenLabs", "scribe_v2_medical", "Scribe v2 tuned for clinical audio. Keyterm prompting highlights drug names and medical phrases. Same rate as Scribe v2.", false, null),
        new("elevenLabs", "scribe_v3", "ElevenLabs' newest Scribe model. Supports custom vocabulary with keyterm prompting.", false, null),
        new("mistral", "voxtral-mini-latest", "Mistral's state-of-the-art transcription model. Faster and more accurate than Whisper large-v3.", true, 0.003),
        new("mistral", "voxtral-small-transcribe-3", "Mistral's larger Voxtral 3 transcription model, 53 languages. Supports custom vocabulary with context bias.", false, null),
        new("soniox", "stt-async-v6", "Soniox's latest async batch transcription model with 60+ supported languages.", true, null),
        new("gemini", "gemini-3.8-flash", "Google's current Flash model and the default for new keys. Supports custom vocabulary via prompting.", true, null),
        new("gemini", "gemini-2.5-flash-lite", "Cheapest Gemini option for high-volume transcription. Good accuracy at minimal cost.", true, null),
        new("gemini", "gemini-3.1-flash-lite", "Latest generation lightweight Gemini model. Fast and cost-effective transcription.", false, null),
        new("gemini", "gemini-3.1-pro-preview", "Latest generation Gemini Pro model. Highest quality transcription with preview access.", false, null),
        new("geminiTranscribe", "gemini-3.5-transcribe", "Google's dedicated speech-to-text model. Supports custom vocabulary for exact spellings of names and jargon.", false, null),
        new("microsoftAzureSpeech", "mai-transcribe-2", "Microsoft's 60-language transcription model with contextual biasing.", true, 0.00166667),
        new("microsoftAzureSpeech", "mai-transcribe-1.5", "Microsoft's 42-language transcription model with contextual biasing.", true, 0.006),
        new("googleSpeech", "chirp_3", "Google's latest multilingual speech model with phrase adaptation.", true, 0.016),
        new("grok", "grok-voice-transcribe-2.0", "SpaceXAI's speech-to-text model — auto-detects the language and follows a mid-recording switch.", true, null),
        new("meta", "muse-voice-transcribe-1.0", "Meta Muse batch transcription using your Meta Model API key", true, null),
    ];

    /// <param name="modeProvider">The provider id a mode stores.</param>
    public static Note? For(string? modeProvider, string? modelId) =>
        ModeLanguages.VendorForMode(modeProvider) is { } vendor
            ? All.FirstOrDefault(note => note.Provider == vendor.CatalogKey
                && string.Equals(note.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            : null;
}
