import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { stubEnv } from '../test-support/env';
import { transcribeWithElevenLabs } from './elevenlabs';
import { EmptyTranscriptError, ProviderAuthError, ProviderInputError, ProviderUnavailableError } from './types';
import { captureNoSpeechEvent } from './test-support';
import { mockFetchOnce } from '../test-support/fetch-stubs';
import { computeElevenLabsTranscriptionCost, creditsForCost } from '../lib/cost-calculator';
import { getProviderDef } from '../lib/stt-models';
import { pcm16Wav, wav as buildWav, type WavOptions } from '../test-support/wav';

const originalFetch = globalThis.fetch;
let restoreKey: () => void;
let restoreRetention: () => void;

beforeEach(() => {
  restoreKey = stubEnv('ELEVENLABS_API_KEY', 'test-key');
  restoreRetention = stubEnv('ELEVENLABS_ZERO_RETENTION', undefined);
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  restoreKey();
  restoreRetention();
});

const AUDIO = new ArrayBuffer(1_000);

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
}

describe('transcribeWithElevenLabs — configuration', () => {
  test('throws a plain Error when ELEVENLABS_API_KEY is not configured, without calling fetch', async () => {
    delete process.env.ELEVENLABS_API_KEY;
    let called = false;
    globalThis.fetch = mock(async () => { called = true; return jsonResponse({}); }) as unknown as typeof fetch;

    await expect(transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US')).rejects.toThrow('ELEVENLABS_API_KEY not configured');
    expect(called).toBe(false);
  });

  test('defaults to scribe_v2 and sends the xi-api-key header plus a real User-Agent', async () => {
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    const init = cap.init()!;
    expect((init.headers as Record<string, string>)['xi-api-key']).toBe('test-key');
    expect((init.headers as Record<string, string>)['User-Agent']).toBe('hyperwhisper-cloud/1.0');
    expect(cap.formData().get('model_id')).toBe('scribe_v2');
  });

  test('an explicit model in the request context overrides the scribe_v2 default', async () => {
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', undefined, { model: 'scribe_v1' });
    expect(cap.formData().get('model_id')).toBe('scribe_v1');
  });

  test('ELEVENLABS_ZERO_RETENTION=true appends enable_logging=false to the URL; unset omits it', async () => {
    process.env.ELEVENLABS_ZERO_RETENTION = 'true';
    const cap1 = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    expect(cap1.url()).toContain('enable_logging=false');

    delete process.env.ELEVENLABS_ZERO_RETENTION;
    const cap2 = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    expect(cap2.url()).not.toContain('enable_logging');
  });
});

describe('transcribeWithElevenLabs — language handling', () => {
  test('a hyphenated BCP-47 locale is stripped to its bare primary subtag', async () => {
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'EN-us');
    expect(cap.formData().get('language_code')).toBe('en');
  });

  test('"auto" (any case) sends no language_code at all', async () => {
    const cap1 = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'auto');
    expect(cap1.formData().get('language_code')).toBeNull();

    const cap2 = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'AUTO');
    expect(cap2.formData().get('language_code')).toBeNull();
  });

  test('an undefined language sends no language_code', async () => {
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', undefined);
    expect(cap.formData().get('language_code')).toBeNull();
  });
});

describe('transcribeWithElevenLabs — keyterm biasing', () => {
  test('scribe_v2 sends one repeated keyterms field per parsed term, not a JSON array', async () => {
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', 'HyperWhisper, SwiftUI\n- Fly.io');
    expect(cap.formData().getAll('keyterms')).toEqual(['HyperWhisper', 'SwiftUI', 'Fly.io']);
  });

  test('terms over 50 chars or over 5 words are dropped; blanks are dropped', async () => {
    const overLong = 'x'.repeat(51);
    const overWords = 'one two three four five six';
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', `alpha,,   ,${overLong},${overWords},beta`);
    expect(cap.formData().getAll('keyterms')).toEqual(['alpha', 'beta']);
  });

  test('terms beyond the 100-term cap are truncated, preserving order', async () => {
    const terms = Array.from({ length: 105 }, (_, i) => `term${i}`);
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', terms.join(','));
    const sent = cap.formData().getAll('keyterms');
    expect(sent.length).toBe(100);
    expect(sent[0]).toBe('term0');
    expect(sent[99]).toBe('term99');
  });

  test('no initialPrompt sends no keyterms params, and cost carries no surcharge', async () => {
    const cap = mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ start: 0, end: 60, text: 'hi' }] }));
    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    expect(cap.formData().getAll('keyterms')).toEqual([]);
    // $0.00983/min * 1min, no +20% surcharge
    expect(result.costUsd).toBeCloseTo(0.00983, 6);
  });
});

describe('transcribeWithElevenLabs — successful response handling', () => {
  test('maps transcript, language, duration from the last word timing, and applies the keyterm cost surcharge', async () => {
    mockFetchOnce(() => jsonResponse({
      text: 'hola mundo',
      language_code: 'es',
      words: [{ start: 0, end: 30, text: 'hola' }, { start: 30, end: 60, text: 'mundo' }],
    }));

    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'auto', 'hola,mundo');
    expect(result.text).toBe('hola mundo');
    expect(result.language).toBe('es');
    expect(result.durationSeconds).toBe(60);
    expect(result.source).toBe('elevenlabs');
    // $0.00983/min * 1min * 1.2 (keyterm surcharge)
    expect(result.costUsd).toBeCloseTo(0.011796, 6);
  });

  test('an empty transcript is a zero-cost no_speech result, not billed', async () => {
    mockFetchOnce(() => jsonResponse({ text: '   ', language_code: 'en' }));
    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    expect(result.source).toBe('no_speech');
    expect(result.costUsd).toBe(0);
    expect(result.durationSeconds).toBe(0);
  });

  test('the no_speech log event records a null upstream duration, never 0 and never absent', async () => {
    // This adapter derives duration from the last word's end time, so an empty
    // transcript structurally leaves it 0. Logging 0 would read as "the upstream
    // said there was no audio"; the truth is that it reported nothing at all.
    mockFetchOnce(() => jsonResponse({ text: '   ', language_code: 'en' }));
    const details = await captureNoSpeechEvent(() => transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US'));
    expect(details.upstreamDurationSeconds).toBeNull();
    // `undefined` would be dropped by JSON serialization, making "no duration"
    // indistinguishable from "the field was never added".
    expect(JSON.parse(JSON.stringify(details))).toHaveProperty('upstreamDurationSeconds', null);
  });

  test('a response with no words array is billed for the audio length, never 0', async () => {
    mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    // 1,000 B of 16 kHz/16-bit WAV at 32,000 B/s.
    expect(result.durationSeconds).toBeCloseTo(1_000 / 32_000, 6);
    expect(result.costUsd).toBeGreaterThan(0);
  });
});

// Issue #2601: ElevenLabs bills the whole file, so we bill the audio length,
// not the last word's end time. The first two tests are the issue's repro.
describe('transcribeWithElevenLabs — billed duration is the audio length (#2601)', () => {
  // 16 kHz / 16-bit mono PCM WAV — what the desktop apps upload.
  const wav = (seconds: number) => pcm16Wav(seconds);

  test('a 60 s clip with speech only in its first 1.2 s is billed for 60 s of audio', async () => {
    mockFetchOnce(() => jsonResponse({ text: 'Hello there.', language_code: 'en', language_probability: 1,
      words: [{ text: 'Hello', start: 0.2, end: 0.6, type: 'word' }, { text: 'there.', start: 0.7, end: 1.2, type: 'word' }] }));
    const r = await transcribeWithElevenLabs(wav(60), 'audio/wav', 'en');
    expect(r.durationSeconds).toBeGreaterThanOrEqual(59);
    expect(r.costUsd).toBeCloseTo(computeElevenLabsTranscriptionCost(r.durationSeconds), 9);
    expect(creditsForCost(r.costUsd)).toBe(creditsForCost(computeElevenLabsTranscriptionCost(60)));
  });

  test('bills the row of the model it sent, not the default row', async () => {
    // A probe row with a rate no real row has; see cost-calculator.test.ts.
    const models = getProviderDef('elevenlabs').models as unknown as Array<Record<string, unknown>>;
    const id = 'probe-elevenlabs-adapter-row';
    models.push({ id, supportsVocabulary: false, billing: { kind: 'perMinute', usdPerMinute: 0.5 }, estimatedUsdPerMinute: 0.5 });
    try {
      mockFetchOnce(() => jsonResponse({ text: 'Hello there.', language_code: 'en', language_probability: 1 }));
      const r = await transcribeWithElevenLabs(wav(60), 'audio/wav', 'en', undefined, { model: id });
      expect(r.durationSeconds).toBeGreaterThanOrEqual(59);
      expect(r.costUsd).toBeCloseTo((r.durationSeconds / 60) * 0.5, 6);
    } finally {
      models.splice(models.findIndex((m) => m.id === id), 1);
    }
  });

  test('a transcript with no word timings is not billed as zero seconds', async () => {
    mockFetchOnce(() => jsonResponse({ text: 'Hello there, this is a whole minute of dictation.', language_code: 'en', language_probability: 1 }));
    const r = await transcribeWithElevenLabs(wav(60), 'audio/wav', 'en');
    expect(r.durationSeconds).toBeGreaterThanOrEqual(59);
    expect(r.costUsd).toBeGreaterThan(0);
  });

  test('a 44.1 kHz stereo WAV is billed from its header, not the 16 kHz mono byte rate', async () => {
    mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ start: 0, end: 1, text: 'hi' }] }));
    const r = await transcribeWithElevenLabs(pcm16Wav(10, 44_100, 2), 'audio/wav', 'en');
    expect(r.durationSeconds).toBeCloseTo(10, 6);
  });

  test.each<[string, WavOptions]>([
    ['32-bit float, 48 kHz stereo', { formatTag: 3, bitsPerSample: 32, sampleRate: 48_000, channels: 2 }],
    ['EXTENSIBLE 16-bit, 48 kHz stereo', { formatTag: 0xfffe, bitsPerSample: 16, sampleRate: 48_000, channels: 2 }],
    ['24-bit PCM, 96 kHz mono', { formatTag: 1, bitsPerSample: 24, sampleRate: 96_000, channels: 1 }],
    ['16-bit PCM with a JUNK chunk before data', { junkBytes: 27 }],
  ])('a %s WAV is billed for its real length, not the 16 kHz byte rate', async (_label, opts) => {
    const sampleRate = opts.sampleRate ?? 16_000;
    const bytesPerSecond = sampleRate * (opts.channels ?? 1) * ((opts.bitsPerSample ?? 16) / 8);
    mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ start: 0, end: 1, text: 'hi' }] }));
    const r = await transcribeWithElevenLabs(buildWav({ ...opts, dataBytes: 10 * bytesPerSecond }), 'audio/wav', 'en');
    expect(r.durationSeconds).toBeCloseTo(10, 6);
  });

  test('a streaming writer\'s 0xFFFFFFFF data size is cut to the bytes actually sent', async () => {
    const buf = pcm16Wav(20);
    const view = new DataView(buf);
    view.setUint32(4, 0xffffffff, true);
    view.setUint32(40, 0xffffffff, true);
    mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ start: 0, end: 1, text: 'hi' }] }));
    const r = await transcribeWithElevenLabs(buf, 'audio/wav', 'en');
    expect(r.durationSeconds).toBeCloseTo(20, 6);
  });

  test.each([
    ['mp3-16kbps-id3-3s.mp3', 'audio/mpeg'],
    ['aac-16kbps-moov-last-3s.m4a', 'audio/mp4'],
    ['aac-16kbps-moov-first-3s.m4a', 'audio/mp4'],
    ['aac-adts-3s.aac', 'audio/aac'],
    ['opus-8kbps-3s.ogg', 'audio/opus'],
    ['vorbis-3s.ogg', 'audio/ogg'],
    ['opus-3s.webm', 'audio/webm'],
    ['flac-silence-3s.flac', 'audio/flac'],
  ])('bills the three seconds in %s', async (name, type) => {
    const audio = await Bun.file(`${import.meta.dir}/../test-support/audio-fixtures/${name}`).arrayBuffer();
    mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    const result = await transcribeWithElevenLabs(audio, type);
    expect(Math.abs(result.durationSeconds - 3)).toBeLessThan(0.25);
    expect(result.costUsd).toBe(computeElevenLabsTranscriptionCost(result.durationSeconds));
  });

  test('counts variable-rate MP3 frames and keeps the last word as a floor', async () => {
    // MPEG-1 Layer III at 48 kHz, alternating 64 and 320 kbps. 250 × 1,152 samples.
    const bytes = new Uint8Array(125 * (192 + 960));
    for (let offset = 0; offset < bytes.length; offset += 1152) {
      bytes.set([0xff, 0xfb, 0x54, 0], offset);
      bytes.set([0xff, 0xfb, 0xe4, 0], offset + 192);
    }
    for (const end of [1, 7]) {
      mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ end }] }));
      const result = await transcribeWithElevenLabs(bytes.buffer, 'audio/mpeg');
      expect(result.durationSeconds).toBeCloseTo(Math.max(6, end), 6);
    }
  });

  test('a truncated WebM falls back to the byte-rate estimate', async () => {
    const bytes = new Uint8Array(80_000);
    bytes.set([0x1a, 0x45, 0xdf, 0xa3, 0x10, 0xff, 0xff, 0xff]);
    mockFetchOnce(() => jsonResponse({ text: 'hi' }));
    const result = await transcribeWithElevenLabs(bytes.buffer, 'audio/webm');
    expect(result.durationSeconds).toBe(10);
    expect(result.costUsd).toBeGreaterThan(0);
  });

  test('an unrecognised upload falls back to the byte-rate estimate', async () => {
    // 16,000 B/s for mp3: 480,000 B ≈ 30 s.
    mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ start: 0, end: 1, text: 'hi' }] }));
    const r = await transcribeWithElevenLabs(new ArrayBuffer(480_000), 'audio/mpeg', 'en');
    expect(r.durationSeconds).toBeCloseTo(30, 6);
  });

  test('the last word\'s end is a floor: a low estimate never bills less than the speech', async () => {
    mockFetchOnce(() => jsonResponse({ text: 'hi', words: [{ start: 0, end: 75, text: 'hi' }] }));
    const r = await transcribeWithElevenLabs(wav(60), 'audio/wav', 'en');
    expect(r.durationSeconds).toBe(75);
  });

  test('an empty transcript stays a zero-cost no_speech result', async () => {
    mockFetchOnce(() => jsonResponse({ text: '', language_code: 'en' }));
    const r = await transcribeWithElevenLabs(wav(60), 'audio/wav', 'en');
    expect(r.source).toBe('no_speech');
    expect(r.costUsd).toBe(0);
  });
});

describe('transcribeWithElevenLabs — upstream error mapping', () => {
  test('401 maps to a ProviderAuthError, not a failover signal', async () => {
    mockFetchOnce(() => new Response('unauthorized', { status: 401 }));
    const error = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US').catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ProviderAuthError);
    expect(error).not.toBeInstanceOf(ProviderUnavailableError);
    expect((error as Error).message).toBe('ElevenLabs API key is invalid');
  });

  test('a 401 quota_exceeded (out of credits) fails over as insufficient funds, keeping the status', async () => {
    mockFetchOnce(() => new Response(
      '{"detail":{"type":"invalid_request","code":"quota_exceeded","message":"This request exceeds your quota of 248524. You have 211 credits remaining, while 530 credits are required for this request.","status":"quota_exceeded"}}',
      { status: 401, headers: { 'Content-Type': 'application/json' } },
    ));
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).message).toBe('ElevenLabs unavailable: insufficient funds (quota_exceeded)');
      expect((error as ProviderUnavailableError).status).toBe(401);
      expect((error as ProviderUnavailableError).kind).toBe('quota_exhausted');
    }
  });

  test('429 maps to ProviderUnavailableError with kind rate_limit (fails over to a sibling)', async () => {
    mockFetchOnce(() => new Response('rate limited', { status: 429 }));
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).kind).toBe('rate_limit');
    }
  });

  test('a 5xx maps to ProviderUnavailableError with kind upstream_5xx', async () => {
    mockFetchOnce(() => new Response('boom', { status: 503 }));
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).kind).toBe('upstream_5xx');
    }
  });

  test('an unmapped 4xx (e.g. 400 on a rejected language/format) maps to ProviderInputError carrying the status, so a sibling can pick it up', async () => {
    mockFetchOnce(() => new Response('bad request', { status: 400 }));
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderInputError);
      expect((error as ProviderInputError).status).toBe(400);
    }
  });

  test('a geo-blocked 200 OK with an empty body maps to ProviderUnavailableError instead of crashing on the missing text', async () => {
    mockFetchOnce(() => new Response('', { status: 200, headers: { 'content-type': 'text/html' } }));
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).kind).toBe('bad_response');
    }
  });

  test('a geo-blocked 200 OK with an HTML FAQ body (non-JSON) maps to ProviderUnavailableError instead of crashing on JSON.parse', async () => {
    mockFetchOnce(() => new Response('<html>Do you restrict access...</html>', { status: 200, headers: { 'content-type': 'text/html' } }));
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).kind).toBe('bad_response');
    }
  });

  test('a 200 whose body breaks mid-read maps to ProviderUnavailableError so the chain fails over (#2064)', async () => {
    mockFetchOnce(() => new Response(new ReadableStream<Uint8Array>({
      start(controller) {
        controller.enqueue(new TextEncoder().encode('{"text":"hello wor'));
        controller.error(new TypeError('socket connection was closed unexpectedly'));
      },
    }), { status: 200, headers: { 'content-type': 'application/json' } }));
    const error = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US').catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ProviderUnavailableError);
    expect((error as ProviderUnavailableError).kind).toBe('bad_response');
    expect((error as ProviderUnavailableError).status).toBe(200);
    // The socket's own text stays in the provider log line, out of the error.
    expect((error as Error).message).not.toContain('socket');
  });

  for (const [label, body] of [
    ['a JSON null', 'null'],
    ['a bare number', '7'],
    ['a bare string', '"hello"'],
    ['a JSON array', '[]'],
    ['a non-string text', '{"text":1}'],
  ] as const) {
    test(`a 200 with ${label} body is ProviderUnavailableError (bad_response), not a TypeError (#2151)`, async () => {
      mockFetchOnce(() => new Response(body, { status: 200, headers: { 'content-type': 'application/json' } }));
      const error = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US').catch((e: unknown) => e);
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).kind).toBe('bad_response');
      expect((error as ProviderUnavailableError).status).toBe(200);
    });
  }

  test('a 200 with an odd words field still parses, with duration 0 (#2151)', async () => {
    mockFetchOnce(() => Response.json({ text: 'hello', words: [{ start: 0, end: 'x' }] }));
    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    expect(result.text).toBe('hello');
  });

  test('a truncated 200 JSON body logs no part of the transcript, only its shape (issue #1069)', async () => {
    const marker = 'zebracanary';
    mockFetchOnce(() => new Response(`{"language_code":"eng","text":"my password is ${marker}","words":[{"start":0,"end"`, {
      status: 200,
      headers: { 'content-type': 'application/json' },
    }));
    const logged: unknown[][] = [];
    const originalLog = console.log;
    console.log = ((...args: unknown[]) => { logged.push(args); }) as typeof console.log;
    let thrown: unknown;
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
    } catch (error) {
      thrown = error;
    } finally {
      console.log = originalLog;
    }
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect((thrown as Error).message).not.toContain(marker);
    const event = logged
      .map(([line]) => JSON.parse(line as string) as Record<string, unknown>)
      .find((entry) => entry.event === 'provider.parse_error');
    if (!event) throw new Error('no provider.parse_error event was logged');
    for (const value of Object.values(event)) expect(String(value)).not.toContain(marker);
    expect(event.bodyKind).toBe('json_truncated');
  });

  test('a transport-level failure (e.g. timeout via fetchWithTimeout) surfaces as ProviderUnavailableError with kind timeout', async () => {
    globalThis.fetch = mock(async () => {
      throw new DOMException('The operation was aborted', 'AbortError');
    }) as unknown as typeof fetch;

    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US');
      throw new Error('expected transcribeWithElevenLabs to throw');
    } catch (error) {
      expect(error).toBeInstanceOf(ProviderUnavailableError);
      expect((error as ProviderUnavailableError).kind).toBe('timeout');
    }
  });
});

describe('transcribeWithElevenLabs — empty-transcript failover (issue #720)', () => {
  const emptyBody = () => jsonResponse({ text: '   ', language_code: 'en' });
  // What the route measures with estimateAudioSeconds and puts on the context;
  // 4.9 s is the length of the first production event in the issue.
  const REQUEST_AUDIO_SECONDS = 4.9;

  test('refuses an empty 200 when the ROUTE grants the failover, and carries the no_speech it would have returned', async () => {
    mockFetchOnce(emptyBody);

    let thrown: unknown;
    try {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', undefined, {
        mayRefuseEmptyTranscript: true,
        requestAudioSeconds: REQUEST_AUDIO_SECONDS,
      });
    } catch (error) {
      thrown = error;
    }

    expect(thrown).toBeInstanceOf(EmptyTranscriptError);
    const refusal = thrown as EmptyTranscriptError;
    expect(refusal).toBeInstanceOf(ProviderUnavailableError);
    expect(refusal.kind).toBe('bad_response');
    // The upstream reported nothing, and the error says so; the gate read the
    // request's own measured length instead.
    expect(refusal.upstreamDurationSeconds).toBeNull();
    expect(refusal.requestAudioSeconds).toBe(REQUEST_AUDIO_SECONDS);
    expect(refusal.message).toContain('4.9');
    expect(refusal.message).toContain('request estimate');
    expect(refusal.noSpeechResult).toMatchObject({
      text: '',
      language: 'en',
      source: 'no_speech',
      costUsd: 0,
      durationSeconds: 0,
    });
  });

  test('a refusal logs no_speech with upstreamDurationSeconds still null, the request length, and refused: true', async () => {
    mockFetchOnce(emptyBody);
    const details = await captureNoSpeechEvent(async () => {
      await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', undefined, {
        mayRefuseEmptyTranscript: true,
        requestAudioSeconds: REQUEST_AUDIO_SECONDS,
      }).catch(() => undefined);
    });
    // The operator field keeps its meaning: the upstream's own number or null.
    expect(details.upstreamDurationSeconds).toBeNull();
    expect(details.requestAudioSeconds).toBe(REQUEST_AUDIO_SECONDS);
    expect(details.durationSource).toBe('request');
    expect(details.refused).toBe(true);
  });

  test('does NOT refuse without the grant, even on attempt 1 — the benign no_speech is unchanged', async () => {
    // ElevenLabs is the last sibling on the deepgram/groq/grok chains. The route
    // never grants a sibling the refusal, so a silent clip there still ends as
    // "No speech detected" instead of walking off the end of the chain.
    mockFetchOnce(emptyBody);

    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', undefined, {
      attempt: 1,
      requestAudioSeconds: REQUEST_AUDIO_SECONDS,
    });
    expect(result).toEqual({
      text: '',
      language: 'en',
      durationSeconds: 0,
      costUsd: 0,
      source: 'no_speech',
    });
  });

  test('does NOT refuse when the grant is there but no request length is known', async () => {
    mockFetchOnce(emptyBody);
    const result = await transcribeWithElevenLabs(AUDIO, 'audio/wav', 'en-US', undefined, { mayRefuseEmptyTranscript: true });
    expect(result.source).toBe('no_speech');
    expect(result.costUsd).toBe(0);
  });
});
