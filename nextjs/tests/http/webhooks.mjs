import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { hash, keyPattern, tooLarge } from "./fixtures.mjs";

export default async function webhooks({
  request,
  vars,
  user,
  admin,
  sql,
  stripe,
  mail,
}) {
  const path = "/api/webhooks/stripe";
  const completed = "checkout.session.completed";
  const event = (id, object, type = completed) => ({
    id,
    type,
    object: "event",
    data: { object },
  });
  const mint = {
    id: "cs_mint",
    payment_status: "paid",
    customer: "cus_guest",
    customer_details: { email: "buyer@example.test", name: "Buyer" },
    payment_intent: "pi_mint",
    amount_total: 530,
    metadata: {
      purchase_type: "credits",
      credit_amount: "5000",
      fee_cents: "30",
    },
  };
  const top = {
    ...mint,
    id: "cs_top",
    customer: "cus_user",
    payment_intent: "pi_top",
    metadata: {
      ...mint.metadata,
      account_key_id: user.keyId,
      license_key: user.mask,
    },
  };
  const paid = event("evt_mint", mint);
  const post = async (payload, age = 0, valid = true) => {
    const body = JSON.stringify(payload, null, 2);
    const t = Math.floor(Date.now() / 1000) - age;
    const sig = createHmac("sha256", vars.STRIPE_WEBHOOK_SECRET)
      .update(t + "." + body)
      .digest("hex");
    return request(path, body, {
      "stripe-signature": `t=${t},v1=${valid ? sig : "0".repeat(64)}`,
    });
  };
  const accept = async (payload) =>
    (await post(payload)).check(200, { received: true });
  const events = () =>
    sql(
      "select event_id,event_type,stripe_object_id from stripe_processed_events order by stripe_object_id",
    );
  const mails = () =>
    sql(
      "select recipient,email_type,subject,status from sent_emails order by email_type",
    );
  const grants = () =>
    sql(
      "select source_id from credit_grants where source_id in ('cs_mint','cs_top')",
    );
  const balance = async (id, amount) =>
    assert.deepEqual(
      await sql("select balance from credit_balances where user_id=?", id),
      [{ balance: amount * 100 }],
    );
  async function pack(session, id, refunded = 0) {
    assert.deepEqual(
      await sql(
        `select user_id,source_type,original_amount,remaining_amount,refunded_amount,status,
      expires_at-created_at as ttl from credit_grants where source_id=?`,
        session.id,
      ),
      [
        {
          user_id: id,
          source_type: "stripe_credit_pack",
          original_amount: 500000,
          remaining_amount: 500000 - refunded * 100,
          refunded_amount: refunded * 100,
          status: refunded === 5000 ? "refunded" : "active",
          ttl: 365 * 86400000,
        },
      ],
    );
  }
  (await request(path, paid)).check(400, { error: "No signature" });
  for (const response of [await post(paid, 0, false), await post(paid, 600)])
    response.check(400, { error: "Webhook signature verification failed" });
  (
    await request(path, "x".repeat(1048577), { "stripe-signature": "invalid" })
  ).check(413, tooLarge);
  await accept(event("evt_pending", { ...mint, payment_status: "unpaid" }));
  await accept(event("evt_other", mint, "customer.created"));
  await accept(
    event("evt_unknown", { ...mint, metadata: { purchase_type: "other" } }),
  );
  const refund = (session, cents) => {
    stripe.sessions.set(session.payment_intent, session);
    return event(
      "evt_refund_" + cents,
      {
        id: "ch_" + session.id,
        payment_intent: session.payment_intent,
        amount: 530,
        amount_refunded: cents,
      },
      "charge.refunded",
    );
  };
  const early = refund(mint, 125);
  (await post(early)).check(500, { error: "Failed to process refund" });
  assert.deepEqual(await events(), []);
  assert.deepEqual(await grants(), []);
  assert.deepEqual(await mails(), []);
  assert.deepEqual(
    await sql("select id from user where email=?", mint.customer_details.email),
    [],
  );

  await accept(paid);
  await accept(paid);
  const guest = mint.customer_details.email;
  const keys = await sql(
    "select user_id,key,key_hash,key_hint,status,stripe_customer_id,stripe_session_id from account_keys where email=?",
    guest,
  );
  const [{ key, user_id: id }] = keys;
  assert.match(key, keyPattern);
  assert.deepEqual(keys, [
    {
      user_id: id,
      key,
      key_hash: hash(key),
      key_hint: key.slice(0, 7),
      status: "granted",
      stripe_customer_id: "cus_guest",
      stripe_session_id: mint.id,
    },
  ]);
  assert.deepEqual(
    await sql("select name,email,email_verified from user where id=?", id),
    [{ name: "Buyer", email: guest, email_verified: 0 }],
  );
  const recorded = {
    event_id: paid.id,
    event_type: completed,
    stripe_object_id: mint.id,
  };
  assert.deepEqual(await events(), [recorded]);
  await pack(mint, id);
  await balance(id, 5000);
  const receipt = {
    recipient: guest,
    email_type: "credit-mint",
    subject: "Your HyperWhisper key and credits",
    status: "sent",
  };
  assert.deepEqual(await mails(), [receipt]);
  const first = await mail();
  assert(
    first.text.includes(
      "ACCOUNT KEY: " + key + "\nStarting balance: 5,000 credits",
    ),
  );
  assert(first.html.includes(key) && first.html.includes("5,000"));
  for (const payload of [early, early]) {
    await accept(payload);
    await pack(mint, id, 1250);
    await balance(id, 3750);
  }
  await accept(refund(mint, 530));
  await pack(mint, id, 5000);
  await balance(id, 0);

  const concurrent = [
    event("evt_a", top),
    event("evt_b", top, "checkout.session.async_payment_succeeded"),
  ];
  await Promise.all(concurrent.map(accept));
  const rows = await events();
  const winner = concurrent.find((e) => e.id === rows[1]?.event_id);
  assert(winner);
  assert.deepEqual(rows, [
    recorded,
    { event_id: winner.id, event_type: winner.type, stripe_object_id: top.id },
  ]);
  await accept(winner);
  await pack(top, user.id);
  await balance(user.id, 5010);
  assert.deepEqual(
    await sql("select id from account_keys where user_id=?", user.id),
    [{ id: user.keyId }],
  );
  const second = await mail();
  assert(
    second.text.includes(
      "Credits added: 5,000\nNew balance: 5,010 credits\nAccount Key: " +
        user.mask,
    ),
  );
  assert(second.html.includes("5,010") && second.html.includes(user.mask));
  assert(!second.text.includes(user.key) && !second.html.includes(user.key));
  await accept(refund(top, 530));
  await pack(top, user.id, 5000);
  await balance(user.id, 10);
  assert.deepEqual(await events(), rows);
  assert.deepEqual(await mails(), [
    receipt,
    {
      recipient: user.email,
      email_type: "credit-topup",
      subject: "5,000 credits added",
      status: "sent",
    },
  ]);
  assert.deepEqual(
    stripe.calls.map((c) => c.route + c.query),
    ["mint", "mint", "mint", "mint", "top"].map(
      (name) =>
        "GET /v1/checkout/sessions?payment_intent=pi_" + name + "&limit=1",
    ),
  );

  // The key stopped working after checkout. Even a late success after
  // reinstatement must leave this payment in the hands of the reviewer.
  const held = {
    ...top,
    id: "cs_held",
    currency: "usd",
    payment_intent: "pi_held",
  };
  await sql("update account_keys set status='revoked' where id=?", user.keyId);
  const review = event("evt_held", held);
  await Promise.all([accept(review), accept(review)]);
  await sql("update account_keys set status='granted' where id=?", user.keyId);
  await accept(
    event("evt_late", held, "checkout.session.async_payment_succeeded"),
  );
  await accept(refund(held, 530));
  assert.deepEqual(
    await sql(`select stripe_session_id,reason,amount_total,currency,
    credit_amount,account_key_id,key_hint,alerted_at is not null as alerted from stripe_payment_reviews`),
    [
      {
        stripe_session_id: held.id,
        reason: "revoked",
        amount_total: 530,
        currency: "usd",
        credit_amount: 5000,
        account_key_id: user.keyId,
        key_hint: user.mask,
        alerted: 1,
      },
    ],
  );
  assert.deepEqual(
    await sql(
      "select recipient,status from sent_emails where email_type='payment-review'",
    ),
    [{ recipient: admin.email, status: "sent" }],
  );
  const alert = await mail();
  for (const body of [alert.text, alert.html]) {
    for (const fact of [
      held.id,
      held.payment_intent,
      user.email,
      user.mask,
      "$5.30",
      "5,000",
      "revoked",
    ])
      assert(body.includes(fact), fact);
    assert(!body.includes(user.key));
  }
  assert.deepEqual(
    await sql("select id from credit_grants where source_id=?", held.id),
    [],
  );
  await balance(user.id, 10);
  assert.deepEqual(await events(), rows);
  assert.equal(stripe.calls.length, 6);
}
