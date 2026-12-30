import { AsyncLocalStorage } from 'node:async_hooks';
import { EmptyTranscriptError, ProviderAuthError, ProviderInputError, ProviderUnavailableError } from './types';
import type { OutOfCreditsReason, ProviderUnavailableKind } from '../lib/errors';
import { captureOutOfCredits, type ProviderSurface } from '../lib/error-tracking';
import type { ProviderRequestContext, TranscriptionResult } from './types';
import { backgroundWork } from '../lib/background-work';
import { BYTES_PER_MINUTE_ESTIMATE } from '../lib/constants';
import { isBodyTimeout, limitBodyRead, readBodyText } from './response-body';
import { readUpstreamError, upstreamErrorLogFields, upstreamErrorReason, type UpstreamErrorRead } from './upstream-error';

const DEFAULT_PROVIDER_TIMEOUT_MS = 15_000;

// Audio-upload timeout budget, scaled with payload size. The default 15s is fine
// for the small create/poll/transcript calls, but an upload that re-sends the
// whole recording (AssemblyAI /v2/upload, Soniox /v1/files, Azure MAI multipart)
// can far exceed 15s for the large files these async/large-cap providers accept —
// aborting mid-upload would surface as a spurious 502. Floor 30s + 1s per 100 KB.
// gcs-storage's GCS upload (Chirp's large-file path) uses this same budget.
const UPLOAD_TIMEOUT_FLOOR_MS = 30_000;
const UPLOAD_TIMEOUT_PER_100KB_MS = 1_000;
export function computeUploadTimeoutMs(byteLength: number): number {
  return Math.max(UPLOAD_TIMEOUT_FLOOR_MS, Math.ceil(byteLength / 100_000) * UPLOAD_TIMEOUT_PER_100KB_MS);
}

/**
 * Conservative audio-duration estimate (seconds) from the encoded byte length,
 * for fail-closed billing when an upstream returns a successful transcript but
 * omits the duration/usage we'd normally bill on (64 kbps encoded). The route's
 * preflight reservation no longer uses this rate: it reads the container, or
 * assumes 8 kbps (lib/audio-duration.ts, #2483).
 */
export function estimateSecondsFromBytes(byteLength: number): number {
  return (byteLength / BYTES_PER_MINUTE_ESTIMATE) * 60;
}

/**
 * Representative bytes-per-second per container, for the duration estimates that
 * have to be roughly RIGHT rather than deliberately conservative — Chirp's
 * inline/duration gate and missing-`totalBilledDuration` fallback, and the
 * /latency page's clip-length bucketing.
 *
 * The desktop apps upload 16 kHz/16-bit mono WAV (32,000 B/s), so the flat
 * 64 kbps assumption behind estimateSecondsFromBytes() overstates their clips
 * by ~4×. Unknown or compressed containers fall back to 16,000 B/s (128 kbps),
 * which is the middle of the range we actually receive.
 *
 * Match order is the order google-chirp.ts's if/else chain used before this
 * moved here — a content type carrying two hints (`audio/mp4; codecs=opus`)
 * resolves to the first entry that matches. Keep it stable.
 */
const BYTES_PER_SECOND_BY_CONTAINER: ReadonlyArray<{ hints: readonly string[]; bytesPerSecond: number }> = [
  { hints: ['wav', 'pcm'], bytesPerSecond: 32_000 },
  { hints: ['opus', 'webm'], bytesPerSecond: 8_000 },
  { hints: ['flac', 'ogg'], bytesPerSecond: 32_000 },
  { hints: ['mp3', 'mpeg'], bytesPerSecond: 16_000 },
  { hints: ['m4a', 'mp4', 'aac'], bytesPerSecond: 16_000 },
];

const DEFAULT_BYTES_PER_SECOND = 16_000;

/**
 * Estimate audio duration (seconds) from byte length using the rate for the
 * request's Content-Type. Over-estimates slightly on compressed audio and
 * under-estimates slightly on raw — both preferable to being an order of
 * magnitude out on the WAV every desktop client sends.
 */
export function estimateAudioSeconds(byteLength: number, contentType: string): number {
  const lower = (contentType || '').toLowerCase();
  const match = BYTES_PER_SECOND_BY_CONTAINER.find(({ hints }) =>
    hints.some((hint) => lower.includes(hint)),
  );

  return byteLength / (match?.bytesPerSecond ?? DEFAULT_BYTES_PER_SECOND);
}

/**
 * Whether the caller asked for a specific language, rather than auto-detect.
 *
 * `undefined`, `''` and `'auto'` (any case) all mean auto-detect: the client
 * sends the literal string `auto` for "detect the language", and omits the
 * param entirely on older builds. Every adapter had its own copy of the same
 * `language && language.toLowerCase() !== 'auto'` test, so the meaning of
 * "explicit language" was defined in ten places at once.
 *
 * Declared as a type predicate so a call site keeps the `string` narrowing the
 * inline expression used to give it.
 */
export function isExplicitLanguage(language: string | undefined): language is string {
  return !!language && language.toLowerCase() !== 'auto';
}

/**
 * The caller's explicit language reduced to its bare primary subtag
 * (`'en-US'` → `'en'`, `'pt_BR'` → `'pt'`), or `undefined` for auto-detect.
 *
 * Almost every upstream here wants an ISO-639-1 code and rejects — or silently
 * ignores — a region-qualified BCP-47 tag, so each adapter independently grew
 * the same `language.toLowerCase().split(/[-_]/)[0]` reduction. Google Chirp is
 * the exception: Speech V2 wants the canonical BCP-47 code, so it uses
 * {@link isExplicitLanguage} and passes the tag through untouched.
 *
 * Deliberately does NOT trim: the inline copies did not, and a caller that
 * needs trimming (AssemblyAI's sync path) trims before calling. Callers that
 * must reproduce the inline behaviour for a degenerate tag like `'-en'` (which
 * reduces to `''`) should test against `undefined`, not truthiness.
 */
export function explicitLanguageSubtag(language: string | undefined): string | undefined {
  return isExplicitLanguage(language) ? language.toLowerCase().split(/[-_]/)[0] : undefined;
}

/**
 * Per-upstream limits for {@link splitVocabularyTerms}. Everything NOT
 * expressed here is identical across the adapters and lives in the helper: the
 * `,` / newline / `;` separators, the leading-bullet strip, and dropping empty
 * terms.
 */
export interface VocabularyTermPolicy {
  /** Maximum number of terms forwarded upstream. */
  maxTerms: number;
  /**
   * Drop a term longer than this many characters. Omit for no length limit —
   * Gemini receives the terms as prose, so no upstream field bounds them.
   */
  maxTermChars?: number;
  /**
   * Drop a term of more than this many whitespace-separated words. Omit for no
   * word limit. Only ElevenLabs Scribe documents one.
   */
  maxTermWords?: number;
  /**
   * Replace every run of inner whitespace with this string, BEFORE the length
   * checks below. Only Mistral Voxtral needs it: it 400s the whole request when
   * a `context_bias` item holds whitespace, so a multi-word term is joined with
   * `_` rather than dropped. See the call site for the reference.
   */
  joinWordsWith?: string;
  /**
   * Reproduce the Rust core's `sanitize_vocabulary_word`, the canonical
   * sanitizer the BYOK path routes through: strip `<`/`>`, collapse whitespace
   * runs to one space, and de-duplicate case-insensitively. The bullet rule
   * (see {@link LIST_BULLET}) is the same with or without it.
   */
  sanitize?: boolean;
  /**
   * What `maxTermChars` does to a longer term. `'drop'` (the default) is for an
   * upstream hard limit, measured in UTF-16 units. `'truncate'` is the canonical
   * sanitizer's rule, and cuts by code POINT so a term of supplementary
   * characters is not cut early or split mid-pair.
   */
  overLongTerm?: 'truncate' | 'drop';
}

/**
 * A leading list bullet: `-` or `*` followed by whitespace, or standing alone.
 *
 * Without the whitespace a leading `-` or `*` is part of the term (`-Xmx`,
 * `*args`), and stripping it biases the model toward a different token than the
 * user entered (issue #729). A bare `-` or `*` is an empty bullet, so it
 * strips to nothing and the term is dropped rather than sent as punctuation.
 */
const LIST_BULLET = /^[-*](?:\s+|$)/;

/**
 * Split a user's vocabulary prompt into the individual terms an upstream's
 * keyterm / keyword / phrase-list field takes.
 *
 * Input `"HyperWhisper, SwiftUI\n- Claude"` → `["HyperWhisper", "SwiftUI", "Claude"]`.
 *
 * Every adapter had grown its own copy of the same four steps — split on
 * `,` / newline / `;`, trim, strip a leading `-` / `*` bullet, drop empties —
 * differing only in the numeric limits on {@link VocabularyTermPolicy}. So the
 * meaning of "one vocabulary term" was defined in nine places at once, and a
 * term that one adapter forwarded another silently dropped.
 *
 * Every upstream here takes ONE repeated field value per term, never a single
 * comma-joined string (that boosts one literal phrase containing commas, which
 * does nothing), so callers append each returned term separately.
 *
 * Sanitizing is opt-in through `policy.sanitize`: `providers/openai.ts`,
 * `providers/gemini-transcribe.ts`, `providers/xai-stt.ts` and
 * `providers/assemblyai-dictation.ts` turn it on to match the Rust core's
 * `sanitize_vocabulary_word`. Every caller, sanitizing or not, strips a bullet
 * by the one {@link LIST_BULLET} rule.
 */
export function splitVocabularyTerms(
  initialPrompt: string,
  policy: VocabularyTermPolicy,
): string[] {
  const terms: string[] = [];
  const seen = new Set<string>();

  for (const raw of initialPrompt.split(/[,\n;]+/)) {
    if (terms.length >= policy.maxTerms) break;

    let term = raw.trim().replace(LIST_BULLET, '');
    if (policy.sanitize) {
      term = term.replace(/[<>]/g, '').replace(/\s+/g, ' ').trim();
    }
    if (policy.joinWordsWith !== undefined) {
      term = term.replace(/\s+/g, policy.joinWordsWith);
    }
    if (policy.maxTermChars !== undefined && policy.overLongTerm === 'truncate') {
      term = Array.from(term).slice(0, policy.maxTermChars).join('');
    }

    if (term.length === 0) continue;
    if (policy.maxTermChars !== undefined && term.length > policy.maxTermChars && policy.overLongTerm !== 'truncate') continue;
    if (policy.maxTermWords !== undefined && term.split(/\s+/).length > policy.maxTermWords) continue;

    if (policy.sanitize) {
      const key = term.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
    }

    terms.push(term);
  }

  return terms;
}

/** Filename extensions the multipart adapters (and the GCS scratch object) use for the audio. */
export type AudioExtension = 'wav' | 'mp3' | 'm4a' | 'aac' | 'webm' | 'ogg' | 'flac';

/**
 * Content-type substrings that identify each extension, in match order.
 *
 * Order matters and is the order every adapter already used: a content type
 * carrying more than one hint (`audio/mp4; codecs=aac`) resolves to the first
 * entry that matches, not the most specific one. Keep it stable — reordering
 * silently renames the uploaded part for those inputs.
 */
const AUDIO_EXTENSION_HINTS: ReadonlyArray<{ ext: AudioExtension; hints: readonly string[] }> = [
  { ext: 'wav', hints: ['wav'] },
  { ext: 'mp3', hints: ['mp3', 'mpeg'] },
  { ext: 'm4a', hints: ['m4a', 'mp4'] },
  { ext: 'aac', hints: ['aac'] },
  { ext: 'webm', hints: ['webm'] },
  // A bare `audio/opus` is an Ogg Opus file (webm/mp4 Opus carry their own
  // container hint, matched earlier), so it is named .ogg for every caller.
  { ext: 'ogg', hints: ['ogg', 'opus'] },
  { ext: 'flac', hints: ['flac'] },
];

/** Every extension the map knows — for a caller with no container restriction (the GCS scratch object). */
export const ALL_AUDIO_EXTENSIONS: readonly AudioExtension[] = AUDIO_EXTENSION_HINTS.map(({ ext }) => ext);

/** The container set the Whisper-style multipart adapters recognise. */
export const DEFAULT_AUDIO_EXTENSIONS = ['wav', 'mp3', 'm4a', 'webm', 'ogg', 'flac'] as const;

/**
 * Resolve the filename extension for the multipart `file`/`audio` part from the
 * request's Content-Type.
 *
 * `accepted` is the set of extensions the caller's upstream will take, so a
 * provider that rejects a container (Azure MAI takes only wav/mp3/flac) never
 * resolves to it; match order comes from AUDIO_EXTENSION_HINTS, not from the
 * order of `accepted`. Returns undefined when nothing matches — callers decide
 * whether that is a fallback extension or a hard rejection. Matching is
 * case-sensitive; pass an already-lowercased content type to fold case.
 */
export function audioExtensionFromContentType<T extends AudioExtension>(
  contentType: string,
  accepted: readonly T[],
): T | undefined {
  for (const { ext, hints } of AUDIO_EXTENSION_HINTS) {
    if (!(accepted as readonly AudioExtension[]).includes(ext)) continue;
    if (hints.some((hint) => contentType.includes(hint))) return ext as T;
  }

  return undefined;
}

/**
 * Whether one provider attempt ever opened a socket to its upstream.
 *
 * The /latency page may only publish an attempt the provider actually received.
 * Every adapter runs its own gates first — a missing API key, a byte-length cap,
 * a content-type check — and each of those throws in single-digit microseconds,
 * which the page would otherwise render as that provider answering in 1 ms.
 * Enumerating those throw sites is what failed twice (a whitelist of error types
 * has to be extended by whoever adds the next gate, and nothing makes them).
 *
 * So the signal is taken from the one place that cannot be bypassed without
 * noticing: the request actually leaving this process. `markProviderNetworkCall()`
 * is called by fetchWithTimeout() below — every adapter's only route to an
 * upstream — and by the GCS uploader on Chirp's large-file path, BEFORE the
 * fetch, so a timeout or a connection reset still counts as a measurement. A new
 * gate added above any of those calls is excluded automatically; a new gate
 * added below one is, correctly, a real attempt.
 *
 * AsyncLocalStorage rather than a module-level flag: attempts from concurrent
 * requests interleave on one event loop, and a shared flag would let one
 * request's fetch mark another request's rejection as measured.
 *
 * One deliberate omission: lib/google-auth mints its Google token through
 * google-auth-library's own HTTP client, so a Chirp attempt that dies there is
 * not reported. That is the right answer — a bad or missing service-account
 * credential is our configuration failing, not Google answering slowly.
 */
export type ProviderAttemptNetwork = { reachedProvider: boolean };

const attemptNetworkStorage = new AsyncLocalStorage<ProviderAttemptNetwork>();

/** Runs one provider attempt, recording into `state` whether it reached the wire. */
export function runProviderAttempt<T>(
  state: ProviderAttemptNetwork,
  fn: () => Promise<T>,
): Promise<T> {
  return attemptNetworkStorage.run(state, fn);
}

/** Called immediately before an upstream request leaves this process. */
export function markProviderNetworkCall(): void {
  const state = attemptNetworkStorage.getStore();
  if (state) {
    state.reachedProvider = true;
  }
}

function resolveProviderTimeoutMs(): number {
  const configured = Number.parseInt(process.env.STT_PROVIDER_TIMEOUT_MS || '', 10);
  if (Number.isFinite(configured) && configured > 0) {
    return configured;
  }

  return DEFAULT_PROVIDER_TIMEOUT_MS;
}

function serializeError(error: unknown): string {
  if (error instanceof Error) {
    return error.message;
  }

  return String(error);
}

function isAbortError(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'AbortError';
}

export function logProviderEvent(
  provider: string,
  event: string,
  details: Record<string, unknown>,
  context: ProviderRequestContext = {},
) {
  console.log(`provider.${event}`, {
    provider,
    requestId: context.requestId,
    attempt: context.attempt,
    ...details,
  });
}

/**
 * Shape facts for a 200 body that failed to parse. A speech vendor's 200 body
 * IS the transcript, so never log any part of it: only whether it looks like
 * an HTML page (geo-block/proxy), a cut-off JSON stream, or something else.
 */
export function unparsedBodyKind(raw: string): 'html' | 'json_truncated' | 'other' {
  const first = raw.trimStart()[0];
  if (first === '<') return 'html';
  if (first === '{' || first === '[') return 'json_truncated';
  return 'other';
}

type TranscriptField = 'text' | 'combinedPhrases[0].text';

function responseHeadersForLog(response: Response) {
  return {
    contentType: response.headers.get('content-type') ?? 'unknown',
    contentEncoding: response.headers.get('content-encoding') ?? 'none',
  };
}

function readErrorShape(error: unknown) {
  return { errorName: error instanceof Error ? error.name : typeof error };
}

function malformedBodyShape(raw: string, parsed?: unknown) {
  const bodyKind = parsed === undefined ? unparsedBodyKind(raw)
    : Array.isArray(parsed) ? 'json_array'
    : parsed === null ? 'json_null'
    : `json_${typeof parsed}`;
  return { bodyLength: raw.length, bodyKind };
}

/** Pick safe fields explicitly. Neither the body nor a parser error can be logged. */
function logParseError(
  provider: string,
  context: ProviderRequestContext,
  failure:
    | { elapsedMs: number; field: TranscriptField; value: unknown }
    | { elapsedMs: number; response: Response; raw: string; parsed?: unknown }
    | { polls: number; response: Response; raw: string | undefined; error: unknown },
) {
  let details: Record<string, unknown>;
  if ('field' in failure) {
    details = { elapsedMs: failure.elapsedMs, field: failure.field, fieldType: typeof failure.value };
  } else if ('polls' in failure) {
    details = {
      phase: 'poll',
      failure: failure.raw === undefined ? 'read' : 'parse',
      polls: failure.polls,
      ...responseHeadersForLog(failure.response),
      ...(failure.raw === undefined ? readErrorShape(failure.error) : malformedBodyShape(failure.raw)),
    };
  } else {
    details = {
      elapsedMs: failure.elapsedMs,
      ...responseHeadersForLog(failure.response),
      ...malformedBodyShape(failure.raw, failure.parsed),
    };
  }
  logProviderEvent(provider, 'parse_error', details, context);
}

/** Missing text means silence. For a malformed field, log only its name and type. */
export function readTranscriptText(
  provider: string,
  label: string,
  field: TranscriptField,
  value: unknown,
  status: number,
  startTime: number,
  context: ProviderRequestContext,
): string {
  if (value === undefined || value === null) return '';
  if (typeof value === 'string') return value;

  logParseError(provider, context, { elapsedMs: Math.round(performance.now() - startTime), field, value });
  throw new ProviderUnavailableError(label, 'malformed 200 response body', {
    kind: 'bad_response',
    status,
    elapsedMs: Math.round(performance.now() - startTime),
  });
}

/**
 * Read and parse one 200 poll body. On failure, log `parse_error` and return
 * undefined so the caller can retry. It never logs body content (#1069): a
 * poll body can hold the user's transcript. A read failure (connection reset,
 * truncated chunked transfer) logs only the error's name; a parse failure
 * logs only the body's length and `unparsedBodyKind`.
 */
export async function readPollJson<T>(
  provider: string,
  resp: Response,
  polls: number,
  context: ProviderRequestContext = {},
): Promise<T | undefined> {
  // `raw` stays undefined when the body fails to read, so the catch can tell
  // a read failure from a parse failure.
  let raw: string | undefined;
  try {
    raw = await readBodyText(resp);
    return JSON.parse(raw) as T;
  } catch (err) {
    logParseError(provider, context, { polls, response: resp, raw, error: err });
    return undefined;
  }
}

/**
 * Read a 200 body that must be a JSON object, or throw the retryable
 * `ProviderUnavailableError` (`kind: 'bad_response'`, or `'timeout'` when the
 * body goes silent) so the route fails over
 * instead of answering a 500. A speech vendor's 200 body IS the transcript, so
 * like `readPollJson` this never logs body content or a read error's message
 * (#1069): a read failure logs only the error's name; an empty, non-JSON or
 * non-object body logs only its length and shape. (#2064, #2151)
 *
 * `null`, a bare number or string, and an array all parse as JSON and then
 * fail on the first field read, so they are refused here too.
 */
export async function readJson200<T extends object>(
  provider: string,
  label: string,
  response: Response,
  startTime: number,
  context: ProviderRequestContext = {},
): Promise<Partial<T>> {
  const elapsedMs = () => Math.round(performance.now() - startTime);
  const badResponse = (kind: ProviderUnavailableKind = 'bad_response') =>
    new ProviderUnavailableError(label, kind === 'timeout' ? 'response body timeout' : 'malformed 200 response body', {
      kind,
      status: response.status,
      elapsedMs: elapsedMs(),
    });

  let raw: string;
  try {
    raw = await readBodyText(response);
  } catch (readError) {
    // A reset connection, a cut chunked transfer, or a body that went
    // silent. Only the name: the message can quote what was read so far.
    logProviderEvent(provider, 'body_read_error', {
      elapsedMs: elapsedMs(), ...responseHeadersForLog(response), ...readErrorShape(readError),
    }, context);
    throw badResponse(isBodyTimeout(readError) ? 'timeout' : 'bad_response');
  }
  if (!raw) {
    logProviderEvent(provider, 'empty_body', { elapsedMs: elapsedMs(), ...responseHeadersForLog(response) }, context);
    throw badResponse();
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    logParseError(provider, context, { elapsedMs: elapsedMs(), response, raw });
    throw badResponse();
  }
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
    logParseError(provider, context, { elapsedMs: elapsedMs(), response, raw, parsed });
    throw badResponse();
  }
  return parsed as Partial<T>;
}

/**
 * The runtime's own list without zstd. Its zstd decoder gives nothing until a
 * whole block is in, so a slow reply that keeps arriving looked silent to the
 * body timer and was cut. gzip, deflate and br decode as the bytes arrive.
 */
const ACCEPT_ENCODING = 'gzip, deflate, br';

/** `headers` must be a plain object: a `Headers` would spread to nothing. */
type ProviderRequestInit = Omit<RequestInit, 'headers'> & { headers?: Record<string, string> };

export async function fetchWithTimeout(
  provider: string,
  url: string,
  init: ProviderRequestInit,
  context: ProviderRequestContext = {},
  timeoutMsOverride?: number,
): Promise<Response> {
  const timeoutMs = typeof timeoutMsOverride === 'number' && timeoutMsOverride > 0
    ? timeoutMsOverride
    : resolveProviderTimeoutMs();
  const startedAt = performance.now();
  const controller = new AbortController();
  const requestInit: RequestInit = {
    ...init,
    headers: { 'Accept-Encoding': ACCEPT_ENCODING, ...init.headers },
    signal: controller.signal,
  };
  const timeoutHandle = setTimeout(() => controller.abort(), timeoutMs);

  // Before the fetch, not after: a timeout or a connection reset is a provider
  // attempt the user waited on, so it has to count as a measurement. See
  // ProviderAttemptNetwork above.
  markProviderNetworkCall();
  logProviderEvent(provider, 'request_start', { timeoutMs }, context);

  try {
    // ast-grep-ignore: fetch-without-timeout -- requestInit carries the signal; it is a variable so its body can be let go below
    const response = await fetch(url, requestInit);

    logProviderEvent(provider, 'http_response', {
      elapsedMs: Math.round(performance.now() - startedAt),
      status: response.status,
      ok: response.ok,
    }, context);

    // The timer below covers the headers only; the body gets its own bound.
    limitBodyRead(response, { timeoutMs, abort: () => controller.abort() });
    return response;
  } catch (error) {
    const elapsedMs = Math.round(performance.now() - startedAt);

    if (isAbortError(error)) {
      logProviderEvent(provider, 'transport_error', {
        elapsedMs,
        kind: 'timeout',
        timeoutMs,
      }, context);
      throw new ProviderUnavailableError(provider, `timeout after ${timeoutMs}ms`, {
        kind: 'timeout',
        elapsedMs,
      });
    }

    logProviderEvent(provider, 'transport_error', {
      elapsedMs,
      kind: 'network_error',
      message: serializeError(error),
    }, context);
    throw new ProviderUnavailableError(provider, `network error: ${serializeError(error)}`, {
      kind: 'network_error',
      elapsedMs,
    });
  } finally {
    clearTimeout(timeoutHandle);
    // A Blob body is a serialized large upload (audio-form.ts), up to 128 MB.
    // Bun can keep these two objects reachable well after the fetch, which held
    // that copy in memory next to the one the next provider in the chain makes.
    if (init.body instanceof Blob) {
      init.body = undefined;
      requestInit.body = undefined;
    }
  }
}

const vendorCleanup = backgroundWork('vendor_cleanup');

/** Longest a finished request waits for its best-effort vendor DELETEs. */
const CLEANUP_WAIT_MS = 1_500;

/**
 * Wait for best-effort cleanup, but not past `CLEANUP_WAIT_MS`: a vendor whose
 * DELETE hangs must not hold back a transcript already in hand. The cleanup
 * keeps running after that, and a shutdown waits for it (`background-work.ts`).
 * `work` logs its own failures.
 */
export async function settleCleanup(work: Promise<void>): Promise<void> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const waitedLongEnough = new Promise<void>((resolve) => { timer = setTimeout(resolve, CLEANUP_WAIT_MS); });
  await Promise.race([vendorCleanup.track(work), waitedLongEnough]);
  clearTimeout(timer);
}

export function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

/**
 * Per-provider knobs for {@link providerHttpError}. Everything NOT expressed
 * here is identical across the synchronous STT adapters and lives in the
 * helper: the `http_error` log line, the `kind` classification, the 429 /
 * 5xx failover errors, and the "other 4xx → ProviderInputError so a sibling
 * provider can try the same input" fallthrough.
 */
export type ProviderHttpErrorPolicy = ProviderHttpErrorPolicyBase & (
  | {
    /**
     * Statuses that mean OUR credentials are wrong. These throw a
     * `ProviderAuthError`: a sibling has its own key, so the route tries it when
     * the chain has one, and fails the request when it does not.
     * Defaults to `[401]`; adapters whose upstream also returns 403 for a bad or
     * unauthorized key pass `[401, 403]`.
     */
    authStatuses?: readonly number[];
    /** Message for the `authStatuses` failure. */
    authMessage: string;
  }
  | {
    /**
     * `[]`: no status raises a `ProviderAuthError`. For the adapters whose
     * bad-key statuses end the request instead, through
     * {@link ProviderHttpErrorPolicyBase.terminalStatuses}.
     */
    authStatuses: readonly [];
    authMessage?: undefined;
  }
);

interface ProviderHttpErrorPolicyBase {
  /** Name used in the thrown error messages ('OpenAI', 'Grok', 'Deepgram', …). */
  label: string;
  /**
   * Statuses that END the request with a plain `Error(message)`: no failover,
   * no sibling, and the client gets the generic 500 text. Checked FIRST, before
   * the out-of-credits test and every other branch, so a status listed here
   * always gives exactly this error.
   */
  terminalStatuses?: Readonly<Partial<Record<number, string>>>;
  /**
   * The error for a 4xx no other branch claimed. Unset (default): a
   * `ProviderInputError`, so the chain tries a sibling with the same input.
   */
  otherStatusError?: (status: number) => Error;
  /**
   * When true, 402 fails over as `insufficient funds` — billing exhaustion on
   * THIS provider only, siblings may still have budget. When false (default)
   * a 402 falls through to the generic `ProviderInputError` branch, which is
   * what the adapters whose upstream never returns 402 already did.
   */
  failoverOn402?: boolean;
  /** Extra fields merged into the `http_error` log line (e.g. `{ model }`). */
  logDetails?: Record<string, unknown>;
  /**
   * Attach `{ kind, status, elapsedMs }` to the thrown
   * `ProviderUnavailableError`, so the route can log the root cause inline
   * instead of correlating a separate provider log line by requestId.
   */
  attachUnavailableDetails?: boolean;
}

/**
 * Error bodies that mean OUR account with the upstream is out of credits or
 * over its plan quota. Matched on the body text, not parsed, because the
 * preview may be truncated. Each marker is specific enough that no
 * bad-key or bad-input body carries it.
 */
const QUOTA_EXHAUSTED_MARKERS: ReadonlyArray<{ pattern: RegExp; reason: OutOfCreditsReason }> = [
  // ElevenLabs sends 401 (not 402) when the plan runs out of credits:
  // `{"detail":{"code":"quota_exceeded","status":"quota_exceeded",…}}`.
  // 641 requests 500'd on it, 2026-10-02 to 10-05. (issue #1228)
  { pattern: /\bquota_exceeded\b/, reason: 'quota_exceeded' },
  // OpenAI: 429 with `"code": "insufficient_quota"` once the account's credit is spent.
  { pattern: /\binsufficient_quota\b/, reason: 'insufficient_quota' },
  // xAI: 403 "Your team … has either used all available credits or reached its
  // monthly spending limit" / "… doesn't have any credits yet".
  { pattern: /used all available credits|(?:doesn't|does not) have any credits|monthly spending limit/i, reason: 'credits_exhausted' },
];

/** Statuses an upstream has been seen to carry an out-of-credits body on. */
const QUOTA_EXHAUSTED_STATUSES: ReadonlySet<number> = new Set([401, 402, 403, 429]);

/**
 * The greppable reason when `body` says the upstream account is out of
 * credits, or `null` when it does not.
 */
export function quotaExhaustedReason(status: number, body: string): OutOfCreditsReason | null {
  if (!QUOTA_EXHAUSTED_STATUSES.has(status)) return null;
  return QUOTA_EXHAUSTED_MARKERS.find(({ pattern }) => pattern.test(body))?.reason ?? null;
}

/**
 * More ways a vendor says the same thing. For speech they feed the log and the
 * alert ONLY: they are not in {@link quotaExhaustedReason} because that one
 * picks the speech failover, and a new marker there would change what the route
 * does with the response. For text clean-up a `credits_exhausted` here also
 * picks the fallback, see {@link saysOutOfCredits}.
 *
 * A 400 can quote the user's text, so each pattern is tied to the JSON key that
 * holds it. A quoted copy has its quotes escaped and does not match.
 */
const REPORT_ONLY_MARKERS: ReadonlyArray<{ status: number; pattern: RegExp; reason: OutOfCreditsReason }> = [
  // Anthropic sends a 400 `invalid_request_error`, not its documented 402.
  // https://github.com/anthropics/anthropic-sdk-typescript/issues/618
  { status: 400, pattern: /"message"\s*:\s*"Your credit balance is too low to access/, reason: 'credits_exhausted' },
  // Anthropic: a limit we set (400), and the tier's monthly cap (429).
  // https://platform.claude.com/docs/en/api/rate-limits#spend-limits
  { status: 400, pattern: /"message"\s*:\s*"You have reached your specified (?:workspace )?API usage limits/, reason: 'spend_limit_reached' },
  { status: 429, pattern: /"error_code"\s*:\s*"enforced_spend_limit_reached"/, reason: 'spend_limit_reached' },
  // Groq: https://console.groq.com/docs/spend-limits
  { status: 400, pattern: /"code"\s*:\s*"blocked_api_access"/, reason: 'spend_limit_reached' },
  // AssemblyAI: https://www.assemblyai.com/docs/pre-recorded-audio/guides/common_errors_and_solutions
  { status: 400, pattern: /"error"\s*:\s*"Your current account balance is negative/, reason: 'credits_exhausted' },
  // OpenAI: https://developers.openai.com/api/docs/guides/error-codes
  { status: 429, pattern: /"code"\s*:\s*"credit_balance_exhausted"/, reason: 'credits_exhausted' },
  { status: 429, pattern: /"code"\s*:\s*"(?:(?:organization|project|api_key)_spend|organization_usage)_limit_exceeded"/, reason: 'spend_limit_reached' },
  // Gemini, on 402 (documented) and 429 (as users report it). Its ordinary
  // rate limit says "exceeded your current quota", which is not this.
  // https://discuss.ai.google.dev/t/169541
  { status: 429, pattern: /"message"\s*:\s*"Your prepayment credits are depleted/, reason: 'credits_exhausted' },
];

/**
 * The reason when a non-2xx reply means OUR account with the upstream cannot
 * pay, or `null`. Sends the alert as a side effect (at most one an hour per
 * provider, see `captureOutOfCredits`). Never use the answer alone to route: speech
 * uses {@link quotaExhaustedReason}, text clean-up {@link saysOutOfCredits}.
 */
export function reportIfOutOfCredits(
  surface: ProviderSurface,
  provider: string,
  { fields: { status }, classifierText }: UpstreamErrorRead,
): OutOfCreditsReason | null {
  const reason = quotaExhaustedReason(status, classifierText)
    ?? REPORT_ONLY_MARKERS.find((marker) => marker.status === status && marker.pattern.test(classifierText))?.reason
    ?? (status === 402 ? 'payment_required' : null);
  if (reason) captureOutOfCredits(surface, provider, reason);
  return reason;
}

/**
 * xAI's "Your newly created team doesn't have any credits yet", tied to its JSON
 * key so a quoted copy of the user's text does not match. Its other sentence,
 * "either used all available credits or reached its monthly spending limit",
 * covers a limit too and is left out on purpose.
 */
const XAI_NO_CREDITS = /"error"\s*:\s*"Your [^"\\]*team[^"\\]*(?:doesn't|does not) have any credits/;

/**
 * Text clean-up only: whether `reason`, from {@link reportIfOutOfCredits},
 * surely means our account has no credits left. The privacy policy names only
 * "run out of credits" as a billing reason to send the text to a second
 * provider, so a reply that may mean anything else is a no. Widen this only
 * together with that sentence
 * (`nextjs/app/[locale]/legal/privacy-policy/page.tsx`).
 */
export function saysOutOfCredits(
  provider: string,
  reason: OutOfCreditsReason | null,
  { fields: { status }, classifierText }: UpstreamErrorRead,
): boolean {
  // Two vendors document what their 402 means: Cerebras, no active subscription
  // "or available credit balance"; Gemini, the Prepay credits ran out. From any
  // other vendor a bare 402 can be a failed card or a limit.
  // https://support.cerebras.net/articles/5041581099-cerebras-self-serve-paygo-faq
  // https://aistudio.google.com/docs/billing
  if (status === 402 && (provider === 'cerebras' || provider === 'gemini')) {
    return !/spend(?:ing)?[ _-](?:limit|cap)/i.test(classifierText);
  }
  if (reason !== 'credits_exhausted') return false;
  // Not QUOTA_EXHAUSTED_MARKERS: those match anywhere in the body.
  // A 429 needs no answer here: it goes to the fallback as a rate limit.
  if (provider === 'grok') return XAI_NO_CREDITS.test(classifierText);
  return provider === 'anthropic' && REPORT_ONLY_MARKERS.some((marker) =>
    marker.reason === 'credits_exhausted' && marker.status === status && marker.pattern.test(classifierText));
}

/**
 * Read, log and classify a non-2xx response from a synchronous STT upstream,
 * returning the error the caller should throw:
 *
 * ```ts
 * if (!response.ok) {
 *   throw await providerHttpError(provider, response, startedAt, context, { … });
 * }
 * ```
 *
 * Every adapter had grown its own copy of this block — same body preview, same
 * `kind` ternary, same `http_error` log, same 401 / 429 / 5xx / other-4xx
 * ladder — differing only in the knobs on {@link ProviderHttpErrorPolicy}. It
 * returns the error rather than throwing so the `throw` stays visible at the
 * call site and TypeScript keeps narrowing the code after it.
 *
 * `startedAt` is the adapter's `performance.now()` mark; `elapsedMs` is measured
 * AFTER the body preview is read, matching what the inline blocks logged.
 */
export async function providerHttpError(
  provider: string,
  response: Response,
  startedAt: number,
  context: ProviderRequestContext,
  policy: ProviderHttpErrorPolicy,
): Promise<Error> {
  return classifyProviderHttpError(provider, await readUpstreamError(response), startedAt, context, policy);
}

/**
 * {@link providerHttpError} for a caller that has already read the error body
 * (a Response body reads once), e.g. Chirp's adaptation-retry test.
 */
export function classifyProviderHttpError(
  provider: string,
  upstreamError: UpstreamErrorRead,
  startedAt: number,
  context: ProviderRequestContext,
  policy: ProviderHttpErrorPolicy,
): Error {
  const { label } = policy;
  // `classifierText` is for the quota test only. The body can quote the
  // user's input, so the log line carries content-free fields (#2163).
  const { fields, classifierText: errorText } = upstreamError;
  const { status } = fields;
  const elapsedMs = Math.round(performance.now() - startedAt);
  const kind = status >= 500 ? 'upstream_5xx' : status === 429 ? 'rate_limit' : 'http_error';
  const quotaReason = quotaExhaustedReason(status, errorText);
  // Wider than `quotaReason`, and before every branch, so a terminal status or a
  // plain 402 is reported too. It changes the log line and the alert only.
  const outOfCredits = reportIfOutOfCredits('stt', provider, upstreamError);

  logProviderEvent(provider, 'http_error', {
    ...policy.logDetails,
    elapsedMs,
    ...upstreamErrorLogFields(fields),
    kind,
    ...(outOfCredits ? { quotaExhausted: outOfCredits } : {}),
  }, context);

  // Only the failover branches below carry details, and each knows its own
  // kind — `http_error` is a log label, not a ProviderUnavailableKind.
  // Out of credits is named even without the opt-in: it needs no `status`.
  const details = (unavailableKind: ProviderUnavailableKind) => {
    const kind = outOfCredits ? 'quota_exhausted' : unavailableKind;
    if (policy.attachUnavailableDetails) return { kind, status, elapsedMs };
    return outOfCredits ? { kind } : undefined;
  };

  const terminalMessage = policy.terminalStatuses?.[status];
  if (terminalMessage !== undefined) {
    return new Error(terminalMessage);
  }
  // Checked BEFORE the auth branch: an out-of-credits account is billing
  // exhaustion on THIS provider's account, like a 402 — a sibling with its own
  // account can still serve the request — even when the upstream sends it as a
  // 401 or 403. (issue #1228)
  if (quotaReason) {
    return new ProviderUnavailableError(label, `insufficient funds (${quotaReason})`, details('quota_exhausted'));
  }
  if (policy.authMessage !== undefined && (policy.authStatuses ?? [401]).includes(status)) {
    return new ProviderAuthError(policy.authMessage, status);
  }
  if (status === 429) {
    return new ProviderUnavailableError(label, 'rate limit exceeded', details('rate_limit'));
  }
  if (status === 402 && policy.failoverOn402) {
    return new ProviderUnavailableError(label, 'insufficient funds', details('quota_exhausted'));
  }
  if (status >= 500) {
    return new ProviderUnavailableError(label, `upstream 5xx: ${status}`, details('upstream_5xx'));
  }

  // Other 4xx (e.g. 400 on an unaccepted language code/format) — a sibling
  // provider may accept this input, so let the chain fall through. The
  // message (logged) names only the code; the body preview is kept in
  // clientMessage, which no route sends (#2131): the client's 400 is fixed.
  if (policy.otherStatusError) {
    return policy.otherStatusError(status);
  }
  return new ProviderInputError(label, status, upstreamErrorReason(fields), errorText || `HTTP ${status}`);
}

/**
 * The upstream's own reported audio length, or `null` when it did not report one
 * we can use.
 *
 * `> 0` alone is not the test. `JSON.parse('{"duration":1e999}')` yields
 * `Infinity`, which passes `> 0` and produced the log line — and the refusal
 * message — `empty transcript for Infinitys of audio`. It is also the guard that
 * keeps phase 1's invariant honest: `upstreamDurationSeconds` is the upstream's
 * number or nothing, never a value we could not read.
 * (issue ray-amjad/hyperwhisper-app#381)
 */
export function upstreamDurationOrNull(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : null;
}

/**
 * The seconds a successful transcript is billed on: the upstream's own reported
 * length when it gave one we can use, else the conservative byte estimate. One
 * rule for every duration-billed adapter, so a 200 that omits its duration is
 * billed fail-closed, never $0.
 */
export function billableSeconds(upstreamDuration: unknown, audioByteLength: number): number {
  return upstreamDurationOrNull(upstreamDuration) ?? estimateSecondsFromBytes(audioByteLength);
}

/**
 * The empty-transcript outcome, for the adapters the failover covers (grok,
 * deepgram, groq, and elevenlabs since #720): log the `no_speech`, then either
 * refuse it — when the
 * ROUTE granted this attempt the refusal — or return it.
 *
 * ```ts
 * if (!transcript.trim()) {
 *   return emptyTranscriptOutcome(provider, {
 *     label: 'Deepgram', startedAt, context,
 *     upstreamDuration: data.metadata?.duration,
 *     upstreamRequestId: data.metadata?.request_id,
 *     logDetails: { detectedLanguage: channel?.detected_language },
 *     noSpeechResult,
 *   });
 * }
 * ```
 *
 * One block, not three. `deepgram.ts`, `groq.ts` and `xai-stt.ts` carried
 * 41/36/41-line copies differing in three tokens, and they had ALREADY drifted:
 * two carried `upstreamRequestId` on the `no_speech` event and groq carried
 * neither the field nor the comment claiming it, so #381's own telemetry was
 * dead for one of the three providers it was written for. Same seam, same remedy
 * as {@link providerHttpError} above.
 *
 * It returns on one path and throws on the other because the route's grant is
 * the only thing that decides which — see
 * `ProviderRequestContext.mayRefuseEmptyTranscript`. An adapter never re-derives
 * it. (issue ray-amjad/hyperwhisper-app#381)
 */
export function emptyTranscriptOutcome(
  provider: string,
  opts: {
    /** Name used in the thrown error message ('Grok', 'Deepgram', 'Groq'). */
    label: string;
    /** The adapter's `performance.now()` mark for this attempt. */
    startedAt: number;
    context: ProviderRequestContext;
    /** The upstream's own reported audio length, unvalidated. */
    upstreamDuration: unknown;
    /**
     * The upstream's own id for the call that returned nothing — what an operator
     * hands vendor support. On the refusal path there is no result for the route
     * to read it off, so it has to be on this event.
     */
    upstreamRequestId?: string;
    /** Extra fields merged into the `no_speech` log line (language, …). */
    logDetails?: Record<string, unknown>;
    /** The `no_speech` result the adapter would have returned. */
    noSpeechResult: TranscriptionResult;
    /**
     * Opt-in, per adapter: when the upstream reports no usable duration, gate the
     * refusal on the request's own measured length
     * (`context.requestAudioSeconds`) instead. Only for an upstream that
     * STRUCTURALLY reports no duration on an empty transcript yet has parsed and
     * processed the audio (ElevenLabs: duration is the last word's end time).
     * Never set it for an adapter whose missing duration can mean "did not
     * process the audio" — that gate is what stops a second paid upload.
     * (issue ray-amjad/hyperwhisper-app#720)
     */
    requestDurationFallback?: boolean;
  },
): TranscriptionResult {
  // `upstreamDurationSeconds` keeps its meaning on the log line: the upstream's
  // own number or null, never the request's estimate.
  const upstreamDurationSeconds = upstreamDurationOrNull(opts.upstreamDuration);
  const requestAudioSeconds = opts.requestDurationFallback === true && upstreamDurationSeconds === null
    ? upstreamDurationOrNull(opts.context.requestAudioSeconds)
    : null;
  const gateDurationSeconds = upstreamDurationSeconds ?? requestAudioSeconds;
  const refusing = gateDurationSeconds !== null && opts.context.mayRefuseEmptyTranscript === true;

  // Logged on BOTH paths, refusal included. This event is the only per-provider
  // count of "the upstream returned nothing", and suppressing it on the refusal
  // path would zero it for exactly the providers and exactly the case the
  // feature exists for. `refused` separates the two outcomes in one query.
  logProviderEvent(provider, 'no_speech', {
    elapsedMs: Math.round(performance.now() - opts.startedAt),
    ...opts.logDetails,
    upstreamDurationSeconds,
    upstreamRequestId: opts.upstreamRequestId,
    // Only on an opted-in adapter, and only when the upstream said nothing:
    // which number the gate actually read, so a refusal reads honestly.
    ...(opts.requestDurationFallback === true
      ? { requestAudioSeconds, durationSource: upstreamDurationSeconds !== null ? 'upstream' : requestAudioSeconds !== null ? 'request' : 'none' }
      : {}),
    refused: refusing,
  }, opts.context);

  if (refusing) {
    throw new EmptyTranscriptError(opts.label, {
      upstreamDurationSeconds,
      requestAudioSeconds,
      elapsedMs: Math.round(performance.now() - opts.startedAt),
      // The route keeps this as the request's floor, so a sibling that never
      // answers cannot turn a benign no_speech into an error.
      noSpeechResult: opts.noSpeechResult,
    });
  }
  return opts.noSpeechResult;
}

/**
 * Read a required string field from a successful upstream JSON response.
 *
 * Async job providers use the same two failure modes: unreadable JSON is a
 * malformed response, while valid JSON without the required field is a
 * provider-specific missing-field response. Keep those messages at the call
 * site while sharing the response parsing and field check.
 */
export async function readRequiredJsonString(
  response: Response,
  options: {
    provider: string;
    field: string;
    malformedMessage: string;
    missingMessage: string;
  },
): Promise<string> {
  let value: string;
  try {
    value = (JSON.parse(await readBodyText(response)) as Record<string, string | undefined>)[options.field] || '';
  } catch {
    throw new ProviderUnavailableError(options.provider, options.malformedMessage);
  }

  if (!value) {
    throw new ProviderUnavailableError(options.provider, options.missingMessage);
  }

  return value;
}
