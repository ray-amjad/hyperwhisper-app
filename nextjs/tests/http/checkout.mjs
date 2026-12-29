import assert from "node:assert/strict";
import { client, limited, tooLarge } from "./fixtures.mjs";
import { site, checkoutUrl } from "./outbound.mjs";

// Stripe's wire encoding keeps brackets in field names and encodes spaces as %20.
function form(fields) {
  return Object.entries(fields)
    .map(
      ([field, value]) =>
        field +
        "=" +
        encodeURIComponent(value).replaceAll("(", "%28").replaceAll(")", "%29"),
    )
    .join("&");
}
function item(index, name, description, cents) {
  const line = `line_items[${index}]`;
  const price = line + "[price_data]";
  return {
    [price + "[currency]"]: "usd",
    [price + "[product_data][name]"]: name,
    [price + "[product_data][description]"]: description,
    [price + "[product_data][tax_code]"]: "txcd_10000000",
    [price + "[unit_amount]"]: cents,
    [line + "[quantity]"]: 1,
  };
}

export default async function checkout({
  request,
  origin,
  user,
  foreign,
  sql,
  stripe,
}) {
  const path = "/api/checkout/credits";
  const send = (body, headers) => request(path, body, headers);
  const original = await sql("select * from credit_grants order by id");
  for (const [body, error] of [
    ["{", "Invalid request body"],
    ...[null, [], {}, { amount: "5" }, { amount: null }].map((body) => [
      body,
      "amount must be a finite number",
    ]),
    ...[4, 501, -1, 0].map((amount) => [
      { amount },
      "amount must be between 5 and 500 dollars",
    ]),
    [{ amount: 5.5 }, "amount must be a whole number of dollars"],
    ...[null, 42, {}, []].map((licenseKey) => [
      { amount: 5, licenseKey },
      "licenseKey must be a string",
    ]),
    [{ amount: 5, licenseKey: "unknown" }, "Invalid license key"],
    [{ amount: 5, accountKeyId: user.keyId }, "Invalid license key"],
  ])
    (await send(body)).check(400, { error });
  (await send("x".repeat(16385))).check(413, tooLarge);
  for (const accountKeyId of [foreign.keyId, "bad-id", null])
    (
      await send(
        { amount: 10, accountKeyId, licenseKey: user.key },
        { cookie: user.cookie },
      )
    ).check(400, { error: "Invalid license key" });
  await sql(
    "update account_keys set status='revoked' where id=?",
    foreign.keyId,
  );
  (await send({ amount: 10, licenseKey: foreign.key })).check(400, {
    error: "License is revoked",
  });
  assert.deepEqual(stripe.calls, []);
  assert.deepEqual(
    await sql(
      "select id from account_keys where stripe_customer_id is not null",
    ),
    [],
  );

  const session = (cents, credits, fee, { email, topUp } = {}) => {
    const call = stripe.calls.shift();
    assert.equal(call.route, "POST /v1/checkout/sessions");
    assert.equal(call.query, "");
    assert.equal(call.type, "application/x-www-form-urlencoded");
    assert.equal(
      call.body,
      form({
        mode: "payment",
        ...(topUp
          ? { customer: "cus_user" }
          : {
              customer_creation: "always",
              ...(email ? { customer_email: email } : {}),
            }),
        ...item(
          0,
          "HyperWhisper Cloud credits",
          credits.toLocaleString("en-US") + " credits",
          cents,
        ),
        ...item(
          1,
          "Cloud processing fee (6%)",
          "Non-refundable HyperWhisper Cloud processing fees",
          fee,
        ),
        allow_promotion_codes: true,
        "metadata[purchase_type]": "credits",
        "metadata[credit_amount]": credits,
        "metadata[fee_cents]": fee,
        ...(topUp
          ? {
              "metadata[license_key]": user.mask,
              "metadata[account_key_id]": user.keyId,
            }
          : {}),
        "managed_payments[enabled]": true,
        success_url:
          site +
          "/purchase-success?session_id={CHECKOUT_SESSION_ID}&credits=" +
          credits,
        cancel_url: site + "/credits",
      }),
    );
    assert.deepEqual(stripe.calls, []);
  };
  (await send({ amount: 5, email: " Guest@Example.test " })).check(200, {
    checkoutUrl,
  });
  session(500, 5000, 30, { email: "guest@example.test" });
  (await send({ amount: 500, licenseKey: "  ", email: "invalid" })).check(200, {
    checkoutUrl,
  });
  session(50000, 500000, 3000);
  (
    await send({
      amount: 17,
      licenseKey: " " + user.key + " ",
      email: foreign.email,
    })
  ).check(200, { checkoutUrl });
  const [lookup, create] = stripe.calls.splice(0, 2);
  assert.equal(
    lookup.route + lookup.query,
    "GET /v1/customers?email=user%40example.test&limit=1",
  );
  assert.equal(create.route, "POST /v1/customers");
  assert.equal(
    create.body,
    form({ email: user.email, "metadata[account_key_id]": user.keyId }),
  );
  session(1700, 17000, 102, { topUp: true });
  assert.deepEqual(
    await sql(
      "select id,stripe_customer_id from account_keys where stripe_customer_id is not null",
    ),
    [{ id: user.keyId, stripe_customer_id: "cus_user" }],
  );
  (
    await send(
      { amount: 10, accountKeyId: user.keyId, licenseKey: null },
      { cookie: user.cookie },
    )
  ).check(200, { checkoutUrl });
  assert.equal(stripe.calls.shift().route, "GET /v1/customers/cus_user");
  session(1000, 10000, 60, { topUp: true });
  (await send({ amount: 5, email: "failure@example.test" })).check(500, {
    error: "Failed to create checkout session",
  });
  session(500, 5000, 30, { email: "failure@example.test" });
  assert.deepEqual(
    await sql("select * from credit_grants order by id"),
    original,
  );
  const ip = client(),
    query = "?id=1&code=a%20b&id=2";
  for (let i = 0; i < 10; i++)
    (await request("/api/checkout" + query, undefined, ip)).check(307, "", {
      location: origin + "/credits?id=1&id=2&code=a+b",
    });
  (await send({ amount: 5 }, ip)).check(429, limited, { "retry-after": "60" });
  (await request("/api/checkout", undefined, ip)).check(429, limited, {
    "retry-after": "60",
  });
  assert.deepEqual(stripe.calls, []);
}
