// GOOGLE CLOUD SPEECH-TO-TEXT V2 — CHIRP 3 PROVIDER
// Standard tier, phrase-list biasing (up to 1000 terms),
// 100+ languages, word timestamps.
//
// Auth: Bearer OAuth token derived from a service-account JSON, cached in Redis.
//
// Audio delivery path:
//   - <= GOOGLE_CHIRP_INLINE_MAX_BYTES (9.5 MB)  → inline base64 `content` → sync recognize
//   - >  GOOGLE_CHIRP_INLINE_MAX_BYTES + bucket  → upload to GCS → batchRecognize + poll
//   - >  GOOGLE_CHIRP_INLINE_MAX_BYTES + no bucket → 413 AudioTooLargeError
//
// Why two paths: sync `recognize` enforces TWO hard caps on Google's side —
// payload ≤ 10 MB AND audio duration ≤ ~60s — regardless of inline vs gs://
// delivery. batchRecognize lifts both and runs async (polled until done).
// We keep sync for small files because it skips the GCS round trip plus
// the operation poll loop, saving ~3–5 s on the hot path.

import { computeGoogleChirpTranscriptionCost } from '../lib/cost-calculator';
import { PROVIDER_AUDIO_CAPS } from './audio-limits';
import {
  deleteTranscriptionAudio,
  isGcsTranscriptionBucketConfigured,
  uploadTranscriptionAudio,
  type TranscriptionAudioRef,
} from './gcs-storage';
import { getGoogleAccessToken, invalidateGoogleAccessToken } from '../lib/google-auth';
import { resolveProviderLanguage } from './language-codes';
import { AudioTooLargeError, AudioTooLongError, ProviderUnavailableError } from './types';
import type { ProviderRequestContext, TranscriptionResult } from './types';
import {
  classifyProviderHttpError,
  estimateAudioSeconds,
  fetchWithTimeout,
  logProviderEvent,
  providerHttpError,
  readJson200,
  splitVocabularyTerms,
  type ProviderHttpErrorPolicy,
  sleep,
} from './utils';
import { readUpstreamError, safeErrorToken, upstreamErrorLogFields, type UpstreamErrorRead } from './upstream-error';

// The sync `recognize` inline cap, from the one per-provider table (audio-limits.ts).
const INLINE_MAX_BYTES = PROVIDER_AUDIO_CAPS['google-chirp'].adapterMaxBytes;

// Sync `recognize` enforces a ~60 s audio-duration cap independent of the
// 10 MB byte cap. Use 55 s as the gate to leave headroom for the byte-rate
// estimator being conservative on compressed audio.
const INLINE_AUDIO_MAX_SECONDS = 55;
// Sync `recognize` gets its own budget rather than the shared 15 s default in
// providers/utils.ts. Two reasons that default is wrong here:
//   1. Chirp's inline path is observed at ~5–15 s even for ~1 s of audio, so a
//      15 s ceiling sits exactly at the top of the normal range — no headroom.
//      Measured in CI on two adjacent ~1 s fixtures: ja-JP returned in 7.3 s,
//      hi-IN blew the 15 s budget, purely on upstream variance.
//   2. This branch admits up to INLINE_AUDIO_MAX_SECONDS (55 s) of audio, so
//      the budget has to cover the *longest* clip we send inline, not the
//      shortest. 45 s keeps margin at that cap while staying inside Fly's
//      per-request budget.
// Chirp is selfOnly, so a timeout here is a hard 502 with no fallback — worth
// being generous. Mirrors the explicit budgets already used for batch polling
// and GCS upload; only the inline call was left on the bare default.
const SYNC_RECOGNIZE_TIMEOUT_MS = 45_000;
// Submitting a long-running batch operation can have the same upstream startup
// variance as sync recognize. Pin its budget so this self-only provider never
// inherits the shared 15 s default and turns that variance into a hard 502.
const BATCH_SUBMIT_TIMEOUT_MS = 45_000;
const MAX_PHRASES = 1000;
const MAX_PHRASE_LEN = 100;
// batchRecognize polling. Real-world observed: a 90 s audio file on the
// default (immediate) processing path takes just over 90 s end-to-end, so
// 90 s is too aggressive a deadline. 300 s gives headroom for longer
// recordings while staying inside Fly's per-request budget. First poll waits
// only 500 ms (Google sometimes returns done=true almost immediately for the
// inline-result path), subsequent polls every 750 ms keep the spinner tight.
const BATCH_POLL_DEADLINE_MS = 300_000;
const BATCH_POLL_FIRST_DELAY_MS = 500;
const BATCH_POLL_INTERVAL_MS = 750;
const BATCH_POLL_FETCH_TIMEOUT_MS = 8_000;
// Log a `batch_progress` event every N polls so we can see in fly logs how
// long Google is actually taking — useful for tuning the constants above.
const BATCH_PROGRESS_LOG_EVERY = 10;
// Chirp 3 ships only in two multi-regions: `us` (Americas) and `eu` (Europe).
// `global` does NOT host chirp_3 — recognize calls return 400 INVALID_ARGUMENT
// "model 'chirp_3' does not exist in the location named 'global'".
// Ref: cloud.google.com/speech-to-text/v2/docs/chirp_3-model#regional_availability
const DEFAULT_REGION = 'us';

function getRegion(): string {
  const region = process.env.GOOGLE_SPEECH_REGION?.trim();
  return region && region.length > 0 ? region : DEFAULT_REGION;
}

function parsePhraseList(initialPrompt: string): string[] {
  return splitVocabularyTerms(initialPrompt, {
    maxTerms: MAX_PHRASES,
    maxTermChars: MAX_PHRASE_LEN,
  });
}

function base64Encode(audio: ArrayBuffer): string {
  return Buffer.from(audio).toString('base64');
}

/**
 * Parse an ISO 8601 duration string ("12.345s", "PT1M30S") into seconds.
 * Google Speech V2 returns simple second values like "12.5s" from `metadata`.
 */
function parseIsoDurationToSeconds(duration: string | undefined): number {
  if (!duration) return 0;
  const simple = /^(\d+(?:\.\d+)?)s$/.exec(duration);
  if (simple) {
    return Number.parseFloat(simple[1]);
  }
  const iso = /^PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?$/i.exec(duration);
  if (iso) {
    const hours = iso[1] ? Number.parseInt(iso[1], 10) : 0;
    const minutes = iso[2] ? Number.parseInt(iso[2], 10) : 0;
    const seconds = iso[3] ? Number.parseFloat(iso[3]) : 0;
    return hours * 3600 + minutes * 60 + seconds;
  }
  return 0;
}

export type ChirpDelivery = 'inline' | 'gcs+batch';

export interface ChirpDeliveryPlan {
  delivery: ChirpDelivery;
  estimatedSeconds: number;
  /** The payload fits the inline byte cap but not the ~60 s duration cap. */
  disqualifiedByDuration: boolean;
  /** No inline fit and no GCS bucket: the caller must 413. */
  tooLarge: boolean;
}

/**
 * Decide the audio delivery path. Inline is preferred when the payload fits
 * — it avoids two extra GCS round-trips. Larger payloads need a `gs://` URI
 * and v1 only enables that when GOOGLE_SPEECH_GCS_BUCKET is configured.
 * Sync `recognize` enforces BOTH a 10 MB byte cap AND a ~60 s duration cap,
 * so a compressed-audio payload that fits the byte cap can still 400 if it's
 * longer than ~60 s. Gate inline on duration as well as bytes.
 */
export function planChirpDelivery(
  byteLength: number,
  contentType: string,
  gcsConfigured: boolean,
): ChirpDeliveryPlan {
  const estimatedSeconds = estimateAudioSeconds(byteLength, contentType);
  const fitsInlineBytes = byteLength <= INLINE_MAX_BYTES;
  const fitsInlineSeconds = estimatedSeconds <= INLINE_AUDIO_MAX_SECONDS;
  const useInlineAudio = fitsInlineBytes && fitsInlineSeconds;
  return {
    delivery: useInlineAudio ? 'inline' : 'gcs+batch',
    estimatedSeconds,
    disqualifiedByDuration: fitsInlineBytes && !fitsInlineSeconds,
    tooLarge: !useInlineAudio && !gcsConfigured,
  };
}

export function chirpEndpoints(projectId: string, region: string): { syncUrl: string; batchUrl: string } {
  const base = `https://${region}-speech.googleapis.com/v2/projects/${projectId}/locations/${region}/recognizers/_`;
  return { syncUrl: `${base}:recognize`, batchUrl: `${base}:batchRecognize` };
}

/**
 * Build the Speech V2 recognition config for a resolved locale (null means
 * auto-detect) and an already-parsed phrase list.
 */
export function buildChirpConfig(resolvedLocale: string | null, phrases: string[]): Record<string, unknown> {
  const config: Record<string, unknown> = {
    autoDecodingConfig: {},
    // Per Chirp 3 docs: `languageCodes: ["auto"]` is the documented sentinel
    // for unrestricted automatic language detection. Other forms (empty array,
    // omitted field, "und", null) are rejected by V2. Monolingual requests
    // pass the single BCP-47 locale instead.
    // Ref: cloud.google.com/speech-to-text/v2/docs/chirp_3-model
    languageCodes: resolvedLocale ? [resolvedLocale] : ['auto'],
    model: 'chirp_3',
  };
  // Speech V2 model adaptation (phrase biasing). Chirp 3 now documents this as
  // GA with a dictionary of up to 1,000 phrases, so we send an inline phrase
  // set rather than dropping the terms.
  // Ref: https://docs.cloud.google.com/speech-to-text/v2/docs/chirp_3-model
  //
  // History (read before removing the fallback in `configWithoutAdaptation`):
  // an earlier integration sent `config.adaptation` against chirp_3 and Google
  // answered 404 NOT_FOUND ("Requested entity was not found"), which failed the
  // whole request even though phrases are advisory. Biasing is a nice-to-have
  // and transcription is not, so a request rejected WITH adaptation is retried
  // once WITHOUT it instead of surfacing the error. If the 404 ever comes back,
  // users lose the biasing and keep their transcript.
  if (phrases.length > 0) {
    config.adaptation = {
      phraseSets: [{ inlinePhraseSet: { phrases: phrases.map((value) => ({ value })) } }],
    };
  }
  return config;
}

/** The same config with the advisory `adaptation` block removed. */
export function configWithoutAdaptation(config: Record<string, unknown>): Record<string, unknown> {
  const { adaptation: _dropped, ...rest } = config;
  return rest;
}

export async function transcribeWithGoogleChirp(
  audio: ArrayBuffer,
  contentType: string,
  language?: string,
  initialPrompt?: string,
  context: ProviderRequestContext = {},
): Promise<TranscriptionResult> {
  const startedAt = performance.now();
  const provider = 'google-chirp';

  const projectId = process.env.GOOGLE_PROJECT_ID;
  if (!projectId) {
    throw new Error('GOOGLE_PROJECT_ID not configured');
  }

  const plan = planChirpDelivery(audio.byteLength, contentType, isGcsTranscriptionBucketConfigured());
  if (plan.disqualifiedByDuration) {
    logProviderEvent(provider, 'inline_disqualified_by_duration', {
      audioBytes: audio.byteLength,
      estimatedSeconds: plan.estimatedSeconds,
      inlineMaxSeconds: INLINE_AUDIO_MAX_SECONDS,
    }, context);
  }
  if (plan.tooLarge) {
    logProviderEvent(provider, 'audio_too_large', {
      audioBytes: audio.byteLength,
      inlineMaxBytes: INLINE_MAX_BYTES,
      gcsConfigured: false,
    }, context);
    if (plan.disqualifiedByDuration) {
      throw new AudioTooLongError(
        'Google Chirp', audio.byteLength, INLINE_MAX_BYTES, plan.estimatedSeconds, INLINE_AUDIO_MAX_SECONDS,
      );
    }
    throw new AudioTooLargeError('Google Chirp', audio.byteLength, INLINE_MAX_BYTES);
  }

  const region = getRegion();
  const { syncUrl, batchUrl } = chirpEndpoints(projectId, region);

  // Speech V2 expects a canonical BCP-47 LOCALE (`en-US`), not a bare primary
  // subtag — which is exactly what the desktop pickers send. Passing `language`
  // through untouched therefore 400'd on 73 of the 75 codes the picker offers
  // (everything except `auto` and `sw`), and because the client treats a server
  // error as retryable, a permanent rejection was retried four times before it
  // surfaced. The user saw a ~27-second hang rather than an error.
  //
  // `resolveProviderLanguage` expands the subtag, honours a region/script the
  // client already qualified, and returns null (logging `language_unmappable`)
  // when nothing maps — so an unknown code degrades to auto-detect instead of a
  // request we already know Google will refuse.
  const resolvedLocale = resolveProviderLanguage({
    provider, model: 'chirp_3', language, context,
  });
  const phrases = initialPrompt ? parsePhraseList(initialPrompt) : [];
  const config = buildChirpConfig(resolvedLocale, phrases);

  // Allocated before the try so the finally block can clean up even when
  // the upload throws part way through.
  let gcsRef: TranscriptionAudioRef | null = null;
  let currentOperationName: string | null = null;
  const delivery = plan.delivery;

  try {
    logProviderEvent(provider, 'prepare', {
      audioBytes: audio.byteLength,
      contentType,
      language: language || 'auto',
      // What actually went out, after locale expansion. `auto` means either the
      // user picked Automatic or the code had no Chirp locale.
      languageCodeSent: resolvedLocale ?? 'auto',
      phraseCount: phrases.length,
      region,
      delivery,
    }, context);

    let normalized: NormalizedTranscript;

    if (delivery === 'inline') {
      normalized = await recognizeInline({
        audio, syncUrl, config, phraseCount: phrases.length, provider, startedAt, context,
      });
    } else {
      // Upload to GCS, submit a batchRecognize operation, then poll until done.
      // batchRecognize lifts both the 10 MB and ~60 s caps that sync recognize
      // enforces — necessary for long recordings.
      const upload = await uploadTranscriptionAudio(audio, contentType, context);
      gcsRef = { bucket: upload.bucket, objectName: upload.objectName };

      normalized = await runBatchRecognize({
        region,
        batchUrl,
        gcsUri: upload.gcsUri,
        config,
        // Submit-time only: same advisory-biasing fallback as the inline path.
        fallbackConfig: phrases.length > 0 ? configWithoutAdaptation(config) : undefined,
        phraseCount: phrases.length,
        provider,
        startedAt,
        context,
        onOperationStarted: (name) => {
          currentOperationName = name;
        },
      });
      // Successful completion — operation is `done: true`, skip the cancel in
      // `finally` so we don't pay for a no-op API call on the happy path.
      currentOperationName = null;
    }

    return buildChirpResult(normalized, audio, contentType, delivery, provider, startedAt, context);
  } finally {
    // Always delete the scratch object — even on throw. `deleteTranscriptionAudio`
    // swallows its own errors so we never mask the original failure.
    if (gcsRef) {
      await deleteTranscriptionAudio(gcsRef, context);
    }
    // If a batch operation was submitted but we're unwinding (timeout or
    // throw), cancel it — otherwise Google keeps running and bills us for
    // a result we'll throw away. Submit-race window: if the submit hit our
    // timeout before we read `name`, `currentOperationName` stays null and
    // we can't cancel — the GCS object delete + Google's 404 on the scratch
    // file is the natural failure signal.
    if (currentOperationName) {
      await cancelBatchOperation(region, currentOperationName, provider, context);
    }
  }
}

interface InlineRecognizeParams {
  audio: ArrayBuffer;
  syncUrl: string;
  config: Record<string, unknown>;
  phraseCount: number;
  provider: string;
  startedAt: number;
  context: ProviderRequestContext;
}

/**
 * Sync `recognize` with inline base64 audio. A request rejected because of the
 * advisory phrase set is retried once without it (see `buildChirpConfig`).
 */
async function recognizeInline(params: InlineRecognizeParams): Promise<NormalizedTranscript> {
  const { audio, syncUrl, config, phraseCount, provider, startedAt, context } = params;
  const content = base64Encode(audio);
  const accessToken = await getGoogleAccessToken();
  const recognize = (body: Record<string, unknown>) => fetchWithTimeout(provider, syncUrl, {
    method: 'POST',
    headers: {
      'Authorization': `Bearer ${accessToken}`,
      'Content-Type': 'application/json',
    },
    body: JSON.stringify(body),
  }, context, SYNC_RECOGNIZE_TIMEOUT_MS);

  let response = await recognize({ config, content });
  let errorRead: UpstreamErrorRead | undefined;

  if (!response.ok) {
    const rejection = await classifyRejection(response, phraseCount > 0);
    errorRead = rejection.upstreamError;
    if (rejection.retryWithoutAdaptation) {
      // Never the body: a phrase-set 400 quotes the user's vocabulary (#2163).
      logProviderEvent(provider, 'adaptation_rejected_retrying_without', {
        ...upstreamErrorLogFields(rejection.upstreamError.fields),
        phraseCount,
        delivery: 'inline',
      }, context);
      response = await recognize({ config: configWithoutAdaptation(config), content });
      errorRead = undefined;
    }
  }

  if (!response.ok) {
    throw await speechHttpError(provider, response, startedAt, context, errorRead);
  }

  const data = await readSpeech200<SpeechRecognizeResponse>(response, provider, 'sync_recognize', startedAt, context);
  return normalizeSpeechResults(data.results, data.metadata);
}

/** Turn a normalized transcript into the billed result, logging the outcome. */
function buildChirpResult(
  normalized: NormalizedTranscript,
  audio: ArrayBuffer,
  contentType: string,
  delivery: ChirpDelivery,
  provider: string,
  startedAt: number,
  context: ProviderRequestContext,
): TranscriptionResult {
  const transcript = normalized.transcript;
  const detectedLanguage = normalized.languageCode;
  const rawBilled = normalized.billedDuration;

  // Captured BEFORE the byte-estimate overwrite below: our guess must never be
  // recorded as the upstream's reported duration.
  const rawUpstreamDurationSeconds = parseIsoDurationToSeconds(rawBilled);
  let durationSeconds = rawUpstreamDurationSeconds;
  if (durationSeconds <= 0) {
    // Estimate from byte length using a content-type-aware bytes-per-second
    // table. Raw PCM (32 kB/s) over-bills compressed audio by up to 10× if
    // applied blindly; the table picks a representative rate per codec so
    // an empty-`totalBilledDuration` response still bills a sensible value.
    const estimatedSeconds = estimateAudioSeconds(audio.byteLength, contentType);
    logProviderEvent(provider, 'billed_duration_missing', {
      metadataKeys: normalized.metadataKeys,
      audioBytes: audio.byteLength,
      contentType,
      estimatedSeconds,
    }, context);
    durationSeconds = estimatedSeconds;
  }

  if (!transcript || transcript.length === 0) {
    logProviderEvent(provider, 'no_speech', {
      elapsedMs: Math.round(performance.now() - startedAt),
      detectedLanguage,
      upstreamDurationSeconds: rawUpstreamDurationSeconds > 0 ? rawUpstreamDurationSeconds : null,
    }, context);
    return {
      text: '',
      language: detectedLanguage,
      durationSeconds: 0,
      costUsd: 0,
      source: 'no_speech',
    };
  }

  logProviderEvent(provider, 'success', {
    elapsedMs: Math.round(performance.now() - startedAt),
    transcriptChars: transcript.length,
    durationSeconds,
    detectedLanguage,
    delivery,
  }, context);

  return {
    text: transcript,
    language: detectedLanguage,
    durationSeconds,
    costUsd: computeGoogleChirpTranscriptionCost(durationSeconds),
    source: 'google-chirp',
  };
}

// Shape returned by both sync recognize and the per-file slice of batchRecognize.
// `metadata.totalBilledDuration` lives on the same object in both responses.
interface SpeechRecognizeResponse {
  results?: Array<{
    alternatives?: Array<{ transcript?: string }>;
    languageCode?: string;
  }>;
  metadata?: Record<string, unknown>;
}

interface NormalizedTranscript {
  transcript: string;
  languageCode: string | undefined;
  billedDuration: string | undefined;
  metadataKeys: string[];
}

function normalizeSpeechResults(
  results: SpeechRecognizeResponse['results'],
  metadata: SpeechRecognizeResponse['metadata'],
): NormalizedTranscript {
  const transcript = (results ?? [])
    .map(r => r.alternatives?.[0]?.transcript ?? '')
    .filter(t => t.length > 0)
    .join(' ')
    .trim();
  const languageCode = results?.find(r => r.languageCode)?.languageCode;

  // Google V2 documents `totalBilledDuration` as "When available, billed
  // audio seconds." The "when available" caveat means we have to defend:
  // missing the field would silently bill 0 and the customer rides free.
  // Try the canonical key, fall back to plausible alternates; the caller
  // estimates from bytes if all fail.
  const meta = (metadata ?? {}) as Record<string, unknown>;
  const pickString = (key: string) =>
    typeof meta[key] === 'string' && (meta[key] as string).length > 0 ? (meta[key] as string) : undefined;
  const billedDuration =
    pickString('totalBilledDuration') ??
    pickString('totalBilledTime') ??
    pickString('billedDuration');

  return {
    transcript,
    languageCode,
    billedDuration,
    metadataKeys: Object.keys(meta),
  };
}

/**
 * Decide whether a rejected request should be retried without the advisory
 * `adaptation` block, reading the error body exactly once.
 *
 * The body read is not optional: it is what releases the socket, and it is what
 * keeps this from re-sending a payload that will fail identically.
 *
 * - **404** retries. Google reports an unusable phrase set as a bare
 *   `Requested entity was not found.` with nothing about adaptation in it, so a
 *   body match would defeat the whole fallback. On the sync path there is no
 *   other 404 shape; on the batch path the submit only runs after a successful
 *   upload.
 * - **400** retries ONLY when the body names the biasing machinery. 400 is the
 *   status Google uses for the ~60 s sync duration cap, an unusable audio
 *   config and a wrong `GOOGLE_SPEECH_REGION` — none of which get better on a
 *   second identical attempt.
 * - Anything else never retries.
 */
async function classifyRejection(
  response: Response,
  hasPhrases: boolean,
): Promise<{ retryWithoutAdaptation: boolean; upstreamError: UpstreamErrorRead }> {
  // `classifierText` is for classification only (here, and the quota test in
  // `classifyProviderHttpError`): it can quote the phrase list, so it is
  // never logged (#2163).
  const upstreamError = await readUpstreamError(response);
  if (!hasPhrases) {
    return { retryWithoutAdaptation: false, upstreamError };
  }
  if (response.status === 404) {
    return { retryWithoutAdaptation: true, upstreamError };
  }
  if (response.status === 400 && /adaptation|phrase[_ ]?set|phrases/i.test(upstreamError.classifierText)) {
    return { retryWithoutAdaptation: true, upstreamError };
  }
  return { retryWithoutAdaptation: false, upstreamError };
}

/**
 * Chirp's ladder on the shared helper: only 429 and 5xx fail over. Every other
 * status ends the request with a plain `Error` — Chirp is self-only, so there
 * is no sibling to try.
 */
const SPEECH_HTTP_ERROR_POLICY: ProviderHttpErrorPolicy = {
  label: 'Google Chirp',
  authStatuses: [],
  terminalStatuses: {
    401: 'Google Speech credentials are invalid or expired',
    // V2 returns 403 for "billing not enabled" as well as "service account
    // lacks roles/speech.editor". Surface both possibilities.
    403: 'Google Speech access denied — check service account roles and billing',
    // Listed so an out-of-credits body cannot turn it into a failover: a 402
    // has always ended the request here, like any other unmapped 4xx.
    402: 'Google Chirp error: 402',
  },
  otherStatusError: (status) => new Error(`Google Chirp error: ${status}`),
};

function speechHttpError(
  provider: string,
  response: Response,
  startedAt: number,
  context: ProviderRequestContext,
  /** Body already read by `classifyRejection`; a Response body reads once. */
  preRead?: UpstreamErrorRead,
): Promise<Error> {
  return preRead
    ? Promise.resolve(classifyProviderHttpError(provider, preRead, startedAt, context, SPEECH_HTTP_ERROR_POLICY))
    : providerHttpError(provider, response, startedAt, context, SPEECH_HTTP_ERROR_POLICY);
}

interface BatchRecognizeParams {
  region: string;
  batchUrl: string;
  gcsUri: string;
  config: Record<string, unknown>;
  /**
   * Config to re-submit with when the first submit is rejected in a way that
   * points at the advisory `adaptation` block (400 / 404). Undefined when there
   * is nothing advisory to drop.
   */
  fallbackConfig?: Record<string, unknown>;
  /** Phrase count, for the retry log line only. */
  phraseCount?: number;
  provider: string;
  startedAt: number;
  context: ProviderRequestContext;
  /**
   * Called once `submitData.name` is read, so the outer `finally` can issue
   * an `operations.cancel` if the request later throws or times out. Without
   * this we'd keep paying Google for a result we throw away.
   */
  onOperationStarted?: (operationName: string) => void;
}

/**
 * Submit a batchRecognize long-running operation against the given gs:// URI,
 * then poll the operations endpoint until done (or deadline). Returns the
 * normalized transcript pulled out of `response.results[<uri>].transcript`.
 *
 * batchRecognize is the only Speech V2 path that lifts both the 10 MB payload
 * cap and the ~60 s duration cap that sync `recognize` enforces. We pin
 * `inlineResponseConfig: {}` so results come back in the operation response
 * itself — no second GCS round trip to fetch them from a bucket.
 */
async function runBatchRecognize(params: BatchRecognizeParams): Promise<NormalizedTranscript> {
  const {
    region, batchUrl, gcsUri, config, fallbackConfig, phraseCount,
    provider, startedAt, context, onOperationStarted,
  } = params;
  const accessToken = await getGoogleAccessToken();

  const submit = (submitConfig: Record<string, unknown>) => fetchWithTimeout(provider, batchUrl, {
    method: 'POST',
    headers: {
      'Authorization': `Bearer ${accessToken}`,
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({
      config: submitConfig,
      files: [{ uri: gcsUri }],
      recognitionOutputConfig: { inlineResponseConfig: {} },
      // No `processingStrategy` here — that field defaults to
      // `PROCESSING_STRATEGY_UNSPECIFIED`, which is Google's IMMEDIATE path
      // (results within seconds-to-minutes). The named `DYNAMIC_BATCHING`
      // enum is the opposite: a deferred low-cost queue fulfilled within 24
      // hours. We want immediate fulfilment for interactive transcription;
      // omitting the field is the correct way to opt in.
    }),
  }, context, BATCH_SUBMIT_TIMEOUT_MS);

  let submitResponse = await submit(config);
  let submitErrorRead: UpstreamErrorRead | undefined;

  // Advisory biasing must never cost the transcript — see the adaptation note
  // in `transcribeWithGoogleChirp`. Retried at submit time only, so a poll-time
  // failure never re-runs an operation we are already being billed for, and
  // through the SAME predicate as the inline path so the two cannot drift.
  if (!submitResponse.ok) {
    const rejection = await classifyRejection(submitResponse, Boolean(fallbackConfig));
    submitErrorRead = rejection.upstreamError;
    if (rejection.retryWithoutAdaptation && fallbackConfig) {
      logProviderEvent(provider, 'adaptation_rejected_retrying_without', {
        ...upstreamErrorLogFields(rejection.upstreamError.fields),
        phraseCount: phraseCount ?? 0,
        delivery: 'gcs+batch',
      }, context);
      submitResponse = await submit(fallbackConfig);
      submitErrorRead = undefined;
    }
  }

  if (!submitResponse.ok) {
    throw await speechHttpError(provider, submitResponse, startedAt, context, submitErrorRead);
  }

  const submitData = await readSpeech200<{ name?: string }>(submitResponse, provider, 'batch_submit', startedAt, context);
  if (!submitData.name) {
    throw new Error('Google Speech batchRecognize did not return an operation name');
  }
  const operationName = submitData.name;
  const operationUrl = `https://${region}-speech.googleapis.com/v2/${operationName}`;
  onOperationStarted?.(operationName);

  logProviderEvent(provider, 'batch_submitted', {
    operationName,
    submitMs: Math.round(performance.now() - startedAt),
  }, context);

  const deadline = performance.now() + BATCH_POLL_DEADLINE_MS;
  const pollStart = performance.now();
  let pollAttempts = 0;
  let refreshedToken = false;
  let pollAccessToken = accessToken;
  await sleep(BATCH_POLL_FIRST_DELAY_MS);

  while (performance.now() < deadline) {
    pollAttempts++;
    let pollData: BatchOperationResponse;
    try {
      pollData = await pollOperation(operationUrl, pollAccessToken, provider, startedAt, context);
    } catch (error) {
      // One-shot token refresh: if the cached token expired mid-poll,
      // invalidate the Redis entry, re-mint, and retry this iteration.
      // A second 401 surfaces unwrapped — matches the sync-path behaviour.
      const message = error instanceof Error ? error.message : String(error);
      if (!refreshedToken && message.includes('Google Speech credentials are invalid or expired')) {
        await invalidateGoogleAccessToken();
        pollAccessToken = await getGoogleAccessToken();
        refreshedToken = true;
        logProviderEvent(provider, 'batch_token_refreshed', {
          attempts: pollAttempts,
          elapsedMs: Math.round(performance.now() - startedAt),
        }, context);
        continue;
      }
      throw error;
    }
    if (pollAttempts % BATCH_PROGRESS_LOG_EVERY === 0) {
      logProviderEvent(provider, 'batch_progress', {
        attempts: pollAttempts,
        pollElapsedMs: Math.round(performance.now() - pollStart),
        progressPercent: pollData.metadata?.progressPercent,
      }, context);
    }

    if (pollData.done) {
      logProviderEvent(provider, 'batch_done', {
        attempts: pollAttempts,
        elapsedMs: Math.round(performance.now() - startedAt),
      }, context);

      // The code only: transcribe.ts logs this message, and Google's
      // `message` can quote the request it failed on (#2163).
      if (pollData.error) {
        throw new Error(
          `Google Speech batchRecognize failed (${safeErrorToken(pollData.error.code) ?? 'unknown'})`,
        );
      }

      const results = pollData.response?.results ?? {};
      // batchRecognize keys results by the input file URI, so we look up our
      // own gs:// URI. Defensive fallback: if Google changes the keying we
      // still pull the first file's transcript rather than zero-billing.
      const fileResult = results[gcsUri] ?? Object.values(results)[0];
      if (!fileResult) {
        // No fileResult means we silently zero-bill — emit an event so
        // operators can alert on it. Mirrors `billed_duration_missing` above.
        logProviderEvent(provider, 'batch_empty_results', {
          operationName,
          resultsKeys: Object.keys(results),
          gcsUri,
        }, context);
        return { transcript: '', languageCode: undefined, billedDuration: undefined, metadataKeys: [] };
      }

      if (fileResult.error) {
        throw new Error(
          `Google Speech batchRecognize file error (${safeErrorToken(fileResult.error.code) ?? 'unknown'})`,
        );
      }

      // batchRecognize's `totalBilledDuration` lives on `fileResult.metadata`,
      // NOT on `fileResult.transcript.metadata` (where sync recognize puts it
      // and where the V2 schema docs imply). `transcript.metadata.prompt` is
      // unrelated config echo. Merge the candidate metadata levels so we pick
      // up the billed duration wherever Google places it — if they move it
      // again the merge still wins, and the byte-estimate stays as a backstop.
      return normalizeSpeechResults(
        fileResult.transcript?.results,
        mergeMetadata(
          pollData.metadata as Record<string, unknown> | undefined,
          fileResult.transcript?.metadata,
          fileResult.metadata,
        ),
      );
    }

    await sleep(BATCH_POLL_INTERVAL_MS);
  }

  logProviderEvent(provider, 'batch_timeout', {
    attempts: pollAttempts,
    deadlineMs: BATCH_POLL_DEADLINE_MS,
  }, context);
  throw new ProviderUnavailableError(
    'Google Chirp',
    `batchRecognize did not complete within ${BATCH_POLL_DEADLINE_MS}ms`,
  );
}

interface BatchOperationResponse {
  done?: boolean;
  error?: { code: number; message: string };
  metadata?: {
    progressPercent?: number;
    [key: string]: unknown;
  };
  response?: {
    results?: Record<string, {
      // batchRecognize wraps each file's results in `transcript` (results +
      // prompt-echo metadata) AND separately exposes `metadata` at the file
      // level — that's where `totalBilledDuration` actually lives.
      transcript?: SpeechRecognizeResponse;
      metadata?: Record<string, unknown>;
      error?: { code: number; message: string };
    }>;
  };
}

async function pollOperation(
  url: string,
  accessToken: string,
  provider: string,
  startedAt: number,
  context: ProviderRequestContext,
): Promise<BatchOperationResponse> {
  let response: Response;
  try {
    response = await fetchWithTimeout(
      provider,
      url,
      {
        method: 'GET',
        headers: { 'Authorization': `Bearer ${accessToken}` },
      },
      context,
      BATCH_POLL_FETCH_TIMEOUT_MS,
    );
  } catch (error) {
    // A network error or per-request timeout on ONE poll is as transient as a
    // 5xx poll: the operation is already running and billed, so retry next
    // tick until the deadline rather than abandoning it (#2923).
    // fetchWithTimeout already logged the transport_error detail.
    if (!(error instanceof ProviderUnavailableError)) throw error;
    logProviderEvent(provider, 'batch_poll_transient', { kind: error.kind }, context);
    return { done: false };
  }

  if (!response.ok) {
    // 429 / 5xx on poll → retry next tick. Any other failure surfaces via
    // speechHttpError so 401 → "credentials invalid/expired" and others
    // hit the typed-error contract transcribe.ts routes on.
    if (response.status === 429 || response.status >= 500) {
      logProviderEvent(provider, 'batch_poll_transient', {
        status: response.status,
      }, context);
      return { done: false };
    }
    throw await speechHttpError(provider, response, startedAt, context);
  }

  try {
    return await readSpeech200<BatchOperationResponse>(response, provider, 'batch_poll', startedAt, context);
  } catch (error) {
    // A body that went silent is the same blip as a poll that timed out above.
    // A body that arrived but is unusable still ends the job.
    if (!(error instanceof ProviderUnavailableError) || error.kind !== 'timeout') throw error;
    logProviderEvent(provider, 'batch_poll_transient', { kind: error.kind }, context);
    return { done: false };
  }
}

/**
 * Best-effort cancel of an in-flight batchRecognize operation. Mirrors
 * `deleteTranscriptionAudio`: errors are swallowed and logged so cleanup
 * never masks the original failure. Used by the outer `finally` to stop
 * Google from charging us for a result we're about to throw away.
 */
async function cancelBatchOperation(
  region: string,
  operationName: string,
  provider: string,
  context: ProviderRequestContext,
): Promise<void> {
  try {
    // Mint a fresh token rather than reusing the (possibly stale-after-refresh)
    // poll-loop token. Mirrors `deleteTranscriptionAudio`'s pattern.
    const accessToken = await getGoogleAccessToken();
    const url = `https://${region}-speech.googleapis.com/v2/${operationName}:cancel`;
    const response = await fetchWithTimeout(
      provider,
      url,
      {
        method: 'POST',
        headers: {
          'Authorization': `Bearer ${accessToken}`,
          'Content-Type': 'application/json',
        },
        body: '{}',
      },
      context,
      BATCH_POLL_FETCH_TIMEOUT_MS,
    );
    logProviderEvent(provider, 'operation_cancelled', {
      operationName,
      status: response.status,
    }, context);
  } catch (error) {
    logProviderEvent(provider, 'operation_cancel_failed', {
      operationName,
      message: error instanceof Error ? error.message : String(error),
    }, context);
  }
}

/**
 * Merge candidate metadata objects, last-write-wins for any keys present in
 * more than one. Used to flatten the multiple levels at which batchRecognize
 * scatters billed-duration info (per-transcript, per-file, per-operation).
 */
function mergeMetadata(
  ...sources: Array<Record<string, unknown> | undefined>
): Record<string, unknown> {
  const merged: Record<string, unknown> = {};
  for (const src of sources) {
    if (!src) continue;
    for (const [k, v] of Object.entries(src)) {
      if (v !== undefined && v !== null) {
        merged[k] = v;
      }
    }
  }
  return merged;
}

/**
 * Read a Speech 200 body through the shared `readJson200` contract (#2176).
 * An empty, unreadable, non-JSON or non-object body (`null`, an array) is a
 * `bad_response` ProviderUnavailableError, so Chirp answers the same 502 as
 * any other unavailable provider instead of a 500, and no part of the body
 * (the user's transcript) is logged. The phase rides in the label, so the
 * route's failure log still says which call it was.
 */
function readSpeech200<T extends object>(
  response: Response,
  provider: string,
  phase: 'sync_recognize' | 'batch_submit' | 'batch_poll',
  startedAt: number,
  context: ProviderRequestContext,
): Promise<Partial<T>> {
  return readJson200<T>(provider, `Google Chirp ${phase}`, response, startedAt, context);
}
