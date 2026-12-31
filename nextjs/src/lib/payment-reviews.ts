/**
 * Paid top-ups held for a person (#3020). A top-up is paid minutes after its
 * checkout opened, and by then its key may be revoked or gone. The Stripe
 * webhook records such a payment here and tells an admin; nothing is refunded
 * or granted by itself. While the row stands the same checkout is never
 * credited by a later delivery, so a person's own refund or grant is not
 * doubled.
 */
import { eq } from "drizzle-orm";

import { db } from "@/src/db";
import { stripePaymentReviews, user } from "@/src/db/schema";

/** The `reason` of a payment whose account could not be found at all. */
export const ACCOUNT_NOT_FOUND = "account_not_found";

/**
 * How long another delivery of the same event has to finish telling a person.
 * After that it is taken to have died on the way.
 */
const ALERT_GRACE_MS = 60_000;

export type PaymentReview = Omit<
  typeof stripePaymentReviews.$inferInsert,
  "alertedAt" | "createdAt"
>;

/**
 * Save the payment, once per checkout session. True: the caller must tell a
 * person, then call `markPaymentReviewAlerted`.
 */
export async function recordPaymentReview(
  review: PaymentReview,
): Promise<boolean> {
  const inserted = await db
    .insert(stripePaymentReviews)
    .values(review)
    .onConflictDoNothing({ target: stripePaymentReviews.stripeSessionId })
    .returning({ id: stripePaymentReviews.stripeSessionId });

  if (inserted.length > 0) return true;
  const existing = await findPaymentReview(review.stripeSessionId);

  return (
    !!existing &&
    !existing.alertedAt &&
    Date.now() - existing.createdAt.getTime() > ALERT_GRACE_MS
  );
}

export async function findPaymentReview(
  stripeSessionId: string,
): Promise<typeof stripePaymentReviews.$inferSelect | null> {
  const [row] = await db
    .select()
    .from(stripePaymentReviews)
    .where(eq(stripePaymentReviews.stripeSessionId, stripeSessionId))
    .limit(1);

  return row ?? null;
}

export async function markPaymentReviewAlerted(
  stripeSessionId: string,
): Promise<void> {
  await db
    .update(stripePaymentReviews)
    .set({ alertedAt: new Date() })
    .where(eq(stripePaymentReviews.stripeSessionId, stripeSessionId));
}

/** Who can decide: every account with the admin role. */
export async function getAdminEmails(): Promise<string[]> {
  const rows = await db
    .select({ email: user.email })
    .from(user)
    .where(eq(user.role, "admin"));

  return rows.map((row) => row.email);
}
