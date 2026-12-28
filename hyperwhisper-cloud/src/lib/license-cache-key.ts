// The licence cache's Redis key names, and the roll-over from the old one (#2012).
//
// The entry used to live under `license:<raw account key>`, so anyone who could
// list the database's key names had every live credential. It now lives under
// the key's SHA-256. The prefix is new too, on purpose: were it still
// `license:`, a caller could send a hash AS its account key and the legacy name
// of that "key" would be somebody else's hashed entry.
//
// During a deploy, machines on the old build still read and write the old name,
// and the entry is more than a cache: it carries a rotated key's refusal and
// the balance the credit holds are capped by. So this build writes BOTH names,
// and keeps them equal, newest verdict first: `SYNC_LEGACY_LICENSE_LUA` in
// every script that uses the entry, and `newerLicense` for the one plain read.
// Writing only the new name is not enough: an old machine whose website lookup
// was in flight during a rotation would find no refusal under its name and
// store its late "valid" there for an hour.
//
// STEP 2, once this build has been live everywhere for over an hour: write the
// new name only, and delete `legacyLicenseCacheKey`, `newerLicense` and the Lua.

import { createHash } from 'node:crypto';

/** `licenseKey` is canonical (`canonicalAccountKey`): case is kept, as the site's lookup does. */
export function licenseCacheKey(licenseKey: string): string {
  return `license_sha256:${createHash('sha256').update(licenseKey).digest('hex')}`;
}

/** The name builds before #2012 use, written beside the new one until step 2. */
export function legacyLicenseCacheKey(licenseKey: string): string {
  return `license:${licenseKey}`;
}

/**
 * The entry whose licence API call was asked last; a tie goes to a refusal.
 * The same rule as `WRITE_LICENSE_SCRIPT` and the Lua below.
 */
export function newerLicense<T extends { isValid: boolean; issuedAtMs?: number }>(current: T | null, legacy: T | null): T | null {
  if (!current || !legacy) return current ?? legacy;
  if (legacy.issuedAtMs === undefined) return current;
  if (current.issuedAtMs === undefined || legacy.issuedAtMs > current.issuedAtMs) return legacy;
  return legacy.issuedAtMs === current.issuedAtMs && !legacy.isValid ? legacy : current;
}

// Makes both names hold the newer entry, if the old name exists. Each keeps its
// own expiry; a copy to the new name takes over the old one's.
export const SYNC_LEGACY_LICENSE_LUA = `
local function syncLegacyLicense(currentKey, legacyKey)
  local legacyRaw = redis.call('GET', legacyKey)
  if not legacyRaw then return end
  local currentRaw = redis.call('GET', currentKey)
  if currentRaw == legacyRaw then return end
  local function read(raw)
    local ok, entry = pcall(function() return cjson.decode(raw) end)
    if ok and type(entry) == 'table' and type(entry.isValid) == 'boolean' then return entry end
    return nil
  end
  local legacy = read(legacyRaw)
  local current = currentRaw and read(currentRaw) or nil
  local legacyWins = false
  if legacy and not current then
    legacyWins = true
  elseif legacy and type(legacy.issuedAtMs) == 'number' then
    legacyWins = type(current.issuedAtMs) ~= 'number' or legacy.issuedAtMs > current.issuedAtMs
      or (legacy.issuedAtMs == current.issuedAtMs and legacy.isValid == false)
  end
  if legacyWins then
    local ttl = redis.call('PTTL', legacyKey)
    if ttl > 0 then redis.call('SET', currentKey, legacyRaw, 'PX', ttl)
    elseif ttl == -1 then redis.call('SET', currentKey, legacyRaw) end
  elseif current then
    redis.call('SET', legacyKey, currentRaw, 'KEEPTTL')
  end
end
`;
