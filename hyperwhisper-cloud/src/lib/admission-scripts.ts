// REQUEST ADMISSION — THE COMBINED LUA SCRIPTS
//
// Every Upstash command is its own HTTPS round trip, and `/transcribe` used to
// make six of them one after another before it called a provider. These two
// scripts do the same checks, in the same order, in two trips:
//
//   IP_ADMISSION_SCRIPT   per-IP sliding window, then the IP block entry
//   KEY_ADMISSION_SCRIPT  licence cache read, then the per-key sliding window,
//                         then the request's first credit hold
//
// A step runs only if the one before it passed, exactly as the separate calls
// did: a refused IP reads nothing more, a key with no valid cached licence gets
// no bucket, and a rate-limited key holds no credits.
//
// The JavaScript side stays the authority. It parses the licence entry itself
// and uses the script's answers only where they fit; anything the script leaves
// out (`null`) is done by the separate call, as before.
//
// This module does no I/O and never imports `./redis` (see `./redis-core`).

import { createHash } from 'node:crypto';
import { RESERVE_HOLD_LUA } from './credit-hold-store';
import { SYNC_LEGACY_LICENSE_LUA } from './license-cache-key';

/** The Upstash commands a script run uses. */
export interface ScriptClient {
  evalsha<TArgs extends unknown[], TData = unknown>(sha: string, keys: string[], args: TArgs): Promise<TData>;
  eval<TArgs extends unknown[], TData = unknown>(script: string, keys: string[], args: TArgs): Promise<TData>;
}

export interface LuaScript {
  readonly source: string;
  readonly sha: string;
}

function luaScript(source: string): LuaScript {
  return { source, sha: createHash('sha1').update(source).digest('hex') };
}

/** Run by hash; send the source only when this database has not seen it yet. */
export async function runScript(client: ScriptClient, script: LuaScript, keys: string[], args: string[]): Promise<unknown> {
  try {
    return await client.evalsha(script.sha, keys, args);
  } catch (error) {
    // NOSCRIPT means nothing ran, so sending the source cannot count twice.
    if (!String(error).includes('NOSCRIPT')) throw error;
    return await client.eval(script.source, keys, args);
  }
}

// @upstash/ratelimit's single-region sliding window, same arithmetic, same key
// names, same expiry: `/usage` and the live upgrades still count through the
// library, and so does a machine on an older build mid-deploy, so both must
// share one bucket. `admission-scripts.test.ts` runs the two side by side.
// Returns what is left after counting this request, or -1 (nothing counted).
const SLIDING_WINDOW_LUA = `
local function countInWindow(currentKey, previousKey, limit, now, window)
  local current = tonumber(redis.call('GET', currentKey) or 0)
  local previous = tonumber(redis.call('GET', previousKey) or 0)
  previous = math.floor((1 - (now % window) / window) * previous)
  if previous + current >= limit then return -1 end
  local count = redis.call('INCRBY', currentKey, 1)
  if count == 1 then redis.call('PEXPIRE', currentKey, window * 2 + 1000) end
  return limit - (count + previous)
end
`;

/** The two counters a sliding-window check at `now` reads, named as the library names them. */
export function slidingWindowKeys(prefix: string, identifier: string, now: number, windowMs: number): [string, string] {
  const window = Math.floor(now / windowMs);
  return [`${prefix}:${identifier}:${window}`, `${prefix}:${identifier}:${window - 1}`];
}

// KEYS: current window, previous window, IP block entry
// ARGV: limit, nowMs, windowMs
// Returns {remaining, block entry | nil}.
export const IP_ADMISSION_SCRIPT = luaScript(`${SLIDING_WINDOW_LUA}
local remaining = countInWindow(KEYS[1], KEYS[2], tonumber(ARGV[1]), tonumber(ARGV[2]), tonumber(ARGV[3]))
if remaining < 0 then return {remaining, false} end
return {remaining, redis.call('GET', KEYS[3])}
`);

// KEYS: license cache, current window, previous window, holds hash, expiry zset,
//       pool balance cache, legacy license cache
// ARGV: limit, nowMs, windowMs,
//       authedBalanceMilli ('' to authenticate by the cached entry),
//       expectedPoolId ('' for none), holdId ('' to hold nothing), holdMilli,
//       ttlMs, provisional ('1'|'0')
// Returns {license entry | nil, remaining | nil, granted | nil, holdMilli | nil, availableMilli | nil}.
//
// With `authedBalanceMilli` the caller has just been told by the licence API that
// the key is valid, so the entry is not read. Without it the key is counted
// only for an entry the JavaScript side accepts too: the test below is
// `isCachedLicense` plus `isValid`, and anything it does not recognise is
// returned uncounted.
//
// The hold's Redis keys come from the caller, which has to name the credit pool
// before it has read it. When the entry names another pool, nothing is held.
export const KEY_ADMISSION_SCRIPT = luaScript(`${SLIDING_WINDOW_LUA}${SYNC_LEGACY_LICENSE_LUA}${RESERVE_HOLD_LUA}
syncLegacyLicense(KEYS[1], KEYS[7])
local now = tonumber(ARGV[2])
local raw = false
local balance = tonumber(ARGV[4])
local poolId = ARGV[5]
if ARGV[4] == '' then
  raw = redis.call('GET', KEYS[1])
  if not raw then return {false, false, false, false, false} end
  local ok, entry = pcall(function() return cjson.decode(raw) end)
  if not ok or type(entry) ~= 'table' or entry.isValid ~= true
    or type(entry.credits) ~= 'number' or type(entry.cachedAt) ~= 'string'
    or (entry.creditPoolId ~= nil and type(entry.creditPoolId) ~= 'string') then
    return {raw, false, false, false, false}
  end
  poolId = entry.creditPoolId or ''
  -- roundToTenth, in milli-credits: the balance validateCredits compares.
  balance = math.floor((entry.credits + 2.220446049250313e-16) * 10 + 0.5) * 100
end

local remaining = countInWindow(KEYS[2], KEYS[3], tonumber(ARGV[1]), now, tonumber(ARGV[3]))
local holdMilli = tonumber(ARGV[7])
if remaining < 0 or ARGV[6] == '' or poolId ~= ARGV[5] or balance < holdMilli then
  return {raw, remaining, false, false, false}
end
local held = reserveHold(KEYS[4], KEYS[5], {KEYS[1], KEYS[6]}, ARGV[6], holdMilli, holdMilli,
  balance, now, tonumber(ARGV[8]), ARGV[9] == '1')
return {raw, remaining, held[1], held[2], held[3]}
`);
