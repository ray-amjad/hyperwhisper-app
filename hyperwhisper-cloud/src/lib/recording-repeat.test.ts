import { afterEach, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { createHash } from 'node:crypto';
import { drainBackgroundWork } from './background-work';
import {
  COUNT_REPEAT_SCRIPT,
  countRepeat,
  createRepeatClient,
  drainPendingRepeatCounts,
  repeatCode,
  setRepeatStoreForTests,
  startAudioHash,
  type ChargedWork,
  type RepeatIdentity,
} from './recording-repeat';
import { redisServerPath, startTestRedis } from '../test-support/redis-server';
import { stubEnv } from '../test-support/env';

const SECRET = 'test-internal-secret-value';
const RECORDING = '3f2b8c1e-7a4d-4e6f-9b0a-1c2d3e4f5a6b';
const ACCOUNT = 'HW-TEST-AAAA-BBBB-CCCC';

const identity: RepeatIdentity = {
  accountKey: ACCOUNT,
  recordingId: RECORDING,
  operation: 'transcribe',
  contentSha256: 'a'.repeat(64),
  requestedProvider: 'deepgram',
  requestedModel: 'nova-3-general',
};

describe('repeatCode', () => {
  test('is the same for the same work, and a bare 64-character code', () => {
    expect(repeatCode(SECRET, identity)).toBe(repeatCode(SECRET, { ...identity }));
    expect(repeatCode(SECRET, identity)).toMatch(/^[0-9a-f]{64}$/);
  });

  test('changes with every field and with the secret', () => {
    const codes = new Set([
      repeatCode(SECRET, identity),
      repeatCode('another-secret', identity),
      repeatCode(SECRET, { ...identity, accountKey: 'HW-TEST-AAAA-BBBB-DDDD' }),
      repeatCode(SECRET, { ...identity, recordingId: '3f2b8c1e-7a4d-4e6f-9b0a-1c2d3e4f5a6c' }),
      repeatCode(SECRET, { ...identity, operation: 'post_process' }),
      repeatCode(SECRET, { ...identity, contentSha256: 'b'.repeat(64) }),
      repeatCode(SECRET, { ...identity, requestedProvider: 'groq' }),
      repeatCode(SECRET, { ...identity, requestedModel: 'nova-3-medical' }),
    ]);
    expect(codes.size).toBe(8);
  });

  test('text moved from one field to the next is another code', () => {
    expect(repeatCode(SECRET, { ...identity, requestedProvider: 'ab', requestedModel: 'c' }))
      .not.toBe(repeatCode(SECRET, { ...identity, requestedProvider: 'a', requestedModel: 'bc' }));
  });
});

describe('startAudioHash', () => {
  const turns = async (n: number) => {
    for (let i = 0; i < n; i += 1) await new Promise((resolve) => setImmediate(resolve));
  };

  for (const size of [0, 1, 256 * 1024, 256 * 1024 + 1, 1_000_003]) {
    test(`hashes all ${size} bytes`, async () => {
      const audio = crypto.getRandomValues(new Uint8Array(size > 65_536 ? 65_536 : size));
      const full = new Uint8Array(size);
      for (let at = 0; at < size; at += audio.length) full.set(audio.subarray(0, size - at), at);
      const hash = startAudioHash(full.buffer);
      await turns(10);
      expect(hash.stop()).toBe(createHash('sha256').update(full).digest('hex'));
    });
  }

  test('does no work before the caller yields, and gives nothing when stopped early', async () => {
    const hash = startAudioHash(new ArrayBuffer(1024 * 1024));
    expect(hash.stop()).toBeNull();
    await turns(10);
    expect(hash.stop()).toBeNull();
  });

  test('stopped half way it lets go of the audio', async () => {
    let audio: ArrayBuffer | null = new ArrayBuffer(8 * 1024 * 1024);
    const ref = new WeakRef(audio);
    const hash = startAudioHash(audio);
    audio = null;
    await turns(2);
    expect(hash.stop()).toBeNull();
    for (let i = 0; i < 20 && ref.deref(); i += 1) {
      await Bun.sleep(5);
      Bun.gc(true);
    }
    expect(ref.deref()).toBeUndefined();
    expect(hash.stop()).toBeNull();
  });
});

describe('the counter script on a real redis-server', () => {
  test.skipIf(!redisServerPath)('counts up, sets the expiry once and never extends it', async () => {
    const redis = await startTestRedis();
    try {
      const count = () => redis.client.eval(COUNT_REPEAT_SCRIPT, ['recording_repeat:x'], ['604800']);
      expect(await count()).toBe(1);
      expect(await redis.send('TTL', 'recording_repeat:x')).toBe(604800);
      await redis.send('EXPIRE', 'recording_repeat:x', '100');
      expect(await count()).toBe(2);
      expect(await count()).toBe(3);
      expect(Number(await redis.send('TTL', 'recording_repeat:x'))).toBeLessThanOrEqual(100);
      expect(await redis.send('GET', 'recording_repeat:x')).toBe('3');
      const together = await Promise.all(Array.from({ length: 20 }, count));
      expect(new Set(together).size).toBe(20);
    } finally {
      redis.stop();
    }
  });
});

describe('countRepeat', () => {
  let lines: string[];
  let restore: Array<() => void>;
  const originalFetch = globalThis.fetch;

  const work: ChargedWork = {
    requestId: 'req-1',
    startTime: 0,
    accountKey: ACCOUNT,
    recordingId: RECORDING,
    operation: 'transcribe',
    content: { sha256: 'a'.repeat(64) },
    requestedProvider: 'deepgram',
    requestedModel: 'nova-3-general',
    answeringProvider: 'groq',
    answeringModel: 'whisper-large-v3-turbo',
    costUsd: 0.004,
    clientPlatform: 'macos',
    clientVersion: '2.53.0',
  };
  const landed = (credits: number) => ({ recorded: Promise.resolve(credits), failed: () => false });
  const events = () => lines.flatMap((line) => {
    try {
      return [JSON.parse(line) as Record<string, unknown>];
    } catch {
      return [];
    }
  });

  beforeEach(() => {
    lines = [];
    const capture = (...args: unknown[]) => { lines.push(args.map(String).join(' ')); };
    const spies = (['log', 'warn', 'error'] as const).map((level) => spyOn(console, level).mockImplementation(capture));
    restore = [stubEnv('HYPERWHISPER_INTERNAL_SECRET', SECRET), ...spies.map((spy) => () => spy.mockRestore())];
  });

  afterEach(() => {
    setRepeatStoreForTests(null);
    globalThis.fetch = originalFetch;
    for (const undo of restore) undo();
  });

  test('repeats 1 to 8 would be free; the first charge and the ninth repeat would not', async () => {
    let count = 0;
    setRepeatStoreForTests({ eval: async <_A extends unknown[], T>() => (count += 1) as T });
    for (let i = 0; i < 10; i += 1) {
      countRepeat(landed(3), work);
      await drainPendingRepeatCounts(1000);
    }
    expect(events().map((e) => [e.repeatNumber, e.wouldBeFree])).toEqual([
      [0, false], [1, true], [2, true], [3, true], [4, true], [5, true], [6, true], [7, true], [8, true], [9, false],
    ]);
  });

  test('no charge, a charge that did not land, no ID and no secret never reach the store', async () => {
    const evalMock = mock(async () => 1);
    setRepeatStoreForTests({ eval: evalMock as never });
    countRepeat(landed(0), work);
    countRepeat({ recorded: Promise.resolve(3), failed: () => true }, work);
    countRepeat(landed(3), { ...work, recordingId: undefined });
    await drainPendingRepeatCounts(1000);
    restore.push(stubEnv('HYPERWHISPER_INTERNAL_SECRET', undefined));
    countRepeat(landed(3), work);
    await drainPendingRepeatCounts(1000);
    restore.pop()!();
    expect(evalMock).not.toHaveBeenCalled();
    expect(lines).toEqual([]);
  });

  test('a store failure that quotes everything logs none of it', async () => {
    let sent = '';
    setRepeatStoreForTests({
      eval: async (_script: string, keys: string[]) => {
        sent = keys[0];
        throw new Error(`502: ${keys[0]} ${sent.split(':')[1]} ${RECORDING} ${ACCOUNT} ${SECRET}`);
      },
    });
    countRepeat(landed(3), work);
    await drainPendingRepeatCounts(1000);
    const output = lines.join('\n');
    expect(events()).toEqual([expect.objectContaining({ event: 'credits.repeat_not_counted', reason: 'count_failed' })]);
    for (const secret of [sent.split(':')[1], RECORDING, ACCOUNT, SECRET]) expect(output).not.toContain(secret);
  });

  test('a shutdown drains a count that is still waiting for its charge', async () => {
    let finish: (credits: number) => void = () => {};
    setRepeatStoreForTests({ eval: async <_A extends unknown[], T>() => 1 as T });
    countRepeat({ recorded: new Promise((resolve) => { finish = resolve; }), failed: () => false }, work);
    setTimeout(() => finish(3), 20);
    expect((await drainBackgroundWork(2000)).repeat_counts).toBe(1);
    expect(events()).toHaveLength(1);
  });

  test('the real client sends one command, with a time limit, and does not retry', async () => {
    setRepeatStoreForTests(createRepeatClient({ url: 'https://redis.test', token: 'token' }));
    const requests: RequestInit[] = [];
    let answer: () => Promise<Response> = async () => Response.json({ result: 2 });
    globalThis.fetch = (async (_url: unknown, init: RequestInit) => {
      requests.push(init);
      return answer();
    }) as unknown as typeof fetch;

    countRepeat(landed(3), work);
    await drainPendingRepeatCounts(1000);
    expect(requests).toHaveLength(1);
    expect(requests[0].signal).toBeInstanceOf(AbortSignal);
    const command = JSON.parse(String(requests[0].body)) as string[];
    expect(command[0].toLowerCase()).toBe('eval');
    expect(command[3]).toMatch(/^recording_repeat:[0-9a-f]{64}$/);
    // Everything this service sends to the store about the recording.
    expect(command.slice(4)).toEqual(['604800']);
    expect(events()[0]).toMatchObject({ repeatNumber: 1, creditsCharged: 3 });

    answer = async () => { throw new TypeError('connection reset'); };
    countRepeat(landed(3), work);
    await drainPendingRepeatCounts(1000);
    expect(requests).toHaveLength(2);
    expect(events()[1]).toMatchObject({ event: 'credits.repeat_not_counted', reason: 'count_failed' });
  });
});
