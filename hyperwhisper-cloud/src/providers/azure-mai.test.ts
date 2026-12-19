import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { transcribeWithAzureMai } from './azure-mai';
import { getProviderDef } from '../lib/stt-models';
import { AudioTooLargeError, ProviderUnavailableError, UnsupportedAudioFormatError } from './types';
import { captureNoSpeechEvent } from './test-support';
import { saveEnv } from '../test-support/env';

const originalFetch = globalThis.fetch;
const ENV_KEYS = [
  'FLY_REGION',
  'AZURE_SPEECH_KEY_EASTUS',
  'AZURE_SPEECH_KEY_NORTHEUROPE',
  'AZURE_SPEECH_KEY_SOUTHEASTASIA',
] as const;
let restoreEnv: Array<() => void> = [];

beforeEach(() => {
  restoreEnv = ENV_KEYS.map((key) => saveEnv(key));
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  for (const restore of restoreEnv) restore();
});

function successResponse(text = 'hello world', locale = 'en-US') {
  return Response.json({
    combinedPhrases: [{ text }],
    durationMilliseconds: 4200,
    phrases: [{ locale }],
  });
}

describe('transcribeWithAzureMai — input gates (no upstream call)', () => {
  test('rejects audio over the 300 MB cap with AudioTooLargeError before any fetch', async () => {
    let called = false;
    globalThis.fetch = mock(async () => { called = true; return successResponse(); }) as unknown as typeof fetch;

    const oversized = new ArrayBuffer(300 * 1024 * 1024 + 1);
    await expect(transcribeWithAzureMai(oversized, 'audio/wav')).rejects.toThrow(AudioTooLargeError);
    expect(called).toBe(false);
  });

  test('rejects an unaccepted content type (webm) with UnsupportedAudioFormatError before any fetch', async () => {
    let called = false;
    globalThis.fetch = mock(async () => { called = true; return successResponse(); }) as unknown as typeof fetch;

    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/webm;codecs=opus'))
      .rejects.toThrow(UnsupportedAudioFormatError);
    expect(called).toBe(false);
  });

  test('accepts wav/mp3/flac content types (case- and parameter-insensitive)', async () => {
    process.env.AZURE_SPEECH_KEY_EASTUS = 'key';
    let calls = 0;
    globalThis.fetch = mock(async () => { calls += 1; return successResponse(); }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/WAV');
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/mpeg');
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/flac');
    expect(calls).toBe(3);
  });

  test('throws a plain (non-fallback) Error when no key is configured for the resolved region', async () => {
    delete process.env.AZURE_SPEECH_KEY_EASTUS;
    delete process.env.FLY_REGION;
    let called = false;
    globalThis.fetch = mock(async () => { called = true; return successResponse(); }) as unknown as typeof fetch;

    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav')).rejects.toThrow(
      'AZURE_SPEECH_KEY_EASTUS not configured',
    );
    expect(called).toBe(false);
  });
});

describe('transcribeWithAzureMai — region routing', () => {
  test('defaults to eastus when FLY_REGION is unset', async () => {
    delete process.env.FLY_REGION;
    process.env.AZURE_SPEECH_KEY_EASTUS = 'east-key';
    let calledUrl = '';
    globalThis.fetch = mock(async (input: RequestInfo | URL) => { calledUrl = String(input); return successResponse(); }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(calledUrl).toContain('eastus.api.cognitive.microsoft.com');
  });

  test('routes an APAC Fly region (nrt) to southeastasia', async () => {
    process.env.FLY_REGION = 'nrt';
    process.env.AZURE_SPEECH_KEY_SOUTHEASTASIA = 'apac-key';
    let calledUrl = '';
    let authHeader = '';
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      calledUrl = String(input);
      authHeader = (init?.headers as Record<string, string>)['Ocp-Apim-Subscription-Key'];
      return successResponse();
    }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(calledUrl).toContain('southeastasia.api.cognitive.microsoft.com');
    expect(authHeader).toBe('apac-key');
  });

  test('routes an EU Fly region (fra) to northeurope', async () => {
    process.env.FLY_REGION = 'fra';
    process.env.AZURE_SPEECH_KEY_NORTHEUROPE = 'eu-key';
    let calledUrl = '';
    globalThis.fetch = mock(async (input: RequestInfo | URL) => { calledUrl = String(input); return successResponse(); }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(calledUrl).toContain('northeurope.api.cognitive.microsoft.com');
  });

  test('falls back to eastus when the preferred regional key is not provisioned', async () => {
    process.env.FLY_REGION = 'nrt'; // prefers southeastasia
    delete process.env.AZURE_SPEECH_KEY_SOUTHEASTASIA; // not provisioned
    process.env.AZURE_SPEECH_KEY_EASTUS = 'east-key';
    let calledUrl = '';
    globalThis.fetch = mock(async (input: RequestInfo | URL) => { calledUrl = String(input); return successResponse(); }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(calledUrl).toContain('eastus.api.cognitive.microsoft.com');
  });
});

describe('transcribeWithAzureMai — request shape', () => {
  beforeEach(() => { process.env.AZURE_SPEECH_KEY_EASTUS = 'east-key'; });

  test('every model the registry routes here has a wire string', async () => {
    // The adapter no longer states its own default — it reads the registry —
    // but it still owns the internal-id → Azure-wire-string map. A model added
    // to `stt-models.ts` with no row in that map would silently fall back to
    // the default model's request shape, i.e. run as a model nobody asked for.
    let lastDefinition: any;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      lastDefinition = JSON.parse(await (form.get('definition') as Blob).text());
      return successResponse();
    }) as unknown as typeof fetch;

    const wireFor: Record<string, string> = {
      'mai-transcribe-2': 'MAI-Transcribe-2',
      'mai-transcribe-2.5': 'MAI-Transcribe-2.5',
    };
    for (const registryModel of getProviderDef('azure-mai').models) {
      await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, undefined, {
        model: registryModel.id,
      });
      expect(wireFor[registryModel.id]).toBeDefined();
      expect(lastDefinition.enhancedMode.model).toBe(wireFor[registryModel.id]);
    }

    // An inherited Object.prototype key is not a model. With `in` instead of
    // `Object.hasOwn` the guard passed and `enhancedMode.model` became the
    // Object constructor itself.
    for (const proto of ['constructor', 'toString', 'hasOwnProperty']) {
      await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, undefined, {
        model: proto,
      });
      expect(lastDefinition.enhancedMode.model).toBe('MAI-Transcribe-2');
      // ...and it takes the DEFAULT model's request shape, not a half-applied one.
      expect(lastDefinition.enhancedMode.modelOptions).toEqual({ transcribeStyle: 'clean' });
    }
  });

  test('sends a monolingual locale for an explicit non-auto language, and no locales for auto/absent', async () => {
    let lastDefinition: any;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      lastDefinition = JSON.parse(await (form.get('definition') as Blob).text());
      return successResponse();
    }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', 'fr-FR');
    expect(lastDefinition.locales).toEqual(['fr']);

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', 'auto');
    expect(lastDefinition.locales).toBeUndefined();

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(lastDefinition.locales).toBeUndefined();
  });

  test('parses initial_prompt into a bounded phraseList (dedup separators, drop overlength terms, cap at 100)', async () => {
    let lastDefinition: any;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      lastDefinition = JSON.parse(await (form.get('definition') as Blob).text());
      return successResponse();
    }) as unknown as typeof fetch;

    const tooLong = 'x'.repeat(51);
    const prompt = `HyperWhisper, SwiftUI\n- Fly.io;${tooLong}`;
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, prompt);
    expect(lastDefinition.phraseList.phrases).toEqual(['HyperWhisper', 'SwiftUI', 'Fly.io']);

    const manyTerms = Array.from({ length: 150 }, (_, i) => `term${i}`).join(',');
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, manyTerms);
    expect(lastDefinition.phraseList.phrases.length).toBe(100);
  });

  test('omits phraseList when no initial_prompt is given', async () => {
    let lastDefinition: any;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      lastDefinition = JSON.parse(await (form.get('definition') as Blob).text());
      return successResponse();
    }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(lastDefinition.phraseList).toBeUndefined();
  });

  test('sends the exact definition body each model wants', async () => {
    let lastDefinition: any;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      lastDefinition = JSON.parse(await (form.get('definition') as Blob).text());
      return successResponse();
    }) as unknown as typeof fetch;

    // 2.5 — its own explicit wire string (never a case transform of the id),
    // and the same nested transcribeStyle as v2.
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, undefined, {
      model: 'mai-transcribe-2.5',
    });
    expect(lastDefinition).toEqual({
      enhancedMode: {
        enabled: true,
        model: 'MAI-Transcribe-2.5',
        modelOptions: { transcribeStyle: 'clean' },
      },
    });

    // The retired 1.5 id is aliased to v2 by the registry before dispatch; a
    // direct call with it is not a known wire id, so it takes the default shape
    // and never puts the lowercase 1.5 wire string on the request.
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, undefined, {
      model: 'mai-transcribe-1.5',
    });
    expect(lastDefinition.enhancedMode.model).toBe('MAI-Transcribe-2');

    // No model at all resolves to the REGISTRY default, which is now v2. A
    // client that sends no X-STT-Model is migrated onto v2 — that is what
    // `stt-models.ts` `defaultModel` means, and the route resolves it there
    // before this adapter is reached, so this is the only shape production can
    // produce. The previous form of this test certified the opposite.
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(lastDefinition).toEqual({
      enhancedMode: {
        enabled: true,
        model: 'MAI-Transcribe-2',
        modelOptions: { transcribeStyle: 'clean' },
      },
    });

    // v2 — the doc's capitalisation, and transcribeStyle NESTED inside
    // enhancedMode. No `diarization` (a top-level sibling upstream) and no
    // `timestamps`: both change the response shape the parser reads.
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, undefined, {
      model: 'mai-transcribe-2',
    });
    expect(lastDefinition).toEqual({
      enhancedMode: {
        enabled: true,
        model: 'MAI-Transcribe-2',
        modelOptions: { transcribeStyle: 'clean' },
      },
    });
    expect(lastDefinition.diarization).toBeUndefined();
    expect(lastDefinition.enhancedMode.modelOptions.timestamps).toBeUndefined();
  });

  test('resolves locales against the model that ran, not a single shared list', async () => {
    let lastDefinition: any;
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      lastDefinition = JSON.parse(await (form.get('definition') as Blob).text());
      return successResponse();
    }) as unknown as typeof fetch;

    // Welsh, Croatian, Javanese, Burmese and Serbian are on 2.5's table only.
    // On v2 they must fall to auto-detect rather than pin Azure to a locale
    // that model does not have.
    for (const code of ['cy', 'hr', 'jv', 'my', 'sr']) {
      await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', code, undefined, {
        model: 'mai-transcribe-2.5',
      });
      expect(lastDefinition.locales, code).toEqual([code]);

      await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', code, undefined, {
        model: 'mai-transcribe-2',
      });
      expect(lastDefinition.locales, code).toBeUndefined();
    }

    // The picker sends Javanese as Whisper's `jw`; Azure lists `jv`.
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', 'jw', undefined, {
      model: 'mai-transcribe-2.5',
    });
    expect(lastDefinition.locales).toEqual(['jv']);

    // v2's own codes still pin on both models.
    for (const model of ['mai-transcribe-2', 'mai-transcribe-2.5']) {
      await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', 'he', undefined, { model });
      expect(lastDefinition.locales, model).toEqual(['he']);
    }

    // The picker's `tl` unfolds to the `fil` Azure documents.
    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', 'tl', undefined, {
      model: 'mai-transcribe-2',
    });
    expect(lastDefinition.locales).toEqual(['fil']);
  });

  test('sends the definition part as application/json (Azure rejects text/plain)', async () => {
    let definitionType = '';
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const form = init?.body as FormData;
      definitionType = (form.get('definition') as Blob).type;
      return successResponse();
    }) as unknown as typeof fetch;

    await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    // Blob normalizes the type string (adds charset=utf-8) but the essence must
    // stay application/json — text/plain is what triggers Azure's 400.
    expect(definitionType.startsWith('application/json')).toBe(true);
  });
});

describe('transcribeWithAzureMai — success and no-speech results', () => {
  beforeEach(() => { process.env.AZURE_SPEECH_KEY_EASTUS = 'east-key'; });

  test('returns text, duration, detected language and computed cost on a transcript', async () => {
    globalThis.fetch = mock(async () => successResponse('bonjour le monde', 'fr-FR')) as unknown as typeof fetch;

    const result = await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav', undefined, undefined, {
      model: 'mai-transcribe-2.5',
    });
    expect(result.text).toBe('bonjour le monde');
    expect(result.language).toBe('fr-FR');
    expect(result.durationSeconds).toBe(4.2);
    expect(result.source).toBe('azure-mai');
    // 4.2s = 0.07 min * ($0.10/60)/min (2.5 bills v2's rate)
    expect(result.costUsd).toBeCloseTo(0.07 * (0.10 / 60), 5);
  });

  test('a caller that names no model is billed at the registry default rate', async () => {
    globalThis.fetch = mock(async () => successResponse('bonjour le monde', 'fr-FR')) as unknown as typeof fetch;

    // The registry default is mai-transcribe-2, so an X-STT-Model-less request
    // bills at v2's $0.10/hr (the retired 1.5 billed $0.006/min). Asserted because this is
    // exactly the pair the adapter used to disagree with the registry about.
    const result = await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    // 4.2s = 0.07 min * ($0.10/60)/min
    expect(result.costUsd).toBeCloseTo(0.07 * (0.10 / 60), 5);
  });

  test('an empty or whitespace-only transcript maps to a zero-cost no_speech result', async () => {
    globalThis.fetch = mock(async () => successResponse('   ', 'en-US')) as unknown as typeof fetch;

    const result = await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(result.source).toBe('no_speech');
    expect(result.text).toBe('');
    expect(result.costUsd).toBe(0);
  });

  test('a response with no combinedPhrases at all is also treated as no_speech', async () => {
    globalThis.fetch = mock(async () => Response.json({ durationMilliseconds: 1000 })) as unknown as typeof fetch;

    const result = await transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav');
    expect(result.source).toBe('no_speech');
  });

  test('the no_speech log event records the upstream duration, and null when there is none', async () => {
    globalThis.fetch = mock(async () => successResponse('   ', 'en-US')) as unknown as typeof fetch;
    const reported = await captureNoSpeechEvent(
      () => transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'),
    );
    expect(reported.upstreamDurationSeconds).toBe(4.2);

    globalThis.fetch = mock(async () => Response.json({ combinedPhrases: [{ text: '' }] })) as unknown as typeof fetch;
    const missing = await captureNoSpeechEvent(
      () => transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'),
    );
    expect(missing.upstreamDurationSeconds).toBeNull();
  });
});

describe('transcribeWithAzureMai — upstream error mapping', () => {
  beforeEach(() => { process.env.AZURE_SPEECH_KEY_EASTUS = 'east-key'; });

  test('401 maps to a plain Error (invalid key) — not retryable via the fallback chain', async () => {
    globalThis.fetch = mock(async () => new Response('unauthorized', { status: 401 })) as unknown as typeof fetch;
    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'))
      .rejects.toThrow('Azure Speech subscription key is invalid or expired');
  });

  test('403 maps to a plain Error (suspended/out of quota)', async () => {
    globalThis.fetch = mock(async () => new Response('forbidden', { status: 403 })) as unknown as typeof fetch;
    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'))
      .rejects.toThrow('Azure Speech subscription is disabled or out of quota');
  });

  test('402 maps to a plain Error (insufficient funds)', async () => {
    globalThis.fetch = mock(async () => new Response('payment required', { status: 402 })) as unknown as typeof fetch;
    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'))
      .rejects.toThrow('Azure Speech account has insufficient funds');
  });

  test('429 maps to ProviderUnavailableError so the route retries the fallback chain', async () => {
    globalThis.fetch = mock(async () => new Response('rate limited', { status: 429 })) as unknown as typeof fetch;
    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav')).rejects.toThrow(ProviderUnavailableError);
  });

  test('a 5xx maps to ProviderUnavailableError (transient, retryable)', async () => {
    globalThis.fetch = mock(async () => new Response('boom', { status: 503 })) as unknown as typeof fetch;
    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav')).rejects.toThrow(ProviderUnavailableError);
  });

  test('an unmapped 4xx (e.g. 400) surfaces as a plain Error carrying the status', async () => {
    globalThis.fetch = mock(async () => new Response('bad request', { status: 400 })) as unknown as typeof fetch;
    await expect(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav')).rejects.toThrow('Azure MAI error: 400');
  });

  // A 200 whose body is unusable is an upstream hiccup: the retryable
  // ProviderUnavailableError every other adapter throws, never the raw parser or
  // socket text. (#2064)
  async function caught(p: Promise<unknown>): Promise<unknown> {
    try { await p; return undefined; } catch (e) { return e; }
  }

  for (const [label, body] of [
    ['a truncated JSON body', '{"combinedPhrases":[{"text":"hel'],
    ['an HTML body', '<html><body>Bad Gateway</body></html>'],
    ['a JSON null', 'null'],
    ['a bare number', '5'],
    ['a JSON array', '[]'],
    ['a non-string text', '{"combinedPhrases":[{"text":1}]}'],
    ['an object text', '{"combinedPhrases":[{"text":{"a":1}}]}'],
  ] as const) {
    test(`a 200 with ${label} is ProviderUnavailableError (bad_response), not a parser error`, async () => {
      globalThis.fetch = mock(async () => new Response(body, {
        status: 200, headers: { 'Content-Type': 'application/json' },
      })) as unknown as typeof fetch;
      const err = await caught(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'));
      expect(err).toBeInstanceOf(ProviderUnavailableError);
      expect((err as ProviderUnavailableError).kind).toBe('bad_response');
      expect((err as ProviderUnavailableError).status).toBe(200);
      expect((err as Error).message).not.toMatch(/JSON|parse|null/i);
    });
  }

  test('a 200 whose body breaks mid-read is ProviderUnavailableError, not the raw socket error', async () => {
    globalThis.fetch = mock(async () => new Response(new ReadableStream<Uint8Array>({
      start(controller) {
        controller.enqueue(new TextEncoder().encode('{"combinedPhrases":[{"text":"hel'));
        controller.error(new TypeError('socket connection was closed unexpectedly'));
      },
    }), { status: 200, headers: { 'Content-Type': 'application/json' } })) as unknown as typeof fetch;
    const err = await caught(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'));
    expect(err).toBeInstanceOf(ProviderUnavailableError);
    expect((err as ProviderUnavailableError).kind).toBe('bad_response');
    expect((err as Error).message).not.toContain('socket');
  });
});
