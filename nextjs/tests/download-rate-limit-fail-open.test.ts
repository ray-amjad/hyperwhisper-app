/**
 * #2136: the download form's email limiter fails open. When the binding is
 * unreachable `recordDownload` still hands the visitor the download link; when
 * the limiter refuses, the TOO_MANY_REQUESTS reply is unchanged.
 *
 * The REAL `src/server/http/app/download.ts` and `lib/rate-limit-gate.ts` run,
 * driven through Hono's request helper. Only the collaborators are
 * replaced (`mock.module`): the rate limiter, the database layer, the email
 * service and Better Auth (which `src/server/http/app/shared.ts` imports).
 */
import assert from "node:assert/strict";
import test, { afterEach, beforeEach } from "node:test";

import { ApiError } from "../src/lib/api/errors";
import { callDownload } from "./download-screen";

import { captureConsole, moduleMock, moduleUrl, type ConsoleCapture } from "./module-mock";

const behaviour = {
  /** Thrown by the limiter when set: the binding failing. */
  limitError: null as unknown,
  /** What the limiter answers when it does not throw. */
  limitSuccess: true,
};
const calls = { limit: [] as string[], upserts: 0, welcomeEmails: 0 };

moduleMock.module(moduleUrl("../lib/rate-limit.ts"), {
  namedExports: {
    downloadEmailRateLimiter: {
      limit: async (identifier: string) => {
        calls.limit.push(identifier);
        if (behaviour.limitError) throw behaviour.limitError;
        return { success: behaviour.limitSuccess, reset: Date.now() + 30_000 };
      },
    },
  },
});
moduleMock.module(moduleUrl("../src/lib/db-layer.ts"), {
  namedExports: {
    upsertEmail: async () => {
      calls.upserts += 1;
      return true;
    },
  },
});
moduleMock.module(moduleUrl("../lib/services/email.ts"), {
  namedExports: {
    emailService: {
      sendWelcomeEmail: async () => {
        calls.welcomeEmails += 1;
        return { success: true };
      },
    },
  },
});
moduleMock.module(moduleUrl("../src/lib/auth.ts"), {
  namedExports: {
    auth: { api: { getSession: async () => null } },
    getPortalSession: async () => null,
  },
});

// The download router reads NEXT_PUBLIC_SITE_URL and SUPPORT_EMAIL from the
// validated env (#682). Neither is set here, so it uses its own defaults.
moduleMock.module(moduleUrl("../src/env/server.mjs"), {
  namedExports: { env: {} },
});

const CLIENT_IP = "203.0.113.7";

let warnings: string[] = [];
let captures: ConsoleCapture[] = [];
const realFetch = globalThis.fetch;

beforeEach(() => {
  behaviour.limitError = null;
  behaviour.limitSuccess = true;
  calls.limit.length = 0;
  calls.upserts = 0;
  calls.welcomeEmails = 0;
  warnings = [];
  captures = [captureConsole(["log", "error"]), captureConsole(["warn"], warnings)];
  // `recordDownload` fetches the appcast; answer "not found" with no network.
  globalThis.fetch = (async () => new Response("", { status: 404 })) as typeof fetch;
});

afterEach(() => {
  for (const capture of captures) capture.restore();
  globalThis.fetch = realFetch;
});

async function recordDownload(): Promise<unknown> {
  return callDownload("recordDownload","mutation",{email:"visitor@example.org"},CLIENT_IP);
}

test("download: an unreachable limiter still records the download and returns the link (#2136)", async () => {
  behaviour.limitError = new TypeError(`fetch failed: limiter ${CLIENT_IP}`);

  const result = (await recordDownload()) as { success: boolean; downloadUrl: string };

  assert.equal(result.success, true);
  assert.match(result.downloadUrl, /\/api\/download$/);
  assert.deepEqual(calls.limit, [CLIENT_IP]);
  assert.equal(calls.upserts, 1, "the email is still stored");
  assert.equal(calls.welcomeEmails, 1, "the welcome email still goes out");
  assert.ok(
    warnings.includes("Rate limit unavailable for download email, failing open: TypeError"),
    warnings.join("\n"),
  );
  assert.ok(!warnings.some((line) => line.includes(CLIENT_IP)), "the error message is not logged");
});

test("download: a refusing limiter still answers TOO_MANY_REQUESTS and records nothing", async () => {
  behaviour.limitSuccess = false;

  await assert.rejects(recordDownload(), (error: unknown) => {
    assert.ok(error instanceof ApiError);
    assert.equal(error.code, "TOO_MANY_REQUESTS");
    assert.equal(error.message, "Too many requests. Please try again later.");
    return true;
  });
  assert.equal(calls.upserts, 0);
  assert.equal(calls.welcomeEmails, 0);
});
