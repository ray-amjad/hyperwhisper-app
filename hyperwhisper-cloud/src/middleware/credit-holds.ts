// CREDIT HOLDS — PER-REQUEST AND PER-SESSION RESERVATIONS (issue #2008)
//
// `validateCredits` used to compare the estimate with a balance cached for up to
// an hour, and nothing was set aside, so N concurrent requests on one key each
// saw the whole balance and each were served. Now every billed request holds
// its estimate in Redis before it runs (`lib/credit-hold-store.ts` does the
// atomic part), and the hold is settled or released exactly once when the
// request ends.
//
// Who releases a hold:
//   - a billed request: `deductCredits`, AFTER the licence API answered and the
//     balance cache was rewritten, so the next reservation counts the lowered
//     balance instead of a freed hold against the old one;
//   - a request that bills nothing or fails: `withCreditHoldScope`, the
//     wrapper every billed HTTP route runs inside, when the handler returns or
//     throws (a client abort ends the handler too);
//   - a live session: `ws-streaming-shared.ts` at session end;
//   - none of those ran (a crashed machine, a lost release call): the hold's
//     TTL, swept by the next reservation on the key.
//
// WHO SHARES A HOLD BUDGET: every key of one user (#2026). Credits belong to the
// user, so holds are counted per credit pool: `pool:<credit_pool_id>` when the
// licence API sent one (cached with the licence), else the Account Key, as
// before. A user's keys then cannot together hold more than the one balance.
//
// REDIS UNAVAILABLE FAILS OPEN. A store error (or an unconfigured store) marks
// the hold `degraded`, logs `credits_hold.unavailable`, and the request runs on
// the pre-hold rules — the cached-balance compare and the clamp at the balance
// seen at auth — so an Upstash outage costs the concurrency guard, never every
// paying user's dictation. Recorded as an open question for Ray.

import { AsyncLocalStorage } from 'node:async_hooks';
import type { AuthContext } from './auth';
import { CREDIT_POOL_ACCOUNT_PREFIX, createUpstashCreditHoldStore, fromMilliCredits, toMilliCredits, type CreditHoldStore, type ReserveHoldResult } from '../lib/credit-hold-store';
import { createRedisGetter, RedisNotConfiguredError } from '../lib/redis-client';
import { toRedactedLogLine } from '../lib/log-redaction';
import { backgroundWork } from '../lib/background-work';
import { roundToTenth } from '../lib/utils';

/** Covers a 128 MB provider upload (~22 min) plus polling. Renewed for longer requests. */
export const REQUEST_HOLD_TTL_MS = 30 * 60_000;
/** Backstop for a live session's hold. Renewed on every top-up and by the session's ping. */
export const SESSION_HOLD_TTL_MS = 10 * 60_000;

// Its own lazily built client: `lib/redis.ts` is replaced process-wide by a
// dozen suites' `mock.module`, and its exports are the only surface those mocks
// provide. Same database, same env vars.
const productionStore = createUpstashCreditHoldStore(createRedisGetter());
let storeOverride: CreditHoldStore | null = null;

/** Test-only: install a store (`createMemoryCreditHoldStore`), or `null` for the real one. */
export function setCreditHoldStoreForTests(store: CreditHoldStore | null): void {
  storeOverride = store;
}

function currentStore(): CreditHoldStore {
  return storeOverride ?? productionStore;
}

// "Not configured" is a process-wide fact, so it is said once, not per request.
let notConfiguredLogged = false;

function logHoldUnavailable(operation: string, error: unknown, licenseKey: string): void {
  const notConfigured = error instanceof RedisNotConfiguredError;
  if (notConfigured) {
    if (notConfiguredLogged) return;
    notConfiguredLogged = true;
  }
  console.error(JSON.stringify({
    event: 'credits_hold.unavailable',
    operation,
    reason: notConfigured ? 'not_configured' : 'store_error',
    failOpen: true,
    error: toRedactedLogLine(error, { licenseKey }),
  }));
}

export interface CreditsShortfall {
  /** Where the overspend was caught. */
  reason: 'settle_above_hold' | 'session_above_hold' | 'session_above_balance';
  endpoint?: unknown;
  /** What the request metered. */
  creditsUsed: number;
  /** What is actually charged. */
  creditsCharged: number;
  heldCredits?: number;
}

/**
 * Overspend that got past the hold, written off rather than charged (the
 * balance never goes negative). One structured line, never the key, so "how
 * much do we eat?" is one Axiom query. The licence API logs the same event
 * when its floor at zero swallows part of a charge.
 */
export function logCreditsShortfall(shortfall: CreditsShortfall): void {
  console.warn(JSON.stringify({
    event: 'credits_shortfall',
    source: 'cloud',
    ...shortfall,
    shortfallCredits: roundToTenth(shortfall.creditsUsed - shortfall.creditsCharged),
  }));
}

export type HoldOutcome =
  | { kind: 'granted' }
  | { kind: 'refused'; availableCredits: number }
  | { kind: 'unavailable' };

// Every release in flight, so the shutdown drain can wait for them as it does
// for deductions.
const inFlightReleases = backgroundWork('hold_releases');

export function drainPendingHoldReleases(timeoutMs: number): Promise<number> {
  return inFlightReleases.drain(timeoutMs);
}

/** The pool a hold on `auth` is counted against (see the file header). */
export function holdAccountFor(auth: AuthContext): string {
  return auth.creditPoolId ? `${CREDIT_POOL_ACCOUNT_PREFIX}${auth.creditPoolId}` : auth.identifier;
}

// The hold a request or session took, by the auth context it was taken for.
// `validateAuth` builds a fresh context per request, so this is per request.
const holdsByAuth = new WeakMap<AuthContext, CreditHold>();

/** A hold the key admission script already asked for (`middleware/key-admission.ts`). */
export interface AdmissionReservation {
  reservedAtMs: number;
  account: string;
  holdId: string;
  milli: number;
  provisional: boolean;
  result: ReserveHoldResult;
}

export class CreditHold {
  readonly id: string;
  /** The pool this hold counts against, fixed for its life so a release finds it. */
  readonly account: string;
  /** What this hold has in Redis right now, in credits. */
  heldCredits = 0;
  /**
   * The store failed (or is not configured). The hold enforces nothing from
   * here on and callers fall back to the pre-hold rules. See the file header.
   */
  degraded = false;
  /**
   * What it holds is provisional (#2483): a floor taken before the request's
   * cost is known, which no other request's firm hold counts. The next firm
   * reservation replaces it.
   */
  provisional = false;
  private expiresAtMs = 0;
  private renewal?: ReturnType<typeof setTimeout>;
  private state: 'active' | 'settling' | 'released' = 'active';
  /**
   * Redis may have an entry under this id: a reservation was granted, or one
   * was sent and its reply never came back (the script may have run before
   * the connection failed). Only a refusal with a known answer writes
   * nothing. `release` calls the store whenever this is set; releasing an
   * absent id is a harmless HDEL/ZREM (#2921).
   */
  private mayBeInStore = false;
  // Store calls on one hold run in order, so a release can never overtake the
  // reservation it undoes and leave the hold behind until its TTL.
  private queue: Promise<unknown> = Promise.resolve();

  constructor(readonly auth: AuthContext, private readonly ttlMs: number, private admitted?: AdmissionReservation) {
    this.id = admitted?.holdId ?? crypto.randomUUID();
    this.account = holdAccountFor(auth);
    // In Redis from here on, whether or not the request ever asks for it.
    if (admitted?.result.granted) {
      this.mayBeInStore = true;
      this.provisional = admitted.provisional;
      this.heldCredits = fromMilliCredits(admitted.result.holdMilli);
    }
    holdsByAuth.set(auth, this);
  }

  /** Neither handed to a settle nor released. */
  get active(): boolean {
    return this.state === 'active';
  }

  get released(): boolean {
    return this.state === 'released';
  }

  private enqueue<T>(operation: () => Promise<T>): Promise<T> {
    const previous = this.queue;
    const run = (async () => {
      // Runs after the previous operation whether it resolved or rejected.
      try {
        await previous;
      } catch {
        // The queue tail never rejects; this is belt and braces.
      }
      return operation();
    })();
    this.queue = run.catch(() => {});
    return run;
  }

  private async settled(): Promise<void> {
    await this.queue;
  }

  /**
   * Set this hold's TOTAL to `maxCredits`, or to whatever the balance has left
   * after every other hold if that is less, as long as it is at least
   * `minCredits`. A refusal leaves the current total in place.
   * `provisional` takes it as a provisional hold (see `ReserveHoldRequest`).
   */
  reserve(minCredits: number, maxCredits: number, options: { provisional?: boolean } = {}): Promise<HoldOutcome> {
    return this.enqueue(() => this.reserveNow(minCredits, maxCredits, options.provisional === true));
  }

  private async reserveNow(minCredits: number, maxCredits: number, provisional: boolean): Promise<HoldOutcome> {
    if (this.state === 'released') return { kind: 'refused', availableCredits: 0 };
    if (this.degraded) return { kind: 'unavailable' };
    const minMilli = toMilliCredits(minCredits);
    const maxMilli = toMilliCredits(Math.max(minCredits, maxCredits));
    // The admission script's answer is for the request's first reservation
    // only, and only if that is the one it was asked for.
    const { admitted } = this;
    this.admitted = undefined;
    const answered = admitted
      && admitted.milli === minMilli && admitted.milli === maxMilli && admitted.provisional === provisional
      ? admitted.result
      : undefined;
    const nowMs = Date.now();
    try {
      const result = answered ?? await currentStore().reserve({
        account: this.account,
        licenseKey: this.auth.identifier,
        holdId: this.id,
        minMilli,
        maxMilli,
        // The same rounded balance `validateCredits` compares.
        balanceMilli: toMilliCredits(roundToTenth(this.auth.credits)),
        nowMs,
        ttlMs: this.ttlMs,
        provisional,
      });
      this.heldCredits = fromMilliCredits(result.holdMilli);
      if (result.granted) {
        this.mayBeInStore = true;
        this.provisional = provisional;
        this.expiresAtMs = (answered && admitted ? admitted.reservedAtMs : nowMs) + this.ttlMs;
        if (this.ttlMs === REQUEST_HOLD_TTL_MS && !this.released) {
          clearTimeout(this.renewal);
          this.renewal = setTimeout(() => void this.renew(), this.ttlMs / 3);
          this.renewal.unref();
        }
        return { kind: 'granted' };
      }
      return { kind: 'refused', availableCredits: fromMilliCredits(result.availableMilli) };
    } catch (error) {
      // A lost reply is not a lost write: the script may have run. An
      // unconfigured store never sent the script.
      if (!(error instanceof RedisNotConfiguredError)) this.mayBeInStore = true;
      this.degraded = true;
      logHoldUnavailable('reserve', error, this.auth.identifier);
      return { kind: 'unavailable' };
    }
  }

  /** Read the amount and kind inside the queue so a resize always wins. */
  renew(): Promise<HoldOutcome> {
    return this.enqueue(async (): Promise<HoldOutcome> => {
      if (this.heldCredits <= 0) return { kind: 'unavailable' };
      return this.reserveNow(this.heldCredits, this.heldCredits, this.provisional);
    });
  }

  /**
   * How much of `credits` this hold can cover at settle time: grows the hold
   * to `credits` if the balance still has room, and otherwise answers the most
   * it holds. A degraded hold covers everything (fail open).
   */
  async cover(credits: number): Promise<number> {
    const guaranteed = !this.provisional && Date.now() < this.expiresAtMs;
    if (this.degraded || (guaranteed && credits <= this.heldCredits)) return credits;
    // A provisional or expired hold guarantees nothing. Reacquire only
    // what remains available after the store counts every other firm hold.
    const outcome = await this.reserve(guaranteed ? this.heldCredits : Math.min(credits, 0.1), credits);
    if (outcome.kind === 'unavailable') return credits;
    if (this.provisional) return 0;
    return Math.min(credits, this.heldCredits);
  }

  /** Hand the hold to a deduction, which releases it. `false` if someone already did. */
  beginSettle(): boolean {
    if (this.state !== 'active') return false;
    this.state = 'settling';
    return true;
  }

  /** Give the credits back. Idempotent. */
  release(): Promise<void> {
    if (this.state === 'released') return this.settled();
    this.state = 'released';
    clearTimeout(this.renewal);
    if (holdsByAuth.get(this.auth) === this) holdsByAuth.delete(this.auth);
    const releasing = this.enqueue(async () => {
      if (!this.mayBeInStore) return;
      try {
        await currentStore().release(this.account, this.id);
        this.heldCredits = 0;
      } catch (error) {
        // The TTL frees it. Logged, because until then it narrows the balance.
        logHoldUnavailable('release', error, this.auth.identifier);
      }
    });
    return inFlightReleases.track(releasing);
  }
}

// ---------------------------------------------------------------------------
// Request scope
// ---------------------------------------------------------------------------

const requestScope = new AsyncLocalStorage<Set<CreditHold>>();

/**
 * Run one billed HTTP request. Every hold `validateCredits` takes inside it is
 * released when `run` settles, unless a deduction took it over first (it then
 * releases it after the charge).
 */
export async function withCreditHoldScope<T>(run: () => Promise<T>): Promise<T> {
  const scope = new Set<CreditHold>();
  try {
    return await requestScope.run(scope, run);
  } finally {
    for (const hold of scope) {
      if (hold.active) void hold.release();
    }
  }
}

/**
 * The hold for this request's auth context, created on first use. `undefined`
 * outside `withCreditHoldScope`: such a caller holds nothing and is checked
 * against the cached balance only, as before.
 */
export function requestHoldFor(auth: AuthContext): CreditHold | undefined {
  const scope = requestScope.getStore();
  if (!scope) return undefined;
  const existing = holdsByAuth.get(auth);
  if (existing && existing.active && scope.has(existing)) return existing;
  const hold = new CreditHold(auth, REQUEST_HOLD_TTL_MS);
  scope.add(hold);
  return hold;
}

/** Whether the key admission script may take this request's first hold. */
export function canAdmitHold(): boolean {
  return requestScope.getStore() !== undefined && currentStore().sharesAdmissionRedis === true;
}

/**
 * Make the admission script's reservation this request's hold: the scope then
 * releases it like any other. `false` (it does not belong to `auth`): the
 * caller still owns it.
 */
export function adoptAdmittedHold(auth: AuthContext, reservation: AdmissionReservation): boolean {
  const scope = requestScope.getStore();
  if (!scope || holdsByAuth.has(auth) || holdAccountFor(auth) !== reservation.account) return false;
  scope.add(new CreditHold(auth, REQUEST_HOLD_TTL_MS, reservation));
  return true;
}

/**
 * Give this request's hold back early, before it waits for something. Its next
 * `validateCredits` takes a new one.
 */
export async function releaseRequestHold(auth: AuthContext): Promise<void> {
  const hold = holdsByAuth.get(auth);
  if (hold?.active) await hold.release();
}

/** Free a hold the admission script took, or may have taken, that no request owns. */
export function releaseAdmittedHold(account: string, holdId: string, licenseKey: string): void {
  void inFlightReleases.track((async () => {
    try {
      await currentStore().release(account, holdId);
    } catch (error) {
      logHoldUnavailable('release', error, licenseKey);
    }
  })());
}

/** The hold a deduction for `auth` settles, handed over; `undefined` if there is none. */
export function takeHoldForSettle(auth: AuthContext): CreditHold | undefined {
  const hold = holdsByAuth.get(auth);
  return hold?.beginSettle() ? hold : undefined;
}

/**
 * A live session's hold: at least `minCredits`, up to `wantCredits`. The hold
 * is returned even when degraded, so the session can still release it.
 */
export async function reserveSessionHold(
  auth: AuthContext,
  minCredits: number,
  wantCredits: number,
): Promise<{ hold: CreditHold; outcome: HoldOutcome }> {
  const hold = new CreditHold(auth, SESSION_HOLD_TTL_MS);
  const outcome = await hold.reserve(minCredits, wantCredits);
  return { hold, outcome };
}
