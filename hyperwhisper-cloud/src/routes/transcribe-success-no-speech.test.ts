// Issue #2634: a no_speech result from a TOKEN-billed upstream (Gemini
// :generateContent, Gemini Transcribe) carries the cost the upstream
// billed, and the real /transcribe route charges it. A per-minute model's
// no_speech stays free. Every request goes through the real route — real auth,
// real `validateCredits`, real `deductCredits` — with only the edges faked: the
// licence cache (`../lib/redis`), the upstreams and licence API (`fetch`), and
// the hold store (same harness as transcribe-credit-holds.test.ts).

import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import { pcm16Wav, wav } from '../test-support/wav';
import { readAudioContainerDuration } from '../lib/audio-container-duration';
import { reservationAudioSeconds } from '../lib/audio-duration';
import { createMemoryCreditHoldStore } from '../lib/credit-hold-store-memory';
import { stubEnv } from '../test-support/env';

mock.module('../lib/redis', () => ({
  // Full export surface: a partial redis mock is process-wide in bun and breaks
  // every suite that loads after this one.
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async () => ({ isValid: true, credits: 1000, cachedAt: 'cached' }),
  cacheLicense: async () => {},
}));

const { transcribeRoute } = await import('./transcribe');
const { drainPendingDeductions } = await import('../middleware/credits');
const { drainPendingHoldReleases, setCreditHoldStoreForTests } = await import('../middleware/credit-holds');

const originalFetch = globalThis.fetch;
const restores: Array<() => void> = [];

interface Charge { license_key: string; amount: number }
let charges: Charge[];
let upstreamBody: unknown;

function silentRequest(provider: string, model: string, audio: ArrayBuffer): Request {
  return new Request('http://localhost/transcribe?account_key=test-license&language=en', {
    method: 'POST',
    headers: {
      'Content-Type': 'audio/wav',
      'Content-Length': String(audio.byteLength),
      'X-STT-Provider': provider,
      'X-STT-Model': model,
    },
    body: audio,
  });
}

async function send(provider: string, model: string, audio = pcm16Wav(60)) {
  const app = new Hono();
  app.post('/transcribe', transcribeRoute);
  const res = await app.request(silentRequest(provider, model, audio));
  const body = await res.json() as { text: string; duration: number; no_speech_detected?: boolean; cost: { usd: number; credits: number } };
  await drainPendingDeductions(2000);
  await drainPendingHoldReleases(2000);
  return { status: res.status, body };
}

beforeEach(() => {
  charges = [];
  setCreditHoldStoreForTests(createMemoryCreditHoldStore());
  restores.push(stubEnv('GEMINI_API_KEY', 'test-gemini-key'), stubEnv('OPENAI_API_KEY', 'test-openai-key'));
  globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.startsWith('https://generativelanguage.googleapis.com/') || url.startsWith('https://api.openai.com/')) {
      return Response.json(upstreamBody);
    }
    if (url.includes('/api/license/credits')) {
      const charge = JSON.parse(String(init?.body)) as Charge;
      charges.push(charge);
      return Response.json({ credits_remaining: 1000 - charge.amount });
    }
    throw new Error(`Unexpected fetch: ${url}`);
  }) as unknown as typeof fetch;
});

afterEach(() => {
  setCreditHoldStoreForTests(null);
  globalThis.fetch = originalFetch;
  while (restores.length > 0) restores.pop()!();
});

describe('/transcribe charges a retired OpenAI id at the gpt-transcribe minute rate', () => {
  test('a per-minute model with no upstream duration still charges the byte estimate', async () => {
    upstreamBody = { text: 'hello' };
    const { status, body } = await send('openai', 'gpt-transcribe', pcm16Wav(5));
    expect(status).toBe(200);
    expect(body.cost).toEqual({ usd: 0.0015, credits: 1.5 });
    expect(charges).toHaveLength(1);
    expect(charges[0].amount).toBe(1.5);
  });

  const reported = { type: 'duration', seconds: 5 };
  for (const { highRate, usage, usd, credits, seconds } of [
    { highRate: false, usage: reported, usd: 0.000375, credits: 0.4, seconds: 5 },
    { highRate: true, usage: reported, usd: 0.000375, credits: 0.4, seconds: 5 },
    // Without a reported duration, charge all bytes at 64 kbps (~20 s or ~360 s).
    { highRate: false, usage: undefined, usd: 0.0015, credits: 1.5, seconds: 20 },
    { highRate: true, usage: undefined, usd: 0.027, credits: 27, seconds: 360 },
  ]) {
    const format = highRate ? '96 kHz stereo PCM24' : '16 kHz mono PCM16';
    const clip = () => {
      const audio = highRate
        ? wav({ sampleRate: 96_000, channels: 2, bitsPerSample: 24, dataBytes: 5 * 576_000 })
        : pcm16Wav(5);
      if (highRate) {
        expect(readAudioContainerDuration(audio)).toMatchObject({ maxBytesPerSecond: 384_000, durationSeconds: 7.5 });
        expect(reservationAudioSeconds(audio)).toBe(10);
      }
      return audio;
    };

    test(`speech, ${format}, ${usage ? 'reported seconds' : 'byte fallback'}`, async () => {
      upstreamBody = { text: 'hello', usage };
      const { status, body } = await send('openai', 'gpt-4o-mini-transcribe', clip());
      expect(status).toBe(200);
      expect(body.cost).toEqual({ usd, credits });
      expect(charges).toHaveLength(1);
      expect(charges[0]).toMatchObject({ amount: credits, metadata: { transcription_cost_usd: usd } });
      expect(body.duration).toBeCloseTo(seconds, 1);
    });

    test(`no speech, ${format}, ${usage ? 'reported seconds' : 'byte fallback'}: free`, async () => {
      upstreamBody = { text: '', usage };
      const { status, body } = await send('openai', 'gpt-4o-mini-transcribe', clip());
      expect(status).toBe(200);
      expect(body.cost.credits).toBe(0);
      expect(charges).toEqual([]);
    });
  }
});

describe('/transcribe charges a token-billed no_speech (#2634)', () => {
  test('gemini: silent audio is charged the tokens Google billed', async () => {
    upstreamBody = {
      candidates: [{ content: { parts: [{ text: '' }] } }],
      usageMetadata: {
        promptTokenCount: 2_020, // 60 s at 32 tokens/s + 100 prompt tokens
        promptTokensDetails: [{ modality: 'TEXT', tokenCount: 100 }, { modality: 'AUDIO', tokenCount: 1_920 }],
        candidatesTokenCount: 0,
        thoughtsTokenCount: 2_000,
      },
    };
    const { status, body } = await send('gemini', 'gemini-3.8-flash');
    expect(status).toBe(200);
    expect(body.no_speech_detected).toBe(true);
    expect(body.cost.usd).toBeGreaterThan(0);
    expect(body.cost.credits).toBeGreaterThan(0);
    expect(charges).toHaveLength(1);
    expect(charges[0]).toMatchObject({ license_key: 'test-license', amount: body.cost.credits });
  });

  test('a retired openai id (gpt-4o-mini-transcribe) is served as per-minute gpt-transcribe: silence stays free', async () => {
    // The token-billed gpt-4o-* rows were retired in Dec 2026; their ids alias
    // to gpt-transcribe, so an old app's silent clip is no longer charged.
    for (const retired of ['gpt-4o-mini-transcribe', 'gpt-4o-mini-transcribe-2025-12-15', 'whisper-1']) {
      upstreamBody = { text: '', language: 'en', usage: { type: 'duration', seconds: 60 } };
      const { status, body } = await send('openai', retired);
      expect(status, retired).toBe(200);
      expect(body.no_speech_detected, retired).toBe(true);
      expect(body.cost.credits, retired).toBe(0);
    }
    expect(charges).toEqual([]);
  });

  test('openai gpt-transcribe (per minute): silent audio stays free', async () => {
    upstreamBody = { text: '', language: 'en', usage: { type: 'duration', seconds: 60 } };
    const { status, body } = await send('openai', 'gpt-transcribe');
    expect(status).toBe(200);
    expect(body.no_speech_detected).toBe(true);
    expect(body.cost.credits).toBe(0);
    expect(charges).toEqual([]);
  });
});
