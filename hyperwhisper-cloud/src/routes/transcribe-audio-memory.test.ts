// The upload memory gate as `/transcribe` uses it (lib/audio-memory.ts): a
// refusal costs the caller nothing, and every exit gives the room back.

import { afterAll, afterEach, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { Hono } from 'hono';
import { audioMemoryGate } from '../lib/audio-memory';
import { createMemoryCreditHoldStore, type MemoryCreditHoldStore } from '../lib/credit-hold-store-memory';
import { saveEnv } from '../test-support/env';

let cachedCredits = 1000;
mock.module('../lib/redis', () => ({
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async () => ({ isValid: true, credits: cachedCredits, cachedAt: 'cached' }),
  cacheLicense: async () => {},
}));

const { transcribeRoute } = await import('./transcribe');
const { drainPendingDeductions } = await import('../middleware/credits');
const { drainPendingHoldReleases, setCreditHoldStoreForTests } = await import('../middleware/credit-holds');

const originalFetch = globalThis.fetch;
const KEYS = ['DEEPGRAM_API_KEY', 'GROQ_API_KEY', 'ELEVENLABS_API_KEY'];
const restoreEnv = KEYS.map((name) => saveEnv(name));

let store: MemoryCreditHoldStore;
let providerCalls: string[];
let providerStatus: number;
const release = mock(() => {});
const tryAcquire = spyOn(audioMemoryGate, 'tryAcquire');
const acquire = spyOn(audioMemoryGate, 'acquire');

beforeEach(() => {
  cachedCredits = 1000;
  providerCalls = [];
  providerStatus = 200;
  for (const name of KEYS) process.env[name] = 'test';
  store = createMemoryCreditHoldStore();
  setCreditHoldStoreForTests(store);
  release.mockClear();
  tryAcquire.mockClear();
  tryAcquire.mockImplementation(() => ({ waitedMs: 0, release }));
  acquire.mockClear();
  acquire.mockImplementation(async () => ({ waitedMs: 7, release }));
  globalThis.fetch = mock(async (input: RequestInfo | URL) => {
    const url = String(input);
    if (url.includes('/api/')) return Response.json({ success: true, credits_remaining: 1000 });
    providerCalls.push(url);
    if (providerStatus !== 200) return new Response('down', { status: providerStatus });
    return Response.json({
      results: { channels: [{ alternatives: [{ transcript: 'hello' }], detected_language: 'en' }] },
      metadata: { duration: 1, request_id: 'dg' },
    });
  }) as unknown as typeof fetch;
});

afterEach(async () => {
  await drainPendingDeductions(1_000);
  await drainPendingHoldReleases(1_000);
  setCreditHoldStoreForTests(null);
  globalThis.fetch = originalFetch;
  for (const restore of restoreEnv) restore();
});

// The spies sit on the process-wide gate, which later test files use too.
afterAll(() => {
  tryAcquire.mockRestore();
  acquire.mockRestore();
});

async function transcribe(): Promise<Response> {
  const app = new Hono();
  app.post('/transcribe', transcribeRoute);
  const audio = new Uint8Array(32_000);
  return app.fetch(new Request('http://localhost/transcribe?account_key=test-account-key&language=en', {
    method: 'POST',
    headers: { 'Content-Type': 'audio/wav', 'Content-Length': String(audio.byteLength) },
    body: audio,
  }));
}

describe('/transcribe and the upload memory gate', () => {
  test('no room in time: 503 with Retry-After, no credit hold and no provider call', async () => {
    tryAcquire.mockImplementation(() => null);
    acquire.mockImplementation(async () => null);
    const response = await transcribe();
    expect(response.status).toBe(503);
    expect(response.headers.get('Retry-After')).toBe('5');
    expect((await response.json() as { error: string }).error).toBe('Service unavailable');
    expect(store.calls.filter(({ op }) => op === 'reserve')).toEqual([]);
    expect(providerCalls).toEqual([]);
  });

  test('asks for the declared size of the chosen provider', async () => {
    await transcribe();
    expect(tryAcquire.mock.calls[0]).toEqual(['deepgram', 32_000]);
    expect(acquire).not.toHaveBeenCalled();
  });

  test('an upload that had to wait runs once it gets room, and gives it back', async () => {
    tryAcquire.mockImplementation(() => null);
    expect((await transcribe()).status).toBe(200);
    expect(acquire.mock.calls[0]?.slice(0, 2)).toEqual(['deepgram', 32_000]);
    expect(release).toHaveBeenCalledTimes(1);
  });

  test('gives the room back after a transcript', async () => {
    expect((await transcribe()).status).toBe(200);
    expect(release).toHaveBeenCalledTimes(1);
  });

  test('gives the room back when every provider fails', async () => {
    providerStatus = 503;
    expect((await transcribe()).ok).toBe(false);
    expect(providerCalls).toHaveLength(3);
    expect(release).toHaveBeenCalledTimes(1);
  });

  test('gives the room back when the credit check refuses', async () => {
    cachedCredits = 0;
    expect((await transcribe()).status).toBe(402);
    expect(providerCalls).toEqual([]);
    expect(release).toHaveBeenCalledTimes(1);
  });
});
