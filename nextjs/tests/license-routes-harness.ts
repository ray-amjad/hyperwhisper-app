/**
 * Test harness for the three public license endpoints:
 * `src/server/http/api/license/validate`, `src/server/http/api/license/activate` and
 * `src/server/http/api/license/deactivate`.
 *
 * Those routes reach two collaborators at import time: the database layer
 * (`src/lib/db-layer.ts`) and the Cloudflare rate limiter
 * (`lib/rate-limit.ts`). Both are replaced here with `mock.module`, so the
 * tests run the REAL route modules — the rate-limit gate, the body parsing,
 * the entitlement check in `src/lib/license-validation.ts` and the reply
 * shapes — with no database, no Redis and no network.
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
import { NextRequest } from "next/server";

import { consoleSilencer, moduleMock, moduleUrl } from "./module-mock";

import type { AccountKeyRow } from "@/src/lib/db-layer";

export interface DeviceValidationCall {
  licenseKeyId: string;
  deviceId: string;
  deviceName?: string;
}

/** Everything the routes asked their collaborators to do, in call order. */
export const calls = {
  rateLimit: [] as string[],
  /** Checks on the allowance for calls that carry the internal secret. */
  cloudRateLimit: [] as string[],
  findAccountByKey: [] as string[],
  upsertDeviceValidation: [] as DeviceValidationCall[],
  getCreditBalance: [] as string[],
};

/** What the collaborators answer. Each test sets only what it cares about. */
export const behaviour = {
  /** `false` makes the limiter reject the next request. */
  rateLimitSuccess: true,
  /** Thrown by the limiter when set — models the binding failing. */
  rateLimitError: null as unknown,
  /** Rows the fake database holds, keyed by the exact stored key string. */
  rows: new Map<string, AccountKeyRow>(),
  /** Thrown by `findAccountByKey` when set — models a database fault. */
  lookupError: null as unknown,
  /** Thrown by `upsertDeviceValidation` when set. */
  deviceTrackingError: null as unknown,
  creditBalance: 4_200,
};

/** The secret the fake env holds. A test may unset it. */
export const INTERNAL_SECRET = "harness-internal-secret";
export const fakeEnv: { HYPERWHISPER_INTERNAL_SECRET?: string } = {
  HYPERWHISPER_INTERNAL_SECRET: INTERNAL_SECRET,
};

export { accountKeyRow } from "./account-key-fixture";

export function resetHarness(): void {
  calls.rateLimit.length = 0;
  calls.cloudRateLimit.length = 0;
  calls.findAccountByKey.length = 0;
  calls.upsertDeviceValidation.length = 0;
  calls.getCreditBalance.length = 0;
  warnLines.length = 0;

  behaviour.rateLimitSuccess = true;
  behaviour.rateLimitError = null;
  fakeEnv.HYPERWHISPER_INTERNAL_SECRET = INTERNAL_SECRET;
  behaviour.rows = new Map();
  behaviour.lookupError = null;
  behaviour.deviceTrackingError = null;
  behaviour.creditBalance = 4_200;
}

/** Puts a row in the fake database under its own `key`. */
export function storeRow(row: AccountKeyRow): AccountKeyRow {
  behaviour.rows.set(row.key, row);
  return row;
}

/**
 * The routes log on their fault branches. Swallow it so the run stays
 * readable, and keep the lines so a failing test can still be diagnosed.
 */
export const logLines: string[] = [];

/** `console.warn` lines, kept apart: the fail-open limiter warns, it does not error. */
export const warnLines: string[] = [];

const errorLogging = consoleSilencer(["error"], logLines);
const warnLogging = consoleSilencer(["warn"], warnLines);

export function silenceRouteLogging(): void {
  errorLogging.silence();
  warnLogging.silence();
}

export function restoreRouteLogging(): void {
  errorLogging.restore();
  warnLogging.restore();
}

moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    findAccountByKey: async (key: string): Promise<AccountKeyRow | null> => {
      calls.findAccountByKey.push(key);
      if (behaviour.lookupError) throw behaviour.lookupError;
      return behaviour.rows.get(key) ?? null;
    },
    upsertDeviceValidation: async (
      licenseKeyId: string,
      deviceId: string,
      deviceName?: string,
    ): Promise<void> => {
      calls.upsertDeviceValidation.push({ licenseKeyId, deviceId, deviceName });
      if (behaviour.deviceTrackingError) throw behaviour.deviceTrackingError;
    },
    getCreditBalance: async (userId: string): Promise<number> => {
      calls.getCreditBalance.push(userId);
      return behaviour.creditBalance;
    },
  },
});

moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: fakeEnv },
});

moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    licenseValidateCloudRateLimiter: {
      limit: async (identifier: string) => {
        calls.cloudRateLimit.push(identifier);
        return { success: true };
      },
    },
    licenseValidateRateLimiter: {
      limit: async (identifier: string) => {
        calls.rateLimit.push(identifier);
        if (behaviour.rateLimitError) throw behaviour.rateLimitError;
        return { success: behaviour.rateLimitSuccess };
      },
    },
  },
});

/** Builds a POST request the way a native app sends one. */
export function postRequest(
  path: string,
  body: unknown,
  headers: Record<string, string> = {},
): NextRequest {
  return new NextRequest(`https://hyperwhisper.test${path}`, {
    method: "POST",
    headers: { "content-type": "application/json", ...headers },
    body: typeof body === "string" ? body : JSON.stringify(body),
  });
}

/**
 * Loads a route module AFTER the mocks above are installed, so it binds to
 * them. Tests call these, never `import` a route path directly.
 */
export const loadValidateRoute = () =>
  import("@/src/server/http/api/license/validate/route");
export const loadActivateRoute = () =>
  import("@/src/server/http/api/license/activate/route");
export const loadDeactivateRoute = () =>
  import("@/src/server/http/api/license/deactivate/route");
export const loadAccountValidateRoute = () =>
  import("@/src/server/http/api/account/validate/route");
export const loadAccountActivateRoute = () =>
  import("@/src/server/http/api/account/activate/route");
export const loadAccountDeactivateRoute = () =>
  import("@/src/server/http/api/account/deactivate/route");
