import type { PaymentReviewEmailData } from "@/lib/templates/payment-review-email";
import type { PaymentReview } from "@/src/lib/payment-reviews";

import { emailService } from "@/lib/services/email";
import { describeDbError } from "@/lib/shared/db-error";
import {
  getAdminEmails,
  markPaymentReviewAlerted,
  recordPaymentReview,
} from "@/src/lib/payment-reviews";

type EmailOnlyFacts = Pick<
  PaymentReviewEmailData,
  "customerEmail" | "paymentIntentId"
>;

/**
 * Save a paid top-up that cannot be credited, and tell the admins once (#3020).
 *
 * Throws only when it could not be saved, so the webhook answers 500 and Stripe
 * sends the event again. A failed alert is not a reason to: the row is there
 * with `alerted_at` empty, and Sentry gets the same facts instead.
 *
 * `emailOnly` holds the customer's address: never save, log or report it.
 */
export async function holdPaymentForReview(
  review: PaymentReview,
  emailOnly: EmailOnlyFacts,
): Promise<void> {
  if (!(await recordPaymentReview(review))) return;

  // Workers Logs keep this line whatever happens to the alert.
  console.error(
    JSON.stringify({ event: "stripe.payment_needs_review", ...review }),
  );

  try {
    if (await emailAdmins(review, emailOnly)) {
      await markPaymentReviewAlerted(review.stripeSessionId);
    } else {
      await reportToSentry(review);
    }
  } catch (error) {
    console.error(
      `Payment review alert failed for session ${review.stripeSessionId}:`,
      describeDbError(error),
    );
    await reportToSentry(review);
  }
}

/** True when at least one admin's email was accepted. */
async function emailAdmins(
  review: PaymentReview,
  emailOnly: EmailOnlyFacts,
): Promise<boolean> {
  const results = await Promise.all(
    (await getAdminEmails()).map((adminEmail) =>
      emailService.sendPaymentReview({ ...review, ...emailOnly, adminEmail }),
    ),
  );

  return results.some((result) => result.success);
}

async function reportToSentry(review: PaymentReview): Promise<void> {
  try {
    const { reportServerProblem } = await import("@/sentry.server.config");

    await reportServerProblem(
      `Paid top-up needs a decision: session ${review.stripeSessionId}, ${review.creditAmount} credits, key ${review.keyHint ?? "unknown"}, ${review.reason}`,
    );
  } catch (error) {
    console.error("Payment review alert: Sentry failed:", error);
  }
}
