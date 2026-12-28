import type { SttProviderId } from '../lib/stt-models';
import type { ProviderUnavailableKind } from '../lib/errors';

/** Who produced a result: the adapter's own provider id, or the `no_speech` floor. */
export type TranscriptionSource = SttProviderId | 'no_speech';

export interface TranscriptionResult {
  text: string;
  language?: string;
  durationSeconds: number;
  costUsd: number;
  source: TranscriptionSource;
  requestId?: string;
  /**
   * The upstream model that ACTUALLY ran, when it can differ from the requested
   * model. AssemblyAI's `speech_models` priority list silently falls back
   * universal-3-5-pro → universal-2 for unsupported languages, and `costUsd` is
   * billed at the model that ran — so the adapter reports it here and the route
   * propagates it to `X-STT-Model` / deduction metadata instead of mislabeling
   * the transcript as the requested model. Undefined → use the requested model.
   */
  model?: string;
}

export interface ProviderRequestContext {
  requestId?: string;
  attempt?: number;
  /**
   * Upstream model id the caller selected (e.g. 'gpt-4o-transcribe',
   * 'universal-3-5-pro', 'nova-3-medical'). Resolved + validated against the
   * server-side registry in `lib/stt-models.ts` before the provider fn runs,
   * so adapters can trust it. Empty/undefined means "provider default", which
   * each adapter answers from its own pinned constant.
   */
  model?: string;
  /**
   * A capability the transcribe route GRANTS for this one attempt, never
   * something an adapter works out for itself: "if you get a 200 with no
   * transcript for audio the upstream says it processed, you may refuse it —
   * this request can still end as the benign 200 `no_speech` it would have been
   * before the failover existed."
   *
   * The route sets it only when all three of these hold:
   *
   *   1. This attempt is the provider the CALLER CHOSE. A sibling already
   *      covering for a failed primary does not get to refuse in turn and push
   *      the request onto a third provider.
   *   2. This request's chain — after geo filtering, which is applied to every
   *      request and not only to a blocked chosen provider — still has a provider
   *      after this one that this region can actually reach.
   *   3. No refusal has been spent yet on this request.
   *
   * The bound on the recovery is enforced separately and in the currency the spec
   * priced: ONE extra attempt that reaches the wire. A sibling that throws before
   * any fetch (no API key, a size cap, a content-type gate) costs nothing and does
   * not consume it.
   *
   * Adapters must NOT re-derive this from `attempt`. `attempt === 1` means
   * "first entry of this request's chain", which is not the same claim: a
   * geo-degraded chain can filter down to a single provider, and its one and
   * only attempt is still attempt 1. The chain is authored in exactly one place
   * (`lib/stt-models.ts`) and read in exactly one place (the route) — see
   * `hyperwhisper-cloud/CLAUDE.md`, "Never re-derive either in a caller".
   * (issue ray-amjad/hyperwhisper-app#381)
   */
  mayRefuseEmptyTranscript?: boolean;
  /**
   * Set by the route, and only by the route, on the one attempt that runs AFTER
   * an empty-transcript refusal: the provider the caller chose has already
   * answered "no speech" for this audio, and this attempt is the second opinion.
   *
   * A Whisper adapter reads it to discard its own silence hallucination. Whisper
   * answers silence with a stock phrase ("Thank you.") rather than nothing, so
   * without this the recovery turned a correct, free `no_speech` into a billed
   * "Thank you." pasted into the user's app. Two independent signals agreeing on
   * silence is what makes it safe to drop the text here and nowhere else.
   * (issue ray-amjad/hyperwhisper-app#381 follow-up)
   */
  isEmptyTranscriptRecovery?: boolean;
  /**
   * The request's own audio length in seconds, measured by the route from the
   * uploaded byte count and Content-Type (`estimateAudioSeconds`). Set by the
   * route on every attempt.
   *
   * It exists for one reader: `emptyTranscriptOutcome`, for an adapter whose
   * upstream reports no duration on an empty transcript (ElevenLabs derives its
   * duration from the last word, so an empty 200 always says 0). Only an adapter
   * that opts in with `requestDurationFallback` uses it; it never relaxes the
   * refusal gate for the others. (issue ray-amjad/hyperwhisper-app#720)
   */
  requestAudioSeconds?: number;
  /**
   * Optional transcription domain add-on. Currently only 'medical', which
   * AssemblyAI layers on a base model via `domain: "medical-v1"` (a metered
   * add-on, not a separate model). Providers that don't support it ignore it.
   */
  domain?: string;
}

/**
 * Thrown when a provider is temporarily unavailable (429, 403 edge block, etc.)
 * Signals the fallback chain to try the next provider. `kind` carries the root
 * cause and `status`/`elapsedMs` the upstream HTTP status and attempt latency
 * when known, so the route can log the reason inline instead of dropping it.
 */
export class ProviderUnavailableError extends Error {
  readonly kind: ProviderUnavailableKind;
  readonly status?: number;
  readonly elapsedMs?: number;

  constructor(
    provider: string,
    reason: string,
    opts: { kind?: ProviderUnavailableKind; status?: number; elapsedMs?: number } = {},
  ) {
    super(`${provider} unavailable: ${reason}`);
    this.name = 'ProviderUnavailableError';
    this.kind = opts.kind ?? 'unknown';
    this.status = opts.status;
    this.elapsedMs = opts.elapsedMs;
  }
}

/**
 * A covered adapter got a 200 with no transcript, while the upstream's own
 * response said it had processed audio. Worth one sibling call — but it is NOT
 * a provider fault, and that distinction is the whole point of the class.
 *
 * Before the failover existed the same request was a benign 200 `no_speech`:
 * 0 credits, `no_speech_detected: true`. It must still be able to end that way,
 * so the refusal carries the exact result the adapter WOULD have returned. The
 * route holds it as the request's floor: if no sibling produces text — because
 * one is rate-limited, or has no API key configured, or rejects the audio — the
 * response is this result, not a 429/500/502 the user never used to get.
 *
 * It extends ProviderUnavailableError so every existing route behaviour is
 * untouched by construction: the chain continues, `attemptFailures` records it,
 * and the /latency row stays `ok: false` / `bad_response` (the spec's decided
 * boundary). Only the route may authorise it, via
 * `ProviderRequestContext.mayRefuseEmptyTranscript`.
 * (issue ray-amjad/hyperwhisper-app#381)
 */
export class EmptyTranscriptError extends ProviderUnavailableError {
  /** The `no_speech` result the adapter would have returned — the request's floor. */
  readonly noSpeechResult: TranscriptionResult;
  /**
   * The upstream's own reported audio length, for the log and the operator.
   * `null` only when the refusal rests on the request's measured length instead
   * (an adapter that opted into `requestDurationFallback`, issue #720).
   */
  readonly upstreamDurationSeconds: number | null;
  /**
   * The route's own estimate of the request's audio length, set ONLY when the
   * refusal rests on it because the upstream reported none. (issue #720)
   */
  readonly requestAudioSeconds: number | null;

  constructor(
    provider: string,
    opts: {
      upstreamDurationSeconds: number | null;
      requestAudioSeconds?: number | null;
      elapsedMs: number;
      noSpeechResult: TranscriptionResult;
    },
  ) {
    const requestAudioSeconds = opts.upstreamDurationSeconds === null ? opts.requestAudioSeconds ?? null : null;
    const what = opts.upstreamDurationSeconds !== null
      ? `${opts.upstreamDurationSeconds}s of audio`
      : `~${requestAudioSeconds === null ? '?' : Math.round(requestAudioSeconds * 10) / 10}s of audio (request estimate)`;
    super(provider, `empty transcript for ${what}`, {
      kind: 'bad_response',
      elapsedMs: opts.elapsedMs,
    });
    this.name = 'EmptyTranscriptError';
    this.noSpeechResult = opts.noSpeechResult;
    this.upstreamDurationSeconds = opts.upstreamDurationSeconds;
    this.requestAudioSeconds = requestAudioSeconds;
  }
}

/**
 * Thrown when an upstream provider rejects the request input with a non-auth
 * 4xx (e.g. ElevenLabs 400 on a language code it doesn't accept, or a format
 * it can't decode). A sibling provider may well accept the same input, so the
 * transcribe route treats this like ProviderUnavailableError and continues
 * the fallback chain rather than failing the whole request. Distinct from
 * AudioTooLargeError / UnsupportedAudioFormatError, which are deterministic
 * across providers and map to a fixed client error. `status` is the upstream
 * HTTP status that triggered it.
 *
 * Two texts (#2163). `message` is what every route LOGS, so `reason` must be
 * content-free — a provider error code or `HTTP <status>`, never the
 * upstream's error body, which can quote the user's audio settings,
 * vocabulary or transcript. `clientMessage` keeps the upstream's own wording
 * (`clientReason`). Never log `clientMessage`, and never send it either: since
 * #2131 the /transcribe 400 for a provider's rejection is a fixed message.
 *
 * `fromProvider` says who wrote the rejection. An adapter that maps an
 * upstream reply passes `clientReason` (even a bare `HTTP <status>`), so the
 * error is from the provider and the client gets the fixed 400. A check the
 * server makes itself (a WebSocket-only model, a missing explicit language,
 * audio over a cap) passes none: its `message` is our own hint, and
 * /transcribe sends it.
 */
export class ProviderInputError extends Error {
  readonly status: number;
  /** The upstream's wording. May hold upstream body text: never log or send it. */
  readonly clientMessage: string;
  /** True when an upstream reply caused this, false for the server's own check. */
  readonly fromProvider: boolean;

  constructor(provider: string, status: number, reason: string, clientReason?: string) {
    super(`${provider} rejected input (${status}): ${reason}`);
    this.name = 'ProviderInputError';
    this.status = status;
    this.fromProvider = clientReason !== undefined;
    this.clientMessage = clientReason === undefined
      ? this.message
      : `${provider} rejected input (${status}): ${clientReason}`;
  }
}

/**
 * The upstream rejected OUR credentials for this provider (401, or 403 where
 * the adapter opts in). The message is unchanged from the plain `Error` it
 * replaces. Every provider has its own key, so the transcribe route tries the
 * next sibling when the chain has one, and fails the request with today's 500
 * when it does not. `status` is the upstream HTTP status.
 */
export class ProviderAuthError extends Error {
  readonly status: number;

  constructor(message: string, status: number) {
    super(message);
    this.name = 'ProviderAuthError';
    this.status = status;
  }
}

/**
 * Thrown when the audio payload exceeds an upstream provider's inline-content
 * cap and a long-file path (e.g. GCS upload) isn't available in v1. The
 * transcribe route turns this into a 413 to the client instead of retrying
 * through the fallback chain.
 */
export class AudioTooLargeError extends Error {
  readonly actualBytes: number;
  readonly maxBytes: number;

  constructor(provider: string, actualBytes: number, maxBytes: number) {
    super(`${provider} audio too large: ${actualBytes} bytes (max ${maxBytes})`);
    this.name = 'AudioTooLargeError';
    this.actualBytes = actualBytes;
    this.maxBytes = maxBytes;
  }
}

/**
 * The payload fits the provider's inline byte cap but runs longer than its
 * inline duration cap. Same 413 as {@link AudioTooLargeError}, but the message
 * has to name the duration, because the byte cap was not the problem (#3084).
 * `estimatedSeconds` comes from the byte count, not from decoding the audio.
 */
export class AudioTooLongError extends AudioTooLargeError {
  readonly estimatedSeconds: number;
  readonly maxSeconds: number;

  constructor(provider: string, actualBytes: number, maxBytes: number, estimatedSeconds: number, maxSeconds: number) {
    super(provider, actualBytes, maxBytes);
    this.name = 'AudioTooLongError';
    this.message = `${provider} audio too long: about ${Math.ceil(estimatedSeconds)} s (max ${maxSeconds} s)`;
    this.estimatedSeconds = estimatedSeconds;
    this.maxSeconds = maxSeconds;
  }
}

/**
 * Thrown when the upstream provider does not accept the supplied audio
 * format and we can't transparently convert it. The transcribe route maps
 * this to HTTP 415 so the client can re-encode and retry, rather than
 * falling through the fallback chain.
 */
export class UnsupportedAudioFormatError extends Error {
  readonly contentType: string;
  readonly acceptedFormats: readonly string[];

  constructor(provider: string, contentType: string, acceptedFormats: readonly string[]) {
    super(`${provider} does not accept ${contentType}; accepts ${acceptedFormats.join(', ')}`);
    this.name = 'UnsupportedAudioFormatError';
    this.contentType = contentType;
    this.acceptedFormats = acceptedFormats;
  }
}
