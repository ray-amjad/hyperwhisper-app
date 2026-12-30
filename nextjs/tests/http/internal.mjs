import assert from "node:assert/strict";
import { bearer, hash, iso, privateCache } from "./fixtures.mjs";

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
      "account-keys/fingerprints",
      "latency/prune",
      "sessions/prune",
    ])
      (await get(route, headers)).check(401, { error: "Unauthorized" });
  }
  // These retired endpoints are ordinary missing pages, even with valid credentials.
  for (const route of [
    "grant-license",
    "granted-emails",
    "licenses-for-email",
  ]) {
    for (const headers of [{}, secret]) {
      for (const res of [
        await get(route, headers),
        await post(route, { email }, headers),
      ]) {
        assert.equal(res.status, 404, route);
        assert.equal(
          res.headers.get("content-type"),
          "text/html; charset=utf-8",
        );
        assert.equal(res.headers.get("cache-control"), privateCache);
        assert.equal(res.headers.get("allow"), null);
        assert.deepEqual(res.cookies, []);
      }
    }
  }
  assert.deepEqual(await sql("select id from user where email=?", email), []);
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
}
