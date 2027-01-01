import { afterEach, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { Hono } from 'hono';
import { creditsForCost } from '../lib/cost-calculator';
import * as models from '../lib/llm-models';
import { saveEnv, stubEnv } from '../test-support/env';

// A valid, well-funded licensed user so auth + credit checks pass entirely
// in-memory (no network) and the route reaches the LLM provider chain.
let cachedLicense: { isValid: boolean; credits: number; cachedAt: string } | null = {
  isValid: true,
  credits: 1000,
  cachedAt: 'cached',
};

// The abuse gate. Default off so every existing suite reaches the LLM chain;
// the one suite that exercises the block flips it and resets it afterwards.
let ipBlocked = false;
const cacheReads: string[] = [];

mock.module('../lib/redis', () => ({
  // mock.module is process-wide in bun, so an incomplete redis mock here breaks
  // any OTHER suite in the run whose module graph reaches lib/google-auth's
  // static `import { redis }` — transcribe.test.ts failed to load at all,
  // silently, for exactly this reason. Keep the export even though nothing here
  // uses it.
  redis: {},
  isIPBlocked: async () => ipBlocked,
  getCachedLicense: async (licenseKey: string) => {
    cacheReads.push(licenseKey);
    return cachedLicense;
  },
  cacheLicense: async () => {},
}));

const { postProcessRoute } = await import('./post-process');
const { drainPendingDeductions } = await import('../middleware/credits');

const originalFetch = globalThis.fetch;
afterEach(saveEnv('CEREBRAS_API_KEY'));
afterEach(saveEnv('GROQ_API_KEY'));

function usage(promptTokens = 50, completionTokens = 20) {
  return { prompt_tokens: promptTokens, completion_tokens: completionTokens, total_tokens: promptTokens + completionTokens };
}

function chatCompletion(content: string, finishReason = 'stop') {
  return {
    choices: [{ message: { content }, finish_reason: finishReason }],
    usage: usage(),
  };
}

function buildApp(): Hono {
  const app = new Hono();
  app.post('/post-process', postProcessRoute);
  return app;
}

// A `new Request` built in-process carries no Content-Length, but every real
// client's JSON POST does, and the route requires it (the pre-parse size gate).
function jsonRequest(raw: string, headers: Record<string, string> = {}): Request {
  return new Request('http://localhost/post-process', {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'Content-Length': String(Buffer.byteLength(raw)),
      ...headers,
    },
    body: raw,
  });
}

function postProcessRequest(body: Record<string, unknown>, headers: Record<string, string> = {}): Request {
  return jsonRequest(JSON.stringify(body), headers);
}

// Default fetch mock: any request to the license credits-recording endpoint
// (fired-and-forgotten by deductCredits) succeeds quietly so it doesn't spam
// "Unexpected fetch" noise across tests that don't care about billing.
// A handler may take the outgoing RequestInit when it needs to assert on the
// body we sent (the billing suite reads the credit-deduction payload).
function withProviders(handlers: Record<string, (init: RequestInit) => Response | Promise<Response>>) {
  globalThis.fetch = mock(async (input: RequestInfo | URL, init: RequestInit = {}) => {
    const url = String(input);

    for (const [match, handler] of Object.entries(handlers)) {
      if (url.includes(match)) {
        return handler(init);
      }
    }

    if (url.includes('/api/license/credits')) {
      return Response.json({ credits_remaining: 999 });
    }

    throw new Error(`Unexpected fetch: ${url}`);
  }) as unknown as typeof fetch;
}

describe('postProcessRoute validation', () => {
  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    cacheReads.length = 0;
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    process.env.GROQ_API_KEY = 'test-groq-key';
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  test('rejects a non-JSON Content-Type with 400', async () => {
    const response = await buildApp().fetch(
      new Request('http://localhost/post-process', {
        method: 'POST',
        headers: { 'Content-Type': 'text/plain' },
        body: 'hello',
      })
    );

    expect(response.status).toBe(400);
  });

  test('accepts an uppercase JSON Content-Type such as Application/JSON (#2326)', async () => {
    // A body with no "text" gets past the Content-Type gate only if the gate
    // reads the media type case-insensitively; it then fails on the field.
    const response = await buildApp().fetch(
      postProcessRequest({ prompt: 'fix grammar', account_key: 'lk' }, { 'Content-Type': 'Application/JSON' })
    );
    const body = await response.json() as { error: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Missing field');
  });

  test('echoes the Content-Type as sent when it is not JSON', async () => {
    const response = await buildApp().fetch(
      new Request('http://localhost/post-process', {
        method: 'POST',
        headers: { 'Content-Type': 'Text/Plain' },
        body: 'hello',
      })
    );
    const body = await response.json() as { error: string; received: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Invalid Content-Type');
    expect(body.received).toBe('Text/Plain');
  });

  test('rejects a missing "text" field with 400', async () => {
    const response = await buildApp().fetch(postProcessRequest({ prompt: 'fix grammar', account_key: 'lk' }));
    const body = await response.json() as { error: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Missing field');
  });

  test('rejects text over the max length with 400 before any auth/LLM work', async () => {
    const response = await buildApp().fetch(
      postProcessRequest({ text: 'a'.repeat(100001), prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { error: string; max_length: number; actual_length: number };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Text too long');
    expect(body.max_length).toBe(100000);
    expect(body.actual_length).toBe(100001);
  });

  test('rejects a missing "prompt" field with 400', async () => {
    const response = await buildApp().fetch(postProcessRequest({ text: 'hello wrld', account_key: 'lk' }));
    const body = await response.json() as { error: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Missing field');
  });

  test('rejects a request with no license key with 401 before touching any LLM provider', async () => {
    withProviders({});

    const response = await buildApp().fetch(postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar' }));

    expect(response.status).toBe(401);
  });

  test('rejects a request from an under-funded account with 402 before touching any LLM provider', async () => {
    cachedLicense = { isValid: true, credits: 0.1, cachedAt: 'cached' };
    withProviders({});

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );

    expect(response.status).toBe(402);
  });

  test.each([
    [1.5, 1_900_000, 402],
    [1000, 1_900_000, 400],
    [1.5, 100_000, 402],
    [1000, 100_001, 400],
    [1000, 100_000, 200],
  ])('balance %d and %d prompt characters return %d before any unaffordable call', async (credits, length, status) => {
    cachedLicense = { isValid: true, credits, cachedAt: 'cached' };
    const restore = stubEnv('GEMINI_API_KEY', 'test-key');
    const calls: string[] = [];
    withProviders({
      'generativelanguage': () => { calls.push('gemini'); return Response.json(chatCompletion('Hello.')); },
      '/api/license/credits': () => { calls.push('charge'); return Response.json({ credits_remaining: 0 }); },
    });
    try {
      const response = await buildApp().fetch(postProcessRequest(
        { text: 'hello', prompt: 'a'.repeat(length), account_key: 'lk' }, { 'X-LLM-Provider': 'gemini' },
      ));
      await drainPendingDeductions(2000);
      expect(response.status).toBe(status);
      expect(calls).toEqual(status === 200 ? ['gemini', 'charge'] : []);
    } finally {
      restore();
    }
  });

  test.each<[string, string, number]>([
    ['gemini', 'prompt', 60], // 100k input tokens cost 75 credits.
    ['gemini', 'text', 60], // 20k input + 20k output cost 90 credits.
    ['anthropic', 'prompt', 30], // The transcript pushes the input above the 100k tier boundary.
  ])('refuses an unaffordable %s CJK %s before calling upstream', async (provider, field, credits) => {
    cachedLicense = { isValid: true, credits, cachedAt: 'cached' };
    const text = field === 'text' ? '文'.repeat(20_000) : 'hello';
    const prompt = field === 'prompt' ? '文'.repeat(100_000) : 'fix';
    const restore = stubEnv(`${provider.toUpperCase()}_API_KEY`, 'test-key');
    withProviders({
      'generativelanguage': () => Response.json(chatCompletion('Hello.')),
      'api.anthropic.com': () => Response.json({
        content: [{ type: 'text', text: 'Hello.' }], usage: { input_tokens: 100_010, output_tokens: 2 },
      }),
    });
    try {
      const response = await buildApp().fetch(postProcessRequest(
        { text, prompt, account_key: 'lk' }, { 'X-LLM-Provider': provider },
      ));
      expect(response.status).toBe(402);
      expect(globalThis.fetch).not.toHaveBeenCalled();
    } finally {
      restore();
    }
  });

  test('reserves the correction as well as the transcript at the selected model rate', async () => {
    cachedLicense = { isValid: true, credits: 1.5, cachedAt: 'cached' };
    const restoreGemini = stubEnv('GEMINI_API_KEY', 'test-key');
    const restoreOpenAI = stubEnv('OPENAI_API_KEY', 'test-key');
    withProviders({
      'generativelanguage': () => Response.json(chatCompletion('Hello.')),
      'api.openai.com': () => Response.json(chatCompletion('Hello.')),
    });
    try {
      const request = (provider: string, model: string) => postProcessRequest(
        { text: 'a'.repeat(4000), prompt: 'fix', account_key: 'lk' },
        { 'X-LLM-Provider': provider, 'X-LLM-Model': model },
      );
      expect((await buildApp().fetch(request('gemini', 'gemini-3.8-flash'))).status).toBe(402);
      // A retired id reserves at the rate of the model that serves it.
      expect((await buildApp().fetch(request('gemini', 'gemini-2.5-flash-lite'))).status).toBe(402);
      expect((await buildApp().fetch(request('openai', 'gpt-6-luna'))).status).toBe(200);
    } finally {
      restoreGemini();
      restoreOpenAI();
    }
  });

  test('accepts the legacy license_key field as an alias for account_key', async () => {
    withProviders({
      'api.cerebras.ai': () => Response.json(chatCompletion('hello world')),
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', license_key: 'lk' })
    );

    expect(response.status).toBe(200);
  });

  test('account_key wins over the legacy license_key when both are sent', async () => {
    let cerebrasCalls = 0;
    withProviders({
      'api.cerebras.ai': () => {
        cerebrasCalls += 1;
        return Response.json(chatCompletion('hello world'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({
        text: 'hello wrld',
        prompt: 'fix grammar',
        account_key: 'canonical-credential',
        license_key: 'legacy-credential',
      })
    );

    expect(response.status).toBe(200);
    expect(cerebrasCalls).toBe(1);
    expect(cacheReads).toEqual(['canonical-credential']);
  });
});

describe('postProcessRoute LLM provider chain', () => {
  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    process.env.GROQ_API_KEY = 'test-groq-key';
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  test('returns the corrected text and billing headers from the default (cerebras) provider', async () => {
    withProviders({
      'api.cerebras.ai': () => Response.json(chatCompletion('Hello world.')),
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string; cost: { usd: number; credits: number } };

    expect(response.status).toBe(200);
    expect(body.corrected).toBe('Hello world.');
    expect(response.headers.get('X-LLM-Provider')).toBe('cerebras-gpt-oss-120b');
    expect(Number(response.headers.get('X-Credits-Used'))).toBeGreaterThan(0);
    expect(body.cost.credits).toBeGreaterThan(0);
  });

  test('a silent primary that uses the 180 s budget leaves no fallback or charge', async () => {
    const calls: string[] = [];
    withProviders({
      'api.cerebras.ai': ({ signal }) => {
        calls.push('primary');
        return new Promise<Response>((_, reject) => {
          signal!.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError')));
        });
      },
      'api.groq.com': () => { calls.push('fallback'); return Response.json(chatCompletion('Late.')); },
      '/api/license/credits': () => { calls.push('charge'); return Response.json({ credits_remaining: 0 }); },
    });
    const realTimer = globalThis.setTimeout;
    const spy = spyOn(globalThis, 'setTimeout').mockImplementation(((
      callback: () => void, ms: number, ...args: unknown[]
    ) => realTimer(callback, ms === 180_000 ? 0 : ms, ...args)) as unknown as typeof setTimeout);
    try {
      const response = await buildApp().fetch(postProcessRequest({
        text: 'hello world '.repeat(2000), prompt: 'fix', account_key: 'lk',
      }));
      await drainPendingDeductions(2000);
      expect(calls).toEqual(['primary']);
      expect(response.status).toBe(504);
    } finally {
      spy.mockRestore();
    }
  });

  test.each(['primary', 'fallback', 'leakage'])('disconnect during %s stops further calls and billing', async (stage) => {
    const controller = new AbortController();
    const calls: string[] = [];
    let activeSignal: AbortSignal | null | undefined;
    withProviders({
      'api.cerebras.ai': ({ signal }) => {
        activeSignal = signal;
        calls.push('primary');
        if (stage === 'primary') controller.abort();
        if (stage === 'leakage') return Response.json(chatCompletion('--TRANSCRIPT--'));
        return new Response('down', { status: 503 });
      },
      'api.groq.com': ({ signal }) => {
        activeSignal = signal;
        calls.push(stage);
        controller.abort();
        return Response.json(chatCompletion('Late.'));
      },
      '/api/license/credits': () => { calls.push('charge'); return Response.json({ credits_remaining: 0 }); },
    });
    const request = postProcessRequest({ text: 'hello', prompt: 'fix', account_key: 'lk' });
    const response = await buildApp().fetch(new Request(request, { signal: controller.signal }));
    await drainPendingDeductions(2000);
    expect(calls).toEqual(stage === 'primary' ? ['primary'] : ['primary', stage]);
    expect(activeSignal?.aborted).toBe(true);
    expect(response.ok).toBe(false);
  });

  test('falls back to groq when cerebras fails with a 5xx', async () => {
    let groqCalled = false;
    withProviders({
      'api.cerebras.ai': () => new Response('server error', { status: 500 }),
      'api.groq.com': () => {
        groqCalled = true;
        return Response.json(chatCompletion('Hello from groq.'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string };

    expect(groqCalled).toBe(true);
    expect(response.status).toBe(200);
    expect(body.corrected).toBe('Hello from groq.');
    expect(response.headers.get('X-LLM-Provider')).toBe('groq-gpt-oss-120b');
  });

  // #1565: a Cerebras 429 ended the request with a 500 (llm_failed_no_fallback)
  // because shouldFallback() took a 5xx only. Groq has its own rate limit, so
  // the fallback does fix a Cerebras 429.
  test('falls back to groq when cerebras rate-limits with a 429', async () => {
    let cerebrasCalls = 0;
    let groqCalls = 0;
    withProviders({
      'api.cerebras.ai': () => {
        cerebrasCalls += 1;
        return new Response('rate limited', { status: 429 });
      },
      'api.groq.com': () => {
        groqCalls += 1;
        return Response.json(chatCompletion('Hello from groq.'));
      },
    });
    const logSpy = spyOn(console, 'log').mockImplementation(() => {});

    try {
      const response = await buildApp().fetch(
        postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
      );
      const body = await response.json() as { corrected: string };

      expect(response.status).toBe(200);
      expect(body.corrected).toBe('Hello from groq.');
      expect(response.headers.get('X-LLM-Provider')).toBe('groq-gpt-oss-120b');
      // cerebras keeps 0 same-provider retries: one 429, then straight to groq.
      expect(cerebrasCalls).toBe(1);
      expect(groqCalls).toBe(1);

      const events = logSpy.mock.calls
        .map((call) => String(call[0]))
        .filter((raw) => raw.startsWith('{') && raw.includes('"event":"post_process.'))
        .map((raw) => JSON.parse(raw) as Record<string, unknown>);
      const fallbackStart = events.filter((line) => line.event === 'post_process.llm_fallback_start');
      expect(fallbackStart).toHaveLength(1);
      expect(fallbackStart[0]).toMatchObject({ requestedProvider: 'cerebras', provider: 'groq' });
      expect(events.some((line) => line.reason === 'llm_failed_no_fallback')).toBe(false);
    } finally {
      logSpy.mockRestore();
    }
  });

  // #1568: groq keeps 3 same-provider retries, but a 429 from the requested
  // provider skips them (1 s + 2 s + 4 s of waiting on a vendor that just said
  // no) and goes straight to the fallback.
  test('a groq 429 falls over to cerebras at once, with exactly 1 groq call', async () => {
    let groqCalls = 0;
    let cerebrasCalls = 0;
    withProviders({
      'api.groq.com': () => {
        groqCalls += 1;
        return new Response('rate limited', { status: 429 });
      },
      'api.cerebras.ai': () => {
        cerebrasCalls += 1;
        return Response.json(chatCompletion('Hello from cerebras.'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest(
        { text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' },
        { 'X-LLM-Provider': 'groq' }
      )
    );
    const body = await response.json() as { corrected: string };

    expect(response.status).toBe(200);
    expect(body.corrected).toBe('Hello from cerebras.');
    expect(response.headers.get('X-LLM-Provider')).toBe('cerebras-gpt-oss-120b');
    expect(groqCalls).toBe(1);
    expect(cerebrasCalls).toBe(1);
  });

  // #1568 decision 2: the fallback has no provider after it, so a 429 from the
  // fallback keeps its same-provider retries (groq: 1 attempt + 3 retries).
  test('a 429 from the fallback provider keeps its same-provider retries', async () => {
    let cerebrasCalls = 0;
    let groqCalls = 0;
    withProviders({
      'api.cerebras.ai': () => {
        cerebrasCalls += 1;
        return new Response('rate limited', { status: 429 });
      },
      'api.groq.com': () => {
        groqCalls += 1;
        return new Response('rate limited', { status: 429 });
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );

    expect(response.status).toBe(500);
    expect(cerebrasCalls).toBe(1);
    expect(groqCalls).toBe(4);
    // Real exponential backoff on the groq fallback (1 s + 2 s + 4 s).
  }, 15000);

  test('returns 500 without falling back when the primary provider fails with a 4xx other than 429', async () => {
    let groqCalled = false;
    withProviders({
      'api.cerebras.ai': () => new Response('bad request', { status: 400 }),
      'api.groq.com': () => {
        groqCalled = true;
        return Response.json(chatCompletion('should not be reached'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );

    expect(response.status).toBe(500);
    expect(groqCalled).toBe(false);
  });

  // The vendors' own out-of-credits replies, on the statuses they really use.
  // One call to the empty account, no same-provider retry, one charge at the
  // fallback's price.
  const OUT_OF_CREDITS = [
    { provider: 'cerebras', host: 'api.cerebras.ai', status: 402, body: '', reason: 'payment_required', next: 'api.groq.com', servedBy: 'groq-gpt-oss-120b' },
    { provider: 'cerebras', host: 'api.cerebras.ai', status: 402, body: '{"code":"insufficient_quota"}', reason: 'insufficient_quota', next: 'api.groq.com', servedBy: 'groq-gpt-oss-120b' },
    { provider: 'gemini', host: 'generativelanguage.googleapis.com', status: 402, body: '', reason: 'payment_required', next: 'api.cerebras.ai', servedBy: 'cerebras-gpt-oss-120b' },
    {
      provider: 'anthropic', host: 'api.anthropic.com', status: 400, reason: 'credits_exhausted', next: 'api.cerebras.ai', servedBy: 'cerebras-gpt-oss-120b',
      body: JSON.stringify({ type: 'error', error: { type: 'invalid_request_error', message: 'Your credit balance is too low to access the Anthropic API.' } }),
    },
  ] as const;

  for (const { provider, host, status, body: upstreamBody, reason, next, servedBy } of OUT_OF_CREDITS) {
    test(`${provider} out of credits (${status}) goes to the fallback at once and is charged once`, async () => {
      const restoreEnvs = [stubEnv('GEMINI_API_KEY', 'test-gemini-key'), stubEnv('ANTHROPIC_API_KEY', 'test-anthropic-key')];
      let emptyCalls = 0;
      let fallbackCalls = 0;
      const charges: number[] = [];
      withProviders({
        [host]: () => {
          emptyCalls += 1;
          return new Response(upstreamBody, { status });
        },
        [next]: () => {
          fallbackCalls += 1;
          return Response.json(chatCompletion('Hello from the fallback.'));
        },
        '/api/license/credits': (init) => {
          charges.push((JSON.parse(String(init.body)) as { amount: number }).amount);
          return Response.json({ credits_remaining: 999 });
        },
      });
      const logSpy = spyOn(console, 'log').mockImplementation(() => {});
      try {
        const response = await buildApp().fetch(
          postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' }, { 'X-LLM-Provider': provider })
        );
        const body = await response.json() as { corrected: string; cost: { credits: number } };

        expect(response.status).toBe(200);
        expect(body.corrected).toBe('Hello from the fallback.');
        expect(response.headers.get('X-LLM-Provider')).toBe(servedBy);
        expect(emptyCalls).toBe(1);
        expect(fallbackCalls).toBe(1);
        await Bun.sleep(0);
        expect(charges).toEqual([body.cost.credits]);
        const line = logSpy.mock.calls
          .map((call) => String(call[0]))
          .find((raw) => raw.includes('"event":"post_process.llm_attempt_fail"'));
        expect(JSON.parse(line!)).toMatchObject({ provider, quotaExhausted: reason });
      } finally {
        logSpy.mockRestore();
        for (const restoreEnv of restoreEnvs) restoreEnv();
      }
    });
  }

  // The privacy policy names "run out of credits" only. A refused key, a bad
  // request, a spend limit and a reply that may mean one must not send the text
  // to a second provider.
  for (const [name, status, upstreamBody, provider = 'cerebras', host = 'api.cerebras.ai', next = 'api.groq.com'] of [
    ['a refused key', 401, '{"error":{"code":"invalid_api_key"}}'],
    ['a forbidden call', 403, '{"error":{"message":"forbidden"}}'],
    ['a bare 402 with no documented meaning', 402, '', 'groq', 'api.groq.com', 'api.cerebras.ai'],
    ['a Grok reply that covers credits and a spend limit', 403, '{"error":"Your team abc has either used all available credits or reached its monthly spending limit."}', 'grok', 'api.x.ai', 'api.anthropic.com'],
    ['a Grok refusal that quotes an out-of-credits text', 403, JSON.stringify({ error: 'refused: {"error":"Your team doesn\'t have any credits"}' }), 'grok', 'api.x.ai', 'api.anthropic.com'],
    ['a refused key that quotes an out-of-credits text', 401, '{"error":{"message":"bad input: my team does not have any credits"}}'],
    ['a 402 that names a spend limit', 402, '{"message":"Monthly spending limit reached"}'],
    ['a bad request that echoes another vendor\'s out-of-credits text', 400, '{"error":{"message":"Your credit balance is too low to access the clinic"}}'],
    ['a spend limit we set', 400, '{"error":{"code":"blocked_api_access"}}'],
    ['a bad request that quotes an out-of-credits text', 400, JSON.stringify({ error: { message: 'bad input: {"message":"Your credit balance is too low to access"}' } })],
  ] as const) {
    test(`${name} (${status}) does not go to the fallback`, async () => {
      const restoreEnvs = [stubEnv('XAI_API_KEY', 'test-xai-key'), stubEnv('ANTHROPIC_API_KEY', 'test-anthropic-key')];
      let firstCalled = false;
      let nextCalled = false;
      withProviders({
        [host]: () => {
          firstCalled = true;
          return new Response(upstreamBody, { status });
        },
        [next]: () => {
          nextCalled = true;
          return Response.json(chatCompletion('should not be reached'));
        },
      });
      try {
        const response = await buildApp().fetch(
          postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' }, { 'X-LLM-Provider': provider })
        );
        expect(response.status).toBe(500);
        expect(firstCalled).toBe(true);
        expect(nextCalled).toBe(false);
      } finally {
        for (const restoreEnv of restoreEnvs) restoreEnv();
      }
      // A refusal that is not surely "out of credits" keeps the provider's usual
      // retries, with real backoff (Groq: 1s+2s+4s).
    }, 10000);
  }

  test('both accounts out of credits: one call each, a 500 and no charge', async () => {
    const restoreEnvs = [stubEnv('XAI_API_KEY', 'test-xai-key'), stubEnv('ANTHROPIC_API_KEY', 'test-anthropic-key')];
    const calls: string[] = [];
    withProviders({
      'api.x.ai': () => {
        calls.push('grok');
        return new Response('{"error":"Your newly created team doesn\'t have any credits yet."}', { status: 403 });
      },
      'api.anthropic.com': () => {
        calls.push('anthropic');
        return new Response('{"error":{"message":"Your credit balance is too low to access the Anthropic API."}}', { status: 400 });
      },
      '/api/license/credits': () => { calls.push('charge'); return Response.json({ credits_remaining: 999 }); },
    });
    try {
      const response = await buildApp().fetch(
        postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' }, { 'X-LLM-Provider': 'grok' })
      );
      expect(response.status).toBe(500);
      await Bun.sleep(0);
      expect(calls).toEqual(['grok', 'anthropic']);
    } finally {
      for (const restoreEnv of restoreEnvs) restoreEnv();
    }
  });

  test('returns 500 when both the primary and fallback providers fail', async () => {
    withProviders({
      'api.cerebras.ai': () => new Response('server error', { status: 500 }),
      'api.groq.com': () => new Response('server error', { status: 500 }),
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { error: string };

    expect(response.status).toBe(500);
    expect(body.error).toBe('Post-processing failed');
    // The groq fallback retries 3x with real exponential backoff (1s+2s+4s)
    // before giving up, well past bun's default 5s per-test timeout.
  }, 10000);
});

describe('postProcessRoute completion evaluation', () => {
  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    process.env.GROQ_API_KEY = 'test-groq-key';
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  test.each([8_000, 30_000])('Groq handles a 100k correction with %i reasoning tokens', async (reasoning) => {
    const text = 'a'.repeat(100_000);
    const needed = 25_000 + reasoning;
    const charges: number[] = [];
    let limit = 0;
    withProviders({
      'api.groq.com': ({ body }) => {
        limit = JSON.parse(String(body)).max_completion_tokens;
        return Response.json({
          ...chatCompletion('Corrected.', needed > limit ? 'length' : 'stop'),
          usage: usage(25_000, Math.min(needed, limit)),
        });
      },
      '/api/license/credits': ({ body }) => {
        charges.push(JSON.parse(String(body)).amount);
        return Response.json({ credits_remaining: 900 });
      },
    });
    const logs = spyOn(console, 'log').mockImplementation(() => {});
    try {
      const response = await buildApp().fetch(postProcessRequest(
        { text, prompt: 'fix', account_key: 'lk' }, { 'X-LLM-Provider': 'groq' },
      ));
      await drainPendingDeductions(2000);
      expect(response.status).toBe(200);
      expect(limit).toBeGreaterThanOrEqual(33_000);
      expect(limit).toBeLessThan(55_000);
      const truncated = reasoning === 30_000;
      expect(await response.json()).toMatchObject({ corrected: truncated ? text : 'Corrected.' });
      const incomplete = logs.mock.calls.find(([line]) => String(line).includes('"state":"output_limit"'));
      if (truncated) {
        expect(charges).toEqual([]);
        expect(JSON.parse(String(incomplete?.[0]))).toMatchObject({ reason: 'length', fallbackToRaw: true, charged: false });
        expect(response.headers.get('X-Credits-Used')).toBe('0.0');
        expect(response.headers.get('X-Total-Cost-Usd')).toBe('0.000000');
      } else {
        expect(incomplete).toBeUndefined();
        expect(charges).toEqual([creditsForCost(models.computeLLMChatCost('groq', 'openai/gpt-oss-120b', usage(25_000, needed)))]);
      }
    } finally {
      logs.mockRestore();
    }
  });

  test.each([65_536, 65_537, 100_000])('routes a %i-token correction to a model that fits', async (length) => {
    const restore = stubEnv('GEMINI_API_KEY', 'test-key');
    const fits = length === 65_536;
    // Enough for Cerebras but not the skipped Gemini hold.
    if (length === 65_537) cachedLicense = { isValid: true, credits: 111, cachedAt: 'cached' };
    const calls: string[] = [];
    withProviders({
      'generativelanguage': () => { calls.push('gemini'); return Response.json(chatCompletion('Cleaned.')); },
      'api.cerebras.ai': () => { calls.push('cerebras'); return Response.json(chatCompletion('Cleaned.')); },
      '/api/license/credits': () => { calls.push('charge'); return Response.json({ credits_remaining: 100 }); },
    });
    try {
      const response = await buildApp().fetch(postProcessRequest(
        { text: '文'.repeat(length), prompt: 'fix', account_key: 'lk' }, { 'X-LLM-Provider': 'gemini' },
      ));
      await drainPendingDeductions(2000);
      expect(response.status).toBe(200);
      expect(calls).toEqual([fits ? 'gemini' : 'cerebras', 'charge']);
      expect(response.headers.get('X-LLM-Provider')).toBe(fits ? 'gemini-3.8-flash' : 'cerebras-gpt-oss-120b');
      expect(await response.json()).toMatchObject({ corrected: 'Cleaned.' });
    } finally {
      restore();
    }
  });

  test('returns the original without a provider call or charge when neither model fits', async () => {
    const restore = stubEnv('GEMINI_API_KEY', 'test-key');
    const limit = spyOn(models, 'correctionOutputLimit').mockReturnValue(65_536);
    const text = '文'.repeat(100_000);
    withProviders({ 'generativelanguage': () => Response.json(chatCompletion('Unexpected.')) });
    try {
      const response = await buildApp().fetch(postProcessRequest(
        { text, prompt: 'fix', account_key: 'lk' }, { 'X-LLM-Provider': 'gemini' },
      ));
      await drainPendingDeductions(2000);
      expect(globalThis.fetch).not.toHaveBeenCalled();
      expect(response.status).toBe(200);
      expect(await response.json()).toEqual({ corrected: text, cost: { usd: 0, credits: 0 } });
    } finally {
      limit.mockRestore();
      restore();
    }
  });

  test('keeps the raw transcript (no alternate-provider retry) when the response is truncated', async () => {
    let groqCalled = false;
    withProviders({
      'api.cerebras.ai': () => Response.json(chatCompletion('cut off mid-sen', 'length')),
      'api.groq.com': () => {
        groqCalled = true;
        return Response.json(chatCompletion('should not be reached'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'the original transcript', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string };

    expect(response.status).toBe(200);
    expect(body.corrected).toBe('the original transcript');
    expect(groqCalled).toBe(false);
  });

  test('retries an alternate provider on prompt leakage and returns its clean text', async () => {
    withProviders({
      'api.cerebras.ai': () => Response.json(chatCompletion('--TRANSCRIPT--\nleaked prompt\n--ENDTRANSCRIPT--')),
      'api.groq.com': () => Response.json(chatCompletion('Clean corrected text.')),
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'the original transcript', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string };

    expect(response.status).toBe(200);
    expect(body.corrected).toBe('Clean corrected text.');
    expect(response.headers.get('X-LLM-Provider')).toBe('groq-gpt-oss-120b');
  });

  test.each(['cerebras', 'groq'])('a leak after %s failed uses a third provider and one deduction', async (primary) => {
    const restore = stubEnv('ANTHROPIC_API_KEY', 'test-key');
    const calls: string[] = [];
    const attempt = (provider: string) => {
      calls.push(provider);
      return provider === primary
        ? new Response('busy', { status: primary === 'cerebras' ? 503 : 429 })
        : Response.json(chatCompletion('--TRANSCRIPT--'));
    };
    withProviders({
      'api.cerebras.ai': () => attempt('cerebras'),
      'api.groq.com': () => attempt('groq'),
      'api.anthropic.com': () => {
        calls.push('anthropic');
        return Response.json({
          content: [{ type: 'text', text: '<<CLEANED>>Hello.<<END>>' }], stop_reason: 'end_turn',
          usage: { input_tokens: 50, output_tokens: 20 },
        });
      },
      '/api/license/credits': ({ body }) => {
        calls.push('charge ' + JSON.parse(String(body)).amount);
        return Response.json({ credits_remaining: 999 });
      },
    });
    try {
      const response = await buildApp().fetch(postProcessRequest(
        { text: 'hello', prompt: 'fix', account_key: 'lk' }, { 'X-LLM-Provider': primary },
      ));
      await drainPendingDeductions(2000);
      expect(calls).toEqual([primary, primary === 'groq' ? 'cerebras' : 'groq', 'anthropic', 'charge 0.1']);
      expect(response.headers.get('X-LLM-Provider')).toBe('claude-haiku-5-5');
      expect(await response.json()).toMatchObject({ corrected: 'Hello.' });
    } finally {
      restore();
    }
  });

  test('request_done reports hadLeakage only when a leak was detected', async () => {
    async function hadLeakageFor(cerebrasText: string): Promise<unknown> {
      withProviders({
        'api.cerebras.ai': () => Response.json(chatCompletion(cerebrasText)),
        'api.groq.com': () => Response.json(chatCompletion('Clean corrected text.')),
      });
      const logSpy = spyOn(console, 'log').mockImplementation(() => {});
      try {
        await buildApp().fetch(
          postProcessRequest({ text: 'the original transcript', prompt: 'fix grammar', account_key: 'lk' })
        );
        const done = logSpy.mock.calls
          .map((call) => String(call[0]))
          .filter((raw) => raw.startsWith('{') && raw.includes('"event":"post_process.request_done"'))
          .map((raw) => JSON.parse(raw) as Record<string, unknown>);
        expect(done).toHaveLength(1);
        return done[0].hadLeakage;
      } finally {
        logSpy.mockRestore();
      }
    }

    expect(await hadLeakageFor('--TRANSCRIPT--\nleaked prompt\n--ENDTRANSCRIPT--')).toBe(true);
    // An LLM that returns the transcript unchanged did not leak the prompt.
    expect(await hadLeakageFor('the original transcript')).toBe(false);
  });

  test('falls back to the raw transcript when prompt leakage persists on the alternate provider too', async () => {
    withProviders({
      'api.cerebras.ai': () => Response.json(chatCompletion('--TRANSCRIPT--\nleaked once\n--ENDTRANSCRIPT--')),
      'api.groq.com': () => Response.json(chatCompletion('--TRANSCRIPT--\nleaked again\n--ENDTRANSCRIPT--')),
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'the original transcript', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string };

    expect(response.status).toBe(200);
    expect(body.corrected).toBe('the original transcript');
  });
});

// ---------------------------------------------------------------------------
// What we charge for a request whose output we cannot use.
//
// We cover the whole request when the provider runs out of output tokens.
// Other unusable replies keep their existing charges.
// ---------------------------------------------------------------------------
describe('postProcessRoute billing when the output is unusable', () => {
  const LEAKED = '--TRANSCRIPT--\nleaked once\n--ENDTRANSCRIPT--';
  const TRANSCRIPT = 'the original transcript';

  function completion(content: string, promptTokens: number, completionTokens: number, finishReason = 'stop') {
    return {
      choices: [{ message: { content }, finish_reason: finishReason }],
      usage: usage(promptTokens, completionTokens),
    };
  }

  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    process.env.GROQ_API_KEY = 'test-groq-key';
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  test('waives both calls when the leakage retry comes back truncated', async () => {
    const charge = mock(() => Response.json({ credits_remaining: 999 }));
    withProviders({
      'api.cerebras.ai': () => Response.json(completion(LEAKED, 50, 20)),
      'api.groq.com': () => Response.json(completion('cut off mid-sen', 400, 300, 'length')),
      '/api/license/credits': charge,
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: TRANSCRIPT, prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string; cost: { usd: number; credits: number } };

    await drainPendingDeductions(2000);
    expect(response.status).toBe(200);
    expect(body.corrected).toBe(TRANSCRIPT);
    expect(body.cost).toEqual({ usd: 0, credits: 0 });
    expect(charge).not.toHaveBeenCalled();
    // providerUsed moves to the retry even though its text was discarded.
    expect(response.headers.get('X-LLM-Provider')).toBe('groq-gpt-oss-120b');
  });

  test('bills only the primary when the leakage retry itself never succeeds', async () => {
    let groqAttempts = 0;
    withProviders({
      'api.cerebras.ai': () => Response.json(completion(LEAKED, 50, 20)),
      'api.groq.com': () => {
        groqAttempts += 1;
        return new Response('server error', { status: 500 });
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: TRANSCRIPT, prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { corrected: string; cost: { usd: number } };

    expect(response.status).toBe(200);
    expect(body.corrected).toBe(TRANSCRIPT);
    expect(body.cost.usd).toBeCloseTo(models.computeLLMChatCost('cerebras', 'gpt-oss-120b', usage(50, 20)), 9);
    // groq's retry budget is 3, so a failing retry is 1 attempt + 3 retries.
    expect(groqAttempts).toBe(4);
    // Nothing was served by groq, so the header must still name cerebras.
    expect(response.headers.get('X-LLM-Provider')).toBe('cerebras-gpt-oss-120b');
  }, 15000);

  test('still charges the caller when the response carries no extractable text, then 500s', async () => {
    let deduction: { license_key: string; amount: number; metadata: Record<string, unknown> } | null = null;
    let onDeduction: () => void = () => {};
    const deducted = new Promise<void>((resolve) => { onDeduction = resolve; });

    withProviders({
      // A well-formed, complete, already-paid-for response with no text field
      // anywhere in it — extraction throws rather than returning empty.
      'api.cerebras.ai': () => Response.json({
        choices: [{ message: {}, finish_reason: 'stop' }],
        usage: usage(120, 90),
      }),
      '/api/license/credits': (init: RequestInit) => {
        deduction = JSON.parse(String(init.body)) as typeof deduction;
        onDeduction();
        return Response.json({ credits_remaining: 900 });
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: TRANSCRIPT, prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { error: string };

    expect(response.status).toBe(500);
    expect(body.error).toBe('Post-processing failed');

    // deductCredits is fired without being awaited, so wait for the write.
    await deducted;
    expect(deduction).not.toBeNull();
    expect(deduction!.amount).toBe(creditsForCost(models.computeLLMChatCost('cerebras', 'gpt-oss-120b', usage(120, 90))));
    expect(deduction!.metadata.endpoint).toBe('/post-process');
    expect(deduction!.metadata.llm_provider).toBe('cerebras');
    expect(deduction!.metadata.input_length).toBe(TRANSCRIPT.length);
    // Nothing usable was returned, so the output side of the record is zero.
    expect(deduction!.metadata.output_length).toBe(0);
  });
});

// ---------------------------------------------------------------------------
// The per-provider retry budget bounds latency and spend before the route
// gives up on a provider. It is only observable as a call count, so that is
// what these assert.
// ---------------------------------------------------------------------------
describe('postProcessRoute per-provider retry budget', () => {
  let restoreOpenAIKey: () => void;
  let restoreAnthropicKey: () => void;

  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    process.env.GROQ_API_KEY = 'test-groq-key';
    restoreOpenAIKey = stubEnv('OPENAI_API_KEY', 'test-openai-key');
    restoreAnthropicKey = stubEnv('ANTHROPIC_API_KEY', 'test-anthropic-key');
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    // These two keys are not set by the other suites in this file — leaving
    // them behind would change what an unrelated suite sees.
    restoreOpenAIKey();
    restoreAnthropicKey();
  });

  test('cerebras gets no retry — one attempt, then straight to the fallback', async () => {
    let cerebrasAttempts = 0;
    let groqAttempts = 0;
    withProviders({
      'api.cerebras.ai': () => {
        cerebrasAttempts += 1;
        return new Response('server error', { status: 500 });
      },
      'api.groq.com': () => {
        groqAttempts += 1;
        return Response.json(chatCompletion('Hello from groq.'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );

    expect(response.status).toBe(200);
    expect(cerebrasAttempts).toBe(1);
    expect(groqAttempts).toBe(1);
  });

  test('openai retries once and its anthropic fallback twice before the request fails', async () => {
    let openaiAttempts = 0;
    let anthropicAttempts = 0;
    withProviders({
      'api.openai.com': () => {
        openaiAttempts += 1;
        return new Response('server error', { status: 500 });
      },
      'api.anthropic.com': () => {
        anthropicAttempts += 1;
        return new Response('server error', { status: 500 });
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest(
        { text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' },
        { 'X-LLM-Provider': 'openai' }
      )
    );

    expect(response.status).toBe(500);
    expect(openaiAttempts).toBe(2);      // 1 attempt + 1 retry
    expect(anthropicAttempts).toBe(3);   // 1 attempt + 2 retries
  }, 15000);
});

// ---------------------------------------------------------------------------
// Gates that must fire before the route spends anything.
// ---------------------------------------------------------------------------
describe('postProcessRoute request gates', () => {
  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    ipBlocked = false;
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    ipBlocked = false;
  });

  test('rejects a blocked IP with 403 before reading the body or calling a provider', async () => {
    ipBlocked = true;
    let providerCalled = false;
    withProviders({
      'api.cerebras.ai': () => {
        providerCalled = true;
        return Response.json(chatCompletion('should not be reached'));
      },
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );
    const body = await response.json() as { error: string };

    expect(response.status).toBe(403);
    expect(body.error).toBe('Access denied');
    expect(providerCalled).toBe(false);
  });

  test('rejects a malformed JSON body with 400 rather than a 500', async () => {
    let providerCalled = false;
    withProviders({
      'api.cerebras.ai': () => {
        providerCalled = true;
        return Response.json(chatCompletion('should not be reached'));
      },
    });

    const response = await buildApp().fetch(jsonRequest('{"text": "hello wrld", "prompt":'));
    const body = await response.json() as { error: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Invalid JSON');
    expect(providerCalled).toBe(false);
  });

  // #2085: `null` parses, and reading `.text` off it threw past the route into a 500.
  test('rejects a JSON body that is not an object (null, number, string, array) with 400', async () => {
    let providerCalled = false;
    withProviders({
      'api.cerebras.ai': () => {
        providerCalled = true;
        return Response.json(chatCompletion('should not be reached'));
      },
    });

    for (const raw of ['null', '42', '"hello wrld"', '[]', '[{"text":"hello wrld","prompt":"fix grammar"}]']) {
      const response = await buildApp().fetch(jsonRequest(raw));
      const body = await response.json() as { error: string };
      expect({ raw, status: response.status, error: body.error }).toEqual({ raw, status: 400, error: 'Invalid JSON' });
    }
    expect(providerCalled).toBe(false);
  });
});

describe('postProcessRoute size gate', () => {
  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    ipBlocked = false;
    cacheReads.length = 0;
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  function trackProvider(): { called: boolean } {
    const state = { called: false };
    withProviders({
      'api.cerebras.ai': () => {
        state.called = true;
        return Response.json(chatCompletion('Hello world.'));
      },
    });
    return state;
  }

  test('a Content-Length over 2 MB gets 413 before the body is read or auth runs', async () => {
    const provider = trackProvider();
    const request = postProcessRequest(
      { text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk-oversized' },
      { 'Content-Length': '3000000' },
    );

    const response = await buildApp().fetch(request);
    const body = await response.json() as { error: string; max_size_bytes: number; content_length: number };

    expect(response.status).toBe(413);
    expect(body.error).toBe('Request too large');
    expect(body.max_size_bytes).toBe(2 * 1024 * 1024);
    expect(body.content_length).toBe(3_000_000);
    expect(request.bodyUsed).toBe(false);
    expect(cacheReads).toEqual([]);
    expect(provider.called).toBe(false);
  });

  test('a request with no Content-Length gets 400 and never reaches auth', async () => {
    const provider = trackProvider();
    const response = await buildApp().fetch(new Request('http://localhost/post-process', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk-noheader' }),
    }));
    const body = await response.json() as { error: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Missing Content-Length');
    expect(cacheReads).toEqual([]);
    expect(provider.called).toBe(false);
  });

  test('a non-numeric Content-Length gets 400', async () => {
    const response = await buildApp().fetch(postProcessRequest(
      { text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk-bad' },
      { 'Content-Length': 'abc' },
    ));
    const body = await response.json() as { error: string };

    expect(response.status).toBe(400);
    expect(body.error).toBe('Invalid Content-Length');
    expect(cacheReads).toEqual([]);
  });

  test('a normal 1 KB body still reaches auth and the provider', async () => {
    const provider = trackProvider();
    const text = 'hello wrld '.repeat(90);
    const response = await buildApp().fetch(
      postProcessRequest({ text, prompt: 'fix grammar', account_key: 'lk-normal' })
    );

    expect(response.status).toBe(200);
    expect(cacheReads).toEqual(['lk-normal']);
    expect(provider.called).toBe(true);
  });

  test('a real body of exactly 2 MB passes the gate and is parsed', async () => {
    const provider = trackProvider();
    const limit = 2 * 1024 * 1024;
    const base = { text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk-edge', pad: '' };
    const raw = JSON.stringify({ ...base, pad: 'a'.repeat(limit - Buffer.byteLength(JSON.stringify(base))) });
    expect(Buffer.byteLength(raw)).toBe(limit);

    const response = await buildApp().fetch(jsonRequest(raw));

    expect(response.status).toBe(200);
    expect(cacheReads).toEqual(['lk-edge']);
    expect(provider.called).toBe(true);
  });

  test('one byte over 2 MB gets 413', async () => {
    const response = await buildApp().fetch(postProcessRequest(
      { text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk-over' },
      { 'Content-Length': String(2 * 1024 * 1024 + 1) },
    ));

    expect(response.status).toBe(413);
    expect(cacheReads).toEqual([]);
  });

});

// A 500's `message` is a fixed string (#2066). The failure's own text can hold
// an upstream provider's error body or the name of a missing server env var;
// that belongs in the logs, never in the reply.
describe('postProcessRoute 500 replies do not echo the failure text', () => {
  const GENERIC = 'The language model request failed. Please try again.';
  let restoreAnthropicKey: () => void;
  const UPSTREAM_BODY = '{"type":"error","error":{"type":"invalid_request_error","message":"UPSTREAM-INTERNAL-DETAIL org_abc123"}}';

  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    process.env.GROQ_API_KEY = 'test-groq-key';
    restoreAnthropicKey = stubEnv('ANTHROPIC_API_KEY', 'test-anthropic-key');
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    restoreAnthropicKey();
  });

  async function readFailure(response: Response) {
    const body = await response.json() as { error: string; message: string; requestId?: string };
    expect(response.status).toBe(500);
    expect(body.error).toBe('Post-processing failed');
    expect(body.message).toBe(GENERIC);
    expect(body.requestId).toBeString();
    return body;
  }

  test('an upstream error body from a provider with no fallback is not echoed', async () => {
    withProviders({ 'api.anthropic.com': () => new Response(UPSTREAM_BODY, { status: 400 }) });

    const body = await readFailure(await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' }, { 'X-LLM-Provider': 'anthropic' })
    ));

    expect(JSON.stringify(body)).not.toContain('UPSTREAM-INTERNAL-DETAIL');
  });

  test('a missing provider key is not named to the client', async () => {
    // A missing key fails over (503) without retries, so both keys go.
    delete process.env.CEREBRAS_API_KEY;
    delete process.env.GROQ_API_KEY;
    withProviders({});

    const body = await readFailure(await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    ));

    expect(JSON.stringify(body)).not.toContain('CEREBRAS_API_KEY');
    expect(JSON.stringify(body)).not.toContain('GROQ_API_KEY');
  });

  test('a missing provider key falls back to the fallback provider', async () => {
    delete process.env.CEREBRAS_API_KEY;
    withProviders({
      'api.groq.com': () => Response.json({
        choices: [{ message: { content: '<<CLEANED>>hello world<<END>>' }, finish_reason: 'stop' }],
        usage: { prompt_tokens: 10, completion_tokens: 5, total_tokens: 15 },
      }),
    });

    const response = await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    );

    expect(response.status).toBe(200);
    expect(response.headers.get('x-llm-provider')).toBe('groq-gpt-oss-120b');
  });

  test('the fallback provider\'s error body is not echoed when both providers fail', async () => {
    withProviders({
      'api.cerebras.ai': () => new Response('server error', { status: 500 }),
      'api.groq.com': () => new Response(UPSTREAM_BODY, { status: 500 }),
    });

    const body = await readFailure(await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    ));

    expect(JSON.stringify(body)).not.toContain('UPSTREAM-INTERNAL-DETAIL');
  }, 15000);

  test('a reply with no extractable text gets the same fixed message', async () => {
    withProviders({
      'api.cerebras.ai': () => Response.json({ choices: [{ message: {}, finish_reason: 'stop' }], usage: usage() }),
    });

    await readFailure(await buildApp().fetch(
      postProcessRequest({ text: 'hello wrld', prompt: 'fix grammar', account_key: 'lk' })
    ));
  });
});

// #1095: every malformed-request 400 writes exactly one rejection event with a
// reason, and the event never carries the request's text, prompt or key.
describe('postProcessRoute malformed-request rejections are logged', () => {
  let providerCalled: boolean;

  beforeEach(() => {
    cachedLicense = { isValid: true, credits: 1000, cachedAt: 'cached' };
    ipBlocked = false;
    process.env.CEREBRAS_API_KEY = 'test-cerebras-key';
    providerCalled = false;
    withProviders({
      'api.cerebras.ai': () => {
        providerCalled = true;
        return Response.json(chatCompletion('should not be reached'));
      },
    });
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  async function rejectionsFor(request: Request): Promise<{ status: number; lines: string[]; rejections: Record<string, unknown>[] }> {
    const logSpy = spyOn(console, 'log').mockImplementation(() => {});
    try {
      const response = await buildApp().fetch(request);
      const lines = logSpy.mock.calls.map((call) => String(call[0]));
      const rejections = lines
        .filter((raw) => raw.startsWith('{') && raw.includes('"event":"post_process.request_rejected"'))
        .map((raw) => JSON.parse(raw) as Record<string, unknown>);
      return { status: response.status, lines, rejections };
    } finally {
      logSpy.mockRestore();
    }
  }

  const longText = 'secret dictation '.repeat(6000);
  const cases: { name: string; request: () => Request; reason: string; fields?: Record<string, unknown> }[] = [
    {
      name: 'a wrong Content-Type',
      request: () => jsonRequest(JSON.stringify({ text: 'hi', prompt: 'fix', account_key: 'lk' }), { 'Content-Type': 'text/plain' }),
      reason: 'invalid_content_type',
      fields: { contentType: 'text/plain' },
    },
    {
      name: 'a malformed JSON body',
      request: () => jsonRequest('{"text": "private words", "prompt":'),
      reason: 'invalid_json',
    },
    {
      name: 'a JSON body that is not an object',
      request: () => jsonRequest('null'),
      reason: 'body_not_object',
    },
    {
      name: 'a body with no text',
      request: () => postProcessRequest({ prompt: 'fix grammar', account_key: 'lk' }),
      reason: 'missing_text',
    },
    {
      name: 'a text over the length cap',
      request: () => postProcessRequest({ text: longText, prompt: 'fix grammar', account_key: 'lk' }),
      reason: 'text_too_long',
      fields: { textLength: longText.trim().length, maxLength: 100000 },
    },
    {
      name: 'a body with no prompt',
      request: () => postProcessRequest({ text: 'private words', account_key: 'lk' }),
      reason: 'missing_prompt',
    },
  ];

  for (const { name, request, reason, fields } of cases) {
    test(`${name} answers 400 and logs one ${reason} rejection`, async () => {
      const { status, lines, rejections } = await rejectionsFor(request());

      expect(status).toBe(400);
      expect(providerCalled).toBe(false);
      expect(rejections).toHaveLength(1);
      expect(rejections[0]).toMatchObject({ reason, ...fields });
      for (const line of lines) {
        expect(line).not.toContain('private words');
        expect(line).not.toContain('secret dictation');
        expect(line).not.toContain('fix grammar');
        expect(line).not.toContain('"lk"');
      }
    });
  }
});
