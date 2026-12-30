import {
  pgTable,
  uuid,
  text,
  timestamp,
  uniqueIndex,
  index,
} from "drizzle-orm/pg-core";
import { pickTable } from "../backend";
import * as d1 from "../d1/schema";
import { relations } from "drizzle-orm";
import { user } from "./auth";
import { deviceValidations } from "./device-validations";

const pgAccountKeys = pgTable(
  "account_keys",
  {
    id: uuid("id").defaultRandom().primaryKey(),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    key: text("key").notNull(),
    // SHA-256 of `key` and its first characters (`account-key-fingerprint.ts`).
    // Null on a row an older version of the site wrote, until the daily
    // `/api/internal/account-keys/fingerprints` run fills it.
    keyHash: text("key_hash"),
    keyHint: text("key_hint"),
    email: text("email").notNull(),
    status: text("status").notNull().default("granted"),
    polarLicenseKeyId: text("polar_license_key_id"),
    polarCustomerId: text("polar_customer_id"),
    stripeCustomerId: text("stripe_customer_id"),
    stripeSessionId: text("stripe_session_id"),
    createdAt: timestamp("created_at", { withTimezone: true })
      .notNull()
      .defaultNow(),
    // Set only on a temporary test key (src/lib/temporary-keys.ts): from then on
    // the key is refused. Null on every customer key, which never expires.
    expiresAt: timestamp("expires_at", { withTimezone: true }),
  },
  (table) => [
    uniqueIndex("idx_account_keys_stripe_session").on(table.stripeSessionId),
    // Backs the read-then-write dedupe in importLicenseFromPolar: a unique
    // index on the stable Polar license-key id prevents two concurrent imports
    // of casing/whitespace variants of the same key from both inserting a row.
    // NULLs are distinct in Postgres unique indexes, so Stripe-only license
    // rows (no polar_license_key_id) are unaffected.
    uniqueIndex("idx_account_keys_polar_license_key_id").on(
      table.polarLicenseKeyId
    ),
    index("idx_account_keys_email").on(table.email),
    uniqueIndex("idx_account_keys_key").on(table.key),
    uniqueIndex("idx_account_keys_key_hash").on(table.keyHash),
    index("idx_account_keys_user_id").on(table.userId),
    index("idx_account_keys_polar_customer").on(table.polarCustomerId),
    index("idx_account_keys_stripe_customer").on(table.stripeCustomerId),
  ]
);

export const accountKeys = pickTable(pgAccountKeys, d1.accountKeys);

// Relations

export const accountKeysRelations = relations(accountKeys, ({ one, many }) => ({
  user: one(user, {
    fields: [accountKeys.userId],
    references: [user.id],
  }),
  deviceValidations: many(deviceValidations),
}));
