import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import { AudioTooLargeError, AudioTooLongError, ProviderInputError } from '../providers/types';
import { AttemptLedger, classifyAttemptError, providerChainFailureResponse } from './transcribe-attempts';
import { stubEnv } from '../test-support/env';

// A valid, well-funded licensed user so the route reaches the provider chain.
// mock.module is process-wide in bun: keep the `redis` export (see
// transcribe.test.ts) or other files fail to load.
mock.module('../lib/redis', () => ({
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async () => ({ isValid: true, credits: 1000, cachedAt: 'cached' }),
  cacheLicense: async () => {},
}));

const { transcribeRoute } = await import('./transcribe');

function baseInput() {
  return {
    requestId: 'request-123',
    startTime: performance.now(),
    fallbackCount: 0,
    attemptFailures: [],
    lastError: undefined,
    lastInputError: undefined,
    sawUnavailable: false,
  };
}

async function body(response: Response) {
  return response.json() as Promise<Record<string, unknown>>;
}

describe('providerChainFailureResponse', () => {
  test('returns a fixed 400 when every provider rejects the request input', async () => {
    // A provider-sourced rejection: the upstream's wording is the clientReason.
    const inputError = new ProviderInputError('ElevenLabs', 422, 'invalid_language', 'language xx is not supported');
    const response = providerChainFailureResponse({
      ...baseInput(),
      provider: 'elevenlabs',
      fallbackCount: 2,
      lastError: inputError,
      lastInputError: inputError,
    });

    expect(response.status).toBe(400);
    expect(await body(response)).toEqual({
      error: 'Transcription input rejected',
      code: 'transcription_input_rejected',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#transcription_input_rejected',
      message: 'No transcription provider accepted this audio or its settings (for example the language).',
      requestId: 'request-123',
      provider: 'elevenlabs',
    });
  });

  test("keeps a server-written rejection's own hint in the 400", async () => {
    // No clientReason: the server wrote this text itself, so it is safe to send.
    const inputError = new ProviderInputError('OpenAI', 400, 'gpt-live-transcribe is a WebSocket-only model and is not served by /transcribe');
    const response = providerChainFailureResponse({
      ...baseInput(),
      provider: 'openai',
      lastError: inputError,
      lastInputError: inputError,
    });

    expect(response.status).toBe(400);
    expect((await body(response)).message).toBe(
      'No transcription provider accepted this request: OpenAI rejected input (400): gpt-live-transcribe is a WebSocket-only model and is not served by /transcribe',
    );
  });

  test('does not report a request error when any provider was unavailable', async () => {
    const inputError = new ProviderInputError('Groq', 400, 'unsupported audio');
    const response = providerChainFailureResponse({
      ...baseInput(),
      provider: 'deepgram',
      fallbackCount: 2,
      lastError: inputError,
      lastInputError: inputError,
      sawUnavailable: true,
    });

    expect(response.status).toBe(429);
    expect(await body(response)).toMatchObject({
      error: 'All providers unavailable',
      code: 'all_providers_unavailable',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#all_providers_unavailable',
      requestId: 'request-123',
    });
  });

  test('returns 502 for a self-only provider without echoing the upstream error', async () => {
    const response = providerChainFailureResponse({
      ...baseInput(),
      provider: 'google-chirp',
      lastError: new Error('Google Speech deadline exceeded'),
      sawUnavailable: true,
    });

    expect(response.status).toBe(502);
    expect(await body(response)).toEqual({
      error: 'google-chirp unavailable',
      code: 'provider_unavailable',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#provider_unavailable',
      message: 'google-chirp is currently unavailable. Please try again shortly.',
      requestId: 'request-123',
      provider: 'google-chirp',
    });
  });

  test('uses a useful default message when a self-only failure has no error', async () => {
    const response = providerChainFailureResponse({
      ...baseInput(),
      provider: 'azure-mai',
      sawUnavailable: true,
    });

    expect(response.status).toBe(502);
    expect(await body(response)).toEqual({
      error: 'azure-mai unavailable',
      code: 'provider_unavailable',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#provider_unavailable',
      message: 'azure-mai is currently unavailable. Please try again shortly.',
      requestId: 'request-123',
      provider: 'azure-mai',
    });
  });

  test('returns a retryable 429 only after a multi-provider chain is exhausted', async () => {
    const response = providerChainFailureResponse({
      ...baseInput(),
      provider: 'deepgram',
      fallbackCount: 2,
      attemptFailures: [
        { provider: 'deepgram', kind: 'timeout', attemptMs: 15_001 },
        { provider: 'groq', kind: 'rate_limit', status: 429 },
        { provider: 'elevenlabs', kind: 'upstream_5xx', status: 503 },
      ],
      lastError: new Error('ElevenLabs unavailable'),
      sawUnavailable: true,
    });

    expect(response.status).toBe(429);
    expect(await body(response)).toEqual({
      error: 'All providers unavailable',
      code: 'all_providers_unavailable',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#all_providers_unavailable',
      message: 'All transcription providers are currently rate-limited. Please try again shortly.',
      requestId: 'request-123',
    });
  });
});

// #2131: drive the real /transcribe route so the provider's own failure text
// comes from a real adapter, and check it reaches the log but not the reply.
describe('a clip the provider refuses for its size or its length', () => {
  // Through the ledger, not the route: the pre-buffer gate and the
  // Content-Length check refuse an oversized body before the adapter sees it.
  const refuse = async (error: Error) => {
    const ledger = new AttemptLedger('request-123', performance.now(), ['google-chirp'], {} as never);
    const response = ledger.recordFailure(classifyAttemptError(error, {
      provider: 'google-chirp', model: 'chirp_3', index: 0,
      attemptStart: performance.now(), reachedWire: false, hasNext: false,
    }));
    return { status: response?.status, body: await body(response!) };
  };

  test('over the size cap: names it in the same unit as the file (#2607)', async () => {
    const { status, body } = await refuse(new AudioTooLargeError('Google Chirp', 9_600_000, 9_500_000));

    expect(status).toBe(413);
    expect(body).toEqual({
      code: 'audio_too_large_for_provider',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#audio_too_large_for_provider',
      error: 'Audio too large for provider',
      message: 'google-chirp accepts at most 9.5 MB inline. Your audio is 9.60 MB.',
      requestId: 'request-123',
      provider: 'google-chirp',
      // Rounded down so the client never reads back more than the cap (#2704).
      max_size_mb: 9,
      actual_size_mb: 9.16,
    });
  });

  test('over the duration cap: names seconds, rounded up past the cap (#3084)', async () => {
    const { status, body } = await refuse(new AudioTooLongError('Google Chirp', 1_760_100, 9_500_000, 55.003, 55));

    expect(status).toBe(413);
    expect(body).toEqual({
      code: 'audio_too_large_for_provider',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#audio_too_large_for_provider',
      error: 'Audio too large for provider',
      message: 'google-chirp accepts at most 55 seconds inline. Your audio is about 56 seconds.',
      requestId: 'request-123',
      provider: 'google-chirp',
      max_seconds: 55,
      actual_seconds: 56,
      max_size_mb: 9,
      actual_size_mb: 1.68,
    });
  });
});

describe('transcribeRoute chain failure keeps provider text out of the reply (#2131)', () => {
  const MARKER = 'MARKER-2131-provider-text';
  const originalFetch = globalThis.fetch;
  let restoreEnv: Array<() => void> = [];
  const keys = ['ELEVENLABS_API_KEY', 'DEEPGRAM_API_KEY', 'GROQ_API_KEY', 'OPENAI_API_KEY'];

  beforeEach(() => {
    restoreEnv = keys.map((key) => stubEnv(key, `test-${key}`));
  });
  afterEach(() => {
    globalThis.fetch = originalFetch;
    for (const restore of restoreEnv) restore();
  });

  function transcribeRequest(provider: string): Request {
    const audio = new Uint8Array(2048);
    return new Request('http://localhost/transcribe?license_key=test-license&language=en-US', {
      method: 'POST',
      headers: {
        'Content-Type': 'audio/wav',
        'Content-Length': String(audio.byteLength),
        'X-STT-Provider': provider,
      },
      body: audio,
    });
  }

  async function run(provider: string) {
    const app = new Hono();
    app.post('/transcribe', transcribeRoute);
    const logged: string[] = [];
    const originalLog = console.log;
    console.log = ((...args: unknown[]) => { logged.push(args.map(String).join(' ')); }) as typeof console.log;
    let response: Response;
    try {
      response = await app.fetch(transcribeRequest(provider));
    } finally {
      console.log = originalLog;
    }
    const raw = await response.text();
    const fail = logged
      .filter((line) => line.startsWith('{'))
      .map((line) => JSON.parse(line) as { event: string; requestId?: string; kind?: string; status?: number; message?: string })
      .find((event) => event.event === 'transcribe.request_fail');
    return { response, raw, body: JSON.parse(raw) as Record<string, unknown>, fail };
  }

  // Deliberately departs from the issue's Done-when ("the marker is in the
  // log"): since #2163 the request_fail line is content-free, so the provider's
  // body reaches neither the client nor the log; the log keeps the status.
  test('every provider 400s with a marker body: fixed 400, marker in neither the reply nor the log', async () => {
    const called: string[] = [];
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('api.elevenlabs.io') || url.includes('api.deepgram.com') || url.includes('api.groq.com')) {
        called.push(new URL(url).hostname);
        return new Response(JSON.stringify({ detail: MARKER }), { status: 400 });
      }
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;

    const { response, raw, body, fail } = await run('elevenlabs');

    expect(called).toEqual(['api.elevenlabs.io', 'api.deepgram.com', 'api.groq.com']);
    expect(response.status).toBe(400);
    expect(body).toMatchObject({
      error: 'Transcription input rejected',
      code: 'transcription_input_rejected',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#transcription_input_rejected',
      message: 'No transcription provider accepted this audio or its settings (for example the language).',
      provider: 'elevenlabs',
    });
    expect(raw).not.toContain(MARKER);
    expect(fail).toMatchObject({ requestId: body.requestId, kind: 'all_providers_rejected_input', status: 400 });
    expect(JSON.stringify(fail)).not.toContain(MARKER);
  });

  test('every provider 400s with an empty body: still the fixed 400, not "HTTP 400"', async () => {
    // reason and clientReason are both `HTTP 400` here; the provider flag, not
    // text equality, decides who wrote the rejection (#2131 review).
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('api.elevenlabs.io') || url.includes('api.deepgram.com') || url.includes('api.groq.com')) {
        return new Response('', { status: 400 });
      }
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;

    const { response, body, fail } = await run('elevenlabs');

    expect(response.status).toBe(400);
    expect(body.message).toBe('No transcription provider accepted this audio or its settings (for example the language).');
    expect(fail).toMatchObject({ kind: 'all_providers_rejected_input', status: 400 });
  });

  test('a self-only provider whose fetch rejects: fixed 502, marker only in the log', async () => {
    const called: string[] = [];
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('api.openai.com')) {
        called.push('openai');
        throw new TypeError(MARKER);
      }
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;

    const { response, raw, body, fail } = await run('openai');

    expect(called.length).toBeGreaterThan(0);
    expect(response.status).toBe(502);
    expect(body).toMatchObject({
      error: 'openai unavailable',
      code: 'provider_unavailable',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#provider_unavailable',
      message: 'openai is currently unavailable. Please try again shortly.',
      provider: 'openai',
    });
    expect(raw).not.toContain(MARKER);
    expect(fail).toMatchObject({ requestId: body.requestId, kind: 'self_only_chain_failed' });
    expect(fail?.message).toContain(MARKER);
  });
});
