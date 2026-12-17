// Tests for the Mistral Voxtral synchronous multipart STT adapter.
//
// Only global `fetch` is mocked — never a shared module. bun's `mock.module` is
// process-wide and leaks into every other file in the same `bun test src` run.

import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { transcribeWithMistral } from './mistral';
import { getProviderDef } from '../lib/stt-models';
import { ProviderInputError, ProviderUnavailableError } from './types';
import { captureNoSpeechEvent } from './test-support';
import { stubEnv } from '../test-support/env';
import { captureMultipartRequest, stubErrorResponse } from '../test-support/fetch-stubs';

const originalFetch = globalThis.fetch;
let restoreKey: () => void;

/** 960,000 bytes is exactly 120 s under the 64 kbps byte→seconds estimate. */
const BYTES_FOR_120_SECONDS = 960_000;
const audio = (bytes = 1_000) => new ArrayBuffer(bytes);

beforeEach(() => {
  restoreKey = stubEnv('MISTRAL_API_KEY', 'test-key');
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  restoreKey();
});

const okBody = { text: 'hi', usage: { prompt_audio_seconds: 10 } };

describe('transcribeWithMistral — multipart request shape', () => {
  test('throws a plain Error (not a fallback signal) when MISTRAL_API_KEY is missing', async () => {
    delete process.env.MISTRAL_API_KEY;
    const wasCalled = stubErrorResponse(200);

    const thrown = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).not.toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toBe('MISTRAL_API_KEY not configured');
    expect(wasCalled()).toBe(false);
  });

  test('posts to the Voxtral endpoint with a bearer key and the default model', async () => {
    process.env.MISTRAL_API_KEY = 'mist-unit-test';
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/wav');
    expect(captured.url).toBe('https://api.mistral.ai/v1/audio/transcriptions');
    expect(captured.form?.get('model')).toBe('voxtral-mini-transcribe-3-0');
    expect((captured.headers as Record<string, string>).Authorization).toBe('Bearer mist-unit-test');
  });

  test('bills the row of the model it sent, not the default row', async () => {
    // A probe row with a rate no real row has; see cost-calculator.test.ts.
    const models = getProviderDef('mistral').models as unknown as Array<Record<string, unknown>>;
    const id = 'probe-mistral-adapter-row';
    models.push({ id, supportsVocabulary: true, billing: { kind: 'perMinute', usdPerMinute: 0.5 }, estimatedUsdPerMinute: 0.5 });
    try {
      captureMultipartRequest(okBody);
      const result = await transcribeWithMistral(audio(), 'audio/wav', undefined, undefined, { model: id });
      expect(result.durationSeconds).toBeGreaterThan(0);
      expect(result.costUsd).toBeCloseTo((result.durationSeconds / 60) * 0.5, 6);
    } finally {
      models.splice(models.findIndex((m) => m.id === id), 1);
    }
  });

  test('honours a model from the context', async () => {
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/wav', undefined, undefined, { model: 'voxtral-small-latest' });
    expect(captured.form?.get('model')).toBe('voxtral-small-latest');
  });

  test('strips a BCP-47 region subtag, and omits the field for "auto"', async () => {
    const regional = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav', 'pt-BR');
    expect(regional.form?.get('language')).toBe('pt');

    const auto = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav', 'Auto');
    expect(auto.form?.has('language')).toBe(false);
  });

  test('sends a language only to a model that lists it', async () => {
    // Bengali is one of the Voxtral 3 list's 53 languages, which both Voxtral 3
    // rows use (the retired voxtral-mini-latest had 13 and auto-detected it).
    const mini = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav', 'bn');
    expect(mini.form?.get('model')).toBe('voxtral-mini-transcribe-3-0');
    expect(mini.form?.get('language')).toBe('bn');

    const small = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav', 'bn', undefined, { model: 'voxtral-small-transcribe-3' });
    expect(small.form?.get('language')).toBe('bn');

    // Basque is on no Voxtral list: omitted (auto-detect), never forwarded.
    const basque = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav', 'eu');
    expect(basque.form?.has('language')).toBe(false);
  });

  test('accepts raw AAC, which the sibling adapters do not name', async () => {
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/aac');
    expect((captured.form?.get('file') as File).name).toBe('audio.aac');
  });
});

describe('transcribeWithMistral — context_bias encoding', () => {
  test('sends one REPEATED form field per phrase, never a single joined value', async () => {
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/wav', undefined, 'Drizzle, HyperWhisper\nVoxtral;Fly.io');
    expect(captured.form?.getAll('context_bias')).toEqual(['Drizzle', 'HyperWhisper', 'Voxtral', 'Fly.io']);
  });

  test('strips list bullets and surrounding whitespace from each phrase', async () => {
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/wav', undefined, '- Drizzle\n*  HyperWhisper\n   Voxtral  ');
    expect(captured.form?.getAll('context_bias')).toEqual(['Drizzle', 'HyperWhisper', 'Voxtral']);
  });

  // Voxtral 400s the whole request when ANY item holds whitespace, so a single
  // multi-word vocabulary term used to fail the transcription outright.
  test('joins a multi-word phrase with underscores instead of leaving the space', async () => {
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/wav', undefined, 'Claude Code,Drizzle,Fly.io');
    expect(captured.form?.getAll('context_bias')).toEqual(['Claude_Code', 'Drizzle', 'Fly.io']);
  });

  test('leaves no whitespace of any kind inside a phrase', async () => {
    const captured = captureMultipartRequest(okBody);

    await transcribeWithMistral(audio(), 'audio/wav', undefined, '-  New\tYork  City , a b');
    expect(captured.form?.getAll('context_bias')).toEqual(['New_York_City', 'a_b']);
    for (const term of captured.form?.getAll('context_bias') ?? []) {
      expect(String(term)).not.toMatch(/[\s,]/);
    }
  });

  test('drops phrases longer than 80 characters and keeps the rest', async () => {
    const captured = captureMultipartRequest(okBody);
    const tooLong = 'x'.repeat(81);

    await transcribeWithMistral(audio(), 'audio/wav', undefined, `${tooLong},Drizzle,${'y'.repeat(80)}`);
    expect(captured.form?.getAll('context_bias')).toEqual(['Drizzle', 'y'.repeat(80)]);
  });

  test('caps the list at 100 phrases', async () => {
    const captured = captureMultipartRequest(okBody);
    const prompt = Array.from({ length: 150 }, (_, i) => `term${i}`).join(',');

    await transcribeWithMistral(audio(), 'audio/wav', undefined, prompt);
    const bias = captured.form?.getAll('context_bias') ?? [];
    expect(bias).toHaveLength(100);
    expect(bias[0]).toBe('term0');
    expect(bias[99]).toBe('term99');
  });

  test('omits the field when the prompt is absent or yields no usable phrase', async () => {
    const noPrompt = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav');
    expect(noPrompt.form?.has('context_bias')).toBe(false);

    const blankPrompt = captureMultipartRequest(okBody);
    await transcribeWithMistral(audio(), 'audio/wav', undefined, ' , ,\n');
    expect(blankPrompt.form?.has('context_bias')).toBe(false);
  });
});

describe('transcribeWithMistral — biased phrases in the transcript', () => {
  // Live on voxtral-mini-latest, 2026-10-25 (#2544): the term "HyperWhisper Cloud",
  // sent as "HyperWhisper_Cloud", came back in the text with the underscore.
  test('puts the user\'s spaces back into a phrase Voxtral echoed with underscores', async () => {
    captureMultipartRequest({ text: 'Ship it with HyperWhisper_Cloud and the Zeta_Fortnight team.', usage: { prompt_audio_seconds: 6 } });

    const result = await transcribeWithMistral(audio(), 'audio/mpeg', 'en', 'Kubernetes, HyperWhisper Cloud, Zeta  Fortnight');
    expect(result.text).toBe('Ship it with HyperWhisper Cloud and the Zeta Fortnight team.');
  });

  test('leaves real underscores alone, and prefers the longest phrase', async () => {
    captureMultipartRequest({ text: 'call __init__ then visit New_York_City and New_York', usage: { prompt_audio_seconds: 6 } });

    const result = await transcribeWithMistral(audio(), 'audio/wav', undefined, '__init__, New York, New York City, $1 a$b');
    expect(result.text).toBe('call __init__ then visit New York City and New York');
  });

  test('rewrites only whole tokens in the exact case sent', async () => {
    captureMultipartRequest({ text: 'user_id, get_user_id, user_id_field, USER_ID, src/ios_app/x', usage: { prompt_audio_seconds: 6 } });

    const result = await transcribeWithMistral(audio(), 'audio/wav', undefined, 'user id, iOS App');
    expect(result.text).toBe('user id, get_user_id, user_id_field, USER_ID, src/ios_app/x');
  });

  test('never rewrites restored text again, nor a joined form the user also listed as written', async () => {
    captureMultipartRequest({ text: 'my_var_name and snake_case', usage: { prompt_audio_seconds: 6 } });

    const result = await transcribeWithMistral(audio(), 'audio/wav', undefined, 'my_var name, my var, snake_case, snake case');
    expect(result.text).toBe('my_var name and snake_case');
  });

  test('changes nothing when there is no vocabulary', async () => {
    captureMultipartRequest({ text: 'snake_case stays', usage: { prompt_audio_seconds: 6 } });

    const result = await transcribeWithMistral(audio(), 'audio/wav');
    expect(result.text).toBe('snake_case stays');
  });
});

describe('transcribeWithMistral — HTTP error classification', () => {
  test('401 and 403 throw a plain Error so the chain does NOT retry a bad key', async () => {
    for (const status of [401, 403]) {
      stubErrorResponse(status);
      const thrown = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
      expect(thrown).not.toBeInstanceOf(ProviderUnavailableError);
      expect(thrown).not.toBeInstanceOf(ProviderInputError);
      expect(thrown.message).toBe('Mistral API key is invalid or unauthorized');
    }
  });

  test('402 fails over as insufficient funds so a sibling provider can still serve', async () => {
    stubErrorResponse(402);

    const thrown = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('insufficient funds');
  });

  test('429 and 5xx fail over to the next provider', async () => {
    stubErrorResponse(429);
    const rateLimited = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
    expect(rateLimited).toBeInstanceOf(ProviderUnavailableError);
    expect(rateLimited.message).toContain('rate limit exceeded');

    stubErrorResponse(504);
    const upstream = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
    expect(upstream).toBeInstanceOf(ProviderUnavailableError);
    expect(upstream.message).toContain('upstream 5xx: 504');
  });

  test('other 4xx becomes ProviderInputError carrying the status, the body preview for the client only', async () => {
    stubErrorResponse(422, 'unsupported container');

    const thrown = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderInputError);
    expect(thrown.status).toBe(422);
    expect(thrown.message).not.toContain('unsupported container');
    expect(thrown.clientMessage).toContain('unsupported container');
  });

  test('a 200 with an unparsable body fails over instead of 500ing the request', async () => {
    captureMultipartRequest('not json');

    const thrown = await transcribeWithMistral(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('malformed 200 response body');
  });
});

describe('transcribeWithMistral — transcript, duration and billing', () => {
  test('bills the audio seconds the usage block reports', async () => {
    captureMultipartRequest({ text: 'hello world', language: 'en', usage: { prompt_audio_seconds: 60 } });

    const result = await transcribeWithMistral(audio(), 'audio/wav');
    expect(result.text).toBe('hello world');
    expect(result.language).toBe('en');
    expect(result.durationSeconds).toBe(60);
    expect(result.source).toBe('mistral');
    // The default Voxtral Mini Transcribe 3 bills $0.0035/min.
    expect(result.costUsd).toBeCloseTo(0.0035, 6);
  });

  test('fails closed: a transcript with no usable duration bills a byte estimate, never $0', async () => {
    for (const usage of [undefined, { prompt_audio_seconds: 0 }]) {
      captureMultipartRequest({ text: 'hello', usage });

      const result = await transcribeWithMistral(audio(BYTES_FOR_120_SECONDS), 'audio/wav');
      expect(result.durationSeconds).toBeCloseTo(120, 6);
      expect(result.costUsd).toBeGreaterThan(0);
    }
  });

  test('an empty or whitespace-only transcript returns no_speech at zero duration and zero cost', async () => {
    for (const text of ['', '  \n']) {
      captureMultipartRequest({ text, language: 'fr', usage: { prompt_audio_seconds: 42 } });

      const result = await transcribeWithMistral(audio(BYTES_FOR_120_SECONDS), 'audio/wav');
      expect(result.source).toBe('no_speech');
      expect(result.text).toBe('');
      expect(result.durationSeconds).toBe(0);
      expect(result.costUsd).toBe(0);
      expect(result.language).toBe('fr');
    }
  });

  test('the no_speech log event records the upstream duration, and null when there is none', async () => {
    captureMultipartRequest({ text: '  \n', language: 'fr', usage: { prompt_audio_seconds: 42 } });
    const reported = await captureNoSpeechEvent(
      () => transcribeWithMistral(audio(BYTES_FOR_120_SECONDS), 'audio/wav'),
    );
    expect(reported.upstreamDurationSeconds).toBe(42);

    // No usage block: the success path would bill a 120 s byte estimate here, so
    // the telemetry must report null rather than either 0 or our own guess.
    captureMultipartRequest({ text: '', language: 'fr' });
    const missing = await captureNoSpeechEvent(
      () => transcribeWithMistral(audio(BYTES_FOR_120_SECONDS), 'audio/wav'),
    );
    expect(missing.upstreamDurationSeconds).toBeNull();
    expect(missing.upstreamDurationSeconds).not.toBe(120);
  });
});
