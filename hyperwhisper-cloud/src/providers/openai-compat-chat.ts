// The six LLM providers with an OpenAI-compatible `/chat/completions`
// endpoint, as rows of one table, and the one client that sends to any of them.

import { isRecord } from '../lib/utils';
import { logJsonEvent } from '../lib/logging';
import { isGroqUsage, type GroqUsage } from '../lib/cost-calculator';
import { computeLLMChatCost, correctionOutputLimit, type LLMProvider } from '../lib/llm-models';
import { GEMINI_API_KEY_ENV, XAI_API_KEY_ENV } from './vendor-api-keys';
import type { CorrectionRequestPayload } from './llm-contract';
import { LLMRequestError, requireLLMApiKey } from './llm-errors';
import { readUpstreamError, upstreamErrorLogFields } from './upstream-error';
import { reportIfOutOfCredits, saysOutOfCredits } from './utils';
import { computeLLMRequestTimeoutMs, estimateMissingLLMUsage, fetchLLMWithTimeout, promptCharCount, readLLMJson, transcriptCharCount } from './llm-fetch';

export type OpenAICompatChatResult = { raw: unknown; usage?: GroqUsage; costUsd: number };

export type OpenAICompatProvider = Exclude<LLMProvider, 'anthropic'>;

type OpenAICompatAdapter = {
  baseUrl: string;
  /** Env vars holding the API key, first set one wins; the first is named when none is. */
  apiKeyEnv: [string, ...string[]];
  errorLogLabel: string;
  errorChatLabel: string;
  /**
   * Vendor fields added after the shared payload and the row's output cap
   * (`model` goes first, `stream: false` last).
   */
  extraBody?: (model: string) => Record<string, unknown>;
  /** Put `extraBody` right after `model` instead of after the payload (xAI's byte order before the table). */
  extraBodyFirst?: boolean;
  /** Leave the shared payload's `temperature` out of the body (the model accepts only its default). */
  omitTemperature?: boolean | ((model: string) => boolean);
};

// The 2.5-flash and 3.8-flash families default to a dynamic thinking budget and
// bill thinking tokens as output — wasted latency/cost for simple text cleanup —
// so each is sent the lowest reasoning_effort it accepts. Listed per family rather
// than matched on a generic /gemini-\d+.*flash/ so an id we have not checked (e.g.
// a future 3.x flash, or any -pro id) keeps its own default instead of silently
// inheriting one of these. First match wins, so keep a longer prefix above a
// shorter one it extends.
//
// - 2.5-flash-lite: 'none' turns thinking off. (gemini-2.5-flash itself is gone,
//   #3009; a saved id resolves to 3.8 Flash before it gets here.)
// - 3.8-flash: thinking cannot be turned off; its levels are low/medium/high
//   (https://ai.google.dev/gemini-api/docs/thinking, read 2026-10-07). Measured on
//   the OpenAI-compat surface 2026-10-15: 'minimal' is a 400 ("Thinking level
//   MINIMAL is not supported for this model"), while 'none' is a 200 that still
//   thinks — about the same hidden tokens as 'low'. So send 'low', the floor the
//   docs name, rather than rely on Google quietly remapping 'none'. A 400 here
//   would NOT fall back: shouldFallback() fails over on a 5xx, a 429 or an
//   out-of-credits refusal only. This matches the transcription client (the `thinking` field on the gemini rows
//   in stt-models.ts).
const GEMINI_REASONING_EFFORT_BY_PREFIX: ReadonlyArray<readonly [prefix: string, effort: string]> = [
  ['gemini-2.5-flash-lite', 'none'],
  ['gemini-3.8-flash', 'low'],
];

const OPENAI_COMPAT_ADAPTERS: Record<OpenAICompatProvider, OpenAICompatAdapter> = {
  cerebras: {
    baseUrl: 'https://api.cerebras.ai/v1',
    apiKeyEnv: ['CEREBRAS_API_KEY'],
    errorLogLabel: 'Cerebras API',
    errorChatLabel: 'Cerebras chat',
    extraBody: () => ({ reasoning_effort: 'low' }),
  },
  groq: {
    baseUrl: 'https://api.groq.com/openai/v1',
    apiKeyEnv: ['GROQ_API_KEY'],
    errorLogLabel: 'Groq LLM API',
    errorChatLabel: 'Groq chat',
    // The output ceiling comes from its llm-models.ts row (maxOutputTokens).
    extraBody: () => ({ reasoning_effort: 'low' }),
  },
  grok: {
    baseUrl: 'https://api.x.ai/v1',
    apiKeyEnv: [...XAI_API_KEY_ENV],
    errorLogLabel: 'SpaceXAI Grok API',
    errorChatLabel: 'SpaceXAI Grok chat',
    extraBody: () => ({ reasoning_effort: 'none' }),
    extraBodyFirst: true,
  },
  // GPT-5 family on /v1/chat/completions only supports the default
  // `temperature` (1), so `temperature: 0` errors and buildBody drops it.
  // `reasoning_effort: 'none'` is the lowest-latency setting gpt-5.6-luna accepts
  // (none|low|medium|high|xhigh|max, default medium; `'minimal'` is NOT accepted)
  // and keeps post-processing fast/cheap. Verified against the OpenAI model doc
  // 2026-09-25: https://developers.openai.com/api/docs/models/gpt-5.6-luna
  openai: {
    baseUrl: 'https://api.openai.com/v1',
    apiKeyEnv: ['OPENAI_API_KEY'],
    errorLogLabel: 'OpenAI API',
    errorChatLabel: 'OpenAI chat',
    extraBody: () => ({ reasoning_effort: 'none' }),
    omitTemperature: true,
  },
  // Gemini exposes an OpenAI-compatible surface that accepts the shared chat
  // payload unchanged. Verified 2026-06-19.
  gemini: {
    baseUrl: 'https://generativelanguage.googleapis.com/v1beta/openai',
    apiKeyEnv: [...GEMINI_API_KEY_ENV],
    errorLogLabel: 'Gemini API',
    errorChatLabel: 'Gemini chat',
    extraBody: (model) => {
      const effort = GEMINI_REASONING_EFFORT_BY_PREFIX.find(([prefix]) => model.startsWith(prefix))?.[1];
      return effort ? { reasoning_effort: effort } : {};
    },
    // Gemini 3.x removed the sampling parameters (Gemini API changelog
    // 2026-11-02, #3009), so only the 2.5 rows still get `temperature: 0`.
    // Matches generationConfig() in providers/gemini.ts.
    omitTemperature: (model) => !model.startsWith('gemini-2.5-'),
  },
  // Mistral's chat/completions accepts the shared chat payload unchanged.
  // Verified 2026-06-19.
  mistral: {
    baseUrl: 'https://api.mistral.ai/v1',
    apiKeyEnv: ['MISTRAL_API_KEY'],
    errorLogLabel: 'Mistral API',
    errorChatLabel: 'Mistral chat',
  },
};

/** The request body sent to `provider` for `model`. */
export function buildOpenAICompatBody(
  provider: OpenAICompatProvider,
  payload: CorrectionRequestPayload,
  model: string,
): Record<string, unknown> {
  const adapter = OPENAI_COMPAT_ADAPTERS[provider];
  const { temperature, ...withoutTemperature } = payload;
  const omit = typeof adapter.omitTemperature === 'function'
    ? adapter.omitTemperature(model)
    : adapter.omitTemperature === true;
  const shared = omit ? withoutTemperature : payload;
  const transcript = payload.messages.filter((message) => message.role === 'user').map((message) => message.content).join('');
  const maxOutputTokens = correctionOutputLimit(provider, model, transcript);
  const cap = maxOutputTokens === undefined ? {}
    : provider === 'gemini' ? { max_tokens: maxOutputTokens }
    : { max_completion_tokens: maxOutputTokens };
  const extra = adapter.extraBody?.(model);
  return adapter.extraBodyFirst
    ? { model, ...extra, ...shared, ...cap, stream: false }
    : { model, ...shared, ...cap, ...extra, stream: false };
}

// A missing/unrecognized `usage` block is billed by the shared char-based
// estimate (estimateMissingLLMUsage in llm-fetch.ts), never at 0.
function reportMissingUsage(
  provider: string,
  payload: CorrectionRequestPayload,
  json: unknown,
  requestId: string
): GroqUsage {
  let completionChars = 0;
  if (isRecord(json)) {
    const choices = json['choices'];
    const message = Array.isArray(choices) && isRecord(choices[0]) ? choices[0]['message'] : undefined;
    const content = isRecord(message) ? message['content'] : undefined;
    completionChars = typeof content === 'string' ? content.length : JSON.stringify(json).length;
  }

  return estimateMissingLLMUsage(provider, promptCharCount(payload.messages), completionChars, requestId);
}

export async function requestOpenAICompatibleChat(
  provider: OpenAICompatProvider,
  payload: CorrectionRequestPayload,
  requestId: string,
  model: string,
  signal?: AbortSignal,
): Promise<OpenAICompatChatResult> {
  const config = OPENAI_COMPAT_ADAPTERS[provider];
  const apiKey = requireLLMApiKey(provider, ...config.apiKeyEnv);
  const { json, usage } = await fetchLLMWithTimeout(
    provider,
    `${config.baseUrl}/chat/completions`,
    {
      method: 'POST',
      signal,
      headers: {
        Authorization: `Bearer ${apiKey}`,
        'content-type': 'application/json',
      },
      body: JSON.stringify(buildOpenAICompatBody(provider, payload, model)),
    },
    async (response) => {
      if (!response.ok) {
        // Never the body: an LLM 400 can quote the transcript or prompt it
        // rejected (#2163). Status, error code/type and request id only.
        const upstreamError = await readUpstreamError(response);
        const outOfCredits = reportIfOutOfCredits('llm', provider, upstreamError);
        logJsonEvent('error', `${config.errorLogLabel} returned error`, {
          requestId,
          ...upstreamErrorLogFields(upstreamError.fields),
          ...(outOfCredits ? { quotaExhausted: outOfCredits } : {}),
        });
        throw new LLMRequestError(
          `${config.errorChatLabel} failed with status ${response.status}`,
          response.status,
          provider,
          outOfCredits ?? undefined,
          saysOutOfCredits(provider, outOfCredits, upstreamError),
        );
      }

      const json = await readLLMJson(response, provider, requestId);
      const usage = isRecord(json) && isGroqUsage(json['usage']) ? (json['usage'] as GroqUsage) : undefined;
      return { json, usage };
    },
    requestId,
    computeLLMRequestTimeoutMs(transcriptCharCount(payload.messages)),
  );

  const costUsd = computeLLMChatCost(provider, model, usage ?? reportMissingUsage(provider, payload, json, requestId));

  return {
    raw: json,
    usage,
    costUsd,
  };
}
