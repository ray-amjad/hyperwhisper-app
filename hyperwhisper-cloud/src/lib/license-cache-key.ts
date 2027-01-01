// The licence cache's Redis key name (#2012).
//
// The entry used to live under `license:<raw account key>`, so anyone who could
// list the database's key names had every live credential. It lives under the
// key's SHA-256. The prefix is new too, on purpose: were it still `license:`, a
// caller could send a hash AS its account key and reach somebody else's entry
// on a build that still reads the old name.

import { createHash } from 'node:crypto';

/** `licenseKey` is canonical (`canonicalAccountKey`): case is kept. A key typed in lower case is cached as the stored key (`validateAuth`). */
export function hashAccountKey(licenseKey: string): string {
  return createHash('sha256').update(licenseKey).digest('hex');
}

export function licenseCacheKey(licenseKey: string): string {
  return `license_sha256:${hashAccountKey(licenseKey)}`;
}
