import { bigint, index, pgTable, text } from "drizzle-orm/pg-core";

import { pickTable } from "../backend";
import * as d1 from "../d1/schema";

/**
 * How many sign-in emails one address may still get
 * (`src/lib/sign-in-email-limit.ts`). `emailHash` is the SHA-256 of the
 * trimmed, lower-cased address; the address itself is never stored. `fullAt`
 * is when the address has its whole allowance back, in epoch milliseconds on
 * both databases. A row past it means the same as no row.
 */
const pgSignInEmailLimits = pgTable(
  "sign_in_email_limits",
  {
    emailHash: text("email_hash").primaryKey(),
    fullAt: bigint("full_at", { mode: "number" }).notNull(),
  },
  (table) => [index("idx_sign_in_email_limits_full_at").on(table.fullAt)],
);

export const signInEmailLimits = pickTable(
  pgSignInEmailLimits,
  d1.signInEmailLimits,
);
