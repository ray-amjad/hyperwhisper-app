// USAGE ROUTE
// GET /usage - Query credit balance and rate limits

import type { Context } from 'hono';
import { CREDITS_PER_MINUTE, LICENSE_API_TIMEOUT_MS, licenseApiBaseUrl } from '../lib/constants';
import { authDiagnosticsForLog, readCreditPoolId, readExpiry, readSettlementRef, validateAuth, type AuthDiagnostics, type AuthResult } from '../middleware/auth';
import { INTERNAL_SECRET_HEADER, internalSecret } from '../lib/internal-secret';
import { generateRequestId } from '../lib/request-id';
import { logEvent } from '../lib/logging';
import { getCachedLicense, cacheLicense, redis } from '../lib/redis';
import { creditPoolBalanceKey } from '../lib/credit-hold-store';
import { toRedactedLogLine } from '../lib/log-redaction';
import { errorResponse, jsonResponse } from '../lib/responses';
import { openRequestGate } from '../middleware/request-gate';
import { floorToTenth } from '../lib/utils';
import { rawQuery } from '../lib/query';
import { ACCOUNT_KEY_FIELDS, readRequestAccountKey } from '../lib/account-key';

export function readFiniteCredits(data: unknown): number | null {
  if (
    typeof data === 'object'
    && data !== null
    && 'credits' in data
    && typeof data.credits === 'number'
    && Number.isFinite(data.credits)
  ) {
    return data.credits;
  }

  return null;
}

/** The one Upstash read `poolCappedCredits` makes. */
export type PoolBalanceReader = () => { get<TData = unknown>(key: string): Promise<TData | null> };

/**
 * A pooled key's balance as the credit-hold script sees it (#2922): the LOWER
 * of the key's own cached credits and the pool entry `cacheLicense` writes for
 * every key of the user (`credit_pool_balance:<poolId>`). A spend on sibling
 * key A rewrites only A's entry and the pool entry, so key B's own entry
 * keeps the balance from before A spent; `RESERVE_HOLD_SCRIPT` already caps
 * B's holds by the pool entry, and /usage must not report credits those holds
 * would refuse. A pool entry HIGHER than the key's never raises it (same
 * min as the script). One Redis GET, no licence API call.
 *
 * Fails open to the key's own credits: no pool entry, an entry that is not
 * the JSON `cacheLicense` writes, non-finite credits, Redis unconfigured (the
 * getter throws) or a Redis error. Same stance as the rest of `redis-core`.
 */
export async function poolCappedCredits(
  credits: number,
  creditPoolId: string,
  store: PoolBalanceReader = () => redis.get(),
): Promise<number> {
  try {
    const raw = await store().get<unknown>(creditPoolBalanceKey(creditPoolId));
    if (raw === null || raw === undefined) return credits;
    // The client JSON-parses reads; an entry stored as a string still parses here.
    const entry: unknown = typeof raw === 'string' ? JSON.parse(raw) : raw;
    const poolCredits = readFiniteCredits(entry);
    return poolCredits === null ? credits : Math.min(credits, poolCredits);
  } catch (error) {
    console.error('Failed to read credit pool balance — using the key balance:', toRedactedLogLine(error));
    return credits;
  }
}

// A failed balance read carries a fixed category, never upstream text: the
// licensing API's error body and a fetch error message can both repeat what was
// sent, and the licence key is in it.
type CreditsLookupError = 'http_error' | 'invalid_response' | 'network_error';

async function getCreditsBalance(
  licenseKey: string,
): Promise<{ credits: number; error?: CreditsLookupError; status?: number; errorName?: string }> {
  const apiBase = licenseApiBaseUrl();

  try {
    // Taken BEFORE the request goes out: the pool balance cache orders replies
    // by when the site was asked (#2026), see `WRITE_POOL_BALANCE_SCRIPT`.
    const issuedAtMs = Date.now();
    const secret = internalSecret();
    const response = await fetch(`${apiBase}/api/license/credits`, {
      method: 'GET',
      // Never in the URL: request logs keep whole URLs (#2012).
      headers: { Authorization: `Bearer ${licenseKey}`, ...(secret ? { [INTERNAL_SECRET_HEADER]: secret } : {}) },
      signal: AbortSignal.timeout(LICENSE_API_TIMEOUT_MS),
    });

    if (!response.ok) {
      return { credits: 0, error: 'http_error', status: response.status };
    }

    const data = await response.json().catch(() => ({}));
    const credits = readFiniteCredits(data);

    if (credits === null) {
      return { credits: 0, error: 'invalid_response', status: response.status };
    }

    // Keep the shared credit pool (#2026): a rewrite without it would make this
    // key's next holds count apart from the user's other keys.
    const creditPoolId = readCreditPoolId((data as { credit_pool_id?: unknown }).credit_pool_id);
    await cacheLicense(licenseKey, {
      isValid: true,
      credits,
      cachedAt: new Date().toISOString(),
      ...(creditPoolId ? { creditPoolId } : {}),
      issuedAtMs,
      ...readExpiry(data),
      ...readSettlementRef(response.headers),
    });

    return { credits };
  } catch (error) {
    // The class name only (TimeoutError, TypeError), never the message.
    const name = error instanceof Error ? error.name : '';
    return { credits: 0, error: 'network_error', errorName: /^\w{1,40}$/.test(name) ? name : 'unknown' };
  }
}

/** The refusal of a key nobody could check; `undefined` for an accepted or a refused key. */
function uncheckedKeyResponse(result: AuthResult): Response | undefined {
  return !result.ok && result.response.status !== 401 ? result.response : undefined;
}

export async function usageRoute(c: Context) {
  const requestId = generateRequestId();
  const startTime = performance.now();
  // `auth: 'route'`: the per-key rate limit runs BEFORE this route's own key
  // lookup (#2010; the gate says why), and the lookup below is /usage's own.
  const gate = await openRequestGate(c, { endpoint: '/usage', auth: 'route' });
  if (!gate.ok) {
    logEvent(requestId, startTime, 'usage.request_rejected', { reason: gate.reason });
    return gate.response;
  }

  // In the query, `/usage` alone also takes `identifier`: the macOS and Windows clients
  // (`NetworkConfig` / `CloudManager`) send the key under that name here.
  // Trimmed (#2461): the cache and the balance lookup below key on it directly.
  const { licenseKey, accountKeySource } = readRequestAccountKey(c, [...ACCOUNT_KEY_FIELDS, 'identifier']);
  const forceRefresh = rawQuery(c.req.url, 'force_refresh') === 'true';

  if (licenseKey) {
    // Per-key rate limit, BEFORE any lookup (see `auth` in RequestGateOptions).
    const admission = await gate.admitKey(licenseKey);
    if (!admission.ok) {
      logEvent(requestId, startTime, 'usage.request_rejected', { reason: admission.reason, status: admission.response.status, accountKeySource });
      return admission.response;
    }

    let isValid = false;
    let credits = 0;
    // Set by every validateAuth call below. A rejection always comes from one,
    // so the invalid_license line can say WHY: a licensing-API timeout or 5xx
    // also fails closed, and without these fields it reads as a bad key.
    let authDiagnostics: AuthDiagnostics | undefined;
    // Its answer when it could not check the key (429 or 503), sent as it is.
    let uncheckedResponse: Response | undefined;

    if (forceRefresh) {
      const cached = await getCachedLicense(licenseKey);
      if (cached?.isValid) {
        const balanceResult = await getCreditsBalance(licenseKey);
        if (balanceResult.error) {
          logEvent(requestId, startTime, 'usage.credits_lookup_failed', {
            error: balanceResult.error,
            status: balanceResult.status,
            errorName: balanceResult.errorName,
            forceRefresh,
          });
          const validation = await validateAuth({ licenseKey, clientIP: gate.clientIP }, true);
          isValid = validation.ok;
          authDiagnostics = validation.diagnostics;
          uncheckedResponse = uncheckedKeyResponse(validation);
          credits = validation.ok ? validation.value.credits : 0;
        } else {
          isValid = true;
          credits = balanceResult.credits;
        }
      } else {
        const validation = await validateAuth({ licenseKey, clientIP: gate.clientIP }, true);
        isValid = validation.ok;
        authDiagnostics = validation.diagnostics;
        uncheckedResponse = uncheckedKeyResponse(validation);
        credits = validation.ok ? validation.value.credits : 0;
      }
    } else {
      const validation = await validateAuth({ licenseKey, clientIP: gate.clientIP });
      isValid = validation.ok;
      authDiagnostics = validation.diagnostics;
      uncheckedResponse = uncheckedKeyResponse(validation);
      credits = validation.ok ? validation.value.credits : 0;
      // Only a CACHED balance can predate a sibling key's spend (#2922). A
      // licence API answer is the site's own pool balance, newer than the
      // pool entry, and was just written to it. The force_refresh branches
      // above need no cap for the same reason: `getCreditsBalance` is a site
      // read, and `validateAuth(…, true)` skips the cache.
      if (validation.ok && validation.diagnostics.source === 'cache' && validation.value.creditPoolId) {
        credits = await poolCappedCredits(credits, validation.value.creditPoolId);
      }
    }

    if (!isValid) {
      logEvent(requestId, startTime, 'usage.request_rejected', {
        reason: uncheckedResponse ? 'license_unchecked' : 'invalid_license',
        accountKeySource,
        ...(uncheckedResponse ? { status: uncheckedResponse.status } : {}),
        ...(authDiagnostics ? authDiagnosticsForLog(authDiagnostics) : {}),
      });
      if (uncheckedResponse) return uncheckedResponse;
      return errorResponse(401, 'Invalid license key', 'The provided license key is invalid or expired');
    }

    const normalizedCredits = floorToTenth(credits);
    const minutesRemaining = Math.floor(normalizedCredits / CREDITS_PER_MINUTE);

    const response = {
      credits_remaining: normalizedCredits,
      minutes_remaining: minutesRemaining,
      credits_per_minute: CREDITS_PER_MINUTE,
      is_licensed: true,
      is_trial: false,
      is_anonymous: false,
    };

    logEvent(requestId, startTime, 'usage.request_ok', { credits_remaining: normalizedCredits, accountKeySource });
    return jsonResponse(response);
  }

  logEvent(requestId, startTime, 'usage.request_rejected', { reason: 'missing_license' });
  return errorResponse(401, 'License required', 'You must provide a valid license_key. HyperWhisper Cloud requires a license key.');
}
