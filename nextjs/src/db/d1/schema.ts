/**
 * The D1 (SQLite) twin of every table in `../schema`. Same table, column and
 * index names, same JavaScript values. What is stored differs:
 *
 *  - timestamptz -> INTEGER, milliseconds since the epoch.
 *  - numeric(20,2) -> INTEGER hundredths. SQLite has no decimal type, and a
 *    REAL balance would drift. Raw SQL over a credit column is in hundredths.
 *  - boolean -> INTEGER 0/1, uuid -> lower-case TEXT, jsonb -> TEXT.
 *
 * The foreign keys and their cascades are enforced: D1 always runs with
 * `PRAGMA foreign_keys = on`.
 */
import { sql } from "drizzle-orm";
import {
  customType,
  index,
  integer,
  sqliteTable,
  text,
  uniqueIndex,
} from "drizzle-orm/sqlite-core";

import { fromHundredths, toHundredths } from "./hundredths";

const credits = customType<{ data: string; driverData: number }>({
  dataType: () => "integer",
  toDriver: toHundredths,
  fromDriver: fromHundredths,
});

const instant = (name: string) => integer(name, { mode: "timestamp_ms" });

const NOW = sql`(cast(unixepoch('subsec') * 1000 as integer))`;

const instantNow = (name: string) =>
  instant(name)
    .notNull()
    .default(NOW)
    .$defaultFn(() => new Date());

const uuidKey = () =>
  text("id")
    .primaryKey()
    .$defaultFn(() => crypto.randomUUID());

export const user = sqliteTable("user", {
  id: text("id").primaryKey(),
  name: text("name").notNull(),
  email: text("email").notNull().unique("user_email_unique"),
  emailVerified: integer("email_verified", { mode: "boolean" })
    .notNull()
    .default(false),
  image: text("image"),
  createdAt: instantNow("created_at"),
  updatedAt: instantNow("updated_at"),
  role: text("role").default("user"),
});

export const session = sqliteTable(
  "session",
  {
    id: text("id").primaryKey(),
    expiresAt: instant("expires_at").notNull(),
    token: text("token").notNull().unique("session_token_unique"),
    createdAt: instantNow("created_at"),
    updatedAt: instantNow("updated_at"),
    ipAddress: text("ip_address"),
    userAgent: text("user_agent"),
    signInMethod: text("sign_in_method"),
    signInLicenseId: text("sign_in_license_id"),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
  },
  // Not in Postgres. D1 bills rows read, and every key change sweeps by user.
  (t) => [index("session_user_id_idx").on(t.userId)],
);

export const account = sqliteTable(
  "account",
  {
    id: text("id").primaryKey(),
    accountId: text("account_id").notNull(),
    providerId: text("provider_id").notNull(),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    accessToken: text("access_token"),
    refreshToken: text("refresh_token"),
    idToken: text("id_token"),
    accessTokenExpiresAt: instant("access_token_expires_at"),
    refreshTokenExpiresAt: instant("refresh_token_expires_at"),
    scope: text("scope"),
    password: text("password"),
    createdAt: instantNow("created_at"),
    updatedAt: instantNow("updated_at"),
  },
  (t) => [index("account_user_id_idx").on(t.userId)],
);

export const verification = sqliteTable("verification", {
  id: text("id").primaryKey(),
  identifier: text("identifier").notNull(),
  value: text("value").notNull(),
  expiresAt: instant("expires_at").notNull(),
  createdAt: instant("created_at"),
  updatedAt: instant("updated_at"),
});

export const accountKeys = sqliteTable(
  "account_keys",
  {
    id: uuidKey(),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    key: text("key").notNull(),
    keyHash: text("key_hash"),
    keyHint: text("key_hint"),
    email: text("email").notNull(),
    status: text("status").notNull().default("granted"),
    polarLicenseKeyId: text("polar_license_key_id"),
    polarCustomerId: text("polar_customer_id"),
    stripeCustomerId: text("stripe_customer_id"),
    stripeSessionId: text("stripe_session_id"),
    createdAt: instantNow("created_at"),
    expiresAt: instant("expires_at"),
  },
  (t) => [
    uniqueIndex("idx_account_keys_stripe_session").on(t.stripeSessionId),
    uniqueIndex("idx_account_keys_polar_license_key_id").on(
      t.polarLicenseKeyId,
    ),
    index("idx_account_keys_email").on(t.email),
    uniqueIndex("idx_account_keys_key").on(t.key),
    uniqueIndex("idx_account_keys_key_hash").on(t.keyHash),
    index("idx_account_keys_user_id").on(t.userId),
    index("idx_account_keys_polar_customer").on(t.polarCustomerId),
    index("idx_account_keys_stripe_customer").on(t.stripeCustomerId),
  ],
);

export const deviceValidations = sqliteTable(
  "device_validations",
  {
    id: uuidKey(),
    licenseKeyId: text("license_key_id")
      .notNull()
      .references(() => accountKeys.id, { onDelete: "cascade" }),
    deviceId: text("device_id").notNull(),
    deviceName: text("device_name"),
    createdAt: instantNow("created_at"),
    lastValidatedAt: instantNow("last_validated_at"),
  },
  (t) => [
    uniqueIndex("idx_device_license_device").on(t.licenseKeyId, t.deviceId),
    index("idx_device_validations_device_id").on(t.deviceId),
    index("idx_device_validations_last_validated").on(t.lastValidatedAt),
  ],
);

export const creditBalances = sqliteTable("credit_balances", {
  id: uuidKey(),
  userId: text("user_id")
    .notNull()
    .references(() => user.id, { onDelete: "cascade" })
    .unique("credit_balances_user_id_unique"),
  balance: credits("balance").notNull().default("0"),
  updatedAt: instantNow("updated_at"),
});

export const creditGrants = sqliteTable(
  "credit_grants",
  {
    id: uuidKey(),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    sourceType: text("source_type").notNull(),
    sourceId: text("source_id").notNull(),
    topUpReceiptState: text("top_up_receipt_state"),
    originalAmount: credits("original_amount").notNull(),
    remainingAmount: credits("remaining_amount").notNull(),
    refundedAmount: credits("refunded_amount").notNull().default("0"),
    status: text("status").notNull().default("active"),
    expiresAt: instant("expires_at"),
    createdAt: instantNow("created_at"),
    updatedAt: instantNow("updated_at"),
  },
  (t) => [
    uniqueIndex("credit_grants_source_unique").on(t.sourceType, t.sourceId),
    index("credit_grants_user_source_remaining_idx").on(
      t.userId,
      t.sourceType,
      t.remainingAmount,
    ),
    index("credit_grants_user_status_expires_idx").on(
      t.userId,
      t.status,
      t.expiresAt,
    ),
  ],
);

export const emails = sqliteTable("emails", {
  id: uuidKey(),
  email: text("email").notNull().unique("emails_email_unique"),
  source: text("source"),
  createdAt: instantNow("created_at"),
});

export const sentEmails = sqliteTable(
  "sent_emails",
  {
    id: uuidKey(),
    recipient: text("recipient").notNull(),
    emailType: text("email_type").notNull(),
    subject: text("subject"),
    providerMessageId: text("provider_message_id"),
    status: text("status").notNull(),
    errorMessage: text("error_message"),
    createdAt: instantNow("created_at"),
  },
  (t) => [
    index("sent_emails_recipient_idx").on(t.recipient),
    index("sent_emails_created_at_idx").on(t.createdAt),
  ],
);

export const blogPosts = sqliteTable(
  "blog_posts",
  {
    id: uuidKey(),
    externalId: text("external_id")
      .notNull()
      .unique("blog_posts_external_id_unique"),
    source: text("source").notNull().default("outrank"),
    locale: text("locale").notNull().default("en"),
    slug: text("slug").notNull(),
    title: text("title").notNull(),
    description: text("description"),
    contentMarkdown: text("content_markdown").notNull(),
    contentHtml: text("content_html").notNull(),
    imageUrl: text("image_url"),
    imageAlt: text("image_alt"),
    tags: text("tags", { mode: "json" }).$type<string[]>().notNull().default([]),
    publishedAt: instantNow("published_at"),
    createdAt: instantNow("created_at"),
    updatedAt: instantNow("updated_at"),
  },
  (t) => [
    uniqueIndex("blog_posts_locale_slug_unique").on(t.locale, t.slug),
    index("blog_posts_published_at_idx").on(t.publishedAt),
  ],
);

export const stripeProcessedEvents = sqliteTable(
  "stripe_processed_events",
  {
    eventId: text("event_id").primaryKey(),
    eventType: text("event_type").notNull(),
    stripeObjectId: text("stripe_object_id").notNull(),
    createdAt: instantNow("created_at"),
  },
  (t) => [
    uniqueIndex("stripe_processed_events_object_id_unique").on(
      t.stripeObjectId,
    ),
  ],
);

export const stripePaymentReviews = sqliteTable("stripe_payment_reviews", {
  stripeSessionId: text("stripe_session_id").primaryKey(),
  reason: text("reason").notNull(),
  amountTotal: integer("amount_total"),
  currency: text("currency"),
  creditAmount: integer("credit_amount").notNull(),
  accountKeyId: text("account_key_id"),
  keyHint: text("key_hint"),
  alertedAt: instant("alerted_at"),
  createdAt: instantNow("created_at"),
});

export const sttLatencySamples = sqliteTable(
  "stt_latency_samples",
  {
    id: uuidKey(),
    provider: text("provider").notNull(),
    model: text("model"),
    flyRegion: text("fly_region").notNull(),
    audioSeconds: integer("audio_seconds"),
    durationBucket: text("duration_bucket").notNull(),
    latencyMs: integer("latency_ms").notNull(),
    ok: integer("ok", { mode: "boolean" }).notNull(),
    failureKind: text("failure_kind"),
    attempt: integer("attempt").notNull(),
    createdAt: instantNow("created_at"),
  },
  (t) => [
    index("stt_latency_samples_agg_idx").on(
      t.durationBucket,
      t.createdAt,
      t.provider,
      t.flyRegion,
    ),
    index("stt_latency_samples_created_at_idx").on(t.createdAt),
  ],
);

export const signInEmailLimits = sqliteTable(
  "sign_in_email_limits",
  {
    emailHash: text("email_hash").primaryKey(),
    fullAt: integer("full_at").notNull(),
  },
  (t) => [index("idx_sign_in_email_limits_full_at").on(t.fullAt)],
);
