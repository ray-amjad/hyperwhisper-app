import { describe, expect, test } from 'bun:test';
import type { Context } from 'hono';
import type { AuthContext } from '../middleware/auth';
import {
  estimateCreditsForProviderFallbacks,
  prepareTranscriptionAudio,
} from './transcribe-audio';
import { pcm16Wav } from '../test-support/wav';

const BASE_INPUT = {
  requestId: 'request-credit-test',
  startTime: performance.now(),
  provider: 'deepgram' as const,
  contentType: 'audio/wav',
  contentLength: 2_048,
  model: 'nova-3-general',
  medical: false,
  auth: {
    identifier: 'licensed-account',
    licenseKey: 'licensed-account',
    credits: 1_000,
  } satisfies AuthContext,
  clientIP: '203.0.113.10',
};

function contextWithBody(body: ArrayBuffer, onRead?: () => void): Context {
  return {
    req: {
      arrayBuffer: async () => {
        onRead?.();
        return body;
      },
    },
  } as unknown as Context;
}

describe('prepareTranscriptionAudio credit enforcement', () => {
  test('Soniox preflight covers silent audio even when the byte fallback exceeds the WAV duration', () => {
    // At 32 KB/s the 64 kbps fallback bills four minutes for a one-minute WAV.
    const held = estimateCreditsForProviderFallbacks({
      provider: 'soniox', sizeBytes: pcm16Wav(60).byteLength, exactAudioSeconds: 60, initialPrompt: 'alpha, beta',
    });
    expect(held).toBe(3.1); // 3 credits of audio plus context, rounded up.
  });

  test('rejects insufficient credits before it allocates an audio body', async () => {
    let bodyReads = 0;

    const result = await prepareTranscriptionAudio({
      ...BASE_INPUT,
      c: contextWithBody(new ArrayBuffer(BASE_INPUT.contentLength), () => bodyReads++),
      auth: { ...BASE_INPUT.auth, credits: 0 },
    });

    expect(result.ok).toBe(false);
    if (result.ok) throw new Error('expected the credit gate to reject the request');
    expect(result.response.status).toBe(402);
    expect((await result.response.json() as { error: string }).error).toBe('Insufficient credits');
    expect(bodyReads).toBe(0);
  });

  test('reads an affordable normal-provider body exactly once', async () => {
    const audio = new ArrayBuffer(BASE_INPUT.contentLength);
    let bodyReads = 0;

    const result = await prepareTranscriptionAudio({
      ...BASE_INPUT,
      c: contextWithBody(audio, () => bodyReads++),
    });

    expect(result).toEqual({ ok: true, audioBuffer: audio });
    expect(bodyReads).toBe(1);
  });

  test('rejects an under-declared body after the credit check', async () => {
    const actualBytes = BASE_INPUT.contentLength + 1;

    const result = await prepareTranscriptionAudio({
      ...BASE_INPUT,
      c: contextWithBody(new ArrayBuffer(actualBytes)),
    });

    expect(result.ok).toBe(false);
    if (result.ok) throw new Error('expected the size gate to reject the request');
    expect(result.response.status).toBe(400);
    expect(await result.response.json()).toMatchObject({
      error: 'Content-Length mismatch',
      declared_bytes: BASE_INPUT.contentLength,
      actual_bytes: actualBytes,
    });
  });

  test('checks a buffered provider again with the exact audio duration', async () => {
    // A 16 kHz WAV can be longer than the safe 24 kHz pre-buffer floor for the
    // same byte length. The first check permits the allocation. The exact check
    // must then stop the request when the account cannot pay for the full clip.
    const audio = pcm16Wav(60, 16_000);
    const minimumCredits = estimateCreditsForProviderFallbacks({ sizeBytes: audio.byteLength, provider: 'meta', exactAudioSeconds: 40 });
    const exactCredits = estimateCreditsForProviderFallbacks({ sizeBytes: audio.byteLength, provider: 'meta', exactAudioSeconds: 60 });
    expect(exactCredits).toBeGreaterThan(minimumCredits);

    let bodyReads = 0;
    const result = await prepareTranscriptionAudio({
      ...BASE_INPUT,
      c: contextWithBody(audio, () => bodyReads++),
      provider: 'meta',
      model: 'parakeet-tdt-0.6b-v3',
      contentLength: audio.byteLength,
      auth: { ...BASE_INPUT.auth, credits: (minimumCredits + exactCredits) / 2 },
    });

    expect(result.ok).toBe(false);
    if (result.ok) throw new Error('expected the exact credit gate to reject the request');
    expect(result.response.status).toBe(402);
    expect(bodyReads).toBe(1);
  });

  test('lets a provider report malformed buffered audio without a second credit rejection', async () => {
    // The adapter owns the public format error. The route must not replace it
    // with a credit error based on a duration estimate that the parser rejected.
    const malformedAudio = new ArrayBuffer(48_044);
    const minimumCredits = estimateCreditsForProviderFallbacks({ sizeBytes: malformedAudio.byteLength, provider: 'meta', exactAudioSeconds: 1 });

    const result = await prepareTranscriptionAudio({
      ...BASE_INPUT,
      c: contextWithBody(malformedAudio),
      provider: 'meta',
      model: 'parakeet-tdt-0.6b-v3',
      contentLength: malformedAudio.byteLength,
      auth: { ...BASE_INPUT.auth, credits: minimumCredits },
    });

    expect(result).toEqual({ ok: true, audioBuffer: malformedAudio });
  });
});

// #2905: Dictation's credit floor is zero, so its body read is bounded by size.
describe('prepareTranscriptionAudio for AssemblyAI Dictation', () => {
  const DICTATION = { ...BASE_INPUT, provider: 'assemblyai' as const, model: 'dictation', language: 'en' };

  /** A body of `chunks` 64 KB chunks that counts how many were pulled and whether it was cancelled. */
  function chunkedBody(chunks: number) {
    const state = { pulled: 0, cancelled: false };
    const stream = new ReadableStream<Uint8Array>({
      pull(controller) {
        if (state.pulled === chunks) return controller.close();
        state.pulled += 1;
        controller.enqueue(new Uint8Array(64 * 1024));
      },
      cancel() { state.cancelled = true; },
    }, { highWaterMark: 0 });
    return { state, c: { req: { raw: { body: stream } } } as unknown as Context };
  }

  test('a chunked body past its declared size is stopped there, not read to the end', async () => {
    const { state, c } = chunkedBody(1_000);

    const result = await prepareTranscriptionAudio({ ...DICTATION, c, contentLength: 128 * 1024 });

    expect(state).toEqual({ pulled: 3, cancelled: true });
    expect(result.ok).toBe(false);
    if (result.ok) throw new Error('expected the size gate to reject the request');
    expect(result.response.status).toBe(400);
    expect(await result.response.json()).toMatchObject({
      error: 'Content-Length mismatch',
      declared_bytes: 128 * 1024,
      actual_bytes: 3 * 64 * 1024,
    });
  });

  test('a normal WAV that arrives in chunks is handed on byte for byte', async () => {
    const audio = pcm16Wav(3);
    new Uint8Array(audio).fill(7, 44);
    const bytes = new Uint8Array(audio);
    const stream = new ReadableStream<Uint8Array>({
      start(controller) {
        for (let at = 0; at < bytes.length; at += 10_000) controller.enqueue(bytes.slice(at, at + 10_000));
        controller.close();
      },
    });

    const result = await prepareTranscriptionAudio({
      ...DICTATION,
      c: { req: { raw: { body: stream } } } as unknown as Context,
      contentLength: audio.byteLength,
    });

    if (!result.ok) throw new Error('expected the WAV to pass');
    expect(Buffer.from(result.audioBuffer).equals(Buffer.from(audio))).toBe(true);
  });

  test('a body shorter than declared is not padded', async () => {
    const { c } = chunkedBody(1);

    const result = await prepareTranscriptionAudio({ ...DICTATION, c, contentLength: 128 * 1024 });

    if (!result.ok) throw new Error('expected the adapter to report the audio');
    expect(result.audioBuffer.byteLength).toBe(64 * 1024);
  });
});
