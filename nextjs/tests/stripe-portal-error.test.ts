/**
 * customer.stripePortalUrl over a real tRPC HTTP request, when Stripe refuses
 * to open the billing portal (#2082).
 *
 * The dashboard's BillingCard prints `error.message` as is, and the tRPC
 * `errorFormatter` only rewrites a DB error's 5xx message. So whatever message
 * the procedure throws is what the customer reads. A Stripe error's message is
 * developer text (it names the customer id and the key mode); the customer must
 * get fixed copy, and the Stripe detail must still reach the server log.
 *
 * Better Auth, the database layer, the Stripe client and the validated env are
 * replaced with `mock.module`; the fetch adapter, superjson, the context
 * factory, the auth middleware, the error formatter and the router run for real.
 */
import assert from "node:assert/strict";
import { afterEach, test } from "node:test";


import superjson from "superjson";

import { accountKeyRow } from "./account-key-fixture";
import { moduleMock, moduleUrl } from "./module-mock";

const STRIPE_RAW =
  "No such customer: 'cus_portalerror'; a similar object exists in live mode, but a test mode key was used to make this request.";

/** What the fake Stripe client does on the next portal session call. */
const behaviour = {
  portalError: null as Error | null,
  portalUrl: "https://billing.stripe.test/session/bps_ok",
};

moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: {
    getPortalSession: async () => ({
          user: {
            id: "user_portal_error",
            email: "portal-error@example.test",
            role: "user",
          },
          session: { id: "session_1", signInMethod: "email" },
    }),
  },
});

moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    getAccountKeysByEmail: async () => [
      accountKeyRow({
        id: "key_row_portal_error",
        key: "HW-TEST-PORT-ALER",
        email: "portal-error@example.test",
        userId: "user_portal_error",
        status: "active",
        stripeCustomerId: "cus_portalerror",
        stripeSessionId: null,
      }),
    ],
    getCreditBalancesForUsers: async () => new Map(),
    getPaidCreditGrantsForUsers: async () => [],
  },
});

moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: {} },
});

moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: {
    stripe: {
      customers: {
        // The cached customer still belongs to the signed-in address (#2460).
        retrieve: async (id: string) => ({
          id,
          email: "portal-error@example.test",
        }),
      },
      billingPortal: {
        sessions: {
          create: async () => {
            if (behaviour.portalError) throw behaviour.portalError;
            return { url: behaviour.portalUrl };
          },
        },
      },
    },
  },
});

/** A Stripe SDK error the way the SDK throws one for a rejected customer. */
function stripeInvalidRequestError(): Error {
  const err = new Error(STRIPE_RAW) as Error & Record<string, unknown>;
  err.type = "StripeInvalidRequestError";
  err.statusCode = 400;
  err.code = "resource_missing";
  return err;
}

/** POSTs the mutation through the real fetch adapter, as the browser does. */
async function callStripePortalUrl() {
  const {customer} = await import("@/src/server/http/app/customer");
  const req = new Request("http://localhost:3000/stripePortalUrl", {
    method: "POST",
    headers: {
      "content-type": "application/json",
      cookie: "hw-session=opaque",
      origin: "http://localhost:3000",
    },
    body: JSON.stringify({ json: null }),
  });
  const res = await customer.request(req);
  return {
    status: res.status,
    body: (await res.json()) as Record<string, unknown>,
  };
}

/** Captures console.error for one call, rendered as Node would print it. */
function captureConsoleError() {
  const original = console.error;
  const lines: string[] = [];
  console.error = (...args: unknown[]) => {
    lines.push(
      args
        .map((a) =>
          a instanceof Error ? `${a.message} ${JSON.stringify(a)}` : String(a),
        )
        .join(" "),
    );
  };
  return {
    lines,
    restore() {
      console.error = original;
    },
  };
}

afterEach(() => {
  behaviour.portalError = null;
});

test("a Stripe failure in stripePortalUrl reaches the customer as fixed copy, not Stripe's text", async () => {
  const { STRIPE_PORTAL_ERROR_MESSAGE } = await import(
    "@/src/lib/portal/customer"
  );
  behaviour.portalError = stripeInvalidRequestError();

  const log = captureConsoleError();
  let result;
  try {
    result = await callStripePortalUrl();
  } finally {
    log.restore();
  }

  const error = result.body.error as { message:string; code:string };
  assert.equal(result.status, 500);
  assert.equal(error.code, "INTERNAL_SERVER_ERROR");
  assert.equal(error.message, STRIPE_PORTAL_ERROR_MESSAGE);
  assert.doesNotMatch(
    JSON.stringify(result.body),
    /No such customer|cus_|test mode key/,
    "raw Stripe API text is sent to the customer",
  );
  // The operator still sees why Stripe refused.
  assert.ok(
    log.lines.some(
      (line) => line.includes(STRIPE_RAW) && line.includes("resource_missing"),
    ),
    `Stripe's error is not in the server log: ${JSON.stringify(log.lines)}`,
  );
});

test("stripePortalUrl still returns the portal URL when Stripe opens a session", async () => {
  const result = await callStripePortalUrl();

  assert.equal(result.status, 200);
  const data = superjson.deserialize(result.body as unknown as Parameters<typeof superjson.deserialize>[0]);
  assert.deepEqual(data, { url: behaviour.portalUrl });
});
