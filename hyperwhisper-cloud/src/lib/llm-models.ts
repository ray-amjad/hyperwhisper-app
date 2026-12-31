// LLM MODEL REGISTRY
// One row per (provider, model) for the /post-process LLMs: the wire id sent as
// the request `model`, the served label (X-LLM-Provider header / log), the
// default flag, the billing rates and the output cap. The allowlist, served
// names, provider defaults and the post-processing cost all read this table, so
// a model change is one row here plus its cloud-pp-catalog.json row.
//
// Rows MUST match shared-app-classification/cloud-pp-catalog.json (ids, the
// isDefault row, base-tier prices): src/providers/llm-dispatch.test.ts and the
// parity block in src/lib/cost-calculator.test.ts check it.

import { CHARS_PER_TOKEN_ESTIMATE, countCjkChars, roundUsd, type GroqUsage } from './cost-calculator';
import { GEMINI_3_8_FLASH_PRICE, type GeminiTokenPrice } from './gemini-prices';

export type LLMProvider = 'cerebras' | 'groq' | 'anthropic' | 'grok' | 'openai' | 'gemini' | 'mistral';

export interface LLMChatRate {
  promptPerToken: number;
  completionPerToken: number;
}

export interface LLMModelRow {
  provider: LLMProvider;
  /** The id a client sends as X-LLM-Model and we send upstream as `model`. */
  model: string;
  /** Public label for the X-LLM-Provider response header and the log. */
  servedName: string;
  /** The provider's default: a missing or unknown X-LLM-Model resolves here. Exactly one per provider. */
  isDefault?: true;
  /** Base USD per token, including prompts exactly at the longPrompt threshold. */
  rate: LLMChatRate;
  /**
   * Above this many total input tokens (including cached tokens), the
   * whole request uses the higher rates, including output.
   */
  longPrompt?: { thresholdTokens: number; rate: LLMChatRate };
  /** Anthropic only: cache write / read multipliers on the tier's input rate. */
  cache?: { writeMultiplier: number; readMultiplier: number };
  /**
   * Minimum output budget for Groq and Anthropic. For Gemini, extra tokens
   * added to the visible correction budget before applying the output ceiling.
   */
  maxOutputTokens?: number;
}

const M = 1_000_000;

/** A Gemini price as a chat rate: the prompt is text, so it bills the text-input rate. */
function geminiChatRate(price: GeminiTokenPrice): LLMChatRate {
  return { promptPerToken: price.textInputPerToken, completionPerToken: price.outputPerToken };
}

// Rates are USD per-1M ÷ 1e6, the ACTUAL billing constants (cloud-pp-catalog.json
// is the display source of truth). Re-confirmed against live provider pricing 2026-06-19.
export const LLM_MODELS: readonly LLMModelRow[] = [
  // Cerebras GPT-OSS-120B.
  { provider: 'cerebras', model: 'gpt-oss-120b', servedName: 'cerebras-gpt-oss-120b', isDefault: true,
    rate: { promptPerToken: 0.35 / M, completionPerToken: 0.75 / M } },

  // Groq GPT-OSS-120B. Groq is the one OpenAI-compatible provider whose default
  // is not a usable ceiling: when the request omits a cap it applies a low
  // default (its reasoning docs cite 1,024), and openai/gpt-oss-120b spends
  // reasoning tokens from that same budget. Long dictations therefore came back
  // finish_reason=length. We return the raw transcript at no charge in that case.
  // Keep short requests at 4,096 because Groq counts the requested cap for TPM.
  { provider: 'groq', model: 'openai/gpt-oss-120b', servedName: 'groq-gpt-oss-120b', isDefault: true,
    rate: { promptPerToken: 0.15 / M, completionPerToken: 0.60 / M }, maxOutputTokens: 4096 },

  // Anthropic Claude Haiku 5.5. Undated id on purpose: Anthropic's undated
  // aliases are the supported form, and a pinned snapshot is what left the
  // client on Haiku 4.5 after Haiku 5.5 shipped. Two tiers: up to 100K total
  // input tokens $0.10 / $0.50 per 1M, above it $0.50 / $2.50 for the whole
  // request. Cache writes 1.25x and reads 0.10x the tier's input rate (5-minute
  // TTL) — ASSUMED unchanged from Haiku 4.5, Anthropic's standard multipliers.
  // The tier a request lands in prices EVERY token of that request, output and
  // both cache buckets included, not just the tokens past the threshold.
  // The Messages API requires an explicit output ceiling.
  { provider: 'anthropic', model: 'claude-haiku-5-5', servedName: 'claude-haiku-5-5', isDefault: true,
    rate: { promptPerToken: 0.10 / M, completionPerToken: 0.50 / M },
    longPrompt: { thresholdTokens: 100_000, rate: { promptPerToken: 0.50 / M, completionPerToken: 2.50 / M } },
    cache: { writeMultiplier: 1.25, readMultiplier: 0.10 },
    maxOutputTokens: 8192 },

  // SpaceXAI Grok 4.3.
  { provider: 'grok', model: 'grok-4.3', servedName: 'xai-grok-4.3', isDefault: true,
    rate: { promptPerToken: 1.25 / M, completionPerToken: 2.50 / M } },

  // OpenAI GPT-6 Luna (chat/completions). $0.10/$0.50 per 1M, the list price at
  // https://developers.openai.com/api/docs/pricing and
  // https://developers.openai.com/api/docs/models/gpt-6-luna (read 2026-12-17
  // and 2027-01-01). It is the only OpenAI row and so the
  // default: a missing or unknown X-LLM-Model resolves here and bills at this
  // rate. That covers gpt-5.6-luna (retired from the lineup 2026-12-17; old
  // clients still send it) and gpt-5-mini / gpt-5-nano (their only snapshots
  // were removed 2026-12-11), the open-mistral-nemo precedent.
  // Above 272,000 input tokens OpenAI bills the whole request at $0.20/$0.75.
  // No maxOutputTokens: we send OpenAI no cap, and the model's own (128,000) is
  // far above any correction we ask for.
  { provider: 'openai', model: 'gpt-6-luna', servedName: 'openai-gpt-6-luna', isDefault: true,
    rate: { promptPerToken: 0.10 / M, completionPerToken: 0.50 / M },
    longPrompt: { thresholdTokens: 272_000, rate: { promptPerToken: 0.20 / M, completionPerToken: 0.75 / M } } },

  // Google Gemini (OpenAI-compatible endpoint). https://ai.google.dev/gemini-api/docs/pricing
  // One post-processing row, 3.8 Flash, the catalog isDefault row: a request with
  // no (or an unknown) X-LLM-Model resolves to it and bills at its rate. Retired
  // ids old clients still send land there too: gemini-2.5-flash (deprecated
  // 2026-11-02; Ray, #3009) and gemini-2.5-flash-lite (dropped from the PP lineup
  // 2026-12-17; there is no 3.5 Flash Lite PP row on purpose). 2.5 Flash Lite is
  // still a speech-to-text model (stt-models.ts) — only its PP row is gone.
  // 3.8 Flash is INTRODUCTORY pricing — $0.75/$3.75 per 1M runs to 2026-12-31.
  // The price is shared with the STT row for the same id (gemini-prices.ts,
  // which says what else changes with it).
  { provider: 'gemini', model: 'gemini-3.8-flash', servedName: 'gemini-3.8-flash', isDefault: true,
    rate: geminiChatRate(GEMINI_3_8_FLASH_PRICE), maxOutputTokens: 4096 },

  // Mistral (chat/completions). https://mistral.ai/pricing + docs.mistral.ai
  // `mistral-small-latest` resolves to Mistral Small 4: the model-specific docs
  // list $0.15/$0.60, which conflicts with the lower pricing-tile figure — we
  // bill at the higher (model-docs) rate, the billing-safe choice. The retired
  // Nemo model is no longer a row; old clients still sending its id resolve to
  // `mistral-small-latest` and are billed at that rate.
  // Re-confirm against live provider pages before secrets go live.
  { provider: 'mistral', model: 'mistral-small-latest', servedName: 'mistral-small-latest', isDefault: true,
    rate: { promptPerToken: 0.15 / M, completionPerToken: 0.60 / M } },
];

export const LLM_PROVIDERS: readonly LLMProvider[] = [
  'cerebras', 'groq', 'anthropic', 'grok', 'openai', 'gemini', 'mistral',
];

function defaultRowFor(provider: LLMProvider): LLMModelRow {
  const row = LLM_MODELS.find((r) => r.provider === provider && r.isDefault);
  if (!row) throw new Error(`llm-models: no default row for ${provider}`);
  return row;
}

/** The provider's rows, the default first. */
export function llmModelsFor(provider: LLMProvider): LLMModelRow[] {
  const rows = LLM_MODELS.filter((r) => r.provider === provider);
  return [...rows.filter((r) => r.isDefault), ...rows.filter((r) => !r.isDefault)];
}

/**
 * The row for (provider, model). An id with no row of its own resolves to the
 * provider default, so header/catalog drift never bills $0 or an unknown rate
 * (fail-closed) and never sends an id we have not allowlisted.
 */
export function llmModelRow(provider: LLMProvider, model: string): LLMModelRow {
  return LLM_MODELS.find((r) => r.provider === provider && r.model === model) ?? defaultRowFor(provider);
}

export function defaultModelFor(provider: LLMProvider): string {
  return defaultRowFor(provider).model;
}

/** Whether `model` is an allowlisted X-LLM-Model id for `provider`. */
export function isAllowedLLMModel(provider: LLMProvider, model: string): boolean {
  return LLM_MODELS.some((r) => r.provider === provider && r.model === model);
}

/** Served name for the X-LLM-Provider response header / log. */
export function servedLLMName(provider: LLMProvider, model: string): string {
  return llmModelRow(provider, model).servedName;
}

/** Budget one token per CJK character for holds and output limits only. */
export function estimateCorrectionTokens(text: string): number {
  const cjk = countCjkChars(text);
  return cjk + (text.length - cjk) / CHARS_PER_TOKEN_ESTIMATE;
}

/** Leave 25% above the estimated correction for markers and edits. */
export function correctionOutputLimit(provider: LLMProvider, model: string, transcript: string): number | undefined {
  const cap = llmModelRow(provider, model).maxOutputTokens;
  if (cap === undefined) return undefined;
  const correction = Math.ceil(1.25 * estimateCorrectionTokens(transcript));
  if (provider === 'groq') {
    // Reasoning spends the same completion budget. Scale it down on short
    // dictations so they keep the 4,096-token floor for Groq's TPM limit.
    return Math.max(cap, correction + Math.min(8192, correction));
  }
  if (provider === 'gemini') {
    // Flash needs room for thinking even on short requests.
    return Math.min(65_536, cap + correction);
  }
  return Math.max(cap, correction);
}

function rateForPrompt(row: LLMModelRow, totalInputTokens: number): LLMChatRate {
  return row.longPrompt && totalInputTokens > row.longPrompt.thresholdTokens ? row.longPrompt.rate : row.rate;
}

/** USD for one OpenAI-compatible chat call, at the (provider, model) row's rate. */
export function computeLLMChatCost(provider: LLMProvider, model: string, usage: GroqUsage): number {
  // OpenAI's prompt_tokens already includes cached input.
  const rate = rateForPrompt(llmModelRow(provider, model), usage.prompt_tokens);
  const promptCost = usage.prompt_tokens * rate.promptPerToken;
  // Gemini can include thinking in the total alone. Never add it again
  // when the completion count already covers the full output.
  const outputTokens = provider === 'gemini' && Number.isFinite(usage.total_tokens)
    ? Math.max(usage.completion_tokens, usage.total_tokens - usage.prompt_tokens)
    : usage.completion_tokens;
  const completionCost = outputTokens * rate.completionPerToken;
  return roundUsd(promptCost + completionCost);
}

/**
 * USD for one Anthropic Messages call, at the model's row (tiers + cache).
 * `inputTokens` is the uncached input delta; cache buckets are billed
 * separately. The tier is decided by the whole prompt — all three input
 * buckets together.
 */
export function computeAnthropicCost(
  model: string,
  inputTokens: number,
  outputTokens: number,
  cacheCreationTokens: number = 0,
  cacheReadTokens: number = 0,
): number {
  const row = llmModelRow('anthropic', model);
  const totalInputTokens = inputTokens + cacheCreationTokens + cacheReadTokens;
  const rate = rateForPrompt(row, totalInputTokens);
  const cache = row.cache ?? { writeMultiplier: 1, readMultiplier: 1 };
  const promptCost = inputTokens * rate.promptPerToken;
  const completionCost = outputTokens * rate.completionPerToken;
  const cacheWriteCost = cacheCreationTokens * rate.promptPerToken * cache.writeMultiplier;
  const cacheReadCost = cacheReadTokens * rate.promptPerToken * cache.readMultiplier;
  return roundUsd(promptCost + completionCost + cacheWriteCost + cacheReadCost);
}
