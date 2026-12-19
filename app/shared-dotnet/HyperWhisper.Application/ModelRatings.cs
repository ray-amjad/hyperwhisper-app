using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;

namespace HyperWhisper.PortableApplication;

/// <summary>A model's (speed, accuracy) pair, each 1-5, as the Model Library gauges draw it.</summary>
public readonly record struct ModelRating(int Speed, int Accuracy);

/// <summary>
/// The measured speed/accuracy ratings behind the Model Library's "Speed / Accuracy" column.
///
/// Every bar comes from one benchmark run. Local speech models were measured on an 8 GB
/// Apple-silicon MacBook over public read-speech clips (FLEURS + LibriSpeech): speed is the
/// real-time factor, accuracy the English word error rate, each laid out on a log scale from
/// best to worst and cut into five equal bands (5 = best). Cloud speech models are placed on
/// the same scale from an earlier internal sweep or published Artificial Analysis / Open ASR
/// leaderboard figures; text clean-up models from an internal clean-up test. The Windows-only
/// Nemotron streaming checkpoint was measured on a Windows PC with an 8 GB RTX 4060 and
/// converted to the Mac scale by the measured Mac/Windows speed ratio. Rows marked
/// "not measured" (<see cref="PostProcessingNotMeasured"/>, <see cref="CloudSpeedNotMeasured"/>)
/// could not be scored and keep their previous bars.
///
/// This is the SHARED copy, read by the Linux head. The Windows head still compiles its own
/// private dictionaries in app/windows/HyperWhisper/Services/ModelLibraryManager.cs, and macOS
/// has its own in app/macos/hyperwhisper/Managers/ModelLibraryManager.swift. The shared
/// Application tests (ModelRatingsTests) parse the Windows source and pin it equal to this
/// file, so change a number in all three places together.
///
/// FOUR tables, not one, and the split is load-bearing: several ids appear in both
/// <see cref="Cloud"/> and <see cref="PostProcessing"/> with DIFFERENT values
/// (gemini-2.5-flash-lite, gemini-3.1-pro-preview, gemini-3.1-flash-lite), because a model
/// that transcribes well does not necessarily clean text up well. Merging the dictionaries
/// would silently corrupt them.
/// </summary>
public static class ModelRatings
{
    /// <summary>The rating an unmeasured model gets: "average, unmeasured".</summary>
    public static readonly ModelRating Default = new(3, 3);

    /// <summary>
    /// Parakeet's fallback is deliberately NOT <see cref="Default"/>. Every model on this
    /// runtime is a fast transducer, so an unmeasured one is far likelier to be a 5 for speed
    /// than a 3. Mirrors ModelLibraryManager.cs:132.
    /// </summary>
    public static readonly ModelRating ParakeetDefault = new(5, 3);

    public static readonly IReadOnlyDictionary<string, ModelRating> Cloud =
        new Dictionary<string, ModelRating>(StringComparer.Ordinal)
        {
            // OpenAI
            ["gpt-4o-mini-transcribe-2025-12-15"] = new(3, 3),
            ["gpt-4o-transcribe"]                 = new(3, 2),
            ["gpt-4o-mini-transcribe"]            = new(3, 3),
            ["whisper-1"]                         = new(3, 5),
            ["gpt-transcribe"]                    = new(3, 5),
            ["gpt-live-transcribe"]               = new(3, 5), // proxy: GPT Transcribe
            // Groq
            ["whisper-large-v3-turbo"]            = new(4, 3),
            ["whisper-large-v3"]                  = new(4, 3),
            // Deepgram
            ["nova-3-general"]                    = new(3, 4),
            ["nova-3-medical"]                    = new(3, 3),
            // AssemblyAI
            ["dictation"]                         = new(3, 5), // proxy: Universal-3.5 Pro
            ["universal-2"]                       = new(3, 4),
            ["universal-2-medical"]               = new(2, 4),
            ["assemblyai-stt-3-7"]                = new(3, 5),
            ["assemblyai-stt-3-7-medical"]        = new(3, 5), // proxy: STT-3.7
            // ElevenLabs
            ["scribe_v2"]                         = new(3, 5),
            ["scribe_v2_medical"]                 = new(3, 5), // proxy: Scribe v2
            ["scribe_v3"]                         = new(3, 5),
            // Mistral
            // Soniox
            ["stt-async-v6"]                      = new(3, 5), // proxy: Soniox v5 async
            // Gemini
            ["gemini-3.8-flash"]                  = new(2, 5), // proxy: Gemini 3 Flash
            ["gemini-2.5-flash-lite"]             = new(2, 4),
            // gemini-2.5-pro / gemini-2.5-flash voice rows removed (#3009); a saved
            // gemini-2.5-flash id aliases to gemini-3.8-flash.
            ["gemini-3.1-flash-lite"]             = new(3, 4),
            ["gemini-3.6-flash"]                  = new(2, 5), // proxy: Gemini 3 Flash
            ["gemini-3.1-pro-preview"]            = new(1, 5),
            ["gemini-3.5-transcribe"]             = new(3, 5),
            // HyperWhisper Cloud routed tiers (Azure MAI / Google Chirp)
            ["mai-transcribe-2"]                  = new(3, 5),
            ["chirp_3"]                           = new(2, 4),
            // xAI
            ["grok-voice-transcribe-2.0"]         = new(3, 5),
            // Meta Muse: accuracy from the Open ASR leaderboard; no published speed,
            // so speed is NOT MEASURED and stays at the (3) default.
            ["muse-voice-transcribe-1.0"]         = new(3, 4),
            // Linux-only live rows. "default" is the HyperWhisper Cloud live route
            // (Deepgram Nova-3 tier); the ElevenLabs realtime row takes Scribe v2's bars.
            ["default"]                           = new(3, 4), // proxy: Nova-3
            ["scribe_v2_realtime"]                = new(3, 5), // proxy: Scribe v2
        };

    public static readonly IReadOnlyDictionary<string, ModelRating> Whisper =
        new Dictionary<string, ModelRating>(StringComparer.Ordinal)
        {
            ["tiny"]           = new(5, 1),
            ["tiny.en"]        = new(5, 1),
            ["base"]           = new(4, 1),
            ["base.en"]        = new(4, 2),
            ["small"]          = new(3, 2),
            ["small.en"]       = new(3, 3),
            ["medium"]         = new(2, 3),
            ["medium.en"]      = new(2, 3),
            ["large-v2"]       = new(2, 4),
            ["large-v3"]       = new(2, 5),
            ["large-v3-turbo"] = new(2, 3),
        };

    public static readonly IReadOnlyDictionary<string, ModelRating> Parakeet =
        new Dictionary<string, ModelRating>(StringComparer.Ordinal)
        {
            ["parakeet-v2"] = new(5, 4),
            ["parakeet-v3"] = new(5, 4),
            ["qwen3-asr-0.6b"] = new(2, 3),
            // Streaming 560 ms checkpoint: measured on a Windows PC with an 8 GB
            // RTX 4060 and converted to the Mac speed scale by the measured
            // Mac/Windows speed ratio.
            ["nemotron-3.5-ml-560ms"] = new(5, 1),
        };

    public static readonly IReadOnlyDictionary<string, ModelRating> PostProcessing =
        new Dictionary<string, ModelRating>(StringComparer.Ordinal)
        {
            ["hyperwhisper-cloud"]                            = new(5, 1), // routes to Cerebras GPT OSS 120B
            ["gpt-4.1"]                                       = new(4, 5),
            ["gpt-5.1"]                                       = new(4, 5),
            ["gpt-4.1-mini"]                                  = new(4, 5),
            ["gpt-5.2"]                                       = new(5, 4),
            ["gpt-5.4"]                                       = new(4, 4),
            ["gpt-5.4-nano"]                                  = new(4, 4),
            ["gpt-5.4-mini"]                                  = new(5, 3),
            ["gpt-5.6-luna"]                                  = new(4, 4), // not measured
            ["gpt-6-luna"]                                    = new(4, 4), // not measured
            ["claude-sonnet-4-6"]                             = new(4, 5),
            ["claude-sonnet-5"]                               = new(4, 5), // not measured
            ["claude-sonnet-5-5"]                             = new(4, 5), // not measured
            ["claude-haiku-5-5"]                              = new(4, 4), // not measured
            ["gemini-3.5-flash"]                              = new(2, 5),
            ["gemini-3.6-flash"]                              = new(2, 5), // not measured
            ["gemini-3.7-flash"]                              = new(2, 5),
            ["gemini-3.8-flash"]                              = new(2, 5), // not measured
            ["gemini-2.5-flash-lite"]                         = new(5, 4),
            ["gemini-3.5-flash-lite"]                         = new(5, 4), // not measured
            ["gemini-2.5-pro"]                                = new(2, 4),
            ["gemini-3.1-pro-preview"]                        = new(2, 3), // not measured
            ["gemini-3.1-flash-lite"]                         = new(4, 3),
            ["openai/gpt-oss-120b"]                           = new(5, 1),
            ["openai/gpt-oss-20b"]                            = new(5, 1),
            ["qwen/qwen3.8-27b"]                              = new(4, 3), // not measured
            ["grok-4.3"]                                      = new(3, 4),
            ["grok-4.5"]                                      = new(2, 5), // not measured
            ["grok-4.6"]                                      = new(2, 5), // not measured
            ["mistral-small-latest"]                          = new(2, 3), // not measured
            ["mistral-medium-3-5"]                            = new(2, 4), // not measured
            ["gpt-oss-120b"]                                  = new(5, 1),
            ["qwen-3.8-27b"]                                  = new(4, 3), // not measured
            ["gemma-4-E2B-it-Q4_K_M.gguf"]                    = new(4, 1),
            ["gemma-4-E4B-it-Q4_K_M.gguf"]                    = new(3, 3),
            ["gemma-4-12b-it-Q4_K_M.gguf"]                    = new(3, 3), // not measured
            ["gemma-4-26B-A4B-it-UD-Q4_K_M.gguf"]             = new(1, 5),
            ["gemma-4-31B-it-Q4_K_M.gguf"]                    = new(1, 5), // not measured
        };

    /// <summary>
    /// Text rows the clean-up test could not score. They keep their previous bars (the
    /// <see cref="PostProcessing"/> value, or the flat local-model bars for Gemma 12B / 31B).
    /// </summary>
    public static readonly IReadOnlySet<string> PostProcessingNotMeasured =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "gpt-5.6-luna", "gpt-6-luna",
            "claude-haiku-5-5", "claude-sonnet-5-5", "claude-sonnet-5",
            "qwen/qwen3.8-27b", "qwen-3.8-27b",
            "grok-4.5", "grok-4.6",
            "gemini-3.8-flash", "gemini-3.6-flash", "gemini-3.5-flash-lite", "gemini-3.1-pro-preview",
            "mistral-small-latest", "mistral-medium-3-5",
            "gemma-4-12b-it-Q4_K_M.gguf", "gemma-4-31B-it-Q4_K_M.gguf",
        };

    /// <summary>Cloud speech rows whose Speed bar is not measured (only accuracy is).</summary>
    public static readonly IReadOnlySet<string> CloudSpeedNotMeasured =
        new HashSet<string>(StringComparer.Ordinal) { "muse-voice-transcribe-1.0" };

    /// <summary>
    /// New cloud speech rows with no benchmark yet. They carry NO entry in <see cref="Cloud"/>
    /// (never a predecessor's numbers) and show <see cref="Default"/> until they are measured.
    /// PARITY: macOS <c>ModelLibraryManager.cloudNotYetRated</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> CloudNotYetRated =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "voxtral-small-transcribe-3",
            "voxtral-mini-transcribe-3-0",
            "mai-transcribe-2.5",
        };

    /// <summary>
    /// The rating for one catalog row, picking the table the Windows row builder would have
    /// picked. Windows chooses by which builder emitted the row, not by provider, so the
    /// selection below reproduces that split from the capability instead:
    ///
    ///   BuildCloudTranscriptionRows  -> <see cref="Cloud"/>, keyed on the model id
    ///   BuildWhisperRows             -> <see cref="Whisper"/> (Windows keys on model.Type,
    ///                                   which is the same string as the portable catalog's
    ///                                   ManagedModel.Id: "base", "large-v3-turbo", ...)
    ///   BuildParakeetRows            -> <see cref="Parakeet"/>, fallback (5,3)
    ///   BuildPostProcessingRows      -> <see cref="PostProcessing"/>
    ///   BuildLocalLlmRows            -> <see cref="PostProcessing"/> when measured, else a
    ///                                   FLAT (3, recommended ? 4 : 3); see below
    ///   BuildCustomEndpointRows      -> a flat (3,3)
    ///
    /// The local-LLM case: a Gemma GGUF the clean-up test measured shows its
    /// <see cref="PostProcessing"/> bars, as on Windows and macOS. One it could not run
    /// (<see cref="PostProcessingNotMeasured"/>: 12B, 31B) keeps the flat
    /// (3, recommended ? 4 : 3) the local rows always used.
    /// </summary>
    public static ModelRating For(ModelCapability capability, ManagedModel? model = null)
    {
        ArgumentNullException.ThrowIfNull(capability);

        if (capability.Surface == ModelSurface.CustomEndpoint) return Default;

        // On-device text models are the local-LLM rows, whatever surface the catalog files
        // them under. Checked before the PostProcessing branch on purpose.
        if (capability.Deployment == ModelDeployment.Local && capability.Workload == ModelWorkload.Text)
        {
            var flat = new ModelRating(3, model?.IsRecommended == true ? 4 : 3);
            var id = model?.Id ?? capability.ModelId;
            return PostProcessingNotMeasured.Contains(id) ? flat : Lookup(PostProcessing, id, flat);
        }

        if (capability.Surface == ModelSurface.PostProcessing)
            return Lookup(PostProcessing, capability.ModelId, Default);

        if (capability.Deployment == ModelDeployment.Local)
        {
            // "parakeet", "parakeetLocal" and "nemotronLocal" are all the sherpa-onnx runtime;
            // the streaming rows are a second capability over the same ManagedModel.
            return capability.ProviderId.StartsWith("parakeet", StringComparison.OrdinalIgnoreCase)
                || capability.ProviderId.StartsWith("nemotron", StringComparison.OrdinalIgnoreCase)
                ? Lookup(Parakeet, capability.ModelId, ParakeetDefault)
                : Lookup(Whisper, capability.ModelId, Default);
        }

        return Lookup(Cloud, capability.ModelId, Default);
    }

    private static ModelRating Lookup(IReadOnlyDictionary<string, ModelRating> table, string id, ModelRating fallback)
        => table.TryGetValue(id, out var rating) ? rating : fallback;
}
