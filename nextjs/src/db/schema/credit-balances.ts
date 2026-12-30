import { pgTable, uuid, numeric, timestamp, text } from "drizzle-orm/pg-core";
import { pickTable } from "../backend";
import * as d1 from "../d1/schema";
import { relations } from "drizzle-orm";
import { user } from "./auth";

const pgCreditBalances = pgTable("credit_balances", {
  id: uuid("id").defaultRandom().primaryKey(),
  userId: text("user_id")
    .notNull()
    .references(() => user.id, { onDelete: "cascade" })
    .unique(),
  balance: numeric("balance", { precision: 20, scale: 2 })
    .notNull()
    .default("0"),
  updatedAt: timestamp("updated_at", { withTimezone: true })
    .notNull()
    .defaultNow(),
});

export const creditBalances = pickTable(pgCreditBalances, d1.creditBalances);

// Relations

export const creditBalancesRelations = relations(creditBalances, ({ one }) => ({
  user: one(user, {
    fields: [creditBalances.userId],
    references: [user.id],
  }),
}));
