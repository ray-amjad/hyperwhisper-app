import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { bearer, withinMinute, limited, tooLarge } from "./fixtures.mjs";

const error = (error, code) => ({
  error,
  code,
  docs: "https://hyperwhisper.com/docs/cloud-errors#" + code,
});
const invalid = (message, code, reason = "bad_request") => ({
  valid: false,
  reason,
  ...error(message, code),
});
const badJson = ["Invalid request body", "invalid_json"];
const missing = ["License key is required", "license_key_required"];
const notFound = ["License key not found", "license_key_not_found"];
const revoked = ["License is revoked", "license_not_active"];

export default async function licenses({
  user,
  foreign,
  admin,
  vars,
  sql,
  request,
}) {
  await sql(
    "update account_keys set status='revoked' where id=?",
    foreign.keyId,
  );
  const devices = () =>
    sql(
      "select license_key_id,device_id,device_name from device_validations order by device_id",
    );
  const internal = { "x-internal-secret": vars.HYPERWHISPER_INTERNAL_SECRET };
  for (const [alias, owner] of [
    ["license", user],
    ["account", admin],
  ]) {
    const path = "/api/" + alias + "/";
    const key = { license_key: " " + owner.key + " " };
    const credit_pool_id = createHmac("sha256", vars.CREDIT_POOL_ID_SECRET)
      .update("credit-pool:v1:" + owner.id)
      .digest("hex");
    const balance = {
      credits: owner.credits,
      stripe_customer_id: null,
      credit_pool_id,
    };
    const valid = { valid: true };
    const validate = (body, headers) =>
      request(path + "validate", body, headers);
    const credits = path + "credits";
    const before = await devices();
    for (const action of ["validate", "activate", "deactivate", "credits"]) {
      const send = (body) =>
        request(path + action, body, action === "credits" ? internal : {});
      (await send("x".repeat(16385))).check(413, tooLarge);
      for (const [body, problem] of [
        ["{", badJson],
        [{}, missing],
        [{ license_key: 3 }, missing],
        [{ license_key: " " }, missing],
      ]) {
        const [message, code] = problem;
        const expected =
          action === "deactivate"
            ? { success: false, ...error(message, code) }
            : action === "credits"
              ? error(
                  problem === missing ? "license_key is required" : message,
                  code,
                )
              : invalid(message, code);
        (await send(body)).check(400, expected);
      }
      for (const [license_key, problem] of [
        [foreign.key, revoked],
        ["unknown", notFound],
        ["bad\0key", null],
      ]) {
        const response = await send({
          license_key,
          device_id: "refused",
          amount: 1,
        });
        if (action === "deactivate")
          response.check(200, {
            success: true,
            message: "License deactivated successfully",
          });
        else if (action === "credits")
          response.check(400, error(...(problem ?? notFound)));
        else
          response.check(
            400,
            problem
              ? invalid(...problem, "not_entitled")
              : invalid("Invalid license key", "invalid_license_key"),
          );
      }
    }
    const device = { ...key, device_id: alias, device_name: "Desktop" };
    const active = await request(path + "activate", device);
    const activation_id = active.data.activation_id;
    assert.match(
      activation_id,
      /^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/,
    );
    active.check(200, { ...valid, activation_id });
    (
      await validate({ ...device, probe_only: true, include_credits: true })
    ).check(200, valid);
    (
      await validate({ ...device, device_id: "x\0y", include_credits: "true" })
    ).check(200, valid);
    (await validate({ ...device, device_id: 42 })).check(200, valid);
    (await validate({ license_key: foreign.key, probe_only: true })).check(
      400,
      invalid(...revoked, "not_entitled"),
    );
    assert.deepEqual(await devices(), before);
    (await validate({ ...device, include_credits: true }, internal)).check(
      200,
      { ...valid, ...balance },
    );
    const rows = (name) => [
      { license_key_id: owner.keyId, device_id: alias, device_name: name },
      ...before,
    ];
    assert.deepEqual(await devices(), rows("Desktop"));
    (await validate({ ...device, device_name: "  New\0Name  " })).check(
      200,
      valid,
    );
    (await request(path + "deactivate", { ...device, activation_id })).check(
      200,
      { success: true, message: "License deactivated successfully" },
    );
    assert.deepEqual(await devices(), rows("New Name"));
    (await validate(key)).check(200, valid);
    (await request(credits + "?license_key=" + owner.key)).check(200, balance);
    (
      await request(
        credits + "?license_key=unknown",
        undefined,
        bearer(owner.key),
      )
    ).check(200, balance);
    (await request(credits, undefined, bearer(owner.key))).check(200, balance);
    (
      await request(
        credits + "?license_key=" + owner.key,
        undefined,
        bearer("unknown"),
      )
    ).check(400, error(...notFound));
    (
      await request(credits + "?license_key=" + owner.key, undefined, {
        authorization: "Basic ignored",
      })
    ).check(200, balance);
    (await request(credits)).check(
      400,
      error("license_key is required", "license_key_required"),
    );
    for (const [k, problem] of [
      [foreign.key, revoked],
      ["unknown", notFound],
      ["a\0b", notFound],
    ])
      (await request(credits + "?license_key=" + encodeURIComponent(k))).check(
        400,
        error(...problem),
      );
    // Refused whatever the body holds; the balances below prove no charge.
    for (const headers of [{}, { "x-internal-secret": "wrong" }])
      for (const body of [{ ...key, amount: 1 }, "{", "x".repeat(16385)])
        (await request(credits, body, headers)).check(
          401,
          error("Only HyperWhisper Cloud can charge credits", "cloud_only"),
        );
    const deduct = (amount) => request(credits, { ...key, amount }, internal);
    for (const [amount, message] of [
      [0, "be a finite positive number"],
      [-1, "be a finite positive number"],
      ["1", "be a finite positive number"],
      [1.001, "have at most 2 decimal places"],
      [1000001, "be 1000000 or less"],
    ])
      (await deduct(amount)).check(
        400,
        error("amount must " + message, "invalid_amount"),
      );
    const spent = (res, amount, left) =>
      res.check(200, {
        credits_deducted: amount,
        credits_remaining: left,
        credit_pool_id,
      });
    spent(await deduct(1.25), 1.25, owner.credits - 1.25);
    const parallel = await Promise.all([deduct(2), deduct(2), deduct(2)]);
    parallel
      .sort((a, b) => b.data.credits_remaining - a.data.credits_remaining)
      .forEach((r, i) => spent(r, 2, owner.credits - 3.25 - 2 * i));
    const ledger = async (left, status) =>
      assert.deepEqual(
        await sql(
          `select balance,remaining_amount,status from credit_grants join credit_balances using(user_id) where user_id=?`,
          owner.id,
        ),
        [{ balance: left * 100, remaining_amount: left * 100, status }],
      );
    await ledger(owner.credits - 7.25, "active");
    spent(await deduct(owner.credits - 7.25), owner.credits - 7.25, 0);
    spent(await deduct(1), 1, 0);
    await ledger(0, "spent");
    (await request(credits, undefined, bearer(owner.key))).check(200, {
      ...balance,
      credits: 0,
    });
  }

  // The aliases share counters. Requests rejected during parsing still count.
  const retry = { "retry-after": "60" };
  const denied = invalid(limited.error, limited.code, "lookup_failed");
  await withinMinute(async (ip) => {
    for (let i = 0; i < 30; i++)
      (await request("/api/license/validate", {}, ip)).check(
        400,
        invalid(...missing),
      );
    for (const route of [
      "account/activate",
      "license/validate",
      "account/validate",
    ]) {
      (
        await request(
          "/api/" + route,
          {},
          { ...ip, "x-internal-secret": "wrong" },
        )
      ).check(429, denied, retry);
    }
    (
      await request(
        "/api/account/validate",
        { license_key: user.key },
        { ...ip, ...internal },
      )
    ).check(200, { valid: true });
  });
  async function burst(n, send, expected) {
    for (let i = 0; i < n; i += 20) {
      const responses = await Promise.all(Array.from({ length: 20 }, send));
      for (const res of responses) res.check(400, expected);
    }
  }
  await withinMinute(async (ip) => {
    const headers = { ...ip, ...internal };
    await burst(
      1200,
      () => request("/api/license/validate", {}, headers),
      invalid(...missing),
    );
    (await request("/api/account/validate", {}, headers)).check(
      429,
      denied,
      retry,
    );
  });
  await withinMinute(async (ip) => {
    await burst(
      300,
      () => request("/api/license/credits", undefined, ip),
      error("license_key is required", "license_key_required"),
    );
    for (const alias of ["account", "license"])
      (await request("/api/" + alias + "/credits", undefined, ip)).check(
        429,
        limited,
        retry,
      );
  });
}
