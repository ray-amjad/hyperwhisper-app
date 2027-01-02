// REQUEST ADMISSION — SHARED LUA FRAGMENTS
//
// The IP-only and key-only scripts remain available to other routes and
// fallback paths. `/transcribe` composes their shared functions into one
// ordered script: IP bucket, IP block entry, cached licence, key bucket, hold.
// An IP refusal returns before any key-side read or write.
//
// The JavaScript side stays the authority. It parses the licence entry itself
// and uses the script's answers only where they fit; anything the script leaves
// out (`null`) is done by the separate call, as before.
//
// This module does no I/O and never imports `./redis` (see `./redis-core`).

import { createHash } from 'node:crypto';
import { RESERVE_HOLD_LUA } from './credit-hold-store';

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

// Shared by the IP-only and transcribe scripts. Keep the bucket arithmetic in
// one place so all callers continue to use @upstash/ratelimit's window.
const IP_ADMISSION_LUA = `
local function admitIp(currentKey, previousKey, blockKey, limit, now, window)
  local remaining = countInWindow(currentKey, previousKey, tonumber(limit), tonumber(now), tonumber(window))
  if remaining < 0 then return remaining, false end
  return remaining, redis.call('GET', blockKey)
end

local function isBlockEntry(raw)
  -- Upstash JSON-parses both a bare true and the literal JSON string "true".
  return raw == 'true' or raw == '\"true\"'
end
`;

// The same key/cache/hold logic backs both the existing key-only call and the
// ordered transcribe call below. Its arguments are explicit so the combined
// script can pass its shifted Redis key positions without duplicating logic.
const KEY_ADMISSION_LUA = `
local function admitKey(licenseKey, currentKey, previousKey, holds, expiry, poolBalance,
                        limit, now, window, authedBalanceMilli, expectedPoolId,
                        holdId, holdMilliArg, ttlMs, provisional)
  local raw = false
  local balance = tonumber(authedBalanceMilli)
  local poolId = expectedPoolId
  if authedBalanceMilli == '' then
    raw = redis.call('GET', licenseKey)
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

  local remaining = countInWindow(currentKey, previousKey, tonumber(limit), tonumber(now), tonumber(window))
  local holdMilli = tonumber(holdMilliArg)
  if remaining < 0 or holdId == '' or poolId ~= expectedPoolId or balance < holdMilli then
    return {raw, remaining, false, false, false}
  end
  local held = reserveHold(holds, expiry, {licenseKey, poolBalance}, holdId, holdMilli, holdMilli,
    balance, tonumber(now), tonumber(ttlMs), provisional == '1')
  return {raw, remaining, held[1], held[2], held[3]}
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
export const IP_ADMISSION_SCRIPT = luaScript(`${SLIDING_WINDOW_LUA}${IP_ADMISSION_LUA}
local remaining, block = admitIp(KEYS[1], KEYS[2], KEYS[3], ARGV[1], ARGV[2], ARGV[3])
return {remaining, block}
`);

// KEYS: license cache, current window, previous window, holds hash, expiry zset,
//       pool balance cache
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
export const KEY_ADMISSION_SCRIPT = luaScript(`${SLIDING_WINDOW_LUA}${RESERVE_HOLD_LUA}${KEY_ADMISSION_LUA}
return admitKey(KEYS[1], KEYS[2], KEYS[3], KEYS[4], KEYS[5], KEYS[6],
  ARGV[1], ARGV[2], ARGV[3], ARGV[4], ARGV[5], ARGV[6], ARGV[7], ARGV[8], ARGV[9])
`);

// KEYS: IP current, IP previous, IP block, licence, key current, key previous,
//       holds hash, expiry zset, pool balance cache
// ARGV: IP limit, nowMs, windowMs, key limit, authed balance ('' for cache),
//       expected pool id, hold id, hold milli, hold TTL, provisional, key-known-full
// The IP bucket and block are decided first. A refusal never reaches admitKey.
export const TRANSCRIBE_ADMISSION_SCRIPT = luaScript(`${SLIDING_WINDOW_LUA}${RESERVE_HOLD_LUA}${IP_ADMISSION_LUA}${KEY_ADMISSION_LUA}
local ipRemaining, block = admitIp(KEYS[1], KEYS[2], KEYS[3], ARGV[1], ARGV[2], ARGV[3])
if ipRemaining < 0 then return {'ip_full', ipRemaining, false} end
if isBlockEntry(block) then return {'ip_blocked', ipRemaining, block} end
if ARGV[11] == '1' then return {'key_known_full', ipRemaining, block} end
local ok, keyReply = pcall(function()
  return admitKey(KEYS[4], KEYS[5], KEYS[6], KEYS[7], KEYS[8], KEYS[9],
    ARGV[4], ARGV[2], ARGV[3], ARGV[5], ARGV[6], ARGV[7], ARGV[8], ARGV[9], ARGV[10])
end)
if not ok then return {'key_error', ipRemaining, block} end
return {'admitted', ipRemaining, block, keyReply}
`);
