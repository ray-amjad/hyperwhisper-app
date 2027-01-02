// THE SERVICE ENTRY POINT (src/index.ts)
//
// Every route in this service already has a suite. The file that WIRES them —
// the CORS allow-list, the two unauthenticated Fly endpoints, the 405 fallback,
// the error handler that must not echo an upstream message, and the SIGTERM
// drain that decides whether a charge survives a deploy — had none. It was the
// only file in `src/` that `bun test src --coverage` never loaded at all.
//
// Three mechanics make it testable in-process:
//
// 1. `./lib/redis` is replaced with mock.module before `./index` is imported,
//    the same way every route suite here does it. `isIPBlocked` is the lever
//    the error-handler test pulls: /usage calls it before anything else and
//    does not catch it. The factory SPREADS the real module and overrides only
//    that one function — bun's registry is process-wide, so a factory that
//    lists exports deletes the rest for every file that loads after this one
//    (providers/gcs-storage.test.ts installs its google-auth override the same way).
//
// 2. `process.exit` is replaced for the shutdown tests. `gracefulShutdown`
//    ends in `process.exit(0)`, which would take the whole test run with it.
//
// 3. `process.emit('SIGTERM')` only runs the listeners — it does not signal the
//    process — so the real handler that index.ts registered is what runs.
//
// Ordering note: `shuttingDown` latches on the first signal, so the shutdown
// describe block is LAST and its two tests are in the order they appear.

import { afterAll, afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { websocket as honoBunWebsocket } from 'hono/bun';
import * as realRedis from './lib/redis';
import { saveEnv, stubEnv } from './test-support/env';

// ---------------------------------------------------------------------------
// Redis: the I/O edge /usage reaches before anything else. Blocked is off by
// default; a test that wants the failure path sets `ipBlockedError`.
// ---------------------------------------------------------------------------
let ipBlockedError: Error | null = null;
let ipBlockChecks = 0;

mock.module('./lib/redis', () => ({
  ...realRedis,
  isIPBlocked: async () => {
    ipBlockChecks += 1;
    if (ipBlockedError) throw ipBlockedError;
    return false;
  },
}));

// PORT is read once, when the module is evaluated, so pin it before the import.
const restorePort = stubEnv('PORT', undefined);

const { default: server, SERVER_IDLE_TIMEOUT_SECONDS, SHUTDOWN_DRAIN_MS } = await import('./index');
const { MAX_AUDIO_SIZE_BYTES } = await import('./lib/constants');
const { INTERACTIONS_TIMEOUT_MS } = await import('./providers/gemini-transcribe');
const { LLM_REQUEST_TIMEOUT_MS } = await import('./providers/llm-fetch');
const { deductCredits, drainPendingDeductions } = await import('./middleware/credits');
const { reportLatencySamples } = await import('./lib/latency-report');
const { MAX_AUDIO_MESSAGE_BYTES, MAX_WS_FRAME_BYTES } = await import('./routes/ws-streaming-shared');
const { createStreamingEvents } = await import('./routes/ws-streaming-deepgram');
const { endLiveSessions, resetLiveSessionsForTests } = await import('./lib/background-work');
const { resetInFlightRequestsForTests } = await import('./lib/in-flight-requests');

/** Just enough upstream socket for a Deepgram session that is already open. */
class OpenUpstreamSocket {
  static readonly OPEN = 1;
  readyState = 1;
  bufferedAmount = 0;
  addEventListener(): void {}
  send(): void {}
  close(): void { this.readyState = 3; }
}

/** Open a live Deepgram session and stream `seconds` of 16 kHz mono PCM into it. */
function openLiveSession(seconds: number): { closes: number[] } {
  const client = { readyState: 1, closes: [] as number[], send() {}, close(code?: number) { this.readyState = 3; this.closes.push(code ?? 0); } };
  const auth = { identifier: 'HW-ROUTINE-FIXTURE', credits: 1000, licenseKey: 'HW-ROUTINE-FIXTURE' };
  const vars: Record<string, unknown> = { wsAuth: auth, wsClientIP: '203.0.113.1' };
  const context = { get: (key: string) => vars[key], req: { url: 'http://transcribe.test/ws/streaming-deepgram?account_key=x', header: () => undefined } };
  const originalWebSocket = globalThis.WebSocket;
  globalThis.WebSocket = OpenUpstreamSocket as unknown as typeof WebSocket;
  const restoreKey = stubEnv('DEEPGRAM_API_KEY', 'not-a-real-key');
  try {
    const events = createStreamingEvents(context as never);
    events.onOpen(new Event('open'), client);
    for (let second = 0; second < seconds; second += 1) {
      events.onMessage({ data: new ArrayBuffer(32_000) } as never);
    }
  } finally {
    globalThis.WebSocket = originalWebSocket;
    restoreKey();
  }
  return client;
}

const originalFetch = globalThis.fetch;
const originalExit = process.exit;
const restoreEnv = [
  saveEnv('FLY_REGION'),
  saveEnv('FLY_APP_NAME'),
  saveEnv('HYPERWHISPER_INTERNAL_SECRET'),
  saveEnv('NEXTJS_LICENSE_API_URL'),
];

/** Every console.log/console.error event name the app emitted, in order. */
let logEvents: string[] = [];
let logPayloads: Array<{ event: string; args: unknown[] }> = [];
const realLog = console.log;
const realError = console.error;

beforeEach(() => {
  ipBlockedError = null;
  ipBlockChecks = 0;
  logEvents = [];
  logPayloads = [];
  console.log = (...args: unknown[]) => {
    logEvents.push(String(args[0]));
    logPayloads.push({ event: String(args[0]), args });
  };
  console.error = (...args: unknown[]) => {
    logEvents.push(String(args[0]));
    logPayloads.push({ event: String(args[0]), args });
  };
  // Any network call is a failure unless a test opts into one. /health and
  // /warmup are defined by NOT making one.
  globalThis.fetch = (async (input: RequestInfo | URL) => {
    throw new Error(`Unexpected fetch: ${String(input)}`);
  }) as unknown as typeof fetch;
});

afterEach(() => {
  console.log = realLog;
  console.error = realError;
  globalThis.fetch = originalFetch;
  for (const restore of restoreEnv) restore();
});

afterAll(() => {
  process.exit = originalExit;
  // The SIGTERM test latches the streaming shutdown and the request refusal;
  // bun runs every file in one process.
  resetLiveSessionsForTests();
  resetInFlightRequestsForTests();
  restorePort();
});

function send(path: string, init: RequestInit = {}): Promise<Response> {
  return server.fetch(new Request(`http://transcribe.test${path}`, init)) as Promise<Response>;
}

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function jsonOk(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'content-type': 'application/json' },
  });
}

// ---------------------------------------------------------------------------
// CORS. A header missing from `allowHeaders` is not a CORS warning — the
// browser's preflight fails and the POST never leaves, so the whole request
// disappears before any route sees it.
// ---------------------------------------------------------------------------
describe('CORS preflight', () => {
  const REQUIRED_ALLOW_HEADERS = [
    'content-type',
    'authorization',
    'x-stt-provider',
    'x-stt-model',
    'x-stt-domain',
    'x-latency-opt-out',
    'x-hyperwhisper-platform',
    'x-hyperwhisper-version',
    'x-hyperwhisper-recording-id',
  ];

  test('allows every custom header the clients send on /transcribe', async () => {
    const response = await send('/transcribe', {
      method: 'OPTIONS',
      headers: {
        Origin: 'https://www.hyperwhisper.com',
        'Access-Control-Request-Method': 'POST',
        'Access-Control-Request-Headers': 'x-stt-provider, x-stt-model',
      },
    });

    const allowed = (response.headers.get('Access-Control-Allow-Headers') ?? '')
      .split(',')
      .map((name) => name.trim().toLowerCase());

    for (const header of REQUIRED_ALLOW_HEADERS) {
      expect(allowed).toContain(header);
    }
  });

  test('advertises the origin and the methods the service actually serves', async () => {
    const response = await send('/transcribe', {
      method: 'OPTIONS',
      headers: {
        Origin: 'https://www.hyperwhisper.com',
        'Access-Control-Request-Method': 'POST',
      },
    });

    expect(response.headers.get('Access-Control-Allow-Origin')).toBe('*');
    const methods = (response.headers.get('Access-Control-Allow-Methods') ?? '')
      .split(',')
      .map((method) => method.trim().toUpperCase());
    expect(methods).toContain('GET');
    expect(methods).toContain('POST');
    expect(methods).toContain('OPTIONS');
  });

  test('answers a preflight without a body and without running the route', async () => {
    const response = await send('/transcribe', {
      method: 'OPTIONS',
      headers: {
        Origin: 'https://www.hyperwhisper.com',
        'Access-Control-Request-Method': 'POST',
      },
    });

    expect(response.status).toBe(204);
    expect(await response.text()).toBe('');
    expect(ipBlockChecks).toBe(0);
  });
});

// ---------------------------------------------------------------------------
// /health is what Fly polls. If it ever needed a credential or an upstream, a
// licensing outage would take every machine out of rotation.
// ---------------------------------------------------------------------------
describe('GET /health', () => {
  test('reports ok with the machine region and a parseable ISO timestamp', async () => {
    process.env.FLY_REGION = 'lhr';

    const response = await send('/health');
    const body = await response.json() as { status: string; region: string; timestamp: string };

    expect(response.status).toBe(200);
    expect(body.status).toBe('ok');
    expect(body.region).toBe('lhr');
    expect(body.timestamp).toMatch(/^\d{4}-\d{2}-\d{2}T[\d:.]+Z$/);
    expect(Math.abs(Date.parse(body.timestamp) - Date.now())).toBeLessThan(60_000);
  });

  test('says local when the machine is not on Fly', async () => {
    delete process.env.FLY_REGION;

    const body = await (await send('/health')).json() as { region: string };

    expect(body.region).toBe('local');
  });

  test('needs no licence key and touches neither Redis nor the licence API', async () => {
    const response = await send('/health');

    expect(response.status).toBe(200);
    expect(ipBlockChecks).toBe(0);
  });
});

// ---------------------------------------------------------------------------
// /warmup exists to open the TLS/HTTP2 connection on hotkey-down. A cached
// answer would satisfy the client without opening anything.
// ---------------------------------------------------------------------------
describe('GET /warmup', () => {
  test('returns an empty 204 that must not be cached', async () => {
    const response = await send('/warmup');

    expect(response.status).toBe(204);
    expect(response.headers.get('Cache-Control')).toBe('no-store');
    expect(await response.text()).toBe('');
  });

  test('needs no licence key and touches neither Redis nor the licence API', async () => {
    const response = await send('/warmup');

    expect(response.status).toBe(204);
    expect(ipBlockChecks).toBe(0);
  });
});

// ---------------------------------------------------------------------------
// The fallback. The wrong method on a real address is the plain-text 405 the
// installed clients have always had; an address nothing serves is a JSON 404.
// ---------------------------------------------------------------------------
describe('unmatched requests', () => {
  test.each([
    ['POST', '/health'],
    ['GET', '/transcribe'],
    ['DELETE', '/transcribe'],
    ['POST', '/ws/streaming-deepgram'],
  ])('answers %s %s with a plain-text 405', async (method, path) => {
    const response = await send(path, { method });

    expect(response.status).toBe(405);
    expect(await response.text()).toBe('Method not allowed');
    expect(response.headers.get('content-type')).toContain('text/plain');
  });

  test('answers an address nothing serves with a JSON 404', async () => {
    const response = await send('/nope');

    expect(response.status).toBe(404);
    expect(await response.json()).toEqual({
      error: 'Not found',
      message: 'No endpoint has this address',
      code: 'not_found',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#not_found',
    });
  });

  test('never reaches Redis or the licence API on an unmatched path', async () => {
    await send('/nope');

    expect(ipBlockChecks).toBe(0);
  });
});

// ---------------------------------------------------------------------------
// The error handler. An unhandled throw here carries env-var names, upstream
// provider bodies and licence keys; the client gets an id to quote instead.
// ---------------------------------------------------------------------------
describe('unhandled errors', () => {
  const LEAKY = 'UPSTASH_REDIS_CLOUD_URL and UPSTASH_REDIS_CLOUD_TOKEN are required';

  test('answers 500 with a generic message and an error id, never the raw cause', async () => {
    ipBlockedError = new Error(LEAKY);

    const response = await send('/usage?license_key=HW-ROUTINE-FIXTURE');
    const raw = await response.text();
    const body = JSON.parse(raw) as { error: string; message: string; error_id: string };

    expect(response.status).toBe(500);
    expect(body.error).toBe('Internal server error');
    expect(body.message).toBe('An unexpected error occurred. Please try again.');
    expect(body.error_id).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
    expect(raw).not.toContain('UPSTASH');
    expect(raw).not.toContain(LEAKY);
  });

  test('logs the cause server-side under the same id the client was given', async () => {
    ipBlockedError = new Error(LEAKY);

    const body = await (await send('/usage?license_key=HW-ROUTINE-FIXTURE')).json() as { error_id: string };

    const logged = logPayloads.find((entry) => entry.event.startsWith('Unhandled error'));
    expect(logged).toBeDefined();
    expect(logged!.event).toContain(body.error_id);
    // One JSON line (#2163): name, redacted + capped message, stack frames.
    const fields = JSON.parse(logged!.args[1] as string) as { errorName: string; message: string; stack: string[] };
    expect(fields.errorName).toBe('Error');
    expect(fields.message).toBe(`Error: ${LEAKY}`);
    expect(fields.stack.length).toBeGreaterThan(0);
    expect(fields.stack.every((frame) => frame.startsWith('at '))).toBe(true);
  });

  test('never logs a serialized upstream payload or more than 200 characters of message (#2163)', async () => {
    const MARKER = 'SECRET_TRANSCRIPT_MARKER_2163';
    ipBlockedError = new Error(`upstream said {"error":{"message":"${MARKER}"}} ${'x'.repeat(400)}`);

    await send('/usage?license_key=HW-ROUTINE-FIXTURE');

    const logged = logPayloads.find((entry) => entry.event.startsWith('Unhandled error'));
    expect(logged).toBeDefined();
    const line = JSON.stringify(logged!.args);
    expect(line).not.toContain(MARKER);
    const fields = JSON.parse(logged!.args[1] as string) as { message: string };
    expect(fields.message.length).toBeLessThanOrEqual(200 + '<truncated>'.length);
  });

  test('gives each failure its own id so two reports are distinguishable', async () => {
    ipBlockedError = new Error(LEAKY);

    const first = await (await send('/usage?license_key=HW-ROUTINE-FIXTURE')).json() as { error_id: string };
    const second = await (await send('/usage?license_key=HW-ROUTINE-FIXTURE')).json() as { error_id: string };

    expect(first.error_id).not.toBe(second.error_id);
  });
});

// ---------------------------------------------------------------------------
// The Bun server export. `websocket` missing from this object does not fail a
// build — the two /ws/streaming-* routes just stop upgrading at runtime.
// ---------------------------------------------------------------------------
describe('the exported Bun server', () => {
  test('serves 8080 when Fly sets no PORT', () => {
    expect(server.port).toBe(8080);
  });

  test('exports hono/bun\'s websocket handler so the live routes can upgrade', () => {
    expect(server.websocket).toMatchObject(honoBunWebsocket);
    expect(typeof server.fetch).toBe('function');
  });

  // #3195: on a real socket, a frame over the limit ends the connection before
  // any handler sees it; one just over the audio cap still reaches the handler.
  test('Bun refuses a WebSocket frame over maxPayloadLength', async () => {
    expect(server.websocket.maxPayloadLength).toBe(MAX_WS_FRAME_BYTES);
    expect(MAX_WS_FRAME_BYTES).toBeGreaterThan(MAX_AUDIO_MESSAGE_BYTES);

    const received: number[] = [];
    const live = Bun.serve({
      port: 0,
      fetch: (request, self) => (self.upgrade(request) ? undefined : new Response(null, { status: 400 })),
      websocket: {
        maxPayloadLength: server.websocket.maxPayloadLength,
        message(_ws, message) { received.push(message.length); },
      },
    });
    try {
      const client = new WebSocket(`ws://127.0.0.1:${live.port}`);
      await new Promise((resolve) => client.addEventListener('open', resolve));
      const closed = new Promise((resolve) => client.addEventListener('close', resolve));
      client.send(new Uint8Array(MAX_AUDIO_MESSAGE_BYTES + 1));
      client.send(new Uint8Array(MAX_WS_FRAME_BYTES + 1));
      await closed;
      expect(received).toEqual([MAX_AUDIO_MESSAGE_BYTES + 1]);
    } finally {
      await live.stop(true);
    }
  });

  // #1252: Bun's 10 s default cut every silent request before a vendor bound
  // could fire. idleTimeout is in SECONDS; the vendor bounds are in ms.
  // google-chirp's 300 s BATCH_POLL_DEADLINE_MS is above Bun's 255 s maximum;
  // in production Fly's 60 s no-bytes proxy limit binds first anyway.
  test('idleTimeout is Bun\'s maximum and outlasts the per-call vendor bounds', () => {
    expect(server.idleTimeout).toBe(SERVER_IDLE_TIMEOUT_SECONDS);
    expect(server.idleTimeout).toBe(255);
    expect(server.idleTimeout).toBeGreaterThan(INTERACTIONS_TIMEOUT_MS / 1000);
    expect(server.idleTimeout).toBeGreaterThan(LLM_REQUEST_TIMEOUT_MS / 1000);
  });

  // #2011: the route buffers the whole upload on a 1 GB machine. Bun's body
  // limit and the route's Content-Length gate read one constant, 128 MB.
  test('Bun\'s body limit is the route\'s 128 MB upload cap', () => {
    expect(MAX_AUDIO_SIZE_BYTES).toBe(128 * 1024 * 1024);
    expect(server.maxRequestBodySize).toBe(MAX_AUDIO_SIZE_BYTES);
  });

  test('the shutdown drain fits inside Fly\'s 120 s kill_timeout', () => {
    expect(SHUTDOWN_DRAIN_MS).toBeGreaterThan(60_000);
    expect(SHUTDOWN_DRAIN_MS).toBeLessThan(120_000);
  });

  // The real server, on a real socket. A declared size past the cap is refused
  // by Bun itself, before the route runs or any body is read.
  test('the served config refuses a declared upload past the cap with 413', async () => {
    const live = Bun.serve({ ...server, port: 0 });
    try {
      const statusLine = await new Promise<string>((resolve, reject) => {
        let reply = '';
        Bun.connect({
          hostname: '127.0.0.1',
          port: Number(live.port),
          socket: {
            open(socket) {
              socket.write(
                'POST /transcribe?account_key=k HTTP/1.1\r\n' +
                'Host: 127.0.0.1\r\n' +
                'Content-Type: audio/wav\r\n' +
                `Content-Length: ${MAX_AUDIO_SIZE_BYTES + 1}\r\n\r\n`,
              );
            },
            data(socket, data) {
              reply += data.toString();
              if (reply.includes('\r\n')) {
                socket.end();
                resolve(reply.split('\r\n')[0]);
              }
            },
            error(_socket, error) { reject(error); },
          },
        }).catch(reject);
      });
      expect(statusLine).toStartWith('HTTP/1.1 413');
    } finally {
      live.stop(true);
    }
  });
});

// ---------------------------------------------------------------------------
// Graceful shutdown. Fly sends SIGTERM on every deploy and scale-down. A credit
// deduction is fired WITHOUT being awaited, after the response is flushed, so
// exiting without draining hands the user a transcript it never charged for.
//
// `shuttingDown` latches on the first signal, so these two tests run in order
// and must be the last in the file.
// ---------------------------------------------------------------------------
describe('graceful shutdown', () => {
  test('waits for an in-flight request, deduction and latency report before it exits', async () => {
    process.env.FLY_REGION = 'lhr';
    // reportLatencySamples publishes only from the production Fly app.
    process.env.FLY_APP_NAME = 'hyperwhisper-transcribe';
    process.env.HYPERWHISPER_INTERNAL_SECRET = 'not-a-real-secret';
    process.env.NEXTJS_LICENSE_API_URL = 'https://licence.test';

    // Both writes take 1 s. An exit that does not drain fires long before
    // that, so both flags are still false when it lands. They outlast the
    // in-flight request below (150 ms + the 500 ms flush grace), so the drains
    // still find them pending after the request wait.
    let deductionReachedApi = false;
    let lateChargeReachedApi = false;
    let reportReachedApi = false;
    // An in-flight /post-process whose licence check takes 150 ms. Nothing it
    // has started is pending for a drain yet, so an exit that waits only for
    // the drains cuts it (#2031).
    let inFlightValidateDone = false;
    const liveChargeSeconds: unknown[] = [];
    globalThis.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/license/validate')) {
        await delay(150);
        inFlightValidateDone = true;
        return jsonOk({ valid: false });
      }
      await delay(1_000);
      if (url.includes('/api/license/credits')) {
        const body = JSON.parse(String(init?.body)) as { metadata: Record<string, unknown> };
        if (body.metadata.endpoint === '/ws/streaming-deepgram') {
          liveChargeSeconds.push(body.metadata.audio_duration_seconds);
        } else if (body.metadata.requestId === 'late-charge') {
          lateChargeReachedApi = true;
        } else {
          deductionReachedApi = true;
        }
        return jsonOk({});
      }
      if (url.includes('/api/internal/latency')) {
        reportReachedApi = true;
        return jsonOk({});
      }
      throw new Error(`Unexpected fetch: ${url}`);
    }) as unknown as typeof fetch;

    // A live session another suite left open would be ended too; settle those
    // first so the counts below are this test's alone.
    await endLiveSessions();
    resetLiveSessionsForTests();
    await drainPendingDeductions(3_000);
    deductionReachedApi = false;
    liveChargeSeconds.length = 0;
    // A live session is billed only when it ends (#1235). Its charge must be in
    // flight BEFORE the drain starts, or the 1 s write loses to the exit.
    const liveClient = openLiveSession(60);

    void deductCredits(
      { identifier: 'HW-ROUTINE-FIXTURE', credits: 10, licenseKey: 'HW-ROUTINE-FIXTURE' },
      0.05,
      { requestId: 'shutdown-test' },
    );
    reportLatencySamples([
      { provider: 'deepgram', model: 'nova-3', latencyMs: 900, ok: true, attempt: 1, audioSeconds: 5 },
    ]);

    let inFlightAnsweredBeforeExit = false;
    const inFlightBody = JSON.stringify({ account_key: 'HW-SHUTDOWN-INFLIGHT', text: 'hello', prompt: 'fix it' });
    const inFlightRequest = send('/post-process', {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'content-length': String(inFlightBody.length) },
      body: inFlightBody,
    });
    await delay(5);

    let exitedAt = 0;
    const exited = new Promise<number>((resolve) => {
      process.exit = ((code?: number) => { exitedAt = Date.now(); resolve(code ?? 0); }) as never;
    });
    process.emit('SIGTERM' as never);
    // A request still running after the wait fires its charge while the first
    // drain pass (the 1 s writes above) is under way. That pass snapshotted its
    // pending set before this charge existed, so only a second pass awaits it.
    setTimeout(() => {
      void deductCredits(
        { identifier: 'HW-ROUTINE-FIXTURE', credits: 10, licenseKey: 'HW-ROUTINE-FIXTURE' },
        0.05,
        { requestId: 'late-charge' },
      );
    }, 700);
    const inFlightAnswered = inFlightRequest.then((res) => {
      inFlightAnsweredBeforeExit = exitedAt === 0;
      return res;
    });

    // The signal stops new work on the tracked routes; the request already in
    // flight is still answered, before the process exits.
    const refused = await send('/transcribe', { method: 'POST', body: 'audio' });
    expect(refused.status).toBe(503);
    expect(refused.headers.get('Retry-After')).toBe('1');

    const code = await exited;
    expect(inFlightValidateDone).toBe(true);
    expect(inFlightAnsweredBeforeExit).toBe(true);
    expect((await inFlightAnswered).status).toBe(401);

    expect(deductionReachedApi).toBe(true);
    expect(lateChargeReachedApi).toBe(true);
    expect(reportReachedApi).toBe(true);
    expect(liveChargeSeconds).toEqual([60]);
    expect(liveClient.closes).toEqual([1012]);
    expect(code).toBe(0);

    expect(logEvents).toContain('machine.shutdown');
    expect(logPayloads.find((entry) => entry.event === 'machine.shutdown')!.args[1])
      .toMatchObject({ signal: 'SIGTERM' });
    expect(logPayloads.find((entry) => entry.event === 'machine.shutdown_ended_streaming_sessions')!.args[1])
      .toEqual({ count: 1 });
    expect(logPayloads.find((entry) => entry.event === 'machine.shutdown_waited_requests')!.args[1])
      .toMatchObject({ count: 1, stillInFlight: 0 });
    expect(logEvents.indexOf('machine.shutdown_waited_requests'))
      .toBeLessThan(logEvents.indexOf('machine.shutdown_drained_deductions'));
    expect(logEvents.indexOf('machine.shutdown_ended_streaming_sessions'))
      .toBeLessThan(logEvents.indexOf('machine.shutdown_drained_deductions'));
    expect(logPayloads.find((entry) => entry.event === 'machine.shutdown_drained_deductions')!.args[1])
      .toEqual({ count: 3 });
    expect(logPayloads.find((entry) => entry.event === 'machine.shutdown_drained_latency_reports')!.args[1])
      .toEqual({ count: 1 });
  });

  test('ignores a second signal, so SIGINT after SIGTERM cannot exit mid-drain', async () => {
    let exitedAgain = false;
    process.exit = (() => { exitedAgain = true; }) as never;

    process.emit('SIGINT' as never);
    await delay(50);

    expect(exitedAgain).toBe(false);
    expect(logEvents).not.toContain('machine.shutdown');
  });
});
