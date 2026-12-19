import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { SYNC_DEFAULT_MODEL, SYNC_MODELS, couldRouteThroughSync, isSyncModel, transcribeWithAssemblyAI } from './assemblyai';
import { getProviderDef } from '../lib/stt-models';
import { ProviderInputError, ProviderUnavailableError } from './types';
import { captureNoSpeechEvent, captureProviderEvent } from './test-support';
import { computeAssemblyAITranscriptionCost } from '../lib/cost-calculator';

const originalFetch = globalThis.fetch;

beforeEach(() => {
  process.env.ASSEMBLYAI_API_KEY = 'test-key';
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  delete process.env.ASSEMBLYAI_API_KEY;
});

const SYNC_URL = 'https://sync.assemblyai.com/v1/transcribe';
const UPLOAD_URL = 'https://api.assemblyai.com/v2/upload';
const CREATE_URL = 'https://api.assemblyai.com/v2/transcript';

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
}

// 48,000 bytes -> a clean 6s estimate at the 480,000 bytes/min heuristic
// (estimateSecondsFromBytes / BYTES_PER_MINUTE_ESTIMATE). Well under the
// sync-eligible threshold, and gives a predictable fallback-estimate value.
const SMALL_AUDIO = new ArrayBuffer(48_000);
// 900,000 bytes -> ~112.5s estimate, clearing the 100s sync-eligible
// threshold, so the sync fast path is skipped entirely.
const LARGE_AUDIO = new ArrayBuffer(900_000);

// The sync API runs only `SYNC_MODELS` (universal-3-6-pro), and no registry row
// is one, so the route can never hand the adapter a sync-eligible model today.
// The sync tests below call the adapter directly with the sync model to keep
// the (retained) sync code covered for a future sync-capable row.
const SYNC_CTX = { model: SYNC_DEFAULT_MODEL };

type Call = { url: string; method: string; body?: unknown };

/** Routes upload -> create -> poll -> delete for the async flow. Each poll
 * consumes one entry from `pollBodies` (the last repeats if polled more than
 * provided). Passing an error `uploadStatus`/`createStatus` short-circuits
 * the flow before the poll loop's real sleep — used by tests that only care
 * about request shape or fallback triggering, not full completion. */
function mockAsyncFlow(opts: {
  pollBodies: Array<{ status: number; body?: unknown; raw?: string; contentType?: string; readError?: boolean }>;
  uploadStatus?: { status: number; body?: unknown };
  createStatus?: { status: number; body?: unknown };
}) {
  const calls: Call[] = [];
  let pollIndex = 0;
  globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method || 'GET';

    if (url === UPLOAD_URL) {
      calls.push({ url, method });
      const { status, body } = opts.uploadStatus ?? { status: 200, body: { upload_url: 'https://cdn.assemblyai.com/upload/abc' } };
      return status === 200 ? jsonResponse(body) : new Response(JSON.stringify(body ?? {}), { status });
    }
    if (url === CREATE_URL && method === 'POST') {
      const parsedBody = JSON.parse(init!.body as string);
      calls.push({ url, method, body: parsedBody });
      const { status, body } = opts.createStatus ?? { status: 200, body: { id: 'transcript-123' } };
      return status === 200 ? jsonResponse(body) : new Response(JSON.stringify(body ?? {}), { status });
    }
    if (url.startsWith(`${CREATE_URL}/`) && method === 'GET') {
      calls.push({ url, method });
      const entry = opts.pollBodies[Math.min(pollIndex, opts.pollBodies.length - 1)];
      pollIndex += 1;
      if (entry.readError) {
        return readErrorResponse(entry.status);
      }
      if (entry.raw !== undefined) {
        return new Response(entry.raw, { status: entry.status, headers: entry.contentType ? { 'content-type': entry.contentType } : undefined });
      }
      return entry.status === 200 ? jsonResponse(entry.body) : new Response(JSON.stringify(entry.body ?? {}), { status: entry.status });
    }
    if (url.startsWith(`${CREATE_URL}/`) && method === 'DELETE') {
      calls.push({ url, method });
      return new Response(null, { status: 200 });
    }
    throw new Error(`Unexpected fetch: ${method} ${url}`);
  }) as unknown as typeof fetch;
  return calls;
}

/** A 200 whose body stream dies mid-read: `text()` rejects after a partial chunk. */
function readErrorResponse(status: number): Response {
  return new Response(new ReadableStream({
    start(c) {
      c.enqueue(new TextEncoder().encode('{"status":"completed","text":"SECRET-PARTIAL'));
      c.error(new Error('connection reset SECRET-PARTIAL'));
    },
  }), { status, headers: { 'content-type': 'application/json' } });
}

describe('couldRouteThroughSync', () => {
  const eligible = { model: SYNC_DEFAULT_MODEL, medical: false, language: 'en', estimatedSeconds: 6 };

  test('the sync model is universal-3-6-pro, never the retired universal-3-5-pro', () => {
    expect(SYNC_DEFAULT_MODEL).toBe('universal-3-6-pro');
    expect([...SYNC_MODELS]).toEqual(['universal-3-6-pro']);
    expect(isSyncModel('universal-3-5-pro')).toBe(false);
    expect(isSyncModel('UNIVERSAL-3-6-PRO')).toBe(true);
    expect(isSyncModel('universal-3-6-pro-medical')).toBe(false);
    expect(isSyncModel(undefined)).toBe(false);
  });

  test('model-gated: false for every registry model and for the default (a request runs the model it asked for)', () => {
    // No selectable row is a sync model today, so nothing routes through sync.
    for (const row of getProviderDef('assemblyai').models) {
      expect(couldRouteThroughSync({ ...eligible, model: row.id }), row.id).toBe(false);
    }
    expect(couldRouteThroughSync({ ...eligible, model: undefined })).toBe(false);
    expect(couldRouteThroughSync({ ...eligible, model: '' })).toBe(false);
    // The retired id is an alias the route resolves before this gate; raw, it is not sync either.
    expect(couldRouteThroughSync({ ...eligible, model: 'universal-3-5-pro' })).toBe(false);
  });

  test('true for a non-medical, explicit-language, short clip', () => {
    expect(couldRouteThroughSync(eligible)).toBe(true);
    expect(couldRouteThroughSync({ ...eligible, language: 'fr-FR' })).toBe(true);
  });

  test('false without an explicit language — undefined, blank, or "auto" (case-insensitive)', () => {
    expect(couldRouteThroughSync({ ...eligible, language: undefined })).toBe(false);
    expect(couldRouteThroughSync({ ...eligible, language: '   ' })).toBe(false);
    expect(couldRouteThroughSync({ ...eligible, language: 'auto' })).toBe(false);
    expect(couldRouteThroughSync({ ...eligible, language: 'AUTO' })).toBe(false);
  });

  test('false for the medical domain', () => {
    expect(couldRouteThroughSync({ ...eligible, medical: true })).toBe(false);
  });

  test('the eligible threshold sits 20s below the 120s sync hard cap', () => {
    expect(couldRouteThroughSync({ ...eligible, estimatedSeconds: 99.9 })).toBe(true);
    expect(couldRouteThroughSync({ ...eligible, estimatedSeconds: 100 })).toBe(false);
    expect(couldRouteThroughSync({ ...eligible, estimatedSeconds: 120 })).toBe(false);
  });
});

describe('transcribeWithAssemblyAI — sync fast path eligibility', () => {
  test('an explicit language + WAV + short clip goes straight to sync, never touching upload/create', async () => {
    const calls: Call[] = [];
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      calls.push({ url: String(input), method: 'POST' });
      return jsonResponse({ text: 'hello world', audio_duration_ms: 3000 });
    }) as unknown as typeof fetch;

    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX);
    expect(calls).toEqual([{ url: SYNC_URL, method: 'POST' }]);
    expect(result.source).toBe('assemblyai');
    expect(result.model).toBe(SYNC_DEFAULT_MODEL);
  });

  test('the sync request names the admitted model in X-AAI-Model', async () => {
    let header: string | null | undefined;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      header = new Headers(init?.headers).get('X-AAI-Model');
      return jsonResponse({ text: 'hello world', audio_duration_ms: 3000 });
    }) as unknown as typeof fetch;
    await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX);
    expect(header).toBe('universal-3-6-pro');
  });

  // The 2026-12 model gate. Before it, each of these hit sync and ran
  // universal-3-5-pro whatever was requested.
  test.each([
    ['no model (the default, assemblyai-stt-3-7)', {}],
    ['assemblyai-stt-3-7', { model: 'assemblyai-stt-3-7' }],
    ['universal-2', { model: 'universal-2' }],
  ])('a sync-shaped request for %s goes async and runs that model', async (_label, context) => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, context))
      .rejects.toThrow(ProviderInputError);
    expect(calls.map((c) => c.url)).toEqual([UPLOAD_URL, CREATE_URL]);
    expect(calls.some((c) => c.url === SYNC_URL)).toBe(false);
    const model = (context as { model?: string }).model ?? 'assemblyai-stt-3-7';
    const createBody = calls.find((c) => c.url === CREATE_URL)!.body as { speech_models: string[] };
    expect(createBody.speech_models[0]).toBe(model);
  });

  // The remaining eligibility gates are asserted by which endpoint gets hit
  // first, not by full completion — an immediate upload-phase error
  // short-circuits before the poll loop's real sleep.
  test('an absent/auto language skips sync and goes to async upload', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 500, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'auto', undefined, SYNC_CTX)).rejects.toThrow(ProviderUnavailableError);
    expect(calls).toEqual([{ url: UPLOAD_URL, method: 'POST' }]);
  });

  test('a non-WAV content type skips sync and goes to async upload', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 500, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US', undefined, SYNC_CTX)).rejects.toThrow(ProviderUnavailableError);
    expect(calls).toEqual([{ url: UPLOAD_URL, method: 'POST' }]);
  });

  test('medical domain skips sync even with an explicit language and WAV', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 500, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, { ...SYNC_CTX, domain: 'medical' }))
      .rejects.toThrow(ProviderUnavailableError);
    expect(calls).toEqual([{ url: UPLOAD_URL, method: 'POST' }]);
  });

  test('a clip whose byte-size estimate clears the sync threshold skips sync', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 500, body: {} } });
    await expect(transcribeWithAssemblyAI(LARGE_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX)).rejects.toThrow(ProviderUnavailableError);
    expect(calls).toEqual([{ url: UPLOAD_URL, method: 'POST' }]);
  });
});

describe('transcribeWithAssemblyAI — sync fast path behavior', () => {
  // Regression: sync matches the audio part's Content-Type against a fixed set
  // and 415s everything else ("unsupported audio Content-Type: 'audio/vnd.wave'").
  // macOS's UTType.preferredMIMEType returns `audio/vnd.wave` for a .wav file,
  // so forwarding the caller's spelling meant every macOS sync attempt 415'd and
  // silently fell through to async. See SYNC_AUDIO_CONTENT_TYPE.
  test('the audio part is canonical audio/wav even when the caller sent another WAV spelling', async () => {
    const calls: Call[] = [];
    let sentType: string | undefined;
    let sentFilename: string | undefined;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      calls.push({ url: String(input), method: 'POST' });
      const audioPart = (init?.body as FormData).get('audio') as File;
      sentType = audioPart.type;
      sentFilename = audioPart.name;
      return jsonResponse({ text: 'hello world', audio_duration_ms: 3000 });
    }) as unknown as typeof fetch;

    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/vnd.wave', 'en-US', undefined, SYNC_CTX);

    // Still eligible — the loose gate is unchanged, only the wire value is fixed.
    expect(calls).toEqual([{ url: SYNC_URL, method: 'POST' }]);
    expect(result.text).toBe('hello world');
    expect(sentType).toBe('audio/wav');
    expect(sentFilename).toBe('audio.wav');
  });

  test('a successful sync transcript reports the sync-only model and computed cost', async () => {
    globalThis.fetch = mock(async () => jsonResponse({ text: 'bonjour', audio_duration_ms: 60_000 })) as unknown as typeof fetch;

    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'fr-FR', undefined, SYNC_CTX);
    expect(result.text).toBe('bonjour');
    expect(result.language).toBe('fr-FR');
    expect(result.durationSeconds).toBe(60);
    // sync rate is $0.45/hr-equivalent -> 0.45/60 per minute; 60s = 1 min.
    expect(result.costUsd).toBeCloseTo(0.0075, 6);
  });

  test('an empty sync transcript is a zero-cost no_speech result with no async fallback', async () => {
    const calls: Call[] = [];
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      calls.push({ url: String(input), method: 'POST' });
      return jsonResponse({ text: '   ', audio_duration_ms: 1000 });
    }) as unknown as typeof fetch;

    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX);
    expect(result.source).toBe('no_speech');
    expect(result.costUsd).toBe(0);
    expect(calls).toEqual([{ url: SYNC_URL, method: 'POST' }]);
  });

  test('the sync no_speech log event records the upstream duration, and null when there is none', async () => {
    globalThis.fetch = mock(async () => jsonResponse({ text: '   ', audio_duration_ms: 1000 })) as unknown as typeof fetch;
    const reported = await captureNoSpeechEvent(
      () => transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX),
    );
    expect(reported.upstreamDurationSeconds).toBe(1);

    // No `audio_duration_ms`: the byte-estimate fallback lives below the empty
    // check, so nothing must stand in for the number AssemblyAI never sent.
    globalThis.fetch = mock(async () => jsonResponse({ text: '' })) as unknown as typeof fetch;
    const missing = await captureNoSpeechEvent(
      () => transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX),
    );
    expect(missing.upstreamDurationSeconds).toBeNull();
    expect(missing.upstreamDurationSeconds).not.toBe(6); // the 48,000-byte estimate
  });

  test('a missing/zero sync duration falls back to the byte-size estimate', async () => {
    globalThis.fetch = mock(async () => jsonResponse({ text: 'hi' })) as unknown as typeof fetch;

    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX);
    // 48,000 bytes -> 6s under the shared byte-size heuristic.
    expect(result.durationSeconds).toBe(6);
  });

  // Sync failures fall back to async — proven here by confirming the async
  // upload endpoint gets hit next, without waiting out a full poll cycle
  // (an immediate upload error short-circuits before the real poll sleep).
  test.each([
    ['a transport error', async () => { throw new TypeError('fetch failed'); }],
    ['a non-2xx response', async () => new Response('bad request', { status: 400 })],
    ['a malformed (non-JSON) body', async () => new Response('not json', { status: 200 })],
    ['a response missing the text field', async () => jsonResponse({ audio_duration_ms: 1000 })],
  ])('%s on sync falls back to attempting the async upload', async (_label, syncHandler) => {
    const calls: Call[] = [];
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      const url = String(input);
      calls.push({ url, method: 'POST' });
      if (url === SYNC_URL) return syncHandler();
      if (url === UPLOAD_URL) return new Response('boom', { status: 500 });
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;

    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX)).rejects.toThrow(ProviderUnavailableError);
    expect(calls.map((c) => c.url)).toEqual([SYNC_URL, UPLOAD_URL]);
  });

  test('a sync timeout at the 15s budget logs timeout diagnostics and falls back to async upload', async () => {
    const calls: Call[] = [];
    const logged: unknown[][] = [];
    const originalLog = console.log;
    console.log = ((...args: unknown[]) => { logged.push(args); }) as typeof console.log;
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      const url = String(input);
      calls.push({ url, method: 'POST' });
      if (url === SYNC_URL) {
        throw new DOMException('The operation was aborted', 'AbortError');
      }
      if (url === UPLOAD_URL) return new Response('boom', { status: 500 });
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;

    try {
      await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US', undefined, SYNC_CTX))
        .rejects.toThrow(ProviderUnavailableError);
    } finally {
      console.log = originalLog;
    }

    expect(calls.map((c) => c.url)).toEqual([SYNC_URL, UPLOAD_URL]);
    const timeoutEvent = logged.find((args) =>
      args[0] === 'provider.transport_error'
      && (args[1] as Record<string, unknown>).kind === 'timeout'
    );
    expect(timeoutEvent?.[1]).toMatchObject({
      provider: 'assemblyai',
      kind: 'timeout',
      timeoutMs: 15_000,
    });
    const fallbackEvent = logged.find((args) => args[0] === 'provider.sync_fallback');
    expect(fallbackEvent?.[1]).toMatchObject({
      reason: 'transport',
      message: 'assemblyai unavailable: timeout after 15000ms',
    });
    expect(logged.some((args) => args[0] === 'provider.sync_fallback_to_async')).toBe(true);
  });
});

describe('transcribeWithAssemblyAI — async request shape', () => {
  test('the upload timeout scales with the audio payload instead of using the 15s provider default', async () => {
    const audio = new ArrayBuffer(3_100_000); // 31 × 100 KB -> 31,000ms
    const logged: unknown[][] = [];
    const originalLog = console.log;
    console.log = ((...args: unknown[]) => { logged.push(args); }) as typeof console.log;
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      expect(String(input)).toBe(UPLOAD_URL);
      throw new DOMException('The operation was aborted', 'AbortError');
    }) as unknown as typeof fetch;

    let thrown: unknown;
    try {
      await transcribeWithAssemblyAI(audio, 'audio/mpeg', 'auto');
    } catch (error) {
      thrown = error;
    } finally {
      console.log = originalLog;
    }

    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect((thrown as ProviderUnavailableError).kind).toBe('timeout');
    expect((thrown as Error).message).toContain('timeout after 31000ms');
    const uploadStart = logged.find((args) =>
      args[0] === 'provider.request_start'
      && (args[1] as Record<string, unknown>).timeoutMs === 31_000
    );
    expect(uploadStart?.[1]).toMatchObject({ provider: 'assemblyai', timeoutMs: 31_000 });
  });

  // Each case only needs the create-phase request body, captured before an
  // immediate create-phase error short-circuits the flow ahead of the poll
  // loop's real sleep.
  test('an absent/auto language requests language_detection with the assemblyai-stt-3-7 fallback chain', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'auto')).rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({
      language_detection: true,
      speech_models: ['assemblyai-stt-3-7', 'universal-2'],
    });
  });

  test('an explicit non-default model sends only that model, no fallback chain', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'auto', undefined, { model: 'universal-2' }))
      .rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({ speech_models: ['universal-2'] });
  });

  test('an explicit BCP-47 language is stripped to its bare ISO-639-1 subtag', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'pt-BR')).rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({ language_code: 'pt' });
    expect((createCall.body as any).language_detection).toBeUndefined();
  });

  test('medical domain sets domain: medical-v1 on the create body', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US', undefined, { domain: 'medical' }))
      .rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({ domain: 'medical-v1' });
  });

  test('initial_prompt is parsed into bounded keyterms_prompt (separators split, short terms kept)', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US', 'HyperWhisper, SwiftUI\n- Fly.io'))
      .rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({ keyterms_prompt: ['HyperWhisper', 'SwiftUI', 'Fly.io'] });
  });

  test('no initial_prompt omits keyterms_prompt entirely', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect((createCall.body as any).keyterms_prompt).toBeUndefined();
  });

  test('a phrase over 6 words is dropped from keyterms_prompt, like the sync path', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US', 'one two three four five six seven, HyperWhisper'))
      .rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect((createCall.body as any).keyterms_prompt).toEqual(['HyperWhisper']);
  });

  test('a padded language is trimmed (" en-US " → language_code en), like the sync path', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', ' en-US ')).rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({ language_code: 'en' });
    expect((createCall.body as any).language_detection).toBeUndefined();
  });

  test('a language with an empty subtag ("-en") requests language_detection, never language_code ""', async () => {
    const calls = mockAsyncFlow({ pollBodies: [], createStatus: { status: 400, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', '-en')).rejects.toThrow(ProviderInputError);
    const createCall = calls.find((c) => c.url === CREATE_URL)!;
    expect(createCall.body).toMatchObject({ language_detection: true });
    expect((createCall.body as any).language_code).toBeUndefined();
  });
});

describe('transcribeWithAssemblyAI — async polling, billing, and cleanup', () => {
  test('a poll timeout stays classified at the 15s budget, is retried (#2923), and still deletes the transcript', async () => {
    const calls: Call[] = [];
    let polls = 0;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method || 'GET';
      calls.push({ url, method });
      if (url === UPLOAD_URL) {
        return jsonResponse({ upload_url: 'https://cdn.assemblyai.com/upload/abc' });
      }
      if (url === CREATE_URL && method === 'POST') {
        return jsonResponse({ id: 'transcript-timeout' });
      }
      if (url === `${CREATE_URL}/transcript-timeout` && method === 'GET') {
        polls += 1;
        if (polls === 1) throw new DOMException('The operation was aborted', 'AbortError');
        return jsonResponse({ status: 'completed', text: 'hello', audio_duration: 5, speech_model_used: 'assemblyai-stt-3-7' });
      }
      if (url === `${CREATE_URL}/transcript-timeout` && method === 'DELETE') {
        return new Response(null, { status: 200 });
      }
      throw new Error(`Unexpected fetch: ${method} ${url}`);
    }) as unknown as typeof fetch;

    let result: { text: string } | undefined;
    const transportError = await captureProviderEvent('provider.transport_error', async () => {
      result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'auto');
    });

    // The one timed-out poll is still classified at the 15 s budget, but it no
    // longer abandons the running job: the next poll returns the transcript.
    expect(transportError).toMatchObject({ kind: 'timeout', timeoutMs: 15_000 });
    expect(result?.text).toBe('hello');
    expect(calls).toEqual([
      { url: UPLOAD_URL, method: 'POST' },
      { url: CREATE_URL, method: 'POST' },
      { url: `${CREATE_URL}/transcript-timeout`, method: 'GET' },
      { url: `${CREATE_URL}/transcript-timeout`, method: 'GET' },
      { url: `${CREATE_URL}/transcript-timeout`, method: 'DELETE' },
    ]);
  }, 15_000);

  test('bills the model that actually ran, computes cost off it, and cleans up the transcript on success', async () => {
    const calls = mockAsyncFlow({
      pollBodies: [{ status: 200, body: { status: 'completed', text: 'hola', audio_duration: 120, speech_model_used: 'universal-2', language_code: 'es' } }],
    });
    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'auto');
    expect(result.model).toBe('universal-2');
    // universal-2 rate 0.15/60 per minute; 120s = 2 min -> 2 * 0.0025 = 0.005
    expect(result.costUsd).toBeCloseTo(0.005, 6);
    const deleteCall = calls.find((c) => c.method === 'DELETE');
    expect(deleteCall?.url).toBe(`${CREATE_URL}/transcript-123`);
  }, 10_000);

  test('a prompt of only over-long phrases sends no keyterms_prompt and bills no keyterms add-on', async () => {
    const completed = { status: 200, body: { status: 'completed', text: 'hello', audio_duration: 120, speech_model_used: 'assemblyai-stt-3-7' } };
    const longOnly = mockAsyncFlow({ pollBodies: [completed] });
    const withoutAddOn = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en', 'one two three four five six seven');
    expect((longOnly.find((c) => c.url === CREATE_URL)!.body as any).keyterms_prompt).toBeUndefined();

    const withShort = mockAsyncFlow({ pollBodies: [completed] });
    const withAddOn = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en', 'HyperWhisper');
    expect((withShort.find((c) => c.url === CREATE_URL)!.body as any).keyterms_prompt).toEqual(['HyperWhisper']);

    expect(withoutAddOn.costUsd).toBeCloseTo(computeAssemblyAITranscriptionCost(120, 'assemblyai-stt-3-7', false, false), 6);
    expect(withAddOn.costUsd).toBeCloseTo(computeAssemblyAITranscriptionCost(120, 'assemblyai-stt-3-7', false, true), 6);
    expect(withAddOn.costUsd).toBeGreaterThan(withoutAddOn.costUsd);
  }, 20_000);

  test('an unrecognized speech_model_used bills the requested model; a non-positive duration falls back to the byte estimate', async () => {
    mockAsyncFlow({
      pollBodies: [{ status: 200, body: { status: 'completed', text: 'hola', audio_duration: 0, speech_model_used: 'some-future-model' } }],
    });
    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'auto');
    expect(result.model).toBe('assemblyai-stt-3-7');
    expect(result.durationSeconds).toBe(6); // 48,000 bytes -> 6s estimate
  }, 10_000);

  test('an empty completed transcript is a zero-cost no_speech result', async () => {
    mockAsyncFlow({ pollBodies: [{ status: 200, body: { status: 'completed', text: '', audio_duration: 10 } }] });
    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US');
    expect(result.source).toBe('no_speech');
    expect(result.costUsd).toBe(0);
  }, 10_000);

  test('the async no_speech log event records the upstream duration, and null when there is none', async () => {
    mockAsyncFlow({ pollBodies: [{ status: 200, body: { status: 'completed', text: '', audio_duration: 10 } }] });
    const reported = await captureNoSpeechEvent(
      () => transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US'),
    );
    expect(reported.upstreamDurationSeconds).toBe(10);

    mockAsyncFlow({ pollBodies: [{ status: 200, body: { status: 'completed', text: '' } }] });
    const missing = await captureNoSpeechEvent(
      () => transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US'),
    );
    expect(missing.upstreamDurationSeconds).toBeNull();
  }, 10_000);

  test('a failed transcript job (HTTP 200, status:"error") throws ProviderInputError and still cleans up', async () => {
    const calls = mockAsyncFlow({ pollBodies: [{ status: 200, body: { status: 'error', error: 'unreadable audio' } }] });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderInputError);
    const deleteCall = calls.find((c) => c.method === 'DELETE');
    expect(deleteCall?.url).toBe(`${CREATE_URL}/transcript-123`);
  }, 10_000);

  test('polling survives a transient poll error and succeeds on the next attempt', async () => {
    const calls = mockAsyncFlow({
      pollBodies: [
        { status: 503, body: { error: 'temporarily unavailable' } },
        { status: 200, body: { status: 'completed', text: 'recovered', audio_duration: 3 } },
      ],
    });
    const result = await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US');
    expect(result.text).toBe('recovered');
    expect(calls.filter((c) => c.url.startsWith(`${CREATE_URL}/`) && c.method === 'GET').length).toBe(2);
  }, 10_000);

  test('a malformed 200 poll body is retried and logs a parse_error with its shape and none of its text', async () => {
    const html = '<html><body>502 Bad Gateway</body></html>';
    mockAsyncFlow({
      pollBodies: [
        { status: 200, raw: html, contentType: 'text/html' },
        { status: 200, body: { status: 'completed', text: 'recovered', audio_duration: 3 } },
      ],
    });

    const details = await captureProviderEvent('provider.parse_error', async () => {
      expect((await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).text).toBe('recovered');
    });
    expect(details).toMatchObject({ phase: 'poll', failure: 'parse', polls: 1, contentType: 'text/html', bodyLength: html.length, bodyKind: 'html' });
    expect(details).not.toHaveProperty('bodyPreview');
    expect(JSON.stringify(details)).not.toContain('Bad Gateway');
  }, 10_000);

  test('a 200 poll whose body fails to read is retried and logs a read parse_error with none of its text', async () => {
    const calls = mockAsyncFlow({
      pollBodies: [
        { status: 200, readError: true },
        { status: 200, body: { status: 'completed', text: 'recovered', audio_duration: 3 } },
      ],
    });

    const details = await captureProviderEvent('provider.parse_error', async () => {
      expect((await transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).text).toBe('recovered');
    });
    expect(details).toMatchObject({ phase: 'poll', failure: 'read', polls: 1, contentType: 'application/json', errorName: 'Error' });
    expect(details).not.toHaveProperty('bodyLength');
    expect(JSON.stringify(details)).not.toContain('SECRET-PARTIAL');
    expect(calls.filter((c) => c.url.startsWith(`${CREATE_URL}/`) && c.method === 'GET').length).toBe(2);
  }, 10_000);

  test('a 401/403 during polling throws immediately without retrying', async () => {
    const calls = mockAsyncFlow({ pollBodies: [{ status: 401, body: { error: 'bad key' } }] });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US'))
      .rejects.toThrow('AssemblyAI API key is invalid or unauthorized');
    expect(calls.filter((c) => c.url.startsWith(`${CREATE_URL}/`) && c.method === 'GET').length).toBe(1);
  }, 10_000);
});

describe('transcribeWithAssemblyAI — upstream error mapping (upload phase)', () => {
  test('401 maps to a plain (non-fallback) Error', async () => {
    mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 401, body: { error: 'unauthorized' } } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US'))
      .rejects.toThrow('AssemblyAI API key is invalid or unauthorized');
  });

  test('429 maps to ProviderUnavailableError (retryable via the fallback chain)', async () => {
    mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 429, body: { error: 'rate limited' } } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderUnavailableError);
  });

  test('402 maps to ProviderUnavailableError (upstream billing failure, not a client error)', async () => {
    mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 402, body: { error: 'insufficient funds' } } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderUnavailableError);
  });

  test('a 5xx maps to ProviderUnavailableError', async () => {
    mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 503, body: { error: 'boom' } } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderUnavailableError);
  });

  test('an unmapped 4xx maps to ProviderInputError carrying the status', async () => {
    mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 400, body: { error: 'bad request' } } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderInputError);
  });

  test('a malformed (non-JSON) upload response throws ProviderUnavailableError', async () => {
    globalThis.fetch = mock(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === UPLOAD_URL) return new Response('not json', { status: 200 });
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderUnavailableError);
  });

  test('an upload response missing upload_url throws ProviderUnavailableError', async () => {
    mockAsyncFlow({ pollBodies: [], uploadStatus: { status: 200, body: {} } });
    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/mpeg', 'en-US')).rejects.toThrow(ProviderUnavailableError);
  });
});

describe('transcribeWithAssemblyAI — configuration', () => {
  test('throws a plain Error when ASSEMBLYAI_API_KEY is not configured', async () => {
    delete process.env.ASSEMBLYAI_API_KEY;
    let called = false;
    globalThis.fetch = mock(async () => { called = true; return jsonResponse({}); }) as unknown as typeof fetch;

    await expect(transcribeWithAssemblyAI(SMALL_AUDIO, 'audio/wav', 'en-US')).rejects.toThrow('ASSEMBLYAI_API_KEY not configured');
    expect(called).toBe(false);
  });
});
