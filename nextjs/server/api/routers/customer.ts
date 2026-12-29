/**
 * Customer Router
 *
 * Provides authenticated customer endpoints for the customer portal.
 * All procedures require authentication (protectedProcedure).
 *
 * PROCEDURES:
 * - credits: Get total credit balance for logged-in user
 * - billingProviders: Check which billing providers the user has history with
 * - stripePortalUrl: Generate Stripe billing portal session URL
 * - rotateAccountKey: Replace one of the user's Account Keys with a fresh one
 * - issueAccountKey: Add one more Account Key to the user's account
 * - deleteAccountKey: Delete one of the user's Account Keys (never the last)
 */
import { TRPCError } from "@trpc/server";
import { z } from "zod";

import { createTRPCRouter, protectedProcedure } from "../trpc";
import {
  getAccountKeysByEmail,
  getCreditBalancesForUsers,
  getPaidCreditGrantsForUsers,
} from "@/src/lib/db-layer";
import { stripe } from "@/lib/clients/stripe";
import { stripeCustomerBelongsTo } from "@/lib/services/stripe-customer";
import { env } from "@/src/env/server.mjs";
import { CREDITS_PER_MINUTE } from "@/lib/credits-per-minute";
import { ACCOUNT_KEY_DELETED_STATUS } from "@/lib/account-key-limits";
import {
  accountKeyForSession,
  isEmailProven,
  mayTopUpAccountKey,
} from "@/src/lib/session-sign-in-method";
import { createCreditHistoryPresenter } from "./customer-credit-history";

const presentCreditHistory = createCreditHistoryPresenter();

/** What the dashboard shows when Stripe will not open the billing portal. */
export const STRIPE_PORTAL_ERROR_MESSAGE =
  "Could not open the billing portal. Please try again.";

/** The portal refusal for a session that was not proven by email. */
export const STRIPE_PORTAL_NEEDS_EMAIL_MESSAGE =
  "Sign in with the email link to open the billing portal.";

export const customerRouter = createTRPCRouter({
  /**
   * Get all licenses with their individual credit balances. Every key is a
   * mask (`accountKeyForSession`); `canTopUp` says whether this session may buy
   * credits for it.
   */
  licensesWithCredits: protectedProcedure.query(async ({ ctx }) => {
    const userEmail = ctx.user.email?.toLowerCase();

    if (!userEmail) {
      throw new TRPCError({
        code: "BAD_REQUEST",
        message: "User email not found",
      });
    }

    const licenses = await getAccountKeysByEmail(userEmail);

    if (licenses.length === 0) {
      return {
        licenses: [],
        creditsPerMinute: CREDITS_PER_MINUTE,
        totalCredits: 0,
        totalMinutesRemaining: 0,
      };
    }

    // Credits are pooled per account. Resolve balances by the licenses' distinct
    // owning users; each license reports its account balance, and the account
    // total is the sum of the DISTINCT user balances (summing per license would
    // double-count a multi-key account's pooled balance).
    const userIds = Array.from(new Set(licenses.map((l) => l.userId)));
    const balanceMap = await getCreditBalancesForUsers(userIds);

    // A key the owner deleted leaves the list. Its row stays (purchase
    // history, the Stripe link), so the balance and billing reads above and
    // below still count it.
    const licensesWithCredits = licenses
      .filter((license) => license.status !== ACCOUNT_KEY_DELETED_STATUS)
      .map((license) => {
        const credits = balanceMap.get(license.userId) || 0;
        return {
          id: license.id,
          ...accountKeyForSession(license, ctx),
          canTopUp: mayTopUpAccountKey(license.id, ctx),
          status: license.status,
          credits,
          minutesRemaining: Math.floor(credits / CREDITS_PER_MINUTE),
          createdAt: license.createdAt.toISOString(),
        };
      });

    const totalCredits = userIds.reduce(
      (sum, uid) => sum + (balanceMap.get(uid) || 0),
      0
    );

    return {
      licenses: licensesWithCredits,
      creditsPerMinute: CREDITS_PER_MINUTE,
      totalCredits,
      totalMinutesRemaining: Math.floor(totalCredits / CREDITS_PER_MINUTE),
    };
  }),

  /**
   * Get credit balance for the authenticated user.
   */
  credits: protectedProcedure.query(async ({ ctx }) => {
    const userEmail = ctx.user.email?.toLowerCase();

    if (!userEmail) {
      throw new TRPCError({
        code: "BAD_REQUEST",
        message: "User email not found",
      });
    }

    const licenses = await getAccountKeysByEmail(userEmail);

    if (licenses.length === 0) {
      return {
        totalCredits: 0,
        minutesRemaining: 0,
        creditsPerMinute: CREDITS_PER_MINUTE,
      };
    }

    // Credits are pooled per account: sum the DISTINCT user balances so a
    // multi-key account's pooled balance isn't counted once per key.
    const userIds = Array.from(new Set(licenses.map((l) => l.userId)));
    const balanceMap = await getCreditBalancesForUsers(userIds);

    let totalCredits = 0;
    for (const uid of userIds) {
      totalCredits += balanceMap.get(uid) || 0;
    }

    const minutesRemaining = Math.floor(totalCredits / CREDITS_PER_MINUTE);

    return {
      totalCredits,
      minutesRemaining,
      creditsPerMinute: CREDITS_PER_MINUTE,
    };
  }),

  /**
   * Paid credit-pack top-up history for the authenticated user.
   *
   * Returns the user's PAID credit grants (source_type = 'stripe_credit_pack')
   * newest-first, including expired ones so the dashboard can show their status.
   * Free/included bundles and admin/legacy grants are intentionally excluded.
   */
  creditHistory: protectedProcedure.query(async ({ ctx }) => {
    const userEmail = ctx.user.email?.toLowerCase();

    if (!userEmail) {
      throw new TRPCError({
        code: "BAD_REQUEST",
        message: "User email not found",
      });
    }

    const licenses = await getAccountKeysByEmail(userEmail);
    if (licenses.length === 0) {
      return { grants: [] };
    }

    // Credits are pooled per account, so history is keyed by the licenses'
    // distinct owning users (de-duped) rather than per license.
    const grants = await getPaidCreditGrantsForUsers(
      Array.from(new Set(licenses.map((l) => l.userId)))
    );

    return presentCreditHistory(grants);
  }),

  /**
   * Check which billing providers the user has history with.
   * Queries license_keys to determine billing provider history.
   */
  billingProviders: protectedProcedure.query(async ({ ctx }) => {
    const userEmail = ctx.user.email?.toLowerCase();
    if (!userEmail) return { hasStripe: false, hasPolar: false };
    const licenses = await getAccountKeysByEmail(userEmail);
    return {
      hasStripe: licenses.some((l) => !!l.stripeCustomerId),
      hasPolar: licenses.some((l) => !!l.polarCustomerId),
    };
  }),

  /**
   * Generate Stripe billing portal session URL. Needs an email-proven session:
   * the portal shows the owner's invoices and payment methods.
   */
  stripePortalUrl: protectedProcedure.mutation(async ({ ctx }) => {
    const userEmail = ctx.user.email?.toLowerCase();

    if (!userEmail) {
      throw new TRPCError({
        code: "BAD_REQUEST",
        message: "User email not found",
      });
    }

    if (!isEmailProven(ctx.signInMethod)) {
      throw new TRPCError({
        code: "FORBIDDEN",
        message: STRIPE_PORTAL_NEEDS_EMAIL_MESSAGE,
      });
    }

    // Find a license whose cached Stripe customer still belongs to this
    // email. After an admin email move the cached customer is the OLD
    // address's, and its portal shows that holder's payments (#2460).
    const licenses = await getAccountKeysByEmail(userEmail);
    const cachedCustomerIds = Array.from(
      new Set(licenses.flatMap((l) => l.stripeCustomerId ?? [])),
    );
    let stripeCustomerId: string | undefined;
    try {
      for (const id of cachedCustomerIds) {
        if (await stripeCustomerBelongsTo(id, userEmail)) {
          stripeCustomerId = id;
          break;
        }
      }
    } catch (error) {
      console.error("Stripe customer lookup failed:", error);
      throw new TRPCError({
        code: "INTERNAL_SERVER_ERROR",
        message: STRIPE_PORTAL_ERROR_MESSAGE,
      });
    }

    if (!stripeCustomerId) {
      throw new TRPCError({
        code: "NOT_FOUND",
        message: "No Stripe billing history found",
      });
    }

    const siteUrl =
      env.NEXT_PUBLIC_SITE_URL || "https://hyperwhisper.com";

    // Create Stripe billing portal session. A Stripe error's message is
    // written for developers (it can name the customer id and the key mode),
    // and BillingCard prints error.message as is, so it is logged here and
    // the customer gets fixed copy instead (#2082).
    try {
      const session = await stripe.billingPortal.sessions.create({
        customer: stripeCustomerId,
        return_url: `${siteUrl}/user`,
      });

      return { url: session.url };
    } catch (error) {
      console.error("Stripe billing portal session failed:", error);
      throw new TRPCError({
        code: "INTERNAL_SERVER_ERROR",
        message: STRIPE_PORTAL_ERROR_MESSAGE,
      });
    }
  }),

  /**
   * Rotate one of the signed-in user's Account Keys: the row keeps its id (and
   * with it credits, plan, purchase history and the Stripe link), and gets a
   * fresh key in the generator's format. The old key stops validating at once
   * on the site; the cloud's cached verdict for it is purged right after.
   *
   * Returns the new key once, to show it on the dashboard; no later call does.
   *
   * `currentKey` is the key as the dashboard showed it, its mask. Two rotations racing for one
   * row serialise on its lock, and the loser gets CONFLICT instead of a key
   * that the winner has already replaced.
   *
   * Never logs a key, old or new.
   */
  rotateAccountKey: protectedProcedure
    .input(
      z.object({
        id: z.string().uuid(),
        currentKey: z.string().trim().min(1).max(64),
      }),
    )
    .mutation(async ({ ctx, input }) => {
      // Loaded on first use: it pulls in the email client, the rate
      // limiter and the cloud purge, none of which the read procedures above
      // need at import time.
      const { rotateKeyForCaller } = await import("./customer-rotate-key");
      return rotateKeyForCaller(ctx, input);
    }),

  /**
   * Add one more Account Key to the signed-in user's account. Same user, so
   * the same credit pool, credit_pool_id and Stripe customer; nothing is
   * granted with it. Only for a user who already holds a granted key, and at
   * most `MAX_LIVE_ACCOUNT_KEYS` live keys. Needs an email-proven session.
   *
   * Returns the new key once, to show it on the dashboard. Never logs it.
   */
  issueAccountKey: protectedProcedure.mutation(async ({ ctx }) => {
    // Loaded on first use, like rotation.
    const { issueKeyForCaller } = await import("./customer-manage-keys");
    return issueKeyForCaller(ctx);
  }),

  /**
   * Delete one of the signed-in user's Account Keys, never their last live
   * one. The key dies everywhere as a rotated-away key does; the row stays as
   * `deleted` (purchase history, the Stripe link) and leaves the dashboard.
   *
   * `currentKey` is the key as the dashboard showed it: a key rotated in another
   * tab answers CONFLICT instead of being deleted unseen.
   */
  deleteAccountKey: protectedProcedure
    .input(
      z.object({
        id: z.string().uuid(),
        currentKey: z.string().trim().min(1).max(64),
      }),
    )
    .mutation(async ({ ctx, input }) => {
      const { deleteKeyForCaller } = await import("./customer-manage-keys");
      return deleteKeyForCaller(ctx, input);
    }),
});
