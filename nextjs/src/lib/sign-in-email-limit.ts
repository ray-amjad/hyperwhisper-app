import { eq, inArray, lt, lte, sql } from "drizzle-orm";

import { countFailOpen } from "@/lib/rate-limit-gate";
import { db } from "@/src/db";
import { signInEmailLimits } from "@/src/db/schema";

/**
 * A limit on sign-in emails per address: `BURST` at once, then one more every
 * `REFILL_MS`. Better Auth's own limiter counts per caller, not per address.
 *
 * In the database, not a Cloudflare rate-limit binding: a binding counts for
 * 10 or 60 seconds and per location, and this has to hold for an hour and for
 * every Worker.
 *
 * It slows down and never shuts: one email is allowed again at most
 * `REFILL_MS` after a refusal, links already sent keep working, and every
 * email that uses the allowance goes to the address's owner.
 *
 * FAILS OPEN (`countFailOpen`): with no table or no database, the email goes.
 */
export const SIGN_IN_EMAIL_BURST = 5;
export const SIGN_IN_EMAIL_REFILL_MS = 15 * 60 * 1000;

/** Expired rows removed per call. More than the one it can add, so they drain. */
const CLEANUP_ROWS = 20;

/** Take one email from the address's allowance. One statement, so it is atomic. */
async function take(emailHash: string, now: number): Promise<boolean> {
  const { fullAt } = signInEmailLimits;

  await db
    .delete(signInEmailLimits)
    .where(
      inArray(
        signInEmailLimits.emailHash,
        db
          .select({ emailHash: signInEmailLimits.emailHash })
          .from(signInEmailLimits)
          .where(lt(fullAt, now))
          .limit(CLEANUP_ROWS),
      ),
    );

  const taken = await db
    .insert(signInEmailLimits)
    .values({ emailHash, fullAt: now + SIGN_IN_EMAIL_REFILL_MS })
    .onConflictDoUpdate({
      target: signInEmailLimits.emailHash,
      set: {
        fullAt: sql`case when ${fullAt} > ${now} then ${fullAt} else ${now} end + ${SIGN_IN_EMAIL_REFILL_MS}`,
      },
      setWhere: lte(
        fullAt,
        now + (SIGN_IN_EMAIL_BURST - 1) * SIGN_IN_EMAIL_REFILL_MS,
      ),
    })
    .returning({ emailHash: signInEmailLimits.emailHash });

  return taken.length > 0;
}

/** False when this address has had its emails for now. `emailHash` is the full digest. */
export async function takeSignInEmail(emailHash: string): Promise<boolean> {
  const { limited } = await countFailOpen(
    async () => ({ success: await take(emailHash, Date.now()) }),
    "sign-in email",
  );

  return !limited;
}

/** Give one back: the provider refused the email, so nothing reached the inbox. */
export async function returnSignInEmail(emailHash: string): Promise<void> {
  await countFailOpen(async () => {
    await db
      .update(signInEmailLimits)
      .set({
        fullAt: sql`${signInEmailLimits.fullAt} - ${SIGN_IN_EMAIL_REFILL_MS}`,
      })
      .where(eq(signInEmailLimits.emailHash, emailHash));

    return { success: true };
  }, "sign-in email");
}
