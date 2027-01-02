// THE REQUEST GATE
// The one place every key-accepting route (/transcribe, /post-process, /usage,
// the live-streaming upgrades) runs IP block → auth → per-key rate limit, in
// that order.
//
// Every route keeps that order. `/transcribe` runs the IP-only check for local
// failures and composes IP + key admission for valid requests; other routes
// keep `ipRateLimit` and their existing `openRequestGate` flow.

import type { Context } from 'hono';
import { canonicalAccountKey } from '../lib/account-key';
import { isIPBlocked } from '../lib/redis';
import { isBlockEntry } from '../lib/redis-core';
import { getClientIP } from '../lib/request-id';
import { errorResponse } from '../lib/responses';
import { validateAuth, type AuthContext, type AuthDiagnostics } from './auth';
import { KeyAdmission, type FirstHold } from './key-admission';
import {
  ipBlockReadFor,
  ipRateLimitResponse,
  ipVerdictResponse,
  keyRateLimitResponse,
  keyVerdictResponse,
  type RateLimitBucket,
} from './rate-limit';

export type GateRejection =
  | { ok: false; reason: 'ip_blocked' | 'rate_limited'; response: Response }
  | {
    ok: false;
    reason: 'auth_failed';
    response: Response;
    authDiagnostics: AuthDiagnostics;
    /** The status `validateAuth` answered: 401, or 429/503 when the key could not be checked. */
    authStatus: number;
  };

export interface RequestGateOptions {
  /** The endpoint the rate-limit refusal log names (`/transcribe`, `c.req.path`). */
  endpoint: string;
  /** The per-key buckets, checked as `keyRateLimitResponse` does. Default `['key']`. */
  buckets?: readonly RateLimitBucket[];
  /**
   * `validate` (default): `validateAuth`, then the per-key rate limit on the
   * accepted key. `route`: the rate limit only, and the route does its own key
   * lookup after it. /usage needs that order (#2010): its force refresh calls
   * the site's credits and validate routes, whose per-IP budgets every machine
   * in a Fly region shares, so the key's bucket must run BEFORE any lookup. The
   * key is hashed, so an unknown key getting a bucket costs nothing.
   */
  auth?: 'validate' | 'route';
  /**
   * The WebSocket upgrades answer the IP block and an auth failure as plain
   * text (`Access denied` / `Unauthorized`), as their clients read them; every
   * other route, and every 429 or 503, answers with the JSON error body.
   */
  plainText?: boolean;
}

export type KeyAdmissionResult =
  | { ok: true; auth: AuthContext; authDiagnostics: AuthDiagnostics }
  | GateRejection;

export type RouteKeyAdmission = { ok: true } | GateRejection;

export interface OpenRequestGate {
  ok: true;
  clientIP: string;
  /**
   * Auth then rate limit. `firstHold` names the hold the route asks
   * `validateCredits` for next, so it can be taken in the same round trip.
   */
  admitKey(licenseKey: string | undefined, firstHold?: FirstHold): Promise<KeyAdmissionResult>;
}

/** /transcribe delays its IP check until local header checks are known. */
export interface TranscribeRequestGate extends OpenRequestGate {
  /** Run only the existing IP bucket and block check for an early local answer. */
  checkIp(): Promise<GateRejection | null>;
}

export interface OpenRouteAuthGate {
  ok: true;
  clientIP: string;
  admitKey(licenseKey: string): Promise<RouteKeyAdmission>;
}

function blockedResponse(c: Context, plainText: boolean): Response {
  return plainText
    ? c.text('Access denied', 403)
    : errorResponse(403, 'Access denied', 'Your IP has been temporarily blocked due to abuse');
}

async function finishKeyAdmission(
  c: Context,
  endpoint: string,
  clientIP: string,
  licenseKey: string | undefined,
  key: string | undefined,
  admission: KeyAdmission | undefined,
  buckets: readonly RateLimitBucket[] | undefined,
  plainText: boolean,
): Promise<KeyAdmissionResult> {
  const authResult = await validateAuth({ licenseKey, clientIP }, false, admission?.licenseRead);
  if (!authResult.ok) {
    return {
      ok: false,
      reason: 'auth_failed',
      response: plainText && authResult.response.status === 401 ? c.text('Unauthorized', 401) : authResult.response,
      authDiagnostics: authResult.diagnostics,
      authStatus: authResult.response.status,
    };
  }
  const auth = authResult.value;
  // Typed in lower case (#2938): the script counts and holds under the spelling
  // it was given, so the stored key goes through the separate calls.
  const admitted = auth.licenseKey === key ? admission : undefined;
  const verdict = await admitted?.verdictFor(auth, authResult.diagnostics.source === 'api');
  if (verdict) {
    const refused = keyVerdictResponse(endpoint, verdict);
    if (refused) return { ok: false, reason: 'rate_limited', response: refused };
  } else {
    const limited = await keyRateLimitResponse(endpoint, auth.licenseKey, buckets);
    if (limited) return { ok: false, reason: 'rate_limited', response: limited };
  }
  admitted?.adoptHold(auth);
  return { ok: true, auth, authDiagnostics: authResult.diagnostics };
}

/**
 * /transcribe's local header checks must retain IP precedence, but a valid,
 * cached-key request can run IP and key admission in one ordered script.
 */
export function openTranscribeRequestGate(
  c: Context,
  options: { endpoint: string; onIpAdmitted: () => void; onAdmissionReady: () => void },
): TranscribeRequestGate {
  const clientIP = getClientIP(c);
  let ipCheck: Promise<GateRejection | null> | null = null;
  const checkIp = (): Promise<GateRejection | null> => {
    ipCheck ??= (async () => {
      const limited = await ipRateLimitResponse(options.endpoint, clientIP, c);
      if (limited) return { ok: false, reason: 'rate_limited', response: limited };
      const blockRead = ipBlockReadFor(c, clientIP);
      if (blockRead ? isBlockEntry(blockRead.value) : await isIPBlocked(clientIP)) {
        return { ok: false, reason: 'ip_blocked', response: blockedResponse(c, false) };
      }
      options.onIpAdmitted();
      return null;
    })();
    return ipCheck;
  };

  return {
    ok: true,
    clientIP,
    checkIp,
    admitKey: async (licenseKey: string | undefined, firstHold?: FirstHold): Promise<KeyAdmissionResult> => {
      const key = canonicalAccountKey(licenseKey);
      const canCombine = key !== undefined && key.length <= 128;
      const admission = key ? new KeyAdmission(key, firstHold) : undefined;
      if (canCombine && admission) {
        const combined = await admission.startWithIp(clientIP);
        if (combined) {
          if (combined.ip.verdict.reason === 'timeout') {
            ipVerdictResponse(options.endpoint, combined.ip.verdict);
            // A slow full-IP answer is fail-open. The old IP path then read the
            // block entry separately before starting key admission.
            if (await isIPBlocked(clientIP)) {
              return { ok: false, reason: 'ip_blocked', response: blockedResponse(c, false) };
            }
            options.onIpAdmitted();
            options.onAdmissionReady();
            await admission.start();
          } else if (!combined.ip.verdict.success) {
            const refused = ipVerdictResponse(options.endpoint, combined.ip.verdict);
            return {
              ok: false,
              reason: 'rate_limited',
              response: refused!,
            };
          } else if (combined.ip.blockEntry && isBlockEntry(combined.ip.blockEntry.value)) {
            return { ok: false, reason: 'ip_blocked', response: blockedResponse(c, false) };
          } else if (combined.keyError) {
            options.onIpAdmitted();
            options.onAdmissionReady();
            await admission.start();
          } else {
            options.onIpAdmitted();
            options.onAdmissionReady();
          }
        } else {
          if (admission.combinedConnectionFailed) {
            // The script may have counted IP before its reply was lost. Fail
            // open without spending another IP slot, but still check the block.
            if (await isIPBlocked(clientIP)) {
              return { ok: false, reason: 'ip_blocked', response: blockedResponse(c, false) };
            }
            options.onIpAdmitted();
          } else {
            const ipRejected = await checkIp();
            if (ipRejected) return ipRejected;
          }
          options.onAdmissionReady();
          await admission.start();
        }
      } else {
        const ipRejected = await checkIp();
        if (ipRejected) return ipRejected;
        options.onAdmissionReady();
        await admission?.start();
      }

      try {
        return await finishKeyAdmission(c, options.endpoint, clientIP, licenseKey, key, admission, undefined, false);
      } finally {
        admission?.discard();
      }
    },
  };
}

export async function openRequestGate(
  c: Context,
  options: RequestGateOptions & { auth: 'route' },
): Promise<OpenRouteAuthGate | GateRejection>;
export async function openRequestGate(
  c: Context,
  options: RequestGateOptions & { auth?: 'validate' },
): Promise<OpenRequestGate | GateRejection>;
export async function openRequestGate(
  c: Context,
  options: RequestGateOptions,
): Promise<OpenRequestGate | OpenRouteAuthGate | GateRejection> {
  const plainText = options.plainText ?? false;
  const clientIP = getClientIP(c);
  const blockRead = ipBlockReadFor(c, clientIP);
  if (blockRead ? isBlockEntry(blockRead.value) : await isIPBlocked(clientIP)) {
    return { ok: false, reason: 'ip_blocked', response: blockedResponse(c, plainText) };
  }

  const rateLimit = async (licenseKey: string): Promise<GateRejection | null> => {
    const rateLimited = await keyRateLimitResponse(options.endpoint, licenseKey, options.buckets);
    return rateLimited ? { ok: false, reason: 'rate_limited', response: rateLimited } : null;
  };

  if (options.auth === 'route') {
    return {
      ok: true,
      clientIP,
      admitKey: async (licenseKey: string): Promise<RouteKeyAdmission> => (await rateLimit(licenseKey)) ?? { ok: true },
    };
  }

  return {
    ok: true,
    clientIP,
    admitKey: async (licenseKey: string | undefined, firstHold?: FirstHold): Promise<KeyAdmissionResult> => {
      const key = canonicalAccountKey(licenseKey);
      // The script counts the `key` bucket alone; the live upgrades check two.
      const admission = key && !options.buckets ? new KeyAdmission(key, firstHold) : undefined;
      try {
        await admission?.start();
        return await finishKeyAdmission(c, options.endpoint, clientIP, licenseKey, key, admission, options.buckets, plainText);
      } finally {
        admission?.discard();
      }
    },
  };
}
