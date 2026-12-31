import assert from "node:assert/strict";

export const site = "https://www.hyperwhisper.com";
export const downloadUrl = "https://download.example.test/latest.dmg";
export const checkoutUrl = "https://checkout.example.test/pay";
export const portalUrl = "https://billing.example.test/manage";

// Wrangler routes every Worker fetch here. There is deliberately no network fallback.
export function fakeServices() {
  const calls = [],
    unexpected = [],
    sessions = new Map();
  const customer = {
    id: "cus_user",
    email: "user@example.test",
    object: "customer",
  };
  const list = (data) =>
    Response.json({ object: "list", has_more: false, data });
  async function outbound(req) {
    const url = new URL(req.url);
    const route = req.method + " " + url.pathname;
    if (req.url === site + "/appcast.xml" && req.method === "GET")
      return new Response(`<item><enclosure url="${downloadUrl}"/></item>`);
    if (url.origin === "https://api.stripe.com") {
      const body = await req.text();
      calls.push({
        route,
        query: url.search,
        body,
        idempotency: req.headers.get("idempotency-key"),
        type: req.headers.get("content-type"),
      });
      switch (route) {
        case "GET /v1/promotion_codes":
          return list(url.searchParams.get("code") === "one"
            ? [{ id: "promo_one", code: "one", active: true }]
            : []);
        case "GET /v1/customers":
          return list(url.searchParams.has("email") ? [] : [customer]);
        case "POST /v1/customers":
        case "GET /v1/customers/cus_user":
          return Response.json(customer);
        case "POST /v1/checkout/sessions":
          if (
            new URLSearchParams(body).get("customer_email") ===
            "failure@example.test"
          )
            return Response.json(
              {
                error: {
                  type: "invalid_request_error",
                  message: "Checkout unavailable",
                },
              },
              { status: 400 },
            );
          return Response.json({ id: "cs_checkout", url: checkoutUrl });
        case "GET /v1/checkout/sessions": {
          const session = sessions.get(url.searchParams.get("payment_intent"));
          if (session) return list([session]);
          break;
        }
        case "POST /v1/billing_portal/sessions":
          return Response.json({ url: portalUrl });
        case "GET /v1/checkout/sessions/cs_bundle":
          return Response.json({
            id: "cs_bundle",
            payment_intent: "pi_bundle",
          });
        case "POST /v1/refunds":
          return Response.json({ id: "re_bundle", status: "succeeded" });
        case "GET /v1/charges":
          return list([]);
      }
    }
    unexpected.push(req.method + " " + url.origin + url.pathname);
    return new Response("Unexpected outbound request", { status: 400 });
  }
  return {
    calls,
    sessions,
    outbound,
    check: () => assert.deepEqual(unexpected, []),
  };
}
