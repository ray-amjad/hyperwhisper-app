import assert from "node:assert/strict";
import { bearer, hash, iso, keyPattern, created } from "./fixtures.mjs";

export default async function internal({
  vars,
  request,
  sql,
  user,
  admin,
  foreign,
}) {
  const secret = { "x-internal-secret": vars.HYPERWHISPER_INTERNAL_SECRET };
  const cron = bearer(vars.CRON_SECRET);
  const post = (route, body, headers = secret) =>
    request("/api/internal/" + route, body, headers);
  const get = (route, headers) =>
    request("/api/internal/" + route, undefined, headers);
  const email = "bundle@example.test";
  await sql(
    "update account_keys set key_hash=null,key_hint=null where id=?",
    user.keyId,
  );
  await sql(
    "update account_keys set key_hash='stale',status='revoked' where id=?",
    foreign.keyId,
  );
  await sql(
    "insert into session(id,user_id,token,expires_at) values('expired',?,'expired',1)",
    user.id,
  );
  for (const [id, date] of [
    ["old", 1],
    ["current", Date.now()],
  ])
    await sql(
      `insert into stt_latency_samples(id,provider,fly_region,duration_bucket,latency_ms,ok,attempt,created_at)
      values(?,'sample','iad','short',10,1,1,?)`,
      id,
      date,
    );

  for (const headers of [
    {},
    { "x-internal-secret": "wrong" },
    bearer("wrong"),
  ]) {
    for (const route of [
      "grant-license",
      "granted-emails",
      "licenses-for-email",
    ])
      (await post(route, { email }, headers)).check(401, {
        error: "Unauthorized",
      });
    for (const route of [
      "account-keys/fingerprints",
      "latency/prune",
      "sessions/prune",
    ])
      (await get(route, headers)).check(401, { error: "Unauthorized" });
  }
  assert.deepEqual(await sql("select id from user where email=?", email), []);
  for (const route of ["grant-license", "licenses-for-email"]) {
    (await post(route, "{")).check(400, { error: "Invalid JSON body" });
    (await post(route, {})).check(400, { error: "email is required" });
  }
  const fingerprints = "account-keys/fingerprints";
  (await get(fingerprints, cron)).check(200, {
    checked: 3,
    missing: 1,
    wrong: 1,
    updated: 2,
  });
  (await get(fingerprints, secret)).check(200, {
    checked: 3,
    missing: 0,
    wrong: 0,
    updated: 0,
  });
  for (const person of [user, foreign, admin])
    assert.deepEqual(
      await sql(
        "select key_hash,key_hint from account_keys where id=?",
        person.keyId,
      ),
      [{ key_hash: hash(person.key), key_hint: person.key.slice(0, 7) }],
    );

  for (const [route, age] of [
    ["latency/prune", 365 * 86400000],
    ["sessions/prune", 0],
  ]) {
    for (const [headers, deleted] of [
      [cron, 1],
      [secret, 0],
      [bearer(vars.HYPERWHISPER_INTERNAL_SECRET), 0],
    ]) {
      const start = Date.now();
      const res = await get(route, headers);
      const cutoff = Date.parse(res.data.cutoff);
      assert(cutoff + age >= start - 100 && cutoff + age <= Date.now() + 100);
      res.check(200, { deleted, cutoff: iso(cutoff) });
    }
  }
  assert.deepEqual(await sql("select id from stt_latency_samples"), [
    { id: "current" },
  ]);
  assert.deepEqual(
    await sql("select count(*) as live from session where expires_at>1"),
    [{ live: 3 }],
  );
  assert.deepEqual(await sql("select id from session where expires_at=1"), []);
  for (const address of [foreign.email, email])
    (await post("licenses-for-email", { email: address })).check(200, {
      licenses: [],
    });
  (await post("grant-license", { email: user.email })).check(200, {
    licenseKey: user.key,
  });
  (await post("licenses-for-email", { email: user.email })).check(200, {
    licenses: [
      {
        key: user.key,
        credits: 10,
        status: "granted",
        createdAt: iso(created),
      },
    ],
  });
  const grant = () => post("grant-license", { email: " BUNDLE@Example.test " });
  const results = await Promise.all([grant(), grant()]);
  const licenseKey = results[0].data.licenseKey;
  assert.match(licenseKey, keyPattern);
  for (const r of [...results, await grant()]) r.check(200, { licenseKey });
  const keys = await sql(
    `select k.id,k.created_at,k.key,k.status,u.email_verified,k.key_hash from account_keys k
    join user u on k.user_id=u.id where u.email=? and k.email=u.email`,
    email,
  );
  const [{ id, created_at }] = keys;
  assert.deepEqual(keys, [
    {
      id,
      created_at,
      key: licenseKey,
      status: "granted",
      email_verified: 0,
      key_hash: hash(licenseKey),
    },
  ]);
  assert.deepEqual(
    await sql(
      `select source_type,source_id,original_amount,remaining_amount,balance from credit_grants
    join credit_balances using(user_id) join account_keys using(user_id) where account_keys.id=?`,
      id,
    ),
    [
      {
        source_type: "internal_bundle",
        source_id: id,
        original_amount: 500000,
        remaining_amount: 500000,
        balance: 500000,
      },
    ],
  );
  (await post("licenses-for-email", { email })).check(200, {
    licenses: [
      {
        key: licenseKey,
        status: "granted",
        credits: 5000,
        createdAt: iso(created_at),
      },
    ],
  });
  const all = await post("granted-emails", {});
  all.data.emails.sort();
  all.check(200, { emails: [admin.email, email, user.email] });
}
