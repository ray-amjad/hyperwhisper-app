// ASSEMBLYAI PROVIDER (async, polling — no webhooks)
// Flow: upload raw bytes → create transcript (speech_models array) → poll the
// transcript until status is "completed" or "error". Medical is the
// `domain: "medical-v1"` metered add-on, not a separate model. A FAILED
// transcript comes back as HTTP 200 with status:"error", so the poll loop must
// branch on the body status, not just the HTTP code.
//
// SYNC FAST PATH: requests for a model the sync API actually runs
// (`SYNC_MODELS`; see "Model gate" below), on clips estimated under ~100s (a
// safety margin below the sync API's 120s hard cap — see
// SYNC_ELIGIBLE_ESTIMATED_SECONDS) with an EXPLICIT (non-auto) language, try `POST sync.assemblyai.com/v1/transcribe` first —
// one blocking multipart request that returns the finished transcript in the
// SAME response (~134ms p50), no upload_url/job id/poll. Falls back to the
// async flow above on ANY sync failure (transport error, non-2xx,
// malformed/unexpected response shape) — never a hard failure. See
// `transcribeWithAssemblyAISync`.
//
// Duration is NOT known ahead of time here — the route only hands us raw
// bytes + content-type, no pre-computed duration. Rather than attempt sync
// and parse its "audio too long" rejection, we gate on `estimateSecondsFromBytes`
// (the same conservative byte-size heuristic used elsewhere in this file for
// fail-closed billing) so a clip that's obviously too long never pays for a
// wasted round-trip. This is deliberately conservative: a borderline estimate
// skips straight to async instead of risking a rejected sync call.
//
// Model gate: a request runs the model it asked for. The sync API serves ONLY
// `universal-3-6-pro` ("universal-3-5-pro is retired: requests that set it are
// routed to universal-3-6-pro", https://www.assemblyai.com/docs/api-reference/sync-api/transcribe.md).
// Until 2026-12 every short, explicit-language, non-medical WAV went through
// sync whatever model was requested, so a caller who picked universal-2 got
// Universal-3.5 Pro. Sync is now eligible only when the resolved model is in
// `SYNC_MODELS`. No registry row qualifies today (assemblyai-stt-3-7 and
// universal-2 are async-only), so every Cloud AssemblyAI request goes async.
// The sync code stays for a future sync-capable row. Mirrors the Rust core's
// `sync_flow::is_sync_model` / `SYNC_MODELS`.
//
// Language: unlike async's explicit `language_detection: true`, the sync
// API's config has no such flag — an OMITTED `language_codes` defaults to
// ENGLISH server-side, not auto-detection. Sending nothing for a non-English
// clip could silently return an English-biased (or empty) transcript instead
// of the accurate result async would produce. Rather than guess at
// undocumented sync auto-detect behavior, an absent/"auto" language is
// excluded from sync eligibility entirely — see `hasExplicitLanguage` below.
// Mirrors the shared Rust core's `assemblyai::sync_flow::build_sync_request`,
// which refuses to build a sync request for the same reason.
//
// Container: the sync endpoint only accepts WAV or raw S16LE PCM, unlike
// async's upload endpoint which accepts any container. Forwarding a
// compressed container (MP3, M4A — the common case for macOS recordings and
// compressed imports) gets rejected before falling back to async, wasting a
// round-trip up to the sync timeout on the most common input format. Rather
// than transcode, sync eligibility is gated on a WAV `contentType` — see
// `isWavContentType` below. Mirrors the Rust core's `build_sync_request`.
//
// Container SPELLING is a separate concern from the gate: sync matches the
// audio part's Content-Type against a fixed set and 415s everything else, so
// the caller's own WAV spelling is NEVER forwarded — see
// `SYNC_AUDIO_CONTENT_TYPE` below.

import { computeAssemblyAISyncTranscriptionCost, computeAssemblyAITranscriptionCost } from '../lib/cost-calculator';
import { MEDICAL_DOMAIN, getProviderDef } from '../lib/stt-models';
import { ProviderInputError, ProviderUnavailableError } from './types';
import type { ProviderRequestContext, TranscriptionResult } from './types';
import { billableSeconds, computeUploadTimeoutMs, estimateSecondsFromBytes, explicitLanguageSubtag, fetchWithTimeout, isExplicitLanguage, logProviderEvent, providerHttpError, readJson200, readRequiredJsonString, sleep, splitVocabularyTerms, readPollJson, type ProviderHttpErrorPolicy } from './utils';
import { readUpstreamError, upstreamErrorLogFields } from './upstream-error';

const ASSEMBLYAI_BASE = 'https://api.assemblyai.com';
const ASSEMBLYAI_SYNC_BASE = 'https://sync.assemblyai.com';
const MEDICAL_DOMAIN_VALUE = 'medical-v1';
const MAX_KEYTERMS = 200;
const MAX_KEYTERM_CHARS = 50;
// Max words per `keyterms_prompt` phrase (AssemblyAI spec). Applied by BOTH
// the async create-request term cap below AND the sync fast path's
// char-budget cap — mirrors the shared Rust core's `MAX_KEYTERM_WORDS`
// (`assemblyai/mod.rs`), which both `async_flow.rs` and `sync_flow.rs` apply.
// Sync must drop the same over-long phrases async silently drops, not just
// cap by total characters.
const MAX_KEYTERM_WORDS = 6;

// ── Sync API ──
// Contract verified against the AssemblyAI Python SDK source
// (`assemblyai/sync/v1/api.py`, `_base.py`, `types.py`), not a live call:
// - `POST https://sync.assemblyai.com/v1/transcribe`, multipart field `audio`
//   (NOT `files`), optional `config` JSON part, `X-AAI-Model` header.
// - Sync currently supports exactly one model (`SYNC_MODELS`) — no
//   alias/priority-list logic to reuse from the async path.
// - Success: `{ text, words?, confidence, audio_duration_ms, session_id }`.
// - Failure: an RFC 9457 problem-details envelope (`{status,title,detail}`),
//   a different shape from the async `{"error": "..."}` body — but since ANY
//   sync failure falls back to async here, we don't need to classify it
//   precisely, just log a best-effort reason.
const SYNC_TRANSCRIBE_URL = `${ASSEMBLYAI_SYNC_BASE}/v1/transcribe`;
// The sync API's only model (`X-AAI-Model`), per the sync API reference
// (2026-12). NOT a registry row: no picker offers it, which is why the sync
// path is unreachable for every selectable model today. Mirrors the Rust core's
// `sync_flow::SYNC_DEFAULT_MODEL`.
export const SYNC_DEFAULT_MODEL = 'universal-3-6-pro';
// Every model the sync API runs. A request is sync-eligible only when its
// resolved model is one of these. Mirrors the Rust core's `SYNC_MODELS`.
export const SYNC_MODELS: ReadonlySet<string> = new Set([SYNC_DEFAULT_MODEL]);

/** `true` when the sync API runs `model` (exact id, case-insensitive). */
export function isSyncModel(model: string | undefined): boolean {
  return model !== undefined && SYNC_MODELS.has(model.trim().toLowerCase());
}
// The Content-Type put on the `audio` multipart part, ALWAYS — the caller's
// own `contentType` is deliberately not forwarded. Sync matches this value
// against a fixed set and rejects anything else with
// `{"status":415,"title":"Unsupported Media Type","detail":"unsupported audio
// Content-Type: '<value>'"}` BEFORE decoding a byte, so an unrecognised
// spelling of WAV fails 100% of the time regardless of the audio itself.
//
// Measured against the live API (2026-08-16, one 7s 16 kHz mono WAV, same
// bytes each time): `audio/wav`, `audio/wave` and `audio/x-wav` -> 200;
// `audio/vnd.wave` and `application/octet-stream` -> 415. The multipart
// filename has no effect either way.
//
// `audio/vnd.wave` is not hypothetical: it is what macOS's
// `UTType.preferredMIMEType` returns for a .wav file, so it is the value
// `AudioMimeTypeResolver` puts on every macOS upload, and it is what the
// desktop app actually sent here. Until this constant existed, EVERY macOS
// sync attempt 415'd and fell through to the async upload/create/poll flow —
// the fast path was dead on arrival for the platform that produces most of
// the traffic. `isWavContentType` stays a loose substring gate because it
// answers a different question ("is this a WAV container?"); this is what
// goes on the wire. Mirrors the Rust core's `sync_flow::SYNC_AUDIO_MIME`.
const SYNC_AUDIO_CONTENT_TYPE = 'audio/wav';
const SYNC_MAX_DURATION_SECONDS = 120;
// Safety margin below the hard cap: `estimateSecondsFromBytes` is a rough
// 64kbps-encoded guess, not a real duration. An estimate landing in the last
// 20s before the cap is treated as "too close to call" and skips sync
// entirely rather than risk a wasted round-trip AssemblyAI rejects as too long.
const SYNC_ESTIMATE_SAFETY_MARGIN_SECONDS = 20;
// Module-private. A caller that needs to know whether sync could run asks
// `couldRouteThroughSync` below rather than holding this threshold itself.
const SYNC_ELIGIBLE_ESTIMATED_SECONDS = SYNC_MAX_DURATION_SECONDS - SYNC_ESTIMATE_SAFETY_MARGIN_SECONDS;
const SYNC_MAX_KEYTERMS_PROMPT_CHARS = 2048;
// AssemblyAI's sync p50 latency is ~134ms, so even a much tighter budget than
// an earlier 40s leaves enormous headroom for a genuinely-slow-but-successful
// response. A stalled/slow sync call fully blocks the async fallback for up
// to this long (sequential sync-then-async, not a concurrent race — that
// redesign is out of scope here), so keeping this small caps the worst-case
// latency regression vs. pre-sync straight-to-async behavior. Mirrors the
// shared Rust core's `assemblyai::sync_flow::SYNC_TIMEOUT_MS` (Swift/C# read
// that FFI-exported constant directly; this backend has no FFI access to
// Rust, so it keeps its own copy of the same value — keep them in sync).
const SYNC_TIMEOUT_MS = 15_000;

interface SyncTranscriptResponse {
  text?: unknown;
  audio_duration_ms?: unknown;
}

/** Cap `terms` by TOTAL character count (not term count) — the sync API's
 * `keyterms_prompt` limit is a 2048-character budget, unlike async's
 * per-model term-count caps. Stops before a term would push the running
 * total over budget, matching the Rust core's `cap_by_total_chars`.
 *
 * Counts Unicode SCALAR VALUES via `Array.from` (one array element per code
 * point), NOT JS string `.length` (UTF-16 code units) — a surrogate-pair
 * character (emoji, astral-plane script) counts as 2 in `.length` but 1 code
 * point, so `.length` would cap earlier than the Rust mirror's
 * `chars().count()` for vocab containing such characters near the 2048-char
 * boundary. This keeps the two capped-at-the-same-point, as the module docs
 * elsewhere claim 1:1 parity with the Rust implementation. */
function capKeytermsByTotalChars(terms: string[], budget: number): string[] {
  let total = 0;
  const out: string[] = [];
  for (const term of terms) {
    const len = Array.from(term).length;
    if (total + len > budget) break;
    total += len;
    out.push(term);
  }
  return out;
}

/** Returns the TRIMMED, explicit (non-"auto") language, or `undefined` when
 * absent/blank/"auto". Single source of truth for both the sync-eligibility
 * gate (`hasExplicitLanguage`) and the sync request builder's
 * `language_codes` derivation — using two independently-trimmed copies let a
 * language value with stray whitespace (e.g. `" en-US "`) pass the gate but
 * then produce a malformed `language_codes` entry (e.g. `[" en"]`) in the
 * actual request. */
function trimExplicitLanguage(language: string | undefined): string | undefined {
  const trimmed = language?.trim();
  return isExplicitLanguage(trimmed) ? trimmed : undefined;
}

/** `true` when `language` is an explicit, non-"auto" language — the only case
 * sync is eligible for. See the module doc's "Language" note above. */
function hasExplicitLanguage(language: string | undefined): boolean {
  return trimExplicitLanguage(language) !== undefined;
}

/** The part of the sync fast-path gate a caller can evaluate BEFORE the audio
 * body is read: a model the sync API runs (`isSyncModel`; an absent model means
 * the registry default, as in the adapter), no medical domain, an explicit
 * language, and a byte-size duration estimate under the eligibility threshold.
 *
 * The model term is the SAME term the adapter applies (it calls this
 * function), so the reservation never prices sync for a request that cannot
 * take it, and never misses it for one that can.
 *
 * The real gate in `transcribeWithAssemblyAI` adds a WAV-container term, which
 * this predicate deliberately leaves out — so on the container axis it is a
 * SUPERSET of the real gate, and the preflight credit reservation
 * (providers/reservation.ts) may reserve the higher sync rate for a non-WAV
 * request that can only ever go async. That is the safe direction. Note the
 * route DOES hold the Content-Type at preflight (it is a header, read long
 * before the body), so narrowing this is possible; it would lower some
 * reservations, so it is a behaviour change and not done here.
 *
 * `estimatedSeconds` is NOT a superset on the duration axis. The reservation
 * derives it from the declared Content-Length and the adapter derives it from
 * the delivered body; the route rejects a body larger than declared but allows
 * a smaller one, so a request can be reserved as too long for sync and then
 * run through sync anyway. That gap predates this module and is not closed by
 * it — do not read the superset property as covering duration.
 *
 * Exists so a caller never needs this module's threshold or its language rule.
 * The transcribe route imported both directly and re-derived the gate inline. */
export function couldRouteThroughSync(input: {
  model?: string;
  medical: boolean;
  language?: string;
  estimatedSeconds: number;
}): boolean {
  return isSyncModel(input.model || getProviderDef('assemblyai').defaultModel)
    && !input.medical
    && hasExplicitLanguage(input.language)
    && input.estimatedSeconds < SYNC_ELIGIBLE_ESTIMATED_SECONDS;
}

/** `true` when `contentType` is a WAV container — the only container
 * AssemblyAI's sync endpoint is documented to accept (WAV or raw S16LE PCM;
 * PCM isn't produced by any client here, so WAV is the only container we can
 * cheaply confirm sync accepts). Non-WAV inputs (MP3, M4A, etc. — the common
 * case for macOS recordings and compressed imports) are rejected by the sync
 * endpoint before falling back to async, wasting a round-trip up to the sync
 * timeout on the most common input format — so sync eligibility gates on this
 * instead of attempting and eating the rejection. Mirrors the Rust core's
 * `assemblyai::sync_flow::build_sync_request`, which applies the same gate. */
function isWavContentType(contentType: string): boolean {
  return contentType.toLowerCase().includes('wav');
}
// The billable model is whatever AssemblyAI actually RAN (reported in the
// completed transcript), which may differ from the requested model because
// `speech_models` is a priority list that falls back assemblyai-stt-3-7 →
// universal-2 for unsupported languages. Only these ids
// are recognized for billing; an unknown/missing value falls back to the
// requested model.
const BILLABLE_MODELS = new Set(['assemblyai-stt-3-7', 'universal-2']);
// The Pro tier: async requests for it carry universal-2 as the language
// fallback (`buildTranscriptJob`).
const PRO_TIER_MODEL = 'assemblyai-stt-3-7';
const POLL_INTERVAL_MS = 2_500;
const POLL_DEADLINE_MS = 240_000;

function authHeaders(apiKey: string): Record<string, string> {
  // AssemblyAI uses a bare API key in `authorization` — NO "Bearer" prefix.
  return { authorization: apiKey };
}

/** The keyterm phrases both paths send: split, drop phrases over
 * `MAX_KEYTERM_WORDS` words, and cap at `MAX_KEYTERMS` kept terms. The word
 * filter runs before the cap, as in the Rust core (`async_flow.rs`:
 * `filter_keyterm_words(...).take(max_terms)`), so a dropped long phrase never
 * uses up a slot a shorter term could fill. */
function toKeyterms(initialPrompt: string): string[] {
  return splitVocabularyTerms(initialPrompt, {
    maxTerms: MAX_KEYTERMS,
    maxTermChars: MAX_KEYTERM_CHARS,
    maxTermWords: MAX_KEYTERM_WORDS,
  });
}

/**
 * AssemblyAI's ladder on the shared helper. A bad key ends the request (a plain
 * `Error`, not a `ProviderAuthError`); 429, 402 and 5xx fail over; any other
 * 4xx is a `ProviderInputError`. A 402 means THEIR billing/balance failed — an
 * upstream outage, not a client-input error — so it surfaces as
 * provider-unavailable (→ 502), not a 400 the caller could "fix".
 */
const HTTP_ERROR_POLICY: ProviderHttpErrorPolicy = {
  label: 'AssemblyAI',
  authStatuses: [],
  terminalStatuses: {
    401: 'AssemblyAI API key is invalid or unauthorized',
    403: 'AssemblyAI API key is invalid or unauthorized',
  },
  failoverOn402: true,
};

/**
 * Try AssemblyAI's sync transcription API for a clip already estimated to be
 * comfortably under its 120s cap. Returns the finished result on success, or
 * `null` to signal the caller should fall back to the async
 * upload/create/poll flow (transport error, non-2xx, or an
 * unexpected/malformed response shape — defensive: a shape we don't
 * recognize is a fallback signal, never a crash). Never throws for an
 * AssemblyAI-side failure; every such failure is swallowed into `null` and
 * logged via `sync_fallback`.
 */
async function transcribeWithAssemblyAISync(
  syncModel: string,
  audio: ArrayBuffer,
  language: string | undefined,
  initialPrompt: string | undefined,
  apiKey: string,
  context: ProviderRequestContext,
): Promise<TranscriptionResult | null> {
  const provider = 'assemblyai';
  const startedAt = performance.now();

  const config: Record<string, unknown> = {};
  const explicitLanguage = trimExplicitLanguage(language);
  if (explicitLanguage) {
    // Sync's `config.language_codes` has no `language_detection` sibling flag
    // like async's create body — omitting it entirely IS auto-detection, so
    // there's no explicit "auto" branch to send here (unlike async).
    const code = explicitLanguageSubtag(explicitLanguage);
    if (code) {
      config.language_codes = [code];
    }
  }
  const keyterms = initialPrompt
    ? capKeytermsByTotalChars(toKeyterms(initialPrompt), SYNC_MAX_KEYTERMS_PROMPT_CHARS)
    : [];
  if (keyterms.length) {
    config.keyterms_prompt = keyterms;
  }

  const form = new FormData();
  // Canonical `audio/wav`, NOT `contentType` — see SYNC_AUDIO_CONTENT_TYPE.
  // The filename mirrors the Python SDK's `audio.wav`; sync ignores it.
  form.append('audio', new Blob([audio], { type: SYNC_AUDIO_CONTENT_TYPE }), 'audio.wav');
  if (Object.keys(config).length > 0) {
    // Append as a plain string, NOT a Blob. Per the FormData/multipart spec, a
    // Blob part without an explicit filename serializes as `filename="blob"`,
    // which AssemblyAI's multipart parser treats as an uploaded FILE rather
    // than the filename-less JSON form field the sync API expects — this
    // rejects the request (likely 422) for any call that sets `config`,
    // i.e. every sync call with an explicit language. A plain string part has
    // no filename, matching the Rust core's `multipart_field` (`sync_flow.rs`
    // `build_sync_request`), which this must mirror.
    form.append('config', JSON.stringify(config));
  }

  let response: Response;
  try {
    response = await fetchWithTimeout(provider, SYNC_TRANSCRIBE_URL, {
      method: 'POST',
      headers: { ...authHeaders(apiKey), 'X-AAI-Model': syncModel },
      body: form,
    }, context, SYNC_TIMEOUT_MS);
  } catch (error) {
    // fetchWithTimeout already logs transport_error/timeout internally.
    logProviderEvent(provider, 'sync_fallback', {
      reason: 'transport', message: error instanceof Error ? error.message : String(error),
    }, context);
    return null;
  }

  if (!response.ok) {
    const { fields } = await readUpstreamError(response);
    logProviderEvent(provider, 'sync_fallback', { reason: 'http_error', ...upstreamErrorLogFields(fields) }, context);
    return null;
  }

  // A bad 200 body is not a failure here: like every other sync miss it falls
  // back to the async path. readJson200 has already logged the body's shape.
  let job: Partial<SyncTranscriptResponse>;
  try {
    job = await readJson200<SyncTranscriptResponse>(provider, 'AssemblyAI sync', response, startedAt, context);
  } catch {
    logProviderEvent(provider, 'sync_fallback', { reason: 'malformed_response' }, context);
    return null;
  }

  // Defensive: an unexpected/missing response shape falls back to async
  // rather than crashing — `text` is the only field we require.
  if (typeof job.text !== 'string') {
    logProviderEvent(provider, 'sync_fallback', { reason: 'missing_text_field' }, context);
    return null;
  }

  if (job.text.trim().length === 0) {
    logProviderEvent(provider, 'no_speech', {
      model: syncModel,
      path: 'sync',
      // Read inline off the response: the byte-estimate fallback below runs only
      // on the success path, and must never be logged as the upstream's number.
      upstreamDurationSeconds: typeof job.audio_duration_ms === 'number' && job.audio_duration_ms > 0
        ? job.audio_duration_ms / 1000
        : null,
    }, context);
    return { text: '', language: explicitLanguage, durationSeconds: 0, costUsd: 0, source: 'no_speech' };
  }

  const rawDurationMs = typeof job.audio_duration_ms === 'number' ? job.audio_duration_ms : 0;
  // Fail-closed, same as the async path: a successful transcript with a
  // missing/non-positive duration falls back to a byte-size estimate so we
  // never bill $0.
  const durationSeconds = billableSeconds(rawDurationMs / 1000, audio.byteLength);

  logProviderEvent(provider, 'success', {
    model: syncModel, path: 'sync',
    elapsedMs: Math.round(performance.now() - startedAt),
    transcriptChars: job.text.length,
    durationSeconds,
    language: explicitLanguage,
  }, context);

  return {
    text: job.text,
    language: explicitLanguage,
    durationSeconds,
    costUsd: computeAssemblyAISyncTranscriptionCost(durationSeconds),
    source: 'assemblyai',
    // Sync runs only the model the gate admitted (a `SYNC_MODELS` member,
    // which is the requested model), so X-STT-Model / deduction metadata
    // report it.
    model: syncModel,
  };
}

/**
 * Best-effort DELETE of a created transcript so a leaked job doesn't linger on
 * AssemblyAI after a timeout/throw. Mirrors Soniox's bestEffortDelete: failures
 * are logged (`cleanup_failed`) but never mask the transcription result/error.
 */
async function bestEffortDeleteTranscript(
  apiKey: string,
  transcriptId: string,
  context: ProviderRequestContext,
): Promise<void> {
  try {
    const response = await fetchWithTimeout('assemblyai', `${ASSEMBLYAI_BASE}/v2/transcript/${transcriptId}`, {
      method: 'DELETE',
      headers: authHeaders(apiKey),
    }, context);
    // fetchWithTimeout only throws on network/timeout errors — a non-2xx DELETE
    // (rate-limit, 5xx) resolves normally, so an un-checked response silently
    // leaks the transcript job upstream. A 404 means it's already gone, which is
    // the cleanup goal — tolerate it. Mirrors Soniox's bestEffortDelete.
    if (!response.ok && response.status !== 404) {
      logProviderEvent('assemblyai', 'cleanup_failed', { transcriptId, status: response.status }, context);
    }
  } catch (error) {
    logProviderEvent('assemblyai', 'cleanup_failed', {
      transcriptId, message: error instanceof Error ? error.message : String(error),
    }, context);
  }
}

export async function transcribeWithAssemblyAI(
  audio: ArrayBuffer,
  contentType: string,
  language?: string,
  initialPrompt?: string,
  context: ProviderRequestContext = {},
): Promise<TranscriptionResult> {
  const startedAt = performance.now();
  const provider = 'assemblyai';
  const model = context.model || getProviderDef('assemblyai').defaultModel;
  const medical = (context.domain || '').toLowerCase() === MEDICAL_DOMAIN;

  const apiKey = process.env.ASSEMBLYAI_API_KEY;
  if (!apiKey) {
    throw new Error('ASSEMBLYAI_API_KEY not configured');
  }

  // ── Sync fast path ──
  // Only for a model the sync API runs (`isSyncModel`): a request runs the
  // model it asked for, never a substitute. Medical mode isn't a documented
  // sync capability (it's an async
  // universal-2/STT-3.7 add-on) — skip straight to async rather than
  // silently drop the domain the caller asked for. An absent/"auto" language
  // is excluded too (see module doc: sync has no auto-detect, an omitted
  // language defaults to English server-side). Otherwise, gate on the
  // conservative byte-size duration estimate (see module doc for why: no real
  // duration is available here).
  // `couldRouteThroughSync` owns the model / medical / language / duration terms — see
  // its doc. The WAV-container term stays here because it is the one term a
  // preflight caller cannot use (it would narrow the reservation, not widen it).
  const estimatedSeconds = estimateSecondsFromBytes(audio.byteLength);
  const wavContainer = isWavContentType(contentType);
  const syncEligible = couldRouteThroughSync({ model, medical, language, estimatedSeconds }) && wavContainer;
  if (syncEligible) {
    logProviderEvent(provider, 'sync_attempt', {
      estimatedSeconds, thresholdSeconds: SYNC_ELIGIBLE_ESTIMATED_SECONDS,
    }, context);
    const syncResult = await transcribeWithAssemblyAISync(model, audio, language, initialPrompt, apiKey, context);
    if (syncResult) {
      return syncResult;
    }
    logProviderEvent(provider, 'sync_fallback_to_async', {}, context);
  } else {
    logProviderEvent(provider, 'sync_skipped', {
      model, syncModel: isSyncModel(model), medical, explicitLanguage: hasExplicitLanguage(language), wavContainer, contentType,
      estimatedSeconds, thresholdSeconds: SYNC_ELIGIBLE_ESTIMATED_SECONDS,
    }, context);
  }

  // ── 1. Upload raw audio bytes ──
  logProviderEvent(provider, 'prepare', {
    model, medical, audioBytes: audio.byteLength, contentType, language: language || 'auto',
  }, context);
  const uploadUrl = await uploadAudio(audio, apiKey, startedAt, context);

  // ── 2. Create the transcript job ──
  const { createBody, keyterms } = buildTranscriptJob(uploadUrl, language, initialPrompt, medical, model);
  const transcriptId = await createTranscriptJob(createBody, apiKey, startedAt, context);

  logProviderEvent(provider, 'job_created', { model, medical, transcriptId, keytermCount: keyterms.length }, context);

  // ── 3. Poll until completed / error ──
  return pollUntilTerminal(transcriptId, apiKey, context, { model, medical, keyterms, audio, startedAt });
}

/** Step 1 of the async flow: upload the raw audio bytes and return the
 * `upload_url` AssemblyAI hands back. */
async function uploadAudio(
  audio: ArrayBuffer,
  apiKey: string,
  startedAt: number,
  context: ProviderRequestContext,
): Promise<string> {
  const provider = 'assemblyai';
  const uploadResp = await fetchWithTimeout(provider, `${ASSEMBLYAI_BASE}/v2/upload`, {
    method: 'POST',
    headers: { ...authHeaders(apiKey), 'Content-Type': 'application/octet-stream' },
    body: audio,
  }, context, computeUploadTimeoutMs(audio.byteLength));

  if (!uploadResp.ok) {
    throw await providerHttpError(provider, uploadResp, startedAt, context, {
      ...HTTP_ERROR_POLICY,
      logDetails: { phase: 'upload' },
    });
  }

  return readRequiredJsonString(uploadResp, {
    provider: 'AssemblyAI',
    field: 'upload_url',
    malformedMessage: 'malformed upload response',
    missingMessage: 'upload returned no upload_url',
  });
}

/** Step 2a of the async flow: the transcript-job request body. Pure, so the
 * `language_code` and `speech_models` rules can be tested without `fetch`.
 * Also returns the keyterms it put in the body: the caller logs their count
 * and bills the keyterms add-on on it. */
export function buildTranscriptJob(
  uploadUrl: string,
  language: string | undefined,
  initialPrompt: string | undefined,
  medical: boolean,
  model: string,
): { createBody: Record<string, unknown>; keyterms: string[] } {
  // `speech_models` is a priority/fallback list: AssemblyAI tries each model in
  // order and falls back to the next for languages the prior one doesn't cover.
  // The Pro tier (assemblyai-stt-3-7) natively covers fewer languages than
  // universal-2, so we append universal-2 to reach all 99 — otherwise
  // language_detection on any other language fails (this is a self-only
  // chain). universal-2 covers all 99 on its own, so it needs no fallback.
  // AssemblyAI's STT-3.7 migration guide documents this exact list:
  // `speech_models: ["assemblyai-stt-3-7", "universal-2"]`.
  const speechModels = model === PRO_TIER_MODEL
    ? [model, 'universal-2']
    : [model];
  const createBody: Record<string, unknown> = {
    audio_url: uploadUrl,
    speech_models: speechModels,
  };
  // AssemblyAI's `language_code` expects a bare ISO-639-1 code (e.g. "en",
  // "es", "pt"), NOT a hyphenated BCP-47 locale: "en-US" → "en-us" is rejected
  // at job creation. AssemblyAI does support a few underscore English variants
  // (en_us / en_uk), but converting hyphens to underscores wholesale would
  // synthesize unsupported region codes (es_es, fr_fr), so — like the OpenAI
  // and Soniox adapters — we strip the region to the always-valid primary
  // subtag. This self-only provider has no sibling to recover a bad code.
  // Trimmed first, like sync (`" en-US "` → "en", not " en"), and an empty
  // subtag (`"-en"`) is no explicit language: auto-detect, never `""`.
  const languageCode = explicitLanguageSubtag(trimExplicitLanguage(language));
  if (languageCode) {
    createBody.language_code = languageCode;
  } else {
    createBody.language_detection = true;
  }
  const keyterms = initialPrompt ? toKeyterms(initialPrompt) : [];
  if (keyterms.length) {
    createBody.keyterms_prompt = keyterms;
  }
  if (medical) {
    // Medical Mode is an add-on enabled by `domain: "medical-v1"`, NOT a model
    // switch: AssemblyAI documents it as supported on the Pro tier (STT-3.7, like Universal-3.x Pro before it)
    // AND Universal-2 (optimized for U3 Pro), "no model switch required". So it
    // pairs correctly with the default assemblyai-stt-3-7 and its universal-2
    // fallback above. Supported languages: EN, ES, DE, FR.
    // Ref: https://www.assemblyai.com/docs/getting-started/models — Medical Mode.
    createBody.domain = MEDICAL_DOMAIN_VALUE;
  }

  return { createBody, keyterms };
}

/** Step 2b of the async flow: create the transcript job and return its id. */
async function createTranscriptJob(
  createBody: Record<string, unknown>,
  apiKey: string,
  startedAt: number,
  context: ProviderRequestContext,
): Promise<string> {
  const provider = 'assemblyai';
  const createResp = await fetchWithTimeout(provider, `${ASSEMBLYAI_BASE}/v2/transcript`, {
    method: 'POST',
    headers: { ...authHeaders(apiKey), 'Content-Type': 'application/json' },
    body: JSON.stringify(createBody),
  }, context);

  if (!createResp.ok) {
    throw await providerHttpError(provider, createResp, startedAt, context, {
      ...HTTP_ERROR_POLICY,
      logDetails: { phase: 'create' },
    });
  }

  return readRequiredJsonString(createResp, {
    provider: 'AssemblyAI',
    field: 'id',
    malformedMessage: 'malformed create response',
    missingMessage: 'create returned no transcript id',
  });
}

/** Step 3 of the async flow: poll the transcript until it is completed or
 * failed, then decode and bill the result. Always deletes the transcript. */
async function pollUntilTerminal(
  transcriptId: string,
  apiKey: string,
  context: ProviderRequestContext,
  { model, medical, keyterms, audio, startedAt }: {
    model: string;
    medical: boolean;
    keyterms: string[];
    audio: ArrayBuffer;
    startedAt: number;
  },
): Promise<TranscriptionResult> {
  const provider = 'assemblyai';
  // Wrap polling in try/finally so the created transcript is deleted on ANY exit
  // path (success, throw, or poll-deadline) — otherwise a timeout/throw leaks the
  // job upstream. Best-effort; failures are logged but never mask the result.
  try {
    const deadline = performance.now() + POLL_DEADLINE_MS;
    const pollUrl = `${ASSEMBLYAI_BASE}/v2/transcript/${transcriptId}`;
    let polls = 0;
    let malformedPolls = 0;

    while (performance.now() < deadline) {
      await sleep(POLL_INTERVAL_MS);
      polls += 1;

      let pollResp: Response;
      try {
        pollResp = await fetchWithTimeout(provider, pollUrl, {
          method: 'GET',
          headers: authHeaders(apiKey),
        }, context);
      } catch (error) {
        // A network error or per-request timeout on ONE poll is a transient
        // blip like a 5xx poll: the job is already running and billed upstream,
        // so keep polling until the deadline rather than abandoning it (#2923).
        // fetchWithTimeout already logged the transport_error detail.
        if (!(error instanceof ProviderUnavailableError)) throw error;
        logProviderEvent(provider, 'poll_transport_error', { kind: error.kind, polls }, context);
        continue;
      }

      if (!pollResp.ok) {
        // Transient poll error — retry until the deadline rather than failing the
        // whole job on a single blip; hard-fail only on auth.
        const { fields } = await readUpstreamError(pollResp);
        if (pollResp.status === 401 || pollResp.status === 403) {
          throw new Error('AssemblyAI API key is invalid or unauthorized');
        }
        logProviderEvent(provider, 'poll_http_error', { ...upstreamErrorLogFields(fields), polls }, context);
        continue;
      }

      // Unreadable or malformed poll body: the helper logs parse_error (never
      // the body, #1069) and the poll retries, as `await resp.json()` did on main.
      const job = await readPollJson<{
        status?: string;
        text?: string;
        language_code?: string;
        audio_duration?: number;
        error?: string;
        speech_model_used?: string;
        speech_model?: string;
      }>(provider, pollResp, polls, context);
      if (job === undefined) {
        malformedPolls += 1;
        continue;
      }

      if (job.status === 'completed') {
        const transcript = job.text || '';
        const rawDuration = job.audio_duration || 0;

        if (!transcript || transcript.trim().length === 0) {
          logProviderEvent(provider, 'no_speech', {
            model,
            polls,
            language: job.language_code,
            upstreamDurationSeconds: (rawDuration > 0 && Number.isFinite(rawDuration)) ? rawDuration : null,
          }, context);
          return { text: '', language: job.language_code, durationSeconds: 0, costUsd: 0, source: 'no_speech' };
        }

        // Fail-closed: a successful transcript with a missing/non-positive
        // duration falls back to a byte-size estimate so we never bill $0.
        const durationSeconds = billableSeconds(rawDuration, audio.byteLength);

        // Bill the model that ACTUALLY ran, not the one requested. With the
        // `speech_models` priority list, the Universal-3.x Pro tier silently
        // falls back to universal-2 for unsupported languages — universal-2 is
        // cheaper and its keyterms are free, so billing the requested Pro-tier
        // rate (+ keyterms add-on) over-charges. `speech_model_used` reports the
        // model that ran; read defensively and only trust a recognized id so an
        // unexpected/missing value keeps the requested model (no regression).
        const reportedModel = (job.speech_model_used || job.speech_model || '').toLowerCase();
        const billedModel = BILLABLE_MODELS.has(reportedModel) ? reportedModel : model;
        if (billedModel !== model) {
          logProviderEvent(provider, 'model_fallback', {
            requested: model, billed: billedModel, language: job.language_code,
          }, context);
        }

        logProviderEvent(provider, 'success', {
          model: billedModel, requestedModel: model, medical, polls,
          elapsedMs: Math.round(performance.now() - startedAt),
          transcriptChars: transcript.length,
          durationSeconds,
          language: job.language_code,
        }, context);

        return {
          text: transcript,
          language: job.language_code,
          durationSeconds,
          costUsd: computeAssemblyAITranscriptionCost(durationSeconds, billedModel, medical, keyterms.length > 0),
          source: 'assemblyai',
          // Report the model that ACTUALLY ran so the route labels X-STT-Model
          // and deduction metadata as universal-2 on a fallback, not the
          // requested Pro-tier model (which is what we billed for too).
          model: billedModel,
          requestId: transcriptId,
        };
      }

      if (job.status === 'error') {
        // Failed transcript returns HTTP 200 + status:"error" — a bad-input signal.
        // `job.error` is AssemblyAI's free text and is never logged (#2163):
        // its length only. It stays in `clientMessage`, which is neither logged
        // nor sent: the client's 400 is fixed (#2131).
        logProviderEvent(provider, 'job_error', { model, polls, errorMessageLength: job.error?.length ?? 0 }, context);
        throw new ProviderInputError('AssemblyAI', 422, 'transcription failed', job.error || 'transcription failed');
      }
      // queued | processing → keep polling
    }

    logProviderEvent(provider, 'poll_deadline', { model, polls, malformedPolls, deadlineMs: POLL_DEADLINE_MS }, context);
    throw new ProviderUnavailableError('AssemblyAI', `poll deadline exceeded after ${POLL_DEADLINE_MS}ms`);
  } finally {
    // Best-effort cleanup — AssemblyAI keeps the transcript otherwise. Failures
    // are logged but never mask the transcription result/error.
    await bestEffortDeleteTranscript(apiKey, transcriptId, context);
  }
}
