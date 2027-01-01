import { z } from "zod";
import Stripe from "stripe";
import { stripe } from "@/lib/clients/stripe";
import { env } from "@/src/env/server.mjs";
import { reportRouteFailure } from "@/src/server/http/route-failure";
import { readBoundedText } from "@/src/lib/bounded-body";
import {
  handleCreditPurchase,
  handleChargeRefunded,
  handleDisputeClosed,
} from "@/lib/services/stripe-webhook";

/**
 * Stripe Webhook Handler
 *
 * Handles Stripe webhook events for HyperWhisper purchases.
 * Primary event: checkout.session.completed
 * Reversals: charge.refunded, and charge.dispute.closed when the dispute is
 * lost (#2482). The Stripe endpoint must be subscribed to both.
 *
 * SUPPORTED PURCHASE TYPES:
 * - "credits": Credit pack purchase (adds to Stripe Billing Meter)
 *
 * Any other purchase_type, including the retired "license" type (#793), is
 * logged and answered 200 so Stripe does not retry it.
 *
 * SECURITY:
 * - Verifies webhook signature using STRIPE_WEBHOOK_SECRET
 * - Uses raw body for signature verification (required by Stripe)
 * - Checks the signature header BEFORE reading the body, and reads at most
 *   MAX_BODY_BYTES of it, so an unsigned or oversized POST is never buffered
 *   (#2904)
 */

/** Stripe events are a few KB; 1 MB leaves room for any real one. */
const MAX_BODY_BYTES = 1024 * 1024;

export async function POST(req: Request) {
  const signature = z.string().min(1).safeParse(req.headers.get("stripe-signature"));

  if (!signature.success) {
    console.error("Stripe webhook: No signature header");
    return Response.json({ error: "No signature" }, { status: 400 });
  }

  const webhookSecret = env.STRIPE_WEBHOOK_SECRET;
  if (!webhookSecret) {
    reportRouteFailure(req, "payment", "Stripe webhook configuration missing");

    return Response.json(
      { error: "Webhook secret not configured" },
      { status: 500 }
    );
  }

  const body = await readBoundedText(req, MAX_BODY_BYTES);

  if (body instanceof Response) {
    console.error("Stripe webhook: body over the size cap");

    return body;
  }

  let event: Stripe.Event;

  // Verify webhook signature. The async form: on Cloudflare Workers Stripe may
  // resolve its Web Crypto provider, which cannot verify synchronously.
  try {
    event = await stripe.webhooks.constructEventAsync(
      body,
      signature.data,
      webhookSecret,
    );
  } catch {
    console.error("Stripe webhook signature verification failed");

    return Response.json(
      { error: "Webhook signature verification failed" },
      { status: 400 }
    );
  }

  console.log(`Stripe webhook received: ${event.type}`);

  // Handle checkout session lifecycle events
  if (
    event.type === "checkout.session.completed" ||
    event.type === "checkout.session.async_payment_succeeded"
  ) {
    const session = event.data.object;
    const purchaseType = session.metadata?.purchase_type;

    // A session fully covered by a 100%-off promotion code completes as
    // no_payment_required and gets no later async_payment_succeeded, so it is
    // settled now (#2055). Only "unpaid" waits for the money.
    if (session.payment_status !== "paid" && session.payment_status !== "no_payment_required") {
      console.log(
        `Stripe webhook: ${event.type} for ${purchaseType} session ${session.id} is ${session.payment_status}, waiting for payment success`,
      );
      return Response.json({ received: true });
    }

    // Route to appropriate handler based on purchase type
    if (purchaseType === "credits") {
      try {
        await handleCreditPurchase(session, event.id, event.type);
      } catch (error) {
        reportRouteFailure(
          req,
          "payment",
          "Stripe webhook: Error processing credit purchase:",
          error,
        );

        return Response.json(
          { error: "Failed to process credit purchase" },
          { status: 500 }
        );
      }
    } else {
      console.log(
        `Stripe webhook: Unknown purchase type (${purchaseType}), skipping`
      );
    }
  }

  if (event.type === "checkout.session.async_payment_failed") {
    const session = event.data.object;
    const purchaseType = session.metadata?.purchase_type;

    if (purchaseType === "credits") {
      console.log(
        `Stripe webhook: async credit payment failed for session ${session.id}`,
      );
    }
  }

  // Handle charge.refunded for credit reversal
  if (event.type === "charge.refunded") {
    const charge = event.data.object;
    try {
      await handleChargeRefunded(charge);
    } catch (error) {
      reportRouteFailure(
        req,
        "payment",
        "Stripe webhook: Error processing refund:",
        error,
      );
      // Answer 500 so Stripe retries (with backoff, for up to 3 days). Not
      // every throw is a transient fault: a refund whose grant is not minted
      // yet throws on purpose so the retry after the mint takes the credits
      // back (#1798). The cases that can be shown permanent (a top-up licence
      // that is gone or not granted, a pre-ledger pack, a processed checkout
      // with no grant) return inside handleChargeRefunded and answer 200
      // (#1834). refundCreditGrant is idempotent, so a retry is safe. A fault
      // that keeps throwing stops after Stripe's 3-day retry window and is
      // left in this log.
      return Response.json(
        { error: "Failed to process refund" },
        { status: 500 }
      );
    }
  }

  // A lost chargeback takes the pack back like a refund (#2482). An open
  // dispute is not acted on: the merchant may still win it.
  if (event.type === "charge.dispute.closed") {
    const dispute = event.data.object;
    try {
      await handleDisputeClosed(dispute);
    } catch (error) {
      reportRouteFailure(
        req,
        "payment",
        "Stripe webhook: Error processing dispute:",
        error,
      );
      // 500 so Stripe retries, as for a refund: the reversal is idempotent.
      return Response.json(
        { error: "Failed to process dispute" },
        { status: 500 }
      );
    }
  }

  return Response.json({ received: true });
}
