/**
 * Whose Account Key an app's `/credits` link carries (#2936).
 *
 * The apps open `/credits?license_key=HW-…`. The browser may be signed in to
 * another account, which used to be topped up without a word. Server only.
 *
 * Two steps, because Next.js repeats a page's URL inside its HTML and in
 * `history.state`: `findLinkedAccount` turns the key into the id of its row,
 * the page redirects to a URL with that id, and `describeLinkedAccount` names
 * the account, masked. So no page is ever rendered at a URL with the key.
 */
import { headers } from "next/headers";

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

/** The id standing for a key that was not matched to any account. */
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
): Promise<string | null> {
  if (!isLookupableLicenseKey(key) || (await isLimited(visitor.id))) {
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
 * What to show for an id from `findLinkedAccount`. Not limited: an id is a
 * random UUID that only the key's owner and an admin ever see.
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
