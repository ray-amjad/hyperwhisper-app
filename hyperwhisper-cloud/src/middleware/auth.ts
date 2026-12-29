// AUTHENTICATION HELPERS
// Validates license keys and device trial identifiers

import { LICENSE_API_TIMEOUT_MS, licenseApiBaseUrl } from '../lib/constants';
import { canonicalAccountKey } from '../lib/account-key';
import { cacheLicense, getCachedLicense } from '../lib/redis';
import type { CachedLicense } from '../lib/redis-core';
import { INTERNAL_SECRET_HEADER, internalSecret } from '../lib/internal-secret';
import { invalidLicenseResponse, licenseCheckUnavailableResponse, licenseRequiredResponse } from '../lib/responses';
import { isRecord } from '../lib/utils';
import { licenseLookupLimitResponse } from './rate-limit';

export interface AuthContext {
  identifier: string; // license key
  credits: number;
  licenseKey: string;
  /**
   * The licence API's opaque per-user `credit_pool_id` (#2026). Credit holds
   * are counted per pool, so one user's keys share one hold budget. Absent
   * (website not deployed yet, secret unset): holds are per key.
   */
  creditPoolId?: string;
}

// An HMAC in hex today; anything outside this shape is dropped, not trusted
// into a Redis key name.
const CREDIT_POOL_ID_PATTERN = /^[A-Za-z0-9_-]{16,128}$/;

export function readCreditPoolId(value: unknown): string | undefined {
  return typeof value === 'string' && CREDIT_POOL_ID_PATTERN.test(value) ? value : undefined;
}

/** The end of a temporary test key, from the licence API's `expires_at`; nothing for any other key. */
export function readExpiry(reply: unknown): { expiresAtMs?: number } {
  const value = isRecord(reply) ? reply.expires_at : undefined;
  const expiresAtMs = typeof value === 'string' ? Date.parse(value) : NaN;
  return Number.isNaN(expiresAtMs) ? {} : { expiresAtMs };
}

export interface AuthInput {
  licenseKey?: string;
  /**
   * `getClientIP` of the request. Lookups the cache cannot answer are counted
   * against it; without one they share the `unknown` bucket.
   */
  clientIP?: string;
}

export type AuthOutcome =
  | 'accepted'
  | 'missing_key'
  | 'cached_invalid'
  | 'lookup_rate_limited'
  | 'api_invalid'
  | 'api_invalid_json'
  | 'api_status_body_mismatch'
  | 'api_transient_status'
  | 'api_unexpected_status'
  | 'api_timeout'
  | 'api_network_error';

export interface AuthDiagnostics {
  source: 'missing' | 'cache' | 'api' | 'rate_limit';
  outcome: AuthOutcome;
  cacheHit: boolean;
  elapsedMs: number;
  apiElapsedMs?: number;
  apiErrorCode?: string;
  apiErrorType?: 'dom_exception' | 'type_error' | 'error' | 'unknown';
  upstreamStatus?: number;
}

export function authDiagnosticsForLog(diagnostics: AuthDiagnostics): Record<string, unknown> {
  return {
    authSource: diagnostics.source,
    authOutcome: diagnostics.outcome,
    authCacheHit: diagnostics.cacheHit,
    authElapsedMs: diagnostics.elapsedMs,
    authApiElapsedMs: diagnostics.apiElapsedMs,
    authApiErrorCode: diagnostics.apiErrorCode,
    authApiErrorType: diagnostics.apiErrorType,
    authUpstreamStatus: diagnostics.upstreamStatus,
  };
}

export type AuthResult =
  | { ok: true; value: AuthContext; diagnostics: AuthDiagnostics }
  | { ok: false; response: Response; diagnostics: AuthDiagnostics };

interface ApiValidationResult {
  /** The key as the site stores it: the one spelling its cache and holds use. */
  licenseKey: string;
  /** The site answered for the key: accepted, or refused. False: nobody knows. */
  hasVerdict: boolean;
  isValid: boolean;
  credits: number;
  creditPoolId?: string;
  outcome: AuthOutcome;
  elapsedMs: number;
  errorCode?: string;
  errorType?: AuthDiagnostics['apiErrorType'];
  upstreamStatus?: number;
}

function stableErrorCode(error: unknown): string | undefined {
  if (!isRecord(error) || !isRecord(error.cause) || typeof error.cause.code !== 'string') {
    return undefined;
  }
  return /^[A-Z0-9_]{1,40}$/.test(error.cause.code) ? error.cause.code : undefined;
}

function errorType(error: unknown): AuthDiagnostics['apiErrorType'] {
  if (error instanceof DOMException) return 'dom_exception';
  if (error instanceof TypeError) return 'type_error';
  if (error instanceof Error) return 'error';
  return 'unknown';
}

async function validateLicenseViaApi(licenseKey: string): Promise<ApiValidationResult> {
  const startedAt = performance.now();
  const apiBase = licenseApiBaseUrl();
  const validateUrl = `${apiBase}/api/license/validate`;
  // Proves the call is this service's, so the site counts it on the cloud's own
  // allowance. Unset: the site answers it on the public per-IP one.
  const secret = internalSecret();

  try {
    // Taken BEFORE the request goes out: the pool balance cache orders replies
    // by when the site was asked (#2026), see `WRITE_POOL_BALANCE_SCRIPT`.
    const issuedAtMs = Date.now();
    const response = await fetch(validateUrl, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        ...(secret ? { [INTERNAL_SECRET_HEADER]: secret } : {}),
      },
      body: JSON.stringify({
        license_key: licenseKey,
        include_credits: true,
      }),
      signal: AbortSignal.timeout(LICENSE_API_TIMEOUT_MS),
    });

    const responseText = await response.text();
    let data: { valid?: boolean; credits?: number; creditPoolId?: string; expiresAtMs?: number; matchedUpperCase?: boolean } = {};

    try {
      const parsed: unknown = JSON.parse(responseText);
      if (isRecord(parsed)) {
        data = {
          valid: typeof parsed.valid === 'boolean' ? parsed.valid : undefined,
          credits: typeof parsed.credits === 'number' && Number.isFinite(parsed.credits)
            ? parsed.credits
            : undefined,
          creditPoolId: readCreditPoolId(parsed.credit_pool_id),
          ...readExpiry(parsed),
          matchedUpperCase: parsed.matched_upper_case === true,
        };
      }
    } catch {
      // Do not log the response body. It can contain account data or an
      // upstream error that repeats a credential. `data` stays empty: no verdict.
    }

    const isValid = data.valid === true;
    const credits = data.credits ?? 0;
    const apiElapsedMs = Math.round(performance.now() - startedAt);

    const statusBodyMismatch = !response.ok && isValid;
    const isTransientStatus = response.status === 429 || response.status >= 500;
    const accepted = response.ok && isValid;
    // Only a readable yes on a success, or a readable no on a success or a 400,
    // is about the key. Anything else (another status, a proxy's page, a reply
    // with no `valid` in it) means the check failed (#2059).
    const refused = (response.ok || response.status === 400) && data.valid === false;
    const hasVerdict = accepted || refused;
    const verdict = {
      isValid: accepted,
      credits: accepted ? credits : 0,
      ...(accepted && data.creditPoolId ? { creditPoolId: data.creditPoolId } : {}),
    };

    // The site also takes a key typed in lower case (#2938) and says so. From
    // here on it is the stored key: one cache entry, which a revoke or rotation
    // overwrites, and one credit hold account.
    const storedKey = accepted && data.matchedUpperCase ? licenseKey.toUpperCase() : licenseKey;

    // A failed check fails closed but is never cached, so a later request asks
    // the licensing API again.
    if (hasVerdict) {
      await cacheLicense(storedKey, {
        ...verdict,
        cachedAt: new Date().toISOString(),
        issuedAtMs,
        ...(accepted && data.expiresAtMs !== undefined ? { expiresAtMs: data.expiresAtMs } : {}),
      });
    }

    const outcome: AuthOutcome = statusBodyMismatch
      ? 'api_status_body_mismatch'
      : isTransientStatus
        ? 'api_transient_status'
        : !response.ok
          ? response.status !== 400
            ? 'api_unexpected_status'
            : refused
              ? 'api_invalid'
              : 'api_invalid_json'
          : accepted
            ? 'accepted'
            : refused
              ? 'api_invalid'
              : 'api_invalid_json';

    return {
      licenseKey: storedKey,
      hasVerdict,
      ...verdict,
      outcome,
      elapsedMs: apiElapsedMs,
      upstreamStatus: response.status,
    };
  } catch (error) {
    // Network/DNS/timeout failure — we could not reach the license API, so we
    // cannot conclude the license is invalid. Do NOT cache: caching invalid
    // here would lock a paying user out for the full TTL. Fail this request
    // closed; the next request retries against the API.
    const timedOut = error instanceof DOMException
      && (error.name === 'TimeoutError' || error.name === 'AbortError');
    return {
      licenseKey,
      hasVerdict: false,
      isValid: false,
      credits: 0,
      outcome: timedOut ? 'api_timeout' : 'api_network_error',
      elapsedMs: Math.round(performance.now() - startedAt),
      errorCode: stableErrorCode(error),
      errorType: errorType(error),
    };
  }
}

export { canonicalAccountKey };

/** The licence cache entry, when the key admission script already read it. */
export interface LicenseCacheRead {
  /** `null` is a cache miss. */
  entry: CachedLicense | null;
  /** `performance.now()` when that read went out, so `elapsedMs` includes it. */
  startedAt: number;
}

export async function validateAuth(
  input: AuthInput,
  forceRefresh = false,
  cacheRead?: LicenseCacheRead,
): Promise<AuthResult> {
  const startedAt = cacheRead?.startedAt ?? performance.now();
  const licenseKey = canonicalAccountKey(input.licenseKey);

  // HyperWhisper Cloud is licensed-only: a valid license key (which carries the
  // credit balance) is required for every request. There is no anonymous/trial
  // path — without a key the request is rejected before any provider work.
  if (!licenseKey) {
    return {
      ok: false,
      response: licenseRequiredResponse(),
      diagnostics: {
        source: 'missing',
        outcome: 'missing_key',
        cacheHit: false,
        elapsedMs: Math.round(performance.now() - startedAt),
      },
    };
  }

  const accept = (key: string, licence: { credits: number; creditPoolId?: string }): AuthContext => ({
    identifier: key,
    credits: licence.credits,
    licenseKey: key,
    ...(licence.creditPoolId ? { creditPoolId: licence.creditPoolId } : {}),
  });

  if (!forceRefresh) {
    const cached = cacheRead ? cacheRead.entry : await getCachedLicense(licenseKey);
    const upperKey = licenseKey.toUpperCase();
    // Not seen as typed: it may be a known key typed in lower case. A refusal
    // under that spelling is not one for this key (an old imported key can hold
    // lower-case letters), so only the site can refuse it.
    const upperCached = !cached && upperKey !== licenseKey ? await getCachedLicense(upperKey) : null;
    const hit = cached ?? (upperCached?.isValid ? upperCached : null);
    if (hit) {
      const diagnostics: AuthDiagnostics = {
        source: 'cache',
        outcome: hit.isValid ? 'accepted' : 'cached_invalid',
        cacheHit: true,
        elapsedMs: Math.round(performance.now() - startedAt),
      };
      return hit.isValid
        ? { ok: true, value: accept(cached ? licenseKey : upperKey, hit), diagnostics }
        : { ok: false, response: invalidLicenseResponse(), diagnostics };
    }
  }

  // The site's allowance is shared by every caller in the region, so each
  // lookup it is asked for, forced refreshes included, counts on the caller's.
  const limited = await licenseLookupLimitResponse(input.clientIP ?? 'unknown');
  if (limited) {
    return {
      ok: false,
      response: limited,
      diagnostics: {
        source: 'rate_limit',
        outcome: 'lookup_rate_limited',
        cacheHit: false,
        elapsedMs: Math.round(performance.now() - startedAt),
      },
    };
  }

  const validation = await validateLicenseViaApi(licenseKey);
  const diagnostics: AuthDiagnostics = {
    source: 'api',
    outcome: validation.outcome,
    cacheHit: false,
    elapsedMs: Math.round(performance.now() - startedAt),
    apiElapsedMs: validation.elapsedMs,
    apiErrorCode: validation.errorCode,
    apiErrorType: validation.errorType,
    upstreamStatus: validation.upstreamStatus,
  };
  if (!validation.isValid) {
    const response = validation.hasVerdict ? invalidLicenseResponse() : licenseCheckUnavailableResponse();
    return { ok: false, response, diagnostics };
  }

  return { ok: true, value: accept(validation.licenseKey, validation), diagnostics };
}
