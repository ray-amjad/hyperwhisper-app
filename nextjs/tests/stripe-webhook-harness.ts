/**
 * Test harness for `lib/services/stripe-webhook.ts`.
 *
 * The webhook module reaches four collaborators at import time: the Stripe
 * client, the email service, the license-key generator and the database
 * layer. Every one of them is replaced here with `mock.module`, so the tests
 * run the REAL webhook module — its idempotency guards, its refund arithmetic
 * and its pooling rule — with no database, no network and no production
 * change. Mocking at the module boundary is what the repo's CLAUDE.md asks
 * for: no test license key and no client-side bypass ever reaches the source.
 *
 * The mocks are installed when this module is evaluated, and `loadWebhook()`
 * is the only way the tests reach the source. A test file that imports the
 * webhook path itself would bind to the real collaborators, so do not.
 */
import { accountKeyRowWithDefaults } from "./account-key-fixture";
import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";

import type { AccountKeyInsert, AccountKeyRow } from "@/src/lib/db-layer";

export interface SentEmail {
  kind: "mint" | "topup";
  payload: Record<string, unknown>;
}

export interface GrantForEventArgs {
  eventId: string;
  eventType: string;
  stripeObjectId: string;
  userId: string;
  creditAmount: number;
  topUpReceipt: boolean;
  sourceType: string;
  sourceId: string;
}

export interface RefundArgs {
  sourceType: string;
  sourceId: string;
  refundedCreditsTotal?: number;
}

/** Everything the webhook module did, in call order. */
export const calls = {
  findAccountByKey: [] as string[],
  findAccountById: [] as string[],
  findAccountsByStripeCustomer: [] as string[],
  findAccountByStripeSession: [] as string[],
  getAccountKeysByEmail: [] as string[],
  insertAccountKey: [] as AccountKeyInsert[],
  getOrCreateUser: [] as Array<{ email: string; data: unknown }>,
  grantCreditsForStripeEvent: [] as GrantForEventArgs[],
  refundCreditGrant: [] as RefundArgs[],
  hasProcessedStripeObject: [] as string[],
  getCreditBalance: [] as string[],
  generateLicenseKey: 0,
  emails: [] as SentEmail[],
  /** Payments handed to a person instead of credited (#3020). */
  heldForReview: [] as Array<Record<string, unknown>>,
  stripeSessionQueries: [] as Array<{ payment_intent?: string; limit?: number }>,
  stripeChargeRetrievals: [] as string[],
  stripeDisputeQueries: [] as Array<{ charge?: string; limit?: number }>,
};

/** What the collaborators answer. Each test sets only what it cares about. */
export const behaviour = {
  /** Keys the generator hands out, in order. Falls back to a unique key. */
  generatedKeys: [] as string[],
  /** Keys that `findAccountByKey` reports as already taken. */
  takenKeys: new Set<string>(),
  bySession: new Map<string, AccountKeyRow>(),
  byEmail: new Map<string, AccountKeyRow[]>(),
  user: { id: "user_1" } as { id: string } | null,
  insertError: null as unknown,
  /** Row `insertAccountKey` returns. `null` models a failed insert. */
  insertedRow: null as AccountKeyRow | null,
  grantForEventResult: "processed" as "processed" | "duplicate",
  creditBalance: 12_345,
  refundResult: { status: "processed", refundedAmount: 500, removedAmount: 500 } as {
    status: "processed" | "duplicate" | "not_found";
    refundedAmount: number;
    removedAmount: number;
  },
  stripeSessions: [] as unknown[],
  /** Charges `stripe.charges.retrieve` returns, by id. */
  stripeCharges: new Map<string, unknown>(),
  /** Disputes `stripe.disputes.list` returns for any charge. */
  stripeDisputes: [] as unknown[],
  /** Session ids `hasProcessedStripeObject` reports as already processed. */
  processedStripeObjects: new Set<string>(),
  emailSuccess: true,
};

export const accountKeyRow = accountKeyRowWithDefaults({
  key: "HW-AAAA-BBBB-CCCC",
});

export function resetHarness(): void {
  calls.findAccountByKey.length = 0;
  calls.findAccountById.length = 0;
  calls.findAccountsByStripeCustomer.length = 0;
  calls.findAccountByStripeSession.length = 0;
  calls.getAccountKeysByEmail.length = 0;
  calls.insertAccountKey.length = 0;
  calls.getOrCreateUser.length = 0;
  calls.grantCreditsForStripeEvent.length = 0;
  calls.refundCreditGrant.length = 0;
  calls.hasProcessedStripeObject.length = 0;
  calls.getCreditBalance.length = 0;
  calls.emails.length = 0;
  calls.heldForReview.length = 0;
  calls.stripeSessionQueries.length = 0;
  calls.stripeChargeRetrievals.length = 0;
  calls.stripeDisputeQueries.length = 0;
  calls.generateLicenseKey = 0;

  behaviour.generatedKeys = [];
  behaviour.takenKeys = new Set();
  behaviour.bySession = new Map();
  behaviour.byEmail = new Map();
  behaviour.user = { id: "user_1" };
  behaviour.insertError = null;
  behaviour.insertedRow = null;
  behaviour.grantForEventResult = "processed";
  behaviour.creditBalance = 12_345;
  behaviour.refundResult = { status: "processed", refundedAmount: 500, removedAmount: 500 };
  behaviour.stripeSessions = [];
  behaviour.stripeCharges = new Map();
  behaviour.stripeDisputes = [];
  behaviour.processedStripeObjects = new Set();
  behaviour.emailSuccess = true;
}

/**
 * The webhook module logs on every branch. Swallow it so a 30-test run stays
 * readable, and keep the lines so a failing test can still be diagnosed.
 */
export const logLines: string[] = [];

const webhookLogging = consoleSilencer(["log", "warn", "error"], logLines);

export const silenceWebhookLogging = webhookLogging.silence;
export const restoreWebhookLogging = webhookLogging.restore;

const emailOutcome = () =>
  behaviour.emailSuccess
    ? { success: true }
    : { success: false, error: "provider refused the message" };

moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    findAccountByKey: async (key: string): Promise<AccountKeyRow | null> => {
      calls.findAccountByKey.push(key);
      if (behaviour.takenKeys.has(key)) return accountKeyRow({ key });
      const pooled: AccountKeyRow[] = [];
      behaviour.byEmail.forEach((rows) => pooled.push(...rows));
      const hit = pooled.find((row) => row.key === key);
      if (hit) return hit;
      return null;
    },
    findAccountById: async (id: string): Promise<AccountKeyRow | null> => {
      calls.findAccountById.push(id);
      const pooled: AccountKeyRow[] = [];
      behaviour.byEmail.forEach((rows) => pooled.push(...rows));
      return pooled.find((row) => row.id === id) ?? null;
    },
    findAccountsByStripeCustomer: async (customerId: string): Promise<AccountKeyRow[]> => {
      calls.findAccountsByStripeCustomer.push(customerId);
      const pooled: AccountKeyRow[] = [];
      behaviour.byEmail.forEach((rows) => pooled.push(...rows));
      return pooled.filter((row) => row.stripeCustomerId === customerId);
    },
    findAccountByStripeSession: async (sessionId: string): Promise<AccountKeyRow | null> => {
      calls.findAccountByStripeSession.push(sessionId);
      return behaviour.bySession.get(sessionId) ?? null;
    },
    getAccountKeysByEmail: async (email: string): Promise<AccountKeyRow[]> => {
      calls.getAccountKeysByEmail.push(email);
      return behaviour.byEmail.get(email) ?? [];
    },
    insertAccountKey: async (data: AccountKeyInsert): Promise<AccountKeyRow | null> => {
      calls.insertAccountKey.push(data);
      if (behaviour.insertError) throw behaviour.insertError;
      return (
        behaviour.insertedRow ??
        accountKeyRow({
          key: data.key,
          email: data.email,
          userId: data.userId,
          status: data.status ?? "granted",
          stripeSessionId: data.stripeSessionId ?? null,
          stripeCustomerId: data.stripeCustomerId ?? null,
        })
      );
    },
    getOrCreateUser: async (email: string, data: unknown) => {
      calls.getOrCreateUser.push({ email, data });
      return behaviour.user;
    },
    grantCreditsForStripeEvent: async (args: GrantForEventArgs) => {
      calls.grantCreditsForStripeEvent.push(args);
      return behaviour.grantForEventResult;
    },
    hasPendingTopUpReceipt: async () => false,
    claimTopUpReceipt: async () => "grant_1",
    finishTopUpReceipt: async () => {},
    refundCreditGrant: async (args: RefundArgs) => {
      calls.refundCreditGrant.push(args);
      return behaviour.refundResult;
    },
    hasProcessedStripeObject: async (stripeObjectId: string): Promise<boolean> => {
      calls.hasProcessedStripeObject.push(stripeObjectId);
      return behaviour.processedStripeObjects.has(stripeObjectId);
    },
    getCreditBalance: async (userId: string): Promise<number> => {
      calls.getCreditBalance.push(userId);
      return behaviour.creditBalance;
    },
  },
});

moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: {
    stripe: {
      charges: {
        retrieve: async (id: string) => {
          calls.stripeChargeRetrievals.push(id);
          const found = behaviour.stripeCharges.get(id);
          if (!found) throw new Error(`No such charge: '${id}'`);
          return found;
        },
      },
      disputes: {
        list: async (query: { charge?: string; limit?: number }) => {
          calls.stripeDisputeQueries.push(query);
          return { data: behaviour.stripeDisputes };
        },
      },
      checkout: {
        sessions: {
          list: async (query: { payment_intent?: string; limit?: number }) => {
            calls.stripeSessionQueries.push(query);
            return { data: behaviour.stripeSessions };
          },
        },
      },
    },
  },
});

moduleMock.module(moduleUrl("../lib/services/license-key.ts"), {
  namedExports: {
    generateLicenseKey: (): string => {
      const next = behaviour.generatedKeys[calls.generateLicenseKey];
      calls.generateLicenseKey += 1;
      return next ?? `HW-GEN-${calls.generateLicenseKey}`;
    },
  },
});

// `stripe-payment-review.test.ts` runs both of these for real.
moduleMock.module(moduleUrl("../src/lib/payment-reviews.ts"), {
  namedExports: {
    ACCOUNT_NOT_FOUND: "account_not_found",
    findPaymentReview: async () => null,
  },
});
moduleMock.module(moduleUrl("../lib/services/payment-review-alert.ts"), {
  namedExports: {
    holdPaymentForReview: async (review: Record<string, unknown>) => {
      calls.heldForReview.push(review);
    },
  },
});

moduleMock.module(moduleUrl("../lib/services/email.ts"), {
  namedExports: {
    emailService: {
      sendCreditMint: async (payload: Record<string, unknown>) => {
        calls.emails.push({ kind: "mint", payload });
        return emailOutcome();
      },
      sendCreditTopUp: async (payload: Record<string, unknown>) => {
        calls.emails.push({ kind: "topup", payload });
        return emailOutcome();
      },
    },
  },
});

/**
 * Loads the module under test AFTER the mocks above are installed, so it binds
 * to them. Tests call this, never `import` the source path directly.
 */
export const loadWebhook = () => import("@/lib/services/stripe-webhook");
