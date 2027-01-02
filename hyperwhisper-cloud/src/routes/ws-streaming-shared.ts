// WEBSOCKET STREAMING — VENDOR-NEUTRAL SHELL
//
// Everything the live-transcription proxy does that is NOT specific to one
// upstream vendor: the upgrade preflight (IP block list → auth → credit floor),
// the client-facing message protocol, the inbound audio caps, upstream
// backpressure, the mid-session credit cutoff, end-of-session billing, and the
// Fly idle-timeout ping.
//
// A vendor supplies the rest through {@link StreamingVendor}: which socket to
// dial, what to say on it, how to encode a PCM chunk, how to read a server
// frame, and what a second of its audio costs.
//
// ROUTE NAMING IS LOAD-BEARING. The path is always `/ws/streaming-{vendor.id}`,
// where `id` is the `sttProvider` value from `cloud-stt-catalog.json`. Clients
// derive the path from the selected catalog entry rather than carrying a
// hand-written table on three platforms, and `id: 'deepgram'` reproduces the
// long-installed `/ws/streaming-deepgram` byte for byte. Never rename a route
// away from that derivation.
//
// CLIENT PROTOCOL (server → client) — identical for every vendor, because the
// native strategies (`HyperWhisperCloudStrategy.swift` /
// `HyperWhisperCloudStreamingStrategy.cs`) decode one shape:
//   {"type":"ready","sessionId":"…"}
//   {"type":"transcript","text":"…","is_final":bool,"speech_final":bool}
//   {"type":"session_complete","duration_seconds":N,"credits_used":N}
//   {"type":"error","message":"…"}
//   {"type":"ping"}                       (keep-alive; the client answers "pong")
//
// TRANSCRIPT SEMANTICS the vendor adapter must honour — the clients depend on
// them and getting it wrong duplicates or truncates dictated text:
//   is_final = false → a REPLACEMENT preview of the segment in progress. The
//     client overwrites whatever preview it is showing. Cumulative within the
//     current segment is correct; cumulative across the whole session is NOT.
//   is_final = true  → a DELTA. The client APPENDS it to the accumulated
//     transcript and types it. It must contain only text not already committed
//     by an earlier final.
// (`RecordingTranscriptionFlow+Streaming.swift` — "Streaming final delta
// received" — appends, and composes the preview as committed + interim.)

import type { Context, Next } from 'hono';
import type { WSMessageReceive } from 'hono/ws';
import { generateRequestId } from '../lib/request-id';
import { logEvent } from '../lib/logging';
import { readClientInfo } from '../lib/client-info';
import { creditsForCost, usdForCredits } from '../lib/cost-calculator';
import { authDiagnosticsForLog, type AuthContext } from '../middleware/auth';
import { openRequestGate } from '../middleware/request-gate';
import { deductCredits, logDeductionFailure, refreshRefusedCredits, validateCredits } from '../middleware/credits';
import { logCreditsShortfall, reserveSessionHold, type CreditHold } from '../middleware/credit-holds';
import { insufficientCreditsResponse } from '../lib/responses';
import { isRecord, roundToTenth } from '../lib/utils';
import { rawQuery } from '../lib/query';
import { checkLanguageParam } from '../lib/request-labels';
import { readRequestAccountKey } from '../lib/account-key';
import { liveSessionsClosed, registerLiveSession } from '../lib/background-work';

// ---------------------------------------------------------------------------
// Client-facing protocol
// ---------------------------------------------------------------------------

interface ReadyMessage {
  type: 'ready';
  sessionId: string;
}

interface TranscriptMessage {
  type: 'transcript';
  text: string;
  is_final: boolean;
  speech_final: boolean;
}

interface SessionCompleteMessage {
  type: 'session_complete';
  duration_seconds: number;
  credits_used: number;
}

interface ErrorMessage {
  type: 'error';
  message: string;
}

export type ServerMessage = ReadyMessage | TranscriptMessage | SessionCompleteMessage | ErrorMessage;

export interface WSContext {
  readyState: number;
  send(data: string | ArrayBuffer | Uint8Array): void;
  close(code?: number, reason?: string): void;
}

export function sendToClient(socket: WSContext, message: ServerMessage): void {
  if (socket.readyState === 1) {
    socket.send(JSON.stringify(message));
  }
}

// ---------------------------------------------------------------------------
// Audio accounting
// ---------------------------------------------------------------------------

const STREAMING_SAMPLE_RATE = 16000;
const STREAMING_CHANNELS = 1;
const LINEAR16_BYTES_PER_SAMPLE = 2;

/**
 * Billable duration is derived from the audio bytes we actually FORWARDED, not
 * from any duration the vendor reports: vendor result durations overlap across
 * interim and final frames and would double-count.
 */
export function durationSecondsForLinear16AudioBytes(byteLength: number): number {
  return byteLength / (STREAMING_SAMPLE_RATE * STREAMING_CHANNELS * LINEAR16_BYTES_PER_SAMPLE);
}

/** Minimum balance required to open a session, expressed as seconds of audio. */
export const STREAMING_MIN_BALANCE_SECONDS = 30;

/** An upgrade whose socket has not opened by then gives its credit hold back. */
const SESSION_OPEN_DEADLINE_MS = 30_000;
/** How often an open session renews its hold's TTL when no top-up has. */
const SESSION_HOLD_RENEW_MS = 2 * 60_000;

// Inbound audio limits — guard the proxy against a misbehaving or malicious
// client that pushes binary far faster (or larger) than the natural 32 KB/s
// rate of 16 kHz mono linear16. Without these caps the client can grow the
// outbound socket's buffer unbounded until the Fly machine OOMs.
//
// A single audio frame above 1 MB (~32 s of audio) is abnormal for streaming.
export const MAX_AUDIO_MESSAGE_BYTES = 1 * 1024 * 1024;
// Cumulative per-session cap (~52 min of 16 kHz mono linear16), well above any
// real dictation session. Exceeding it closes the socket with 1009.
// Text frames count toward it too.
export const MAX_SESSION_AUDIO_BYTES = 100 * 1024 * 1024;
// Time limits on one live session, both counted from the moment the client
// socket opens. Only client audio is activity: our pings and the client's pongs
// are not. Checked on the 30 s ping, so a session can end up to 30 s late.
export const MAX_SESSION_IDLE_MS = 2 * 60_000;
export const MAX_SESSION_DURATION_MS = 60 * 60_000;
// The close code the native clients already read as "maximum session duration":
// macOS and Windows end the dictation on it instead of reconnecting.
const SESSION_LIMIT_CLOSE_CODE = 4002;
// Text frames carry control messages only (`stop`, `pong`), a few dozen bytes
// each. A longer one is refused with 1009 before it is parsed.
export const MAX_CONTROL_MESSAGE_BYTES = 4 * 1024;
// Bun's own frame limit (`websocket.maxPayloadLength` in index.ts): Bun drops
// the connection instead of buffering a larger frame. Above
// MAX_AUDIO_MESSAGE_BYTES, so a frame a little over that cap still gets the
// error message below.
export const MAX_WS_FRAME_BYTES = 2 * 1024 * 1024;
// If the upstream socket has more than this still buffered, the client is
// outrunning the vendor — drop the chunk instead of queueing more memory.
// A vendor that wraps PCM in base64 JSON measures ~1.33x the raw byte count, so
// it raises this to keep the *audio-equivalent* congestion point the same.
export const MAX_UPSTREAM_BUFFERED_BYTES = 1 * 1024 * 1024;

// ---------------------------------------------------------------------------
// Vendor adapter
// ---------------------------------------------------------------------------

/** Everything a vendor adapter is told about the session it is building for. */
export interface StreamingSession {
  readonly requestId: string;
  /** `language` query param, verbatim. `undefined` / `auto` mean auto-detect. */
  readonly language?: string;
  /** `vocabulary` query param, verbatim (comma/newline separated). */
  readonly vocabulary?: string;
  readonly apiKey: string;
}

/** One decoded upstream frame, normalized. */
export type UpstreamEvent =
  /** The vendor is ready for audio. Emitted at most once; sends `ready`. */
  | { kind: 'ready' }
  /** See the TRANSCRIPT SEMANTICS block at the top of this file. */
  | { kind: 'transcript'; text: string; isFinal: boolean; speechFinal: boolean }
  /**
   * The vendor finished the stream it was asked to finish. Ends the session
   * only when the client already asked to stop — vendors that emit this at
   * every turn boundary must not tear a live session down mid-dictation.
   */
  | { kind: 'complete' }
  /** A vendor-side fault. `terminal` closes the client socket with 1011. */
  | { kind: 'error'; message: string; terminal?: boolean };

export interface StreamingVendor {
  /**
   * The catalog `sttProvider` id. The route path is `/ws/streaming-{id}` — see
   * the note at the top of this file before changing it.
   */
  readonly id: string;
  /** Human label used in log lines and the "<x> API key not configured" error. */
  readonly label: string;
  /** `stt_provider` recorded on the credit deduction. */
  readonly billingProvider: string;
  /** Reads the API key from the environment at session-open time. */
  apiKey(): string;
  buildUpstreamUrl(session: StreamingSession): string;
  /** WebSocket subprotocols for the upstream handshake, if the vendor uses them. */
  upstreamProtocols?(session: StreamingSession): string[] | undefined;
  /**
   * `true` when the vendor accepts audio the moment the socket opens (`ready`
   * goes out on `open`). `false` when it needs a setup handshake first — then
   * `ready` waits for the adapter to emit `{ kind: 'ready' }` and audio that
   * arrives early is buffered rather than dropped.
   */
  readonly readyOnOpen: boolean;
  /** Frames to send as soon as the upstream socket opens (a setup frame). */
  openFrames?(session: StreamingSession): string[];
  /** Wrap one raw PCM chunk in whatever the vendor's socket accepts. */
  encodeAudio(pcm: ArrayBuffer): string | ArrayBuffer;
  /** Upstream `bufferedAmount` ceiling. */
  readonly maxUpstreamBufferedBytes: number;
  /** Decode one upstream frame. Throwing is treated as an unparseable frame. */
  parseUpstream(raw: string): UpstreamEvent[];
  /**
   * Decode the upstream CLOSE frame, for vendors that report a fault by closing
   * rather than by sending an error frame. Runs before the session is settled,
   * so anything it returns still reaches the client. The raw code and reason are
   * logged for EVERY vendor, with or without this hook (`ws_streaming.upstream_close`)
   * — do not echo an upstream reason string to the client.
   */
  parseUpstreamClose?(code: number, reason: string): UpstreamEvent[];
  /**
   * Frames that ask the vendor to flush and finish. Omitted (or empty) means
   * "just close the socket", which is what a vendor with no end-of-stream frame
   * wants. When present, the socket stays open for `stopGraceMs` so the trailing
   * final transcript can still arrive.
   */
  stopFrames?(): string[];
  readonly stopGraceMs?: number;
  /**
   * For a vendor whose post-stop `complete` cannot be told apart from an EARLIER
   * turn's completion that was still in flight when the stop frames went out
   * (Gemini live, #2920). When set, a `complete` after the stop does not close
   * the upstream at once:
   * - one arriving within `inFlightWindowMs` of the stop frames is presumed to
   *   be an earlier turn's, already in flight, and holds the session until
   *   `inFlightHoldMs` after the stop unless a later completion arrives first;
   * - one arriving after that window is presumed to be the stop's answer.
   * The upstream then closes after `quietMs` with no further transcript or
   * completion (each re-arms the wait). Always capped by `stopGraceMs`.
   * Omitted means the first post-stop `complete` closes the upstream
   * immediately (Deepgram).
   */
  readonly stopSettle?: {
    readonly quietMs: number;
    readonly inFlightWindowMs: number;
    readonly inFlightHoldMs: number;
  };
  /**
   * Cost in USD of `seconds` of audio, and of `transcriptChars` characters of
   * committed transcript for a vendor whose bill depends on both.
   *
   * The SAME two inputs are passed at the mid-session credit cutoff and at
   * end-of-session — the cutoff uses the chars committed so far. They have to
   * agree: a cutoff priced on duration alone under-estimates a fast talker (the
   * output half of a token-billed vendor's charge grows with the words, not the
   * seconds) and the session bills past the balance it was cut off at. The
   * cutoff still lags by whatever final has not landed yet, so `endSession`
   * additionally CLAMPS the charge to the balance seen at auth. A vendor that
   * ignores `transcriptChars` (Deepgram is flat per-second) is unaffected by
   * either mechanism.
   */
  costForSeconds(seconds: number, transcriptChars?: number): number;
}

/** `/ws/streaming-{id}` — the one place the route path is derived. */
export function routePathFor(vendor: Pick<StreamingVendor, 'id'>): string {
  return `/ws/streaming-${vendor.id}`;
}

/** Credits needed to open a session with this vendor (30 s of its audio). */
export function minimumCreditsFor(vendor: Pick<StreamingVendor, 'costForSeconds'>): number {
  return creditsForCost(vendor.costForSeconds(STREAMING_MIN_BALANCE_SECONDS));
}

/**
 * A live session holds this much of its vendor's audio at a time (#2008, Ray
 * 2026-10-19): held when it opens, topped up by the same again each time the
 * metered charge reaches the hold, and the session closes when a top-up is
 * refused. A balance below one block is held in full instead, down to the
 * 30 s floor above.
 */
export const STREAMING_HOLD_SECONDS = 5 * 60;

/** Credits in one hold block for this vendor (5 minutes of its audio). */
export function holdCreditsFor(vendor: Pick<StreamingVendor, 'costForSeconds'>): number {
  return creditsForCost(vendor.costForSeconds(STREAMING_HOLD_SECONDS));
}

// ---------------------------------------------------------------------------
// Preflight
// ---------------------------------------------------------------------------

declare module 'hono' {
  interface ContextVariableMap {
    wsAuth: AuthContext;
    wsClientIP: string;
    /** The session's credit hold. Absent when the preflight never took one. */
    wsCreditHold: CreditHold | undefined;
  }
}

/**
 * The upgrade gate, parameterised by the balance a session costs to open.
 *
 * Order matters and is asserted by the Deepgram suite: upgrade header → IP block
 * list → key presence → licence validity → per-key rate limits → credit floor.
 * The IP gate sits ahead of every licence lookup so a blocked address costs no
 * upstream work. (The per-IP rate limit runs before all of this, as route
 * middleware in `index.ts`.)
 */
export function makeStreamingPreflight(
  minimumCredits: () => number,
  holdCredits: () => number = minimumCredits,
) {
  return async function wsStreamingPreflight(c: Context, next: Next) {
    const requestId = generateRequestId();
    const startTime = performance.now();
    // One line per refused upgrade, so a "live dictation will not start" report
    // has a trail in Axiom. Never log the key, the query string or the client IP.
    const logRejected = (reason: string, status: number, details: Record<string, unknown> = {}) =>
      logEvent(requestId, startTime, 'ws_streaming.request_rejected', {
        endpoint: c.req.path,
        reason,
        status,
        ...details,
      });

    const upgradeHeader = c.req.header('Upgrade');
    if (!upgradeHeader || upgradeHeader.toLowerCase() !== 'websocket') {
      logRejected('not_websocket', 426);
      return c.text('Expected WebSocket upgrade', 426);
    }

    // Plain-text 403/401: the upgrade clients read these bodies as text.
    // Per-key rate limits after auth and before the credit hold (#2010): the
    // 10/min upgrade bucket and the key's shared 60/min. A full bucket refuses
    // before either is counted, so one never spends the other's slot.
    const gate = await openRequestGate(c, { endpoint: c.req.path, buckets: ['ws_upgrade', 'key'], plainText: true });
    if (!gate.ok) {
      logRejected(gate.reason, gate.response.status);
      return gate.response;
    }

    // The session's charge records `language`, so a value outside the known
    // shape is refused before the key is checked, a credit is held or the
    // vendor socket opens (lib/request-labels.ts). Only `language`: no live
    // client sends `mode`, and a live charge does not carry it.
    const language = rawQuery(c.req.url, 'language');
    const languageCheck = checkLanguageParam(language);
    if (!languageCheck.ok) {
      logRejected('invalid_language', 400, { length: language?.length });
      return c.text(languageCheck.message, 400);
    }

    const { licenseKey, accountKeySource } = readRequestAccountKey(c);

    if (!licenseKey) {
      logRejected('missing_account_key', 401);
      return c.text('Missing account_key', 401);
    }

    const admission = await gate.admitKey(licenseKey);
    if (!admission.ok) {
      if (admission.reason === 'auth_failed') {
        logEvent(requestId, startTime, 'ws_streaming.auth_rejected', {
          endpoint: c.req.path,
          status: admission.authStatus,
          accountKeySource,
          ...authDiagnosticsForLog(admission.authDiagnostics),
        });
      } else {
        logRejected(admission.reason, admission.response.status);
      }
      return admission.response;
    }
    logEvent(requestId, startTime, 'ws_streaming.auth_done', {
      endpoint: c.req.path,
      accountKeySource,
      ...authDiagnosticsForLog(admission.authDiagnostics),
    });

    const requiredCredits = minimumCredits();
    // A floor check only: the session's real hold is `reserveSessionHold` below.
    const creditCheck = await validateCredits(admission.auth, requiredCredits, { hold: false });
    if (!creditCheck.ok) {
      logRejected('insufficient_credits', creditCheck.response.status, {
        // The rounded balance validateCredits compared.
        credits: roundToTenth(admission.auth.credits),
        minimumCredits: requiredCredits,
      });
      return creditCheck.response;
    }

    // Hold the session's first block before the upgrade, so concurrent sessions
    // (and dictations) on one key share the balance instead of each seeing all
    // of it. Anything from the 30 s floor up to one block is accepted.
    const reserve = () => reserveSessionHold(
      admission.auth,
      requiredCredits,
      Math.max(requiredCredits, holdCredits()),
    );
    let { hold, outcome } = await reserve();
    if (outcome.kind === 'refused') {
      const fresh = await refreshRefusedCredits(admission.auth, requiredCredits);
      if (fresh) {
        await hold.release();
        if (!fresh.ok) return fresh.response;
        ({ hold, outcome } = await reserve());
      }
    }
    if (outcome.kind === 'refused') {
      void hold.release();
      const available = roundToTenth(outcome.availableCredits);
      logRejected('insufficient_credits', 402, {
        credits: available,
        minimumCredits: requiredCredits,
        heldElsewhere: true,
      });
      return insufficientCreditsResponse(outcome.availableCredits, requiredCredits);
    }

    c.set('wsAuth', admission.auth);
    c.set('wsClientIP', gate.clientIP);
    c.set('wsCreditHold', hold);

    try {
      return await next();
    } catch (error) {
      void hold.release();
      throw error;
    }
  };
}

// ---------------------------------------------------------------------------
// Socket lifecycle
// ---------------------------------------------------------------------------

// The failure lines log only structural fields, never an error's or an event's
// free text: a parse error quotes the frame (the user's transcript, #1069), and
// Bun's socket ErrorEvent message quotes the upstream URL, which carries
// Gemini's `?key=`. `name` is caller-settable, so it is bounded too.
function errorName(error: unknown): string {
  return error instanceof Error ? error.name.slice(0, 64) : typeof error;
}

// Every live session past its API-key check registers its shutdown handler in
// `lib/background-work.ts`, which the graceful shutdown ends on SIGTERM: Bun
// runs no socket `close` handler on `process.exit`, and `endSession` is the
// only place a live session is billed (#1235). An entry removes itself in
// `endSession`. Once the shutdown has begun (`liveSessionsClosed`), a session
// that would open is refused with 1012 before it can meter.

function decodeUpstreamFrame(raw: unknown): string {
  // `event.data` is typed `any` by the WebSocket lib and a vendor can deliver a
  // frame as a string or as binary. Coerce explicitly rather than asserting.
  if (typeof raw === 'string') return raw;
  if (raw instanceof ArrayBuffer || ArrayBuffer.isView(raw)) return new TextDecoder().decode(raw);
  return String(raw);
}

/**
 * The clock and timers a session's keepalive ping, hold renewal and open
 * deadline run on. Tests inject fakes so those timers can be fired without
 * waiting 30 s or 2 min; the routes pass nothing and get the real ones.
 */
export interface StreamingTimers {
  now: () => number;
  setInterval: (fn: () => void, ms: number) => ReturnType<typeof setInterval>;
  clearInterval: (handle: ReturnType<typeof setInterval>) => void;
  setTimeout: (fn: () => void, ms: number) => ReturnType<typeof setTimeout>;
  clearTimeout: (handle: ReturnType<typeof setTimeout>) => void;
}

const REAL_TIMERS: StreamingTimers = {
  now: () => Date.now(),
  setInterval: (fn, ms) => setInterval(fn, ms),
  clearInterval: (handle) => clearInterval(handle),
  setTimeout: (fn, ms) => setTimeout(fn, ms),
  clearTimeout: (handle) => clearTimeout(handle),
};

/** Every 30 s, well inside Fly.io's 60 s idle timeout. */
const STREAMING_PING_INTERVAL_MS = 30_000;

/**
 * Build the hono WebSocket event handlers for one session.
 *
 * Exported per vendor (see `ws-streaming-deepgram.ts`) so the socket lifecycle —
 * audio caps, upstream backpressure, the mid-session credit cutoff,
 * end-of-session billing — is unit-testable without standing up a real
 * WebSocket upgrade.
 */
export function createStreamingEventsFor(
  vendor: StreamingVendor,
  c: Context,
  timers: Partial<StreamingTimers> = {},
) {
  const clock: StreamingTimers = { ...REAL_TIMERS, ...timers };
  const requestId = generateRequestId();
  const startTime = performance.now();
  const auth = c.get('wsAuth');
  const language = rawQuery(c.req.url, 'language');
  const vocabulary = rawQuery(c.req.url, 'vocabulary');
  const apiKey = vendor.apiKey();
  const endpoint = routePathFor(vendor);
  // Which app and build opened the session. Log labels only (lib/client-info.ts).
  const clientInfo = readClientInfo(c);

  const session: StreamingSession = { requestId, language, vocabulary, apiKey };

  // The credits this session holds (#2008). `undefined` for a context the
  // preflight never saw; `degraded` when Redis failed. Either way the session
  // runs on the pre-hold rules: cut off and clamped at the balance seen at auth.
  const hold = c.get('wsCreditHold');
  const holdBlockCredits = holdCreditsFor(vendor);
  let topUpPending = false;
  let lastHoldRenewAt = clock.now();
  // Nothing releases a hold whose upgrade never opened a socket; this does,
  // well before its TTL would.
  let openDeadline: ReturnType<typeof setTimeout> | null = hold
    ? clock.setTimeout(() => {
      openDeadline = null;
      if (!clientSocket && !sessionEnded) void hold.release();
    }, SESSION_OPEN_DEADLINE_MS)
    : null;
  (openDeadline as { unref?: () => void } | null)?.unref?.();

  function holdEnforced(): boolean {
    return hold !== undefined && !hold.degraded && !hold.released;
  }

  let totalDurationSeconds = 0;
  let bytesReceived = 0;
  let transcriptChars = 0;
  let upstreamWs: WebSocket | null = null;
  /**
   * `true` once the vendor accepted the upstream WebSocket handshake (its `open`
   * event fired) or any audio was forwarded to it. Only such a session pays the
   * 0.1-credit minimum (#1191): a
   * missing API key or a refused handshake never reached the vendor, cannot
   * have forwarded audio, and bills 0.
   */
  let upstreamReached = false;
  let sessionEnded = false;
  /** Set once the session is registered for shutdown; run by `endSession`. */
  let unregisterLiveSession: (() => void) | null = null;
  let clientSocket: WSContext | null = null;
  let pingInterval: ReturnType<typeof setInterval> | null = null;
  // `true` once the vendor will accept audio. A vendor with a setup handshake
  // holds audio in `pendingAudio` until then.
  let upstreamAcceptsAudio = vendor.readyOnOpen;
  let readySent = false;
  let stopRequested = false;
  /**
   * The client asked to stop before the vendor would accept audio, so the
   * end-of-audio marker is held back until the queued audio has gone out.
   */
  let stopDeferred = false;
  let stopTimer: ReturnType<typeof setTimeout> | null = null;
  /** `clock.now()` when the stop frames went out; `stopSettle`'s windows count from it. */
  let stopSentAt = 0;
  /** A `complete` arrived after the stop; from then on `settleTimer` decides the close. */
  let stopCompletionSeen = false;
  /** A post-stop `complete` arrived too late to have been in flight: the stop's answer. */
  let stopAnswerSeen = false;
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  /** Set when the client must close with something other than 1000: a terminal upstream fault (1011) or a time limit. */
  let clientClose: { code: number; reason: string } | null = null;
  let openedAt = 0;
  let lastAudioAt = 0;
  /** A time limit ended the session; audio that still arrives is not forwarded. */
  let timeLimitReached = false;
  /**
   * The upstream socket errored before the vendor accepted the handshake. Its
   * bare error frame is held for the `close` that always follows, whose mapping
   * carries the vendor's own reason; sent from there only if that mapping
   * reports no error itself, so the client is told once (#1410).
   */
  let handshakeErrorPending = false;
  const pendingAudio: ArrayBuffer[] = [];
  let pendingAudioBytes = 0;

  const upstreamUrl = vendor.buildUpstreamUrl(session);
  const protocols = vendor.upstreamProtocols?.(session);

  function log(event: string, details: Record<string, unknown> = {}): void {
    console.log(`ws_streaming.${event}`, {
      provider: vendor.id,
      requestId,
      endpoint,
      ...details,
    });
  }

  /**
   * `session_start` and `session_end`: one JSON line each, carrying the client
   * platform and version. The object `log` prints spreads over several lines,
   * which the log shipper stores as separate records, so a count of sessions by
   * client version needs these two on a single line.
   */
  function logSession(event: 'session_start' | 'session_end', details: Record<string, unknown>): void {
    logEvent(requestId, startTime, `ws_streaming.${event}`, {
      provider: vendor.id,
      endpoint,
      ...clientInfo,
      ...details,
    });
  }

  /**
   * `notifyClient: false` is the shutdown path. It skips `session_complete`:
   * every native client reads that frame as the end of the session even before
   * the user asked to stop, so it would finish the dictation instead of
   * reconnecting on the 1012 close that follows.
   */
  async function endSession(options: { notifyClient?: boolean } = {}): Promise<void> {
    if (sessionEnded) return;
    sessionEnded = true;
    unregisterLiveSession?.();
    if (openDeadline) {
      clock.clearTimeout(openDeadline);
      openDeadline = null;
    }

    if (pingInterval) {
      clock.clearInterval(pingInterval);
      pingInterval = null;
    }
    if (stopTimer) {
      clearTimeout(stopTimer);
      stopTimer = null;
    }
    if (settleTimer) {
      clock.clearTimeout(settleTimer);
      settleTimer = null;
    }

    // The metered charge, then the clamp. `enforceCreditCutoff` ends a session
    // the moment the running charge reaches what it holds, but it can only see
    // the finals that have landed — a trailing final delivered during the stop
    // grace can still push the metered figure past the hold. Bill what the hold
    // can cover (grown to the metered charge if the balance still has room) and
    // write off the rest as a `credits_shortfall`, so a session can never
    // deduct credits another request holds. Without an enforced hold, the
    // clamp is the balance seen at auth, as before #2008. (Deepgram is flat
    // per-second and reaches this with metered == cutoff, so the clamp is inert
    // there.)
    const meteredCostUsd = vendor.costForSeconds(totalDurationSeconds, transcriptChars);
    let costUsd: number;
    let creditsUsed: number;
    let clampField: Record<string, unknown> = {};
    if (holdEnforced()) {
      const meteredCredits = upstreamReached ? creditsForCost(meteredCostUsd) : 0;
      creditsUsed = meteredCredits > 0 ? await hold!.cover(meteredCredits) : 0;
      costUsd = creditsUsed < meteredCredits ? usdForCredits(creditsUsed) : meteredCostUsd;
      if (creditsUsed < meteredCredits) {
        clampField = { meteredCostUsd, clampedToHeldCredits: hold!.heldCredits };
        logCreditsShortfall({
          reason: 'session_above_hold',
          endpoint,
          creditsUsed: meteredCredits,
          creditsCharged: creditsUsed,
          heldCredits: hold!.heldCredits,
        });
      }
    } else {
      const reservedCostUsd = usdForCredits(auth.credits);
      costUsd = Math.min(meteredCostUsd, reservedCostUsd);
      // The minimum is for a session that reached the vendor, even one that then
      // sent no audio (#1191, Ray 2026-10-07). One that never did bills nothing,
      // so no deduction is posted and the client is told `credits_used: 0`.
      creditsUsed = upstreamReached ? creditsForCost(costUsd) : 0;
      if (meteredCostUsd > costUsd) {
        clampField = { meteredCostUsd, clampedToReservedCredits: auth.credits };
        if (upstreamReached) {
          logCreditsShortfall({
            reason: 'session_above_balance',
            endpoint,
            creditsUsed: creditsForCost(meteredCostUsd),
            creditsCharged: creditsUsed,
          });
        }
      }
    }

    if (clientSocket && options.notifyClient !== false) {
      sendToClient(clientSocket, {
        type: 'session_complete',
        duration_seconds: totalDurationSeconds,
        credits_used: creditsUsed,
      });
    }

    logSession('session_end', {
      durationSeconds: totalDurationSeconds,
      transcriptChars,
      costUsd,
      creditsUsed,
      // Only present when the clamp actually bit, so its absence is the normal
      // case and "how often do we eat the difference?" is one Axiom query.
      ...clampField,
      // Present only on the unbilled case, the same way, so "how many sessions
      // never reached the vendor?" is one query.
      ...(upstreamReached ? {} : { upstreamReached: false }),
    });

    if (creditsUsed > 0) {
      // The deduction takes the hold over and releases it after the charge.
      deductCredits(
        auth,
        costUsd,
        {
          audio_duration_seconds: totalDurationSeconds,
          transcription_cost_usd: costUsd,
          language: language || 'auto',
          endpoint,
          stt_provider: vendor.billingProvider,
        },
        {
          requestId,
          exactCredits: creditsUsed,
          // `hold.cover` above already settled it against the session's hold.
          coveredByHold: holdEnforced(),
          onFailure: logDeductionFailure(requestId, startTime, endpoint),
        }
      ).recorded.catch(console.error);
    } else {
      void hold?.release();
    }
  }

  function closeUpstream(reason: string = 'Client disconnected'): void {
    // readyState 0 = CONNECTING, 1 = OPEN — close both so a client that
    // disconnects mid-handshake doesn't leave the upstream socket open until
    // the vendor's idle timeout. close() during CONNECTING aborts the handshake
    // once it completes; CLOSING/CLOSED need no action.
    if (upstreamWs && upstreamWs.readyState <= WebSocket.OPEN) {
      upstreamWs.close(1000, reason);
    }
  }

  /**
   * The machine is shutting down (`endLiveSessions`): bill the session and log
   * `session_end` now, close the vendor socket, and close the client with 1012
   * (Service Restart) so the native clients reconnect to another machine. It
   * does not wait for a vendor's trailing final.
   */
  async function shutdownSession(): Promise<void> {
    const ended = endSession({ notifyClient: false });
    // Client first, so the upstream close handler finds it already closed and
    // cannot overwrite the 1012 with its own 1000.
    if (clientSocket && clientSocket.readyState === 1) {
      clientSocket.close(1012, 'Service restart');
    }
    closeUpstream('Server shutting down');
    await ended;
  }

  /** Forward one already-vetted PCM chunk and meter it. */
  function forwardAudio(data: ArrayBuffer): void {
    if (!upstreamWs) return;
    upstreamWs.send(vendor.encodeAudio(data) as string & ArrayBuffer);
    // Audio only goes out on an OPEN socket, so this is already true via the
    // `open` listener; set it here too so metered audio can never bill 0.
    upstreamReached = true;
    totalDurationSeconds += durationSecondsForLinear16AudioBytes(data.byteLength);
  }

  /**
   * End the session once the running cost reaches the balance seen at auth, so a
   * low-balance user can't stream indefinitely on end-of-session billing.
   *
   * Priced with the transcript committed SO FAR, not on duration alone: for a
   * token-billed vendor the output half of the bill tracks the words, so a
   * duration-only cutoff lets a fast talker run well past their balance and then
   * be charged for it. `endSession` clamps whatever the remaining lag is —
   * see `costForSeconds`.
   */
  function enforceCreditCutoff(): boolean {
    const creditsUsed = creditsForCost(vendor.costForSeconds(totalDurationSeconds, transcriptChars));
    if (!holdEnforced()) {
      if (creditsUsed < auth.credits) return false;
      cutOff(creditsUsed);
      return true;
    }
    if (creditsUsed < hold!.heldCredits) return false;
    // The running charge reached the hold: ask for the next block. Audio keeps
    // flowing for the one Redis round trip it takes; a refusal closes the
    // session, and whatever metered past the hold meanwhile is the shortfall
    // `endSession` writes off.
    if (!topUpPending) requestTopUp(creditsUsed);
    return false;
  }

  function cutOff(creditsUsed: number, details: Record<string, unknown> = {}): void {
    if (clientSocket) {
      sendToClient(clientSocket, { type: 'error', message: 'Credit balance exhausted' });
    }
    log('credit_cutoff', { durationSeconds: totalDurationSeconds, transcriptChars, creditsUsed, ...details });
    closeUpstream('Credits exhausted');
  }

  function requestTopUp(creditsUsed: number): void {
    if (!hold) return;
    topUpPending = true;
    const before = hold.heldCredits;
    // At least enough to cover what is already metered plus a tenth; at most
    // one more block on top of the current hold.
    const pendingHold = hold;
    void (async () => {
      const outcome = await pendingHold.reserve(roundToTenth(creditsUsed + 0.1), before + holdBlockCredits);
      topUpPending = false;
      if (sessionEnded) return;
      lastHoldRenewAt = clock.now();
      if (outcome.kind === 'granted') {
        log('credit_topup', { heldCredits: pendingHold.heldCredits, previousHeldCredits: before });
        // The audio that arrived during the round trip may already be past the new total.
        enforceCreditCutoff();
        return;
      }
      if (outcome.kind === 'refused') {
        const meteredNow = creditsForCost(vendor.costForSeconds(totalDurationSeconds, transcriptChars));
        cutOff(meteredNow, { reason: 'topup_refused', heldCredits: pendingHold.heldCredits });
        return;
      }
      // Redis failed mid-session: fail open onto the balance seen at auth.
      enforceCreditCutoff();
    })();
  }


  function flushPendingAudio(): void {
    const queued = pendingAudio.splice(0, pendingAudio.length);
    pendingAudioBytes = 0;
    if (queued.length === 0) return;
    for (const chunk of queued) {
      if (!upstreamWs || upstreamWs.readyState !== WebSocket.OPEN) break;
      forwardAudio(chunk);
    }
    enforceCreditCutoff();
  }

  /** Arm the backstop that ends the session when the vendor never finishes. */
  function armStopGrace(restart: boolean = false): void {
    if (stopTimer) {
      if (!restart) return;
      clearTimeout(stopTimer);
    }
    stopTimer = setTimeout(() => {
      log('stop_grace_expired');
      closeUpstream('Client requested stop');
    }, vendor.stopGraceMs ?? 5000);
  }

  /**
   * (Re)arm the post-stop settle wait — see `StreamingVendor.stopSettle`. Runs
   * on the first post-stop `complete` and on every transcript or completion
   * after it, so a turn that closed while the stop was in flight cannot end the
   * session ahead of the stop's own final (#2920). The grace backstop stays
   * armed underneath, so a vendor that keeps talking still closes at
   * `stopGraceMs`.
   */
  function armStopSettle(settle: NonNullable<StreamingVendor['stopSettle']>): void {
    if (sessionEnded) return;
    if (settleTimer) clock.clearTimeout(settleTimer);
    // Until the stop's answer is seen, only an in-flight earlier turn has
    // completed, so hold for the answer; after it, only the quiet window.
    const untilHold = stopAnswerSeen ? 0 : stopSentAt + settle.inFlightHoldMs - clock.now();
    settleTimer = clock.setTimeout(() => {
      settleTimer = null;
      log('stop_settled', { answerSeen: stopAnswerSeen });
      closeUpstream('Session ended');
    }, Math.max(settle.quietMs, untilHold));
  }

  /** Send the vendor's end-of-audio frames and wait out the grace period. */
  function sendStopFrames(frames: string[]): void {
    stopDeferred = false;
    stopRequested = true;
    stopSentAt = clock.now();
    if (upstreamWs && upstreamWs.readyState === WebSocket.OPEN) {
      for (const frame of frames) upstreamWs.send(frame);
    }
    // Restart the clock: the grace window exists to catch the trailing final,
    // which cannot arrive before the marker that asks for it.
    armStopGrace(true);
  }

  /**
   * The client asked to stop.
   *
   * WIRE ORDER IS LOAD-BEARING. The end-of-audio marker must reach the vendor
   * AFTER the audio it terminates. A push-to-talk shorter than the vendor's
   * setup handshake gets here with audio still in `pendingAudio` and the vendor
   * not yet accepting it, and sending the marker now produces
   * `setup → AUDIO_STREAM_END → audio → audio`: the vendor transcribes nothing,
   * the user gets an empty result, and the forwarded seconds are still billed.
   * So defer, and let the `ready` handler send it once the queue has drained.
   * The grace backstop is armed either way, so a `setupComplete` that never
   * arrives still settles the session instead of hanging.
   */
  function requestStop(): void {
    if (stopRequested || stopDeferred) return;

    const frames = vendor.stopFrames?.() ?? [];
    if (frames.length === 0) {
      // No end-of-stream frame: closing IS the stop, and it needs no ordering.
      stopRequested = true;
      closeUpstream('Client requested stop');
      return;
    }

    if (!upstreamAcceptsAudio) {
      stopDeferred = true;
      log('stop_deferred', { pendingAudioBytes });
      armStopGrace();
      return;
    }

    sendStopFrames(frames);
  }

  /**
   * End a session that is past a time limit the way a client `stop` does, so a
   * trailing final is still delivered and the close is billed once. No `error`
   * frame: the clients answer one by discarding the transcript or reconnecting.
   */
  function enforceTimeLimits(): void {
    if (timeLimitReached || stopRequested || stopDeferred) return;
    const now = clock.now();
    const tooLong = now - openedAt >= MAX_SESSION_DURATION_MS;
    if (!tooLong && now - lastAudioAt < MAX_SESSION_IDLE_MS) return;
    timeLimitReached = true;
    clientClose = {
      code: SESSION_LIMIT_CLOSE_CODE,
      reason: tooLong ? 'Maximum session duration reached' : 'No audio received',
    };
    log('time_limit', { limit: tooLong ? 'duration' : 'idle', durationSeconds: totalDurationSeconds });
    requestStop();
  }

  function handleUpstreamEvent(event: UpstreamEvent, ws: WSContext): void {
    switch (event.kind) {
      case 'ready': {
        upstreamAcceptsAudio = true;
        if (!readySent && ws.readyState === 1) {
          readySent = true;
          sendToClient(ws, { type: 'ready', sessionId: requestId });
          log('ready');
        }
        flushPendingAudio();
        // A stop that beat the handshake: the queue has drained, so the marker
        // can go out now, behind the audio it terminates.
        if (stopDeferred) sendStopFrames(vendor.stopFrames?.() ?? []);
        return;
      }
      case 'transcript': {
        if (event.text || event.isFinal) {
          if (event.isFinal) transcriptChars += event.text.length;
          sendToClient(ws, {
            type: 'transcript',
            text: event.text,
            is_final: event.isFinal,
            speech_final: event.speechFinal,
          });
        }
        // The stop's own final may still be behind this one: keep waiting.
        if (stopCompletionSeen && vendor.stopSettle) armStopSettle(vendor.stopSettle);
        return;
      }
      case 'complete': {
        // Only terminal once the client asked to stop: vendors that emit this at
        // every turn boundary would otherwise cut a live dictation short.
        if (!stopRequested) return;
        if (!vendor.stopSettle) {
          closeUpstream('Session ended');
          return;
        }
        // A completion after the stop is not necessarily the stop's answer: an
        // earlier turn's closing frame can still have been in flight when the
        // stop frames went out (#2920). Settle instead of closing outright.
        stopCompletionSeen = true;
        if (clock.now() - stopSentAt >= vendor.stopSettle.inFlightWindowMs) stopAnswerSeen = true;
        armStopSettle(vendor.stopSettle);
        return;
      }
      case 'error': {
        // The message goes to the client (macOS classifies on its text), never
        // to the log: a vendor's error text can quote what it rejected (#2163).
        log('upstream_error', { messageLength: event.message.length, terminal: event.terminal === true });
        sendToClient(ws, { type: 'error', message: event.message });
        if (event.terminal) {
          // 1011 so .NET's `IStreamingProviderStrategy.IsTerminalCloseCode`
          // treats the close as terminal and does not reconnect into the same
          // fault. The client socket is closed by the upstream-close handler
          // AFTER `session_complete`, so the user is still told what they were
          // billed. (macOS has no close-code policy at all — it classifies on
          // the message text, which is why these messages carry the wording
          // `StreamingProviderErrorPolicy.terminalMarkers` recognises.)
          clientClose = { code: 1011, reason: 'Upstream error' };
          closeUpstream('Upstream rejected the session');
        }
        return;
      }
    }
  }

  /**
   * Count one inbound frame, text or binary, toward the session total. Past
   * the cap it closes the client with 1009 and returns true.
   */
  function exceedsSessionBytes(frameBytes: number): boolean {
    bytesReceived += frameBytes;
    if (bytesReceived <= MAX_SESSION_AUDIO_BYTES) return false;
    if (clientSocket) {
      sendToClient(clientSocket, { type: 'error', message: 'Audio stream too large' });
      clientSocket.close(1009, 'Message too big');
    }
    return true;
  }

  return {
    onOpen: (_evt: Event, ws: WSContext) => {
      clientSocket = ws;
      openedAt = lastAudioAt = clock.now();
      if (openDeadline) {
        clock.clearTimeout(openDeadline);
        openDeadline = null;
      }

      if (!apiKey) {
        // Never log the key or its length; the event name is the whole signal.
        log('config_missing_api_key');
        sendToClient(ws, { type: 'error', message: `${vendor.label} API key not configured` });
        ws.close(1011, 'Configuration error');
        return;
      }

      if (liveSessionsClosed()) {
        // Opened after shutdown began, so it would miss the snapshot and be
        // dropped unbilled by the exit. Refuse it before any upstream socket or
        // metering exists; 1012 sends the client to another machine. Nothing
        // was metered, so there is nothing to bill and no later `endSession`.
        sessionEnded = true;
        void hold?.release();
        log('refused_shutting_down');
        ws.close(1012, 'Service restart');
        return;
      }

      logSession('session_start', { language: language || 'auto', hasVocabulary: Boolean(vocabulary) });
      // A failed shutdown is logged here and still rejects, so it is not counted as ended.
      unregisterLiveSession = registerLiveSession(() => shutdownSession().catch((error: unknown) => {
        console.error('ws_streaming.shutdown_session_failed', { errorName: errorName(error) });
        throw error;
      }));

      upstreamWs = protocols === undefined
        ? new WebSocket(upstreamUrl)
        : new WebSocket(upstreamUrl, protocols);

      upstreamWs.addEventListener('open', () => {
        // The vendor accepted the handshake, so this session is billable from
        // here on, client still connected or not.
        upstreamReached = true;
        // If the client already disconnected while we were still handshaking,
        // tear down the upstream socket instead of leaving it orphaned.
        if (ws.readyState !== 1) {
          closeUpstream();
          return;
        }
        for (const frame of vendor.openFrames?.(session) ?? []) {
          upstreamWs?.send(frame);
        }
        if (vendor.readyOnOpen) {
          handleUpstreamEvent({ kind: 'ready' }, ws);
        }
      });

      upstreamWs.addEventListener('message', (event) => {
        // A frame carries the user's transcript, so neither failure below logs
        // it — nor a parse error's message, which quotes the input (#1069).
        let text = '';
        let decodedEvents: UpstreamEvent[];
        try {
          text = decodeUpstreamFrame((event as MessageEvent).data);
          // Validate the parsed shape instead of asserting it — an unexpected
          // frame is ignored, not trusted.
          decodedEvents = vendor.parseUpstream(text);
        } catch (error) {
          log('upstream_parse_failed', { errorName: errorName(error), frameLength: text.length });
          return;
        }
        try {
          for (const decoded of decodedEvents) {
            handleUpstreamEvent(decoded, ws);
          }
        } catch (error) {
          // Our own fault on a valid frame, not the vendor's.
          log('upstream_event_failed', { errorName: errorName(error) });
        }
      });

      upstreamWs.addEventListener('error', (event) => {
        // No `message`: under Bun it quotes the upstream URL, key and all.
        const cause = (event as { error?: unknown } | undefined)?.error;
        log('upstream_socket_error', {
          eventType: typeof event?.type === 'string' ? event.type.slice(0, 32) : null,
          errorName: cause === undefined ? null : errorName(cause),
        });
        if (!upstreamReached) {
          handshakeErrorPending = true;
          return;
        }
        sendToClient(ws, { type: 'error', message: 'Transcription service error' });
      });

      upstreamWs.addEventListener('close', async (event) => {
        const { code, reason } = (event ?? {}) as { code?: number; reason?: string };
        // Logged for every vendor, hook or no hook: the close code is how an
        // upstream fault is diagnosed after the fact. The reason is vendor
        // text, so only its length is logged (#2163).
        log('upstream_close', { code: code ?? null, reasonLength: reason ? reason.length : 0 });
        let closeReportedError = false;
        if (vendor.parseUpstreamClose) {
          for (const decoded of vendor.parseUpstreamClose(code ?? 1000, reason ?? '')) {
            if (decoded.kind === 'error') closeReportedError = true;
            handleUpstreamEvent(decoded, ws);
          }
        }
        if (handshakeErrorPending && !closeReportedError) {
          sendToClient(ws, { type: 'error', message: 'Transcription service error' });
        }
        await endSession();
        if (ws.readyState === 1) {
          ws.close(clientClose?.code ?? 1000, clientClose?.reason ?? 'Session ended');
        }
      });

      // Send ping every 30s to prevent Fly.io's 60s idle timeout from killing the connection
      pingInterval = clock.setInterval(() => {
        if (clientSocket && clientSocket.readyState === 1) {
          clientSocket.send(JSON.stringify({ type: 'ping' }));
        }
        // A session that meters slowly (paused audio) tops up rarely; keep its
        // hold from expiring under it.
        if (holdEnforced() && !topUpPending && clock.now() - lastHoldRenewAt >= SESSION_HOLD_RENEW_MS) {
          lastHoldRenewAt = clock.now();
          void hold!.renew();
        }
        enforceTimeLimits();
      }, STREAMING_PING_INTERVAL_MS);
    },
    onMessage: (event: MessageEvent<WSMessageReceive>) => {
      const data = event.data;
      if (data instanceof ArrayBuffer) {
        // Count every inbound frame toward the session total first — even ones
        // we drop or reject below — so a flood of them still trips the
        // cumulative cap and closes the socket instead of looping forever.
        if (exceedsSessionBytes(data.byteLength)) return;

        // Audio needs an OPEN upstream socket: `send()` on a CONNECTING one
        // throws, and there is nothing useful to do with the chunk yet.
        if (!upstreamWs || upstreamWs.readyState !== WebSocket.OPEN || timeLimitReached) {
          return;
        }
        if (data.byteLength > 0) lastAudioAt = clock.now();

        // Reject an abnormally large single frame outright — never forward it.
        if (data.byteLength > MAX_AUDIO_MESSAGE_BYTES) {
          if (clientSocket) {
            sendToClient(clientSocket, { type: 'error', message: 'Audio chunk too large' });
          }
          return;
        }

        // The vendor's setup handshake has not completed yet. Hold the chunk
        // rather than dropping it — the socket is open, so the client has no
        // way to know it is too early — but bound the queue the same way a
        // forwarded frame is bounded.
        if (!upstreamAcceptsAudio) {
          if (pendingAudioBytes + data.byteLength > MAX_AUDIO_MESSAGE_BYTES) {
            if (clientSocket) {
              sendToClient(clientSocket, { type: 'error', message: 'Transcription service busy, audio dropped' });
            }
            return;
          }
          pendingAudio.push(data);
          pendingAudioBytes += data.byteLength;
          return;
        }

        // Backpressure: if the upstream socket is already congested, drop this
        // chunk instead of queueing more memory into the outbound buffer.
        if (upstreamWs.bufferedAmount > vendor.maxUpstreamBufferedBytes) {
          if (clientSocket) {
            sendToClient(clientSocket, { type: 'error', message: 'Transcription service busy, audio dropped' });
          }
          return;
        }

        forwardAudio(data);
        enforceCreditCutoff();
        return;
      }

      if (typeof data === 'string') {
        const frameBytes = Buffer.byteLength(data);
        if (exceedsSessionBytes(frameBytes)) return;
        if (frameBytes > MAX_CONTROL_MESSAGE_BYTES) {
          if (clientSocket) {
            sendToClient(clientSocket, { type: 'error', message: 'Control message too large' });
            clientSocket.close(1009, 'Message too big');
          }
          return;
        }
        try {
          // Client-controlled frame: read `type` through a guard rather than
          // asserting a shape onto it.
          const msg: unknown = JSON.parse(data);
          const msgType = isRecord(msg) ? msg.type : undefined;
          if (msgType === 'stop') {
            // A vendor with an end-of-stream frame keeps the socket open for
            // `stopGraceMs` so the trailing final transcript can still arrive,
            // with a hard backstop because these vendors do not close by
            // themselves once the stream ends. Ordering and the deferral live in
            // `requestStop`.
            requestStop();
            return;
          }
          if (msgType === 'pong') {
            // Client pong response — ignore
            return;
          }
        } catch {
          // ignore non-JSON text messages
        }
      }
    },
    onClose: async () => {
      await endSession();
      closeUpstream();
    },
    onError: async () => {
      if (clientSocket) {
        sendToClient(clientSocket, { type: 'error', message: 'WebSocket error' });
      }
      await endSession();
      closeUpstream();
    },
  };
}
