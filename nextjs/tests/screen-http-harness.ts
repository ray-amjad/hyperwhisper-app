/** Drive the mounted Hono routes, including session checks, validation and
 * serialization.
 * Only the collaborators at the edge are replaced with `mock.module`: Better
 * Auth (`src/lib/auth.ts`), the database layer (`src/lib/db-layer.ts`), the
 * Stripe clients (`lib/clients/stripe.ts`), the mailer
 * (`lib/services/email.ts`), the rate limiters (`lib/rate-limit.ts`, which
 * would otherwise look for a Cloudflare binding) and the validated server env
 * (`src/env/server.mjs`, empty: the routers fall back to their defaults). No bypass and no test license key
 * reaches the source; who is signed in comes from the fake session alone, and
 * every identifier in the fixtures is a made-up string.
 *
 * The mocks are installed when this module is evaluated, and `loadRoute` is
 * the only way the tests reach the source. A test file that imports the route
 * itself would bind to the real collaborators, so do not.
 */
import superjson from "superjson";

import { moduleMock, moduleUrl } from "./module-mock";

export interface DeviceCountRow {
  licenseKeyId: string;
  email: string;
  licenseKey: string;
  deviceCount: number;
}

export interface DeviceRow {
  deviceId: string;
  deviceName: string | null;
  createdAt: Date;
  lastValidatedAt: Date;
}

/** Everything the source asked its collaborators to do, in call order. */
export const calls = {
  getSession: [] as Headers[],
  deviceCounts: [] as Array<number | undefined>,
  devicesForLicense: [] as Array<{
    licenseKeyId: string;
    days?: number;
    page?: { limit?: number; offset?: number; search?: string };
  }>,
  stripeCustomersList: [] as Array<Record<string, unknown>>,
  /** Any other db-layer function a test did not expect to be reached. */
  otherDb: [] as string[],
};

/** What the collaborators answer. Each test sets only what it cares about. */
export const behaviour = {
  session: null as {
    user: Record<string, unknown>;
    session: { signInMethod: string };
  } | null,
  deviceCounts: [] as DeviceCountRow[],
  devices: [] as DeviceRow[],
  /** The total `getDevicesForLicense` reports; null means `devices.length`. */
  deviceTotal: null as number | null,
  dbError: null as unknown,
  /** The one other db-layer function that throws `dbError` instead of refusing. */
  dbErrorOn: null as string | null,
  stripeCustomers: [] as Array<{ id: string }>,
  stripeError: null as unknown,
  /**
   * Thrown by download.ts's client-IP lookup when set: reaches its outer catch.
   * Not the rate limiter, which fails open since #2136 and so never gets there.
   */
  downloadOuterError: null as unknown,
};

export function resetHarness(): void {
  for (const list of Object.values(calls)) list.length = 0;
  behaviour.session = null;
  behaviour.deviceCounts = [];
  behaviour.devices = [];
  behaviour.deviceTotal = null;
  behaviour.dbError = null;
  behaviour.dbErrorOn = null;
  behaviour.stripeCustomers = [];
  behaviour.stripeError = null;
  behaviour.downloadOuterError = null;
}

moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: {
    auth: {
      api: {
        getSession: async ({ headers }: { headers: Headers }) => {
          calls.getSession.push(headers);
          return behaviour.session;
        },
      },
    },
    getPortalSession: async ({ headers }: Request) => {
      calls.getSession.push(headers);
      return behaviour.session;
    },
  },
});

/** A db-layer function the admin paths under test must never reach. */
function unexpectedDb(name: string) {
  return async () => {
    calls.otherDb.push(name);
    // Only a seeded error replaces the alarm: `dbErrorOn` alone must not
    // silence it, nor `throw null`.
    if (name === behaviour.dbErrorOn && behaviour.dbError !== null) {
      throw behaviour.dbError;
    }
    throw new Error(`unexpected db-layer call: ${name}`);
  };
}

moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    // A fake of the #1948 page: `search` keeps the rows whose email or key
    // holds it (any case), then `offset` / `limit` slice what is left.
    getDeviceCountsPerLicense: async (
      sinceDays?: number,
      page: { limit?: number; offset?: number; search?: string } = {},
    ) => {
      calls.deviceCounts.push(sinceDays);
      if (behaviour.dbError) throw behaviour.dbError;
      const needle = page.search?.trim().toLowerCase() ?? "";
      const matched = behaviour.deviceCounts.filter((r) =>
        `${r.email}\n${r.licenseKey}`.toLowerCase().includes(needle),
      );
      const offset = page.offset ?? 0;
      return {
        rows: matched.slice(offset, offset + (page.limit ?? matched.length)),
        total: matched.length,
      };
    },
    ACCOUNT_KEYS_PAGE_SIZE: 50,
    DEVICES_PAGE_SIZE: 50,
    getDevicesForLicense: async (
      licenseKeyId: string,
      days?: number,
      page?: { limit?: number; offset?: number; search?: string },
    ) => {
      calls.devicesForLicense.push({ licenseKeyId, days, page });
      if (behaviour.dbError) throw behaviour.dbError;
      return {
        devices: behaviour.devices,
        total: behaviour.deviceTotal ?? behaviour.devices.length,
      };
    },
    ...Object.fromEntries(
      [
        "upsertEmail",
        "getAccountKeysByEmail",
        "getCreditBalancesForUsers",
        "getPaidCreditGrantsForUsers",
        "getAccountKeyCustomerPage",
        "getOrCreateUser",
        "insertAccountKey",
        "findAccountByKey",
        "findAccountById",
        "getCreditBalance",
        "grantCreditLot",
        "refundCreditGrant",
        "revokeAccountKey",
        "getAccountKeysWithCreditsForUserIds",
        "getUserById",
        "getUserByEmail",
        "getUsersByIds",
        "updateCustomerEmail",
      ].map((name) => [name, unexpectedDb(name)]),
    ),
  },
});

moduleMock.module(moduleUrl("../lib/clients/stripe.ts"), {
  namedExports: {
    stripe: {
      customers: {
        list: async (params: Record<string, unknown>) => {
          calls.stripeCustomersList.push(params);
          if (behaviour.stripeError) throw behaviour.stripeError;
          return { data: behaviour.stripeCustomers };
        },
      },
    },
    // The admin customers router's pinned refund client. Never called here.
    stripeRefundApi: {},
  },
});

moduleMock.module(moduleUrl("../lib/services/email.ts"), {
  namedExports: { emailService: {} },
});

// The routers read site URL, support email and the database URL from the
// validated env (#682). None is set here, as none was in process.env before.
moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: {} },
});

moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    downloadEmailRateLimiter: { limit: async () => ({ success: true }) },
    licenseValidateRateLimiter: { limit: async () => ({ success: true }) },
    licenseValidateCloudRateLimiter: { limit: async () => ({ success: true }) },
    latencyIngestRateLimiter: { limit: async () => ({ success: true }) },
  },
});

moduleMock.module(moduleUrl("../server/api/routers/download-ip.ts"), {
  namedExports: {
    getClientIPFromHeaders: () => {
      if (behaviour.downloadOuterError) throw behaviour.downloadOuterError;
      return "203.0.113.1";
    },
  },
});

import { screenRequest } from "./screen-request";
import type { Failure } from "@/src/lib/api/errors";

export async function adminPaths() {
  const { admin } = await import("@/src/server/http/app/admin");
  return new Map(
    admin.routes
      .filter((r) => r.method !== "ALL")
      .map((r) => ["admin" + r.path.replaceAll("/", "."), r.method]),
  );
}

export function adminUser(overrides: Record<string, unknown> = {}) {
  return {
    id: "admin_1",
    email: "admin@example.com",
    name: "Admin",
    role: "admin",
    emailVerified: true,
    createdAt: new Date("2026-01-01T00:00:00Z"),
    updatedAt: new Date("2026-01-01T00:00:00Z"),
    ...overrides,
  };
}

export function plainUser(overrides: Record<string, unknown> = {}) {
  return adminUser({
    id: "user_1",
    email: "someone@example.com",
    role: "user",
    ...overrides,
  });
}

interface ScreenResult {
  status: number;
  raw: string;
  data?: unknown;
  error?: Failure;
}

const ORIGIN = "https://hyperwhisper.test";
async function readResult(res: Response): Promise<ScreenResult> {
  const raw = await res.text();
  const body = JSON.parse(raw);
  return body.error
    ? { status: res.status, raw, error: body.error }
    : { status: res.status, raw, data: superjson.deserialize(body) };
}

export async function httpQuery(
  path: string,
  input?: unknown,
  user: Record<string, unknown> | null = adminUser(),
): Promise<ScreenResult> {
  // Admin rights need a session proven by email.
  behaviour.session = user
    ? { user, session: { signInMethod: "email" } }
    : null;
  const url = new URL(`/api/app/${path.replaceAll(".", "/")}`, ORIGIN);
  if (input !== undefined) {
    url.searchParams.set("input", JSON.stringify(superjson.serialize(input)));
  }
  return readResult(
    await screenRequest(
      new Request(url, { headers: { cookie: "hw-session=abc" } }),
    ),
  );
}

/** Sends one screen API mutation as a real `POST /api/app/<group>/<operation>` request. */
export async function httpMutation(
  path: string,
  input: unknown,
  user: Record<string, unknown> | null = adminUser(),
): Promise<ScreenResult> {
  // Admin rights need a session proven by email.
  behaviour.session = user
    ? { user, session: { signInMethod: "email" } }
    : null;
  return readResult(
    await screenRequest(
      new Request(new URL(`/api/app/${path.replaceAll(".", "/")}`, ORIGIN), {
        method: "POST",
        headers: {
          origin: ORIGIN,
          cookie: "hw-session=abc",
          "content-type": "application/json",
        },
        body: JSON.stringify(superjson.serialize(input)),
      }),
    ),
  );
}
