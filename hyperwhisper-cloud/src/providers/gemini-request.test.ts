// Tests for the Gemini transcription adapter's request path: credentials, the
// inline-audio size gate, the request body it builds, upstream error mapping,
// the per-request timeout budget, and how usageMetadata turns into cost.
//
// `gemini.test.ts` covers the pure helpers (`resolveAudioInputTokens`,
// `geminiMimeType`); this file covers `transcribeWithGemini` itself.
//
// NAMING: this file tests `gemini.ts` — the Gemini LLM-as-transcriber adapter —
// and was called `gemini-transcribe.test.ts` until issue #331 added a real
// `gemini-transcribe.ts` (the Gemini Transcribe `/v1beta/interactions`
// adapter, whose own suite now owns that name). Two different providers from
// one vendor; do not merge the two files.
//
// Only global `fetch` is mocked — never a shared module. bun's `mock.module` is
// process-wide and leaks into every other file in the same `bun test src` run.

import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { transcribeWithGemini } from './gemini';
import { AudioTooLargeError, ProviderInputError, ProviderUnavailableError } from './types';
import { GEMINI_INLINE_MAX_BYTES } from '../lib/constants';
import { captureNoSpeechEvent } from './test-support';
import { stubEnv } from '../test-support/env';

const originalFetch = globalThis.fetch;
let restoreEnv: Array<() => void> = [];

// Gemini bills audio at a flat 32 tokens/sec, so 1920 audio tokens = 60s.
const AUDIO_TOKENS_PER_SECOND = 32;

/** Audio whose base64 encoding is known, so the inline payload is assertable. */
function audio(bytes = 8): ArrayBuffer {
  const buffer = new ArrayBuffer(bytes);
  new Uint8Array(buffer).fill(0x41); // 'A'
  return buffer;
}

interface GeminiBody {
  contents: Array<{ role: string; parts: Array<Record<string, any>> }>;
  generationConfig: { temperature?: number; thinkingConfig: Record<string, unknown> };
}

interface Captured {
  url?: string;
  headers?: Record<string, string>;
  body?: GeminiBody;
  calls: number;
}

function captureRequest(responseBody: unknown, status = 200): Captured {
  const captured: Captured = { calls: 0 };
  globalThis.fetch = mock(async (url: string, init: RequestInit) => {
    captured.calls += 1;
    captured.url = url;
    captured.headers = init.headers as Record<string, string>;
    captured.body = JSON.parse(init.body as string) as GeminiBody;
    return typeof responseBody === 'string'
      ? new Response(responseBody, { status })
      : new Response(JSON.stringify(responseBody), {
        status,
        headers: { 'Content-Type': 'application/json' },
      });
  }) as unknown as typeof fetch;
  return captured;
}

function respondWith(status: number, body = 'upstream said no'): { calls: number } {
  const state = { calls: 0 };
  globalThis.fetch = mock(async () => {
    state.calls += 1;
    return new Response(body, { status });
  }) as unknown as typeof fetch;
  return state;
}

/** A transcript-bearing generateContent response with the given usageMetadata. */
function generateContentResponse(text: string, usageMetadata?: Record<string, unknown>) {
  return {
    candidates: [{ content: { parts: [{ text }] } }],
    ...(usageMetadata ? { usageMetadata } : {}),
  };
}

function promptTextOf(captured: Captured): string {
  return captured.body!.contents[0].parts[0].text as string;
}

function inlineDataOf(captured: Captured): { mime_type: string; data: string } {
  return captured.body!.contents[0].parts[1].inline_data;
}

beforeEach(() => {
  restoreEnv = [
    stubEnv('GEMINI_API_KEY', 'test-key'),
    stubEnv('GOOGLE_GEMINI_API_KEY', undefined),
  ];
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  for (const restore of restoreEnv) restore();
});

describe('transcribeWithGemini — credentials', () => {
  test('a missing API key throws before any upstream call is made', async () => {
    delete process.env.GEMINI_API_KEY;
    const state = respondWith(200, '{}');

    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(Error);
    expect(thrown.message).toBe('GEMINI_API_KEY not configured');
    expect(state.calls).toBe(0);
  });

  test('falls back to GOOGLE_GEMINI_API_KEY and sends it as x-goog-api-key', async () => {
    delete process.env.GEMINI_API_KEY;
    process.env.GOOGLE_GEMINI_API_KEY = 'legacy-key';
    const captured = captureRequest(generateContentResponse('hello'));

    await transcribeWithGemini(audio(), 'audio/wav');
    expect(captured.headers!['x-goog-api-key']).toBe('legacy-key');
    // The key must never travel as a query parameter — that leaks it into logs.
    expect(captured.url).not.toContain('legacy-key');
  });
});

describe('transcribeWithGemini — inline size gate', () => {
  test('rejects audio over the inline cap without calling Gemini', async () => {
    const state = respondWith(200, '{}');

    const thrown = await transcribeWithGemini(audio(GEMINI_INLINE_MAX_BYTES + 1), 'audio/wav')
      .catch((e) => e);
    expect(thrown).toBeInstanceOf(AudioTooLargeError);
    expect(thrown.actualBytes).toBe(GEMINI_INLINE_MAX_BYTES + 1);
    expect(thrown.maxBytes).toBe(GEMINI_INLINE_MAX_BYTES);
    expect(state.calls).toBe(0);
  });

  test('accepts audio exactly at the inline cap', async () => {
    const captured = captureRequest(generateContentResponse('ok'));

    await transcribeWithGemini(audio(GEMINI_INLINE_MAX_BYTES), 'audio/wav');
    expect(captured.calls).toBe(1);
  });
});

describe('transcribeWithGemini — request shape', () => {
  test('posts to the default model endpoint with the audio inlined as base64', async () => {
    const captured = captureRequest(generateContentResponse('hello'));

    await transcribeWithGemini(audio(6), 'audio/mpeg');

    expect(captured.url).toBe(
      'https://generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent'
    );
    expect(inlineDataOf(captured).mime_type).toBe('audio/mp3');
    expect(inlineDataOf(captured).data).toBe(Buffer.from(new Uint8Array(6).fill(0x41)).toString('base64'));
    // The default is 3.8 Flash: Gemini 3.x removed sampling params (#3009).
    expect('temperature' in captured.body!.generationConfig).toBe(false);
    expect(captured.body!.contents[0].role).toBe('user');
  });

  test('3.x models get thinking only, no temperature (#3009)', async () => {
    // Only a `thinkingBudget` (2.5) row would get temperature; the last one,
    // 2.5 Flash Lite, was retired in Dec 2026, so every row is 3.x now.
    const cases: Array<[string, boolean]> = [
      ['gemini-3.8-flash', false],
      ['gemini-3.5-flash-lite', false],
    ];
    for (const [model, sendsTemperature] of cases) {
      const captured = captureRequest(generateContentResponse('hello'));
      await transcribeWithGemini(audio(), 'audio/wav', undefined, undefined, { model });
      const config = captured.body!.generationConfig;
      expect('temperature' in config, model).toBe(sendsTemperature);
      if (sendsTemperature) expect(config.temperature, model).toBe(0);
      expect(Object.keys(config.thinkingConfig), model).toHaveLength(1);
    }
  });

  test('URL-encodes the caller-selected model instead of splicing it in raw', async () => {
    const captured = captureRequest(generateContentResponse('hello'));

    await transcribeWithGemini(audio(), 'audio/wav', undefined, undefined, { model: 'models/weird one' });
    expect(captured.url).toBe(
      'https://generativelanguage.googleapis.com/v1beta/models/models%2Fweird%20one:generateContent'
    );
  });

  test('keeps thinking at the lowest value each model family allows', async () => {
    const cases: Array<[string, Record<string, unknown>]> = [
      // 3.5 Flash Lite accepts minimal/low/medium/high (default minimal) and
      // no thinkingBudget.
      ['gemini-3.5-flash-lite', { thinkingLevel: 'minimal' }],
      // 3.8 Flash has no 'minimal' and cannot turn thinking off (#1019).
      ['gemini-3.8-flash', { thinkingLevel: 'low' }],
      // An id with no registry row (the route canonicalizes aliases and rejects
      // unknown ids first) gets the default model's config — no longer a
      // thinkingBudget 0 guess, which Pro models reject.
      ['gemini-3-flash-preview', { thinkingLevel: 'low' }],
      // 2.5 Pro's and 2.5 Flash's rows are gone (#3009); the route serves both
      // as 3.8 Flash. Likewise the retired 2.5 Flash Lite / 3.1 Pro preview ids
      // (Dec 2026): the route aliases them first, so the adapter only ever sees
      // a raw one in a direct call, and then sends the default's config.
      ['gemini-2.5-pro', { thinkingLevel: 'low' }],
      ['gemini-2.5-flash', { thinkingLevel: 'low' }],
      ['gemini-2.5-flash-lite', { thinkingLevel: 'low' }],
      ['gemini-3.1-pro-preview', { thinkingLevel: 'low' }],
      ['some-future-model', { thinkingLevel: 'low' }],
    ];

    for (const [model, expected] of cases) {
      const captured = captureRequest(generateContentResponse('hello'));
      await transcribeWithGemini(audio(), 'audio/wav', undefined, undefined, { model });
      expect(captured.body!.generationConfig.thinkingConfig).toEqual(expected);
    }
  });

  test('names an explicit language in prose and keeps the code beside it', async () => {
    const captured = captureRequest(generateContentResponse('bonjour'));

    await transcribeWithGemini(audio(), 'audio/wav', 'fr-FR');
    const prompt = promptTextOf(captured);
    expect(prompt).toContain('French');
    expect(prompt).toContain('code "fr-FR"');
    expect(prompt).toContain('transcribe it in that language');
  });

  test('says nothing about language for auto-detect', async () => {
    const captured = captureRequest(generateContentResponse('hello'));

    await transcribeWithGemini(audio(), 'audio/wav', 'auto');
    expect(promptTextOf(captured)).not.toContain('The audio is in');
  });

  test('quotes vocabulary terms and strips bullet markers', async () => {
    const captured = captureRequest(generateContentResponse('hello'));

    await transcribeWithGemini(audio(), 'audio/wav', undefined, '- HyperWhisper\n- Fly.io, Deepgram');
    const prompt = promptTextOf(captured);
    expect(prompt).toContain('Spell these terms exactly when you hear them: "HyperWhisper", "Fly.io", "Deepgram".');
    expect(prompt).not.toContain('"- HyperWhisper"');
  });

  test('caps the vocabulary at 100 terms so a huge list cannot inflate the prompt', async () => {
    const captured = captureRequest(generateContentResponse('hello'));
    const terms = Array.from({ length: 150 }, (_, i) => `term${i}`);

    await transcribeWithGemini(audio(), 'audio/wav', undefined, terms.join(','));
    const prompt = promptTextOf(captured);
    expect(prompt).toContain('"term99"');
    expect(prompt).not.toContain('"term100"');
  });

  test('omits the vocabulary sentence when the prompt has no usable terms', async () => {
    const captured = captureRequest(generateContentResponse('hello'));

    await transcribeWithGemini(audio(), 'audio/wav', undefined, ',,\n');
    expect(promptTextOf(captured)).not.toContain('Spell these terms');
  });
});

describe('transcribeWithGemini — upstream error mapping', () => {
  test('a bad API key is a hard error, not a failover signal', async () => {
    for (const status of [401, 403]) {
      respondWith(status);
      const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
      // ProviderUnavailableError would send the route on to the next provider;
      // our own broken credential must surface instead of being papered over.
      expect(thrown).not.toBeInstanceOf(ProviderUnavailableError);
      expect(thrown.message).toBe('Gemini API key is invalid or unauthorized');
    }
  });

  test('a 429 fails over as a rate limit', async () => {
    respondWith(429);
    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('rate limit exceeded');
  });

  test('a 402 fails over instead of failing the request', async () => {
    respondWith(402);
    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('insufficient funds');
  });

  test('a 5xx fails over as an upstream error', async () => {
    respondWith(503);
    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('upstream 5xx: 503');
  });

  test('another 4xx is an input error carrying the upstream status', async () => {
    respondWith(400, 'unsupported audio mime type');
    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderInputError);
    expect(thrown.status).toBe(400);
    // The body stays in `clientMessage` only, never the logged message (#2163);
    // no route sends `clientMessage` (#2131).
    expect(thrown.message).not.toContain('unsupported audio mime type');
    expect(thrown.clientMessage).toContain('unsupported audio mime type');
  });

  test('a 200 with a body that is not JSON fails over rather than throwing a parse error', async () => {
    globalThis.fetch = mock(async () => new Response('<html>proxy error</html>', {
      status: 200,
      headers: { 'Content-Type': 'text/html' },
    })) as unknown as typeof fetch;

    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.message).toContain('malformed 200 response body');
  });
});

describe('transcribeWithGemini — timeout budget', () => {
  test('an aborted request is reported as a timeout on the shared budget', async () => {
    globalThis.fetch = mock(async () => {
      throw new DOMException('The operation was aborted.', 'AbortError');
    }) as unknown as typeof fetch;

    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.kind).toBe('timeout');
    expect(thrown.message).toContain('timeout after 15000ms');
  });

  test('a connection failure is a network error, not a timeout', async () => {
    globalThis.fetch = mock(async () => {
      throw new TypeError('Unable to connect');
    }) as unknown as typeof fetch;

    const thrown = await transcribeWithGemini(audio(), 'audio/wav').catch((e) => e);
    expect(thrown).toBeInstanceOf(ProviderUnavailableError);
    expect(thrown.kind).toBe('network_error');
  });
});

describe('transcribeWithGemini — result and billing', () => {
  test('joins every text part, trims it, and derives duration from the audio tokens', async () => {
    globalThis.fetch = mock(async () => Response.json({
      candidates: [{ content: { parts: [{ text: '  hello ' }, { text: 'world  ' }, { notText: 1 }] } }],
      usageMetadata: {
        promptTokenCount: 2000,
        promptTokensDetails: [{ modality: 'AUDIO', tokenCount: 1920 }],
        candidatesTokenCount: 10,
      },
    })) as unknown as typeof fetch;

    const result = await transcribeWithGemini(audio(), 'audio/wav', 'en-US');
    expect(result.text).toBe('hello world');
    expect(result.source).toBe('gemini');
    expect(result.language).toBe('en-US');
    expect(result.durationSeconds).toBe(1920 / AUDIO_TOKENS_PER_SECOND);
  });

  test('bills the prompt-text remainder as text input, plus thinking as output', async () => {
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('hello', {
      promptTokenCount: 2000,
      promptTokensDetails: [{ modality: 'AUDIO', tokenCount: 1920 }],
      candidatesTokenCount: 100,
      thoughtsTokenCount: 50,
    }))) as unknown as typeof fetch;

    // No current row bills text below audio (2.5 Flash Lite did until it was
    // retired in Dec 2026), so pin the remainder against 3.5 Flash Lite's own
    // rates: the 80 text tokens must be billed, not dropped.
    const result = await transcribeWithGemini(audio(), 'audio/wav', undefined, undefined, { model: 'gemini-3.5-flash-lite' });

    // gemini-3.5-flash-lite: audio $0.30/M, text $0.30/M, output $2.50/M.
    // 1920 audio + 80 text + (100 + 50) output.
    expect(result.costUsd).toBeCloseTo(1920 * 0.3e-6 + 80 * 0.3e-6 + 150 * 2.5e-6, 9);
    // Dropping the 80 text tokens would give less.
    expect(result.costUsd).toBeGreaterThan(1920 * 0.3e-6 + 150 * 2.5e-6);
  });

  test('bills thinking tokens as output, not as free', async () => {
    const costFor = async (thoughtsTokenCount: number) => {
      globalThis.fetch = mock(async () => Response.json(generateContentResponse('hello', {
        promptTokenCount: 1920,
        promptTokensDetails: [{ modality: 'AUDIO', tokenCount: 1920 }],
        candidatesTokenCount: 100,
        thoughtsTokenCount,
      }))) as unknown as typeof fetch;
      const result = await transcribeWithGemini(audio(), 'audio/wav', undefined, undefined, { model: 'gemini-3.5-flash-lite' });
      return result.costUsd;
    };

    const withoutThinking = await costFor(0);
    const withThinking = await costFor(400);
    // 400 extra output tokens at $2.50/M (3.5 Flash Lite).
    expect(withThinking - withoutThinking).toBeCloseTo(400 * 2.5e-6, 9);
  });

  // #2634: the endpoint is token-billed, so silent audio is charged what Google
  // billed (2000 prompt tokens + 5 output), never $0.
  test('an empty transcript is reported as no_speech and billed for its tokens', async () => {
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('   ', {
      promptTokenCount: 2000,
      promptTokensDetails: [{ modality: 'AUDIO', tokenCount: 1920 }],
      candidatesTokenCount: 5,
    }))) as unknown as typeof fetch;

    const result = await transcribeWithGemini(audio(), 'audio/wav', 'en-US');
    expect(result.source).toBe('no_speech');
    expect(result.text).toBe('');
    expect(result.costUsd).toBeGreaterThan(0);
    // 1920 audio tokens at 32 tok/s.
    expect(result.durationSeconds).toBeCloseTo(60, 6);
  });

  test('the no_speech log event records the token-derived duration, and null when usage is absent', async () => {
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('   ', {
      promptTokenCount: 2000,
      promptTokensDetails: [{ modality: 'AUDIO', tokenCount: 1920 }],
    }))) as unknown as typeof fetch;
    const reported = await captureNoSpeechEvent(() => transcribeWithGemini(audio(), 'audio/wav', 'en-US'));
    // 1920 audio tokens at 32 tok/s.
    expect(reported.upstreamDurationSeconds as number).toBeCloseTo(60, 6);

    // No usageMetadata at all: resolveAudioInputTokens falls through to a byte
    // estimate, which must never be logged as Gemini's own number.
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('   '))) as unknown as typeof fetch;
    const estimated = await captureNoSpeechEvent(
      () => transcribeWithGemini(audio(480_000), 'audio/wav', 'en-US'),
    );
    expect(estimated.upstreamDurationSeconds).toBeNull();
    expect(estimated.upstreamDurationSeconds).not.toBe(60);
  });

  test('a promptTokenCount with NO modality breakdown logs null, not the locally-estimated remainder', async () => {
    // The billing tier subtracts `estimatePromptTextTokens()` — a local
    // ~4-chars-per-token guess over the instruction + vocabulary we sent — from
    // the prompt total. That is a fine billing input and a false upstream
    // measurement: the remainder moves with OUR estimate, so logging it as
    // `upstreamDurationSeconds` records our guess as Gemini's own number. That
    // field exists to make exactly that impossible. (review r2)
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('   ', {
      promptTokenCount: 2000,
      // No promptTokensDetails: nothing here says how much of the 2000 is audio.
    }))) as unknown as typeof fetch;

    const reported = await captureNoSpeechEvent(
      () => transcribeWithGemini(audio(), 'audio/wav', 'en-US'),
    );
    expect(reported.upstreamDurationSeconds).toBeNull();

    // A partial breakdown that DOES account for the non-audio tokens is entirely
    // upstream-derived, so it is still reported: (2000 - 80) / 32 = 60 s.
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('   ', {
      promptTokenCount: 2000,
      promptTokensDetails: [{ modality: 'TEXT', tokenCount: 80 }],
    }))) as unknown as typeof fetch;
    const fromBreakdown = await captureNoSpeechEvent(
      () => transcribeWithGemini(audio(), 'audio/wav', 'en-US'),
    );
    expect(fromBreakdown.upstreamDurationSeconds as number).toBeCloseTo(60, 6);
  });

  test('a response with no candidates at all is no_speech rather than a crash', async () => {
    globalThis.fetch = mock(async () => Response.json({ usageMetadata: { promptTokenCount: 100 } })) as unknown as typeof fetch;

    const result = await transcribeWithGemini(audio(), 'audio/wav');
    expect(result.source).toBe('no_speech');
    expect(result.text).toBe('');
  });

  test('falls back to a byte-based estimate when Gemini returns no usage at all', async () => {
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('hello'))) as unknown as typeof fetch;

    // 480_000 bytes ≈ 1 minute at the 64 kbps estimate → 1920 audio tokens.
    const result = await transcribeWithGemini(audio(480_000), 'audio/wav', undefined, undefined, { model: 'gemini-3.5-flash-lite' });
    expect(result.durationSeconds).toBeCloseTo(60, 6);
    // No usage total → no text tokens are invented, so it is audio-only billing
    // (3.5 Flash Lite audio $0.30/M).
    expect(result.costUsd).toBeCloseTo(1920 * 0.3e-6, 9);
  });

  test('prices a non-default model at that model rate', async () => {
    globalThis.fetch = mock(async () => Response.json(generateContentResponse('hello', {
      promptTokenCount: 1920,
      promptTokensDetails: [{ modality: 'AUDIO', tokenCount: 1920 }],
      candidatesTokenCount: 0,
    }))) as unknown as typeof fetch;

    const result = await transcribeWithGemini(audio(), 'audio/wav', undefined, undefined, {
      model: 'gemini-3.5-flash-lite',
    });
    // 3.5 Flash Lite audio input is $0.30/M against 3.8 Flash's $0.75/M.
    expect(result.costUsd).toBeCloseTo(1920 * 0.3e-6, 9);
  });
});
