import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { bearer, hash, keyPattern, privateCache } from "./fixtures.mjs";

export default async function accountLinks({
  request,
  user,
  foreign,
  sql,
  vars,
  stripe,
}) {
  const tool = async (name, args) => {
    const res = await request(
      "/api/mcp/admin",
      {
        jsonrpc: "2.0",
        id: 1,
        method: "tools/call",
        params: { name, arguments: args },
      },
      bearer(vars.HYPERWHISPER_ADMIN_MCP_TOKEN),
    );
    assert.equal(res.status, 200);
    assert.equal(res.data.result.isError, undefined);
    return res.data.result.structuredContent;
  };
  const make = () =>
    tool("create_temporary_key", {
      reason: "Test a desktop dictation session",
    });
  const start = Date.now();
  const { accountKey: key, expiresAt, id } = await make();
  assert.match(key, keyPattern);
  assert(
    Date.parse(expiresAt) >= start + 3600000 &&
      Date.parse(expiresAt) <= Date.now() + 3600000,
  );
  const [{ user_id }] = await sql(
    "select user_id from account_keys where id=? and key_hash=?",
    id,
    hash(key),
  );
  const credit_pool_id = createHmac("sha256", vars.CREDIT_POOL_ID_SECRET)
    .update("credit-pool:v1:" + user_id)
    .digest("hex");
  const balance = {
    credits: 500,
    credit_pool_id,
    stripe_customer_id: null,
    expires_at: expiresAt,
  };
  const typed = key.toLowerCase();
  (
    await request("/api/account/validate", {
      license_key: " " + typed + " ",
      include_credits: true,
    })
  ).check(200, { valid: true, matched_upper_case: true, ...balance });
  (await request("/api/license/credits", undefined, bearer(typed))).check(
    200,
    balance,
  );
  (
    await request(
      "/api/account/credits",
      { license_key: typed, amount: 20 },
      { "x-internal-secret": vars.HYPERWHISPER_INTERNAL_SECRET },
    )
  ).check(200, {
    credits_deducted: 20,
    credits_remaining: 480,
    credit_pool_id,
    expires_at: expiresAt,
  });
  (
    await request("/api/checkout/credits", { licenseKey: typed, amount: 10 })
  ).check(400, {
    error: "This is a temporary test key; it cannot be topped up.",
  });
  assert.deepEqual(stripe.calls, []);
  await sql("update account_keys set expires_at=1 where id=?", id);
  const expired = await request("/api/license/credits", undefined, bearer(key));
  assert.equal(expired.status, 400);
  assert.equal(expired.data.error, "License is expired");
  const second = await make();
  assert.deepEqual(await tool("revoke_temporary_key", { id: second.id }), {
    id: second.id,
    status: "revoked",
    note: "HyperWhisper Cloud did not confirm it. It may take the key until its end time.",
  });
  const revoked = await request("/api/license/validate", {
    license_key: second.accountKey,
  });
  assert.equal(revoked.status, 400);
  assert.equal(revoked.data.error, "License is revoked");

  const linkedKey = "HW-" + foreign.key.toUpperCase();
  await sql(
    "update account_keys set key=?, key_hash=?, key_hint=? where id=?",
    linkedKey,
    hash(linkedKey),
    linkedKey.slice(0, 7),
    foreign.keyId,
  );
  const visit = (query, visitor) =>
    request(
      "/en/credits?" + query,
      undefined,
      visitor ? { cookie: visitor.cookie } : {},
    );
  const signIn = "/en/user/sign-in?returnTo=/en/user/dashboard";
  for (const [visitor, location] of [
    [undefined, signIn],
    [foreign, signIn],
    [user, "/en/credits?account=" + foreign.keyId],
  ]) {
    const res = await visit(
      "id=x&license_key=x&license_key=+" + linkedKey.toLowerCase(),
      visitor,
    );
    assert.equal(res.status, 307);
    assert.equal(res.headers.get("location"), location);
    assert(!location.toLowerCase().includes(linkedKey.toLowerCase()));
  }
  const question = await visit("account=" + foreign.keyId, user);
  assert.equal(question.status, 200);
  assert.equal(question.headers.get("cache-control"), privateCache);
  for (const text of [
    "Which account do you want to top up?",
    "f***@example.test",
    user.email,
    linkedKey.slice(0, 7) + "…",
    "Switch account",
    "Stay on this account",
  ])
    assert(question.data.includes(text), text);
  assert(
    !question.data.includes(linkedKey) &&
      !question.data.includes(foreign.email),
  );
  const unknown = await visit("account=unknown", user);
  assert.equal(unknown.status, 200);
  assert(unknown.data.includes("We could not confirm"));
  assert(!unknown.data.includes("f***@example.test"));
}
