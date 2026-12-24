import { index, numeric, pgTable, text, timestamp, uuid } from "drizzle-orm/pg-core";

/**
 * One row per credit charge that carried an `idempotency_key`
 * (`POST /api/license/credits`, #3086). The row is written in the SAME
 * transaction as the deduction, so it exists exactly when the charge landed,
 * and the primary key is what makes a repeated key deduct once.
 *
 * The row keeps what the first reply said (`amount`, `credits_remaining`), so
 * a repeat is answered with the same numbers.
 *
 * RETENTION: a key only has to outlive the caller's retry, which is seconds.
 * Nothing prunes the table on its own. Rows older than 30 days can be deleted
 * at any time, in batches if the table is large:
 *
 *   DELETE FROM credit_deduction_keys
 *   WHERE created_at < now() - interval '30 days';
 *
 * Until a row is deleted its key keeps answering with the original reply;
 * after that the key counts as new.
 */
export const creditDeductionKeys = pgTable(
  "credit_deduction_keys",
  {
    idempotencyKey: text("idempotency_key").primaryKey(),
    // The Account Key row that was charged. Deliberately not a foreign key:
    // the row is short-lived, and an FK would lock the Account Key row on
    // every charge.
    accountKeyId: uuid("account_key_id").notNull(),
    amount: numeric("amount", { precision: 20, scale: 2 }).notNull(),
    // Null only inside the charging transaction, between claiming the key and
    // knowing the balance. No other transaction can see it null.
    creditsRemaining: numeric("credits_remaining", { precision: 20, scale: 2 }),
    createdAt: timestamp("created_at", { withTimezone: true })
      .notNull()
      .defaultNow(),
  },
  // Serves the retention delete above.
  (table) => [index("credit_deduction_keys_created_at_idx").on(table.createdAt)],
);
