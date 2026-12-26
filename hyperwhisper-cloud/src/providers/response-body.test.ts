// An upstream that sends its headers and then goes silent must fail within the
// provider's budget, so the chain can move on. Real sockets: the bug was in how
// the runtime reads a stalled body, which a mocked fetch does not show.
import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { gzipSync, zstdCompressSync } from 'node:zlib';
import { stubEnv } from '../test-support/env';
import { transcribeWithElevenLabs } from './elevenlabs';
import { ProviderUnavailableError } from './types';
import { readUpstreamError } from './upstream-error';
import { fetchWithTimeout, readJson200, readPollJson, readRequiredJsonString } from './utils';

const encoder = new TextEncoder();
const originalFetch = globalThis.fetch;

let server: ReturnType<typeof Bun.serve>;
let closed: Promise<void>;
/** The rest of the body, one piece per 100 ms; null = never. */
let pieces: string[] | null;
let restoreEnv: Array<() => void> = [];

beforeEach(() => {
  pieces = null;
  let onClosed: () => void;
  closed = new Promise((resolve) => { onClosed = resolve; });
  server = Bun.serve({
    port: 0,
    hostname: '127.0.0.1',
    idleTimeout: 0,
    fetch: (req) => new Response(new ReadableStream({
      async start(controller) {
        controller.enqueue(encoder.encode('{"text":'));
        if (pieces === null) return;
        for (const piece of pieces) {
          await Bun.sleep(100);
          controller.enqueue(encoder.encode(piece));
        }
        controller.close();
      },
      cancel() { onClosed(); },
    }), { status: Number(new URL(req.url).searchParams.get('status') ?? 200) }),
  });
  restoreEnv = [
    stubEnv('ELEVENLABS_API_KEY', ['test', 'key'].join('-')),
    stubEnv('STT_PROVIDER_TIMEOUT_MS', undefined),
  ];
});

afterEach(async () => {
  globalThis.fetch = originalFetch;
  await server.stop(true);
  for (const restore of restoreEnv) restore();
});

const open = (timeoutMs: number, status = 200) =>
  fetchWithTimeout('test-provider', `${server.url}?status=${status}`, {}, {}, timeoutMs);
const rejection = (work: Promise<unknown>) => work.then(() => undefined, (error: unknown) => error);

describe('a body that stalls after the headers', () => {
  test('readJson200 fails over as a timeout and closes the connection', async () => {
    const startedAt = performance.now();
    const error = await rejection(readJson200('test-provider', 'Test', await open(100), startedAt));
    expect(error).toBeInstanceOf(ProviderUnavailableError);
    expect((error as ProviderUnavailableError).kind).toBe('timeout');
    expect((error as Error).message).toContain('response body timeout');
    expect(performance.now() - startedAt).toBeLessThan(2_000);
    await closed;
  });

  test('a poll body is retryable, a required field and an error body still end', async () => {
    expect(await readPollJson('test-provider', await open(100), 1)).toBeUndefined();
    expect(await rejection(readRequiredJsonString(await open(100), {
      provider: 'Test', field: 'id', malformedMessage: 'malformed', missingMessage: 'missing',
    }))).toBeInstanceOf(ProviderUnavailableError);
    expect(await readUpstreamError(await open(100, 500)))
      .toMatchObject({ fields: { status: 500, bodyLength: -1 }, classifierText: '<unreadable>' });
  });

  test('a speech adapter gives up inside its budget', async () => {
    process.env.STT_PROVIDER_TIMEOUT_MS = '100';
    globalThis.fetch = ((_input: RequestInfo | URL, init?: RequestInit) =>
      originalFetch(server.url, { signal: init?.signal })) as typeof fetch;
    const error = await rejection(transcribeWithElevenLabs(new ArrayBuffer(32_000), 'audio/wav', 'en'));
    expect(error).toBeInstanceOf(ProviderUnavailableError);
    expect((error as ProviderUnavailableError).kind).toBe('timeout');
  });
});

test('a slow body that keeps arriving is used, however long it takes in total', async () => {
  pieces = ['"', ...Array.from({ length: 10 }, (_, index) => `${index} `), '"}'];
  const startedAt = performance.now();
  const data = await readJson200<{ text: string }>('test-provider', 'Test', await open(500), startedAt);
  expect(data.text).toBe('0 1 2 3 4 5 6 7 8 9 ');
  expect(performance.now() - startedAt).toBeGreaterThan(1_000);
});

test('a slow compressed body that keeps arriving is used: zstd is not offered', async () => {
  const text = Array.from({ length: 300 }, (_, index) => ((index * 7919) % 46656).toString(36)).join(' ');
  let received: Headers | undefined;
  // Like a real vendor: zstd when the request offers it, else gzip.
  const vendor = Bun.serve({
    port: 0,
    hostname: '127.0.0.1',
    idleTimeout: 0,
    fetch: (req) => {
      received = req.headers;
      const encoding = req.headers.get('accept-encoding')?.includes('zstd') ? 'zstd' : 'gzip';
      const body = (encoding === 'zstd' ? zstdCompressSync : gzipSync)(JSON.stringify({ text }));
      const size = Math.ceil(body.length / 10);
      return new Response(new ReadableStream({
        async start(controller) {
          for (let at = 0; at < body.length; at += size) {
            controller.enqueue(body.subarray(at, at + size));
            await Bun.sleep(100);
          }
          controller.close();
        },
      }), { headers: { 'content-encoding': encoding } });
    },
  });
  try {
    const startedAt = performance.now();
    const response = await fetchWithTimeout('test-provider', String(vendor.url), { headers: { 'xi-api-key': 'k' } }, {}, 500);
    expect((await readJson200<{ text: string }>('test-provider', 'Test', response, startedAt)).text).toBe(text);
    expect(performance.now() - startedAt).toBeGreaterThan(800);
    expect(received?.get('accept-encoding')).toBe('gzip, deflate, br');
    expect(received?.get('xi-api-key')).toBe('k');
  } finally {
    await vendor.stop(true);
  }
});
