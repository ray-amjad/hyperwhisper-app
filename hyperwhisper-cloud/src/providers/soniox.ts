// SONIOX PROVIDER (async, polling — no webhooks)
// Flow: upload file → create transcription → poll job status → fetch transcript
// → DELETE both the transcription and the file (Soniox does NOT auto-delete;
// orphans count against the 1,000-file / 10 GB account caps). A failed job
// returns HTTP 200 with status:"failed" (legacy "error" tolerated) plus an
// error_type slug + error_message; the poll loop classifies by error_type.

import { computeSonioxTranscriptionCost, estimateSonioxContextTokens } from '../lib/cost-calculator';
import { captureOutOfCredits } from '../lib/error-tracking';
import type { OutOfCreditsReason } from '../lib/errors';
import { getProviderDef } from '../lib/stt-models';
import { PROVIDER_AUDIO_CAPS } from './audio-limits';
import { AudioTooLargeError, ProviderInputError, ProviderUnavailableError } from './types';
import type { ProviderRequestContext, TranscriptionResult } from './types';
import { DEFAULT_AUDIO_EXTENSIONS, audioExtensionFromContentType, billableSeconds, classifyProviderHttpError, computeUploadTimeoutMs, explicitLanguageSubtag, fetchWithTimeout, logProviderEvent, providerHttpError, quotaExhaustedReason, readRequiredJsonString, settleCleanup, sleep, splitVocabularyTerms, readPollJson, type ProviderHttpErrorPolicy } from './utils';
import { readBodyText } from './response-body';
import { readUpstreamError, safeErrorToken, upstreamErrorLogFields } from './upstream-error';

const SONIOX_BASE = 'https://api.soniox.com';
// v5 is canonical; v4 remains accepted only as an old-caller compatibility alias.
const POLL_INTERVAL_MS = 1_000;
const POLL_DEADLINE_MS = 240_000;
const TRANSCRIPT_FETCH_ATTEMPTS = 3;
// No new try after this long: Fly's proxy drops a request idle for 60 s, and one
// try can take two provider timeouts (silent before, then after, the headers).
const TRANSCRIPT_RETRY_WINDOW_MS = 20_000;
const MAX_CONTEXT_TERMS = 200;
const MAX_CONTEXT_TERM_CHARS = 80;
// The cap (and why Soniox needs one) is SONIOX_MAX_BYTES in lib/constants.ts;
// this adapter reads it from the one per-provider table.
const SONIOX_MAX_BYTES = PROVIDER_AUDIO_CAPS.soniox.adapterMaxBytes;

// A Soniox async job that ends in failure carries a stable `error_type` slug
// (branch on the slug, not the message). Only these are genuinely caused by the
// caller's input/request and map to a 4xx the caller could fix; everything else
// (billing exhaustion, rate/limits, internal/service failures) is an upstream
// condition that must surface as a 502, not be mislabeled as a 400/422 input
// rejection on this self-only provider.
// Ref: https://soniox.com/docs/api-reference/errors
const SONIOX_INPUT_ERROR_TYPES = new Set([
  'invalid_request',
  'invalid_audio_file',
  'model_not_available',
]);

// The `error_type` slugs of a job that failed because OUR account cannot pay.
// The job is accepted first and fails on a 200 poll, so no HTTP status says it.
// Same page as above.
const SONIOX_OUT_OF_CREDITS: ReadonlyMap<string, OutOfCreditsReason> = new Map([
  ['organization_balance_exhausted', 'credits_exhausted'],
  ['organization_monthly_budget_exhausted', 'spend_limit_reached'],
  ['project_monthly_budget_exhausted', 'spend_limit_reached'],
]);

function authHeader(apiKey: string): Record<string, string> {
  return { Authorization: `Bearer ${apiKey}` };
}

function toContextTerms(initialPrompt: string): string[] {
  return splitVocabularyTerms(initialPrompt, {
    maxTerms: MAX_CONTEXT_TERMS,
    maxTermChars: MAX_CONTEXT_TERM_CHARS,
  });
}

/**
 * Soniox's ladder on the shared helper. A bad key ends the request (a plain
 * `Error`, not a `ProviderAuthError`); 429, 402 and 5xx fail over; any other
 * 4xx is a `ProviderInputError`. A 402 means THEIR billing/balance failed — an
 * upstream outage, not a client-input error — so it surfaces as
 * provider-unavailable (→ 502), not a 400 the caller could "fix".
 */
const HTTP_ERROR_POLICY: ProviderHttpErrorPolicy = {
  label: 'Soniox',
  authStatuses: [],
  terminalStatuses: {
    401: 'Soniox API key is invalid or unauthorized',
    403: 'Soniox API key is invalid or unauthorized',
  },
  failoverOn402: true,
};

async function bestEffortDelete(
  apiKey: string,
  path: string,
  context: ProviderRequestContext,
): Promise<void> {
  try {
    const response = await fetchWithTimeout('soniox', `${SONIOX_BASE}${path}`, {
      method: 'DELETE',
      headers: authHeader(apiKey),
    }, context);
    // fetchWithTimeout only throws on network/timeout errors — a non-2xx DELETE
    // (rate-limit, 5xx) resolves normally, so an un-checked response silently
    // leaks the file against the 1,000-file / 10 GB account caps. A 404 means
    // the resource is already gone, which is the cleanup goal — tolerate it.
    if (!response.ok && response.status !== 404) {
      logProviderEvent('soniox', 'cleanup_failed', { path, status: response.status }, context);
    }
  } catch (error) {
    logProviderEvent('soniox', 'cleanup_failed', {
      path, message: error instanceof Error ? error.message : String(error),
    }, context);
  }
}

type SonioxTranscript = { text?: string; tokens?: Array<{ language?: string }> };

/**
 * Read a completed job's transcript. The job is finished, so a failed read is
 * retried like a failed poll (#2923): giving up would delete the transcript and
 * make the client's resend start a second job. Only a failure another try can
 * fix: 429, 5xx, a lost connection or an unreadable body. A bad key, an account
 * out of credits and any other 4xx end at once.
 */
async function readFinishedTranscript(
  jobUrl: string,
  apiKey: string,
  startedAt: number,
  deadline: number,
  context: ProviderRequestContext,
): Promise<SonioxTranscript> {
  const retryUntil = Math.min(deadline, performance.now() + TRANSCRIPT_RETRY_WINDOW_MS);
  for (let attempt = 1; ; attempt += 1) {
    let failure: Error;
    let retryable = true;
    try {
      const response = await fetchWithTimeout('soniox', `${jobUrl}/transcript`, {
        method: 'GET',
        headers: authHeader(apiKey),
      }, context);
      if (response.ok) return JSON.parse(await readBodyText(response));

      const upstreamError = await readUpstreamError(response);
      failure = classifyProviderHttpError('soniox', upstreamError, startedAt, context, {
        ...HTTP_ERROR_POLICY,
        logDetails: { phase: 'transcript' },
      });
      retryable = (response.status === 429 || response.status >= 500)
        && !quotaExhaustedReason(response.status, upstreamError.classifierText);
    } catch (error) {
      failure = error instanceof ProviderUnavailableError
        ? error
        : new ProviderUnavailableError('Soniox', 'malformed transcript response');
    }
    if (!retryable || attempt >= TRANSCRIPT_FETCH_ATTEMPTS || performance.now() >= retryUntil) throw failure;
    logProviderEvent('soniox', 'transcript_fetch_retry', { attempt }, context);
    await sleep(POLL_INTERVAL_MS);
  }
}

export async function transcribeWithSoniox(
  audio: ArrayBuffer,
  contentType: string,
  language?: string,
  initialPrompt?: string,
  context: ProviderRequestContext = {},
): Promise<TranscriptionResult> {
  const startedAt = performance.now();
  const provider = 'soniox';
  const model = context.model || getProviderDef('soniox').defaultModel;

  const apiKey = process.env.SONIOX_API_KEY;
  if (!apiKey) {
    throw new Error('SONIOX_API_KEY not configured');
  }

  // Reject audio too long to reliably finish within the poll deadline BEFORE
  // creating any upstream file/job — a job still processing at POLL_DEADLINE_MS
  // can't be deleted (Soniox 409), which would orphan a running, billable job.
  // Surfaces as 413 via the AudioTooLargeError path in transcribe.ts.
  if (audio.byteLength > SONIOX_MAX_BYTES) {
    logProviderEvent(provider, 'audio_too_long', {
      audioBytes: audio.byteLength, maxBytes: SONIOX_MAX_BYTES,
    }, context);
    throw new AudioTooLargeError('Soniox', audio.byteLength, SONIOX_MAX_BYTES);
  }

  let fileId = '';
  let transcriptionId = '';

  try {
    // ── 1. Upload the file ──
    logProviderEvent(provider, 'prepare', {
      model, audioBytes: audio.byteLength, contentType, language: language || 'auto',
    }, context);

    const ext = audioExtensionFromContentType(contentType, DEFAULT_AUDIO_EXTENSIONS) ?? 'wav';
    const uploadForm = new FormData();
    uploadForm.append('file', new Blob([audio], { type: contentType }), `audio.${ext}`);

    const uploadResp = await fetchWithTimeout(provider, `${SONIOX_BASE}/v1/files`, {
      method: 'POST',
      headers: authHeader(apiKey),
      body: uploadForm,
    }, context, computeUploadTimeoutMs(audio.byteLength));

    if (!uploadResp.ok) {
      throw await providerHttpError(provider, uploadResp, startedAt, context, {
        ...HTTP_ERROR_POLICY,
        logDetails: { phase: 'upload' },
      });
    }
    fileId = await readRequiredJsonString(uploadResp, {
      provider: 'Soniox',
      field: 'id',
      malformedMessage: 'malformed upload response',
      missingMessage: 'upload returned no file id',
    });

    // ── 2. Create the transcription ──
    const createBody: Record<string, unknown> = {
      file_id: fileId,
      model,
      enable_language_identification: true,
    };
    // Soniox `language_hints` expects ISO language codes (e.g. "en"/"es"), not
    // full BCP-47 tags — strip any region/script subtag so a client-supplied
    // "en-US"/"pt-BR" becomes "en"/"pt" and actually biases detection.
    const hint = explicitLanguageSubtag(language);
    if (hint !== undefined) {
      createBody.language_hints = [hint];
    }
    const terms = initialPrompt ? toContextTerms(initialPrompt) : [];
    if (terms.length) {
      createBody.context = { terms };
    }

    const createResp = await fetchWithTimeout(provider, `${SONIOX_BASE}/v1/transcriptions`, {
      method: 'POST',
      headers: { ...authHeader(apiKey), 'Content-Type': 'application/json' },
      body: JSON.stringify(createBody),
    }, context);

    if (!createResp.ok) {
      throw await providerHttpError(provider, createResp, startedAt, context, {
        ...HTTP_ERROR_POLICY,
        logDetails: { phase: 'create' },
      });
    }
    transcriptionId = await readRequiredJsonString(createResp, {
      provider: 'Soniox',
      field: 'id',
      malformedMessage: 'malformed create response',
      missingMessage: 'create returned no transcription id',
    });

    logProviderEvent(provider, 'job_created', { model, transcriptionId, termCount: terms.length }, context);

    // ── 3. Poll job status ──
    const deadline = performance.now() + POLL_DEADLINE_MS;
    const jobUrl = `${SONIOX_BASE}/v1/transcriptions/${transcriptionId}`;
    let polls = 0;
    let malformedPolls = 0;
    let durationSeconds = 0;
    let completed = false;

    while (performance.now() < deadline) {
      await sleep(POLL_INTERVAL_MS);
      polls += 1;

      let jobResp: Response;
      try {
        jobResp = await fetchWithTimeout(provider, jobUrl, {
          method: 'GET',
          headers: authHeader(apiKey),
        }, context);
      } catch (error) {
        // A network error or per-request timeout on ONE poll is a transient
        // blip like a 5xx poll: abandoning a still-processing job leaks it
        // (Soniox refuses to DELETE it, 409), so keep polling until the
        // deadline (#2923). fetchWithTimeout already logged the transport_error.
        if (!(error instanceof ProviderUnavailableError)) throw error;
        logProviderEvent(provider, 'poll_transport_error', { kind: error.kind, polls }, context);
        continue;
      }

      if (!jobResp.ok) {
        if (jobResp.status === 401 || jobResp.status === 403) {
          throw new Error('Soniox API key is invalid or unauthorized');
        }
        const { fields } = await readUpstreamError(jobResp);
        logProviderEvent(provider, 'poll_http_error', { ...upstreamErrorLogFields(fields), polls }, context);
        continue;
      }

      // Unreadable or malformed poll body: the helper logs parse_error (never
      // the body, #1069) and the poll retries, as `await resp.json()` did on main.
      const job = await readPollJson<{ status?: string; audio_duration_ms?: number; error_message?: string; error_type?: string }>(
        provider, jobResp, polls, context,
      );
      if (job === undefined) {
        malformedPolls += 1;
        continue;
      }

      if (typeof job.audio_duration_ms === 'number') {
        durationSeconds = job.audio_duration_ms / 1000;
      }

      // Soniox documents a failed async job as status:"failed" (we also accept
      // the legacy "error" defensively). Classify by error_type: billing/limit/
      // service/internal failures are upstream conditions → ProviderUnavailableError
      // (502); only genuine bad-input types stay a 422 the caller could fix.
      if (job.status === 'failed' || job.status === 'error') {
        const errorType = (job.error_type || '').toLowerCase();
        // `error_message` is Soniox's free text and is never logged (#2163):
        // the slug and the message's length only. `safeType` is the slug when
        // it is an identifier, which every documented one is.
        const safeType = safeErrorToken(errorType);
        logProviderEvent(provider, 'job_error', {
          model, polls, errorType: safeType ?? null, errorMessageLength: job.error_message?.length ?? 0,
        }, context);
        if (errorType && !SONIOX_INPUT_ERROR_TYPES.has(errorType)) {
          const outOfCredits = SONIOX_OUT_OF_CREDITS.get(errorType);
          if (outOfCredits) captureOutOfCredits('stt', provider, outOfCredits);
          throw new ProviderUnavailableError('Soniox', `async job failed: ${safeType ?? 'unknown'}`,
            outOfCredits ? { kind: 'quota_exhausted' } : {});
        }
        throw new ProviderInputError(
          'Soniox', 422, safeType ?? 'transcription failed', job.error_message || 'transcription failed',
        );
      }
      if (job.status === 'completed') {
        completed = true;
        break;
      }
      // queued | processing → keep polling until the deadline
    }

    if (!completed) {
      logProviderEvent(provider, 'poll_deadline', { model, polls, malformedPolls, deadlineMs: POLL_DEADLINE_MS }, context);
      throw new ProviderUnavailableError('Soniox', `poll deadline exceeded after ${POLL_DEADLINE_MS}ms`);
    }

    // ── 4. Fetch the transcript text ──
    const transcriptData = await readFinishedTranscript(jobUrl, apiKey, startedAt, deadline, context);

    const transcript = (transcriptData.text || '').trim();
    const language_ = transcriptData.tokens?.find((t) => t.language)?.language;

    if (!transcript) {
      logProviderEvent(provider, 'no_speech', {
        model,
        polls,
        // Set from `job.audio_duration_ms` during polling; still 0 means the
        // upstream never reported one.
        upstreamDurationSeconds: (durationSeconds > 0 && Number.isFinite(durationSeconds))
          ? durationSeconds
          : null,
      }, context);
      return { text: '', language: language_, durationSeconds: 0, costUsd: 0, source: 'no_speech' };
    }

    // Fail-closed: a successful transcript with a missing/non-positive duration
    // falls back to a byte-size estimate so we never bill $0.
    const billedSeconds = billableSeconds(durationSeconds, audio.byteLength);

    logProviderEvent(provider, 'success', {
      model, polls,
      elapsedMs: Math.round(performance.now() - startedAt),
      transcriptChars: transcript.length,
      durationSeconds: billedSeconds,
      language: language_,
    }, context);

    // Soniox bills the custom-context terms as async input-text tokens on top
    // of the audio/output blend — include them so we don't under-charge a clip
    // sent with a large vocabulary context.
    const contextTextTokens = estimateSonioxContextTokens(terms.join(' '));
    return {
      text: transcript,
      language: language_,
      durationSeconds: billedSeconds,
      costUsd: computeSonioxTranscriptionCost(billedSeconds, contextTextTokens),
      source: 'soniox',
      requestId: transcriptionId,
    };
  } finally {
    // Mandatory cleanup — Soniox never auto-deletes. Best-effort; failures are
    // logged but never mask the transcription result/error, or hold it back.
    const paths = [
      ...(transcriptionId ? [`/v1/transcriptions/${transcriptionId}`] : []),
      ...(fileId ? [`/v1/files/${fileId}`] : []),
    ];
    await settleCleanup((async () => {
      for (const path of paths) await bestEffortDelete(apiKey, path, context);
    })());
  }
}
