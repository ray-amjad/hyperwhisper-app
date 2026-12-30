import { describe, expect, mock, test } from 'bun:test';
import {
  AudioMemoryGate,
  LARGE_LANE_BUDGET_BYTES,
  LARGE_UPLOAD_MIN_BYTES,
  SMALL_UPLOAD_MAX_BYTES,
  audioMemoryCost,
  discardAudio,
  type AudioMemoryGateOptions,
  type AudioMemoryLease,
} from './audio-memory';
import { MAX_AUDIO_SIZE_BYTES } from './constants';

const MIB = 1024 * 1024;
const CLIP_30S = 960_078;
const CLIP_5MIN = 9_600_078;
/** A large lane that one maximum-size upload fills. */
const ONE_FILE = 256 * MIB;

/** A gate that never runs a real collection, so the tests stay fast. */
function gateWith(options: AudioMemoryGateOptions = {}) {
  const collect = mock(() => {});
  return { gate: new AudioMemoryGate({ maxWaitMs: 60, collect, ...options }), collect };
}

/** 'waiting' while `pending` has not settled after the event loop had a few turns. */
async function stateOf(pending: Promise<AudioMemoryLease | null>): Promise<'granted' | 'refused' | 'waiting'> {
  return Promise.race([
    pending.then((lease) => (lease ? 'granted' as const : 'refused' as const)),
    Bun.sleep(15).then(() => 'waiting' as const),
  ]);
}

async function mustAcquire(gate: AudioMemoryGate, bytes: number): Promise<AudioMemoryLease> {
  const lease = await gate.acquire('deepgram', bytes);
  if (!lease) throw new Error('expected room');
  return lease;
}

describe('audioMemoryCost', () => {
  test('counts the copies each kind of upload makes', () => {
    expect(audioMemoryCost('deepgram', 1000)).toBe(3000);
    expect(audioMemoryCost('gemini', 1000)).toBe(5000);
    expect(audioMemoryCost('elevenlabs', LARGE_UPLOAD_MIN_BYTES)).toBe(LARGE_UPLOAD_MIN_BYTES * 2);
  });

  test('two maximum-size uploads fit the large lane exactly', () => {
    expect(2 * audioMemoryCost('elevenlabs', MAX_AUDIO_SIZE_BYTES)).toBe(LARGE_LANE_BUDGET_BYTES);
  });
});

describe('AudioMemoryGate', () => {
  test('25 of the largest short clips, the per-machine request limit, never wait', async () => {
    const { gate } = gateWith();
    for (let i = 0; i < 25; i += 1) expect((await mustAcquire(gate, SMALL_UPLOAD_MAX_BYTES)).waitedMs).toBe(0);
  });

  test('two maximum-size uploads run side by side and a third waits', async () => {
    const { gate } = gateWith();
    await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES);
    expect(gate.hasRoom('deepgram', MAX_AUDIO_SIZE_BYTES)).toBe(true);
    await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES);
    expect(gate.hasRoom('deepgram', MAX_AUDIO_SIZE_BYTES)).toBe(false);
    expect(gate.tryAcquire('deepgram', MAX_AUDIO_SIZE_BYTES)).toBeNull();
    expect(await gate.acquire('deepgram', MAX_AUDIO_SIZE_BYTES)).toBeNull();
  });

  test('nobody overtakes an upload that is already waiting', async () => {
    const { gate } = gateWith({ largeBudgetBytes: ONE_FILE });
    await mustAcquire(gate, 100 * MIB); // leaves room for 28 MiB
    const waiting = gate.acquire('deepgram', 60 * MIB);
    expect(gate.hasRoom('deepgram', 20 * MIB)).toBe(false);
    expect(gate.tryAcquire('deepgram', 20 * MIB)).toBeNull();
    expect(await waiting).toBeNull();
  });

  test('a maximum-size upload waits, and runs once the first is released', async () => {
    const { gate } = gateWith({ largeBudgetBytes: ONE_FILE, maxWaitMs: 5_000 });
    const first = await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES);
    const second = gate.acquire('deepgram', MAX_AUDIO_SIZE_BYTES);
    expect(await stateOf(second)).toBe('waiting');
    first.release();
    const lease = await second;
    expect(lease?.waitedMs).toBeGreaterThan(0);
  });

  test('a large file holds up neither short clips nor ordinary recordings', async () => {
    const { gate } = gateWith({ largeBudgetBytes: ONE_FILE });
    await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES);
    const waitingLarge = gate.acquire('deepgram', MAX_AUDIO_SIZE_BYTES);
    expect((await mustAcquire(gate, CLIP_30S)).waitedMs).toBe(0);
    expect((await mustAcquire(gate, CLIP_5MIN)).waitedMs).toBe(0);
    expect(await waitingLarge).toBeNull();
  });

  test('recordings overflow into an idle large lane, but not past a waiting large file', async () => {
    const { gate } = gateWith({ mediumBudgetBytes: 30 * MIB, largeBudgetBytes: 60 * MIB, maxWaitMs: 5_000 });
    const first = await mustAcquire(gate, CLIP_5MIN); // the medium lane's only place
    const overflow = await mustAcquire(gate, CLIP_5MIN); // runs in the large lane
    const large = gate.acquire('deepgram', 20 * MIB);
    expect(await stateOf(large)).toBe('waiting');
    const late = gate.acquire('deepgram', CLIP_5MIN);
    expect(await stateOf(late)).toBe('waiting');

    overflow.release();
    expect(await large).not.toBeNull();
    expect(await stateOf(late)).toBe('waiting');
    first.release();
    expect(await late).not.toBeNull();
  });

  test('gives up after the maximum wait', async () => {
    const { gate } = gateWith({ largeBudgetBytes: ONE_FILE });
    await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES);
    const startedAt = performance.now();
    expect(await gate.acquire('deepgram', MAX_AUDIO_SIZE_BYTES)).toBeNull();
    expect(performance.now() - startedAt).toBeGreaterThanOrEqual(50);
  });

  test('a client that disconnects leaves the queue and lets the next one through', async () => {
    const { gate } = gateWith({ largeBudgetBytes: ONE_FILE, maxWaitMs: 5_000 });
    await mustAcquire(gate, 100 * MIB); // leaves room for 28 MiB, not for 60
    const client = new AbortController();
    const head = gate.acquire('deepgram', 60 * MIB, client.signal);
    const behind = gate.acquire('deepgram', 20 * MIB);
    expect(await stateOf(behind)).toBe('waiting');
    client.abort();
    expect(await head).toBeNull();
    expect(await behind).not.toBeNull();
  });

  test('an already aborted request takes no room', async () => {
    const { gate } = gateWith();
    expect(await gate.acquire('deepgram', MAX_AUDIO_SIZE_BYTES, AbortSignal.abort())).toBeNull();
    expect((await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES)).waitedMs).toBe(0);
  });

  test('releasing twice frees the room once', async () => {
    const { gate } = gateWith({ largeBudgetBytes: ONE_FILE });
    const first = await mustAcquire(gate, 60 * MIB);
    await mustAcquire(gate, 60 * MIB);
    first.release();
    first.release();
    await Bun.sleep(130);
    await mustAcquire(gate, 60 * MIB);
    expect(await gate.acquire('deepgram', 60 * MIB)).toBeNull();
  });

  test('an upload over the whole budget still runs, alone', async () => {
    const { gate } = gateWith({ largeBudgetBytes: 10 * MIB });
    await mustAcquire(gate, MAX_AUDIO_SIZE_BYTES);
    expect(await gate.acquire('deepgram', MAX_AUDIO_SIZE_BYTES)).toBeNull();
  });

  test('collects finished uploads only when the lane needs their room', async () => {
    const { gate, collect } = gateWith({ largeBudgetBytes: ONE_FILE });
    (await mustAcquire(gate, 60 * MIB)).release();
    await Bun.sleep(130);
    (await mustAcquire(gate, 60 * MIB)).release(); // 120 of 256 MiB: still fits
    await Bun.sleep(130);
    expect(collect).toHaveBeenCalledTimes(0);
    await mustAcquire(gate, 60 * MIB);
    expect(collect).toHaveBeenCalledTimes(1);
  });
});

test('discardAudio frees a large upload and leaves a small one alone', () => {
  const large = new ArrayBuffer(LARGE_UPLOAD_MIN_BYTES);
  const small = new ArrayBuffer(1024);
  discardAudio(large);
  discardAudio(small);
  expect(large.byteLength).toBe(0);
  expect(small.byteLength).toBe(1024);
});

// The gate only works if a waiting request's body stays in the client's socket.
test('Bun does not buffer a body the handler has not asked for', async () => {
  const size = 64 * MIB;
  let grown = Number.POSITIVE_INFINITY;
  let received = 0;
  const server = Bun.serve({
    port: 0,
    async fetch(request) {
      Bun.gc(true);
      const before = process.memoryUsage.rss();
      await Bun.sleep(400);
      grown = process.memoryUsage.rss() - before;
      received = (await request.arrayBuffer()).byteLength;
      return new Response('ok');
    },
  });
  try {
    // Another process, so that the sender's own copy is not in this one's RSS.
    const client = Bun.spawn([process.execPath, '-e',
      `await fetch('http://127.0.0.1:${server.port}', { method: 'POST', body: new Uint8Array(${size}) })`]);
    expect(await client.exited).toBe(0);
  } finally {
    server.stop(true);
  }
  expect(received).toBe(size);
  expect(grown).toBeLessThan(size / 2);
});
