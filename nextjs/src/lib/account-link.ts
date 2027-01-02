/**
 * Whose account an app's `/credits` link is for (#2936).
 *
 * The apps open `/credits?account=<id>`, the id of the Account Key's row, which
 * `GET /api/license/credits` gives them as `account_ref`. The browser may be
 * signed in to another account, which used to be topped up without a word.
 * `describeLinkedAccount` names the link's account, masked. Server only.
 *
 * Older app versions open `/credits?license_key=HW-…`. `findLinkedAccount` turns
 * that key into the same id, and the page redirects to a URL with it. So no page
 * is ever rendered at a URL with the key.
 */

import { accountLinkRateLimiter } from "@/lib/rate-limit";
import { countFailOpen } from "@/lib/rate-limit-gate";
import { describeDbError } from "@/lib/shared/db-error";
import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";
import { normalizeEmail } from "@/src/db/dialect";
import { maskAccountKey } from "@/src/lib/account-key-fingerprint";
import {
  type AccountKeyRow,
  findAccountById,
  findAccountByKey,
  getUserById,
} from "@/src/lib/db-layer";
import { isLookupableLicenseKey } from "@/src/lib/license-key-input";

/** The id standing for an account that was not found. The apps send it too. */
export const UNCONFIRMED_ACCOUNT = "unknown";

interface Visitor {
  id: string;
  email: string;
}

export type LinkedAccount =
  /** The visitor's own key. */
  | { kind: "own" }
  /** Another account's key. Both fields are masked. */
  | { kind: "other"; email: string; key: string }
  /** No such key, too many lookups, or the lookup failed: not told apart. */
  | { kind: "unconfirmed" };

const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

/** `jane@example.com` as `j***@example.com`. */
export function maskEmail(email: string): string {
  const at = email.lastIndexOf("@");

  return at < 1 ? "***" : `${Array.from(email)[0]}***${email.slice(at)}`;
}

/** The key's row id, `UNCONFIRMED_ACCOUNT`, or null when it is the visitor's. */
export async function findLinkedAccount(
  key: string,
  visitor: Visitor,
  headers: Headers,
): Promise<string | null> {
  if (!isLookupableLicenseKey(key) || (await isLimited(visitor.id, headers))) {
    return UNCONFIRMED_ACCOUNT;
  }

  try {
    const linked = await findAccountByKey(key);

    if (!linked) return UNCONFIRMED_ACCOUNT;

    return isVisitors(linked, visitor) ? null : linked.id;
  } catch (error) {
    console.error("Account link lookup failed:", describeDbError(error));

    return UNCONFIRMED_ACCOUNT;
  }
}

/**
 * What to show for an `?account=` id. Not limited: an id is a random UUID that
 * only a holder of the key and an admin ever see.
 */
export async function describeLinkedAccount(
  id: string,
  visitor: Visitor,
): Promise<LinkedAccount> {
  if (!UUID.test(id)) return { kind: "unconfirmed" };

  try {
    const linked = await findAccountById(id);

    if (!linked) return { kind: "unconfirmed" };
    if (isVisitors(linked, visitor)) return { kind: "own" };
    // The address its owner signs in with, when the key's row has another one.
    const owner = await getUserById(linked.userId);

    return {
      kind: "other",
      email: maskEmail(owner?.email ?? linked.email),
      key: maskAccountKey(linked.key),
    };
  } catch (error) {
    console.error("Account link lookup failed:", describeDbError(error));

    return { kind: "unconfirmed" };
  }
}

/** By user, or by email: the dashboard lists the keys of the email. */
function isVisitors(linked: AccountKeyRow, visitor: Visitor): boolean {
  return (
    linked.userId === visitor.id ||
    normalizeEmail(linked.email) === normalizeEmail(visitor.email)
  );
}

/** Counts the lookup by user and by IP. Fails open, like every site limiter. */
async function isLimited(userId: string, headers: Headers): Promise<boolean> {
  const ip = getClientIPFromHeaders(headers);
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
