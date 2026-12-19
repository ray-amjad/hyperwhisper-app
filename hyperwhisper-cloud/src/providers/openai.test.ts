// Tests for the OpenAI synchronous multipart STT adapter.
//
// Only global `fetch` is mocked — never a shared module. bun's `mock.module` is
// process-wide and leaks into every other file in the same `bun test src` run,
// so the multipart body is inspected off the intercepted RequestInit instead.

import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { transcribeWithOpenAI } from './openai';
import { AudioTooLargeError, ProviderInputError, ProviderUnavailableError } from './types';
import { OPENAI_INLINE_MAX_BYTES } from '../lib/constants';
import { captureNoSpeechEvent } from './test-support';
import { stubEnv } from '../test-support/env';
import { captureMultipartRequest, stubErrorResponse } from '../test-support/fetch-stubs';

const originalFetch = globalThis.fetch;
let restoreKey: () => void;

/** 960,000 bytes is exactly 120 s under the 64 kbps byte→seconds estimate. */
const BYTES_FOR_120_SECONDS = 960_000;
const audio = (bytes = 1_000) => new ArrayBuffer(bytes);

beforeEach(() => {
  restoreKey = stubEnv('OPENAI_API_KEY', 'test-key');
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  restoreKey();
});

describe('transcribeWithOpenAI — gates that run before any upstream call', () => {
  test('rejects audio over the 25 MB inline cap with AudioTooLargeError and never calls fetch', async () => {
    const wasCalled = stubErrorResponse(200);

    await expect(transcribeWithOpenAI(audio(OPENAI_INLINE_MAX_BYTES + 1), 'audio/wav'))
      .rejects.toThrow(AudioTooLargeError);
    expect(wasCalled()).toBe(false);
  });

  test('accepts audio exactly at the cap', async () => {
    const captured = captureMultipartRequest({ text: 'ok', duration: 1 });

    await transcribeWithOpenAI(audio(OPENAI_INLINE_MAX_BYTES), 'audio/wav');
    expect(captured.url).toBe('https://api.openai.com/v1/audio/transcriptions');
  });

  test('throws a plain Error (not a fallback signal) when OPENAI_API_KEY is missing', async () => {
    delete process.env.OPENAI_API_KEY;
    const wasCalled = stubErrorResponse(200);

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(Error);
    expect(thrown).not.toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toBe('OPENAI_API_KEY not configured');
    expect(wasCalled()).toBe(false);
  });

  test('refuses the WebSocket-only gpt-live-transcribe with a 400 ProviderInputError and never calls fetch', async () => {
    const wasCalled = stubErrorResponse(200);

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav', undefined, undefined, {
      model: 'gpt-live-transcribe',
    }).catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderInputError);
    expect(thrown.status).toBe(400);
    expect(thrown.message).toContain('gpt-live-transcribe');
    expect(thrown.message).toContain('WebSocket-only');
    expect(wasCalled()).toBe(false);
  });
});

describe('transcribeWithOpenAI — multipart request shape', () => {
  test('always asks for response_format=json (verbose_json was whisper-1 only, now retired)', async () => {
    const captured = captureMultipartRequest({ text: 'hi', duration: 3 });
    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, undefined, { model: 'gpt-transcribe' });
    expect(captured.form?.get('response_format')).toBe('json');
    expect(captured.form?.get('model')).toBe('gpt-transcribe');
  });

  test('defaults to the registry default (gpt-transcribe) when the context names no model', async () => {
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });

    await transcribeWithOpenAI(audio(), 'audio/wav');
    expect(captured.form?.get('model')).toBe('gpt-transcribe');
    expect(captured.form?.get('response_format')).toBe('json');
  });

  test('strips a BCP-47 region subtag to the bare ISO-639-1 code', async () => {
    const captured = captureMultipartRequest({ text: 'olá', usage: { type: 'duration', seconds: 1 } });

    await transcribeWithOpenAI(audio(), 'audio/wav', 'pt-BR');
    expect(captured.form?.get('language')).toBe('pt');
  });

  test('omits the language field for "auto" and for an unset language', async () => {
    const auto = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    await transcribeWithOpenAI(audio(), 'audio/wav', 'AUTO');
    expect(auto.form?.has('language')).toBe(false);

    const unset = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    await transcribeWithOpenAI(audio(), 'audio/wav');
    expect(unset.form?.has('language')).toBe(false);
  });

  test('a model without keyword support gets the vocabulary as `prompt`, and no field without one', async () => {
    // No registered row takes this path any more (gpt-transcribe uses keywords[],
    // gpt-live-transcribe is refused), so pin it with an unregistered id.
    const withPrompt = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, 'HyperWhisper, Drizzle', { model: 'gpt-future-transcribe' });
    expect(withPrompt.form?.get('prompt')).toBe('HyperWhisper, Drizzle');
    expect(withPrompt.form?.has('keywords[]')).toBe(false);

    const without = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, undefined, { model: 'gpt-future-transcribe' });
    expect(without.form?.has('prompt')).toBe(false);
  });

  test('sends the vocabulary as keywords[] on gpt-transcribe, not as prompt', async () => {
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });

    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, 'HyperWhisper, Drizzle', {
      model: 'gpt-transcribe',
    });
    expect(captured.form?.getAll('keywords[]')).toEqual(['HyperWhisper', 'Drizzle']);
    expect(captured.form?.has('prompt')).toBe(false);
  });

  test('de-duplicates keywords, strips angle brackets, and caps the list at 100', async () => {
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    const terms = ['<b>Bold', 'Kept', 'kept', ...Array.from({ length: 120 }, (_, i) => `term${i}`)];

    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, terms.join(', '), {
      model: 'gpt-transcribe',
    });
    const sent = captured.form?.getAll('keywords[]') as string[];
    expect(sent.length).toBe(100);
    expect(sent[0]).toBe('bBold');
    expect(sent.filter((k) => k.toLowerCase() === 'kept').length).toBe(1);
  });

  test('truncates a keyword longer than 80 characters, like the canonical sanitizer', async () => {
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    const longSentence = 'a'.repeat(90);

    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, `${longSentence}, Kept`, {
      model: 'gpt-transcribe',
    });
    expect(captured.form?.getAll('keywords[]')).toEqual(['a'.repeat(80), 'Kept']);
  });

  test('keeps a leading dash or asterisk that is part of the term', async () => {
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });

    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, '-Xmx, *args, - bulleted', {
      model: 'gpt-transcribe',
    });
    expect(captured.form?.getAll('keywords[]')).toEqual(['-Xmx', '*args', 'bulleted']);
  });

  test('collapses whitespace runs inside a keyword', async () => {
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });

    await transcribeWithOpenAI(audio(), 'audio/wav', undefined, 'Hyper   Whisper', {
      model: 'gpt-transcribe',
    });
    expect(captured.form?.getAll('keywords[]')).toEqual(['Hyper Whisper']);
  });

  test('names the file part from the content type, falling back to .wav', async () => {
    const mp3 = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    await transcribeWithOpenAI(audio(), 'audio/mpeg');
    expect((mp3.form?.get('file') as File).name).toBe('audio.mp3');

    const unknown = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });
    await transcribeWithOpenAI(audio(), 'application/octet-stream');
    expect((unknown.form?.get('file') as File).name).toBe('audio.wav');
  });

  test('sends the API key as a bearer token', async () => {
    process.env.OPENAI_API_KEY = 'sk-unit-test';
    const captured = captureMultipartRequest({ text: 'hi', usage: { type: 'duration', seconds: 1 } });

    await transcribeWithOpenAI(audio(), 'audio/wav');
    expect((captured.headers as Record<string, string>).Authorization).toBe('Bearer sk-unit-test');
  });
});

describe('transcribeWithOpenAI — HTTP error classification', () => {
  test('401 and 403 throw a plain Error so the chain does NOT retry a bad key', async () => {
    for (const status of [401, 403]) {
      stubErrorResponse(status);
      const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
      expect(thrown).not.toBeInstanceOf(ProviderUnavailableError);
      expect(thrown).not.toBeInstanceOf(ProviderInputError);
      expect(thrown.message).toBe('OpenAI API key is invalid or unauthorized');
    }
  });

  test('402 fails over as insufficient funds so a sibling provider can still serve', async () => {
    stubErrorResponse(402);

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('insufficient funds');
  });

  test('429 fails over as a rate limit', async () => {
    stubErrorResponse(429);

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('rate limit exceeded');
  });

  test('5xx fails over as upstream_5xx', async () => {
    stubErrorResponse(503);

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('upstream 5xx: 503');
  });

  test('other 4xx becomes ProviderInputError carrying the status, the body preview for the client only', async () => {
    stubErrorResponse(400, 'unsupported language code');

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderInputError);
    expect(thrown.status).toBe(400);
    expect(thrown.message).not.toContain('unsupported language code');
    expect(thrown.clientMessage).toContain('unsupported language code');
  });

  test('a 200 with an unparsable body fails over instead of 500ing the request', async () => {
    captureMultipartRequest('<html>edge proxy</html>');

    const thrown = await transcribeWithOpenAI(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('malformed 200 response body');
  });
});

describe('transcribeWithOpenAI — transcript, duration and billing', () => {
  test('returns the transcript, language and the duration OpenAI reports', async () => {
    captureMultipartRequest({ text: 'hello world', language: 'english', duration: 12.5 });

    const result = await transcribeWithOpenAI(audio(), 'audio/wav', undefined, undefined, { model: 'gpt-transcribe' });
    expect(result.text).toBe('hello world');
    expect(result.language).toBe('english');
    expect(result.durationSeconds).toBe(12.5);
    expect(result.source).toBe('openai');
    expect(result.costUsd).toBeCloseTo(12.5 / 60 * 0.0045, 5);
  });

  test('gpt-transcribe bills on the seconds OpenAI reports, not the byte estimate (#797)', async () => {
    // A 60 s 16 kHz mono WAV is 1.92 MB, which the 64 kbps byte estimate reads
    // as 240 s. Every retired OpenAI id aliases to gpt-transcribe, so billing
    // it on the estimate would quadruple their bill.
    const wav60s = 44 + 60 * 32_000;
    captureMultipartRequest({ text: 'hello', usage: { type: 'duration', seconds: 60 } });
    const result = await transcribeWithOpenAI(
      audio(wav60s), 'audio/wav', undefined, undefined, { model: 'gpt-transcribe' },
    );
    expect(result.durationSeconds).toBe(60);
    expect(result.costUsd).toBeCloseTo(0.0045, 6);
  });

  test('gpt-transcribe fails closed to the byte estimate when OpenAI reports no seconds', async () => {
    captureMultipartRequest({ text: 'hello', usage: { type: 'duration', seconds: 0 } });
    const result = await transcribeWithOpenAI(
      audio(BYTES_FOR_120_SECONDS), 'audio/wav', undefined, undefined, { model: 'gpt-transcribe' },
    );
    expect(result.durationSeconds).toBeCloseTo(120, 6);
    expect(result.costUsd).toBeCloseTo(2 * 0.0045, 6);
  });

  test('a transcript with no usage block at all bills the byte estimate, never $0', async () => {
    captureMultipartRequest({ text: 'hello' });
    const result = await transcribeWithOpenAI(audio(BYTES_FOR_120_SECONDS), 'audio/wav');
    expect(result.durationSeconds).toBeCloseTo(120, 6);
    expect(result.costUsd).toBeGreaterThan(0);
  });

  test('an id with no registry row bills at the dearest OpenAI rate, never cheaper', async () => {
    // The route aliases every retired id first; a raw unknown id reaching the
    // adapter fails closed to gpt-live-transcribe's $0.017/min.
    captureMultipartRequest({ text: 'hello', usage: { type: 'duration', seconds: 60 } });
    const result = await transcribeWithOpenAI(
      audio(), 'audio/wav', undefined, undefined, { model: 'gpt-future-transcribe' },
    );
    expect(result.costUsd).toBeCloseTo(0.017, 6);
  });

  test('a per-minute model: an empty or whitespace-only transcript returns no_speech at zero duration and zero cost', async () => {
    for (const text of ['', '   \n ']) {
      captureMultipartRequest({ text, language: 'en', duration: 42 });

      // gpt-transcribe: the route's default, billed per audio minute.
      const result = await transcribeWithOpenAI(audio(BYTES_FOR_120_SECONDS), 'audio/wav', undefined, undefined, { model: 'gpt-transcribe' });
      expect(result.source).toBe('no_speech');
      expect(result.text).toBe('');
      expect(result.durationSeconds).toBe(0);
      expect(result.costUsd).toBe(0);
      expect(result.language).toBe('en');
    }
  });

  test('the no_speech log event never records a byte estimate as the upstream duration', async () => {
    // With no `duration` / `usage.seconds` in the response, the only figure we
    // could log is our own 120 s byte estimate — which must not pose as OpenAI's.
    captureMultipartRequest({ text: '', language: 'en' });
    const estimated = await captureNoSpeechEvent(() => transcribeWithOpenAI(
      audio(BYTES_FOR_120_SECONDS), 'audio/wav', undefined, undefined, { model: 'gpt-transcribe' },
    ));
    expect(estimated.upstreamDurationSeconds).toBeNull();
    expect(estimated.upstreamDurationSeconds).not.toBe(120);

    captureMultipartRequest({ text: '', language: 'en', duration: 42 });
    const reported = await captureNoSpeechEvent(
      () => transcribeWithOpenAI(audio(BYTES_FOR_120_SECONDS), 'audio/wav'),
    );
    expect(reported.upstreamDurationSeconds).toBe(42);
  });
});
