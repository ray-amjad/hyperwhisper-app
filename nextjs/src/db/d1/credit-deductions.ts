import { integer, sqliteTable, text } from "drizzle-orm/sqlite-core";

// D1-only receipts. Amounts are integer hundredths. The hash keeps caller
// input out of the ledger. A receipt and its spend commit in the same batch.
export const creditDeductions = sqliteTable("credit_deductions", {
  keyHash: text("key_hash").primaryKey(),
  accountKeyId: text("account_key_id").notNull(),
  amount: integer("amount").notNull(),
  deducted: integer("deducted").notNull(),
  remaining: integer("remaining"),
  createdAt: integer("created_at").notNull(),
});
