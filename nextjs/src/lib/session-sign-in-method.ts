import { maskAccountKey } from "@/src/lib/account-key-fingerprint";

/**
 * How a web session was proven, stored on `session.sign_in_method`.
 *
 * - `email`: the magic link, so whoever holds the session reads the account's
 *   inbox.
 * - `account_key`: the sign-in with an Account Key, removed on 2026-12-29, so
 *   the session proves only that its holder has the key string. No new one is
 *   made, and the ones that were open then are never extended
 *   (`refreshedExpiry`), so the last is gone 90 days after that release.
 *
 * Better Auth's `session.create.before` hook in `auth.ts` stamps it from the
 * endpoint that created the session; it is never taken from client input.
 * Sessions created before the column existed have null and count as unproven,
 * even a magic-link one: the dashboard copy (`licenseKeysCard.verifyBody`)
 * therefore asks to confirm by email without claiming how the user signed in.
 *
 * Rotating an Account Key is the remedy for a leaked key, so it needs an
 * `email` session (`server/api/routers/customer-rotate-key.ts`): a session
 * minted with the leaked key must not be able to rotate the key and lock the
 * owner out.
 *
 * For the same reason an `account_key` session buys credits only for the key
 * that opened it (`session.sign_in_license_id`), and does not reach the Stripe
 * billing portal or the admin pages. No session reads a full key.
 */
type SignInMethod = "email";

/** The Better Auth endpoint path that created a session, to its method. */
export function signInMethodForPath(
  path: string | undefined,
): SignInMethod | null {
  if (path === "/magic-link/verify") return "email";

  return null;
}

/** Whether a session was proven by the account's inbox. */
export function isEmailProven(signInMethod: unknown): boolean {
  return signInMethod === "email";
}

/** Whether a session's stored method may rotate an Account Key. */
export function canRotateAccountKeys(signInMethod: unknown): boolean {
  return isEmailProven(signInMethod);
}

/**
 * What a rolling refresh writes as a session's new end. An `account_key`
 * session keeps the end it has, so it runs out; every other one gets the
 * end the refresh asked for.
 */
export function refreshedExpiry(
  session: { signInMethod?: unknown; expiresAt: Date } | undefined,
  asked: Date,
): Date {
  return session?.signInMethod === "account_key" ? session.expiresAt : asked;
}

/**
 * Whether a session has admin rights: the user's role, on a session proven by
 * email.
 */
export function isAdminSession(
  session:
    | {
        user?: { role?: string | null };
        session?: { signInMethod?: string | null };
      }
    | null
    | undefined,
): boolean {
  return (
    session?.user?.role === "admin" &&
    isEmailProven(session.session?.signInMethod)
  );
}

/**
 * What a session may read of one of its account's keys. The key itself is never
 * in it: a full key is shown once, by the call that made it (#2012), and after
 * that every list names it by its mask.
 * The payment-provider customer ids go to an email session only: they belong
 * to the account, not to the key.
 */
export function accountKeyForSession(
  license: {
    key: string;
    stripeCustomerId: string | null;
    polarCustomerId: string | null;
  },
  proof: { signInMethod?: string | null },
) {
  const emailProven = isEmailProven(proof.signInMethod);

  return {
    key: maskAccountKey(license.key),
    /** `key` is a mask. Always, now; pages opened before #2012 read it. */
    masked: true,
    stripeCustomerId: emailProven ? license.stripeCustomerId : null,
    polarCustomerId: emailProven ? license.polarCustomerId : null,
  };
}

/**
 * Whether a session may buy credits for one of its account's keys: any key when
 * proven by email, only its own when it was opened with a key. The checkout
 * runs under the account's Stripe customer.
 */
export function mayTopUpAccountKey(
  licenseId: string,
  proof: { signInMethod?: string | null; signInLicenseId?: string | null },
): boolean {
  return (
    isEmailProven(proof.signInMethod) ||
    (proof.signInMethod === "account_key" &&
      proof.signInLicenseId === licenseId)
  );
}
