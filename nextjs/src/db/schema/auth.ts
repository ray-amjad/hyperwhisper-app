import { pgTable, text, timestamp, boolean, uuid } from "drizzle-orm/pg-core";
import { pickTable } from "../backend";
import * as d1 from "../d1/schema";
import { relations } from "drizzle-orm";
import { accountKeys } from "./account-keys";

const pgUser = pgTable("user", {
  id: text("id").primaryKey(),
  name: text("name").notNull(),
  email: text("email").notNull().unique(),
  emailVerified: boolean("email_verified").notNull().default(false),
  image: text("image"),
  createdAt: timestamp("created_at", { withTimezone: true }).notNull().defaultNow(),
  updatedAt: timestamp("updated_at", { withTimezone: true }).notNull().defaultNow(),
  role: text("role").default("user"),
});

export const user = pickTable(pgUser, d1.user);

const pgSession = pgTable("session", {
  id: text("id").primaryKey(),
  expiresAt: timestamp("expires_at", { withTimezone: true }).notNull(),
  token: text("token").notNull().unique(),
  createdAt: timestamp("created_at", { withTimezone: true }).notNull().defaultNow(),
  updatedAt: timestamp("updated_at", { withTimezone: true }).notNull().defaultNow(),
  ipAddress: text("ip_address"),
  userAgent: text("user_agent"),
  // How this session was proven: "email" (magic link) or "account_key"
  // (the Account Key sign-in, removed on 2026-12-29). Set once at creation by the session hook in
  // src/lib/auth.ts; null for sessions created before the column existed.
  // Rotating an Account Key needs an "email" session: the key is what a
  // rotation revokes, so a session proven only by the key cannot rotate it.
  signInMethod: text("sign_in_method"),
  // Which account_keys row opened an "account_key" session. Set by the same
  // hook; null for every other session and for those older than the column.
  // That session may read this key in full and only a mask of the others. No
  // foreign key: a row that is gone simply matches nothing.
  signInLicenseId: uuid("sign_in_license_id"),
  userId: text("user_id")
    .notNull()
    .references(() => user.id, { onDelete: "cascade" }),
});

export const session = pickTable(pgSession, d1.session);

const pgAccount = pgTable("account", {
  id: text("id").primaryKey(),
  accountId: text("account_id").notNull(),
  providerId: text("provider_id").notNull(),
  userId: text("user_id")
    .notNull()
    .references(() => user.id, { onDelete: "cascade" }),
  accessToken: text("access_token"),
  refreshToken: text("refresh_token"),
  idToken: text("id_token"),
  accessTokenExpiresAt: timestamp("access_token_expires_at", { withTimezone: true }),
  refreshTokenExpiresAt: timestamp("refresh_token_expires_at", { withTimezone: true }),
  scope: text("scope"),
  password: text("password"),
  createdAt: timestamp("created_at", { withTimezone: true }).notNull().defaultNow(),
  updatedAt: timestamp("updated_at", { withTimezone: true }).notNull().defaultNow(),
});

export const account = pickTable(pgAccount, d1.account);

const pgVerification = pgTable("verification", {
  id: text("id").primaryKey(),
  identifier: text("identifier").notNull(),
  value: text("value").notNull(),
  expiresAt: timestamp("expires_at", { withTimezone: true }).notNull(),
  createdAt: timestamp("created_at", { withTimezone: true }),
  updatedAt: timestamp("updated_at", { withTimezone: true }),
});

export const verification = pickTable(pgVerification, d1.verification);

// Relations

export const userRelations = relations(user, ({ many }) => ({
  sessions: many(session),
  accounts: many(account),
  accountKeys: many(accountKeys),
}));

export const sessionRelations = relations(session, ({ one }) => ({
  user: one(user, {
    fields: [session.userId],
    references: [user.id],
  }),
}));

export const accountRelations = relations(account, ({ one }) => ({
  user: one(user, {
    fields: [account.userId],
    references: [user.id],
  }),
}));
