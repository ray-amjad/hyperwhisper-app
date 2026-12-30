/**
 * How an Account Key is stored and shown (#2012).
 *
 * - `key_hash`: the SHA-256 of the key, hex. Every lookup goes by it. The cloud
 *   names its cache entries by the same digest. A key is about 79 random bits,
 *   so a plain digest cannot be searched back to it.
 * - `key_hint`: the start of the key, to tell keys apart in a list.
 *
 * The hint is the START because the emails, the logs and the admin tools have
 * always named a key by its first group. Never show another part of the key
 * anywhere: beside its fingerprint, each extra group makes the rest about a
 * million times easier to guess.
 *
 * Server only (`node:crypto`).
 */
import { sha256Hex } from "@/lib/shared/sha256";

/**
 * Digest of a submitted key in its one spelling: trimmed, case kept (the
 * cloud's `canonicalAccountKey` does the same).
 */
export function accountKeyFingerprint(submitted: string): string {
  return sha256Hex(submitted.trim());
}

/** The start of a key: at most 7 characters, never over a third of it. */
export function accountKeyHint(key: string): string {
  return key.slice(0, Math.min(7, Math.floor(key.length / 3)));
}

/** The hint as people see it. */
export function maskAccountKey(key: string): string {
  return `${accountKeyHint(key)}…`;
}

/**
 * The three columns a key fills. Hashes the stored string as it is, untrimmed:
 * a legacy row with a space in its key matches no submitted key, before and
 * after its fingerprint exists.
 */
export function accountKeyColumns(key: string): {
  key: string;
  keyHash: string;
  keyHint: string;
} {
  return { key, keyHash: sha256Hex(key), keyHint: accountKeyHint(key) };
}

/**
 * Whether `shown` is what a page displayed for `key`: its mask, or the full key
 * from a tab opened before the site stopped sending it.
 */
export function showsAccountKey(shown: string, key: string): boolean {
  const value = shown.trim();

  return value === key || value === maskAccountKey(key);
}
