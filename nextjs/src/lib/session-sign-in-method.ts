/**
 * How a web session was proven, stored on `session.sign_in_method`.
 *
 * - `email`: the magic link, so whoever holds the session reads the account's
 *   inbox.
 * - `account_key`: the license-key sign-in, so the session proves only that its
 *   holder has the key string.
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
 * For the same reason an `account_key` session reads in full only the key that
 * opened it (`session.sign_in_license_id`), and does not reach the Stripe
 * billing portal or the admin pages. An unproven (null) session reads every
 * key masked.
 */
export type SignInMethod = "email" | "account_key";

/** The Better Auth endpoint path that created a session, to its method. */
export function signInMethodForPath(
  path: string | undefined,
): SignInMethod | null {
  if (path === "/magic-link/verify") return "email";
  if (path === "/sign-in/license-key") return "account_key";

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
 * The two server-set columns for a session being created. `licenseId` is what
 * the license-key endpoint passed to `createSession`; it is kept only when
 * that endpoint is the one creating the session.
 */
export function sessionProof(path: string | undefined, licenseId: unknown) {
  const signInMethod = signInMethodForPath(path);

  return {
    signInMethod,
    signInLicenseId:
      signInMethod === "account_key" && typeof licenseId === "string"
        ? licenseId
        : null,
  };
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

/** The start of a key, as the notice emails name it. Never the whole key. */
export function maskAccountKey(key: string): string {
  return `${key.slice(0, Math.min(7, Math.floor(key.length / 3)))}…`;
}

/**
 * What a session may read of one of its account's keys. An email session gets
 * the row as stored. An `account_key` session gets the full string of the key
 * that opened it and a mask of any other; every other session gets masks only.
 * The payment-provider customer ids go to an email session only: they belong
 * to the account, not to the key.
 */
export function accountKeyForSession(
  license: {
    id: string;
    key: string;
    stripeCustomerId: string | null;
    polarCustomerId: string | null;
  },
  proof: { signInMethod?: string | null; signInLicenseId?: string | null },
) {
  const emailProven = isEmailProven(proof.signInMethod);
  const readable =
    emailProven ||
    (proof.signInMethod === "account_key" &&
      proof.signInLicenseId === license.id);

  return {
    key: readable ? license.key : maskAccountKey(license.key),
    /** `key` is a mask: there is nothing to reveal or copy. */
    masked: !readable,
    stripeCustomerId: emailProven ? license.stripeCustomerId : null,
    polarCustomerId: emailProven ? license.polarCustomerId : null,
  };
}
