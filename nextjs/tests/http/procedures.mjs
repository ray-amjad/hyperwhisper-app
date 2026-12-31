import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { setTimeout as sleep } from "node:timers/promises";
import { adapter } from "./adapter.mjs";
import { created, hash, iso, keyPattern } from "./fixtures.mjs";
import { downloadUrl, portalUrl, site } from "./outbound.mjs";

const ok = (data) => ({ ok: true, status: 200, data });
const error = (status, code, message) => ({ ok: false, status, code, message });
const foreignKey = error(404, "NOT_FOUND", "Account Key not found");
const denied = error(403, "FORBIDDEN", "Admin access required");
const signIn = error(401, "UNAUTHORIZED", "You must be signed in");
const customerSignIn = error(
  401,
  "UNAUTHORIZED",
  "You must be signed in to access this resource",
);

export default async function procedures(ctx) {
  const { request, sql, user, admin, foreign, stripe } = ctx;
  const call = adapter(request, ctx.legacy);
  const people = [user, admin, foreign];
  const expect = async (name, input, person, expected) => {
    assert.deepEqual(
      await call(name, input, person?.cookie),
      expected,
      name + " as " + (person?.name ?? "guest"),
    );
  };
  for (const person of [undefined, ...people]) {
    const email = (person?.name ?? "guest") + "-download@example.test";
    await expect(
      "download.getLatestUrl",
      undefined,
      person,
      ok({ downloadUrl }),
    );
    await expect(
      "download.recordDownload",
      { email },
      person,
      ok({
        success: true,
        message: "Email recorded successfully",
        downloadUrl,
      }),
    );
    assert.deepEqual(
      await sql("select source from emails where email=?", email),
      [{ source: "hyperwhisper-download" }],
    );
    assert.deepEqual(
      await sql(
        "select email_type,status from sent_emails where recipient=?",
        email,
      ),
      [{ email_type: "welcome", status: "sent" }],
    );
  }

  const id = user.keyId,
    currentKey = user.mask;
  const now = Date.now();
  await sql(
    "update account_keys set stripe_customer_id='cus_user' where id=?",
    id,
  );
  await sql(
    "insert into device_validations(id,license_key_id,device_id,device_name,created_at,last_validated_at) values('one',?,'device','Laptop',?,?)",
    id,
    now,
    now,
  );
  const newEmail = "moved@example.test";
  const email = "granted@example.test";
  const adminInputs = {
    "admin.stats.get": undefined,
    "admin.customers.list": { search: user.email, page: 1 },
    "admin.devices.list": { days: 7, search: user.email },
    "admin.devices.forLicense": { licenseKeyId: id },
    "admin.customers.grant": { email },
    "admin.customers.addCredits": { licenseKeyId: id, amount: 1.25 },
    "admin.customers.updateEmail": { userId: user.id, newEmail },
    "admin.customers.refund": {
      licenseKeyId: foreign.keyId,
      revokeLicense: true,
    },
  };
  const keyInput = { id, currentKey };
  const customerInputs = {
    "customer.licensesWithCredits": undefined,
    "customer.credits": undefined,
    "customer.creditHistory": undefined,
    "customer.billingProviders": undefined,
    "customer.stripePortalUrl": undefined,
    "customer.issueAccountKey": undefined,
    "customer.rotateAccountKey": keyInput,
    "customer.deleteAccountKey": keyInput,
  };
  const state = () =>
    Promise.all(
      [
        "user",
        "session",
        "account_keys",
        "device_validations",
        "credit_grants",
        "credit_balances",
        "sent_emails",
      ].map((table) => sql("select * from " + table + " order by id")),
    );
  const before = await state();
  for (const [name, input] of Object.entries(adminInputs)) {
    await expect(name, input, undefined, signIn);
    for (const person of [user, foreign])
      await expect(name, input, person, denied);
  }
  for (const [name, input] of Object.entries(customerInputs))
    await expect(name, input, undefined, customerSignIn);
  for (const person of [admin, foreign]) {
    await expect("customer.rotateAccountKey", keyInput, person, foreignKey);
    await expect("customer.deleteAccountKey", keyInput, person, foreignKey);
  }
  assert.deepEqual(stripe.calls, []);
  for (const person of people) {
    const { credits, keyId, mask, grant } = person;
    const minutesRemaining = Math.floor(credits / 1.67);
    const hasStripe = person === user;
    const query = (name, expected) =>
      expect("customer." + name, undefined, person, expected);
    await query(
      "credits",
      ok({ totalCredits: credits, minutesRemaining, creditsPerMinute: 1.67 }),
    );
    await query(
      "licensesWithCredits",
      ok({
        licenses: [
          {
            id: keyId,
            key: mask,
            masked: true,
            stripeCustomerId: hasStripe ? "cus_user" : null,
            polarCustomerId: null,
            canTopUp: true,
            status: "granted",
            credits,
            minutesRemaining,
            createdAt: iso(created),
          },
        ],
        creditsPerMinute: 1.67,
        totalCredits: credits,
        totalMinutesRemaining: minutesRemaining,
      }),
    );
    await query(
      "creditHistory",
      ok({
        grants: [
          {
            id: grant,
            createdAt: iso(created),
            expiresAt: null,
            originalAmount: credits,
            remainingAmount: credits,
            refundedAmount: 0,
            expired: false,
            status: "active",
          },
        ],
      }),
    );
    await query("billingProviders", ok({ hasStripe, hasPolar: false }));
    await query(
      "stripePortalUrl",
      hasStripe
        ? ok({ url: portalUrl })
        : error(404, "NOT_FOUND", "No Stripe billing history found"),
    );
  }
  assert.deepEqual(
    stripe.calls.map((c) => c.route),
    ["GET /v1/customers/cus_user", "POST /v1/billing_portal/sessions"],
  );
  assert.equal(
    stripe.calls[1].body,
    "customer=cus_user&return_url=" + encodeURIComponent(site + "/user"),
  );
  const asAdmin = (name, data) =>
    expect(name, adminInputs[name], admin, ok(data));
  await asAdmin("admin.stats.get", {
    totalCustomers: 1,
    totalCreditsUsed: 0,
    stripeCustomers: 1,
  });
  await asAdmin("admin.customers.list", {
    customers: [
      {
        userId: user.id,
        email: user.email,
        licenseCount: 1,
        totalCredits: 10,
        totalSpentCents: 0,
        hasStripeCustomer: true,
        created: created / 1000,
        licenses: [
          {
            id,
            key: currentKey,
            status: "granted",
            credits: 10,
            stripeSessionId: null,
            stripeCustomerId: "cus_user",
            created: created / 1000,
          },
        ],
      },
    ],
    totalCustomers: 1,
    page: 1,
    pageSize: 100,
    totalPages: 1,
  });
  await asAdmin("admin.devices.list", {
    devices: [
      {
        licenseKeyId: id,
        email: user.email,
        licenseKey: currentKey,
        deviceCount: 1,
      },
    ],
    total: 1,
    nextCursor: null,
    days: 7,
  });
  await asAdmin("admin.devices.forLicense", {
    devices: [
      {
        deviceId: "device",
        deviceName: "Laptop",
        createdAt: iso(now),
        lastValidatedAt: iso(now),
      },
    ],
    total: 1,
    nextCursor: null,
  });
  assert.deepEqual(await state(), before);

  await keyChanges({ ...ctx, people, call, expect, keyInput });
  const result = await call("admin.customers.grant", { email }, admin.cookie);
  const licenseKey = result.data?.licenseKey;
  assert.match(licenseKey, keyPattern);
  assert.deepEqual(result, ok({ email, licenseKey, emailSent: true }));
  assert.deepEqual(
    await sql(
      `select k.key,k.status,g.source_type,g.original_amount,g.remaining_amount,b.balance from account_keys k
    join credit_grants g on g.user_id=k.user_id and g.source_id=k.id join credit_balances b on b.user_id=k.user_id where k.email=?`,
      email,
    ),
    [
      {
        key: licenseKey,
        status: "granted",
        source_type: "admin_license_bundle",
        original_amount: 500000,
        remaining_amount: 500000,
        balance: 500000,
      },
    ],
  );
  await asAdmin("admin.customers.addCredits", {
    licenseKeyId: id,
    previousBalance: 10,
    addedAmount: 1.25,
    newBalance: 11.25,
  });
  assert.deepEqual(
    await sql(
      `select original_amount,remaining_amount,balance from credit_grants join credit_balances using(user_id)
    where user_id=? and source_type='admin_manual'`,
      user.id,
    ),
    [{ original_amount: 125, remaining_amount: 125, balance: 1125 }],
  );
  await asAdmin("admin.customers.updateEmail", {
    email: newEmail,
    success: true,
  });
  assert.deepEqual(
    await sql("select email,email_verified from user where id=?", user.id),
    [{ email: newEmail, email_verified: 0 }],
  );
  assert.deepEqual(
    await sql(
      "select email,stripe_customer_id from account_keys where user_id=?",
      user.id,
    ),
    Array(2).fill({ email: newEmail, stripe_customer_id: null }),
  );
  assert.deepEqual(
    await sql("select id from session where user_id=?", user.id),
    [],
  );

  await sql(
    "update account_keys set stripe_session_id='cs_bundle' where id=?",
    foreign.keyId,
  );
  await sql(
    "update credit_grants set source_type='license_bundle',source_id='cs_bundle' where id=?",
    foreign.grant,
  );
  await asAdmin("admin.customers.refund", { success: true, revoked: true });
  const [lookup, refund] = stripe.calls.slice(-2);
  assert.equal(lookup.route, "GET /v1/checkout/sessions/cs_bundle");
  assert.equal(refund.route, "POST /v1/refunds");
  assert.equal(refund.body, "payment_intent=pi_bundle");
  assert.equal(refund.idempotency, "admin-refund-" + foreign.keyId);
  assert.deepEqual(
    await sql("select status from account_keys where id=?", foreign.keyId),
    [{ status: "revoked" }],
  );
  assert.deepEqual(
    await sql(
      "select status,remaining_amount,refunded_amount,balance from credit_grants join credit_balances using(user_id) where user_id=?",
      foreign.id,
    ),
    [
      {
        status: "refunded",
        remaining_amount: 0,
        refunded_amount: 3000,
        balance: 0,
      },
    ],
  );
  assert.deepEqual(
    await sql("select id from session where user_id=?", foreign.id),
    [],
  );
}

async function keyChanges({ people, user, sql, call, expect, keyInput }) {
  for (const person of people) {
    const issued = await call(
      "customer.issueAccountKey",
      undefined,
      person.cookie,
    );
    const { id, key } = issued.data ?? {};
    assert.match(key, keyPattern);
    const rows = await sql(
      "select key,key_hash,key_hint,created_at,status from account_keys where user_id=? and id=?",
      person.id,
      id,
    );
    assert.deepEqual(rows, [
      {
        key,
        key_hash: hash(key),
        key_hint: key.slice(0, 7),
        created_at: rows[0].created_at,
        status: "granted",
      },
    ]);
    assert.deepEqual(
      issued,
      ok({ id, key, createdAt: iso(rows[0].created_at), status: "granted" }),
    );
    if (person === user) {
      await expect(
        "customer.deleteAccountKey",
        { id, currentKey: key.slice(0, 7) + "…" },
        user,
        ok({ id, cloudCleared: false }),
      );
      assert.deepEqual(
        await sql("select status from account_keys where id=?", id),
        [{ status: "deleted" }],
      );
    }
  }
  const sessionRows = () =>
    sql("select id from session where user_id=?", user.id);
  const original = await sessionRows();
  await sql(
    "insert into session(id,user_id,expires_at,token,sign_in_method) values('second',?,?,?,'email')",
    user.id,
    Date.now() + 60000,
    randomUUID(),
  );
  const rotated = await call(
    "customer.rotateAccountKey",
    keyInput,
    user.cookie,
  );
  const key = rotated.data?.key;
  assert.match(key, keyPattern);
  assert.deepEqual(rotated, ok({ id: user.keyId, key, cloudCleared: false }));
  assert.deepEqual(
    await sql(
      "select key,key_hash,key_hint from account_keys where id=?",
      user.keyId,
    ),
    [{ key, key_hash: hash(key), key_hint: key.slice(0, 7) }],
  );
  assert.deepEqual(await sql("select id from device_validations"), []);
  assert.deepEqual(await sessionRows(), original);
  // Notices can be sent after the response.
  let sent;
  for (let i = 0; i < 100; i++) {
    sent = await sql(
      "select recipient,email_type from sent_emails where email_type like 'key-%' and status='sent' order by recipient,email_type",
    );
    if (sent.length >= 5) break;
    await sleep(50);
  }
  assert.deepEqual(
    sent,
    [
      ...people.map((p) => ({ recipient: p.email, email_type: "key-issued" })),
      ...["key-deleted", "key-rotated"].map((email_type) => ({
        recipient: user.email,
        email_type,
      })),
    ].sort(
      (a, b) =>
        a.recipient.localeCompare(b.recipient) ||
        a.email_type.localeCompare(b.email_type),
    ),
  );
}
