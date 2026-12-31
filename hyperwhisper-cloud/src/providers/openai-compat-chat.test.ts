// Tests for the shared OpenAI-compatible chat client (openai-compat-chat.ts)
// and the six LLM clients that delegate to it: cerebras, groq, openai, gemini,
// mistral, xai.
//
// Three behaviours here are load-bearing outside this file:
//
//   1. Fallback routing. post-process.ts decides whether to retry on another
//      provider by calling `shouldFallback(error)`, which only says yes for a
//      5xx or 429 `status` on the error object. That `status` is attached here.
//      So the status this file puts on a thrown error IS the fallback decision:
//      a 429 fails over (#1565), and a 400 must stay on the same provider.
//   2. Fail-closed billing. A response whose `usage` block is missing or has
//      drifted must still be billed, via a char-based estimate — never at 0.
//   3. Per-provider body quirks. GPT-5 rejects `temperature: 0`, so the OpenAI
//      client strips it; Gemini 2.5-flash bills thinking tokens as output
//      unless `reasoning_effort: 'none'` is sent. Both are silent-cost or
//      hard-failure regressions if a refactor flattens them back together.
//
// Only global `fetch` and the per-provider API-key env vars are touched. No
// module is mocked: bun's module registry is process-wide and replacing a
// shared module leaks into every other test file in the same run. The real cost
// calculator, the real usage type guard and the real error classes all run.

import { afterEach, beforeEach, describe, expect, spyOn, test } from 'bun:test';
import { LLM_REQUEST_TIMEOUT_MS } from './llm-fetch';
import {
  estimateUsageFromChars,
  type GroqUsage,
} from '../lib/cost-calculator';
import { computeLLMChatCost } from '../lib/llm-models';
import { llmModelRow } from '../lib/llm-models';
import { shouldFallback } from './llm-provider';
import { buildCorrectionRequest, type CorrectionRequestPayload } from './llm-contract';
import { LLMRequestError } from './llm-errors';
import { requestOpenAICompatibleChat } from './openai-compat-chat';
import { refusedUrl, silentUpstream, stalledBodyUpstream, type TestUpstream } from './test-upstreams';
import { stubEnv } from '../test-support/env';

// Output caps from the llm-models.ts rows.
const GROQ_MAX_COMPLETION_TOKENS = llmModelRow('groq', 'openai/gpt-oss-120b').maxOutputTokens;

// ---------------------------------------------------------------------------
// Global fetch capture
// ---------------------------------------------------------------------------
type FetchCall = { url: string; init: RequestInit };
type FetchHandler = (call: FetchCall) => Response | Promise<Response>;

const originalFetch = globalThis.fetch;

const API_KEY_ENV = [
  'CEREBRAS_API_KEY',
  'GROQ_API_KEY',
  'OPENAI_API_KEY',
  'GEMINI_API_KEY',
  'GOOGLE_GEMINI_API_KEY',
  'MISTRAL_API_KEY',
  'XAI_API_KEY',
  'GROK_API_KEY',
] as const;

let restoreEnv: Array<() => void> = [];

let calls: FetchCall[] = [];
let handler: FetchHandler = () => chatResponse();

const USAGE: GroqUsage = { prompt_tokens: 120, completion_tokens: 40, total_tokens: 160 };

function chatResponse(body: Record<string, unknown> = {}): Response {
  return new Response(
    JSON.stringify({
      choices: [{ message: { role: 'assistant', content: 'cleaned transcript' }, finish_reason: 'stop' }],
      usage: USAGE,
      ...body,
    }),
    { status: 200, headers: { 'content-type': 'application/json' } },
  );
}

type Payload = CorrectionRequestPayload;
const requestCerebrasChat = (p: Payload, id: string) => requestOpenAICompatibleChat('cerebras', p, id, 'gpt-oss-120b');
const requestGroqChat = (p: Payload, id: string) => requestOpenAICompatibleChat('groq', p, id, 'openai/gpt-oss-120b');
const requestXaiGrokChat = (p: Payload, id: string) => requestOpenAICompatibleChat('grok', p, id, 'grok-4.3');
const requestOpenAIChat = (p: Payload, id: string, model: string) => requestOpenAICompatibleChat('openai', p, id, model);
const requestGeminiChat = (p: Payload, id: string, model: string) => requestOpenAICompatibleChat('gemini', p, id, model);
const requestMistralChat = (p: Payload, id: string, model: string) => requestOpenAICompatibleChat('mistral', p, id, model);

const PAYLOAD: CorrectionRequestPayload = buildCorrectionRequest('system prompt', 'user transcript');

function lastBody(): Record<string, unknown> {
  return JSON.parse(calls[calls.length - 1].init.body as string);
}

function lastHeaders(): Record<string, string> {
  return calls[calls.length - 1].init.headers as Record<string, string>;
}

async function captureError(fn: () => Promise<unknown>): Promise<unknown> {
  try {
    await fn();
  } catch (error) {
    return error;
  }
  throw new Error('expected the call to reject, but it resolved');
}

function errorStatus(error: unknown): number | undefined {
  return (error as { status?: number }).status;
}

function errorProvider(error: unknown): string | undefined {
  return (error as { provider?: string }).provider;
}

beforeEach(() => {
  calls = [];
  handler = () => chatResponse();

  // Placeholder values only — never a real credential. The repo is public.
  restoreEnv = API_KEY_ENV.map((key) => stubEnv(key, `test-${key.toLowerCase()}`));

  globalThis.fetch = (async (input: string | URL | Request, init: RequestInit = {}) => {
    const url = typeof input === 'string' ? input : input.toString();
    calls.push({ url, init });
    return handler({ url, init });
  }) as unknown as typeof fetch;
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  for (const restore of restoreEnv) restore();
});

// ===========================================================================
// Endpoint, auth and model routing
// ===========================================================================
describe('provider endpoint and auth', () => {
  test('posts to the cerebras chat endpoint with its own key and fixed model', async () => {
    await requestCerebrasChat(PAYLOAD, 'req-1');

    expect(calls).toHaveLength(1);
    expect(calls[0].url).toBe('https://api.cerebras.ai/v1/chat/completions');
    expect(calls[0].init.method).toBe('POST');
    expect(lastHeaders().Authorization).toBe('Bearer test-cerebras_api_key');
    expect(lastHeaders()['content-type']).toBe('application/json');
    expect(lastBody().model).toBe('gpt-oss-120b');
  });

  test('posts to the groq chat endpoint with its own key and fixed model', async () => {
    await requestGroqChat(PAYLOAD, 'req-1');

    expect(calls[0].url).toBe('https://api.groq.com/openai/v1/chat/completions');
    expect(lastHeaders().Authorization).toBe('Bearer test-groq_api_key');
    expect(lastBody().model).toBe('openai/gpt-oss-120b');
  });

  test('posts to the xai chat endpoint with its own key and fixed model', async () => {
    await requestXaiGrokChat(PAYLOAD, 'req-1');

    expect(calls[0].url).toBe('https://api.x.ai/v1/chat/completions');
    expect(lastHeaders().Authorization).toBe('Bearer test-xai_api_key');
    expect(lastBody().model).toBe('grok-4.3');
  });

  test('the multi-model providers send the model they were handed, not a default', async () => {
    // resolveLLMModel() has already validated the model against the provider
    // allowlist upstream; the client must not quietly substitute its own.
    await requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna');
    expect(calls[0].url).toBe('https://api.openai.com/v1/chat/completions');
    expect(lastBody().model).toBe('gpt-6-luna');

    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash');
    expect(calls[1].url).toBe('https://generativelanguage.googleapis.com/v1beta/openai/chat/completions');
    expect(lastBody().model).toBe('gemini-3.8-flash');

    // OpenAI, Gemini and Mistral are each down to a single allowlisted model, so
    // the handed model and the provider default coincide — the client still must
    // send what it was handed.
    await requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest');
    expect(calls[2].url).toBe('https://api.mistral.ai/v1/chat/completions');
    expect(lastBody().model).toBe('mistral-small-latest');
  });

  test('accepts the secondary env var name for the two providers that have one', async () => {
    delete process.env.GEMINI_API_KEY;
    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash');
    expect(lastHeaders().Authorization).toBe('Bearer test-google_gemini_api_key');

    delete process.env.XAI_API_KEY;
    await requestXaiGrokChat(PAYLOAD, 'req-1');
    expect(lastHeaders().Authorization).toBe('Bearer test-grok_api_key');
  });
});

// ===========================================================================
// Per-provider request body
// ===========================================================================
describe('request body construction', () => {
  test('every provider sends the conversation and disables streaming', async () => {
    const senders: Array<() => Promise<unknown>> = [
      () => requestCerebrasChat(PAYLOAD, 'req-1'),
      () => requestGroqChat(PAYLOAD, 'req-1'),
      () => requestXaiGrokChat(PAYLOAD, 'req-1'),
      () => requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna'),
      () => requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash'),
      () => requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest'),
    ];

    for (const send of senders) {
      await send();
      // The route reads the whole completion in one shot; a streamed body
      // would arrive as SSE and fail to parse as JSON.
      expect(lastBody().stream).toBe(false);
      expect(lastBody().messages).toEqual(PAYLOAD.messages);
    }
  });

  test('openai drops temperature and sends the lowest reasoning effort gpt-6-luna accepts', async () => {
    expect(PAYLOAD.temperature).toBe(0);

    await requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna');

    // Sending `temperature: 0` here is a hard 400 from OpenAI, not a nudge.
    expect(lastBody()).not.toHaveProperty('temperature');
    // gpt-6-luna (none|low|medium|high|xhigh|max, like gpt-5.6-luna before it)
    // rejects 'minimal'; 'none' is its lowest setting.
    expect(lastBody().reasoning_effort).toBe('none');
  });

  test('the other providers keep the temperature the payload asked for', async () => {
    await requestCerebrasChat(PAYLOAD, 'req-1');
    expect(lastBody().temperature).toBe(0);

    await requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest');
    expect(lastBody().temperature).toBe(0);
  });

  test('gemini sends the lowest thinking level on 3.8 Flash only', async () => {
    // 3.8 Flash defaults to a dynamic thinking budget and bills thinking tokens
    // as output — pure cost on a text-cleanup call. 2.5 Flash (#3009) and 2.5
    // Flash Lite (2026-12-17) are no longer PP rows: resolveLLMModel maps a saved
    // id to 3.8 Flash before it gets here, so the old 2.5-flash-lite 'none'
    // entry is gone and a raw 2.5 id gets no reasoning_effort.
    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-2.5-flash-lite');
    expect(lastBody()).not.toHaveProperty('reasoning_effort');

    // Cloud-routed since 2026-09; at $3.75/1M output, thinking tokens are the
    // single most expensive thing this model can do on a cleanup call. 3.8 Flash
    // cannot turn thinking off and rejects 'minimal' with a 400 (measured on the
    // compat surface 2026-10-15), so its floor is 'low' — never 'none' or
    // 'minimal'. A 400 is not retried on another provider.
    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash');
    expect(lastBody().reasoning_effort).toBe('low');

    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.0-pro');
    expect(lastBody()).not.toHaveProperty('reasoning_effort');
  });

  test('widening the gate to 3.8 did not widen it to every gemini-3.x flash id', async () => {
    // The gate lists families explicitly rather than matching a generic
    // "gemini-<n>-flash" pattern: an id nobody has checked keeps its own
    // default. 3.7 is BYOK-only and never reaches this client, but it pins the
    // predicate's shape.
    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.7-flash');
    expect(lastBody()).not.toHaveProperty('reasoning_effort');
  });

  test('mistral sends no reasoning_effort at all', async () => {
    await requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest');

    expect(lastBody()).not.toHaveProperty('reasoning_effort');
    expect(lastBody()).not.toHaveProperty('max_completion_tokens');
  });

  test('Groq and Gemini use their respective output limits', async () => {
    await requestGroqChat(PAYLOAD, 'req-1');
    expect(lastBody().max_completion_tokens).toBe(GROQ_MAX_COMPLETION_TOKENS);

    for (const model of ['gemini-3.8-flash', 'gemini-2.5-flash-lite']) {
      await requestGeminiChat(PAYLOAD, 'req-1', model);
      expect(lastBody().max_tokens).toBeGreaterThan(0);
      expect(lastBody()).not.toHaveProperty('max_completion_tokens');
    }

    // Cerebras and xAI use their model defaults.
    await requestCerebrasChat(PAYLOAD, 'req-1');
    expect(lastBody()).not.toHaveProperty('max_completion_tokens');

    await requestXaiGrokChat(PAYLOAD, 'req-1');
    expect(lastBody()).not.toHaveProperty('max_completion_tokens');
  });

  test('cerebras pins reasoning_effort even when the payload carries its own', async () => {
    // cerebras spreads `reasoning_effort` AFTER the payload, so it always wins.
    const withOverride = { ...PAYLOAD, reasoning_effort: 'high' } as CorrectionRequestPayload;

    await requestCerebrasChat(withOverride, 'req-1');

    expect(lastBody().reasoning_effort).toBe('low');
  });

  test('xai sends reasoning_effort none', async () => {
    // The payload type has no reasoning_effort, so the order of the old spread
    // (xai put it before the payload) could never be observed.
    await requestXaiGrokChat(PAYLOAD, 'req-1');
    expect(lastBody().reasoning_effort).toBe('none');
  });
});

// ===========================================================================
// Success path: usage passthrough + cost
// ===========================================================================
describe('successful completion', () => {
  test('returns the parsed body, the reported usage, and the provider cost for it', async () => {
    const result = await requestCerebrasChat(PAYLOAD, 'req-1');

    expect(result.usage).toEqual(USAGE);
    expect((result.raw as { choices: Array<{ message: { content: string } }> }).choices[0].message.content)
      .toBe('cleaned transcript');
    expect(result.costUsd).toBe(computeLLMChatCost('cerebras', 'gpt-oss-120b', USAGE));
    expect(result.costUsd).toBeGreaterThan(0);
  });

  test('each provider is priced with its own rate card, not a shared one', async () => {
    const cases: Array<[() => Promise<{ costUsd: number }>, number]> = [
      [() => requestCerebrasChat(PAYLOAD, 'req-1'), computeLLMChatCost('cerebras', 'gpt-oss-120b', USAGE)],
      [() => requestGroqChat(PAYLOAD, 'req-1'), computeLLMChatCost('groq', 'openai/gpt-oss-120b', USAGE)],
      [() => requestXaiGrokChat(PAYLOAD, 'req-1'), computeLLMChatCost('grok', 'grok-4.3', USAGE)],
      [() => requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna'), computeLLMChatCost('openai', 'gpt-6-luna', USAGE)],
      [() => requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash'), computeLLMChatCost('gemini', 'gemini-3.8-flash', USAGE)],
      [
        () => requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest'),
        computeLLMChatCost('mistral', 'mistral-small-latest', USAGE),
      ],
    ];

    for (const [send, expected] of cases) {
      const result = await send();
      expect(result.costUsd).toBe(expected);
      expect(result.costUsd).toBeGreaterThan(0);
    }
  });

  test('only Gemini bills output present solely in the total, without counting it twice', async () => {
    const usage = { prompt_tokens: 1000, completion_tokens: 500, total_tokens: 4500 };
    handler = () => chatResponse({ usage });
    const result = await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash');
    expect(result.costUsd).toBeCloseTo(0.013875, 9);
    expect(result.usage).toEqual(usage);
    expect((await requestGroqChat(PAYLOAD, 'req-1')).costUsd).toBeCloseTo(0.00045, 9);

    for (const total_tokens of [4500, 1000]) {
      handler = () => chatResponse({ usage: { ...usage, completion_tokens: 3500, total_tokens } });
      expect((await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash')).costUsd).toBeCloseTo(0.013875, 9);
    }
  });

  test('a retired id handed straight to the client bills at the provider default row', async () => {
    // resolveLLMModel never hands these over in production; if one slips through,
    // it must bill at the default row (fail closed), never at its old cheaper rate.
    const flash = await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash');
    const flashLite = await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-2.5-flash-lite');
    expect(flashLite.costUsd).toBe(flash.costUsd);

    const luna6 = await requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna');
    const luna56 = await requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-5.6-luna');
    expect(luna56.costUsd).toBe(luna6.costUsd);
    expect(luna6.costUsd).toBe(computeLLMChatCost('openai', 'gpt-6-luna', USAGE));
  });
});

// ===========================================================================
// Fail-closed billing when `usage` is missing or has drifted
// ===========================================================================
describe('missing or unrecognized usage', () => {
  const noUsage = () => new Response(
    JSON.stringify({ choices: [{ message: { content: 'cleaned transcript' }, finish_reason: 'stop' }] }),
    { status: 200 },
  );

  test('bills a char-based estimate rather than zero when usage is absent', async () => {
    handler = noUsage;

    const result = await requestCerebrasChat(PAYLOAD, 'req-1');

    const promptChars = PAYLOAD.messages.reduce((sum, m) => sum + m.content.length, 0);
    const estimate = estimateUsageFromChars(promptChars, 'cleaned transcript'.length);

    expect(result.usage).toBeUndefined();
    expect(result.costUsd).toBe(computeLLMChatCost('cerebras', 'gpt-oss-120b', estimate));
    // The whole point of the fallback: a vendor schema change must not make
    // the call free.
    expect(result.costUsd).toBeGreaterThan(0);
  });

  test('treats a usage block with drifted field names as absent', async () => {
    // isGroqUsage requires all three numeric token fields; a renamed field
    // must not be read as a partial, under-counted usage.
    handler = () => chatResponse({ usage: { input_tokens: 120, output_tokens: 40 } });

    const result = await requestCerebrasChat(PAYLOAD, 'req-1');

    expect(result.usage).toBeUndefined();
    expect(result.costUsd).toBeGreaterThan(0);
  });

  test('treats a non-numeric token count as absent', async () => {
    handler = () => chatResponse({ usage: { prompt_tokens: '120', completion_tokens: 40, total_tokens: 160 } });

    const result = await requestCerebrasChat(PAYLOAD, 'req-1');

    expect(result.usage).toBeUndefined();
    expect(result.costUsd).toBeGreaterThan(0);
  });

  test('still bills when the response has no readable completion text', async () => {
    handler = () => new Response(JSON.stringify({ id: 'chatcmpl-1' }), { status: 200 });

    const result = await requestCerebrasChat(PAYLOAD, 'req-1');

    expect(result.costUsd).toBeGreaterThan(0);
  });
});

// ===========================================================================
// Error propagation — this is what drives provider fallback
// ===========================================================================
describe('upstream error propagation', () => {
  test.each([500, 502, 503, 504])('tags an upstream %i so post-process falls back to the next provider', async (status) => {
    handler = () => new Response('upstream exploded', { status });

    const error = await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));

    expect(error).toBeInstanceOf(LLMRequestError);
    expect(errorStatus(error)).toBe(status);
    expect(errorProvider(error)).toBe('cerebras');
    expect((error as Error).message).toBe(`Cerebras chat failed with status ${status}`);
    expect(shouldFallback(error)).toBe(true);
  });

  test.each([400, 401, 403, 404, 422])('keeps an upstream %i on the same provider', async (status) => {
    handler = () => new Response('client error', { status });

    const error = await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));

    expect(errorStatus(error)).toBe(status);
    // A 4xx other than 429 is our own bad request. It is not fixed by
    // re-sending the same request to a different vendor.
    expect(shouldFallback(error)).toBe(false);
  });

  test('tags an upstream 429 so post-process falls back to the next provider', async () => {
    handler = () => new Response('rate limited', { status: 429 });

    const error = await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));

    expect(error).toBeInstanceOf(LLMRequestError);
    expect(errorStatus(error)).toBe(429);
    expect(errorProvider(error)).toBe('cerebras');
    expect((error as Error).message).toBe('Cerebras chat failed with status 429');
    // #1565: a 429 is the provider rate-limiting us. The fallback vendor has its
    // own, separate rate limit, so a different vendor does fix it.
    expect(shouldFallback(error)).toBe(true);
  });

  test('tags the failing provider, not the one that will take over', async () => {
    handler = () => new Response('upstream exploded', { status: 500 });

    expect(errorProvider(await captureError(() => requestGroqChat(PAYLOAD, 'req-1')))).toBe('groq');
    const grokError = await captureError(() => requestXaiGrokChat(PAYLOAD, 'req-1'));
    expect(errorProvider(grokError)).toBe('grok');
    expect((grokError as Error).message).toBe('SpaceXAI Grok chat failed with status 500');
    expect(errorProvider(await captureError(() => requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna')))).toBe('openai');
    expect(errorProvider(await captureError(() => requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash')))).toBe('gemini');
    expect(errorProvider(await captureError(() => requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest')))).toBe('mistral');
  });

  test('reports the upstream status even when its error body cannot be read', async () => {
    handler = () => ({
      ok: false,
      status: 503,
      statusText: 'Service Unavailable',
      text: async () => { throw new Error('body already consumed'); },
    }) as unknown as Response;

    const error = await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));

    expect(errorStatus(error)).toBe(503);
    expect(shouldFallback(error)).toBe(true);
  });

  test('lets a transport failure through untagged so it is retried, not failed over', async () => {
    handler = () => { throw new TypeError('connection reset by peer'); };

    const error = await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));

    expect((error as Error).message).toContain('connection reset by peer');
    expect(errorStatus(error)).toBeUndefined();
    expect(shouldFallback(error)).toBe(false);
  });
});

// ===========================================================================
// Missing API key
// ===========================================================================
describe('missing API key', () => {
  test('never sends a request without a key', async () => {
    for (const key of API_KEY_ENV) delete process.env[key];

    await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));
    await captureError(() => requestGroqChat(PAYLOAD, 'req-1'));
    await captureError(() => requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna'));
    await captureError(() => requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash'));
    await captureError(() => requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest'));
    await captureError(() => requestXaiGrokChat(PAYLOAD, 'req-1'));

    expect(calls).toHaveLength(0);
  });

  test('every provider reports an unconfigured key as a failover-eligible 503', async () => {
    // A provider we have no key for is, from the route's point of view, down —
    // tagging it 503 lets post-process serve the request off the fallback
    // instead of returning the raw transcript.
    const cases: Array<[() => Promise<unknown>, string, string]> = [
      [() => requestCerebrasChat(PAYLOAD, 'req-1'), 'cerebras', 'CEREBRAS_API_KEY'],
      [() => requestGroqChat(PAYLOAD, 'req-1'), 'groq', 'GROQ_API_KEY'],
      [() => requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna'), 'openai', 'OPENAI_API_KEY'],
      [() => requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash'), 'gemini', 'GEMINI_API_KEY'],
      [() => requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest'), 'mistral', 'MISTRAL_API_KEY'],
      [() => requestXaiGrokChat(PAYLOAD, 'req-1'), 'grok', 'XAI_API_KEY'],
    ];

    for (const [send, provider, envName] of cases) {
      for (const key of API_KEY_ENV) delete process.env[key];

      const error = await captureError(send);

      expect(error).toBeInstanceOf(LLMRequestError);
      expect((error as Error).message).toBe(`${envName} not configured`);
      expect(errorStatus(error)).toBe(503);
      expect(errorProvider(error)).toBe(provider);
      expect(shouldFallback(error)).toBe(true);
    }
  });

  test('treats an empty-string key as unconfigured', async () => {
    process.env.CEREBRAS_API_KEY = '';

    const error = await captureError(() => requestCerebrasChat(PAYLOAD, 'req-1'));

    // An empty key would otherwise be sent as `Bearer ` and come back 401.
    expect((error as Error).message).toBe('CEREBRAS_API_KEY not configured');
    expect(calls).toHaveLength(0);
  });
});

// ===========================================================================
// Bounded wait (#782)
// ===========================================================================
// A real socket on 127.0.0.1 and the real fetch: an upstream that accepts the
// connection and never answers used to leave the promise pending forever, so
// the retry-and-fallback ladder in post-process.ts never ran.
describe('bounded wait on a silent upstream', () => {
  const TIMEOUT_MS = 200;
  let upstream: TestUpstream | undefined;
  // Shrink the request bound so the real abort fires in milliseconds.
  let timerSpy: ReturnType<typeof spyOn> | undefined;
  beforeEach(() => {
    const realSetTimeout = globalThis.setTimeout;
    timerSpy = spyOn(globalThis, 'setTimeout').mockImplementation(((
      handler: (...args: unknown[]) => void,
      ms?: number,
      ...args: unknown[]
    ) => realSetTimeout(handler, ms === LLM_REQUEST_TIMEOUT_MS ? TIMEOUT_MS : ms, ...args)) as unknown as typeof setTimeout);
  });

  afterEach(() => {
    timerSpy?.mockRestore();
    upstream?.stop();
    upstream = undefined;
  });

  /** Send the groq client's request to `url` (the real fetch). */
  function sendTo(url: string, requestId: string) {
    globalThis.fetch = ((_input: string | URL | Request, init?: RequestInit) => originalFetch(url, init)) as typeof fetch;
    return requestOpenAICompatibleChat('groq', PAYLOAD, requestId, 'm');
  }

  async function timedError(fn: () => Promise<unknown>): Promise<{ error: unknown; elapsedMs: number }> {
    const startedAt = performance.now();
    const error = await captureError(fn);
    return { error, elapsedMs: performance.now() - startedAt };
  }

  test('rejects with a 504 within the timeout when the upstream never answers', async () => {
    upstream = silentUpstream();

    const { error, elapsedMs } = await timedError(() => sendTo(upstream!.url, 'req-silent'));

    expect(error).toBeInstanceOf(LLMRequestError);
    expect(errorStatus(error)).toBe(504);
    expect(errorProvider(error)).toBe('groq');
    expect((error as Error).message).toContain(`timeout after ${LLM_REQUEST_TIMEOUT_MS}ms`);
    expect(shouldFallback(error)).toBe(true);
    expect(elapsedMs).toBeGreaterThanOrEqual(TIMEOUT_MS - 20);
    expect(elapsedMs).toBeLessThan(TIMEOUT_MS + 1500);
  });

  test('rejects with a 504 when the headers arrive but the body stalls', async () => {
    upstream = stalledBodyUpstream();

    const { error, elapsedMs } = await timedError(() => sendTo(upstream!.url, 'req-stalled-body'));

    expect(errorStatus(error)).toBe(504);
    expect(shouldFallback(error)).toBe(true);
    expect(elapsedMs).toBeLessThan(TIMEOUT_MS + 1500);
  });

  // Only our timer is mapped. A real network error stays the untagged error
  // it was before #782 (retried, not failed over), as the #210 test pins.
  test('passes a refused connection through untagged, not as a timeout', async () => {
    const error = await captureError(() => sendTo(refusedUrl(), 'req-refused'));

    expect(error).toBeInstanceOf(Error);
    expect(error).not.toBeInstanceOf(LLMRequestError);
    expect(errorStatus(error)).toBeUndefined();
    expect(shouldFallback(error)).toBe(false);
  });

  test('every provider built on the shared client sends an abort signal', async () => {
    await requestCerebrasChat(PAYLOAD, 'req-1');
    await requestGroqChat(PAYLOAD, 'req-1');
    await requestXaiGrokChat(PAYLOAD, 'req-1');
    await requestOpenAIChat(PAYLOAD, 'req-1', 'gpt-6-luna');
    await requestGeminiChat(PAYLOAD, 'req-1', 'gemini-3.8-flash');
    await requestMistralChat(PAYLOAD, 'req-1', 'mistral-small-latest');

    expect(calls).toHaveLength(6);
    for (const call of calls) {
      expect(call.init.signal).toBeInstanceOf(AbortSignal);
    }
  });
});

// The non-streaming bound scales with the transcript (review rounds 1 and 2):
// the shared client arms its timer with computeLLMRequestTimeoutMs(transcript
// chars). Spy on setTimeout to read it.
describe('timeout scales with the transcript', () => {
  async function armedDelays(fn: () => Promise<unknown>): Promise<number[]> {
    const spy = spyOn(globalThis, 'setTimeout');
    try {
      await fn();
      return spy.mock.calls.map((call) => call[1] as number);
    } finally {
      spy.mockRestore();
    }
  }

  const LONG_PAYLOAD: CorrectionRequestPayload = buildCorrectionRequest('sys', 'x'.repeat(4_997));

  test('a short transcript arms the 20 s floor', async () => {
    const delays = await armedDelays(() => requestGroqChat(PAYLOAD, 'req-short'));
    expect(delays).toContain(20_000);
  });

  test('a 4,997-character transcript arms 50 s on every provider built on the shared client', async () => {
    const delays = await armedDelays(async () => {
      await requestCerebrasChat(LONG_PAYLOAD, 'req-long');
      await requestGroqChat(LONG_PAYLOAD, 'req-long');
      await requestXaiGrokChat(LONG_PAYLOAD, 'req-long');
      await requestOpenAIChat(LONG_PAYLOAD, 'req-long', 'gpt-6-luna');
      await requestGeminiChat(LONG_PAYLOAD, 'req-long', 'gemini-3.8-flash');
      await requestMistralChat(LONG_PAYLOAD, 'req-long', 'mistral-small-latest');
    });
    expect(delays.filter((ms) => ms === 50_000)).toHaveLength(6);
    expect(delays).not.toContain(20_000);
  });

  test('a long system prompt does not lengthen the bound for a short transcript', async () => {
    const delays = await armedDelays(() =>
      requestGroqChat(buildCorrectionRequest('s'.repeat(30_000), 'user transcript'), 'req-long-system'));
    expect(delays).toContain(20_000);
    expect(delays.filter((ms) => ms > 20_000)).toEqual([]);
  });
});
