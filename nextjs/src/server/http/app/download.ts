/**
 * Download Router
 *
 * Handles download URL generation and email recording for HyperWhisper downloads.
 * All procedures are public (anyone can download).
 *
 * PROCEDURES:
 * - getLatestUrl: Parses appcast.xml to get latest DMG download URL
 * - recordDownload: Records email, stores in database, sends welcome email
 *
 * INTEGRATIONS:
 * - Database: Email storage (emails table) via db-layer
 * - Cloudflare Email Service: welcome email sending
 * - appcast.xml: Version/download URL source
 */
import { z } from "zod";
import { Hono } from "hono";
import type { AppEnv } from "@/workers/platform/scope";
import { ApiError } from "@/src/lib/api/errors";
import {
  input,
  jsonBody,
  answer,
  isPublic,
  ownOrigin,
  screenError,
} from "./shared";

import { getClientIPFromHeaders } from "@/server/api/routers/download-ip";
import { createDisposableDomainCache } from "@/server/api/routers/download-disposable-domains";
import {
  createAppcastReader,
  createDownloadRecorder,
} from "@/server/api/routers/download-appcast";

import { upsertEmail } from "@/src/lib/db-layer";
import { disposableDomains } from "@/lib/disposable_domains";
import { emailService } from "@/lib/services/email";
import { downloadEmailRateLimiter } from "@/lib/rate-limit";
import { countFailOpen } from "@/lib/rate-limit-gate";
import { env } from "@/src/env/server.mjs";

// ============================================================================
// WIRING
// ============================================================================

const origin = env.NEXT_PUBLIC_SITE_URL || "https://hyperwhisper.com";

// `fetch` is looked up on each call, not bound here.
const getLatestDownloadUrl = createAppcastReader({
  fetch: (input, init) => fetch(input, init),
});

const recordDownload = createDownloadRecorder({
  clientIP: getClientIPFromHeaders,
  limit: (clientIP) =>
    countFailOpen(
      () => downloadEmailRateLimiter.limit(clientIP),
      "download email",
    ),
  // Cached for 1 hour. Used to block temporary email addresses.
  getDisposableDomains: createDisposableDomainCache(disposableDomains),
  upsertEmail,
  sendWelcomeEmail: (data) => emailService.sendWelcomeEmail(data),
  latestDownloadUrl: getLatestDownloadUrl,
  origin,
  supportEmail: env.SUPPORT_EMAIL ?? "hi@support.hyperwhisper.com",
});

// ============================================================================
// ROUTER
// ============================================================================

export const download = new Hono<AppEnv>()
  .onError(screenError)
  .use(ownOrigin)
  .use(isPublic)
  .get("/getLatestUrl", input("query", z.object({})), async (c) => {
    const downloadUrl = await getLatestDownloadUrl(origin);
    if (!downloadUrl)
      throw new ApiError({
        code: "INTERNAL_SERVER_ERROR",
        message: "Failed to get latest download URL",
      });
    return answer(c, { downloadUrl });
  })
  .post(
    "/recordDownload",
    input(
      "json",
      jsonBody(z.object({ email: z.string().email("Invalid email format") })),
    ),
    async (c) => {
      const { email } = c.req.valid("json");
      return answer(
        c,
        await recordDownload({ email, headers: c.req.raw.headers }),
      );
    },
  );

export type DownloadApi = typeof download;
