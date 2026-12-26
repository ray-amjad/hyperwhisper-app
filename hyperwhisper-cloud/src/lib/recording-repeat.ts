// REPEATED CHARGES FOR ONE RECORDING — COUNT ONLY
//
// When a reply is lost, the app sends the same recording again and the second
// send is charged too. The app gives each recording one random ID and sends it
// on every send of that recording. This module counts, per charge, how often
// the same work was charged before, and writes one log line about it.
//
// It only counts. No charge, hold, balance check, response or price reads
// anything here, and nothing here can fail or delay a request: the work starts
// after the charge has landed, and every failure ends in "not counted".
//
// What is stored: one Upstash key per charged piece of work, holding a number,
// for 7 days from the first charge. The key name is a one-way code (`repeatCode`);
// neither the recording ID nor anything it is made with is stored or logged.

import { createHash, createHmac } from 'node:crypto';
import { Redis } from '@upstash/redis';
import type { Context } from 'hono';
import { backgroundWork } from './background-work';
import type { ClientInfo } from './client-info';
import { internalSecret } from './internal-secret';
import { toRedactedLogLine } from './log-redaction';
import { logEvent } from './logging';
import { createRedisGetter, RedisNotConfiguredError } from './redis-client';

export const RECORDING_ID_HEADER = 'X-HyperWhisper-Recording-Id';

/** A repeat within this long of the first charge counts as one. Never extended. */
export const REPEAT_WINDOW_SECONDS = 7 * 24 * 60 * 60;

/** Repeats 1 to 8 would be free under the charge-once proposal; later ones would not. */
export const MAX_FREE_REPEATS = 8;

export type RepeatOperation = 'transcribe' | 'post_process';

const UUID_V4 = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

/**
 * The recording ID, when this request can be counted: a lower-case UUID v4, and
 * a secret to make the code with. Anything else is `undefined`, never an error.
 */
export function readRecordingId(c: Context): string | undefined {
  const id = c.req.header(RECORDING_ID_HEADER);
  return id !== undefined && UUID_V4.test(id) && internalSecret() ? id : undefined;
}

// ============================================================================
// THE AUDIO'S HASH
// ============================================================================

/** Bytes hashed per event-loop turn: well under a millisecond of work. */
const HASH_SLICE_BYTES = 256 * 1024;

export interface AudioHash {
  /**
   * Let go of the audio. Returns its SHA-256, or `null` when it was not ready:
   * the audio is never kept alive to finish. Call it once no provider will read
   * the audio again.
   */
  stop(): string | null;
}

/**
 * Hash the audio in slices while the provider works on it, so neither the
 * response nor another request waits for a 128 MB file. The first slice runs in
 * a later turn, after the provider request has been sent.
 */
export function startAudioHash(audioBuffer: ArrayBuffer): AudioHash {
  let audio: ArrayBuffer | null = audioBuffer;
  let digest: string | null = null;
  const size = audioBuffer.byteLength;
  const hash = createHash('sha256');
  let offset = 0;

  const step = () => {
    if (!audio) return;
    try {
      const length = Math.min(HASH_SLICE_BYTES, size - offset);
      hash.update(new Uint8Array(audio, offset, length));
      offset += length;
      if (offset < size) {
        setImmediate(step);
        return;
      }
      digest = hash.digest('hex');
    } catch {
      // Not counted. A throw in a timer callback would take the process down.
    }
    audio = null;
  };
  setImmediate(step);

  return {
    stop() {
      audio = null;
      return digest;
    },
  };
}

// ============================================================================
// THE CODE
// ============================================================================

const CODE_KEY_LABEL = 'hyperwhisper-cloud/recording-repeat/v1';
const REDIS_KEY_PREFIX = 'recording_repeat:';

export interface RepeatIdentity {
  /** Canonical, as auth resolved it (`AuthContext.identifier`). */
  accountKey: string;
  recordingId: string;
  operation: RepeatOperation;
  /**
   * SHA-256 of the audio bytes, or of the text to clean up. The clean-up prompt
   * is left out: the apps put the screen and the active app in it, so a real
   * repeat sent later would look new. The cost: the same text sent again with
   * another prompt counts as a repeat.
   */
  contentSha256: string;
  /** What the caller chose, not the fallback that answered. */
  requestedProvider: string;
  requestedModel: string;
}

/**
 * The one-way code for one piece of charged work. HMAC-SHA256 with a key made
 * from the internal secret, over the fields in a fixed order, each with its
 * length in front so two different sets of fields can never read the same.
 */
export function repeatCode(secret: string, identity: RepeatIdentity): string {
  const key = createHmac('sha256', secret).update(CODE_KEY_LABEL).digest();
  const hmac = createHmac('sha256', key);
  for (const field of [
    identity.accountKey,
    identity.recordingId,
    identity.operation,
    identity.contentSha256,
    identity.requestedProvider,
    identity.requestedModel,
  ]) {
    const bytes = Buffer.from(field, 'utf8');
    const length = Buffer.alloc(4);
    length.writeUInt32BE(bytes.byteLength);
    hmac.update(length).update(bytes);
  }
  return hmac.digest('hex');
}

// ============================================================================
// THE COUNTER
// ============================================================================

export interface RepeatStore {
  eval<TArgs extends unknown[], TData = unknown>(script: string, keys: string[], args: TArgs): Promise<TData>;
}

// KEYS: recording_repeat:<code>. ARGV: window seconds. Returns the count,
// this charge included. The expiry is set only by the first charge.
export const COUNT_REPEAT_SCRIPT = `
local count = redis.call('INCR', KEYS[1])
if count == 1 then redis.call('EXPIRE', KEYS[1], ARGV[1]) end
return count
`;

/** Longest one count may take, so a stalled Redis cannot hold up a shutdown. */
const COUNT_TIMEOUT_MS = 5_000;

// Its own client, for three differences from the shared one:
//   - no retry: a retried INCR whose first reply was lost would count twice
//     (`retry: false` still sends a second time, so it is a count of 0);
//   - no auto-pipelining: this command never shares a round trip, or an error
//     message that quotes the commands, with a hold or a licence read;
//   - a time limit, which the shared client has none of. A function, not a
//     signal: the client then throws on a timeout instead of returning a value.
export function createRepeatClient(options: { url: string; token: string }): Redis {
  return new Redis({
    ...options,
    retry: { retries: 0 },
    enableAutoPipelining: false,
    signal: () => AbortSignal.timeout(COUNT_TIMEOUT_MS),
  });
}

const getRedis = createRedisGetter(process.env, createRepeatClient);

let storeOverride: RepeatStore | null = null;

/** Test-only: install a store, or `null` for the real one. */
export function setRepeatStoreForTests(store: RepeatStore | null): void {
  storeOverride = store;
}

const repeatCounts = backgroundWork('repeat_counts');

/** Test-only: wait for the counts in flight. */
export function drainPendingRepeatCounts(timeoutMs: number): Promise<number> {
  return repeatCounts.drain(timeoutMs);
}

export interface ChargedWork extends ClientInfo {
  requestId: string;
  startTime: number;
  accountKey: string;
  recordingId: string | undefined;
  operation: RepeatOperation;
  /** `sha256` is null when the audio's hash was not ready in time. */
  content: { sha256: string | null } | { text: string };
  requestedProvider: string;
  requestedModel: string;
  answeringProvider: string;
  answeringModel: string;
  /** What the providers cost us for this request. */
  costUsd: number;
}

/** The part of `Deduction` this reads, so `lib/` imports no middleware. */
interface Charge {
  /** The credits charged, once the usage write is done. */
  recorded: Promise<number>;
  /** True once the usage write is known to have failed. */
  failed(): boolean;
}

/**
 * Wrap a charge's `onFailure` so `countRepeat` can tell a dropped charge from a
 * landed one. The wrapped callback runs exactly as before.
 */
export function watchCharge<TArgs extends unknown[]>(onFailure: (...args: TArgs) => void) {
  let failed = false;
  return {
    failed: () => failed,
    onFailure: (...args: TArgs) => {
      failed = true;
      onFailure(...args);
    },
  };
}

/**
 * Count one charge, in the background. Returns at once and never throws. A
 * request with no usable ID, a charge of 0 credits and a charge that did not
 * land are not counted.
 */
export function countRepeat(charge: Charge, work: ChargedWork): void {
  const { recordingId } = work;
  if (recordingId === undefined) return;
  void repeatCounts.track(countAfterCharge(charge, { ...work, recordingId }));
}

async function countAfterCharge(
  charge: Charge,
  work: ChargedWork & { recordingId: string },
): Promise<void> {
  const secret = internalSecret();
  const { requestId, startTime, operation } = work;
  let code: string | undefined;
  try {
    const creditsCharged = await charge.recorded;
    if (creditsCharged <= 0 || charge.failed() || !secret) return;

    const contentSha256 = 'text' in work.content
      ? createHash('sha256').update(work.content.text, 'utf8').digest('hex')
      : work.content.sha256;
    if (contentSha256 === null) {
      logEvent(requestId, startTime, 'credits.repeat_not_counted', { operation, reason: 'audio_not_hashed' });
      return;
    }

    code = repeatCode(secret, { ...work, contentSha256 });
    const count = await (storeOverride ?? getRedis())
      .eval<[string], unknown>(COUNT_REPEAT_SCRIPT, [`${REDIS_KEY_PREFIX}${code}`], [String(REPEAT_WINDOW_SECONDS)]);
    if (typeof count !== 'number' || !Number.isInteger(count) || count < 1) {
      logEvent(requestId, startTime, 'credits.repeat_not_counted', { operation, reason: 'bad_reply' });
      return;
    }

    const repeatNumber = count - 1;
    logEvent(requestId, startTime, 'credits.repeat_counted', {
      operation,
      repeatNumber,
      creditsCharged,
      costUsd: work.costUsd,
      wouldBeFree: repeatNumber >= 1 && repeatNumber <= MAX_FREE_REPEATS,
      clientPlatform: work.clientPlatform,
      clientVersion: work.clientVersion,
      requestedProvider: work.requestedProvider,
      requestedModel: work.requestedModel,
      answeringProvider: work.answeringProvider,
      answeringModel: work.answeringModel,
    });
  } catch (error) {
    if (error instanceof RedisNotConfiguredError) return;
    logEvent(requestId, startTime, 'credits.repeat_not_counted', {
      operation,
      reason: 'count_failed',
      error: toRedactedLogLine(error, {
        licenseKey: work.accountKey,
        secrets: [work.recordingId, ...(code ? [code] : []), ...(secret ? [secret] : [])],
      }),
    });
  }
}
