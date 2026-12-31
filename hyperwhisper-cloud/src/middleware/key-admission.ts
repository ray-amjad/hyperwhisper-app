// KEY ADMISSION — AUTH, KEY RATE LIMIT AND FIRST HOLD IN ONE ROUND TRIP
//
// The request gate runs auth, then the per-key rate limit, and the route then
// takes its first credit hold. With a cached licence those were three Upstash
// round trips in a row; `KEY_ADMISSION_SCRIPT` (`lib/admission-scripts.ts`) does
// them in one. This module asks the script and hands each answer to the code
// that owns the rule: the licence entry to `validateAuth`, the verdict to the
// 429, the hold to `credit-holds.ts`, where `validateCredits` finds it.
//
// Whatever the script did not answer is done by the separate call:
//   - no cached licence: `validateAuth` asks the licence API, then a second
//     script run counts the key and takes the hold against that balance;
//   - a credit pool this process did not expect: the hold is its own call. The
//     script needs the pool's Redis key names up front, so the pool each key
//     last had is remembered here. It is only a guess: the script checks it.
//   - no Redis configured, a store without the combined check (tests), or a
//     failed call: every step runs separately, with its own fail-open or
//     fail-closed rule.
//
// A hold the script took is always owned: by the request's hold scope once
// `adoptHold` ran, and by this object until then (`discard` frees it).

import { errors } from '@upstash/redis';
import { CREDIT_POOL_ACCOUNT_PREFIX, toMilliCredits } from '../lib/credit-hold-store';
import { toRedactedLogLine } from '../lib/log-redaction';
import { RedisNotConfiguredError } from '../lib/redis-client';
import { parseCachedLicense, type CachedLicense } from '../lib/redis-core';
import { roundToTenth } from '../lib/utils';
import type { AuthContext, LicenseCacheRead } from './auth';
import {
  REQUEST_HOLD_TTL_MS,
  adoptAdmittedHold,
  canAdmitHold,
  releaseAdmittedHold,
  type AdmissionReservation,
} from './credit-holds';
import { keyAdmissionStore, keyIdentifier, type RateLimitVerdict } from './rate-limit';

/** The first hold the route will ask `validateCredits` for, right after the gate. */
export interface FirstHold {
  credits: number;
  provisional: boolean;
}

const MAX_REMEMBERED_POOLS = 10_000;
// Key hash -> credit pool id, oldest first.
const poolByKey = new Map<string, string>();

function rememberPool(identifier: string, poolId: string | undefined): void {
  poolByKey.delete(identifier);
  if (!poolId) return;
  poolByKey.set(identifier, poolId);
  if (poolByKey.size > MAX_REMEMBERED_POOLS) {
    const oldest = poolByKey.keys().next().value;
    if (oldest !== undefined) poolByKey.delete(oldest);
  }
}

/** Test-only: forget every key's pool, as a new process would. */
export function forgetCreditPoolsForTests(): void {
  poolByKey.clear();
}

export class KeyAdmission {
  /** The licence cache read for `validateAuth`; `undefined` if it must read for itself. */
  licenseRead: LicenseCacheRead | undefined;
  private readonly identifier: string;
  private verdict: RateLimitVerdict | null = null;
  private reservation: AdmissionReservation | null = null;
  /** The script failed or cannot run: make no second attempt. */
  private unavailable = false;

  constructor(private readonly licenseKey: string, private readonly firstHold: FirstHold | undefined) {
    this.identifier = keyIdentifier(licenseKey);
  }

  /** Read the cached licence and, if it admits the key, count it and take the hold. */
  async start(): Promise<void> {
    const startedAt = performance.now();
    const reply = await this.run(poolByKey.get(this.identifier));
    if (!reply) {
      // `run` already retried a dead connection; auth's own read would wait
      // through the same retries for the same nothing. A miss asks the licence
      // API, which fails closed.
      if (this.connectionFailed) this.licenseRead = { entry: null, startedAt };
      return;
    }
    let entry: CachedLicense | null = null;
    try {
      entry = parseCachedLicense(reply.licenseEntry);
    } catch (error) {
      console.error('Failed to get cached license:', toRedactedLogLine(error, { licenseKey: this.licenseKey }));
    }
    if (entry?.isValid) rememberPool(this.identifier, entry.creditPoolId);
    this.licenseRead = { entry, startedAt };
  }

  /**
   * The `key` bucket's verdict for the accepted key; `null` if it still has to be
   * counted. After a licence API answer this counts it, with the first hold.
   */
  async verdictFor(auth: AuthContext, fromLicenseApi: boolean): Promise<RateLimitVerdict | null> {
    if (fromLicenseApi) {
      rememberPool(this.identifier, auth.creditPoolId);
      if (!this.verdict && !this.unavailable && this.firstHold) await this.run(auth.creditPoolId, auth);
    }
    return this.verdict;
  }

  /** Hand the hold to the request scope, for `validateCredits` to find. */
  adoptHold(auth: AuthContext): void {
    if (this.reservation && adoptAdmittedHold(auth, this.reservation)) this.reservation = null;
  }

  /** Free a hold nobody adopted. Call it on every exit. */
  discard(): void {
    const { reservation } = this;
    this.reservation = null;
    if (reservation?.result.granted) releaseAdmittedHold(reservation.account, reservation.holdId, this.licenseKey);
  }

  private connectionFailed = false;

  private async run(poolId: string | undefined, auth?: AuthContext) {
    const store = keyAdmissionStore();
    if (!store) {
      this.unavailable = true;
      return null;
    }
    const hold = this.firstHold && canAdmitHold()
      ? {
        poolId,
        account: poolId ? `${CREDIT_POOL_ACCOUNT_PREFIX}${poolId}` : this.licenseKey,
        holdId: crypto.randomUUID() as string,
        milli: toMilliCredits(this.firstHold.credits),
        ttlMs: REQUEST_HOLD_TTL_MS,
        provisional: this.firstHold.provisional,
      }
      : undefined;
    try {
      const reservedAtMs = Date.now();
      const reply = await store.admitKey({
        licenseKey: this.licenseKey,
        identifier: this.identifier,
        // The same rounded balance `validateCredits` compares.
        ...(auth ? { authedBalanceMilli: toMilliCredits(roundToTenth(auth.credits)) } : {}),
        hold,
      });
      if (!reply) {
        this.unavailable = true;
        return null;
      }
      this.verdict = reply.verdict;
      if (hold && reply.hold) this.reservation = { ...hold, reservedAtMs, result: reply.hold };
      return reply;
    } catch (error) {
      this.unavailable = true;
      // Unconfigured: nothing was sent, and each separate step says so itself.
      if (error instanceof RedisNotConfiguredError) return null;
      // An UpstashError is an answer (a script the database refused, an HTTP
      // error): the separate commands may still work. Anything else is a
      // connection the client already retried.
      this.connectionFailed = !(error instanceof errors.UpstashError);
      // A lost reply is not a lost write: the script may have run.
      if (hold) releaseAdmittedHold(hold.account, hold.holdId, this.licenseKey);
      console.error(JSON.stringify({
        event: 'key_admission.unavailable',
        connectionFailed: this.connectionFailed,
        error: toRedactedLogLine(error, { licenseKey: this.licenseKey }),
      }));
      return null;
    }
  }
}
