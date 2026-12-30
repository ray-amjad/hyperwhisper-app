import assert from "node:assert/strict";
import { createHash, createHmac, randomUUID } from "node:crypto";
import { globSync, readFileSync } from "node:fs";
import { setTimeout as sleep } from "node:timers/promises";

export const hash = (value) => createHash("sha256").update(value).digest("hex");
export const keyPattern = /^HW(-[A-HJKMNP-Z2-9]{4}){4}$/;
export const created = 1790000000000;
export const iso = (ms) => new Date(ms).toISOString();
export const limited = {
  error: "Too many requests. Please try again later.",
  code: "rate_limited",
};
export const tooLarge = {
  error: "Payload too large",
  code: "payload_too_large",
};
export const bearer = (token) => ({ authorization: "Bearer " + token });
export function cookieFor(token, vars) {
  const sig = createHmac("sha256", vars.BETTER_AUTH_SECRET)
    .update(token)
    .digest("base64");
  return "better-auth.session_token=" + encodeURIComponent(token + "." + sig);
}

export async function seed({ sql, vars }) {
  for (const table of [
    "session",
    "account",
    "verification",
    "device_validations",
    "account_keys",
    "credit_grants",
    "credit_balances",
    "stripe_processed_events",
    "stripe_payment_reviews",
    "emails",
    "sent_emails",
    "stt_latency_samples",
    "user",
  ]) {
    await sql("delete from " + table);
  }
  const people = {};
  for (const [name, credits] of Object.entries({
    user: 10,
    admin: 20,
    foreign: 30,
  })) {
    const id = randomUUID(),
      keyId = randomUUID(),
      grant = randomUUID();
    const key = name.toUpperCase() + "-" + randomUUID(),
      token = randomUUID(),
      email = name + "@example.test";
    const role = name === "admin" ? "admin" : "user";
    await sql(
      "insert into user(id,name,email,email_verified,role) values(?,?,?,1,?)",
      id,
      name,
      email,
      role,
    );
    await sql(
      "insert into session(id,user_id,token,expires_at,sign_in_method) values(?,?,?,?,'email')",
      randomUUID(),
      id,
      token,
      Date.now() + 86400000,
    );
    await sql(
      "insert into account_keys(id,user_id,key,email,key_hash,key_hint,created_at) values(?,?,?,?,?,?,?)",
      keyId,
      id,
      key,
      email,
      hash(key),
      key.slice(0, 7),
      created,
    );
    await sql(
      "insert into credit_grants(id,user_id,source_type,source_id,original_amount,remaining_amount,created_at) values(?,?,'stripe_credit_pack',?,?,?,?)",
      grant,
      id,
      "cs_" + name,
      credits * 100,
      credits * 100,
      created,
    );
    await sql(
      "insert into credit_balances(id,user_id,balance) values(?,?,?)",
      randomUUID(),
      id,
      credits * 100,
    );
    people[name] = {
      id,
      name,
      email,
      role,
      keyId,
      key,
      mask: key.slice(0, 7) + "…",
      credits,
      grant,
      cookie: cookieFor(token, vars),
    };
  }
  return people;
}

let nextIp = 0;
export function client() {
  const i = ++nextIp;
  return { "cf-connecting-ip": `192.0.${i >> 8}.${i & 255}` };
}

export function http(origin) {
  return async function request(path, body, headers = {}) {
    const url = new URL(path, origin);
    assert.equal(url.origin, origin);
    const method = body === undefined ? "GET" : "POST";
    const res = await fetch(url, {
      method,
      redirect: "manual",
      signal: AbortSignal.timeout(20000),
      headers: {
        ...client(),
        "user-agent": "worker-contract",
        ...(method === "POST" ? { "content-type": "application/json" } : {}),
        ...headers,
      },
      body: typeof body === "string" ? body : JSON.stringify(body),
    });
    const raw = await res.text();
    const label = method + " " + url.pathname;
    const type = res.headers.get("content-type");
    const data =
      raw && type?.startsWith("application/json") ? JSON.parse(raw) : raw;
    const cookies = res.headers.getSetCookie();
    function check(status, expected, extra = {}) {
      assert.equal(res.status, status, label + " " + raw.slice(0, 350));
      assert.deepEqual(data, expected, label);
      const { cookies: expectedCookies = [], ...fields } = extra;
      assert.deepEqual(cookies, expectedCookies, label);
      for (const [key, value] of Object.entries({
        "content-type":
          typeof expected === "string" ? null : "application/json",
        "x-content-type-options": "nosniff",
        "x-frame-options": "DENY",
        "cache-control": status === 500 ? privateCache : null,
        location: null,
        "retry-after": null,
        ...fields,
      }))
        assert.equal(res.headers.get(key), value, label + " " + key);
    }
    return { check, data, cookies, status: res.status, headers: res.headers };
  };
}

// Read only new files. Miniflare mirrors them asynchronously and removes its
// own session directory when Wrangler shuts down.
export function mailbox() {
  const files = () => globSync(".wrangler/tmp/email/*/email-text/*.txt");
  const seen = new Set(files());
  return async function mail() {
    for (let i = 0; i < 100; i++) {
      const path = files().find((f) => !seen.has(f));
      if (path) {
        try {
          const html = readFileSync(
            path
              .replace("/email-text/", "/email-html/")
              .replace(/\.txt$/, ".html"),
            "utf8",
          );
          const text = readFileSync(path, "utf8");
          if (html && text) {
            seen.add(path);
            return { text, html };
          }
        } catch (e) {
          if (e.code !== "ENOENT") throw e;
        }
      }
      await sleep(50);
    }
    assert.fail("Expected mail from the local EMAIL binding");
  };
}
export const privateCache =
  "private, no-cache, no-store, max-age=0, must-revalidate";

// Miniflare resets counters at wall-clock minute boundaries. A burst that
// straddles a reset must be measured again, starting with an unused address.
export async function withinMinute(test) {
  const minute = () => Math.floor(Date.now() / 60000);
  const start = minute();
  try {
    await test(client());
  } catch (error) {
    if (minute() === start || error.actual !== 400 || error.expected !== 429)
      throw error;
    await test(client());
  }
}
