/**
 * Test harness for `app/api/customer/profile`, the route that READS a signed-in
 * customer's Account Keys and pooled credit balance.
 *
 * The route reaches its collaborators at import time: the database layer
 * (`src/lib/db-layer.ts`) and Better Auth (`src/lib/auth.ts`). Both are replaced
 * here with `mock.module`, so the tests run the REAL route module (the session
 * gate, the pooled-credit arithmetic and the reply shape) with no database, no
 * Redis and no network.
 *
 * Mocking at the module boundary is what the repo's CLAUDE.md asks for: the
 * source keeps enforcing entitlement server-side, and no test license key and
 * no bypass ever reaches it. Every key and email in the fixtures is a made-up
 * string, and the harness answers for it only because the fake database was
 * told to.
 *
 * The mocks are installed when this module is evaluated, and the `load*`
 * helpers are the only way the tests reach the routes. A test file that
 * imports a route path itself would bind to the real collaborators, so do not.
 */
import { NextRequest } from "next/server";

import { accountKeyRowWithDefaults } from "./account-key-fixture";
import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";

import type { AccountKeyRow } from "@/src/lib/db-layer";

/** Everything the routes asked their collaborators to do, in call order. */
export const calls = {
  getAccountKeysByEmail: [] as string[],
  getCreditBalancesForUsers: [] as string[][],
  getSession: 0,
};

/** What the collaborators answer. Each test sets only what it cares about. */
export const behaviour = {
  /** Rows the fake database holds for the email under test, newest first. */
  keysByEmail: [] as AccountKeyRow[],
  /** Pooled credit balance per user id. A missing id models "no grants". */
  balances: new Map<string, number>(),
  /** Thrown by `getAccountKeysByEmail` when set — models a database fault. */
  lookupError: null as unknown,
  /** The session the profile route sees. `null` models a signed-out caller. */
  session: null as {
    user: { id: string; email?: string | null };
    session: { signInMethod?: string | null; signInLicenseId?: string | null };
  } | null,
};

export const accountKeyRow = accountKeyRowWithDefaults({
  key: "HW-AAAA-0000-0001",
});

export function resetHarness(): void {
  calls.getAccountKeysByEmail.length = 0;
  calls.getCreditBalancesForUsers.length = 0;
  calls.getSession = 0;

  behaviour.keysByEmail = [];
  behaviour.balances = new Map();
  behaviour.lookupError = null;
  behaviour.session = null;
}

/**
 * The routes log on their fault branches. Swallow it so the run stays
 * readable, and keep each line as Node would print it (util.inspect for an
 * object), so a bound param hiding in a logged error is visible to a leak check.
 */
export const logLines: string[] = [];

const routeLogging = consoleSilencer(["error"], logLines);

export const silenceRouteLogging = routeLogging.silence;
export const restoreRouteLogging = routeLogging.restore;

moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    getAccountKeysByEmail: async (email: string): Promise<AccountKeyRow[]> => {
      calls.getAccountKeysByEmail.push(email);
      if (behaviour.lookupError) throw behaviour.lookupError;
      return behaviour.keysByEmail;
    },
    getCreditBalancesForUsers: async (
      userIds: string[],
    ): Promise<Map<string, number>> => {
      calls.getCreditBalancesForUsers.push([...userIds]);
      const map = new Map<string, number>();
      for (const id of userIds) {
        const balance = behaviour.balances.get(id);
        if (balance !== undefined) map.set(id, balance);
      }
      return map;
    },
  },
});

moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: {
    auth: {
      api: {
        getSession: async (): Promise<typeof behaviour.session> => {
          calls.getSession += 1;
          return behaviour.session;
        },
      },
    },
  },
});

/** Builds the signed-in customer's GET, cookie and all. */
export function customerGet(cookie = "better-auth.session_token=made-up"): NextRequest {
  return new NextRequest("https://hyperwhisper.test/api/customer/profile", {
    method: "GET",
    headers: { cookie },
  });
}

/**
 * Loads a route module AFTER the mocks above are installed, so it binds to
 * them. Tests call these, never `import` a route path directly.
 */
export const loadCustomerProfileRoute = () =>
  import("@/app/api/customer/profile/route");
