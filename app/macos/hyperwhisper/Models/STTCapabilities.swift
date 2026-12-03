//
//  STTCapabilities.swift
//  hyperwhisper
//
//  Provider-agnostic registry of cloud STT providers, models, and supported locales.
//
//  This registry answers ONE question: which locales does a model accept. It holds
//  no model name and no company name (#837). It used to hold both, nothing read
//  them, and they drifted — `Nova-3 General` here against `Nova 3 General` in the
//  catalog. `models-catalog.json` owns every shown name, and
//  `SharedModelsCatalog.entry(provider:kind:id:)?.displayName` reads it.
//
//  LANGUAGE TAG STANDARDS:
//  - All locales should use BCP-47 tags (e.g., "en-US", "es-419")
//  - Special case: "auto" for automatic language detection (handled by provider code)
//  - Do NOT use pseudo-locales like "multi" - they break Locale(identifier:) parsing

import Foundation

struct STTLanguageSpec: Identifiable, Hashable {
    let code: String
    let displayName: String

    var id: String { code }

    init(code: String, displayName: String? = nil) {
        self.code = code
        if let name = displayName, !name.isEmpty {
            self.displayName = name
        } else {
            self.displayName = LanguageData.displayName(for: code)
        }
    }
}

enum STTLanguageTemplates {
    static var whisperUniversal: [STTLanguageSpec] {
        codes(LanguageData.whisperUniversalCodes)
    }

    /// Nova-3 General supported languages (Deepgram, Jan 2026)
    /// Shared between deepgram.nova-3-general and hyperwhisper.nova-3
    static let nova3General: [STTLanguageSpec] = codes([
        "auto",
        "ar",
        "be", "bg", "bn", "bs",
        "ca", "cs",
        "da", "da-DK", "de", "de-CH",
        "el",
        "en", "en-US", "en-AU", "en-GB", "en-IN", "en-NZ",
        "es", "es-419", "et",
        "fa", "fi", "fr", "fr-CA",
        "he", "hi", "hr", "hu",
        "id", "it",
        "ja",
        "kn", "ko", "ko-KR",
        "lt", "lv",
        "mk", "mr", "ms",
        "nl", "nl-BE", "no",
        "pl", "pt", "pt-BR", "pt-PT",
        "ro", "ru",
        "sk", "sl", "sr", "sv", "sv-SE",
        "ta", "te", "tl", "tr",
        "uk", "ur",
        "vi"
    ])

    /// xAI Grok STT: the `language` parameter only enables ITN formatting —
    /// the model transcribes any language regardless. Picker is restricted to
    /// the supported formatting set so it mirrors the Windows filter
    /// (`GrokSttService.SupportedFormattingLanguages`). "tl" is the macOS
    /// LanguageData code that the provider aliases to xAI's "fil".
    static let grokFormattingLanguages: [STTLanguageSpec] = codes([
        "auto",
        "ar", "cs", "da", "de", "en", "es", "fa", "tl", "fr", "hi",
        "id", "it", "ja", "ko", "mk", "ms", "nl", "pl", "pt", "ro",
        "ru", "sv", "th", "tr", "vi"
    ], context: "xAI Grok formatting language filter")

    /// Soniox async-model supported languages verified against official Soniox docs on 2026-03-21.
    static let sonioxAsync: [STTLanguageSpec] = codes([
        "auto",
        "af", "sq", "ar", "az", "eu", "be", "bn", "bs", "bg", "ca",
        "zh", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "gl",
        "de", "el", "gu", "he", "hi", "hu", "id", "it", "ja", "kn",
        "kk", "ko", "lv", "lt", "mk", "ms", "ml", "mr", "no", "fa",
        "pl", "pt", "pa", "ro", "ru", "sr", "sk", "sl", "es", "sw",
        "sv", "tl", "ta", "te", "th", "tr", "uk", "ur", "vi", "cy"
    ], context: "Soniox async language filter")

    /// Azure MAI-Transcribe 1.5 supported languages, normalized from the shared
    /// catalog (azureMaiTranscribe, ISO-639-1) to the macOS picker code space.
    /// Catalog "or" (Odia) is dropped — no LanguageData entry; "nb" → "no".
    /// Without this the HyperWhisper Cloud Azure MAI tier fell through to the full
    /// ~100-language list and let users pick unsupported languages.
    ///
    /// PER MODEL — do not merge with `azureMaiTranscribeV2` below. The catalog's
    /// provider-level `languages.codes` is the 60-code UNION of the two models;
    /// only `models-catalog.json`'s per-model `supportedLanguages` carries the
    /// split, and this template mirrors 1.5's half of it.
    static let azureMaiTranscribe: [STTLanguageSpec] = codes([
        "auto",
        "ar", "as", "bg", "bn", "ca", "cs", "da", "de", "el", "en",
        "es", "et", "fi", "fr", "gu", "hi", "hu", "id", "it", "ja",
        "kn", "ko", "lt", "ml", "mr", "no", "nl", "pa", "pl", "pt",
        "ro", "ru", "sk", "sl", "sv", "ta", "te", "th", "tr", "uk",
        "vi"
    ], context: "Azure MAI-Transcribe language filter")

    /// Azure MAI-Transcribe 2 supported languages — 18 codes more than 1.5.
    /// Normalized from the same catalog entry to the macOS picker code space:
    /// "nb" → "no", "fil" → "tl", Cantonese kept as "yue", and "or" (Odia)
    /// dropped for the same reason as above (no LanguageData entry). 60 upstream
    /// codes become the 59 here plus "auto".
    static let azureMaiTranscribeV2: [STTLanguageSpec] = codes([
        "auto",
        "af", "ar", "as", "az", "bg", "bn", "bs", "ca", "cs", "da",
        "de", "el", "en", "es", "et", "fa", "fi", "fr", "gl", "gu",
        "he", "hi", "hu", "hy", "id", "is", "it", "ja", "kk", "kn",
        "ko", "lt", "lv", "mk", "ml", "mr", "ms", "ne", "nl", "no",
        "pa", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "sw", "ta",
        "te", "th", "tl", "tr", "uk", "ur", "vi", "yue", "zh"
    ], context: "Azure MAI-Transcribe 2 language filter")

    /// ElevenLabs Scribe v2 supported languages, normalized from the shared
    /// catalog (elevenLabsScribeV2, ISO-639-3) to the macOS picker code space:
    /// "fil" → "tl", "cmn" → "zh", "jav" → "jw", Cantonese kept as "yue".
    /// Codes with no LanguageData entry are dropped (ori, ast, kir, ceb, nya,
    /// ful, lug, ibo, gle, kea, kur, luo, nso, wol, xho, zul).
    ///
    /// Scribe was on `whisperUniversal` before, which let the picker offer ~17
    /// languages Scribe does not transcribe. The backend now folds the codes it
    /// can (`resolveElevenLabsLanguage` in hyperwhisper-cloud), but a language
    /// Scribe simply lacks has nothing to fold to — so it has to leave the
    /// picker.
    static let elevenLabsScribeV2: [STTLanguageSpec] = codes([
        "auto",
        "af", "am", "ar", "as", "az", "be", "bg", "bn", "bs", "ca",
        "cs", "cy", "da", "de", "el", "en", "es", "et", "fa", "fi",
        "fr", "gl", "gu", "ha", "he", "hi", "hr", "hu", "hy", "id",
        "is", "it", "ja", "jw", "ka", "kk", "km", "kn", "ko", "lb",
        "ln", "lo", "lt", "lv", "mi", "mk", "ml", "mn", "mr", "ms",
        "mt", "my", "ne", "nl", "no", "oc", "pa", "pl", "ps", "pt",
        "ro", "ru", "sd", "sk", "sl", "sn", "so", "sr", "sv", "sw",
        "ta", "te", "tg", "th", "tl", "tr", "uk", "ur", "uz", "vi",
        "yo", "yue", "zh"
    ], context: "ElevenLabs Scribe v2 language filter")

    /// Google Speech-to-Text Chirp 3 supported languages, normalized from the
    /// shared catalog (googleChirp3, BCP-47 locale) to the macOS picker code
    /// space: primary subtag, lowercased, deduped. "iw" → "he", "jv" → "jw",
    /// "cmn" → "zh" (Mandarin), Cantonese kept as "yue". Codes with no LanguageData
    /// entry are dropped (fil, nso, ast, ky, or, wo, xh, zu).
    static let googleChirp3: [STTLanguageSpec] = codes([
        "auto",
        "ca", "hr", "da", "nl", "en", "fi", "fr", "de", "el", "hi",
        "it", "ja", "ko", "pl", "pt", "ro", "ru", "es", "sv", "tr",
        "uk", "vi", "af", "sq", "am", "ar", "hy", "as", "az", "eu",
        "bn", "bg", "my", "cs", "et", "gl", "ka", "gu", "ha", "he",
        "hu", "is", "id", "jw", "kn", "kk", "km", "lo", "lv", "lt",
        "lb", "mk", "ms", "ml", "mt", "mi", "mr", "mn", "ne", "no",
        "fa", "pa", "sr", "sk", "sl", "sw", "ta", "te", "th", "uz",
        "cy", "yo", "zh", "yue"
    ], context: "Google Chirp 3 language filter")

    static let englishUS: [STTLanguageSpec] = codes(["en", "en-US"], context: "englishUS template")

    static func codes(_ codes: [String], context: String? = nil) -> [STTLanguageSpec] {
        LanguageData.languages(for: codes, context: context).map { info in
            STTLanguageSpec(code: info.code, displayName: info.displayName)
        }
    }
}

struct STTModelSpec: Identifiable, Hashable {
    let id: String
    var languages: [STTLanguageSpec]
    var notes: String?

    var locales: [String] { languages.map { $0.code } }
}

struct STTProviderSpec: Identifiable, Hashable {
    let id: String // e.g., "elevenlabs"
    let authKeyName: String // Settings/Keychain logical name
    var lastVerifiedAt: String? // ISO date string
    var models: [STTModelSpec]
}

struct STTCapabilitiesRegistry {
    let version: String
    let providers: [STTProviderSpec]
}

enum STTCapabilities {
    static let registry = STTCapabilitiesRegistry(
        version: "2025-09-22",
        providers: [
            STTProviderSpec(
                id: "openai",
                authKeyName: "OpenAI",
                lastVerifiedAt: "2025-09-17",
                models: [
                    STTModelSpec(
                        id: "gpt-4o-transcribe",
                        languages: STTLanguageTemplates.whisperUniversal,
                        notes: "Advanced speech-to-text powered by GPT-4o with Whisper language coverage."
                    ),
                    STTModelSpec(
                        id: "gpt-4o-mini-transcribe",
                        languages: STTLanguageTemplates.whisperUniversal,
                        notes: "Fast GPT-4o Mini transcription with full Whisper language support."
                    ),
                    STTModelSpec(
                        id: "whisper-1",
                        languages: STTLanguageTemplates.whisperUniversal,
                        notes: "General-purpose Whisper model with multilingual support and auto-detection."
                    )
                ]
            ),
            STTProviderSpec(
                id: "groq",
                authKeyName: "Groq",
                lastVerifiedAt: "2025-09-17",
                models: [
                    STTModelSpec(
                        id: "whisper-large-v3-turbo",
                        languages: STTLanguageTemplates.whisperUniversal,
                        notes: "Groq's ultra-fast Whisper implementation with full multilingual coverage."
                    ),
                    STTModelSpec(
                        id: "whisper-large-v3",
                        languages: STTLanguageTemplates.whisperUniversal,
                        notes: "Groq's Whisper v3 model with multilingual support and auto-detection."
                    )
                ]
            ),
            STTProviderSpec(
                id: "deepgram",
                authKeyName: "Deepgram",
                lastVerifiedAt: "2025-09-17",
                models: [
                    // Nova-3 Models
                    STTModelSpec(
                        id: "nova-3-general",
                        languages: STTLanguageTemplates.nova3General,
                        notes: "Highest performing model with multilingual support and auto-detection."
                    ),
                    STTModelSpec(
                        id: "nova-3-medical",
                        languages: STTLanguageTemplates.codes(["en", "en-US", "en-AU", "en-CA", "en-GB", "en-IE", "en-IN", "en-NZ"]),
                        notes: "Medical domain vocabulary."
                    ),

                    // Nova-2 Models
                    STTModelSpec(
                        id: "nova-2-general",
                        languages: STTLanguageTemplates.codes([
                            "auto",
                            "bg", "ca", "zh", "zh-CN", "zh-Hans", "zh-TW", "zh-Hant", "zh-HK",
                            "cs", "da", "da-DK", "nl", "nl-BE",
                            "en", "en-US", "en-AU", "en-GB", "en-NZ", "en-IN",
                            "et", "fi", "fr", "fr-CA",
                            "de", "de-CH",
                            "el", "hi", "hu", "id", "it", "ja",
                            "ko", "ko-KR",
                            "lv", "lt", "ms", "no", "pl",
                            "pt", "pt-BR", "pt-PT",
                            "ro", "ru", "sk",
                            "es", "es-419",
                            "sv", "sv-SE",
                            "th", "th-TH",
                            "tr", "uk", "vi"
                        ]),
                        notes: "General-purpose with wide language support and auto-detection."
                    ),
                    STTModelSpec(
                        id: "nova-2-medical",
                        languages: STTLanguageTemplates.englishUS,
                        notes: "Medical domain vocabulary."
                    )
                ]
            ),
            STTProviderSpec(
                id: "assemblyai",
                authKeyName: "AssemblyAI",
                lastVerifiedAt: "2026-09-17",
                models: [
                    STTModelSpec(
                        id: "dictation",
                        languages: Array(AssemblyAIDictationAudio.languages).sorted().map { code in
                            STTLanguageSpec(code: code, displayName: LanguageData.info(for: code)?.displayName ?? ["xh": "Xhosa", "zu": "Zulu"][code] ?? code)
                        },
                        notes: ""
                    ),
                    STTModelSpec(
                        id: "universal-2",
                        languages: STTLanguageTemplates.codes([
                            "auto",
                            "en", "es", "fr", "de", "it", "pt", "nl", "hi", "ja", "zh",
                            "fi", "ko", "pl", "ru", "tr", "uk", "vi",
                            "af", "sq", "am", "ar", "hy", "as", "az", "ba", "eu", "be",
                            "bn", "bs", "br", "bg", "my", "ca", "hr", "cs", "da", "et",
                            "fo", "gl", "ka", "el", "gu", "ht", "ha", "haw", "he", "hu",
                            "is", "id", "jw", "kn", "kk", "km", "lo", "la", "lv", "ln",
                            "lt", "lb", "mk", "mg", "ms", "ml", "mt", "mi", "mr", "mn",
                            "ne", "no", "nn", "oc", "pa", "ps", "fa", "ro", "sa", "sr",
                            "sn", "sd", "si", "sk", "sl", "so", "su", "sw", "sv", "tl",
                            "tg", "ta", "tt", "te", "th", "bo", "tk", "ur", "uz", "cy",
                            "yi", "yo"
                        ]),
                        notes: "Supports 99 languages with automatic language detection. Keyterms prompting up to 200 terms."
                    ),
                    STTModelSpec(
                        id: "universal-3-5-pro",
                        languages: STTLanguageTemplates.codes([
                            "auto",
                            "en", "es", "fr", "de", "it", "pt",
                            "ar", "da", "nl", "fi", "he", "hi", "ja", "no", "sv", "tr", "vi", "zh"
                        ]),
                        notes: "Default AssemblyAI model. Natively supports 18 languages with mid-sentence code-switching. Keyterms prompting up to 1000 terms."
                    ),
                    STTModelSpec(
                        id: "universal-2-medical",
                        languages: STTLanguageTemplates.codes([
                            "auto", "en", "es", "de", "fr"
                        ]),
                        notes: "Universal-2 with the Medical Mode add-on. Domain correction is only applied for English, Spanish, German, and French — other languages fall back to plain transcription."
                    ),
                    STTModelSpec(
                        id: "universal-3-5-pro-medical",
                        languages: STTLanguageTemplates.codes([
                            "auto", "en", "es", "de", "fr"
                        ]),
                        notes: "Universal-3.5 Pro with the Medical Mode add-on. Domain correction is only applied for English, Spanish, German, and French — other languages fall back to plain transcription."
                    ),
                    // STT-3.7 (released 2026-11-18, #3106), BYOK only. 32 languages per
                    // docs.assemblyai.com/docs/pre-recorded-audio/supported-languages;
                    // must match shared-models/models-catalog.json (CatalogLanguageParityTests).
                    // `xh` and `zu` are unknown to the shared language table, so they are
                    // named here the way the `dictation` row names them.
                    STTModelSpec(
                        id: "assemblyai-stt-3-7",
                        languages: STTLanguageTemplates.codes([
                            "auto",
                            "af", "ar", "ca", "da", "de", "en", "es", "et", "fa", "fi",
                            "fr", "gl", "he", "hi", "it", "ja", "ko", "mr", "nl", "nn",
                            "no", "pt", "ro", "ru", "sv", "tr", "ur", "vi", "yue", "zh"
                        ]) + ["xh", "zu"].map { code in
                            STTLanguageSpec(code: code, displayName: LanguageData.info(for: code)?.displayName ?? ["xh": "Xhosa", "zu": "Zulu"][code] ?? code)
                        },
                        notes: "AssemblyAI's newest flagship model. Natively supports 32 languages. Keyterms prompting up to 1000 terms."
                    ),
                    STTModelSpec(
                        id: "assemblyai-stt-3-7-medical",
                        languages: STTLanguageTemplates.codes([
                            "auto", "en", "es", "de", "fr"
                        ]),
                        notes: "STT-3.7 with the Medical Mode add-on. Domain correction is only applied for English, Spanish, German, and French — other languages fall back to plain transcription."
                    )
                ]
            ),
            STTProviderSpec(
                id: "elevenlabs",
                authKeyName: "ElevenLabs",
                lastVerifiedAt: "2025-09-22",
                models: [
                    // scribe_v1 was retired by ElevenLabs on 2026-07-09 and is gone from
                    // this registry. Saved Modes that still name it are migrated by
                    // CloudTranscriptionModels.legacyElevenLabsAliases (scribe_v1 → scribe_v2),
                    // so do NOT re-add it here to "keep old modes working".
                    STTModelSpec(
                        id: "scribe_v2",
                        languages: STTLanguageTemplates.elevenLabsScribeV2,
                        notes: "Latest generation Scribe model with improved accuracy. Supports custom vocabulary with keyterm prompting (up to 100 terms)."
                    ),
                    // ElevenLabs: "Same features, languages, pricing, and API as Scribe v2"
                    // (elevenlabs.io/docs/overview/models), so it shares Scribe v2's set (#2201).
                    STTModelSpec(
                        id: "scribe_v2_medical",
                        languages: STTLanguageTemplates.elevenLabsScribeV2,
                        notes: "Scribe v2 tuned for clinical audio. Supports custom vocabulary with keyterm prompting (up to 100 terms) for drug names and medical phrases."
                    ),
                    // Scribe v3 (2026-11-09, #3049). ElevenLabs' Speech to Text page gives one
                    // language list for "Scribe v3 and Scribe v2", so it shares Scribe v2's set.
                    // ElevenLabs allows 1,000 keyterms on v3; every head keeps the 100 cap.
                    STTModelSpec(
                        id: "scribe_v3",
                        languages: STTLanguageTemplates.elevenLabsScribeV2,
                        notes: "Newest Scribe model. Supports custom vocabulary with keyterm prompting (up to 100 terms)."
                    )
                ]
            ),
            STTProviderSpec(
                id: "mistral",
                authKeyName: "Mistral",
                lastVerifiedAt: "2025-11-27",
                models: [
                    STTModelSpec(
                        id: "voxtral-mini-latest",
                        languages: STTLanguageTemplates.codes([
                            "auto",
                            "en",  // English
                            "zh",  // Chinese
                            "hi",  // Hindi
                            "es",  // Spanish
                            "ar",  // Arabic
                            "fr",  // French
                            "pt",  // Portuguese
                            "ru",  // Russian
                            "de",  // German
                            "ja",  // Japanese
                            "ko",  // Korean
                            "it",  // Italian
                            "nl"   // Dutch
                        ]),
                        notes: "Mistral's state-of-the-art transcription model. Supports 13 languages with automatic detection. Custom vocabulary is sent as a context_bias list (max 100 terms)."
                    ),
                    // Voxtral Small Transcribe 3 (2026-11). Mistral's Languages page list
                    // for voxtral-small-transcribe-3-0 (53, the set in
                    // shared-models/models-catalog.json) minus Odia `or`: the shared
                    // language table has no row for it, and LanguageData asserts on an
                    // unknown code (the Azure lists drop it the same way). 52 here.
                    STTModelSpec(
                        id: "voxtral-small-transcribe-3",
                        languages: STTLanguageTemplates.codes([
                            "auto",
                            "ar",
                            "bn",
                            "bg",
                            "my",
                            "ca",
                            "zh",
                            "cs",
                            "da",
                            "nl",
                            "en",
                            "et",
                            "tl",
                            "fi",
                            "fr",
                            "de",
                            "el",
                            "gu",
                            "hi",
                            "hu",
                            "is",
                            "id",
                            "it",
                            "ja",
                            "kn",
                            "km",
                            "ko",
                            "lv",
                            "lt",
                            "lb",
                            "mk",
                            "ms",
                            "ml",
                            "mt",
                            "mr",
                            "no",
                            "fa",
                            "pl",
                            "pt",
                            "pa",
                            "ro",
                            "ru",
                            "sr",
                            "sk",
                            "sl",
                            "es",
                            "sv",
                            "ta",
                            "te",
                            "th",
                            "tr",
                            "uk",
                            "vi"
                        ]),
                        notes: "Mistral's larger Voxtral 3 transcription model. Supports 53 languages with automatic detection. Custom vocabulary is sent as a context_bias list (max 100 terms)."
                    )
                ]
            ),
            STTProviderSpec(
                id: "soniox",
                authKeyName: "Soniox",
                lastVerifiedAt: "2026-03-21",
                models: [
                    STTModelSpec(
                        id: "stt-async-v6",
                        languages: STTLanguageTemplates.sonioxAsync,
                        notes: "Soniox async batch transcription model with optional language hints and plain-text transcript output."
                    )
                ]
            ),
            STTProviderSpec(
                id: "grok",
                authKeyName: "Grok",
                lastVerifiedAt: "2026-04-22",
                models: [
                    // Keyed on the RAW stored `CloudTranscriptionModel`, which
                    // `ModeEditorView.languageFilterCloudModelId` passes through
                    // unresolved. A Grok mode saved before 2026-09-19 carries
                    // "", because `/v1/stt` had no `model` parameter then; a
                    // mode saved since carries the real id. Both must be here
                    // or the Language picker silently drops its filter and
                    // offers every language. (A stored
                    // `grok-voice-transcribe-1.0`, retired 2026-10-02, is
                    // resolved to 2.0 by `resolveModelAlias` when the mode is
                    // loaded, before it reaches this lookup — #1908.)
                    STTModelSpec(
                        id: "",
                        languages: STTLanguageTemplates.grokFormattingLanguages,
                        notes: "SpaceXAI Grok speech-to-text. The language setting only enables number/currency formatting — transcription works on any spoken language."
                    ),
                    STTModelSpec(
                        id: "grok-voice-transcribe-2.0",
                        languages: STTLanguageTemplates.grokFormattingLanguages,
                        notes: "SpaceXAI Grok speech-to-text. The language setting only enables number/currency formatting — transcription works on any spoken language."
                    )
                ]
            ),
            // Routed HyperWhisper Cloud upstreams. These have no BYOK UI of their
            // own; they exist here purely so the cloud tier's language picker (keyed
            // on the tier's sttProvider + model id via languageFilterCloudProviderId /
            // languageFilterCloudModelId) resolves a real supported-language set
            // instead of falling through to the full list.
            STTProviderSpec(
                id: "azure-mai",
                authKeyName: "",
                lastVerifiedAt: "2026-09-04",
                models: [
                    STTModelSpec(
                        id: "mai-transcribe-2",
                        languages: STTLanguageTemplates.azureMaiTranscribeV2,
                        notes: "Microsoft Azure MAI-Transcribe 2 (public preview). Multilingual mode with a 60-language set — 18 codes wider than 1.5."
                    ),
                    STTModelSpec(
                        id: "mai-transcribe-1.5",
                        languages: STTLanguageTemplates.azureMaiTranscribe,
                        notes: "Microsoft Azure MAI-Transcribe 1.5. Multilingual mode with a restricted ~42-language set."
                    )
                ]
            ),
            STTProviderSpec(
                id: "google-chirp",
                authKeyName: "",
                lastVerifiedAt: "2026-06-18",
                models: [
                    STTModelSpec(
                        id: "chirp_3",
                        languages: STTLanguageTemplates.googleChirp3,
                        notes: "Google Speech-to-Text Chirp 3. 29 GA locales plus preview languages; auto-detect supported."
                    )
                ]
            )
        ]
    )

    static func provider(id: String) -> STTProviderSpec? {
        registry.providers.first { $0.id == id }
    }

    static func model(providerId: String, modelId: String) -> STTModelSpec? {
        provider(id: providerId)?.models.first { $0.id == modelId }
    }

    static func languages(providerId: String, modelId: String) -> [STTLanguageSpec] {
        model(providerId: providerId, modelId: modelId)?.languages ?? []
    }

    static func locales(providerId: String, modelId: String) -> [String] {
        languages(providerId: providerId, modelId: modelId).map { $0.code }
    }
}
