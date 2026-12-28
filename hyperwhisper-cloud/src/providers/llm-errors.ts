import type { OutOfCreditsReason } from '../lib/errors';

/**
 * Provider-neutral failure from an LLM request.
 *
 * Callers use this normalized boundary instead of inspecting vendor response
 * types or parsing error messages. `provider` is optional because some existing
 * producers expose only an upstream status. `quotaExhausted` is for the log
 * only: it never decides a retry or a fallback. `outOfCredits` does, see
 * {@link isOutOfCreditsError}.
 */
export class LLMRequestError extends Error {
  readonly status: number;
  declare readonly provider?: string;
  declare readonly quotaExhausted?: OutOfCreditsReason;
  declare readonly outOfCredits?: true;

  constructor(message: string, status: number, provider?: string, quotaExhausted?: OutOfCreditsReason, outOfCredits = false) {
    super(message);
    this.name = 'LLMRequestError';
    this.status = status;
    if (provider !== undefined) {
      this.provider = provider;
    }
    if (quotaExhausted !== undefined) {
      this.quotaExhausted = quotaExhausted;
    }
    if (outOfCredits) {
      this.outOfCredits = true;
    }
  }
}

/**
 * Whether the provider refused the call because our account with it has run out
 * of credits (`saysOutOfCredits` in utils.ts decides). Only this refusal goes
 * to the fallback: the privacy policy names no other billing reason.
 */
export function isOutOfCreditsError(error: unknown): boolean {
  return error instanceof LLMRequestError && error.outOfCredits === true;
}

/**
 * Our own per-attempt timer ended an LLM request (#782). A 504, so
 * shouldFallback() fails over exactly as for any other 5xx; the subclass only
 * tells callWithRetry not to retry the same provider, which has just stayed
 * silent for the whole bound. An upstream that RETURNS a 504 is a plain
 * LLMRequestError and keeps the usual retries.
 */
export class LLMTimeoutError extends LLMRequestError {
  constructor(message: string, provider: string) {
    super(message, 504, provider);
    this.name = 'LLMTimeoutError';
  }
}

/**
 * No API key is configured for an LLM provider. A 503, so shouldFallback()
 * moves the request to the fallback provider as if this one were down; the
 * subclass tells callWithRetry not to retry, since the env will not change
 * between attempts.
 */
export class LLMMissingKeyError extends LLMRequestError {
  constructor(envName: string, provider: string) {
    super(`${envName} not configured`, 503, provider);
    this.name = 'LLMMissingKeyError';
  }
}

/** The first set env var of `envNames`, or a LLMMissingKeyError naming the first. */
export function requireLLMApiKey(provider: string, ...envNames: [string, ...string[]]): string {
  for (const name of envNames) {
    const value = process.env[name];
    if (value) return value;
  }
  throw new LLMMissingKeyError(envNames[0], provider);
}
