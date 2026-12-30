import { integer, pgTable, text, timestamp } from "drizzle-orm/pg-core";

import { pickTable } from "../backend";
import * as d1 from "../d1/schema";

/**
 * Paid top-ups whose credits have no usable account to go to (#3020): one row
 * per Checkout Session, written by the Stripe webhook
 * (`src/lib/payment-reviews.ts`). A person refunds the payment or grants the
 * credits by hand. The row never holds a full key.
 */
const pgStripePaymentReviews = pgTable("stripe_payment_reviews", {
  stripeSessionId: text("stripe_session_id").primaryKey(),
  /** The key's status then (`revoked`, `deleted`, …), or `account_not_found`. */
  reason: text("reason").notNull(),
  /** What the buyer paid, in the currency's smallest unit, tax included. */
  amountTotal: integer("amount_total"),
  currency: text("currency"),
  creditAmount: integer("credit_amount").notNull(),
  /** The `account_keys` row, when there is one. No foreign key: this outlives it. */
  accountKeyId: text("account_key_id"),
  /** The start of the key, as `maskAccountKey` shows it. */
  keyHint: text("key_hint"),
  /** When a person was told. Null: nobody has been yet. */
  alertedAt: timestamp("alerted_at", { withTimezone: true }),
  createdAt: timestamp("created_at", { withTimezone: true })
    .notNull()
    .defaultNow(),
});

export const stripePaymentReviews = pickTable(
  pgStripePaymentReviews,
  d1.stripePaymentReviews,
);
