// UPLOAD MEMORY GUARD
//
// Fly's concurrency limit counts requests, not bytes: 25 requests can each
// carry MAX_AUDIO_SIZE_BYTES (128 MB), and a handful of those exhausts any
// machine size we run. This gate makes an upload wait until the machine has
// room for it, BEFORE the body is read. Bun stops reading the socket until the
// handler asks for the body, so a waiting upload costs almost no memory
// (pinned by a real-socket test in audio-memory.test.ts).
//
// Costs are estimates of what a request holds at its peak, not of its size:
// the audio itself, plus the copies an adapter and `fetch` make to send it.
//
// Three lanes, so ordinary dictation never queues behind a long file:
//   - small: up to SMALL_UPLOAD_MAX_BYTES (a minute of 16 kHz WAV). Its budget
//     admits 25 of the largest at once, the per-machine request limit.
//   - medium: recordings of about 1 to 8 minutes. Overflows into the large
//     lane while no large file is using or waiting for it.
//   - large: everything else. Two 128 MB uploads fill it.
// Their sum plus the idle process has to stay inside the [[vm]] memory in
// fly.prod.toml. See "Upload memory" in README.md.

import type { SttProviderId } from './stt-models';

const MIB = 1024 * 1024;

export const SMALL_UPLOAD_MAX_BYTES = 2 * MIB;
export const SMALL_LANE_BUDGET_BYTES = 150 * MIB;
export const MEDIUM_LANE_BUDGET_BYTES = 128 * MIB;
export const LARGE_LANE_BUDGET_BYTES = 512 * MIB;

/**
 * From this size up an upload is large: it uses the large lane, and adapters
 * send multipart audio with one copy fewer (providers/audio-form.ts). Smaller
 * uploads use the runtime's own FormData.
 */
export const LARGE_UPLOAD_MIN_BYTES = 16 * MIB;

/**
 * How long an upload may wait for room. Well under Fly's 60 s no-bytes proxy
 * limit, which also has to cover the provider call that follows.
 */
export const AUDIO_MEMORY_MAX_WAIT_MS = 20_000;

/**
 * A finished attempt's or request's buffers stay referenced for a moment (the
 * response still has to go out), and a collection in that moment frees nothing.
 * So wait this long first. Large uploads wait longer: one missed 128 MB buffer
 * is an eighth of the machine.
 */
const SETTLE_MS = 10;
const LARGE_SETTLE_MS = 100;

/** These send audio as base64 inside JSON: the text, the JSON and the sent bytes are each 4/3 of the audio. */
const INLINE_BASE64_PROVIDERS: ReadonlySet<SttProviderId> = new Set(['gemini', 'gemini-transcribe', 'google-chirp']);

/** Peak memory one upload is expected to hold, copies included. */
export function audioMemoryCost(provider: SttProviderId, audioBytes: number): number {
  if (audioBytes >= LARGE_UPLOAD_MIN_BYTES) return audioBytes * 2;
  return audioBytes * (INLINE_BASE64_PROVIDERS.has(provider) ? 5 : 3);
}

/**
 * Run before every provider attempt. For a large upload, frees what an earlier
 * attempt or an earlier request left behind, so a stale copy never sits beside
 * the copy this attempt is about to make.
 */
export async function freeStaleAudioCopies(audioBytes: number): Promise<void> {
  if (audioBytes < LARGE_UPLOAD_MIN_BYTES) return;
  // Half the wait before the collection, for the references to go, and half
  // after it: Bun returns a collected Blob's memory a few milliseconds later.
  await new Promise((resolve) => setTimeout(resolve, LARGE_SETTLE_MS / 2));
  Bun.gc(true);
  await new Promise((resolve) => setTimeout(resolve, LARGE_SETTLE_MS / 2));
}

/**
 * Give a finished large upload's memory back now instead of at some later
 * collection. Detaches the buffer: call it only once nothing will read it.
 */
export function discardAudio(audio: ArrayBuffer): void {
  // ES2024 `transfer`, which Bun has and the ES2022 lib does not declare.
  // Shrinking to 0 bytes frees the memory at once; a structuredClone transfer
  // would only move it to a new buffer that waits for a collection.
  if (audio.byteLength >= LARGE_UPLOAD_MIN_BYTES) (audio as TransferableBuffer).transfer(0);
}

type TransferableBuffer = ArrayBuffer & { transfer(newByteLength: number): ArrayBuffer };

interface Waiter {
  cost: number;
  grant: (lane: Lane) => void;
}

interface Lane {
  budget: number;
  /** Cost of the uploads in flight. */
  reserved: number;
  /** Cost of finished uploads the garbage collector may not have freed yet. */
  uncollected: number;
  waiters: Waiter[];
}

export interface AudioMemoryLease {
  readonly waitedMs: number;
  /** Safe to call more than once. */
  release(): void;
}

export interface AudioMemoryGateOptions {
  smallBudgetBytes?: number;
  mediumBudgetBytes?: number;
  largeBudgetBytes?: number;
  maxWaitMs?: number;
  /** Frees finished uploads. Injected by tests. */
  collect?: () => void;
}

/** An upload over the whole budget still runs, alone. */
function fits(lane: Lane, held: number, cost: number): boolean {
  return held === 0 || held + cost <= lane.budget;
}

export class AudioMemoryGate {
  private readonly small: Lane;
  private readonly medium: Lane;
  private readonly large: Lane;
  private readonly maxWaitMs: number;
  private readonly collect: () => void;

  constructor(options: AudioMemoryGateOptions = {}) {
    const lane = (budget: number): Lane => ({ budget, reserved: 0, uncollected: 0, waiters: [] });
    this.small = lane(options.smallBudgetBytes ?? SMALL_LANE_BUDGET_BYTES);
    this.medium = lane(options.mediumBudgetBytes ?? MEDIUM_LANE_BUDGET_BYTES);
    this.large = lane(options.largeBudgetBytes ?? LARGE_LANE_BUDGET_BYTES);
    this.maxWaitMs = options.maxWaitMs ?? AUDIO_MEMORY_MAX_WAIT_MS;
    this.collect = options.collect ?? (() => Bun.gc(true));
  }

  /** Whether `tryAcquire` would succeed right now. Takes nothing. */
  hasRoom(provider: SttProviderId, audioBytes: number): boolean {
    const home = this.homeLane(audioBytes);
    return home.waiters.length === 0 && this.laneWithRoom(home, audioMemoryCost(provider, audioBytes)) !== undefined;
  }

  /** Room for one upload if there is some now and nobody is ahead in its lane, else null. */
  tryAcquire(provider: SttProviderId, audioBytes: number): AudioMemoryLease | null {
    const home = this.homeLane(audioBytes);
    const cost = audioMemoryCost(provider, audioBytes);
    const lane = home.waiters.length === 0 ? this.reserve(home, cost) : null;
    return lane && this.lease(lane, cost, 0);
  }

  /**
   * Wait for room for one upload, in arrival order within its lane. Resolves
   * to a lease the caller must release, or to null when the wait ran out or
   * `signal` aborted. Bun does not report a disconnect while a large body is
   * still unread, so a client that left usually keeps its place until the wait
   * runs out or its body read fails; either way nothing is leaked.
   */
  async acquire(provider: SttProviderId, audioBytes: number, signal?: AbortSignal): Promise<AudioMemoryLease | null> {
    if (signal?.aborted) return null;
    const free = this.tryAcquire(provider, audioBytes);
    if (free) return free;

    const home = this.homeLane(audioBytes);
    const cost = audioMemoryCost(provider, audioBytes);
    const startedAt = performance.now();
    const granted = await new Promise<Lane | null>((resolve) => {
      const settle = (lane: Lane | null): void => {
        clearTimeout(timer);
        signal?.removeEventListener('abort', giveUp);
        resolve(lane);
      };
      const waiter: Waiter = { cost, grant: settle };
      const giveUp = (): void => {
        home.waiters.splice(home.waiters.indexOf(waiter), 1);
        settle(null);
        // This one may have been the head that others were queued behind.
        this.grantWaiters();
      };
      const timer = setTimeout(giveUp, this.maxWaitMs);
      signal?.addEventListener('abort', giveUp, { once: true });
      home.waiters.push(waiter);
    });
    return granted ? this.lease(granted, cost, Math.round(performance.now() - startedAt)) : null;
  }

  private homeLane(audioBytes: number): Lane {
    if (audioBytes <= SMALL_UPLOAD_MAX_BYTES) return this.small;
    return audioBytes < LARGE_UPLOAD_MIN_BYTES ? this.medium : this.large;
  }

  private laneWithRoom(home: Lane, cost: number): Lane | undefined {
    const lanes = home === this.medium && this.large.waiters.length === 0 ? [home, this.large] : [home];
    return lanes.find((candidate) => fits(candidate, candidate.reserved, cost));
  }

  /** The lane that took the cost, or null when there is no room. */
  private reserve(home: Lane, cost: number): Lane | null {
    const lane = this.laneWithRoom(home, cost);
    if (!lane) return null;
    if (!fits(lane, lane.reserved + lane.uncollected, cost)) {
      this.collect();
      for (const collected of [this.small, this.medium, this.large]) collected.uncollected = 0;
    }
    lane.reserved += cost;
    return lane;
  }

  private lease(lane: Lane, cost: number, waitedMs: number): AudioMemoryLease {
    let released = false;
    return {
      waitedMs,
      release: () => {
        if (released) return;
        released = true;
        setTimeout(() => {
          lane.reserved -= cost;
          lane.uncollected += cost;
          this.grantWaiters();
        }, lane === this.large ? LARGE_SETTLE_MS : SETTLE_MS);
      },
    };
  }

  private grantWaiters(): void {
    // Large first: medium uploads may only overflow into a lane no one waits for.
    for (const home of [this.large, this.medium, this.small]) {
      while (home.waiters.length > 0) {
        const lane = this.reserve(home, home.waiters[0].cost);
        if (!lane) break;
        home.waiters.shift()!.grant(lane);
      }
    }
  }
}

/** The process-wide gate `/transcribe` uses. */
export const audioMemoryGate = new AudioMemoryGate();
