// MICROSOFT MAI-TRANSCRIBE PROVIDER (Azure Speech / Foundry)
// Two multilingual transcription models behind one provider id:
//   - mai-transcribe-2   — 60 documented locales (the default)
//   - mai-transcribe-2.5 — 65 documented locales (preview)
// Both take phrase-list biasing. mai-transcribe-1.5 left the lineup in the
// 15 Dec 2026 review; the registry aliases its id to v2 before dispatch. The model is chosen by `X-STT-Model`; the
// per-model locale tables live in `language-codes.ts`.
//
// API: POST https://<resource>.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15
// Auth: Ocp-Apim-Subscription-Key
//
// Request shape: multipart/form-data with two parts
//   - `audio`: the binary audio with the original Content-Type
//   - `definition`: JSON describing the enhanced model + locales + phraseList
//
// IMPORTANT: the `definition` part MUST be sent as application/json. The
// service rejects text/plain JSON with HTTP 400.

import { PROVIDER_AUDIO_CAPS } from './audio-limits';
import { computeAzureMaiTranscriptionCost } from '../lib/cost-calculator';
import { resolveProviderLanguage } from './language-codes';
import { getProviderDef } from '../lib/stt-models';
import { AudioTooLargeError, ProviderUnavailableError, UnsupportedAudioFormatError } from './types';
import type { ProviderRequestContext, TranscriptionResult } from './types';
import {
  billableSeconds,
  audioExtensionFromContentType,
  computeUploadTimeoutMs,
  fetchWithTimeout,
  logProviderEvent,
  providerHttpError,
  splitVocabularyTerms,
  readJson200,
} from './utils';
import { flyRegion as currentFlyRegion } from '../lib/fly-machine';

// Azure's upload cap, from the one per-provider table (audio-limits.ts).
const MAX_UPLOAD_BYTES = PROVIDER_AUDIO_CAPS['azure-mai'].adapterMaxBytes;

const MAX_PHRASES = 100;
const MAX_PHRASE_LEN = 50;

// What this adapter runs when the caller names no model.
//
// Read from the registry, never restated: `/transcribe` resolves the model
// before it dispatches (`resolveModel` in `routes/transcribe.ts`), so in
// production `context.model` is always one of the ids below and this only
// covers a direct call. Restating a literal here made the file disagree with
// `stt-models.ts` — it said 1.5 while the registry said 2 — and the disagreement
// was invisible because neither fallback could be reached.
const DEFAULT_MODEL = getProviderDef('azure-mai').defaultModel;

// Internal model id → the string Azure wants in `enhancedMode.model`.
//
// An explicit map and NOT a case transform: the wire strings are the
// capitalisation the doc's examples show verbatim, and an earlier model (1.5)
// went out lowercase, so no single rule covers every id this map has held.
// Ref: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/mai-transcribe
const AZURE_MAI_WIRE_MODELS: Readonly<Record<string, string>> = {
  'mai-transcribe-2': 'MAI-Transcribe-2',
  'mai-transcribe-2.5': 'MAI-Transcribe-2.5',
};

// Models whose upstream default style is `verbatim`, so the adapter must ask
// for `transcribeStyle: "clean"` (see the request builder below). Both rows.
const CLEAN_STYLE_MODELS: ReadonlySet<string> = new Set(['mai-transcribe-2', 'mai-transcribe-2.5']);

// MAI-Transcribe documents only WAV, MP3, and FLAC as accepted upload
// formats. Anything else (m4a, mp4, webm, opus, ogg, aac, wma) is rejected
// upstream with a generic error; we surface a typed 415 instead so the
// client can re-encode.
// Ref: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/mai-transcribe
const AZURE_MAI_ACCEPTED_FORMATS = ['wav', 'mp3', 'flac'] as const;

function parsePhraseList(initialPrompt: string): string[] {
  return splitVocabularyTerms(initialPrompt, {
    maxTerms: MAX_PHRASES,
    maxTermChars: MAX_PHRASE_LEN,
  });
}

// Locale normalization lives in `language-codes.ts`. Stripping the region
// was never the whole job: the picker offers Norwegian as `no`, and Azure's
// operational table lists only `nb`. `resolveProviderLanguage` applies that
// alias and checks the result against the codes Azure documents FOR THE MODEL
// THAT RAN (60 on v2, 65 on 2.5), so an unlisted language omits
// `definition.locales` instead of pinning Azure to a locale it does not have —
// and logs one `language_unmappable` event when it does.

// MAI-Transcribe is available in 4 Azure regions: eastus, westus,
// northeurope, southeastasia. We provision 3 (skip westus — eastus covers
// CONUS well enough for v1) and pick based on the Fly machine region so
// each request hits the geographically nearest Azure endpoint.
type AzureMaiRegion = 'eastus' | 'northeurope' | 'southeastasia';

const APAC_FLY_REGIONS = new Set(['hkg', 'nrt', 'sin', 'syd', 'maa']);
const EU_FLY_REGIONS = new Set(['ams', 'arn', 'cdg', 'fra', 'lhr', 'mad', 'otp', 'waw', 'jnb']);

function pickAzureRegion(): AzureMaiRegion {
  const flyRegion = (currentFlyRegion() ?? '').toLowerCase();
  let preferred: AzureMaiRegion = 'eastus';
  if (APAC_FLY_REGIONS.has(flyRegion)) preferred = 'southeastasia';
  else if (EU_FLY_REGIONS.has(flyRegion)) preferred = 'northeurope';
  // If the preferred region isn't provisioned (e.g. dev only has eastus, or
  // a regional resource was revoked), fall back to eastus rather than 502.
  if (preferred !== 'eastus' && !getRegionKey(preferred) && getRegionKey('eastus')) {
    return 'eastus';
  }
  return preferred;
}

function getRegionKey(region: AzureMaiRegion): string | undefined {
  switch (region) {
    case 'eastus': return process.env.AZURE_SPEECH_KEY_EASTUS;
    case 'northeurope': return process.env.AZURE_SPEECH_KEY_NORTHEUROPE;
    case 'southeastasia': return process.env.AZURE_SPEECH_KEY_SOUTHEASTASIA;
  }
}

export async function transcribeWithAzureMai(
  audio: ArrayBuffer,
  contentType: string,
  language?: string,
  initialPrompt?: string,
  context: ProviderRequestContext = {},
): Promise<TranscriptionResult> {
  const startedAt = performance.now();
  const provider = 'azure-mai';

  if (audio.byteLength > MAX_UPLOAD_BYTES) {
    logProviderEvent(provider, 'audio_too_large', {
      audioBytes: audio.byteLength,
      maxBytes: MAX_UPLOAD_BYTES,
    }, context);
    throw new AudioTooLargeError('Azure MAI', audio.byteLength, MAX_UPLOAD_BYTES);
  }

  // MAI takes only wav/mp3/flac, so an unmatched content type is a hard 415
  // rather than the fallback extension the multi-format adapters use.
  const ext = audioExtensionFromContentType(contentType.toLowerCase(), AZURE_MAI_ACCEPTED_FORMATS);
  if (!ext) {
    logProviderEvent(provider, 'unsupported_audio_format', {
      contentType,
      acceptedFormats: AZURE_MAI_ACCEPTED_FORMATS,
    }, context);
    throw new UnsupportedAudioFormatError('Azure MAI', contentType, AZURE_MAI_ACCEPTED_FORMATS);
  }

  const azureRegion = pickAzureRegion();
  const apiKey = getRegionKey(azureRegion);
  if (!apiKey) {
    throw new Error(`AZURE_SPEECH_KEY_${azureRegion.toUpperCase()} not configured`);
  }

  const url = `https://${azureRegion}.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15`;

  // Normalise to a KNOWN id, so the wire string, the `transcribeStyle` branch,
  // the locale table and the billed rate all describe the same model. Taking
  // `context.model` verbatim and only falling back on the wire lookup could
  // send one model's wire string with another's request shape.
  //
  // `Object.hasOwn`, not `in`: `in` walks the prototype chain, so a model id of
  // `constructor` or `toString` would pass the guard and hand a FUNCTION to the
  // wire string below. The HTTP route resolves the model before dispatch today,
  // so this is only reachable by a direct adapter call — but the guard is the
  // thing standing between a caller-supplied string and the request body.
  const model = context.model && Object.hasOwn(AZURE_MAI_WIRE_MODELS, context.model)
    ? context.model
    : DEFAULT_MODEL;
  const wireModel = AZURE_MAI_WIRE_MODELS[model];

  const resolvedLocale = resolveProviderLanguage({
    provider, model, language, context,
  });
  const phrases = initialPrompt ? parsePhraseList(initialPrompt) : [];

  const enhancedMode: Record<string, unknown> = {
    enabled: true,
    model: wireModel,
  };
  if (CLEAN_STYLE_MODELS.has(model)) {
    // v2 and 2.5. Their upstream default is `verbatim` (1.5's was
    // readability-optimised), so sending nothing here would start returning
    // "um"/"uh" and false starts to dictation users.
    //
    // Deliberately NOT sent: `diarization` (a top-level sibling of
    // `enhancedMode`) and `modelOptions.timestamps`. Both change the response
    // shape, and the parser below reads `combinedPhrases[0].text`.
    enhancedMode.modelOptions = { transcribeStyle: 'clean' };
  }

  const definition: Record<string, unknown> = { enhancedMode };
  if (resolvedLocale) {
    definition.locales = [resolvedLocale];
  }
  if (phrases.length > 0) {
    definition.phraseList = { phrases };
  }

  const form = new FormData();
  // Azure Fast Transcription docs specify `application/octet-stream` for the
  // audio part; format is inferred from the filename extension. Some original
  // browser MIME types (e.g. `audio/webm; codecs=opus`) have tripped server-
  // side validation in the past — octet-stream + filename is the safe shape.
  form.append('audio', new Blob([audio], { type: 'application/octet-stream' }), `audio.${ext}`);
  // `definition` MUST land as application/json — Azure rejects text/plain.
  form.append(
    'definition',
    new Blob([JSON.stringify(definition)], { type: 'application/json' }),
    'definition.json',
  );

  logProviderEvent(provider, 'prepare', {
    audioBytes: audio.byteLength,
    contentType,
    model,
    language: language || 'auto',
    // What actually went out. `auto` means either the user picked Automatic or
    // Azure has no locale for the code.
    localeSent: resolvedLocale ?? 'auto',
    phraseCount: phrases.length,
    azureRegion,
    flyRegion: currentFlyRegion(),
  }, context);

  const response = await fetchWithTimeout(provider, url, {
    method: 'POST',
    headers: {
      'Ocp-Apim-Subscription-Key': apiKey,
    },
    body: form,
  }, context, computeUploadTimeoutMs(audio.byteLength));

  if (!response.ok) {
    // The helper logs content-free fields only: the body can quote the phrase
    // list (#2163). Every status but 429 and 5xx ends the request — azure-mai
    // is self-only, so there is no sibling to try.
    throw await providerHttpError(provider, response, startedAt, context, {
      label: 'Azure MAI',
      authStatuses: [],
      terminalStatuses: {
        401: 'Azure Speech subscription key is invalid or expired',
        // 403 from Azure Speech is usually "subscription suspended" or
        // "quota exceeded for free tier", not "wrong key".
        403: 'Azure Speech subscription is disabled or out of quota',
        402: 'Azure Speech account has insufficient funds',
      },
      otherStatusError: (status) => new Error(`Azure MAI error: ${status}`),
    });
  }

  // A 200 whose body is cut off, not JSON, not an object, or breaks mid-read
  // is an upstream hiccup, not a request fault: answer the retryable 502 the
  // other adapters give, not a 500 carrying the parser's text. The shape goes
  // to the log only. (#2064, #2151)
  const data = await readJson200<{
    combinedPhrases: Array<{ text?: unknown }>;
    durationMilliseconds: number;
    phrases: Array<{ locale?: string }>;
  }>(provider, 'Azure MAI', response, startedAt, context);

  const rawTranscript = Array.isArray(data.combinedPhrases) ? data.combinedPhrases[0]?.text : undefined;
  // A truthy non-string `text` would reach `.trim()` and throw a TypeError.
  if (rawTranscript !== undefined && rawTranscript !== null && typeof rawTranscript !== 'string') {
    logProviderEvent(provider, 'parse_error', {
      elapsedMs: Math.round(performance.now() - startedAt),
      field: 'combinedPhrases[0].text',
      fieldType: typeof rawTranscript,
    }, context);
    throw new ProviderUnavailableError('Azure MAI', 'malformed 200 response body', {
      kind: 'bad_response',
      status: response.status,
      elapsedMs: Math.round(performance.now() - startedAt),
    });
  }
  const transcript = rawTranscript || '';
  const durationSeconds = (data.durationMilliseconds || 0) / 1000;
  const detectedLanguage = data.phrases?.[0]?.locale;

  if (!transcript || transcript.trim().length === 0) {
    logProviderEvent(provider, 'no_speech', {
      elapsedMs: Math.round(performance.now() - startedAt),
      detectedLanguage,
      upstreamDurationSeconds: durationSeconds > 0 ? durationSeconds : null,
    }, context);
    return {
      text: '',
      language: detectedLanguage,
      durationSeconds: 0,
      costUsd: 0,
      source: 'no_speech',
    };
  }

  const billedSeconds = billableSeconds(durationSeconds, audio.byteLength);

  logProviderEvent(provider, 'success', {
    elapsedMs: Math.round(performance.now() - startedAt),
    transcriptChars: transcript.length,
    durationSeconds: billedSeconds,
    detectedLanguage,
  }, context);

  return {
    text: transcript,
    language: detectedLanguage,
    durationSeconds: billedSeconds,
    costUsd: computeAzureMaiTranscriptionCost(billedSeconds, model),
    source: 'azure-mai',
  };
}
