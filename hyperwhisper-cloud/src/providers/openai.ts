// OPENAI TRANSCRIPTION PROVIDER
// Synchronous multipart, response_format=json. Every served model
// (gpt-transcribe) is billed per audio minute: on the duration OpenAI reports
// in `usage.seconds` when it reports one, and on the conservative byte estimate
// only when it does not. The retired whisper-1 / gpt-4o-* ids are registry
// aliases to gpt-transcribe (stt-models.ts), so this adapter never sends them.

import { computeOpenAITranscriptionCost } from '../lib/cost-calculator';
import { resolveProviderLanguage } from './language-codes';
import { getProviderDef } from '../lib/stt-models';
import { AudioForm } from './audio-form';
import { PROVIDER_AUDIO_CAPS } from './audio-limits';
import { AudioTooLargeError, ProviderInputError } from './types';
import type { ProviderRequestContext, TranscriptionResult } from './types';
import {
  DEFAULT_AUDIO_EXTENSIONS,
  audioExtensionFromContentType,
  billableSeconds,
  fetchWithTimeout,
  logProviderEvent,
  providerHttpError,
  readJson200,
  splitVocabularyTerms,
} from './utils';

const OPENAI_URL = 'https://api.openai.com/v1/audio/transcriptions';
// OpenAI serves this model only over a Realtime WebSocket session, not on
// v1/audio/transcriptions. It stays registered (stt-models.ts), so the adapter
// refuses it before the key check or any upstream call.
const LIVE_ONLY_MODEL = 'gpt-live-transcribe';

// Models that accept a structured keyword list.
const KEYWORDS_MODELS = new Set(['gpt-transcribe']);
// OpenAI encodes array parameters on this endpoint with a trailing `[]`, one
// field per element — the same shape as the documented
// `timestamp_granularities[]`.
const KEYWORDS_FIELD = 'keywords[]';
const MAX_KEYWORDS = 100;
// Per-term ceiling, matching MAX_VOCABULARY_TERM_CHARS in the Rust core's
// `sanitize_vocabulary_word` — the canonical sanitizer the BYOK half of this
// feature routes through. Without it a pasted 400-character sentence went
// upstream as one "keyword", and every sibling adapter here caps term length.
// Like the canonical sanitizer, an over-long term is TRUNCATED, not dropped.
const MAX_KEYWORD_CHARS = 80;

/** Split a comma/newline vocabulary prompt into `keywords[]` values. */
function toKeywords(initialPrompt: string): string[] {
  // OpenAI documents that a keyword must be one line with no `<`, `>`, CR or LF;
  // the sanitize policy removes all of them.
  return splitVocabularyTerms(initialPrompt, {
    maxTerms: MAX_KEYWORDS,
    maxTermChars: MAX_KEYWORD_CHARS,
    sanitize: true,
    overLongTerm: 'truncate',
  });
}

interface OpenAIUsage {
  type?: string;
  seconds?: number;
}

export async function transcribeWithOpenAI(
  audio: ArrayBuffer,
  contentType: string,
  language?: string,
  initialPrompt?: string,
  context: ProviderRequestContext = {},
): Promise<TranscriptionResult> {
  const startedAt = performance.now();
  const provider = 'openai';
  const model = context.model || getProviderDef('openai').defaultModel;

  if (model === LIVE_ONLY_MODEL) {
    // Fail before spending a round trip, and name the reason. A
    // ProviderInputError on this self-only chain surfaces as a 400.
    throw new ProviderInputError(
      'OpenAI',
      400,
      `${LIVE_ONLY_MODEL} is a WebSocket-only model and is not served by /transcribe`,
    );
  }

  const apiKey = process.env.OPENAI_API_KEY;
  if (!apiKey) {
    throw new Error('OPENAI_API_KEY not configured');
  }

  const maxBytes = PROVIDER_AUDIO_CAPS.openai.adapterMaxBytes;
  if (audio.byteLength > maxBytes) {
    throw new AudioTooLargeError('OpenAI', audio.byteLength, maxBytes);
  }

  const ext = audioExtensionFromContentType(contentType, DEFAULT_AUDIO_EXTENSIONS) ?? 'wav';
  const formData = new AudioForm();
  formData.appendAudio('file', audio, contentType, `audio.${ext}`);
  formData.append('model', model);
  formData.append('response_format', 'json');

  // OpenAI's language hint expects an ISO-639-1 code (e.g. "en"/"pt"), not a
  // region-qualified BCP-47 tag — the resolver strips any region/script subtag
  // so a client-supplied "en-US"/"pt-BR" isn't rejected for this self-only
  // provider, and drops the hint entirely for a code the field cannot express.
  // The picker's list comes from Whisper's tokenizer, which is not purely
  // ISO-639-1: `haw` and `yue` are ISO-639-3 and have no 639-1 form, so they are
  // omitted and OpenAI auto-detects instead of being handed a value it cannot
  // parse.
  //
  // ON THE FIELD NAME — deliberately still the SINGULAR `language`, for every
  // model including `gpt-transcribe`. An earlier revision of this PR switched
  // the gpt-transcribe family to a plural `languages` on the strength of a doc
  // reading. That claim is unverified: no OpenAI SDK is vendored here, nothing
  // in this repo pins the field's type, and `scripts/language-code-probe.ts` was
  // written precisely to settle it and has never been run. If `languages` is
  // array-typed, OpenAI's multipart convention wants `languages[]` and a bare
  // scalar parses as the wrong type → 400. The openai fallback chain is
  // self-only, so that 400 is terminal — transcribe.ts returns 400
  // "Transcription input rejected" and the transcription fails outright, on a
  // model marked `isPopular` on both platforms. The worst case for the singular
  // field is the hint being ignored; the worst case for the plural one is total
  // failure, and this module's own rule is THE FALLBACK IS ALWAYS AUTO-DETECT,
  // NEVER AN ERROR. Run the probe's `openaiRow('gpt-transcribe', 'languages', …)`
  // rows before changing this line.
  const langCode = resolveProviderLanguage({ provider, model, language, context });
  if (langCode) {
    formData.append('language', langCode);
  }
  // gpt-transcribe takes a STRUCTURED keyword list; every other model only has
  // the free-text `prompt`. Sending the terms as keywords keeps them hints
  // rather than part of the instruction.
  const useKeywords = KEYWORDS_MODELS.has(model);
  const keywords = useKeywords && initialPrompt ? toKeywords(initialPrompt) : [];
  for (const keyword of keywords) {
    formData.append(KEYWORDS_FIELD, keyword);
  }
  if (initialPrompt && !useKeywords) {
    formData.append('prompt', initialPrompt);
  }

  logProviderEvent(provider, 'prepare', {
    model,
    audioBytes: audio.byteLength,
    contentType,
    language: language || 'auto',
    hasPrompt: Boolean(initialPrompt) && !useKeywords,
    keywordCount: keywords.length,
  }, context);

  const response = await fetchWithTimeout(provider, OPENAI_URL, {
    method: 'POST',
    headers: { Authorization: `Bearer ${apiKey}` },
    body: formData.body(),
  }, context);

  if (!response.ok) {
    throw await providerHttpError(provider, response, startedAt, context, {
      label: 'OpenAI',
      authStatuses: [401, 403],
      authMessage: 'OpenAI API key is invalid or unauthorized',
      failoverOn402: true,
      logDetails: { model },
    });
  }

  const data = await readJson200<{ text?: string; language?: string; duration?: number; usage?: OpenAIUsage }>(provider, 'OpenAI', response, startedAt, context);

  const transcript = data.text || '';
  // A duration-billed model's `usage` block carries the seconds OpenAI billed.
  // Never bill on the byte estimate alone when OpenAI reports a duration: it
  // reads a 16 kHz mono WAV as ~4x its length.
  const rawDuration = data.duration ?? data.usage?.seconds ?? 0;

  if (!transcript || transcript.trim().length === 0) {
    // A per-minute model keeps the goodwill $0 its duration-billed siblings
    // return for no speech.
    logProviderEvent(provider, 'no_speech', {
      model, elapsedMs: Math.round(performance.now() - startedAt), language: data.language,
      upstreamDurationSeconds: rawDuration > 0 ? rawDuration : null,
    }, context);
    return {
      text: '',
      language: data.language,
      durationSeconds: 0,
      costUsd: 0,
      source: 'no_speech',
    };
  }

  // Fail-closed: a successful transcript with a missing/non-positive duration
  // falls back to a byte-size estimate (never $0).
  const durationSeconds = billableSeconds(rawDuration, audio.byteLength);

  const costUsd = computeOpenAITranscriptionCost(model, { durationSeconds });

  logProviderEvent(provider, 'success', {
    model,
    elapsedMs: Math.round(performance.now() - startedAt),
    transcriptChars: transcript.length,
    durationSeconds,
    language: data.language,
  }, context);

  return {
    text: transcript,
    language: data.language,
    durationSeconds,
    costUsd,
    source: 'openai',
  };
}
