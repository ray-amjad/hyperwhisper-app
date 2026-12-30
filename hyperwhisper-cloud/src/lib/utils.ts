// GENERAL UTILITY HELPERS
// Shared helpers for type guards, rounding, and retry operations

import { setTimeout as delay } from 'node:timers/promises';

/**
 * Type guard for plain object values
 */
export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null;
}

/**
 * Round a numeric value to the nearest tenth, guarding against NaN/Infinity.
 */
export function roundToTenth(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }

  const rounded = Math.round((value + Number.EPSILON) * 10) / 10;
  return Math.abs(rounded) < Number.EPSILON ? 0 : rounded;
}

/** Display balances conservatively. Admission and settlement use their own rounding. */
export function floorToTenth(value: number): number {
  if (!Number.isFinite(value)) return 0;
  // Allow for floating-point subtraction at an exact tenth (2.8 - 0.1).
  const tenths = value * 10;
  return Math.floor(tenths + Math.abs(tenths) * Number.EPSILON) / 10;
}

/**
 * Round a numeric value up to the next tenth, ensuring non-negative output.
 */
export function roundUpToTenth(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }

  const rounded = Math.ceil((value - Number.EPSILON) * 10) / 10;
  return rounded <= 0 ? 0 : rounded;
}

/**
 * Retry configuration options
 */
export interface RetryOptions {
  /** Stop pending backoff and further attempts when the caller disconnects. */
  signal?: AbortSignal;
  /** Maximum number of retry attempts (default: 3) */
  maxRetries?: number;
  /** Initial delay in milliseconds (default: 1000ms) */
  initialDelayMs?: number;
  /** Backoff multiplier for exponential delay (default: 2) */
  backoffMultiplier?: number;
  /** Optional callback invoked before each retry attempt */
  onRetry?: (attempt: number, error: Error, delayMs: number) => void;
  /**
   * Optional filter: return false to throw `error` at once instead of
   * retrying it. Default: every error is retried.
   */
  shouldRetry?: (error: Error) => boolean;
}

/**
 * Retry an async operation with exponential backoff
 */
export async function retryWithBackoff<T>(
  fn: () => Promise<T>,
  options: RetryOptions = {}
): Promise<T> {
  const {
    maxRetries = 3,
    initialDelayMs = 1000,
    backoffMultiplier = 2,
    onRetry,
    shouldRetry,
  } = options;

  let lastError: Error | undefined;

  for (let attempt = 0; attempt <= maxRetries; attempt++) {
    options.signal?.throwIfAborted();
    try {
      return await fn();
    } catch (error) {
      lastError = error instanceof Error ? error : new Error(String(error));

      if (attempt === maxRetries || (shouldRetry && !shouldRetry(lastError))) {
        throw lastError;
      }

      const delayMs = initialDelayMs * Math.pow(backoffMultiplier, attempt);

      if (onRetry) {
        onRetry(attempt + 1, lastError, delayMs);
      }

      if (options.signal) await delay(delayMs, undefined, { signal: options.signal });
      else await new Promise(resolve => setTimeout(resolve, delayMs));
    }
  }

  // Unreachable for maxRetries >= 0 (the loop always runs once and either
  // returns or throws). A negative maxRetries skips the loop entirely, which
  // used to throw `undefined` through the non-null assertion.
  throw lastError ?? new Error('withRetry: no attempt was made');
}
