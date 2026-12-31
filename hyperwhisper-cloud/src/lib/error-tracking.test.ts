// SERVER ERROR TRACKING (#2013)
//
// One forced error in a real route, through the real `app.onError` in
// src/index.ts, must reach Sentry as exactly ONE event, and that event must
// carry no Account Key, email address, transcript or request data. Sentry runs
// for real here; only its transport is swapped for one that records envelopes.
//
// The lever is the one src/index.test.ts pulls: `/usage` calls `isIPBlocked`
// first and does not catch it, so a throw there is an unhandled route error.

import { afterAll, afterEach, beforeEach, describe, expect, mock, setSystemTime, test } from 'bun:test';
import * as Sentry from '@sentry/bun';
import * as realRedis from './redis';
import { stubEnv } from '../test-support/env';

let ipBlockedError: Error | null = null;

mock.module('./redis', () => ({
  ...realRedis,
  isIPBlocked: async () => {
    if (ipBlockedError) throw ipBlockedError;
    return false;
  },
}));

const {
  ALLOWED_TAGS,
  captureOutOfCredits,
  captureServerError,
  initErrorTracking,
  scrubEvent,
  scrubMessage,
} = await import('./error-tracking');

// Account-Key-shaped, so the format redaction must catch it.
const LEAKY = ['HW', 'TEST', 'LEAK', 'TEST', 'LEAK'].join('-');
const EMAIL = 'someone.private@example.com';
const TRANSCRIPT = 'my secret dictated sentence about the merger';

type Envelope = { header: Record<string, unknown>; items: { header: Record<string, unknown>; payload: unknown }[] };
const envelopes: Envelope[] = [];

function parseEnvelope(body: string | Uint8Array): Envelope {
  const text = typeof body === 'string' ? body : new TextDecoder().decode(body);
  const lines = text.split('\n').filter((line) => line.length > 0);
  const header = JSON.parse(lines[0]!);
  const items: Envelope['items'] = [];
  for (let i = 1; i + 1 < lines.length; i += 2) {
    items.push({ header: JSON.parse(lines[i]!), payload: JSON.parse(lines[i + 1]!) });
  }
  return { header, items };
}

function capturedEvents(): Record<string, unknown>[] {
  return envelopes
    .flatMap((envelope) => envelope.items)
    .filter((item) => item.header.type === 'event')
    .map((item) => item.payload as Record<string, unknown>);
}

// With no DSN: measured before anything starts Sentry in this process.
const restoreDsn = stubEnv('SENTRY_DSN', undefined);
const startedWithoutDsn = initErrorTracking();
const initializedWithoutDsn = Sentry.isInitialized();
captureServerError(new Error('boom'), { errorId: 'x' });
// Far from the hours the tests below run in, so only this call could have spent it.
const NO_DSN_CAPTURE_AT = Date.now() + 10_000 * 60 * 60 * 1000;
setSystemTime(new Date(NO_DSN_CAPTURE_AT));
captureOutOfCredits('stt', 'mistral', 'payment_required');
setSystemTime();

const listenersBefore = {
  uncaughtException: process.listeners('uncaughtException'),
  unhandledRejection: process.listeners('unhandledRejection'),
};
process.env.SENTRY_DSN = 'https://publickey@o0.ingest.sentry.io/0';
const started = initErrorTracking({
  transport: (options) =>
    Sentry.createTransport(options, async (request) => {
      envelopes.push(parseEnvelope(request.body));
      return { statusCode: 200 };
    }),
});

const { default: server } = await import('../index');
const { transcribeWithProvider } = await import('../providers/dispatch');
const { requestAnthropicChat } = await import('../providers/anthropic');
const { requestOpenAICompatibleChat } = await import('../providers/openai-compat-chat');
const { providerHttpError } = await import('../providers/utils');
const { transcribeWithAzureMai } = await import('../providers/azure-mai');
const { transcribeWithSoniox } = await import('../providers/soniox');
const { parseGeminiLiveClose } = await import('../routes/ws-streaming-gemini-transcribe');

describe('with no SENTRY_DSN', () => {
  test('init is a no-op and a capture sends nothing', () => {
    expect(startedWithoutDsn).toBe(false);
    expect(initializedWithoutDsn).toBe(false);
  });
});

describe('with SENTRY_DSN set', () => {
  beforeEach(() => {
    envelopes.length = 0;
    ipBlockedError = null;
  });

  afterAll(async () => {
    await Sentry.close(2_000);
    // Leave the process as the other suites expect it: no Sentry handlers.
    for (const name of ['uncaughtException', 'unhandledRejection'] as const) {
      for (const listener of process.listeners(name)) {
        if (!listenersBefore[name].includes(listener)) process.removeListener(name, listener);
      }
    }
    restoreDsn();
  });

  test('a forced route error sends exactly one scrubbed event', async () => {
    expect(started).toBe(true);
    ipBlockedError = new Error(
      `upstream failed for ${LEAKY} (${EMAIL}): {"text":"${TRANSCRIPT}"}`,
    );

    const res = await server.fetch(
      new Request(`http://localhost/usage?account_key=${LEAKY}&email=${encodeURIComponent(EMAIL)}`, {
        headers: {
          Authorization: `Bearer ${LEAKY}`,
          'X-Forwarded-For': '203.0.113.7',
          'Fly-Client-IP': '203.0.113.7',
        },
      }),
    );
    expect(res.status).toBe(500);
    const body = (await res.json()) as { error_id: string };
    await Sentry.flush(2_000);

    const events = capturedEvents();
    expect(events).toHaveLength(1);
    const event = events[0]!;
    const serialized = JSON.stringify(envelopes);

    // Nothing private, anywhere in what left.
    expect(serialized).not.toContain(LEAKY);
    expect(serialized.toLowerCase()).not.toContain(LEAKY.toLowerCase());
    expect(serialized).not.toContain(EMAIL);
    expect(serialized).not.toContain(encodeURIComponent(EMAIL));
    expect(serialized).not.toContain(TRANSCRIPT);
    expect(serialized).not.toContain('203.0.113.7');

    // Only the allow-listed fields.
    expect(event.request).toBeUndefined();
    expect(event.user).toBeUndefined();
    expect(event.breadcrumbs).toBeUndefined();
    expect(event.extra).toBeUndefined();
    expect(event.server_name).toBeUndefined();
    const tags = event.tags as Record<string, string>;
    expect(Object.keys(tags).every((name) => (ALLOWED_TAGS as readonly string[]).includes(name))).toBe(true);
    expect(tags.errorId).toBe(body.error_id);
    expect(tags.route).toBe('/usage');
    expect(tags.method).toBe('GET');

    // Still useful: the type, a redacted message and the stack.
    const exception = (event.exception as { values: { type: string; value: string; stacktrace?: { frames: unknown[] } }[] }).values[0]!;
    expect(exception.type).toBe('Error');
    expect(exception.value).toContain('upstream failed for <redacted-license-key>');
    expect(exception.value).toContain('<redacted-email>');
    expect(exception.stacktrace?.frames.length).toBeGreaterThan(0);
  });

  test('the same route error twice sends two events, one per request', async () => {
    const fail = () =>
      server.fetch(new Request('http://localhost/usage', { headers: { 'X-Forwarded-For': '203.0.113.7' } }));
    // Built side by side, so both carry the same message AND the same stack.
    for (const error of [1, 2].map(() => new Error('upstream failed'))) {
      ipBlockedError = error;
      expect((await fail()).status).toBe(500);
    }
    await Sentry.flush(2_000);
    expect(capturedEvents()).toHaveLength(2);
  });

  test('a request that succeeds sends nothing', async () => {
    const res = await server.fetch(new Request('http://localhost/health'));
    expect(res.status).toBe(200);
    await Sentry.flush(2_000);
    expect(capturedEvents()).toHaveLength(0);
  });

  for (const outcome of ['http', 'network', 'accepted', 'accepted with malformed JSON']) {
    test(`credit deduction: ${outcome} sends one event only for a failed write`, async () => {
      const { deductCredits, logDeductionFailure } = await import('../middleware/credits');
      const original = { fetch: globalThis.fetch, warn: console.warn, log: console.log };
      const marker = 'private-fixture';
      const lines: unknown[][] = [];
      const write = mock(async () => {
        if (outcome === 'network') throw Object.assign(new Error(marker), { code: marker });
        if (outcome === 'http') return Response.json({ error: marker }, { status: 503 });
        return outcome === 'accepted' ? Response.json({}) : new Response(marker);
      });
      globalThis.fetch = write as unknown as typeof fetch;
      console.warn = console.log = (...args: unknown[]) => { lines.push(args); };
      try {
        const onFailure = mock(logDeductionFailure('fixture', performance.now(), '/transcribe'));
        const auth = { identifier: marker, licenseKey: marker, credits: 20 };
        const result = deductCredits(auth, 0, { text: marker }, { exactCredits: 10, onFailure });
        expect(await result.credits).toBe(10);
        expect(await result.recorded).toBe(10);
        await Sentry.flush(2_000);
        expect(write).toHaveBeenCalledTimes(1);
        const failed = !outcome.startsWith('accepted');
        expect(onFailure).toHaveBeenCalledTimes(failed ? 1 : 0);
        const events = capturedEvents();
        expect(events).toHaveLength(failed ? 1 : 0);
        if (failed) expect(events[0]!.tags).toMatchObject({ method: 'POST', route: '/api/license/credits' });
        expect(JSON.stringify([lines, envelopes]).includes(marker)).toBe(false);
      } finally {
        globalThis.fetch = original.fetch;
        console.warn = original.warn;
        console.log = original.log;
      }
    });
  }

  // #3254: our account with an upstream is out of credits. Each vendor body is
  // sent through the real adapter; only `fetch` is swapped.
  describe('an upstream provider out of credits', () => {
    const HOUR_MS = 60 * 60 * 1000;
    const AUDIO = new ArrayBuffer(1024);
    const ELEVENLABS_BODY = '{"detail":{"code":"quota_exceeded","message":"You have 0 credits remaining.","status":"quota_exceeded"}}';
    const ANTHROPIC_BODY = '{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits."}}';
    const PAYLOAD = {
      messages: [{ role: 'system', content: 'Fix it.' }, { role: 'user', content: TRANSCRIPT }],
      temperature: 0,
    } as unknown as Parameters<typeof requestAnthropicChat>[0];

    const originalFetch = globalThis.fetch;
    let now = Date.now();
    let restoreKeys: (() => void)[] = [];

    beforeEach(() => {
      // Past every limit an earlier test may have spent.
      now += 2 * HOUR_MS;
      setSystemTime(new Date(now));
      restoreKeys = [
        'ELEVENLABS_API_KEY', 'ANTHROPIC_API_KEY', 'OPENAI_API_KEY', 'CEREBRAS_API_KEY', 'GROQ_API_KEY',
        'AZURE_SPEECH_KEY_EASTUS', 'SONIOX_API_KEY', 'GEMINI_API_KEY',
      ].map((name) => stubEnv(name, 'test-key'));
    });

    afterEach(() => {
      globalThis.fetch = originalFetch;
      for (const restore of restoreKeys) restore();
      setSystemTime();
    });

    const upstream = (status: number, body: string) => {
      globalThis.fetch = mock(async () => new Response(body, { status })) as unknown as typeof fetch;
    };
    const failed = async (call: Promise<unknown>): Promise<Error & { status?: number }> => {
      const error = await call.then(() => undefined, (e: unknown) => e);
      expect(error).toBeInstanceOf(Error);
      return error as Error;
    };
    const elevenLabs = () => failed(transcribeWithProvider('elevenlabs', AUDIO, 'audio/wav'));
    const anthropic = () => failed(requestAnthropicChat(PAYLOAD, 'req-1'));
    const sent = async () => {
      await Sentry.flush(2_000);
      return capturedEvents();
    };

    test('a capture made with no DSN did not spend the hourly limit', async () => {
      setSystemTime(new Date(NO_DSN_CAPTURE_AT + 1));
      captureOutOfCredits('stt', 'mistral', 'payment_required');
      expect(await sent()).toHaveLength(1);
    });

    test('ElevenLabs 401 quota_exceeded sends one event an hour', async () => {
      upstream(401, ELEVENLABS_BODY);
      await elevenLabs();
      const [event, ...rest] = await sent();
      expect(rest).toHaveLength(0);
      expect(event).toMatchObject({
        message: 'STT provider out of credits: elevenlabs (quota_exceeded)',
        level: 'error',
        fingerprint: ['provider-out-of-credits', 'stt', 'elevenlabs', 'quota_exceeded'],
        tags: { surface: 'stt', provider: 'elevenlabs', reason: 'quota_exceeded' },
      });

      setSystemTime(new Date(now + HOUR_MS - 1));
      await elevenLabs();
      expect(await sent()).toHaveLength(1);

      setSystemTime(new Date(now + HOUR_MS));
      await elevenLabs();
      expect(await sent()).toHaveLength(2);
    });

    test('Anthropic 400 credit balance sends one event an hour, and the error is unchanged', async () => {
      upstream(400, ANTHROPIC_BODY);
      const error = await anthropic();
      expect(error.message).toBe('Anthropic API error: 400 invalid_request_error');
      expect(error).toMatchObject({ status: 400, quotaExhausted: 'credits_exhausted' });
      await anthropic();
      const events = await sent();
      expect(events).toHaveLength(1);
      expect(events[0]).toMatchObject({
        message: 'LLM provider out of credits: anthropic (credits_exhausted)',
        tags: { surface: 'llm', provider: 'anthropic', reason: 'credits_exhausted' },
      });

      setSystemTime(new Date(now + HOUR_MS));
      await anthropic();
      expect(await sent()).toHaveLength(2);
    });

    test.each([
      ['openai', 429, '{"error":{"message":"You exceeded your current quota.","type":"insufficient_quota","code":"insufficient_quota"}}', 'insufficient_quota'],
      ['openai', 429, '{"error":{"type":"billing","code":"credit_balance_exhausted"}}', 'credits_exhausted'],
      ['openai', 429, '{"error":{"code":"project_spend_limit_exceeded"}}', 'spend_limit_reached'],
      ['cerebras', 402, '', 'payment_required'],
      ['groq', 400, '{"error":{"message":"Blocked.","code":"blocked_api_access"}}', 'spend_limit_reached'],
      ['gemini', 429, '{"error":{"code":429,"message":"Your prepayment credits are depleted. Please go to AI Studio","status":"RESOURCE_EXHAUSTED"}}', 'credits_exhausted'],
    ] as const)('LLM %s %i %s is reported', async (provider, status, body, reason) => {
      upstream(status, body);
      const error = await failed(requestOpenAICompatibleChat(provider, PAYLOAD, 'req-1', 'm'));
      expect(error.status).toBe(status);
      expect((await sent()).map((event) => event.message)).toEqual([`LLM provider out of credits: ${provider} (${reason})`]);
    });

    test.each([
      [400, '{"type":"error","error":{"type":"invalid_request_error","message":"You have reached your specified workspace API usage limits. You will regain access on 2027-01-01."}}'],
      [429, '{"type":"error","error":{"type":"rate_limit_error","message":"You have reached your API usage limits","details":{"error_code":"enforced_spend_limit_reached"}}}'],
    ])('Anthropic %i spend limit is reported', async (status, body) => {
      upstream(status, body);
      await anthropic();
      expect((await sent()).map((event) => event.message)).toEqual(['LLM provider out of credits: anthropic (spend_limit_reached)']);
    });

    test('the same vendor on both surfaces is two alerts', async () => {
      captureOutOfCredits('stt', 'groq', 'spend_limit_reached');
      captureOutOfCredits('llm', 'groq', 'spend_limit_reached');
      expect(await sent()).toHaveLength(2);
    });

    test('a plain 402 with no marker is reported, whether or not the adapter fails over on it', async () => {
      const policy = { label: 'Test', authMessage: 'bad key' };
      const at402 = () => new Response('', { status: 402 });
      await providerHttpError('deepgram', at402(), 0, {}, { ...policy, failoverOn402: true });
      await providerHttpError('meta', at402(), 0, {}, policy);
      expect((await sent()).map((event) => event.message).sort()).toEqual([
        'STT provider out of credits: deepgram (payment_required)',
        'STT provider out of credits: meta (payment_required)',
      ]);
    });

    test('Azure: a terminal 402 is reported; a 403 only when its body says out of credits', async () => {
      const azure = () => failed(transcribeWithAzureMai(new ArrayBuffer(10), 'audio/wav'));
      upstream(403, '{"error":{"code":"Forbidden","message":"The subscription is disabled."}}');
      expect((await azure()).message).toBe('Azure Speech subscription is disabled or out of quota');
      expect(await sent()).toHaveLength(0);

      upstream(402, '');
      expect((await azure()).message).toBe('Azure Speech account has insufficient funds');
      expect((await sent()).map((event) => event.message)).toEqual(['STT provider out of credits: azure-mai (payment_required)']);

      setSystemTime(new Date(now + HOUR_MS));
      upstream(403, '{"error":{"code":"quota_exceeded"}}');
      expect((await azure()).message).toBe('Azure Speech subscription is disabled or out of quota');
      expect((await sent()).at(-1)?.message).toBe('STT provider out of credits: azure-mai (quota_exceeded)');
    });

    test('AssemblyAI 400 negative balance is reported and is still an input rejection', async () => {
      const body = '{"error":"Your current account balance is negative. Please top up to continue using the API."}';
      const error = await providerHttpError('assemblyai', new Response(body, { status: 400 }), 0, {}, { label: 'AssemblyAI', authStatuses: [] });
      expect(error.name).toBe('ProviderInputError');
      expect((await sent()).map((event) => event.message)).toEqual(['STT provider out of credits: assemblyai (credits_exhausted)']);
    });

    test('a Soniox job that fails on our balance is reported', async () => {
      globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => Response.json(
        init?.method === 'GET' ? { status: 'failed', error_type: 'organization_balance_exhausted' } : { id: 'x1' },
      )) as unknown as typeof fetch;
      const error = await failed(transcribeWithSoniox(AUDIO, 'audio/wav'));
      expect(error).toMatchObject({
        message: 'Soniox unavailable: async job failed: organization_balance_exhausted',
        kind: 'quota_exhausted',
      });
      expect((await sent()).map((event) => event.message)).toEqual(['STT provider out of credits: soniox (credits_exhausted)']);
    }, 10_000);

    test('a Gemini live session closed on our balance is reported; the client event is unchanged', async () => {
      const other = parseGeminiLiveClose(1011, 'Internal error encountered.');
      expect(await sent()).toHaveLength(0);
      expect(parseGeminiLiveClose(1011, 'Your prepayment credits are depleted. Please go to AI Studio')).toEqual(other);
      expect((await sent()).map((event) => event.message)).toEqual(['STT provider out of credits: gemini-transcribe (credits_exhausted)']);
    });

    test('an ordinary 401, 429 or 400 sends nothing', async () => {
      for (const [status, body] of [
        [401, '{"detail":{"status":"invalid_api_key"}}'],
        [429, '{"error":{"type":"rate_limit_error","message":"Too many requests","code":"rate_limit_exceeded"}}'],
        [429, '{"error":{"code":429,"status":"RESOURCE_EXHAUSTED","message":"You exceeded your current quota, please check your plan and billing details."}}'],
        [400, '{"error":{"type":"invalid_request_error","message":"max_tokens: must be positive"}}'],
      ] as const) {
        upstream(status, body);
        await elevenLabs();
        await anthropic();
        await failed(requestOpenAICompatibleChat('gemini', PAYLOAD, 'req-1', 'm'));
      }
      expect(await sent()).toHaveLength(0);
    });

    test('a 400 that quotes a user saying the vendor\'s words sends nothing', async () => {
      upstream(400, JSON.stringify({ error: { message: `bad input: ${JSON.stringify({ message: 'Your credit balance is too low to access it' })}` } }));
      await anthropic();
      expect(await sent()).toHaveLength(0);
    });

    test('a body that quotes a transcript, a key and an email leaks none of it', async () => {
      upstream(401, `{"detail":{"code":"quota_exceeded","message":"${TRANSCRIPT} ${LEAKY} ${EMAIL}"}}`);
      await elevenLabs();
      upstream(429, `{"error":{"code":"insufficient_quota","message":"${TRANSCRIPT} ${LEAKY} ${EMAIL}"}}`);
      await failed(requestOpenAICompatibleChat('openai', PAYLOAD, 'req-1', 'm'));
      expect(await sent()).toHaveLength(2);
      const serialized = JSON.stringify(envelopes);
      for (const secret of [TRANSCRIPT, LEAKY, EMAIL, 'test-key']) expect(serialized).not.toContain(secret);
      for (const event of capturedEvents()) {
        expect(Object.keys(event.tags as object).every((name) => (ALLOWED_TAGS as readonly string[]).includes(name))).toBe(true);
      }
    });

    test('a provider id no registry knows is sent as "other", never as given', async () => {
      captureOutOfCredits('stt', TRANSCRIPT, 'payment_required');
      expect((await sent()).map((event) => event.message)).toEqual(['STT provider out of credits: other (payment_required)']);
      expect(JSON.stringify(envelopes)).not.toContain(TRANSCRIPT);
    });
  });
});

describe('scrubMessage', () => {
  test('cuts keys, emails and bearer tokens by format', () => {
    const out = scrubMessage(`key hw-ab12-cd34-ef56-gh78 for ${EMAIL} with Bearer abc.def-123`);
    expect(out).toBe('key <redacted-license-key> for <redacted-email> with Bearer <redacted>');
  });

  test('cuts a double-quoted value, such as a transcript a provider echoed', () => {
    const out = scrubMessage(`provider said "${TRANSCRIPT}"`);
    expect(out).toBe('provider said "<redacted>"');
  });

  test('cuts a serialized provider body that could quote a transcript', () => {
    expect(scrubMessage(`Deepgram 500: {"results":"${TRANSCRIPT}"}`)).not.toContain(TRANSCRIPT);
  });
});

describe('scrubEvent', () => {
  test('keeps only the allow-list', () => {
    const out = scrubEvent({
      type: undefined,
      event_id: 'e1',
      server_name: 'fly-machine-host',
      user: { ip_address: '203.0.113.7', email: EMAIL },
      request: { url: `http://x/usage?account_key=${LEAKY}`, headers: { authorization: 'x' } },
      breadcrumbs: [{ message: TRANSCRIPT }],
      extra: { body: TRANSCRIPT },
      contexts: { runtime: { name: 'bun' }, os: { name: 'linux' }, app: { app_memory: 1 } },
      tags: { region: 'nrt', licenseKey: LEAKY },
      exception: {
        values: [{
          type: 'Error',
          value: `bad key ${LEAKY}`,
          stacktrace: { frames: [{ filename: '/app/src/x.ts', function: 'f', lineno: 1, vars: { transcript: TRANSCRIPT }, context_line: TRANSCRIPT }] },
        }],
      },
    });
    const serialized = JSON.stringify(out);
    expect(serialized).not.toContain(LEAKY);
    expect(serialized).not.toContain(EMAIL);
    expect(serialized).not.toContain(TRANSCRIPT);
    expect(serialized).not.toContain('fly-machine-host');
    expect(out.tags).toEqual({ region: 'nrt' });
    expect(out.contexts).toEqual({ runtime: { name: 'bun' } });
    expect(out.exception?.values?.[0]?.stacktrace?.frames?.[0]).toEqual({
      filename: '/app/src/x.ts', module: undefined, function: 'f', lineno: 1, colno: undefined, in_app: undefined,
    });
  });
});
