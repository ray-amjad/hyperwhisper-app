import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import { computeDeepgramTranscriptionCost, creditsForCost } from '../lib/cost-calculator';
import { drainPendingDeductions } from '../middleware/credits';
import type { AuthContext } from '../middleware/auth';
import { captureRejectionLogs, captureStreamingLogs } from './ws-streaming-test-logs';
import {
  FakeClientSocket,
  FakeUpstreamSocketBase,
  binaryMessage,
  fakeContext,
  textMessage,
} from './ws-streaming-test-support';
import { stubEnv } from '../test-support/env';
import { neverFetch } from '../test-support/fetch-stubs';

type CachedLicense = { isValid: boolean; credits: number; cachedAt: string };

// The streaming entry point reaches redis twice — the IP block list in the
// preflight and the license cache behind validateAuth. Mocking only redis keeps
// the real auth + credit middleware in the test, so what is asserted below is
// the actual entitlement chain, not a stub of it.
let cachedLicenseValue: CachedLicense | null = null;
const blockedIPs = new Set<string>();

mock.module('../lib/redis', () => ({
  // Satisfies the static `import { redis }` reached from other modules in this
  // suite — a redis mock that omits it makes those files fail to load.
  redis: {},
  isIPBlocked: async (ip: string) => blockedIPs.has(ip),
  getCachedLicense: async (_licenseKey: string) => cachedLicenseValue,
  cacheLicense: async () => {},
}));

const {
  createStreamingEvents,
  durationSecondsForLinear16AudioBytes,
  minimumStreamingCredits,
  parseDeepgramLiveClose,
  wsStreamingPreflight,
} = await import('./ws-streaming-deepgram');
const { endLiveSessions, resetLiveSessionsForTests } = await import('../lib/background-work');

const originalFetch = globalThis.fetch;
const originalWebSocket = globalThis.WebSocket;
let restoreApiKey: () => void;

const BYTES_PER_SECOND = 16000 * 1 * 2;

describe('durationSecondsForLinear16AudioBytes', () => {
  test('calculates duration from the mono 16 kHz linear16 audio forwarded to Deepgram', () => {
    const bytesPerSecond = 16000 * 1 * 2;

    expect(durationSecondsForLinear16AudioBytes(bytesPerSecond * 5)).toBe(5);
  });

  test('does not depend on overlapping interim or final transcript result durations', () => {
    const overlappingDeepgramResultDurations = [3, 3, 3, 2, 2];
    const bytesActuallyForwarded = 5 * 16000 * 1 * 2;

    expect(overlappingDeepgramResultDurations.reduce((sum, duration) => sum + duration, 0)).toBe(13);
    expect(durationSecondsForLinear16AudioBytes(bytesActuallyForwarded)).toBe(5);
  });
});

describe('minimumStreamingCredits', () => {
  test('requires the credits for 30 seconds of Nova-3 audio before a session opens', () => {
    expect(minimumStreamingCredits()).toBe(2.8);
    expect(minimumStreamingCredits()).toBe(creditsForCost(computeDeepgramTranscriptionCost(30)));
  });

  test('is a partial-minute floor, not a whole-minute one', () => {
    expect(minimumStreamingCredits()).toBeLessThan(creditsForCost(computeDeepgramTranscriptionCost(60)));
  });
});

describe('wsStreamingPreflight', () => {
  function buildApp(): Hono {
    const app = new Hono();
    app.get('/ws/streaming-deepgram', wsStreamingPreflight, (c) =>
      c.json({
        credits: c.get('wsAuth').credits,
        licenseKey: c.get('wsAuth').licenseKey,
        clientIP: c.get('wsClientIP'),
      })
    );
    return app;
  }

  const UPGRADE_HEADERS = { Upgrade: 'websocket', 'Fly-Client-IP': '203.0.113.7' } as const;


  // The preflight's console.log lines, captured per test. Each refused upgrade
  // must leave exactly one `ws_streaming.request_rejected` line, and no line may
  // carry the key.
  const { lines: loggedLines, expectOneRejection } = captureRejectionLogs();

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
    const res = await buildApp().request('/ws/streaming-deepgram?account_key=key-1234-abcd', {
      headers: { 'Fly-Client-IP': '203.0.113.7' },
    });

    expect(res.status).toBe(426);
    expect(await res.text()).toBe('Expected WebSocket upgrade');
    expect(expectOneRejection('not_websocket', 426).endpoint).toBe('/ws/streaming-deepgram');
  });

  test('rejects a blocked IP before any license work happens', async () => {
    blockedIPs.add('203.0.113.7');
    // A cache miss forces validateAuth to the license API, so `neverFetch`
    // proves the IP gate short-circuits ahead of it.
    cachedLicenseValue = null;

    const res = await buildApp().request('/ws/streaming-deepgram?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(403);
    expect(await res.text()).toBe('Access denied');
    const entry = expectOneRejection('ip_blocked', 403);
    expect(JSON.stringify(entry)).not.toContain('203.0.113.7');
  });

  test('rejects an upgrade that carries no key at all', async () => {
    const res = await buildApp().request('/ws/streaming-deepgram', { headers: UPGRADE_HEADERS });

    expect(res.status).toBe(401);
    expect(await res.text()).toBe('Missing account_key');
    expectOneRejection('missing_account_key', 401);
  });

  // CTF #1a: a live session's charge records `language`. A value outside a
  // language tag's shape never reaches the socket handler (so no vendor socket
  // and no hold); `neverFetch` proves no licence work happened either.
  test('rejects an oversized language with 400 before any key or socket work', async () => {
    cachedLicenseValue = null;
    const res = await buildApp().request(
      `/ws/streaming-deepgram?account_key=key-1234-abcd&language=${'e'.repeat(17_000)}`,
      { headers: UPGRADE_HEADERS },
    );

    expect(res.status).toBe(400);
    expect(await res.text()).toContain('language must be at most 35 bytes');
    const entry = expectOneRejection('invalid_language', 400);
    expect(entry.length).toBe(17_000);
    expect(JSON.stringify(entry)).not.toContain('eeee');
  });

  test.each([
    ['a 36-byte value', 'a'.repeat(36)],
    ['a multi-byte value over 35 bytes', encodeURIComponent('語'.repeat(12))],
    ['a control character', 'en%01'],
  ])('rejects %s with 400 before any key or socket work', async (_label, language) => {
    cachedLicenseValue = null;
    const res = await buildApp().request(
      `/ws/streaming-deepgram?account_key=key-1234-abcd&language=${language}`,
      { headers: UPGRADE_HEADERS },
    );

    expect(res.status).toBe(400);
    expectOneRejection('invalid_language', 400);
  });

  test.each(['en', 'en-US', 'zh-TW', 'auto', 'en US', '中文', 'English (US)', 'e'])('admits language=%s', async (language) => {
    const res = await buildApp().request(
      `/ws/streaming-deepgram?account_key=key-1234-abcd&language=${encodeURIComponent(language)}`,
      { headers: UPGRADE_HEADERS },
    );

    expect(res.status).toBe(200);
  });

  test('accepts the legacy license_key alias that installed apps still send', async () => {
    const res = await buildApp().request('/ws/streaming-deepgram?license_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(200);
    expect(await res.json()).toEqual({
      credits: 100,
      licenseKey: 'key-1234-abcd',
      clientIP: '203.0.113.7',
    });
  });

  test('account_key wins over the legacy license_key when both are sent', async () => {
    const res = await buildApp().request(
      '/ws/streaming-deepgram?account_key=canonical-credential&license_key=legacy-credential',
      { headers: UPGRADE_HEADERS }
    );

    expect(res.status).toBe(200);
    expect((await res.json() as { licenseKey: string }).licenseKey).toBe('canonical-credential');
  });

  test('takes the key from the Authorization header, which wins over the query, and logs only which (#2012)', async () => {
    for (const query of ['', '?account_key=query-credential']) {
      const res = await buildApp().request(`/ws/streaming-deepgram${query}`, {
        headers: { ...UPGRADE_HEADERS, Authorization: 'Bearer key-1234-abcd' },
      });
      expect(res.status).toBe(200);
      expect((await res.json() as { licenseKey: string }).licenseKey).toBe('key-1234-abcd');
    }
    await buildApp().request('/ws/streaming-deepgram?license_key=key-1234-abcd', { headers: UPGRADE_HEADERS });

    const accepted = loggedLines().filter((line) => line.includes('ws_streaming.auth_done'));
    expect(accepted.map((line) => JSON.parse(line).accountKeySource)).toEqual(['header', 'header', 'query']);
    for (const line of loggedLines()) expect(line).not.toContain('key-1234-abcd');
  });

  test('rejects a revoked license without reaching the socket handler', async () => {
    cachedLicenseValue = { isValid: false, credits: 500, cachedAt: 'cached' };

    const res = await buildApp().request('/ws/streaming-deepgram?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(401);
    expect(await res.text()).toBe('Unauthorized');
  });

  test.each<[string, () => Promise<Response>]>([
    ['a site fault', async () => Response.json({ valid: false, reason: 'lookup_failed' }, { status: 500 })],
    ['a network failure', async () => { throw new TypeError('fetch failed'); }],
  ])('refuses an upgrade with a retryable 503 when the key could not be checked: %s', async (_name, site) => {
    cachedLicenseValue = null;
    globalThis.fetch = mock(site) as unknown as typeof fetch;

    const res = await buildApp().request('/ws/streaming-deepgram?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(503);
    expect(res.headers.get('Retry-After')).toBe('10');
    expect((await res.json() as { code: string }).code).toBe('license_check_unavailable');
  });

  test('refuses a balance below the 30 second floor and reports what is required', async () => {
    cachedLicenseValue = { isValid: true, credits: minimumStreamingCredits() - 0.1, cachedAt: 'cached' };

    const res = await buildApp().request('/ws/streaming-deepgram?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(402);
    const body = await res.json() as { error: string; credits_remaining: number; minutes_required: number };
    expect(body.error).toBe('Insufficient credits');
    expect(body.credits_remaining).toBe(2.7);
    // The same 2.8-credit floor is less than one Scribe v2 minute.
    expect(body.minutes_required).toBe(1);
    const entry = expectOneRejection('insufficient_credits', 402);
    // The rounded balance the credit check compared, which the 402 body reports too.
    expect(entry.credits).toBe(2.7);
    expect(entry.minimumCredits).toBe(minimumStreamingCredits());
  });

  test('admits a balance exactly at the floor', async () => {
    cachedLicenseValue = { isValid: true, credits: minimumStreamingCredits(), cachedAt: 'cached' };

    const res = await buildApp().request('/ws/streaming-deepgram?account_key=key-1234-abcd', {
      headers: UPGRADE_HEADERS,
    });

    expect(res.status).toBe(200);
    expect((await res.json() as { credits: number }).credits).toBe(2.8);
    expect(loggedLines().some((line) => line.includes('ws_streaming.request_rejected'))).toBe(false);
  });
});

// ---------------------------------------------------------------------------
// Socket lifecycle
// ---------------------------------------------------------------------------

const upstreamSockets: FakeUpstreamSocket[] = [];

/** `handshake()` is Deepgram accepting it; `deliver()` is one Deepgram Live JSON frame. */
class FakeUpstreamSocket extends FakeUpstreamSocketBase {
  constructor(url: string, protocols?: string | string[]) {
    super(url, protocols);
    upstreamSockets.push(this);
  }

  get audioFramesForwarded(): number {
    return this.sent.filter((frame) => frame instanceof ArrayBuffer).length;
  }
}

function audioFrame(seconds: number): ArrayBuffer {
  return new ArrayBuffer(Math.round(seconds * BYTES_PER_SECOND));
}

interface Harness {
  events: ReturnType<typeof createStreamingEvents>;
  client: FakeClientSocket;
  upstream: FakeUpstreamSocket;
  /** Client sees `session_complete`, then the license API is charged. */
  endSession(): Promise<number>;
}

/** Open a session that has already completed the Deepgram handshake. */
function openSession(options: { credits?: number; query?: string } = {}): Harness {
  const auth: AuthContext = {
    identifier: 'key-1234-abcd',
    licenseKey: 'key-1234-abcd',
    credits: options.credits ?? 1000,
  };
  const url = `https://transcribe.example/ws/streaming-deepgram?account_key=key-1234-abcd${options.query ?? ''}`;
  const events = createStreamingEvents(fakeContext(auth, url));
  const client = new FakeClientSocket();

  events.onOpen(new Event('open'), client);
  const upstream = upstreamSockets[upstreamSockets.length - 1];
  if (!upstream) throw new Error('no upstream socket was constructed');
  upstream.handshake();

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

describe('streaming socket lifecycle', () => {
  beforeEach(() => {
    licenseCharges.length = 0;
    upstreamSockets.length = 0;
    restoreApiKey = stubEnv('DEEPGRAM_API_KEY', 'test-deepgram-key');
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
  });

  test('closes the session when the Deepgram key is not configured, without dialling upstream', () => {
    delete process.env.DEEPGRAM_API_KEY;
    const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
    const events = createStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
    const client = new FakeClientSocket();

    events.onOpen(new Event('open'), client);

    expect(upstreamSockets).toHaveLength(0);
    expect(client.messages()).toEqual([{ type: 'error', message: 'Deepgram API key not configured' }]);
    expect(client.closes).toEqual([{ code: 1011, reason: 'Configuration error' }]);
  });

  test('logs config_missing_api_key with a requestId when the Deepgram key is not configured', () => {
    delete process.env.DEEPGRAM_API_KEY;
    const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
    const events = createStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
    const client = new FakeClientSocket();

    const { entries } = captureStreamingLogs(() => events.onOpen(new Event('open'), client));

    const line = entries.find((entry) => entry.event === 'ws_streaming.config_missing_api_key');
    expect(line).toBeDefined();
    expect(line!.details).toMatchObject({ provider: 'deepgram', endpoint: '/ws/streaming-deepgram' });
    expect(typeof line!.details.requestId).toBe('string');
    expect(line!.details.requestId).not.toBe('');
    // The client still sees exactly what it saw before (#953 is log-only).
    expect(client.closes).toEqual([{ code: 1011, reason: 'Configuration error' }]);
  });

  test('dials Nova-3 with the retention opt-out and the linear16 shape the client sends', () => {
    const { upstream } = openSession();
    const dialled = new URL(upstream.url);

    expect(dialled.origin + dialled.pathname).toBe('wss://api.deepgram.com/v1/listen');
    expect(dialled.searchParams.get('model')).toBe('nova-3');
    expect(dialled.searchParams.get('mip_opt_out')).toBe('true');
    expect(dialled.searchParams.get('encoding')).toBe('linear16');
    expect(dialled.searchParams.get('sample_rate')).toBe('16000');
    expect(dialled.searchParams.get('channels')).toBe('1');
    expect(upstream.protocols).toEqual(['token', 'test-deepgram-key']);
  });

  test('sends ready with a session id once Deepgram accepts the handshake', () => {
    const { client } = openSession();
    const ready = client.messagesOfType('ready');

    expect(ready).toHaveLength(1);
    expect(typeof ready[0]!.sessionId).toBe('string');
    expect((ready[0]!.sessionId as string).length).toBeGreaterThan(0);
  });

  test('tears down the upstream socket when the client left during the handshake', () => {
    const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
    const events = createStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
    const client = new FakeClientSocket();

    events.onOpen(new Event('open'), client);
    client.readyState = 3; // client gave up while Deepgram was still connecting
    upstreamSockets[0]!.handshake();

    expect(client.messagesOfType('ready')).toHaveLength(0);
    expect(upstreamSockets[0]!.closes).toEqual([{ code: 1000, reason: 'Client disconnected' }]);
  });

  describe('vocabulary boosting', () => {
    test('sends one repeated keyterm per term in monolingual mode', () => {
      const { upstream } = openSession({
        query: '&language=en&vocabulary=HyperWhisper,%20Fly.io%3B%20Deepgram',
      });
      const params = new URL(upstream.url).searchParams;

      expect(params.get('language')).toBe('en');
      expect(params.getAll('keyterm')).toEqual(['HyperWhisper', 'Fly.io', 'Deepgram']);
      // The legacy nova-2 syntax must not reappear: no `keywords`, no `:boost`.
      expect(params.getAll('keywords')).toEqual([]);
      expect(upstream.url).not.toContain('%3A1.5');
    });

    test('keeps a literal + in a vocabulary term', () => {
      const { upstream } = openSession({ query: '&language=en&vocabulary=C++,C%2B%2B' });

      expect(new URL(upstream.url).searchParams.getAll('keyterm')).toEqual(['C++', 'C++']);
    });

    test('drops keyterms in auto-detect mode, where Nova-3 ignores them', () => {
      const { upstream } = openSession({ query: '&language=auto&vocabulary=HyperWhisper,Fly.io' });
      const params = new URL(upstream.url).searchParams;

      expect(params.has('language')).toBe(false);
      expect(params.getAll('keyterm')).toEqual([]);
    });

    test('omits the language param when the client sends none', () => {
      const { upstream } = openSession();

      expect(new URL(upstream.url).searchParams.has('language')).toBe(false);
    });

    test('applies the same 100 term and 50 character caps as the REST adapter', () => {
      const tooLong = 'x'.repeat(51);
      const terms = [tooLong, ...Array.from({ length: 101 }, (_, index) => `term${index}`)];
      const { upstream } = openSession({
        query: `&language=en&vocabulary=${encodeURIComponent(terms.join(','))}`,
      });
      const keyterms = new URL(upstream.url).searchParams.getAll('keyterm');

      expect(keyterms).toHaveLength(100);
      expect(keyterms).not.toContain(tooLong);
      expect(keyterms[0]).toBe('term0');
    });
  });

  describe('transcript relay', () => {
    test('forwards a Results frame with its finality flags', async () => {
      const harness = openSession();

      harness.upstream.deliver({
        type: 'Results',
        is_final: true,
        speech_final: true,
        channel: { alternatives: [{ transcript: 'hello world' }] },
      });

      expect(harness.client.messagesOfType('transcript')).toEqual([
        { type: 'transcript', text: 'hello world', is_final: true, speech_final: true },
      ]);
      await harness.endSession();
    });

    test('defaults the finality flags Deepgram omits to false', async () => {
      const harness = openSession();

      harness.upstream.deliver({
        type: 'Results',
        channel: { alternatives: [{ transcript: 'interim text' }] },
      });

      expect(harness.client.messagesOfType('transcript')[0]).toEqual({
        type: 'transcript',
        text: 'interim text',
        is_final: false,
        speech_final: false,
      });
      await harness.endSession();
    });

    test('ignores an empty interim result but relays an empty final one', async () => {
      const harness = openSession();

      harness.upstream.deliver({ type: 'Results', is_final: false, channel: { alternatives: [{ transcript: '' }] } });
      expect(harness.client.messagesOfType('transcript')).toHaveLength(0);

      harness.upstream.deliver({ type: 'Results', is_final: true, channel: { alternatives: [{ transcript: '' }] } });
      expect(harness.client.messagesOfType('transcript')).toHaveLength(1);
      await harness.endSession();
    });

    test('ignores non-Results frames and malformed JSON without failing the session', async () => {
      const harness = openSession();

      harness.upstream.deliver({ type: 'Metadata', duration: 12 });
      harness.upstream.deliver({ type: 'UtteranceEnd' });
      harness.upstream.deliver('not json at all');

      expect(harness.client.messagesOfType('transcript')).toHaveLength(0);
      expect(harness.client.messagesOfType('error')).toHaveLength(0);
      expect(harness.client.closes).toHaveLength(0);
      await harness.endSession();
    });

    test('reports an upstream error to the client', async () => {
      const harness = openSession();

      harness.upstream.emit('error', {});

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      await harness.endSession();
    });

    test('logs upstream_socket_error when the upstream socket fires an error event', async () => {
      const harness = openSession();

      const { entries } = captureStreamingLogs(() => harness.upstream.emit('error', {}));

      const line = entries.find((entry) => entry.event === 'ws_streaming.upstream_socket_error');
      expect(line).toBeDefined();
      expect(line!.details).toMatchObject({ provider: 'deepgram', eventType: null, errorName: null });
      expect(line!.details).not.toHaveProperty('message');
      expect(typeof line!.details.requestId).toBe('string');
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      await harness.endSession();
    });

    test('logs upstream_parse_failed for a non-JSON frame, and no line carries the frame text', async () => {
      const harness = openSession();
      // A frame that fails to parse can still hold the user's words. It opens
      // with a bare word because Bun's SyntaxError message quotes that token
      // ("Unexpected identifier \"tangerine\""), so logging error.message fails.
      const frame = 'tangerine otter is my secret phrase';

      const { entries, serialised } = captureStreamingLogs(() => harness.upstream.deliver(frame));

      const line = entries.find((entry) => entry.event === 'ws_streaming.upstream_parse_failed');
      expect(line).toBeDefined();
      expect(line!.details).toMatchObject({ provider: 'deepgram', errorName: 'SyntaxError', frameLength: frame.length });
      expect(typeof line!.details.requestId).toBe('string');
      expect(entries.some((entry) => entry.event === 'ws_streaming.upstream_event_failed')).toBe(false);
      expect(serialised.length).toBeGreaterThan(0);
      for (const text of serialised) {
        expect(text).not.toContain('tangerine');
      }
      await harness.endSession();
    });

    test('logs upstream_event_failed, not a parse failure, when our client send throws on a valid Results frame', async () => {
      const harness = openSession();
      const send = harness.client.send.bind(harness.client);
      harness.client.send = () => { throw new Error('socket write failed'); };

      const { entries, serialised } = captureStreamingLogs(() => harness.upstream.deliver({
        type: 'Results',
        is_final: true,
        channel: { alternatives: [{ transcript: 'hello there' }] },
      }));

      const line = entries.find((entry) => entry.event === 'ws_streaming.upstream_event_failed');
      expect(line).toBeDefined();
      expect(line!.details).toMatchObject({ provider: 'deepgram', errorName: 'Error' });
      expect(line!.details).not.toHaveProperty('message');
      // An error's free text is never logged: it is not guaranteed transcript-free.
      for (const text of serialised) expect(text).not.toContain('socket write failed');
      expect(typeof line!.details.requestId).toBe('string');
      expect(entries.some((entry) => entry.event === 'ws_streaming.upstream_parse_failed')).toBe(false);
      harness.client.send = send;
      await harness.endSession();
    });
  });

  describe('inbound audio limits', () => {
    test('rejects a single frame above 1 MB and never forwards or bills it', async () => {
      const harness = openSession();

      harness.events.onMessage(binaryMessage(new ArrayBuffer(1024 * 1024 + 1)));

      expect(harness.upstream.audioFramesForwarded).toBe(0);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Audio chunk too large' },
      ]);
      expect(harness.client.closes).toHaveLength(0);

      await harness.endSession();
      expect(harness.client.messagesOfType('session_complete')[0]!.duration_seconds).toBe(0);
    });

    test('closes the socket with 1009 once the session passes 100 MB of audio', async () => {
      const harness = openSession({ credits: 1_000_000 });
      const oneMegabyte = new ArrayBuffer(1024 * 1024);

      for (let frame = 0; frame < 100; frame += 1) {
        harness.events.onMessage(binaryMessage(oneMegabyte));
      }
      expect(harness.upstream.audioFramesForwarded).toBe(100);
      expect(harness.client.messagesOfType('error')).toHaveLength(0);

      harness.events.onMessage(binaryMessage(oneMegabyte));

      expect(harness.upstream.audioFramesForwarded).toBe(100);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Audio stream too large' },
      ]);
      expect(harness.client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await harness.endSession();
    });

    test('counts rejected oversized frames toward the session cap', async () => {
      const harness = openSession({ credits: 1_000_000 });
      const oversized = new ArrayBuffer(2 * 1024 * 1024);

      // 50 frames of 2 MB each are all rejected per-frame, yet still add up to
      // the 100 MB session cap, so the 51st closes the socket.
      for (let frame = 0; frame < 51; frame += 1) {
        harness.events.onMessage(binaryMessage(oversized));
      }

      expect(harness.upstream.audioFramesForwarded).toBe(0);
      expect(harness.client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await harness.endSession();
    });

    // #3195: text frames are bounded like audio frames.
    test('refuses an oversized text frame with 1009 before it is parsed', async () => {
      const harness = openSession();
      const oversized = JSON.stringify({ type: 'stop', padding: 'x'.repeat(4 * 1024) });
      const originalParse = JSON.parse;
      const parsed: string[] = [];
      JSON.parse = ((text: string, ...rest: []) => {
        parsed.push(text);
        return originalParse(text, ...rest);
      }) as typeof JSON.parse;
      try {
        harness.events.onMessage(textMessage(oversized));
      } finally {
        JSON.parse = originalParse;
      }

      expect(parsed).toEqual([]);
      // Not acted on as a stop.
      expect(harness.upstream.closes).toHaveLength(0);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Control message too large' },
      ]);
      expect(harness.client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await harness.endSession();
    });

    test('measures a text frame in bytes and accepts one exactly at the limit', async () => {
      const harness = openSession();

      harness.events.onMessage(textMessage('x'.repeat(4 * 1024)));
      expect(harness.client.closes).toHaveLength(0);

      harness.events.onMessage(textMessage('語'.repeat(1366)));
      expect(harness.client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await harness.endSession();
    });

    test('counts text frames toward the 100 MB session cap', async () => {
      const harness = openSession({ credits: 1_000_000 });
      const oneMegabyte = new ArrayBuffer(1024 * 1024);
      for (let frame = 0; frame < 100; frame += 1) harness.events.onMessage(binaryMessage(oneMegabyte));
      expect(harness.client.closes).toHaveLength(0);

      harness.events.onMessage(textMessage(JSON.stringify({ type: 'pong' })));

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Audio stream too large' },
      ]);
      expect(harness.client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await harness.endSession();
    });

    test('counts audio that arrives before the upstream socket is open', async () => {
      const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
      const events = createStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
      const client = new FakeClientSocket();
      events.onOpen(new Event('open'), client);
      const oneMegabyte = new ArrayBuffer(1024 * 1024);

      for (let frame = 0; frame < 101; frame += 1) events.onMessage(binaryMessage(oneMegabyte));

      expect(client.closes).toEqual([{ code: 1009, reason: 'Message too big' }]);
      await events.onClose();
      await drainPendingDeductions(2000);
    });

    test('drops a chunk instead of queueing it when Deepgram is congested', async () => {
      const harness = openSession();
      harness.upstream.bufferedAmount = 2 * 1024 * 1024;

      harness.events.onMessage(binaryMessage(audioFrame(1)));

      expect(harness.upstream.audioFramesForwarded).toBe(0);
      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service busy, audio dropped' },
      ]);

      harness.upstream.bufferedAmount = 0;
      harness.events.onMessage(binaryMessage(audioFrame(2)));
      expect(harness.upstream.audioFramesForwarded).toBe(1);

      await harness.endSession();
      // Only the forwarded 2 seconds are billable — the dropped chunk is not.
      expect(harness.client.messagesOfType('session_complete')[0]!.duration_seconds).toBe(2);
    });

    test('ignores audio that arrives before the upstream socket is open', async () => {
      const auth: AuthContext = { identifier: 'k', licenseKey: 'k', credits: 100 };
      const events = createStreamingEvents(fakeContext(auth, 'https://x/ws?account_key=k'));
      const client = new FakeClientSocket();
      events.onOpen(new Event('open'), client);

      events.onMessage(binaryMessage(audioFrame(3)));

      expect(upstreamSockets[0]!.audioFramesForwarded).toBe(0);
      await events.onClose();
      await drainPendingDeductions(2000);
    });
  });

  describe('mid-session credit enforcement', () => {
    test('cuts the session off at the balance seen at auth, not at the end of it', async () => {
      // 1.0 credit buys 10 seconds of Nova-3 audio.
      const harness = openSession({ credits: 1 });

      for (let second = 0; second < 9; second += 1) {
        harness.events.onMessage(binaryMessage(audioFrame(1)));
      }
      expect(creditsForCost(computeDeepgramTranscriptionCost(9))).toBe(0.9);
      expect(harness.upstream.closes).toHaveLength(0);
      expect(harness.client.messagesOfType('error')).toHaveLength(0);

      harness.events.onMessage(binaryMessage(audioFrame(1)));

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Credit balance exhausted' },
      ]);
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Credits exhausted' }]);
      await harness.endSession();
    });

    test('stops forwarding audio after the credit cutoff closes the upstream socket', async () => {
      const harness = openSession({ credits: 1 });

      for (let second = 0; second < 12; second += 1) {
        harness.events.onMessage(binaryMessage(audioFrame(1)));
      }

      expect(harness.upstream.audioFramesForwarded).toBe(10);
      await harness.endSession();
      expect(harness.client.messagesOfType('session_complete')[0]!.duration_seconds).toBe(10);
    });
  });

  describe('client control frames', () => {
    test('closes the upstream socket on a stop message', async () => {
      const harness = openSession();

      harness.events.onMessage(textMessage(JSON.stringify({ type: 'stop' })));

      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Client requested stop' }]);
      await harness.endSession();
    });

    test('ignores a pong and any non-JSON text frame', async () => {
      const harness = openSession();

      harness.events.onMessage(textMessage(JSON.stringify({ type: 'pong' })));
      harness.events.onMessage(textMessage('hello'));
      harness.events.onMessage(textMessage(JSON.stringify({ type: 'something_else' })));

      expect(harness.upstream.closes).toHaveLength(0);
      expect(harness.client.messagesOfType('error')).toHaveLength(0);
      await harness.endSession();
    });
  });

  describe('end of session billing', () => {
    test('charges the license API for the audio actually forwarded', async () => {
      const harness = openSession();

      harness.events.onMessage(binaryMessage(audioFrame(20)));
      const pending = await harness.endSession();

      expect(pending).toBe(1);
      expect(harness.client.messagesOfType('session_complete')).toEqual([
        {
          type: 'session_complete',
          duration_seconds: 20,
          credits_used: creditsForCost(computeDeepgramTranscriptionCost(20)),
        },
      ]);
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.license_key).toBe('key-1234-abcd');
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(computeDeepgramTranscriptionCost(20)));
      expect(licenseCharges[0]!.metadata).toMatchObject({
        audio_duration_seconds: 20,
        endpoint: '/ws/streaming-deepgram',
        stt_provider: 'deepgram-nova3-live',
        language: 'auto',
      });
    });

    test('records the explicit language on the charge', async () => {
      const harness = openSession({ query: '&language=de' });

      harness.events.onMessage(binaryMessage(audioFrame(10)));
      await harness.endSession();

      expect(licenseCharges[0]!.metadata.language).toBe('de');
    });

    test('bills once when Deepgram closes and the client close follows', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(5)));

      harness.upstream.emit('close', {});
      await harness.endSession();
      await harness.events.onError();
      await drainPendingDeductions(2000);

      expect(licenseCharges).toHaveLength(1);
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
    });

    test('logs the upstream close code and reason', async () => {
      // The log used to be nested inside `if (vendor.parseUpstreamClose)`, a
      // hook only Gemini defined then — so the route carrying most of the
      // revenue never recorded why Deepgram hung up.
      const harness = openSession();
      const logged: unknown[][] = [];
      const originalLog = console.log;
      console.log = (...args: unknown[]) => { logged.push(args); };
      try {
        harness.upstream.emit('close', { code: 1011, reason: 'upstream exploded' });
        await drainPendingDeductions(2000);
      } finally {
        console.log = originalLog;
      }

      const closeLine = logged.find(([event]) => event === 'ws_streaming.upstream_close');
      expect(closeLine).toBeDefined();
      expect(closeLine![1]).toMatchObject({
        provider: 'deepgram',
        code: 1011,
        reasonLength: 'upstream exploded'.length,
      });
      expect(JSON.stringify(logged)).not.toContain('upstream exploded');
    });

    test('closes the client socket when Deepgram ends the session', async () => {
      const harness = openSession();

      harness.upstream.emit('close', {});
      await drainPendingDeductions(2000);

      expect(harness.client.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
    });

    test('reports a WebSocket error to the client and still settles the session', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(3)));

      await harness.events.onError();
      await drainPendingDeductions(2000);

      expect(harness.client.messagesOfType('error')).toEqual([{ type: 'error', message: 'WebSocket error' }]);
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
      expect(licenseCharges).toHaveLength(1);
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Client disconnected' }]);
    });
  });

  // #2067: Deepgram reports a mid-stream fault only by closing. The client must
  // get an error frame, and the session must still be billed for its audio.
  describe('an upstream fault close mid-dictation (#2067)', () => {
    test('1011 sends a transient error and still bills the forwarded audio', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(2)));

      // Deepgram closes while the user is still dictating: no stop was sent.
      harness.upstream.emit('close', { code: 1011, reason: 'NET-0001' });
      await drainPendingDeductions(2000);

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service error' },
      ]);
      // The upstream reason is logged, never echoed to the client.
      expect(harness.client.sent.some((raw) => raw.includes('NET-0001'))).toBe(false);
      // Matches Gemini (Ray, #2067): the shared handler still settles the session.
      expect(harness.client.messagesOfType('session_complete')).toEqual([
        {
          type: 'session_complete',
          duration_seconds: 2,
          credits_used: creditsForCost(computeDeepgramTranscriptionCost(2)),
        },
      ]);
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(computeDeepgramTranscriptionCost(2)));
      // Transient: the client socket closes 1000, which no client treats as terminal.
      expect(harness.client.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
    });

    test('1008 sends a terminal error and closes the client with 1011', async () => {
      const harness = openSession();
      harness.events.onMessage(binaryMessage(audioFrame(3)));

      harness.upstream.emit('close', { code: 1008, reason: 'DATA-0000' });
      await drainPendingDeductions(2000);

      expect(harness.client.messagesOfType('error')).toEqual([
        { type: 'error', message: 'Transcription service rejected the session setup: audio could not be decoded' },
      ]);
      expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(computeDeepgramTranscriptionCost(3)));
      // 1011 is what .NET's IsTerminalCloseCode reads as "do not reconnect".
      expect(harness.client.closes).toEqual([{ code: 1011, reason: 'Upstream error' }]);
    });

    test('a normal 1000 or 1005 close still ends the session cleanly, with no error', async () => {
      for (const code of [1000, 1005]) {
        upstreamSockets.length = 0;
        licenseCharges.length = 0;
        const harness = openSession();
        harness.events.onMessage(binaryMessage(audioFrame(1)));

        harness.upstream.emit('close', { code, reason: '' });
        await drainPendingDeductions(2000);

        expect(harness.client.messagesOfType('error')).toEqual([]);
        expect(harness.client.messagesOfType('session_complete')).toHaveLength(1);
        expect(licenseCharges).toHaveLength(1);
        expect(harness.client.closes).toEqual([{ code: 1000, reason: 'Session ended' }]);
      }
    });

    test('maps every close code: 1008 terminal, other faults transient, clean closes silent', () => {
      expect(parseDeepgramLiveClose(1000, '')).toEqual([]);
      expect(parseDeepgramLiveClose(1005, '')).toEqual([]);
      expect(parseDeepgramLiveClose(1008, 'DATA-0000')).toEqual([
        { kind: 'error', message: 'Transcription service rejected the session setup: audio could not be decoded', terminal: true },
      ]);
      for (const code of [1006, 1011, 1012, 4000]) {
        expect(parseDeepgramLiveClose(code, 'NET-0001')).toEqual([
          { kind: 'error', message: 'Transcription service error', terminal: false },
        ]);
      }
    });
  });

  // #1191: the 0.1-credit minimum applies ONLY to a session that reached the
  // vendor (Ray, 2026-10-07). "Reached" = the upstream handshake was accepted.
  describe('a session that never reached the vendor bills nothing (#1191)', () => {
    test('no DEEPGRAM_API_KEY: the session deducts 0 credits and logs creditsUsed 0', async () => {
      delete process.env.DEEPGRAM_API_KEY;
      const account = 'key-1234-abcd';
      const auth: AuthContext = { identifier: account, licenseKey: account, credits: 100 };
      const events = createStreamingEvents(
        fakeContext(auth, `https://transcribe.example/ws/streaming-deepgram?account_key=${auth.licenseKey}`),
      );
      const client = new FakeClientSocket();

      let closing: Promise<void> = Promise.resolve();
      const { entries } = captureStreamingLogs(() => {
        events.onOpen(new Event('open'), client);
        // The 1011 close is followed by hono's onClose, which settles the session.
        closing = events.onClose();
      });
      await closing;

      expect(await drainPendingDeductions(2000)).toBe(0);
      expect(licenseCharges).toEqual([]);
      expect(upstreamSockets).toHaveLength(0);
      const sessionEnds = entries.filter((entry) => entry.event === 'ws_streaming.session_end');
      expect(sessionEnds).toHaveLength(1);
      expect(sessionEnds[0]!.details).toMatchObject({
        durationSeconds: 0,
        costUsd: 0,
        creditsUsed: 0,
        upstreamReached: false,
      });
    });

    test('Deepgram refuses the handshake: the client is told credits_used 0 and nothing is deducted', async () => {
      const account = 'key-1234-abcd';
      const auth: AuthContext = { identifier: account, licenseKey: account, credits: 100 };
      const events = createStreamingEvents(
        fakeContext(auth, `https://transcribe.example/ws/streaming-deepgram?account_key=${auth.licenseKey}`),
      );
      const client = new FakeClientSocket();
      events.onOpen(new Event('open'), client);
      const upstream = upstreamSockets[upstreamSockets.length - 1]!;

      // The upgrade is answered with a non-101 status: error, then close, no open.
      upstream.emit('error', {});
      upstream.emit('close', { code: 1006, reason: '' });
      await drainPendingDeductions(2000);

      expect(client.messagesOfType('session_complete')).toEqual([
        { type: 'session_complete', duration_seconds: 0, credits_used: 0 },
      ]);
      expect(licenseCharges).toEqual([]);
    });

    test('a session that DID reach Deepgram still pays the 0.1 minimum with 0 audio', async () => {
      const harness = openSession();

      expect(await harness.endSession()).toBe(1);

      expect(harness.client.messagesOfType('session_complete')).toEqual([
        { type: 'session_complete', duration_seconds: 0, credits_used: 0.1 },
      ]);
      expect(licenseCharges).toHaveLength(1);
      expect(licenseCharges[0]!.amount).toBe(0.1);
    });
  });

  // How many people still open live sessions, and from which build, decides when
  // these routes can go. The two session lines are what that count reads.
  describe('client platform and version on the session lines', () => {
    async function sessionLines(headers: Record<string, string>): Promise<Array<Record<string, unknown>>> {
      const ACCOUNT = 'fixture-account';
      const auth: AuthContext = { identifier: ACCOUNT, licenseKey: ACCOUNT, credits: 1000 };
      const events = createStreamingEvents(fakeContext(
        auth,
        `https://transcribe.example/ws/streaming-deepgram?account_key=${auth.licenseKey}`,
        {},
        headers,
      ));
      let closing: Promise<void> = Promise.resolve();
      const { serialised } = captureStreamingLogs(() => {
        events.onOpen(new Event('open'), new FakeClientSocket());
        upstreamSockets[upstreamSockets.length - 1]!.handshake();
        closing = events.onClose();
      });
      await closing;
      await drainPendingDeductions(2000);
      for (const line of serialised) expect(line).not.toContain(ACCOUNT);
      // Each must be ONE self-contained JSON line: a printed object is split
      // over several log records, and the version then parts from its event.
      return serialised.filter((line) => /ws_streaming\.session_(start|end)/.test(line)).map((line) => {
        expect(line).not.toContain('\n');
        return JSON.parse(line) as Record<string, unknown>;
      });
    }

    test.each([
      ['the headers current builds send',
        { 'X-HyperWhisper-Platform': 'windows', 'X-HyperWhisper-Version': '1.16.0' },
        { clientPlatform: 'windows', clientVersion: '1.16.0' }],
      ['a User-Agent only (a build older than the headers)',
        { 'User-Agent': 'HyperWhisper/111 CFNetwork/3826.500.131 Darwin/24.5.0' },
        { clientPlatform: 'macos', clientVersion: '111' }],
      ['nothing (Linux sends neither)', {}, { clientPlatform: 'unknown', clientVersion: 'unknown' }],
      ['a value outside the safe alphabet',
        { 'X-HyperWhisper-Platform': 'macos', 'X-HyperWhisper-Version': '2.53.0" injected' },
        { clientPlatform: 'macos', clientVersion: 'unknown' }],
    ])('%s', async (_name, headers, expected) => {
      const lines = await sessionLines(headers as Record<string, string>);

      expect(lines.map((line) => line.event)).toEqual(['ws_streaming.session_start', 'ws_streaming.session_end']);
      const common = { provider: 'deepgram', endpoint: '/ws/streaming-deepgram', ...expected };
      expect(lines[0]).toMatchObject({ ...common, language: 'auto', hasVocabulary: false });
      expect(lines[1]).toMatchObject({ ...common, durationSeconds: 0, creditsUsed: 0.1 });
      expect(lines[1]!.requestId).toBe(lines[0]!.requestId);
    });
  });

  describe('machine shutdown (#1235)', () => {
    // A session opened by an earlier test and never closed is still registered.
    // Settle those first, so each test counts only the sessions it opens.
    async function settleLeftoverSessions(): Promise<void> {
      await endLiveSessions();
      // Ending latches the machine as shutting down; reopen it for this test.
      resetLiveSessionsForTests();
      await drainPendingDeductions(2000);
      licenseCharges.length = 0;
    }

    // The latch is module state and bun runs every test file in one process.
    afterEach(() => resetLiveSessionsForTests());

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
      expect(licenseCharges[0]!.amount).toBe(creditsForCost(computeDeepgramTranscriptionCost(60)));
      const sessionEnds = entries.filter((entry) => entry.event === 'ws_streaming.session_end');
      expect(sessionEnds).toHaveLength(1);
      expect(sessionEnds[0]!.details).toMatchObject({ durationSeconds: 60 });
      for (const line of serialised) expect(line).not.toContain('key-1234-abcd');

      // 1012 Service Restart is non-terminal in all three clients, so they
      // reconnect. session_complete would make them finish the dictation.
      expect(harness.client.closes).toEqual([{ code: 1012, reason: 'Service restart' }]);
      expect(harness.client.messagesOfType('session_complete')).toEqual([]);
      expect(harness.upstream.closes).toEqual([{ code: 1000, reason: 'Server shutting down' }]);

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

    test('a session that opens after shutdown began gets 1012, no upstream, and no charge', async () => {
      await settleLeftoverSessions();
      upstreamSockets.length = 0;
      expect(await endLiveSessions()).toBe(0);

      // A preflight that was awaiting auth when the snapshot was taken.
      const auth: AuthContext = { identifier: 'late', licenseKey: 'late', credits: 1000 };
      const events = createStreamingEvents(
        fakeContext(auth, 'https://transcribe.example/ws/streaming-deepgram?account_key=late'),
      );
      const client = new FakeClientSocket();
      const { entries } = captureStreamingLogs(() => {
        events.onOpen(new Event('open'), client);
      });

      expect(client.closes).toEqual([{ code: 1012, reason: 'Service restart' }]);
      expect(upstreamSockets).toHaveLength(0);
      expect(entries.map((entry) => entry.event)).not.toContain('ws_streaming.session_start');

      // Audio sent before the close lands, and the close itself, meter nothing.
      for (let second = 0; second < 30; second += 1) {
        events.onMessage(binaryMessage(audioFrame(1)));
      }
      await events.onClose();
      await drainPendingDeductions(2000);
      expect(licenseCharges).toEqual([]);
      expect(client.messagesOfType('session_complete')).toEqual([]);
      expect(await endLiveSessions()).toBe(0);
    });

    test('a session whose shutdown throws does not stop the others being ended', async () => {
      await settleLeftoverSessions();
      const broken = openSession();
      broken.client.close = () => { throw new Error('socket already torn down'); };
      broken.events.onMessage(binaryMessage(audioFrame(10)));
      const healthy = openSession();
      healthy.events.onMessage(binaryMessage(audioFrame(20)));

      let ending: Promise<number> = Promise.resolve(-1);
      const errors: unknown[][] = [];
      const realError = console.error;
      console.error = (...args: unknown[]) => { errors.push(args); };
      try {
        captureStreamingLogs(() => {
          ending = endLiveSessions();
        });
        expect(await ending).toBe(1);
      } finally {
        console.error = realError;
      }
      await drainPendingDeductions(2000);

      expect(healthy.client.closes).toEqual([{ code: 1012, reason: 'Service restart' }]);
      // Both were billed: the throw came after the broken session's endSession.
      expect(licenseCharges.map((charge) => charge.metadata.audio_duration_seconds).sort()).toEqual([10, 20]);
      expect(errors).toEqual([['ws_streaming.shutdown_session_failed', { errorName: 'Error' }]]);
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
