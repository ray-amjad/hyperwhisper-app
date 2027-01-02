import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { AudioTooLargeError, AudioTooLongError, ProviderUnavailableError } from './types';
import { computeGoogleChirpTranscriptionCost } from '../lib/cost-calculator';
import { GOOGLE_CHIRP_INLINE_MAX_BYTES } from '../lib/constants';
import * as realGoogleAuth from '../lib/google-auth';
import { captureNoSpeechEvent } from './test-support';
import { stubEnv } from '../test-support/env';

// ---------------------------------------------------------------------------
// Mock the GCS scratch-storage module. google-chirp.ts only knows the shape
// of TranscriptionAudioRef/Upload — the real module does real network I/O,
// which these tests must never touch.
// ---------------------------------------------------------------------------
let gcsConfigured = false;
let uploadResult = {
  bucket: 'test-bucket',
  objectName: 'stt-temp/audio.wav',
  gcsUri: 'gs://test-bucket/stt-temp/audio.wav',
};
let uploadShouldThrow: Error | null = null;
const uploadCalls: Array<{ bytes: number; contentType: string }> = [];
const deleteCalls: Array<{ bucket: string; objectName: string }> = [];

mock.module('./gcs-storage', () => ({
  isGcsTranscriptionBucketConfigured: () =>
    gcsConfigured || Boolean(process.env.GOOGLE_SPEECH_GCS_BUCKET?.trim()),
  uploadTranscriptionAudio: async (audio: ArrayBuffer, contentType: string) => {
    uploadCalls.push({ bytes: audio.byteLength, contentType });
    if (uploadShouldThrow) throw uploadShouldThrow;
    return uploadResult;
  },
  deleteTranscriptionAudio: async (ref: { bucket: string; objectName: string }) => {
    deleteCalls.push(ref);
  },
}));

// ---------------------------------------------------------------------------
// Mock the Google OAuth helper — no real service-account JSON or Redis.
//
// The factory spreads the real module first and overrides only the two
// functions google-chirp.ts calls. bun's module registry is process-wide, so a
// factory that lists exports instead of spreading deletes the rest for every
// other file in the run: an earlier version of this mock omitted
// `createGoogleAuth`, and `lib/google-auth.test.ts` — which imports the module
// for real — got this factory instead and failed with "createGoogleAuth is not
// a function". Keep the spread when adding an override here.
// ---------------------------------------------------------------------------
let accessToken = 'test-access-token';
let invalidateCalls = 0;

mock.module('../lib/google-auth', () => ({
  ...realGoogleAuth,
  getGoogleAccessToken: async () => accessToken,
  invalidateGoogleAccessToken: async () => { invalidateCalls += 1; },
}));

// ---------------------------------------------------------------------------
// Mock global fetch (same pattern as azure-mai.test.ts) rather than the
// shared providers/utils module — bun's module registry is process-wide, and
// overriding fetchWithTimeout there would leak into every other provider's
// test file that imports it for real. Real fetchWithTimeout still runs, so
// the actual AbortController/timeout wiring is exercised end to end.
// ---------------------------------------------------------------------------
type FetchHandler = (url: string, init: RequestInit) => Response | Promise<Response>;
let fetchHandler: FetchHandler = () => new Response('unhandled', { status: 500 });
const originalFetch = globalThis.fetch;

const { transcribeWithGoogleChirp } = await import('./google-chirp');

let restoreEnv: Array<() => void> = [];

beforeEach(() => {
  restoreEnv = [
    stubEnv('GOOGLE_PROJECT_ID', 'test-project'),
    stubEnv('GOOGLE_SPEECH_REGION', undefined),
  ];

  gcsConfigured = false;
  uploadResult = {
    bucket: 'test-bucket',
    objectName: 'stt-temp/audio.wav',
    gcsUri: 'gs://test-bucket/stt-temp/audio.wav',
  };
  uploadShouldThrow = null;
  uploadCalls.length = 0;
  deleteCalls.length = 0;
  accessToken = 'test-access-token';
  invalidateCalls = 0;
  fetchHandler = () => new Response('unhandled', { status: 500 });
  globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) =>
    fetchHandler(String(input), init ?? {})) as unknown as typeof fetch;
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  gcsConfigured = false;
  for (const restore of restoreEnv) restore();
});

function syncRecognizeResponse(transcript = 'hello world', languageCode = 'en-US', totalBilledDuration?: string) {
  return Response.json({
    results: transcript ? [{ alternatives: [{ transcript }], languageCode }] : [],
    metadata: totalBilledDuration ? { totalBilledDuration } : {},
  });
}

async function recordTimeouts<T>(run: (delays: number[]) => Promise<T>): Promise<T> {
  const delays: number[] = [];
  const originalSetTimeout = globalThis.setTimeout;
  globalThis.setTimeout = ((handler: (...args: unknown[]) => void, delay?: number, ...args: unknown[]) => {
    const timeoutMs = delay ?? 0;
    delays.push(timeoutMs);
    if (timeoutMs === 500 || timeoutMs === 750) {
      handler(...args);
      return 0;
    }
    return originalSetTimeout(handler, timeoutMs, ...args);
  }) as typeof setTimeout;

  try {
    return await run(delays);
  } finally {
    globalThis.setTimeout = originalSetTimeout;
  }
}

async function runWithFastPollClock<T>(run: () => Promise<T>): Promise<T> {
  let nowMs = 0;
  const originalNow = performance.now;
  const originalSetTimeout = globalThis.setTimeout;

  performance.now = () => nowMs;
  globalThis.setTimeout = ((handler: (...args: unknown[]) => void, delay?: number, ...args: unknown[]) => {
    const timeoutMs = delay ?? 0;
    if (timeoutMs === 500 || timeoutMs === 750) {
      nowMs += timeoutMs;
      handler(...args);
      return 0;
    }
    return originalSetTimeout(handler, timeoutMs, ...args);
  }) as typeof setTimeout;

  try {
    return await run();
  } finally {
    performance.now = originalNow;
    globalThis.setTimeout = originalSetTimeout;
  }
}

describe('transcribeWithGoogleChirp — input gates (no upstream call)', () => {
  test('throws a plain Error when GOOGLE_PROJECT_ID is not configured', async () => {
    delete process.env.GOOGLE_PROJECT_ID;
    await expect(transcribeWithGoogleChirp(new ArrayBuffer(100), 'audio/wav'))
      .rejects.toThrow('GOOGLE_PROJECT_ID not configured');
    expect((globalThis.fetch as any).mock.calls.length).toBe(0);
  });

  test('rejects audio over the inline byte cap with AudioTooLargeError when no GCS bucket is configured', async () => {
    gcsConfigured = false;
    const oversized = new ArrayBuffer(GOOGLE_CHIRP_INLINE_MAX_BYTES + 1);
    const error = await transcribeWithGoogleChirp(oversized, 'audio/wav').catch((e: unknown) => e);
    expect(error).toBeInstanceOf(AudioTooLargeError);
    // Over both caps: the size is the one to name.
    expect(error).not.toBeInstanceOf(AudioTooLongError);
    expect((globalThis.fetch as any).mock.calls.length).toBe(0);
    expect(uploadCalls.length).toBe(0);
  });

  test('rejects audio that fits the byte cap but exceeds the ~55s inline duration cap, when no GCS bucket is configured', async () => {
    gcsConfigured = false;
    // webm ~8,000 bytes/sec estimate: 480,000 bytes ~= 60s, over the 55s inline
    // cutoff, but nowhere near the 9.5MB byte cap.
    const audio = new ArrayBuffer(480_000);
    await expect(transcribeWithGoogleChirp(audio, 'audio/webm')).rejects.toThrow(AudioTooLongError);
    expect((globalThis.fetch as any).mock.calls.length).toBe(0);
  });
});

describe('transcribeWithGoogleChirp — inline sync recognize path', () => {
  test('calls sync recognize (not batchRecognize) and returns transcript, language, duration and cost', async () => {
    fetchHandler = (url) => {
      expect(url).toContain(':recognize');
      expect(url).not.toContain('batchRecognize');
      return syncRecognizeResponse('hello world', 'en-US', '5.5s');
    };
    const result = await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav');
    expect(result.text).toBe('hello world');
    expect(result.language).toBe('en-US');
    expect(result.durationSeconds).toBe(5.5);
    expect(result.source).toBe('google-chirp');
    expect(result.costUsd).toBeCloseTo(computeGoogleChirpTranscriptionCost(5.5), 8);
    expect((globalThis.fetch as any).mock.calls.length).toBe(1);
  });

  test('sends the exact BCP-47 code (not lowercased) for a monolingual language', async () => {
    let sentBody: any;
    fetchHandler = (_url, init) => {
      sentBody = JSON.parse(init.body as string);
      return syncRecognizeResponse('bonjour', 'fr-FR', '2s');
    };
    await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav', 'fr-FR');
    expect(sentBody.config.languageCodes).toEqual(['fr-FR']);
  });

  test('treats "auto" (any case) as the unrestricted-detection sentinel, not a monolingual code', async () => {
    let sentBody: any;
    fetchHandler = (_url, init) => {
      sentBody = JSON.parse(init.body as string);
      return syncRecognizeResponse('hi', 'en-US', '1s');
    };
    await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav', 'AUTO');
    expect(sentBody.config.languageCodes).toEqual(['auto']);
  });

  test('an empty result set maps to a zero-cost no_speech result', async () => {
    fetchHandler = () => syncRecognizeResponse('', 'en-US');
    const result = await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav');
    expect(result.source).toBe('no_speech');
    expect(result.text).toBe('');
    expect(result.costUsd).toBe(0);
  });

  test('a no_speech with no totalBilledDuration logs a null upstream duration, never our byte estimate', async () => {
    // `durationSeconds` is overwritten with estimateAudioSeconds() BEFORE the
    // empty check, so the logged value must come from the raw parse instead.
    const audioBytes = 160_000; // wav @ 32,000 B/s => a 5 s estimate we must NOT log
    fetchHandler = () => syncRecognizeResponse('', 'en-US'); // no metadata at all
    const estimated = await captureNoSpeechEvent(
      () => transcribeWithGoogleChirp(new ArrayBuffer(audioBytes), 'audio/wav'),
    );
    expect(estimated.upstreamDurationSeconds).toBeNull();
    expect(estimated.upstreamDurationSeconds).not.toBe(5);

    fetchHandler = () => syncRecognizeResponse('', 'en-US', '7s');
    const reported = await captureNoSpeechEvent(
      () => transcribeWithGoogleChirp(new ArrayBuffer(audioBytes), 'audio/wav'),
    );
    expect(reported.upstreamDurationSeconds).toBe(7);
  });

  test('falls back to a byte-length duration estimate when totalBilledDuration is missing, instead of zero-billing', async () => {
    fetchHandler = () => syncRecognizeResponse('hello', 'en-US'); // no metadata at all
    const audioBytes = 160_000; // wav @ 32,000 B/s estimate => 5s
    const result = await transcribeWithGoogleChirp(new ArrayBuffer(audioBytes), 'audio/wav');
    expect(result.durationSeconds).toBeCloseTo(5, 5);
    expect(result.costUsd).toBeCloseTo(computeGoogleChirpTranscriptionCost(5), 8);
  });

  test('carries the mocked Google access token as a Bearer Authorization header', async () => {
    accessToken = 'abc-123-token';
    let authHeader = '';
    fetchHandler = (_url, init) => {
      authHeader = (init.headers as Record<string, string>)['Authorization'];
      return syncRecognizeResponse('hi');
    };
    await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav');
    expect(authHeader).toBe('Bearer abc-123-token');
  });
});

describe('transcribeWithGoogleChirp — phrase-list adaptation', () => {
  test('sends the vocabulary as an inline phrase set', async () => {
    let sentBody: any;
    fetchHandler = (_url, init) => {
      sentBody = JSON.parse(init.body as string);
      return syncRecognizeResponse('hi');
    };

    await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav', 'en-US', 'HyperWhisper, Drizzle');
    expect(sentBody.config.adaptation).toEqual({
      phraseSets: [{ inlinePhraseSet: { phrases: [{ value: 'HyperWhisper' }, { value: 'Drizzle' }] } }],
    });
  });

  test('omits adaptation entirely when there is no vocabulary', async () => {
    let sentBody: any;
    fetchHandler = (_url, init) => {
      sentBody = JSON.parse(init.body as string);
      return syncRecognizeResponse('hi');
    };

    await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav');
    expect(sentBody.config.adaptation).toBeUndefined();
  });

  test('retries once without adaptation when Google rejects the phrase set, and keeps the transcript', async () => {
    const bodies: any[] = [];
    fetchHandler = (_url, init) => {
      const body = JSON.parse(init.body as string);
      bodies.push(body);
      if (body.config.adaptation) {
        return new Response('{"error":{"status":"NOT_FOUND"}}', { status: 404 });
      }
      return syncRecognizeResponse('kept the transcript');
    };

    const result = await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav', 'en-US', 'HyperWhisper');
    expect(result.text).toBe('kept the transcript');
    expect(bodies.length).toBe(2);
    expect(bodies[0].config.adaptation).toBeDefined();
    expect(bodies[1].config.adaptation).toBeUndefined();
    // the retry keeps every other config field.
    expect(bodies[1].config.model).toBe('chirp_3');
    expect(bodies[1].config.languageCodes).toEqual(['en-US']);
  });

  test('does not retry a 400 whose body is not about the phrase set', async () => {
    // The sync ~60s duration cap, a bad audio config and a wrong region are all
    // 400s. Re-sending the same payload just fails again on a selfOnly provider.
    let calls = 0;
    fetchHandler = () => {
      calls += 1;
      return new Response('{"error":{"status":"INVALID_ARGUMENT","message":"Invalid audio duration"}}', { status: 400 });
    };

    await expect(
      transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav', 'en-US', 'HyperWhisper'),
    ).rejects.toThrow();
    expect(calls).toBe(1);
  });

  test('retries a 400 that names the phrase set', async () => {
    const bodies: any[] = [];
    fetchHandler = (_url, init) => {
      const body = JSON.parse(init.body as string);
      bodies.push(body);
      if (body.config.adaptation) {
        return new Response('{"error":{"message":"Invalid inlinePhraseSet in adaptation"}}', { status: 400 });
      }
      return syncRecognizeResponse('kept it');
    };

    const result = await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav', 'en-US', 'HyperWhisper');
    expect(result.text).toBe('kept it');
    expect(bodies.length).toBe(2);
  });

  test('does not retry a rejection when there was no vocabulary to drop', async () => {
    let calls = 0;
    fetchHandler = () => {
      calls += 1;
      return new Response('bad request', { status: 400 });
    };

    await expect(transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav')).rejects.toThrow();
    expect(calls).toBe(1);
  });
});

describe('transcribeWithGoogleChirp — sync recognize error mapping', () => {
  test('401 maps to a plain Error (invalid/expired credentials)', async () => {
    fetchHandler = () => new Response('unauthorized', { status: 401 });
    await expect(transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'))
      .rejects.toThrow('Google Speech credentials are invalid or expired');
  });

  test('403 maps to a plain Error (access denied)', async () => {
    fetchHandler = () => new Response('forbidden', { status: 403 });
    await expect(transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'))
      .rejects.toThrow('Google Speech access denied');
  });

  test('429 maps to ProviderUnavailableError (Chirp is self-only, but the request itself may be retried)', async () => {
    fetchHandler = () => new Response('rate limited', { status: 429 });
    await expect(transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'))
      .rejects.toThrow(ProviderUnavailableError);
  });

  test('a 5xx maps to ProviderUnavailableError', async () => {
    fetchHandler = () => new Response('boom', { status: 503 });
    await expect(transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'))
      .rejects.toThrow(ProviderUnavailableError);
  });

  test('an unmapped 4xx surfaces as a plain Error carrying the status', async () => {
    fetchHandler = () => new Response('bad request', { status: 400 });
    await expect(transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'))
      .rejects.toThrow('Google Chirp error: 400');
  });
});

describe('transcribeWithGoogleChirp — successful response decoding boundaries', () => {
  // Every Speech 200 goes through the shared `readJson200` contract (#2176):
  // a bad body is a retryable `bad_response`, so the route answers a 502, not
  // the 500 a plain Error gave.
  async function expectBadResponse(phase: string, run: () => Promise<unknown>) {
    const error = await run().then(() => null, (e: unknown) => e);
    expect(error).toBeInstanceOf(ProviderUnavailableError);
    expect((error as ProviderUnavailableError).kind).toBe('bad_response');
    expect((error as ProviderUnavailableError).status).toBe(200);
    expect((error as Error).message).toBe(`Google Chirp ${phase} unavailable: malformed 200 response body`);
  }

  test('rejects an empty sync response as a bad_response', async () => {
    fetchHandler = () => new Response('', {
      status: 200,
      headers: {
        'Content-Type': 'application/json',
        'Content-Encoding': 'gzip',
      },
    });

    await expectBadResponse('sync_recognize', () => transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'));
    expect((globalThis.fetch as any).mock.calls.length).toBe(1);
  });

  test('rejects a non-JSON sync response as a bad_response with no part of the body', async () => {
    const upstreamBody = '<html>temporary proxy response</html>';
    fetchHandler = () => new Response(upstreamBody, {
      status: 200,
      headers: { 'Content-Type': 'text/html' },
    });

    await expectBadResponse('sync_recognize', () => transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'));
    expect((globalThis.fetch as any).mock.calls.length).toBe(1);
  });

  test.each([
    ['null', 'null'],
    ['an array', '[{"alternatives":[]}]'],
    ['a bare string', '"ok"'],
  ])('rejects a sync 200 whose JSON is %s as a bad_response, not a 500', async (_label, body) => {
    fetchHandler = () => new Response(body, { status: 200, headers: { 'Content-Type': 'application/json' } });

    await expectBadResponse('sync_recognize', () => transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'));
  });

  test('rejects a sync 200 whose body read resets as a bad_response', async () => {
    fetchHandler = () => new Response(
      new ReadableStream({ start(controller) { controller.error(new Error('connection reset')); } }),
      { status: 200, headers: { 'Content-Type': 'application/json' } },
    );

    await expectBadResponse('sync_recognize', () => transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav'));
  });

  test('a truncated 200 JSON body logs no part of the transcript, only its shape (issue #1069)', async () => {
    const marker = 'zebracanary';
    fetchHandler = () => new Response(`{"results":[{"alternatives":[{"transcript":"my password is ${marker}"}],"languageCode":"en-us"}],"me`, {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
    const logged: unknown[][] = [];
    const originalLog = console.log;
    console.log = ((...args: unknown[]) => { logged.push(args); }) as typeof console.log;
    let thrown: unknown;
    try {
      await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav');
    } catch (error) {
      thrown = error;
    } finally {
      console.log = originalLog;
    }
    // A truncated 200 is a retryable `bad_response` (the route answers 502),
    // the same as ElevenLabs, not the plain Error that gave a 500. The
    // behaviour came with readJson200 (#2176); #1106 asked for it pinned here.
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect((thrown as ProviderUnavailableError).kind).toBe('bad_response');
    expect((thrown as ProviderUnavailableError).status).toBe(200);
    expect((thrown as Error).message).toBe('Google Chirp sync_recognize unavailable: malformed 200 response body');
    expect((thrown as Error).message).not.toContain(marker);
    const event = logged
      .map(([line]) => JSON.parse(line as string) as Record<string, unknown>)
      .find((entry) => entry.event === 'provider.parse_error');
    if (!event) throw new Error('no provider.parse_error event was logged');
    for (const value of Object.values(event)) expect(String(value)).not.toContain(marker);
    expect(event.bodyKind).toBe('json_truncated');
  });
});

describe('transcribeWithGoogleChirp — GCS + batchRecognize path', () => {
  beforeEach(() => {
    gcsConfigured = true;
  });

  function bigAudio() {
    return new ArrayBuffer(GOOGLE_CHIRP_INLINE_MAX_BYTES + 1); // forces gcs+batch on bytes alone
  }

  test('uploads to GCS, submits+polls batchRecognize, merges the file-level metadata, and deletes the scratch object on success', async () => {
    let pollCount = 0;
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) {
        return Response.json({ name: 'operations/op-1' });
      }
      if (url.endsWith(':cancel')) {
        throw new Error('must not cancel a successfully completed operation');
      }
      pollCount += 1;
      if (pollCount === 1) {
        return Response.json({ done: false });
      }
      return Response.json({
        done: true,
        response: {
          results: {
            [uploadResult.gcsUri]: {
              transcript: {
                results: [{ alternatives: [{ transcript: 'batched transcript' }], languageCode: 'en-US' }],
              },
              // The documented gotcha: totalBilledDuration lives on the
              // file-level `metadata`, NOT on `transcript.metadata`.
              metadata: { totalBilledDuration: '12.3s' },
            },
          },
        },
      });
    };

    const result = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav');

    expect(result.text).toBe('batched transcript');
    expect(result.language).toBe('en-US');
    expect(result.durationSeconds).toBe(12.3);
    expect(result.source).toBe('google-chirp');
    expect(uploadCalls).toEqual([{ bytes: GOOGLE_CHIRP_INLINE_MAX_BYTES + 1, contentType: 'audio/wav' }]);
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
    // batchRecognize submit + at least 2 polls (done:false then done:true).
    expect((globalThis.fetch as any).mock.calls.length).toBeGreaterThanOrEqual(3);
  });

  test('re-submits the batch operation without adaptation when the phrase set is rejected', async () => {
    const submitted: any[] = [];
    fetchHandler = (url, init) => {
      if (url.includes(':batchRecognize')) {
        const body = JSON.parse(init.body as string);
        submitted.push(body);
        if (body.config.adaptation) {
          return new Response('{"error":{"status":"NOT_FOUND"}}', { status: 404 });
        }
        return Response.json({ name: 'operations/op-3' });
      }
      return Response.json({
        done: true,
        response: {
          results: {
            [uploadResult.gcsUri]: {
              transcript: { results: [{ alternatives: [{ transcript: 'batched anyway' }] }] },
              metadata: { totalBilledDuration: '30s' },
            },
          },
        },
      });
    };

    const result = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav', 'en-US', 'HyperWhisper');
    expect(result.text).toBe('batched anyway');
    expect(submitted.length).toBe(2);
    expect(submitted[0].config.adaptation).toBeDefined();
    expect(submitted[1].config.adaptation).toBeUndefined();
    // one upload only — the retry re-uses the same GCS object.
    expect(uploadCalls.length).toBe(1);
  });

  test('audio that fits the byte cap but fails the duration gate is routed to GCS+batch instead of erroring', async () => {
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/op-2' });
      return Response.json({
        done: true,
        response: {
          results: {
            [uploadResult.gcsUri]: {
              transcript: { results: [{ alternatives: [{ transcript: 'long clip' }] }] },
              metadata: { totalBilledDuration: '60s' },
            },
          },
        },
      });
    };
    const audio = new ArrayBuffer(480_000); // webm, ~60s estimate — over the 55s inline cutoff
    const result = await transcribeWithGoogleChirp(audio, 'audio/webm');
    expect(result.text).toBe('long clip');
    expect(uploadCalls.length).toBe(1);
  });

  test('a batchRecognize operation-level error cancels the operation, still deletes the GCS object, and rejects', async () => {
    let cancelled = false;
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/op-3' });
      if (url.endsWith(':cancel')) {
        cancelled = true;
        return Response.json({});
      }
      return Response.json({ done: true, error: { code: 3, message: 'bad audio' } });
    };

    await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav'))
      .rejects.toThrow('Google Speech batchRecognize failed (3)');
    expect(cancelled).toBe(true);
    expect(deleteCalls.length).toBe(1);
  });

  test('a missing fileResult for the submitted gcsUri returns an empty (no_speech) result instead of throwing', async () => {
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/op-4' });
      return Response.json({ done: true, response: { results: {} } });
    };
    const result = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav');
    expect(result.source).toBe('no_speech');
    expect(result.costUsd).toBe(0);
  });

  test('refreshes the access token exactly once on a mid-poll 401 and retries, rather than failing the request', async () => {
    let pollAttempt = 0;
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/op-5' });
      if (url.endsWith(':cancel')) return Response.json({});
      pollAttempt += 1;
      if (pollAttempt === 1) {
        return new Response('unauthorized', { status: 401 });
      }
      return Response.json({
        done: true,
        response: {
          results: {
            [uploadResult.gcsUri]: {
              transcript: { results: [{ alternatives: [{ transcript: 'ok after refresh' }] }] },
              metadata: { totalBilledDuration: '3s' },
            },
          },
        },
      });
    };

    const result = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav');
    expect(result.text).toBe('ok after refresh');
    expect(invalidateCalls).toBe(1);
  });

  test('a second consecutive 401 (after the one-shot refresh already fired) fails the request', async () => {
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/op-6' });
      if (url.endsWith(':cancel')) return Response.json({});
      return new Response('unauthorized', { status: 401 });
    };

    await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav'))
      .rejects.toThrow('Google Speech credentials are invalid or expired');
    expect(invalidateCalls).toBe(1);
  });

  test('a GCS upload failure propagates without attempting to delete a scratch object that was never created', async () => {
    uploadShouldThrow = new ProviderUnavailableError('GCS upload', 'network error: boom');
    await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav')).rejects.toThrow(ProviderUnavailableError);
    expect(deleteCalls.length).toBe(0);
  });

  test('a successful batch submit without an operation name deletes the scratch object without cancelling', async () => {
    fetchHandler = () => Response.json({});

    await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav'))
      .rejects.toThrow('Google Speech batchRecognize did not return an operation name');
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
    expect((globalThis.fetch as any).mock.calls.some(
      ([input]: [RequestInfo | URL]) => String(input).endsWith(':cancel'),
    )).toBe(false);
  });

  test('an empty successful batch submit is a bad_response naming its phase and still deletes the scratch object', async () => {
    fetchHandler = () => new Response('', {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });

    const error = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav').then(() => null, (e: unknown) => e);
    expect(error).toBeInstanceOf(ProviderUnavailableError);
    expect((error as ProviderUnavailableError).kind).toBe('bad_response');
    expect((error as Error).message).toBe('Google Chirp batch_submit unavailable: malformed 200 response body');
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
  });

  test('a malformed successful poll cancels the known operation and deletes the scratch object', async () => {
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/malformed-poll' });
      if (url.endsWith(':cancel')) return new Response(null, { status: 200 });
      return new Response('not-json', {
        status: 200,
        headers: { 'Content-Type': 'text/plain' },
      });
    };

    const error = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav').then(() => null, (e: unknown) => e);
    expect(error).toBeInstanceOf(ProviderUnavailableError);
    expect((error as ProviderUnavailableError).kind).toBe('bad_response');
    expect((error as Error).message).toBe('Google Chirp batch_poll unavailable: malformed 200 response body');
    expect((globalThis.fetch as any).mock.calls.some(
      ([input]: [RequestInfo | URL]) => String(input).endsWith('operations/malformed-poll:cancel'),
    )).toBe(true);
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
  });

  test('a failed cancellation does not mask the batch operation error or prevent scratch cleanup', async () => {
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/cancel-fails' });
      if (url.endsWith(':cancel')) throw new Error('cancel network failure');
      return Response.json({ done: true, error: { code: 3, message: 'invalid audio' } });
    };

    await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav'))
      .rejects.toThrow('Google Speech batchRecognize failed (3)');
    expect((globalThis.fetch as any).mock.calls.some(
      ([input]: [RequestInfo | URL]) => String(input).endsWith('operations/cancel-fails:cancel'),
    )).toBe(true);
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
  });
});

describe('transcribeWithGoogleChirp — explicit network timeout budgets', () => {
  function bigAudio() {
    return new ArrayBuffer(GOOGLE_CHIRP_INLINE_MAX_BYTES + 1);
  }

  function completedBatchResponse(transcript = 'batched transcript') {
    return Response.json({
      done: true,
      response: {
        results: {
          [uploadResult.gcsUri]: {
            transcript: { results: [{ alternatives: [{ transcript }] }] },
            metadata: { totalBilledDuration: '2s' },
          },
        },
      },
    });
  }

  test('inline recognize keeps its 45s budget when the shared timeout is smaller', async () => {
    const requestTimeouts: number[] = [];

    await recordTimeouts(async (delays) => {
      fetchHandler = (url) => {
        expect(url).toContain(':recognize');
        requestTimeouts.push(delays.at(-1)!);
        return syncRecognizeResponse('inline');
      };

      await transcribeWithGoogleChirp(new ArrayBuffer(1000), 'audio/wav');
    });

    expect(requestTimeouts).toEqual([45_000]);
  });

  test('batch submit uses 45s and its completed first poll uses 8s', async () => {
    gcsConfigured = true;
    const requestTimeouts: Record<string, number[]> = { submit: [], poll: [] };

    await recordTimeouts(async (delays) => {
      fetchHandler = (url) => {
        if (url.includes(':batchRecognize')) {
          requestTimeouts.submit.push(delays.at(-1)!);
          return Response.json({ name: 'operations/timeout-budget' });
        }
        requestTimeouts.poll.push(delays.at(-1)!);
        return completedBatchResponse();
      };

      await transcribeWithGoogleChirp(bigAudio(), 'audio/wav');
    });

    expect(requestTimeouts).toEqual({ submit: [45_000], poll: [8_000] });
  });

  test('a failed operation uses 8s for cancellation and still deletes the GCS object', async () => {
    gcsConfigured = true;
    const requestTimeouts: Record<string, number[]> = { poll: [], cancel: [] };

    await recordTimeouts(async (delays) => {
      fetchHandler = (url) => {
        if (url.includes(':batchRecognize')) {
          return Response.json({ name: 'operations/failing-operation' });
        }
        if (url.endsWith(':cancel')) {
          requestTimeouts.cancel.push(delays.at(-1)!);
          return Response.json({});
        }
        requestTimeouts.poll.push(delays.at(-1)!);
        return Response.json({ done: true, error: { code: 3, message: 'bad audio' } });
      };

      await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav'))
        .rejects.toThrow('Google Speech batchRecognize failed (3)');
    });

    expect(requestTimeouts).toEqual({ poll: [8_000], cancel: [8_000] });
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
  });

  test('adaptation retries retain the inline and batch submit phase budgets', async () => {
    const requestTimeouts: Record<string, number[]> = { inline: [], submit: [], poll: [] };

    await recordTimeouts(async (delays) => {
      fetchHandler = (url, init) => {
        const body = init.body ? JSON.parse(init.body as string) : undefined;
        if (url.includes(':batchRecognize')) {
          requestTimeouts.submit.push(delays.at(-1)!);
          if (body.config.adaptation) {
            return new Response('{"error":{"status":"NOT_FOUND"}}', { status: 404 });
          }
          return Response.json({ name: 'operations/adaptation-retry' });
        }
        if (url.includes(':recognize')) {
          requestTimeouts.inline.push(delays.at(-1)!);
          if (body.config.adaptation) {
            return new Response('{"error":{"status":"NOT_FOUND"}}', { status: 404 });
          }
          return syncRecognizeResponse('inline retry');
        }
        requestTimeouts.poll.push(delays.at(-1)!);
        return completedBatchResponse('batch retry');
      };

      await transcribeWithGoogleChirp(
        new ArrayBuffer(1000),
        'audio/wav',
        'en-US',
        'HyperWhisper',
      );
      gcsConfigured = true;
      await transcribeWithGoogleChirp(
        bigAudio(),
        'audio/wav',
        'en-US',
        'HyperWhisper',
      );
    });

    expect(requestTimeouts).toEqual({
      inline: [45_000, 45_000],
      submit: [45_000, 45_000],
      poll: [8_000],
    });
  });

  test('transient 429 and 5xx poll responses stay inside the operation and keep the 8s per-poll budget', async () => {
    gcsConfigured = true;
    const pollTimeouts: number[] = [];
    let pollAttempt = 0;

    await recordTimeouts(async (delays) => {
      fetchHandler = (url) => {
        if (url.includes(':batchRecognize')) {
          return Response.json({ name: 'operations/transient-polls' });
        }
        pollTimeouts.push(delays.at(-1)!);
        pollAttempt += 1;
        if (pollAttempt === 1) return new Response('rate limited', { status: 429 });
        if (pollAttempt === 2) return new Response('unavailable', { status: 503 });
        return completedBatchResponse('recovered transcript');
      };

      const result = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav');
      expect(result.text).toBe('recovered transcript');
    });

    expect(pollTimeouts).toEqual([8_000, 8_000, 8_000]);
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
    expect((globalThis.fetch as any).mock.calls.some(
      ([input]: [RequestInfo | URL]) => String(input).endsWith(':cancel'),
    )).toBe(false);
  });

  test('a poll whose body goes silent is retried, not the end of a running operation', async () => {
    gcsConfigured = true;
    let polls = 0;
    fetchHandler = (url) => {
      if (url.includes(':batchRecognize')) return Response.json({ name: 'operations/silent-poll' });
      polls += 1;
      if (polls > 1) return completedBatchResponse('recovered transcript');
      // What the body timer in response-body.ts raises, without the 8 s wait.
      return new Response(new ReadableStream({
        start(controller) { controller.error(new DOMException('no data', 'TimeoutError')); },
      }));
    };

    const result = await transcribeWithGoogleChirp(bigAudio(), 'audio/wav');
    expect(result.text).toBe('recovered transcript');
    expect(polls).toBe(2);
    expect((globalThis.fetch as any).mock.calls.some(
      ([input]: [RequestInfo | URL]) => String(input).endsWith(':cancel'),
    )).toBe(false);
  });

  test('a pending operation stops at the 300s deadline, cancels the operation, and deletes its scratch audio', async () => {
    gcsConfigured = true;
    let pollAttempts = 0;
    let cancelCalls = 0;
    const logged: unknown[][] = [];
    const originalLog = console.log;
    console.log = ((...args: unknown[]) => { logged.push(args); }) as typeof console.log;

    try {
      await runWithFastPollClock(async () => {
        fetchHandler = (url) => {
          if (url.includes(':batchRecognize')) {
            return Response.json({ name: 'operations/never-finishes' });
          }
          if (url.endsWith(':cancel')) {
            cancelCalls += 1;
            return new Response(null, { status: 200 });
          }
          pollAttempts += 1;
          return Response.json({ done: false });
        };

        await expect(transcribeWithGoogleChirp(bigAudio(), 'audio/wav'))
          .rejects.toThrow('batchRecognize did not complete within 300000ms');
      });
    } finally {
      console.log = originalLog;
    }

    expect(pollAttempts).toBe(400);
    expect(cancelCalls).toBe(1);
    expect(deleteCalls).toEqual([{ bucket: 'test-bucket', objectName: 'stt-temp/audio.wav' }]);
    const timeoutEvent = logged
      .map(([line]) => JSON.parse(line as string) as Record<string, unknown>)
      .find((event) => event.event === 'provider.batch_timeout');
    expect(timeoutEvent).toMatchObject({ attempts: 400, deadlineMs: 300_000 });
  });
});
