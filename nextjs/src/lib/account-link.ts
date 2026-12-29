/**
 * Whose Account Key an app's `/credits` link carries (#2936).
 *
 * The apps open `/credits?license_key=HW-…`. The browser may be signed in to
 * another account, which used to be topped up without a word. Server only, and
 * the key goes no further than this file: callers get masked forms.
 */
import { headers } from "next/headers";

import { accountLinkRateLimiter } from "@/lib/rate-limit";
import { countFailOpen } from "@/lib/rate-limit-gate";
import { describeDbError } from "@/lib/shared/db-error";
import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";
import { normalizeEmail } from "@/src/db/dialect";
import { maskAccountKey } from "@/src/lib/account-key-fingerprint";
import { findAccountByKey, getUserById } from "@/src/lib/db-layer";
import { isLookupableLicenseKey } from "@/src/lib/license-key-input";

export type LinkedAccount =
  /** The visitor's own key. */
  | { kind: "own" }
  /** Another account's key. Both fields are masked. */
  | { kind: "other"; email: string; key: string }
  /** No such key, too many lookups, or the lookup failed: not told apart. */
  | { kind: "unconfirmed" };

const UNCONFIRMED: LinkedAccount = { kind: "unconfirmed" };

/** `jane@example.com` as `j***@example.com`. */
export function maskEmail(email: string): string {
  const at = email.lastIndexOf("@");

  return at < 1 ? "***" : `${Array.from(email)[0]}***${email.slice(at)}`;
}

export async function findLinkedAccount(
  key: string,
  visitor: { id: string; email: string },
): Promise<LinkedAccount> {
  if (!isLookupableLicenseKey(key) || (await isLimited(visitor.id))) {
    return UNCONFIRMED;
  }

  try {
    const linked = await findAccountByKey(key);

    if (!linked) return UNCONFIRMED;
    // By user, or by email: the dashboard lists the keys of the email.
    if (
      linked.userId === visitor.id ||
      normalizeEmail(linked.email) === normalizeEmail(visitor.email)
    ) {
      return { kind: "own" };
    }
    // The address its owner signs in with, when the key's row has another one.
    const owner = linked.userId ? await getUserById(linked.userId) : null;

    return {
      kind: "other",
      email: maskEmail(owner?.email ?? linked.email),
      key: maskAccountKey(linked.key),
    };
  } catch (error) {
    console.error("Account link lookup failed:", describeDbError(error));

    return UNCONFIRMED;
  }
}

/** Counts the lookup by user and by IP. Fails open, like every site limiter. */
async function isLimited(userId: string): Promise<boolean> {
  const ip = getClientIPFromHeaders(await headers());
  const outcomes = await Promise.all(
    [`user:${userId}`, `ip:${ip}`].map((identifier) =>
      countFailOpen(
        () => accountLinkRateLimiter.limit(identifier),
        "account link",
      ),
    ),
  );

  return outcomes.some((outcome) => outcome.limited);
}
