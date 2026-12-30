import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import { computeGeminiTranscribeLiveCost, creditsForCost, usdForCredits } from '../lib/cost-calculator';
import { drainPendingDeductions } from '../middleware/credits';
import type { AuthContext } from '../middleware/auth';
import { captureRejectionLogs, captureStreamingLogs } from './ws-streaming-test-logs';
import {
  FakeClientSocket,
  FakeStreamingTimers,
  FakeUpstreamSocketBase,
  binaryMessage,
  fakeContext,
  textMessage,
} from './ws-streaming-test-support';
import { stubEnv } from '../test-support/env';
import { neverFetch } from '../test-support/fetch-stubs';

type CachedLicense = { isValid: boolean; credits: number; cachedAt: string };

// Same discipline as ws-streaming-deepgram.test.ts: mock ONLY redis, so the real
// auth + credit middleware stays in the test and what is asserted below is the
// actual entitlement chain rather than a stub of it. `mock.module` is banned for
// anything else in this repo (process-wide leak).
let cachedLicenseValue: CachedLicense | null = null;
const blockedIPs = new Set<string>();

mock.module('../lib/redis', () => ({
  redis: {},
  isIPBlocked: async (ip: string) => blockedIPs.has(ip),
  getCachedLicense: async (_licenseKey: string) => cachedLicenseValue,
  cacheLicense: async () => {},
}));

const {
  GEMINI_TRANSCRIBE_VENDOR,
  buildAudioFrame,
  buildAudioStreamEndFrame,
  buildLiveWsUrl,
  buildSetupFrame,
  createGeminiTranscribeStreamingEvents,
  minimumGeminiTranscribeStreamingCredits,
  parseGeminiLiveClose,
  parseGeminiLiveFrame,
  wsStreamingGeminiTranscribePreflight,
} = await import('./ws-streaming-gemini-transcribe');
const { createStreamingEventsFor, routePathFor } = await import('./ws-streaming-shared');
const { endLiveSessions, resetLiveSessionsForTests } = await import('../lib/background-work');

const originalFetch = globalThis.fetch;
const originalWebSocket = globalThis.WebSocket;
let restoreApiKey: () => void;
let restoreAltApiKey: () => void;

const BYTES_PER_SECOND = 16000 * 1 * 2;

// ---------------------------------------------------------------------------
// The wire contract, held to the cross-platform conformance vectors
// ---------------------------------------------------------------------------

interface LiveFrameVectors {
  cases: Array<{
    name: string;
    kind: 'setup' | 'audio' | 'audioStreamEnd';
    language?: string | null;
    vocabulary?: string[];
    pcmBase64?: string;
    expect: Record<string, unknown>;
  }>;
  serverMessages: Array<{
    name: string;
    frame: Record<string, unknown>;
    expect: { kind: string; text?: string };
  }>;
}

// The same file the Rust core and the three native streaming strategies are held
// to. Reading it here rather than restating the shapes is the point: if TRAP 3's
// `setup.input_audio_transcription` position ever moves, every consumer moves
// with it or goes red — including this route.
const vectors: LiveFrameVectors = await Bun.file(
  new URL('../../../shared-conformance/live-frame-vectors.json', import.meta.url),
).json();

describe('live frame vectors (shared-conformance/live-frame-vectors.json)', () => {
  test('the vector file still describes the frames this route builds', () => {
    expect(vectors.cases.length).toBeGreaterThan(0);
    expect(vectors.serverMessages.length).toBeGreaterThan(0);
  });

  for (const vector of vectors.cases.filter((c) => c.kind === 'setup')) {
    test(`setup frame matches vector: ${vector.name}`, () => {
      const built = JSON.parse(buildSetupFrame(
        vector.language ?? undefined,
        (vector.vocabulary ?? []).join(','),
      ));

      expect(built).toEqual(vector.expect);
    });
  }

  for (const vector of vectors.cases.filter((c) => c.kind === 'audio')) {
    test(`audio frame matches vector: ${vector.name}`, () => {
      const pcm = Buffer.from(vector.pcmBase64!, 'base64');
      const arrayBuffer = pcm.buffer.slice(pcm.byteOffset, pcm.byteOffset + pcm.byteLength) as ArrayBuffer;

      expect(JSON.parse(buildAudioFrame(arrayBuffer))).toEqual(vector.expect);
    });
  }

  for (const vector of vectors.cases.filter((c) => c.kind === 'audioStreamEnd')) {
    test(`stop frame matches vector: ${vector.name}`, () => {
      expect(JSON.parse(buildAudioStreamEndFrame())).toEqual(vector.expect);
    });
  }

  for (const vector of vectors.serverMessages) {
    test(`server frame decodes as the vector says: ${vector.name}`, () => {
      const events = parseGeminiLiveFrame(JSON.stringify(vector.frame));

      switch (vector.expect.kind) {
        case 'setupComplete':
          expect(events).toEqual([{ kind: 'ready' }]);
          break;
        case 'partialTranscript':
          expect(events).toEqual([
            { kind: 'transcript', text: vector.expect.text!, isFinal: false, speechFinal: false },
          ]);
          break;
        case 'finalTranscript':
          expect(events).toEqual([
            { kind: 'transcript', text: vector.expect.text!, isFinal: true, speechFinal: true },
          ]);
          break;
        case 'finalTranscriptAndComplete':
          // TWO events, final first. This route's `UpstreamEvent` vocabulary has
          // no combined shape, so the vector's one decode is two events here —
          // and the ORDER is the contract: `handleUpstreamEvent` bills the
          // final's characters before the `complete` arm closes the upstream.
          expect(events).toEqual([
            { kind: 'transcript', text: vector.expect.text!, isFinal: true, speechFinal: true },
            { kind: 'complete' },
          ]);
          break;
        case 'complete':
          expect(events).toEqual([{ kind: 'complete' }]);
          break;
        case 'error':
          expect(events).toEqual([{ kind: 'error', message: vector.expect.text!, terminal: true }]);
          break;
        case 'unhandled':
          expect(events).toEqual([]);
          break;
        default:
          throw new Error(`unhandled vector kind ${vector.expect.kind}`);
      }
    });
  }

  test('the setup frame never carries the pre-recorded config path (TRAP 3)', () => {
    const frame = buildSetupFrame('en-US', 'HyperWhisper');

    expect(frame).not.toContain('generation_config');
    expect(frame).not.toContain('transcription_config');
    expect(JSON.parse(frame).setup.input_audio_transcription).toEqual({
      language_codes: ['en-US'],
      custom_vocabulary: ['HyperWhisper'],
    });
  });

  test('vocabulary is sent in auto-detect mode too, unlike Deepgram keyterms', () => {
    // Nova-3 silently drops `keyterm` outside monolingual mode, so the Deepgram
    // route withholds it. Gemini has no such rule — the vector file's
    // `setup-vocabulary-only` case is language-less and still carries terms.
    const config = JSON.parse(buildSetupFrame('auto', 'Kalamazoo,HyperWhisper')).setup.input_audio_transcription;

    expect(config).toEqual({ custom_vocabulary: ['Kalamazoo', 'HyperWhisper'] });
  });

  test('the URL is the BidiGenerateContent socket with the key as a query param', () => {
    const url = new URL(buildLiveWsUrl('AIza-test-key'));

    expect(url.protocol).toBe('wss:');
    expect(url.host).toBe('generativelanguage.googleapis.com');
    expect(url.pathname).toBe('/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent');
    expect(url.searchParams.get('key')).toBe('AIza-test-key');
  });
});

describe('route naming', () => {
  test('derives /ws/streaming-gemini-transcribe from the catalog sttProvider id', () => {
    // Load-bearing: Phase 5's clients build the path from the selected catalog
    // entry. `gemini` is a DIFFERENT provider (the :generateContent LLMs).
    expect(GEMINI_TRANSCRIBE_VENDOR.id).toBe('gemini-transcribe');
    expect(routePathFor(GEMINI_TRANSCRIBE_VENDOR)).toBe('/ws/streaming-gemini-transcribe');
  });
});

describe('minimumGeminiTranscribeStreamingCredits', () => {
  test('requires 30 seconds of live-model audio before a session opens', () => {
    expect(minimumGeminiTranscribeStreamingCredits())
      .toBe(creditsForCost(computeGeminiTranscribeLiveCost(30)));
    expect(minimumGeminiTranscribeStreamingCredits()).toBe(4.6);
  });

  test('is a higher floor than Deepgram, because the audio costs more', async () => {
    const { minimumStreamingCredits } = await import('./ws-streaming-deepgram');

    expect(minimumGeminiTranscribeStreamingCredits()).toBeGreaterThan(minimumStreamingCredits());
  });
});

describe('preflight', () => {
  function buildApp(): Hono {
    const app = new Hono();
    app.get('/ws/streaming-gemini-transcribe', wsStreamingGeminiTranscribePreflight, (c) =>
      c.json({ credits: c.get('wsAuth').credits, clientIP: c.get('wsClientIP') })
    );
    return app;
  }

  const UPGRADE_HEADERS = { Upgrade: 'websocket', 'Fly-Client-IP': '203.0.113.7' } as const;


  // The preflight's console.log lines, captured per test. Each refused upgrade
  // must leave exactly one `ws_streaming.request_rejected` line, and no line may
  // carry the key.
  const { expectOneRejection } = captureRejectionLogs();

  beforeEach(() => {
    cachedLicenseValue = { isValid: true, credits: 100, cachedAt: 'cached' };
    blockedIPs.clear();
    globalThis.fetch = neverFetch('no license API call was expected here');
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    cachedLicenseValue = null;
    blockedIPs.clear();
  });

  test('rejects a plain HTTP request that is not a WebSocket upgrade', async () => {
    const res = await buildApp().request('/ws/streaming-gemini-transcribe?account_key=key-1234-abcd');

    expect(res.status).toBe(426);
    expect(expectOneRejection('not_websocket', 426).endpoint).toBe('/ws/streaming-gemini-transcribe');
  });

  test('rejects a blocked IP before any license work happens', async () => {
    blockedIPs.add('203.0.113.7');
    cachedLicenseValue = null;

    const res = await buildApp().request('/ws/streaming-gemini-transcribe?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(403);
    expectOneRejection('ip_blocked', 403);
  });

  test('rejects an upgrade that carries no key at all', async () => {
    const res = await buildApp().request('/ws/streaming-gemini-transcribe', { headers: UPGRADE_HEADERS });

    expect(res.status).toBe(401);
    expectOneRejection('missing_account_key', 401);
  });

  test('accepts the legacy license_key alias installed apps still send', async () => {
    const res = await buildApp().request('/ws/streaming-gemini-transcribe?license_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(200);
    expect(await res.json()).toEqual({ credits: 100, clientIP: '203.0.113.7' });
  });

  test('refuses a balance below the Gemini-priced 30 second floor', async () => {
    cachedLicenseValue = {
      isValid: true,
      credits: minimumGeminiTranscribeStreamingCredits() - 0.1,
      cachedAt: 'cached',
    };

    const res = await buildApp().request('/ws/streaming-gemini-transcribe?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(402);
    expect(expectOneRejection('insufficient_credits', 402).minimumCredits).toBe(minimumGeminiTranscribeStreamingCredits());
  });

  test('admits a balance that clears the Gemini floor but not one that only clears Deepgram\'s', async () => {
    const { minimumStreamingCredits } = await import('./ws-streaming-deepgram');
    cachedLicenseValue = { isValid: true, credits: minimumStreamingCredits(), cachedAt: 'cached' };

    const belowGemini = await buildApp().request('/ws/streaming-gemini-transcribe?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });
    expect(belowGemini.status).toBe(402);

    cachedLicenseValue = { isValid: true, credits: minimumGeminiTranscribeStreamingCredits(), cachedAt: 'cached' };
    const atFloor = await buildApp().request('/ws/streaming-gemini-transcribe?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });
    expect(atFloor.status).toBe(200);
  });
});

// ---------------------------------------------------------------------------
// Socket lifecycle
// ---------------------------------------------------------------------------

const upstreamSockets: FakeUpstreamSocket[] = [];

/** `handshake()` is Google accepting the WebSocket handshake (NOT the setup frame). */
class FakeUpstreamSocket extends FakeUpstreamSocketBase {
  constructor(url: string, protocols?: string | string[]) {
    super(url, protocols);
    upstreamSockets.push(this);
  }

  /** Simulate `{"setupComplete":{}}` — the frame that actually opens the stream. */
  setupComplete(): void {
    this.deliver({ setupComplete: {} });
  }

  get jsonFrames(): Array<Record<string, unknown>> {
    return this.sent
      .filter((frame): frame is string => typeof frame === 'string')
      .map((frame) => JSON.parse(frame) as Record<string, unknown>);
  }

  get audioFramesForwarded(): number {
    return this.jsonFrames.filter((frame) => {
      const input = frame.realtime_input as Record<string, unknown> | undefined;
      return input !== undefined && input.audio !== undefined;
    }).length;
  }
}

/** Classify one client→server frame, so a test can assert the WIRE ORDER. */
function frameKind(frame: Record<string, unknown>): string {
  if (frame.setup !== undefined) return 'setup';
  const input = frame.realtime_input as Record<string, unknown> | undefined;
  if (input?.audio !== undefined) return 'audio';
  if (input?.audio_stream_end !== undefined) return 'audioStreamEnd';
  return 'unknown';
}

/**
 * A real WebSocket (WHATWG, and Bun's) discards a message that arrives once
 * `readyState` is no longer OPEN. The base fake delivers regardless, which would
 * hide a session that closed too early: the frame it threw away would still
 * reach the client. The stop-settle tests (#2920) need the real behaviour.
 */
class ClosingDiscardsUpstreamSocket extends FakeUpstreamSocket {
  override deliver(payload: unknown): void {
    if (this.readyState !== FakeUpstreamSocketBase.OPEN) return;
    super.deliver(payload);
  }
}

/** The single settle timer still armed on `clock` (the post-stop wait, #2920). */
function liveSettleTimer(clock: FakeStreamingTimers): { ms: number; fire: () => void } {
  const live = clock.timeouts.filter((timer) => !timer.cleared);
  if (live.length !== 1) throw new Error(`expected exactly one live timeout, got ${live.length}`);
  const timer = live[0]!;
  return { ms: timer.ms, fire: () => { timer.cleared = true; timer.fn(); } };
}

function finalsOf(client: FakeClientSocket): unknown[] {
  return client.messagesOfType('transcript')
    .filter((message) => message.is_final === true)
    .map((message) => message.text);
}

function audioFrame(seconds: number): ArrayBuffer {
  return new ArrayBuffer(Math.round(seconds * BYTES_PER_SECOND));
}

interface Harness {
  events: ReturnType<typeof createGeminiTranscribeStreamingEvents>;
  client: FakeClientSocket;
  upstream: FakeUpstreamSocket;
  endSession(): Promise<number>;
}

/** Open a session and (unless told otherwise) complete the setup handshake. */
function openSession(
  options: { credits?: number; query?: string; skipSetup?: boolean; timers?: FakeStreamingTimers } = {},
): Harness {
  const auth: AuthContext = {
    identifier: 'key-1234-abcd',
    licenseKey: 'key-1234-abcd',
    credits: options.credits ?? 1000,
  };
  const url = `https://transcribe.example/ws/streaming-gemini-transcribe?account_key=key-1234-abcd${options.query ?? ''}`;
  const events = options.timers
    ? createStreamingEventsFor(GEMINI_TRANSCRIBE_VENDOR, fakeContext(auth, url), options.timers.timers)
    : createGeminiTranscribeStreamingEvents(fakeContext(auth, url));
  const client = new FakeClientSocket();

  events.onOpen(new Event('open'), client);
  const upstream = upstreamSockets[upstreamSockets.length - 1];
  if (!upstream) throw new Error('no upstream socket was constructed');
  upstream.handshake();
  if (!options.skipSetup) upstream.setupComplete();

  return {
    events,
    client,
    upstream,
    async endSession() {
      await events.onClose();
      return drainPendingDeductions(2000);
    },
  };
}

interface LicenseCharge {
  license_key: string;
  amount: number;
  metadata: Record<string, unknown>;
}

const licenseCharges: LicenseCharge[] = [];

describe('gemini live socket lifecycle', () => {
  beforeEach(() => {
    licenseCharges.length = 0;
    upstreamSockets.length = 0;
    restoreApiKey = stubEnv('GEMINI_API_KEY', 'test-gemini-key');
    restoreAltApiKey = stubEnv('GOOGLE_GEMINI_API_KEY', undefined);
    globalThis.WebSocket = FakeUpstreamSocket as unknown as typeof WebSocket;
    globalThis.fetch = mock(async (input: string | URL | Request, init?: RequestInit) => {
      const target = typeof input === 'string' ? input : input.toString();
      if (target.includes('/api/license/credits')) {
        licenseCharges.push(JSON.parse(String(init?.body)) as LicenseCharge);
        return new Response(JSON.stringify({ credits_remaining: 10 }), { status: 200 });
      }
      throw new Error(`unexpected fetch to ${target}`);
    }) as unknown as typeof fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    globalThis.WebSocket = originalWebSocket;
    restoreApiKey();
    restoreAltApiKey();
  });

  test('closes the session when no Gemini key is configured, without dialling upstream', () => {
    delete process.env.GEMINI_API_KEY;
    const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
    const events = createGeminiTranscribeStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
    const client = new FakeClientSocket();

    events.onOpen(new Event('open'), client);

    expect(upstreamSockets).toHaveLength(0);
    expect(client.messages()).toEqual([{ type: 'error', message: 'Gemini API key not configured' }]);
    expect(client.closes).toEqual([{ code: 1011, reason: 'Configuration error' }]);
  });

  test('falls back to GOOGLE_GEMINI_API_KEY, the same pair the HTTP adapter reads', () => {
    delete process.env.GEMINI_API_KEY;
    process.env.GOOGLE_GEMINI_API_KEY = 'alt-key';

    const { upstream } = openSession();

    expect(new URL(upstream.url).searchParams.get('key')).toBe('alt-key');
  });

  test('dials the live socket with no subprotocol and sends the setup frame on open', () => {
    const { upstream } = openSession({ query: '&language=en-US&vocabulary=HyperWhisper', skipSetup: true });

    expect(upstream.protocols).toBeUndefined();
    expect(upstream.jsonFrames).toEqual([
      {
        setup: {
          model: 'models/gemini-3.5-transcribe-live',
          input_audio_transcription: {
            language_codes: ['en-US'],
            custom_vocabulary: ['HyperWhisper'],
          },
        },
      },
    ]);
  });

  test('withholds ready until setupComplete, not merely until the socket opens', () => {
    const harness = openSession({ skipSetup: true });
    expect(harness.client.messagesOfType('ready')).toHaveLength(0);

    harness.upstream.setupComplete();

    const ready = harness.client.messagesOfType('ready');
    expect(ready).toHaveLength(1);
    expect(typeof ready[0]!.sessionId).toBe('string');
  });

  test('tears down the upstream socket when the client left during the handshake', () => {
    const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
    const events = createGeminiTranscribeStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
    const client = new FakeClientSocket();

    events.onOpen(new Event('open'), client);
    client.readyState = 3;
    upstreamSockets[0]!.handshake();

    expect(upstreamSockets[0]!.jsonFrames).toHaveLength(0);
    expect(upstreamSockets[0]!.closes).toEqual([{ code: 1000, reason: 'Client disconnected' }]);
  });

  describe('audio framing', () => {
    test('wraps raw PCM as base64 realtime_input rather than relaying binary', async () => {
      const harness = openSession();
      const pcm = new Uint8Array([1, 2, 3, 4]).buffer;

      harness.events.onMessage(binaryMessage(pcm));

      const audio = harness.upstream.jsonFrames.at(-1)!.realtime_input as { audio: Record<string, string> };
      expect(audio.audio.mime_type).toBe('audio/pcm;rate=16000');
      expect(Buffer.from(audio.audio.data, 'base64')).toEqual(Buffer.from([1, 2, 3, 4]));
      expect(harness.upstream.sent.some((frame) => frame instanceof ArrayBuffer)).toBe(false);
      await harness.endSession();
    });

    test('buffers audio that beats setupComplete and flushes it in order', async () => {
      const harness = openSession({ skipSetup: true });

      harness.events.onMessage(binaryMessage(audioFrame(1)));
      harness.events.onMessage(binaryMessage(audioFrame(2)));
      expect(harness.upstream.audioFramesForwarded).toBe(0);

      harness.upstream.setupComplete();

      expect(harness.upstream.audioFramesForwarded).toBe(2);
      await harness.endSession();
      // Buffered audio is real audio: it bills once it reaches Google.
      expect(harness.client.messagesOfType('session_complete')[0]!.duration_seconds).toBe(3);
    });

    test('drops pre-setup audio past the buffer cap instead of growing without bound', async () => {
      const harness = openSession({ skipSetup: true });

      harness.events.onMessage(binaryMessage(new ArrayBuffer(1024 * 1024)));
      harness.events.onMessage(binaryMessage(audioFrame(1)));

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service busy, audio dropped' },
      ]);
      harness.upstream.setupComplete();
      expect(harness.upstream.audioFramesForwarded).toBe(1);
      await harness.endSession();
    });

    test('measures backpressure against the base64-inflated buffer, not the raw one', async () => {
      const harness = openSession();

      // 1.2 MB buffered is congested for Deepgram's raw threshold but is only
      // ~900 KB of audio here, so this chunk must still go out.
      harness.upstream.bufferedAmount = 1.2 * 1024 * 1024;
      harness.events.onMessage(binaryMessage(audioFrame(1)));
      expect(harness.upstream.audioFramesForwarded).toBe(1);

      harness.upstream.bufferedAmount = 2 * 1024 * 1024;
      harness.events.onMessage(binaryMessage(audioFrame(1)));
      expect(harness.upstream.audioFramesForwarded).toBe(1);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service busy, audio dropped' },
      ]);
      await harness.endSession();
    });

    test('still enforces the shared per-frame and per-session caps', async () => {
      const harness = openSession({ credits: 1_000_000 });

      harness.events.onMessage(binaryMessage(new ArrayBuffer(1024 * 1024 + 1)));
      expect(harness.upstream.audioFramesForwarded).toBe(0);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Audio chunk too large' },
      ]);

      const twoMegabytes = new ArrayBuffer(2 * 1024 * 1024);
      for (let frame = 0; frame < 50; frame += 1) {
        harness.events.onMessage(binaryMessage(twoMegabytes));
      }

      expect(harness.upstream.audioFramesForwarded).toBe(0);
      expect(harness.client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await harness.endSession();
    });
  });

  describe('transcript relay', () => {
    test('relays an interim as a non-final replacement preview', async () => {
      const harness = openSession();

      harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'Hello, this is a' } } });

      expect(harness.client.messagesOfType('transcript')).toEqual([
        { type: 'transcript', text: 'Hello, this is a', is_final: false, speech_final: false },
      ]);
      await harness.endSession();
    });

    test('relays a turn transcription as a final delta', async () => {
      const harness = openSession();

      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'Hello, this is a test.' } } });

      expect(harness.client.messagesOfType('transcript')).toEqual([
        { type: 'transcript', text: 'Hello, this is a test.', is_final: true, speech_final: true },
      ]);
      await harness.endSession();
    });

    test('passes each turn through untouched — the finals are already per-turn deltas', async () => {
      // Verified live over a two-utterance session: the interim restarts at the
      // turn boundary and the second final holds only the second turn's words.
      // Prefix-diffing here would truncate, and re-sending the whole session on
      // every final would duplicate. Straight relay is the correct mapping.
      const harness = openSession();

      harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'Hello.' } } });
      harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'Hello, this is a test' } } });
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'Hello, this is a test.' } } });
      harness.upstream.deliver({ serverContent: { generationComplete: true } });
      harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'Let us' } } });
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'Let us meet on Wednesday.' } } });

      expect(harness.client.messagesOfType('transcript')).toEqual([
        { type: 'transcript', text: 'Hello.', is_final: false, speech_final: false },
        { type: 'transcript', text: 'Hello, this is a test', is_final: false, speech_final: false },
        { type: 'transcript', text: 'Hello, this is a test.', is_final: true, speech_final: true },
        { type: 'transcript', text: 'Let us', is_final: false, speech_final: false },
        { type: 'transcript', text: 'Let us meet on Wednesday.', is_final: true, speech_final: true },
      ]);
      await harness.endSession();
    });

    test('one frame carrying BOTH transcriptions commits the final, not the preview', async () => {
      // Final-first, matching `GeminiLiveProtocol` on Windows, the macOS
      // strategy and the Rust core. Reading the interim first meant a turn that
      // closed in a single frame was only ever previewed: the interim restarts
      // at the next turn boundary, so those words were never committed and the
      // user lost them.
      const both = {
        serverContent: {
          interimInputTranscription: { text: 'Hello, this is a' },
          inputTranscription: { text: 'Hello, this is a test.' },
        },
      };

      expect(parseGeminiLiveFrame(JSON.stringify(both))).toEqual([
        { kind: 'transcript', text: 'Hello, this is a test.', isFinal: true, speechFinal: true },
      ]);

      const harness = openSession();
      harness.upstream.deliver(both);

      expect(harness.client.messagesOfType('transcript')).toEqual([
        { type: 'transcript', text: 'Hello, this is a test.', is_final: true, speech_final: true },
      ]);
      await harness.endSession();
      // Committed text bills; a preview would have left transcriptChars at 0.
      expect(licenseCharges[0]!.metadata.transcription_cost_usd)
        .toBe(computeGeminiTranscribeLiveCost(0, 'Hello, this is a test.'.length));
    });

    test('a mid-session generationComplete is a turn boundary, not the end of the session', async () => {
      const harness = openSession();

      harness.upstream.deliver({ serverContent: { generationComplete: true } });

      expect(harness.upstream.closes).toHaveLength(0);
      expect(harness.client.closes).toHaveLength(0);
      await harness.endSession();
    });

    test('ignores keep-alives, usage frames and malformed JSON without failing the session', async () => {
      const harness = openSession();

      harness.upstream.deliver({ serverContent: {} });
      harness.upstream.deliver({ usageMetadata: { totalTokenCount: 3 } });
      harness.upstream.deliver('not json at all');

      expect(harness.client.messagesOfType('transcript')).toHaveLength(0);
      expect(harness.client.messagesOfType('error')).toHaveLength(0);
      expect(harness.client.closes).toHaveLength(0);
      await harness.endSession();
    });
  });

  describe('stop sequence', () => {
    test('sends audio_stream_end rather than closing, then closes once generationComplete settles', async () => {
      const clock = new FakeStreamingTimers();
      const harness = openSession({ timers: clock });
      harness.events.onMessage(binaryMessage(audioFrame(4)));

      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));

      expect(harness.upstream.jsonFrames.at(-1)).toEqual({ realtime_input: { audio_stream_end: true } });
      expect(harness.upstream.closes).toHaveLength(0);

      // The trailing final still arrives — this is the whole reason the socket
      // is not closed outright on stop.
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'trailing words' } } });
      harness.upstream.deliver({ serverContent: { generationComplete: true } });

      expect(harness.client.messagesOfType('transcript').at(-1)).toEqual({
        type: 'transcript', text: 'trailing words', is_final: true, speech_final: true,
      });
      // Not on the spot: the completion could be an earlier turn's (#2920).
      expect(harness.upstream.closes).toHaveLength(0);
      liveSettleTimer(clock).fire();
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
      await harness.endSession();
    });

    test('an earlier turn\'s completion that lands after stop does not close before the stop\'s own final (#2920)', async () => {
      // The user says sentence A, pauses briefly, says sentence B and releases
      // the key. Turn A's closing frame (final + turnComplete) is still in flight
      // as audio_stream_end goes out, and closing on it discarded the answer to
      // the stop — sentence B — because a closed socket drops what arrives next.
      globalThis.WebSocket = ClosingDiscardsUpstreamSocket as unknown as typeof WebSocket;
      const clock = new FakeStreamingTimers();
      const harness = openSession({ timers: clock });
      harness.events.onMessage(binaryMessage(new ArrayBuffer(64_000)));
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));

      // Turn A's closing frame, already in flight.
      clock.nowMs += 40;
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'First sentence.' }, turnComplete: true } });
      // The answer to audio_stream_end: turn B's final, ~0.5 s after the stop.
      clock.nowMs += 460;
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: ' Second sentence.' }, generationComplete: true } });

      expect(finalsOf(harness.client)).toEqual(['First sentence.', ' Second sentence.']);
      liveSettleTimer(clock).fire();
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
      await harness.endSession();
      // Both sentences are billed, not only the first.
      expect(licenseCharges[0]!.metadata.transcription_cost_usd)
        .toBe(computeGeminiTranscribeLiveCost(2, 'First sentence. Second sentence.'.length));
    });

    test('an in-flight completion holds the session for a stop answer that is slow to come (#2920)', async () => {
      // Codex review, round 1: the earlier turn's completion lands 40 ms after
      // the stop and Google's answer takes 900 ms. A fixed 800 ms floor closed
      // at 800 ms and threw the answer away.
      globalThis.WebSocket = ClosingDiscardsUpstreamSocket as unknown as typeof WebSocket;
      const clock = new FakeStreamingTimers();
      const harness = openSession({ timers: clock });
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));

      clock.nowMs += 40;
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'First sentence.' }, turnComplete: true } });
      // Inside the in-flight window: held to 2.5 s after the stop, not 300 ms.
      expect(liveSettleTimer(clock).ms).toBe(2_460);

      clock.nowMs += 860;
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: ' Second sentence.' }, generationComplete: true } });

      expect(finalsOf(harness.client)).toEqual(['First sentence.', ' Second sentence.']);
      // That one is the answer: only the quiet window is left.
      expect(liveSettleTimer(clock).ms).toBe(300);
      liveSettleTimer(clock).fire();
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
      await harness.endSession();
    });

    test('the usual stop answer, ~0.5 s after the stop, closes after the quiet window alone', async () => {
      const clock = new FakeStreamingTimers();
      const harness = openSession({ timers: clock });
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));

      clock.nowMs += 500;
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'Hello world.' }, generationComplete: true } });

      // ~0.8 s after the stop, not the 2.5 s in-flight hold or the 5 s grace.
      expect(liveSettleTimer(clock).ms).toBe(300);
      await harness.endSession();
    });

    test('a single-turn stop still ends the session promptly, nowhere near the 5 s backstop', async () => {
      // Real timers, so this is the wall-clock latency the user sees. Before the
      // final-and-complete fix this waited the whole 5 s STOP_GRACE_MS.
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(1)));
      const stoppedAt = performance.now();
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));
      // Google answers audio_stream_end ~0.5 s later (verified live).
      await Bun.sleep(500);
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'Hello world.' }, generationComplete: true } });

      while (harness.upstream.closes.length === 0 && performance.now() - stoppedAt < 5_000) {
        await Bun.sleep(25);
      }

      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
      expect(performance.now() - stoppedAt).toBeLessThan(1_500);
      await harness.endSession();
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
    }, 10_000);

    test('a mid-dictation completion with no stop arms nothing and closes nothing', async () => {
      const clock = new FakeStreamingTimers();
      const harness = openSession({ timers: clock });

      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'First sentence.' }, turnComplete: true } });
      harness.upstream.deliver({ serverContent: { generationComplete: true } });
      harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'Second' } } });

      expect(clock.timeouts).toHaveLength(0);
      expect(harness.upstream.closes).toHaveLength(0);
      expect(harness.client.closes).toHaveLength(0);
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(0);
      await harness.endSession();
    });

    test('closes anyway when the grace period expires with no trailing final', async () => {
      const harness = openSession();

      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));
      expect(harness.upstream.closes).toHaveLength(0);

      // Verified live: Google leaves the socket open indefinitely after
      // audio_stream_end, so without this backstop the session never settles.
      await Bun.sleep(5_050);

      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Client requested stop' }]);
      await harness.endSession();
    }, 10_000);

    test('pings the client every 30 s only while its socket is open (#801)', async () => {
      const clock = new FakeStreamingTimers();
      const harness = openSession({ timers: clock });
      expect(clock.intervals.map((timer) => timer.ms)).toEqual([30_000]);
      const before = harness.client.sent.length;

      clock.tickInterval();
      expect(harness.client.sent.slice(before)).toEqual(['{"type":"ping"}']);
      harness.client.readyState = 2;
      clock.tickInterval();
      expect(harness.client.messagesOfType('ping')).toHaveLength(1);
      expect(harness.upstream.jsonFrames).toHaveLength(1); // the ping never goes upstream

      harness.client.readyState = 1;
      await harness.endSession();
      expect(clock.intervals[0]!.cleared).toBe(true);
    });

    test('ignores a pong and any non-JSON text frame', async () => {
      const harness = openSession();

      harness.events.onMessage(textMessage(JSON.stringify({ type: 'pong' })));
      harness.events.onMessage(textMessage('hello'));

      expect(harness.upstream.jsonFrames).toHaveLength(1); // the setup frame only
      expect(harness.upstream.closes).toHaveLength(0);
      await harness.endSession();
    });

    test('a stop that beats setupComplete is held back until the queued audio has gone', async () => {
      // Any push-to-talk shorter than Google's handshake lands here. Sending
      // audio_stream_end straight away put it AHEAD of the audio it terminates
      // (setup → END → audio → audio): Google transcribed nothing, the user got
      // an empty result, and the forwarded seconds were still charged.
      const clock = new FakeStreamingTimers();
      const harness = openSession({ skipSetup: true, timers: clock });

      harness.events.onMessage(binaryMessage(audioFrame(4)));
      harness.events.onMessage(binaryMessage(audioFrame(4)));
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));

      // Nothing may overtake the handshake.
      expect(harness.upstream.jsonFrames.map(frameKind)).toEqual(['setup']);

      harness.upstream.setupComplete();

      expect(harness.upstream.jsonFrames.map(frameKind))
        .toEqual(['setup', 'audio', 'audio', 'audioStreamEnd']);

      // And the session behaves like any other stop from here: the trailing
      // final still arrives inside the grace window and is committed.
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'eight seconds of words' } } });
      harness.upstream.deliver({ serverContent: { generationComplete: true } });

      expect(harness.client.messagesOfType('transcript').at(-1)).toEqual({
        type: 'transcript', text: 'eight seconds of words', is_final: true, speech_final: true,
      });
      liveSettleTimer(clock).fire();
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
      await harness.endSession();
      expect(harness.client.messagesOfType('session_complete')[0]!.duration_seconds).toBe(8);
    });

    test('a deferred stop still settles the session when setupComplete never arrives', async () => {
      const harness = openSession({ skipSetup: true });

      harness.events.onMessage(binaryMessage(audioFrame(1)));
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));
      expect(harness.upstream.closes).toHaveLength(0);

      // Deferring must not become a hang: the grace backstop is armed by the
      // stop itself, not by the frames it is still waiting to send.
      await Bun.sleep(5_050);

      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Client requested stop' }]);
      expect(harness.upstream.jsonFrames.map(frameKind)).toEqual(['setup']);
      await harness.endSession();
    }, 10_000);
  });

  // #2637: a time limit ends the session like a client stop does.
  test('the idle limit sends audio_stream_end and still delivers the trailing final', async () => {
    globalThis.WebSocket = ClosingDiscardsUpstreamSocket as unknown as typeof WebSocket;
    const clock = new FakeStreamingTimers();
    const harness = openSession({ timers: clock });
    harness.events.onMessage(binaryMessage(audioFrame(1)));

    for (let ping = 0; ping < 4; ping += 1) {
      clock.nowMs += 30_000;
      clock.tickInterval();
    }
    expect(harness.upstream.jsonFrames.map(frameKind)).toEqual(['setup', 'audio', 'audioStreamEnd']);
    expect(harness.upstream.closes).toHaveLength(0);
    harness.events.onMessage(binaryMessage(audioFrame(1)));
    expect(harness.upstream.audioFramesForwarded).toBe(1);

    harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'trailing words' }, generationComplete: true } });
    liveSettleTimer(clock).fire();
    harness.upstream.emit('close', { code: 1000 });
    await harness.endSession();

    expect(finalsOf(harness.client)).toEqual(['trailing words']);
    expect(harness.client.messagesOfType('error')).toEqual([]);
    expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
    expect(harness.client.closes).toEqual([{ code: 4002, reason: 'No audio received' }]);
    expect(licenseCharges).toHaveLength(1);
  });

  describe('upstream faults', () => {
    test('maps a 1007 close on a bad key to a terminal error the client will not retry', async () => {
      const harness = openSession({ skipSetup: true });

      harness.upstream.emit('close', { code: 1007, reason: 'API key not valid. Please pass a valid API key.' });
      await drainPendingDeductions(2000);

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service rejected the credentials: API key not valid' },
      ]);
      // 1011 is in .NET's IsTerminalCloseCode set, and the message carries the
      // `api key not valid` marker macOS's StreamingProviderErrorPolicy reads.
      expect(harness.client.closes).toEqual([{ code: 1011, reason: 'Upstream error' }]);
    });

    test('maps a 1007 close on a bad setup frame to a terminal error, without echoing the reason', async () => {
      const harness = openSession({ skipSetup: true });

      harness.upstream.emit('close', {
        code: 1007,
        reason: 'Invalid JSON payload received. Unknown name "transcription_config" at \'setup.generation_config\'',
      });
      await drainPendingDeductions(2000);

      const errors = harness.client.messagesOfType('error');
      expect(errors).toEqual([
        { type: 'error', message: 'Transcription service rejected the session setup' },
      ]);
      expect(JSON.stringify(errors)).not.toContain('generation_config');
      expect(harness.client.closes).toEqual([{ code: 1011, reason: 'Upstream error' }]);
    });

    // #1191: the 0.1-credit minimum applies ONLY to a session that reached the
    // vendor (Ray, 2026-10-07). "Reached" = the upstream handshake was accepted.
    test('a refused handshake bills 0 credits and tells the client credits_used 0 (#1191)', async () => {
      const account = 'key-1234-abcd';
      const auth: AuthContext = { identifier: account, licenseKey: account, credits: 100 };
      const events = createGeminiTranscribeStreamingEvents(
        fakeContext(auth, `https://transcribe.example/ws/streaming-gemini-transcribe?account_key=${auth.licenseKey}`),
      );
      const client = new FakeClientSocket();
      events.onOpen(new Event('open'), client);
      const upstream = upstreamSockets[upstreamSockets.length - 1]!;

      // Google answers the upgrade with a 400: Bun fires error, then close, and never open.
      const { entries } = captureStreamingLogs(() => {
        upstream.emit('error', {});
        upstream.emit('close', { code: 1006, reason: '' });
      });
      await events.onClose();
      expect(await drainPendingDeductions(2000)).toBe(0);

      expect(client.messagesOfType('session_complete')).toEqual([
        { type: 'session_complete', duration_seconds: 0, credits_used: 0 },
      ]);
      expect(licenseCharges).toEqual([]);
      const sessionEnds = entries.filter((entry) => entry.event === 'ws_streaming.session_end');
      expect(sessionEnds).toHaveLength(1);
      expect(sessionEnds[0]!.details).toMatchObject({ creditsUsed: 0, upstreamReached: false });
    });

    /** A session whose upstream socket was dialled but never opened. */
    function openUnhandshakedSession(): { client: FakeClientSocket; upstream: FakeUpstreamSocket } {
      const account = 'key-1234-abcd';
      const auth: AuthContext = { identifier: account, licenseKey: account, credits: 100 };
      const events = createGeminiTranscribeStreamingEvents(
        fakeContext(auth, `https://transcribe.example/ws/streaming-gemini-transcribe?account_key=${auth.licenseKey}`),
      );
      const client = new FakeClientSocket();
      events.onOpen(new Event('open'), client);
      return { client, upstream: upstreamSockets[upstreamSockets.length - 1]! };
    }

    // #1410: the client was told twice (the socket `error` listener, then the
    // close mapping) and then closed 1000, which reads as a clean end.
    test('a refused upgrade sends exactly one error frame and closes the client 1011 (#1410)', async () => {
      const { client, upstream } = openUnhandshakedSession();

      // What Bun fires when Google answers the upgrade with an HTTP 400 or 503.
      upstream.emit('error', {});
      upstream.emit('close', { code: 1002, reason: 'Expected 101 status code' });
      await drainPendingDeductions(2000);

      expect(client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      expect(client.messages().map((message) => message.type)).toEqual(['error', 'session_complete']);
      expect(client.closes).toEqual([{ code: 1011, reason: 'Upstream error' }]);
      expect(licenseCharges).toEqual([]);
    });

    test('a handshake error whose close maps to no error still tells the client once', async () => {
      const { client, upstream } = openUnhandshakedSession();

      upstream.emit('error', {});
      expect(client.messagesOfType('error')).toHaveLength(0);
      upstream.emit('close', { code: 1005, reason: '' });
      await drainPendingDeductions(2000);

      expect(client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      expect(client.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
    });

    test('a handshake error followed by a transient close is reported once and stays transient', async () => {
      const { client, upstream } = openUnhandshakedSession();

      upstream.emit('error', {});
      upstream.emit('close', { code: 1006, reason: '' });
      await drainPendingDeductions(2000);

      expect(client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      expect(client.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
    });

    test('no Gemini key: the session deducts 0 credits (#1191)', async () => {
      delete process.env.GEMINI_API_KEY;
      const account = 'key-1234-abcd';
      const auth: AuthContext = { identifier: account, licenseKey: account, credits: 100 };
      const events = createGeminiTranscribeStreamingEvents(
        fakeContext(auth, `https://transcribe.example/ws/streaming-gemini-transcribe?account_key=${auth.licenseKey}`),
      );
      const client = new FakeClientSocket();

      events.onOpen(new Event('open'), client);
      await events.onClose();

      expect(await drainPendingDeductions(2000)).toBe(0);
      expect(licenseCharges).toEqual([]);
    });

    test('a session that DID reach Google still pays the 0.1 minimum with 0 audio (#1191)', async () => {
      // Handshake accepted, setup never completed: the vendor was reached.
      const harness = openSession({ skipSetup: true });

      expect(await harness.endSession()).toBe(1);

      expect(harness.client.messagesOfType('session_complete')).toEqual([
        { type: 'session_complete', duration_seconds: 0, credits_used: 0.1 },
      ]);
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.amount).toBe(0.1);
    });

    test('a clean close is not an error', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(5)));

      harness.upstream.emit('close', { code: 1000, reason: '' });
      await drainPendingDeductions(2000);

      expect(harness.client.messagesOfType('error')).toHaveLength(0);
      expect(harness.client.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
    });

    test('an unexpected close code stays transient so the client may reconnect', () => {
      expect(parseGeminiLiveClose(1006, '')).toEqual([
        { kind: 'error', message: 'Transcription service error', terminal: false },
      ]);
    });

    test('a 1002 close (a refused upgrade, any HTTP status) is terminal (#1410)', () => {
      expect(parseGeminiLiveClose(1002, 'Expected 101 status code')).toEqual([
        { kind: 'error', message: 'Transcription service error', terminal: true },
      ]);
    });

    test('reports an upstream socket error to the client', async () => {
      const harness = openSession();

      harness.upstream.emit('error', {});

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      await harness.endSession();
    });

    test('logs upstream_socket_error without the error text, which quotes the keyed upstream URL', async () => {
      // Bun's ErrorEvent message on a failed handshake quotes the full URL, and
      // the Gemini URL carries `?key=`, so logging the message leaks the key.
      const key = 'FAKEKEY123';
      process.env.GEMINI_API_KEY = key;
      const harness = openSession();
      expect(harness.upstream.url).toContain(`key=${key}`);
      const message = `WebSocket connection to '${harness.upstream.url}' failed: Expected 101 status code`;

      const { entries, serialised } = captureStreamingLogs(() => harness.upstream.emit('error', {
        type: 'error',
        message,
        error: new Error(message),
      }));

      const line = entries.find((entry) => entry.event === 'ws_streaming.upstream_socket_error');
      expect(line).toBeDefined();
      expect(line!.details).toMatchObject({ provider: 'gemini-transcribe', eventType: 'error', errorName: 'Error' });
      expect(serialised.length).toBeGreaterThan(0);
      for (const text of serialised) {
        expect(text).not.toContain(key);
        expect(text).not.toContain('Expected 101');
      }
      await harness.endSession();
    });
  });

  describe('billing', () => {
    test('charges the live model rate for the audio forwarded, with the transcript length', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(20)));
      harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'a'.repeat(40) } } });

      const pending = await harness.endSession();
      const expected = computeGeminiTranscribeLiveCost(20, 40);

      expect(pending).toBe(1);
      expect(harness.client.messagesOfType('session_complete')).toEqual([
        { type: 'session_complete', duration_seconds: 20, credits_used: creditsForCost(expected) },
      ]);
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(expected));
      expect(licenseCharges[0]!.metadata).toMatchObject({
        audio_duration_seconds: 20,
        endpoint: '/ws/streaming-gemini-transcribe',
        stt_provider: 'gemini-3.5-transcribe-live',
        language: 'auto',
      });
    });

    test('interim text never reaches the bill — only committed finals do', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(10)));
      harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'x'.repeat(4000) } } });

      await harness.endSession();

      // A 4,000-character preview must not bill as 1,000 output tokens. With no
      // final committed the output half of the bill is zero and the session
      // pays for the audio it forwarded.
      const audioOnly = 10 * 25 * (3.50 / 1e6);
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(computeGeminiTranscribeLiveCost(10, 0)));
      expect(licenseCharges[0]!.metadata.transcription_cost_usd as number).toBeCloseTo(audioOnly, 9);
    });

    test('a session that commits nothing is never billed more than one that commits a word', async () => {
      // Regression guard on the metered charge, end to end through the route.
      // The credit cutoff and the end-of-session deduction both price the
      // session through `costForSeconds`, and that curve must not fall as the
      // transcript grows: a stuck push-to-talk (20 s of silence, no final) used
      // to be billed the ~150 wpm output estimate — MORE than the same 20 s
      // that actually produced a word.
      async function costOf(finalText: string | null): Promise<number> {
        licenseCharges.length = 0;
        const harness = openSession();
        harness.events.onMessage(binaryMessage(audioFrame(20)));
        harness.upstream.deliver({ serverContent: { interimInputTranscription: { text: 'x'.repeat(250) } } });
        if (finalText !== null) {
          harness.upstream.deliver({ serverContent: { inputTranscription: { text: finalText } } });
        }
        await harness.endSession();
        return licenseCharges[0]!.metadata.transcription_cost_usd as number;
      }

      const silent = await costOf(null);
      const oneWord = await costOf('word');
      const talkative = await costOf('y'.repeat(600));

      expect(silent).toBeLessThanOrEqual(oneWord);
      expect(oneWord).toBeLessThanOrEqual(talkative);
      // ...and silence is exactly the audio it forwarded, nothing more.
      expect(silent).toBeCloseTo(20 * 25 * (3.50 / 1e6), 9);
    });

    test('a fast talker cannot bill past the balance the cutoff was measured against', async () => {
      // ~250 wpm is 30 characters of committed transcript per second — well past
      // the 12.5 chars/sec a duration-only estimate assumes. The cutoff used to
      // price on duration alone, let the session run to 30 s, and then deduct
      // the real (much larger) figure with nothing clamping it.
      const harness = openSession({ credits: 4.6 });

      for (let second = 0; second < 40 && harness.upstream.closes.length === 0; second += 1) {
        harness.events.onMessage(binaryMessage(audioFrame(1)));
        harness.upstream.deliver({ serverContent: { inputTranscription: { text: 'y'.repeat(30) } } });
      }

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Credit balance exhausted' },
      ]);
      // The words are priced, so the cutoff fires long before the 30 seconds a
      // duration-only cutoff allowed.
      const forwardedSeconds = harness.upstream.audioFramesForwarded;
      expect(forwardedSeconds).toBeLessThan(30);

      await harness.endSession();

      // The remaining lag (the final delivered after the last metered chunk) is
      // clamped: the deduction never exceeds the reservation.
      expect(computeGeminiTranscribeLiveCost(forwardedSeconds, forwardedSeconds * 30))
        .toBeGreaterThan(usdForCredits(4.6));
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.amount).toBeLessThanOrEqual(4.6);
      expect(harness.client.messagesOfType('session_complete')[0]!.credits_used).toBeLessThanOrEqual(4.6);
    });

    test('records the explicit language on the charge', async () => {
      const harness = openSession({ query: '&language=de' });
      harness.events.onMessage(binaryMessage(audioFrame(10)));

      await harness.endSession();

      expect(licenseCharges[0]!.metadata.language).toBe('de');
    });

    test('cuts the session off at the balance seen at auth', async () => {
      // 4.6 credits is the floor; give exactly that and stream past it. This
      // session commits no transcript, so it is priced on audio alone and
      // reaches the balance later than the 30 s reservation assumes (the
      // reservation prices a spoken minute) — the cutoff still fires, and
      // nothing is forwarded after it.
      const harness = openSession({ credits: 4.6 });

      let second = 0;
      for (; second < 120 && harness.upstream.closes.length === 0; second += 1) {
        harness.events.onMessage(binaryMessage(audioFrame(1)));
      }
      expect(second).toBeLessThan(120);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Credit balance exhausted' },
      ]);
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Credits exhausted' }]);

      const forwarded = harness.upstream.audioFramesForwarded;
      harness.events.onMessage(binaryMessage(audioFrame(5)));
      expect(harness.upstream.audioFramesForwarded).toBe(forwarded);
      await harness.endSession();
    });

    test('bills once when the upstream close and the client close both land', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(5)));

      harness.upstream.emit('close', { code: 1000, reason: '' });
      await harness.endSession();
      await harness.events.onError();
      await drainPendingDeductions(2000);

      expect(licenseCharges).toHaveLength(1);
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
    });
  });

  describe('machine shutdown (#1235)', () => {
    // A session opened by an earlier test and never closed is still registered.
    // Settle those first, so each test counts only the sessions it opens.
    // The latch is module state and bun runs every test file in one process.
    afterEach(() => resetLiveSessionsForTests());

    async function settleLeftoverSessions(): Promise<void> {
      await endLiveSessions();
      // Ending latches the machine as shutting down; reopen it for this test.
      resetLiveSessionsForTests();
      await drainPendingDeductions(2000);
      licenseCharges.length = 0;
    }

    test('bills an open session, logs session_end, and closes the client with 1012 without finishing it', async () => {
      await settleLeftoverSessions();
      const harness = openSession();
      for (let second = 0; second < 60; second += 1) {
        harness.events.onMessage(binaryMessage(audioFrame(1)));
      }
      expect(harness.upstream.audioFramesForwarded).toBe(60);

      let ending: Promise<number> = Promise.resolve(-1);
      const { entries, serialised } = captureStreamingLogs(() => {
        ending = endLiveSessions();
      });
      expect(await ending).toBe(1);
      expect(await drainPendingDeductions(2000)).toBe(1);

      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.metadata.audio_duration_seconds).toBe(60);
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(computeGeminiTranscribeLiveCost(60, 0)));
      const sessionEnds = entries.filter((entry) => entry.event === 'ws_streaming.session_end');
      expect(sessionEnds).toHaveLength(1);
      expect(sessionEnds[0]!.details).toMatchObject({ durationSeconds: 60 });
      for (const line of serialised) expect(line).not.toContain('key-1234-abcd');

      // 1012 Service Restart is non-terminal in all three clients, so they
      // reconnect. session_complete would make them finish the dictation.
      expect(harness.client.closes).toEqual([{ code: 1012, reason: 'Service restart' }]);
      expect(harness.client.messagesOfType('session_complete')).toEqual([]);
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Server shutting down' }]);
      // No audio_stream_end: shutdown does not wait for the trailing final.
      expect(harness.upstream.jsonFrames.map(frameKind)).not.toContain('audioStreamEnd');

      // The socket handlers that follow must not post a second charge.
      harness.upstream.emit('close', { code: 1000, reason: '' });
      await harness.events.onClose();
      await drainPendingDeductions(2000);
      expect(licenseCharges).toHaveLength(1);
      expect(harness.client.closes).toHaveLength(1);
      expect(harness.client.messagesOfType('session_complete')).toEqual([]);

      // ...and the session left the set.
      expect(await endLiveSessions()).toBe(0);
    });

    test('a session the client already closed is not ended again at shutdown', async () => {
      await settleLeftoverSessions();
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(5)));
      await harness.endSession();
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);

      expect(await endLiveSessions()).toBe(0);
      await drainPendingDeductions(2000);
      expect(licenseCharges).toHaveLength(1);
    });
  });
});
