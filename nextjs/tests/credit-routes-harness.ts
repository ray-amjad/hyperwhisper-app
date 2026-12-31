/**
 * Test harness for the two credit REST endpoints:
 * `src/server/http/api/checkout/credits` (money in — it creates the Stripe Checkout
 * session) and `src/server/http/api/license/credits` (money out — HyperWhisper Cloud reads
 * the balance here and deducts against it).
 *
 * Both routes reach three collaborators at import time: the database layer
 * (`src/lib/db-layer.ts`), the Stripe client (`lib/clients/stripe.ts`) and the
 * Cloudflare rate limiters (`lib/rate-limit.ts`, #2010). All three are replaced
 * here with `mock.module`, so the tests run the REAL route
 * modules — the amount validation, the pricing arithmetic, the license-status
 * gate, the Stripe customer resolution and the reply shapes — with no
 * database, no Stripe account and no network.
 *
 * Mocking at the module boundary is what the repo's CLAUDE.md asks for: the
 * source keeps enforcing entitlement server-side, and no test license key and
 * no bypass ever reaches it. Every key in the fixtures below is a made-up
 * string, and the harness answers for it only because the fake database was
 * told to.
 *
 * The mocks are installed when this module is evaluated, and the `load*`
 * helpers are the only way the tests reach the routes. A test file that
 * imports a route path itself would bind to the real collaborators, so do not.
 */

import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";

import type { AccountKeyRow } from "@/src/lib/db-layer";

export interface UpdateAccountKeyCall {
  id: string;
  updates: Record<string, unknown>;
}

export interface DeductCall {
  userId: string;
  amount: number;
}

export interface CustomerListQuery {
  email?: string;
  limit?: number;
}

/** Everything the routes asked their collaborators to do, in call order. */
export const calls = {
  findAccountByKey: [] as string[],
  updateAccountKey: [] as UpdateAccountKeyCall[],
  getCreditBalance: [] as string[],
  deductCreditBalance: [] as DeductCall[],
  customerList: [] as CustomerListQuery[],
  customerCreate: [] as Record<string, unknown>[],
  customerRetrieve: [] as string[],
  promotionList: [] as Record<string, unknown>[],
  sessionCreate: [] as Record<string, unknown>[],
  /** Every rate-limit check, in order: which limiter, keyed by what. */
  rateLimit: [] as RateLimitCall[],
};

export interface RateLimitCall {
  limiter: "licenseCreditsRateLimiter" | "checkoutRateLimiter";
  identifier: string;
}

/** What the collaborators answer. Each test sets only what it cares about. */
export const behaviour = {
  /** Rows the fake database holds, keyed by the exact stored key string. */
  rows: new Map<string, AccountKeyRow>(),
  /** Thrown by `findAccountByKey` when set — models a database fault. */
  lookupError: null as unknown,
  /** Thrown by `deductCreditBalance` when set — models a failed decrement. */
  deductError: null as unknown,
  /** Thrown by `getCreditBalance` when set. */
  balanceError: null as unknown,
  /** Balance `getCreditBalance` reports. */
  creditBalance: 4_200,
  /** Balance left after a successful `deductCreditBalance`. */
  balanceAfterDeduct: 3_200,
  /** What `auth.api.getSession` answers. */
  session: null as unknown,
  /** Customers `stripe.customers.list` finds for the queried email. */
  existingCustomers: [] as Array<{ id: string }>,
  /** Id `stripe.customers.create` hands back. */
  createdCustomerId: "cus_created",
  /**
   * Email `stripe.customers.retrieve` reports per customer id. An id absent
   * here reads as the email of the stored row that caches it, so a cached
   * customer belongs to its key unless a test says otherwise; `null` models a
   * deleted customer.
   */
  customerEmails: {} as Record<string, string | null>,
  promotions: [] as Array<{ id: string; code: string; active: boolean; customer?: string }>,
  /** Thrown by `stripe.checkout.sessions.create` when set. */
  sessionError: null as unknown,
  /** URL the created session carries. `null` models Stripe returning none. */
  sessionUrl: "https://checkout.stripe.test/c/pay/cs_test_1" as string | null,
  /**
   * Requests each fake limiter allows per identifier before refusing — an
   * in-memory fixed count standing in for the Cloudflare binding.
   * `Infinity` (the default) never refuses.
   */
  rateLimitMax: Number.POSITIVE_INFINITY,
  /** Milliseconds from now at which a refused window frees a slot. */
  rateLimitResetInMs: 42_000,
  /** Thrown by every limiter when set — models the binding failing. */
  rateLimitError: null as unknown,
};

/** Requests counted so far, per `limiter|identifier`. */
const rateLimitCounts = new Map<string, number>();

export { accountKeyRow } from "./account-key-fixture";

/** The secret the fake env holds. */
export const INTERNAL_SECRET = "harness-internal-secret";

/** The validated server env. A test may unset the secret, or make reading it throw. */
export const fakeEnv: { secret: string | undefined; readError: Error | null } = {
  secret: INTERNAL_SECRET,
  readError: null,
};

moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: {
    env: {
      get HYPERWHISPER_INTERNAL_SECRET(): string | undefined {
        if (fakeEnv.readError) throw fakeEnv.readError;
        return fakeEnv.secret;
      },
    },
  },
});

export function resetHarness(): void {
  fakeEnv.secret = INTERNAL_SECRET;
  fakeEnv.readError = null;
  calls.findAccountByKey.length = 0;
  calls.updateAccountKey.length = 0;
  calls.getCreditBalance.length = 0;
  calls.deductCreditBalance.length = 0;
  calls.customerList.length = 0;
  calls.customerCreate.length = 0;
  calls.customerRetrieve.length = 0;
  calls.promotionList.length = 0;
  calls.sessionCreate.length = 0;
  calls.rateLimit.length = 0;
  rateLimitCounts.clear();

  behaviour.rows = new Map();
  behaviour.lookupError = null;
  behaviour.deductError = null;
  behaviour.balanceError = null;
  behaviour.creditBalance = 4_200;
  behaviour.balanceAfterDeduct = 3_200;
  behaviour.session = null;
  behaviour.existingCustomers = [];
  behaviour.createdCustomerId = "cus_created";
  behaviour.customerEmails = {};
  behaviour.promotions = [];
  behaviour.sessionError = null;
  behaviour.sessionUrl = "https://checkout.stripe.test/c/pay/cs_test_1";
  behaviour.rateLimitMax = Number.POSITIVE_INFINITY;
  behaviour.rateLimitResetInMs = 42_000;
  behaviour.rateLimitError = null;
}

/** Puts a row in the fake database under its own `key`. */
export function storeRow(row: AccountKeyRow): AccountKeyRow {
  behaviour.rows.set(row.key, row);
  return row;
}

/**
 * The routes log on their fault branches, and the deduction route logs on its
 * success path too. Swallow it so the run stays readable, and keep the lines
 * so a failing test can still be diagnosed.
 */
export const logLines: string[] = [];

const routeLogging = consoleSilencer(["error", "log", "warn"], logLines);

export const silenceRouteLogging = routeLogging.silence;
export const restoreRouteLogging = routeLogging.restore;

moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    findAccountByKey: async (key: string): Promise<AccountKeyRow | null> => {
      calls.findAccountByKey.push(key);
      if (behaviour.lookupError) throw behaviour.lookupError;
      return behaviour.rows.get(key) ?? null;
    },
    findAccountById: async (id: string): Promise<AccountKeyRow | null> =>
      Array.from(behaviour.rows.values()).find((row) => row.id === id) ?? null,
    updateAccountKey: async (
      id: string,
      updates: Record<string, unknown>,
    ): Promise<void> => {
      calls.updateAccountKey.push({ id, updates });
    },
    getCreditBalance: async (userId: string): Promise<number> => {
      calls.getCreditBalance.push(userId);
      if (behaviour.balanceError) throw behaviour.balanceError;
      return behaviour.creditBalance;
    },
    deductCreditBalance: async (
      userId: string,
      amount: number,
    ) => {
      calls.deductCreditBalance.push({ userId, amount });
      if (behaviour.deductError) throw behaviour.deductError;
      return { status: "applied", balance: behaviour.balanceAfterDeduct, deductedAmount: amount };
    },
  },
});

// Asked by the checkout route only when a key is named by its row id.
moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: {
    auth: { api: { getSession: async () => behaviour.session } },
  },
});

moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: {
    stripe: {
      customers: {
        list: async (query: CustomerListQuery) => {
          calls.customerList.push(query);
          return { data: behaviour.existingCustomers };
        },
        create: async (params: Record<string, unknown>) => {
          calls.customerCreate.push(params);
          return { id: behaviour.createdCustomerId };
        },
        retrieve: async (id: string) => {
          calls.customerRetrieve.push(id);
          const email =
            id in behaviour.customerEmails
              ? behaviour.customerEmails[id]
              : Array.from(behaviour.rows.values()).find(
                  (row) => row.stripeCustomerId === id,
                )?.email;
          return email === null ? { id, deleted: true } : { id, email };
        },
      },
      promotionCodes: {
        list: async (query: Record<string, unknown>) => {
          calls.promotionList.push(query);
          const data = behaviour.promotions.filter(
            (p) => !query.customer || p.customer === query.customer,
          );
          return { data: data.slice(0, Number(query.limit)) };
        },
      },
      checkout: {
        sessions: {
          create: async (params: Record<string, unknown>) => {
            calls.sessionCreate.push(params);
            if (behaviour.sessionError) throw behaviour.sessionError;
            return { id: "cs_test_1", url: behaviour.sessionUrl };
          },
        },
      },
    },
  },
});

function fakeLimiter(name: RateLimitCall["limiter"]) {
  return {
    limit: async (identifier: string) => {
      calls.rateLimit.push({ limiter: name, identifier });
      if (behaviour.rateLimitError) throw behaviour.rateLimitError;
      const reset = Date.now() + behaviour.rateLimitResetInMs;
      const key = `${name}|${identifier}`;
      const count = (rateLimitCounts.get(key) ?? 0) + 1;
      rateLimitCounts.set(key, count);
      return { success: count <= behaviour.rateLimitMax, reset };
    },
  };
}

moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    licenseCreditsRateLimiter: fakeLimiter("licenseCreditsRateLimiter"),
    checkoutRateLimiter: fakeLimiter("checkoutRateLimiter"),
  },
});

/** Builds a POST request the way a native app or the web client sends one. */
export function postRequest(
  path: string,
  body: unknown,
  headers: Record<string, string> = {},
): Request {
  return new Request(`https://hyperwhisper.test${path}`, {
    method: "POST",
    headers: { "content-type": "application/json", ...headers },
    body: typeof body === "string" ? body : JSON.stringify(body),
  });
}

/** A credits charge as HyperWhisper Cloud sends it: a POST with the right secret. */
export function chargeRequest(
  path: string,
  body: unknown,
  headers: Record<string, string> = {},
): Request {
  return postRequest(path, body, { "x-internal-secret": INTERNAL_SECRET, ...headers });
}

/** Builds a GET request with the given query string. */
export function getRequest(
  path: string,
  headers: Record<string, string> = {},
): Request {
  return new Request(`https://hyperwhisper.test${path}`, {
    method: "GET",
    headers,
  });
}

/** The single session Stripe was asked to create. Fails loudly when absent. */
export function onlySessionCreate(): Record<string, unknown> {
  if (calls.sessionCreate.length !== 1) {
    throw new Error(
      `expected exactly one checkout session, got ${calls.sessionCreate.length}`,
    );
  }
  return calls.sessionCreate[0];
}

/**
 * Loads a route module AFTER the mocks above are installed, so it binds to
 * them. Tests call these, never `import` a route path directly.
 */
export const loadCheckoutCreditsRoute = () =>
  import("@/src/server/http/api/checkout/credits/route");
export const loadLicenseCreditsRoute = () =>
  import("@/src/server/http/api/license/credits/route");
export const loadAccountCreditsRoute = () =>
  import("@/src/server/http/api/account/credits/route");
export const loadCheckoutRedirectRoute = () =>
  import("@/src/server/http/api/checkout/route");
