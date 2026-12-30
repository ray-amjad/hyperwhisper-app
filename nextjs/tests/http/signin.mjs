import assert from "node:assert/strict";
import { client, cookieFor, iso, privateCache } from "./fixtures.mjs";

const dashboard = "/en/user/dashboard";
const signIn = "/en/user/sign-in";
const callbackURL = "/en/user/devices";
const errorCallbackURL = signIn + "?returnTo=%2Fen%2Fuser%2Fdevices";
const clear = ["session_token", "session_data", "dont_remember"].map(
  (k) => "better-auth." + k + "=",
);
const locale = "NEXT_LOCALE=en; Path=/; SameSite=lax";

export default async function signin({
  origin,
  request,
  mail,
  sql,
  vars,
  admin,
}) {
  const email = "signin@example.test";
  const send = (headers = { origin }) =>
    request(
      "/api/auth/sign-in/magic-link",
      { email, callbackURL, errorCallbackURL },
      headers,
    );
  const verification = () => sql("select * from verification");
  const sessions = () =>
    sql(
      "select * from session where user_id in (select id from user where email=?)",
      email,
    );
  (await send({ origin: "https://other.example.test", cookie: "a=b" })).check(
    403,
    { message: "Invalid origin", code: "INVALID_ORIGIN" },
  );
  assert.deepEqual(await verification(), []);
  const link = async () => {
    (await send()).check(200, { status: true });
    const { text, html } = await mail();
    const [url] = text.match(/https?:\/\/[^\s]+/);
    const token = new URL(url).searchParams.get("token");
    assert.match(token, /^[a-zA-Z0-9]{32}$/);
    assert.equal(
      url,
      origin +
        "/api/auth/magic-link/verify?" +
        new URLSearchParams({ token, callbackURL, errorCallbackURL }),
    );
    assert(
      text.includes(
        "Sign in to HyperWhisper\n\nOpen this link to sign in to your account. It works once and expires in 10 minutes.",
      ),
    );
    assert(
      html.includes('href="' + url + '"') &&
        html.includes("The link works once and expires in 10 minutes."),
    );
    for (const body of [html, text])
      assert(body.includes("nobody can sign in without the link above."));
    const rows = await verification();
    assert.equal(rows.length, 1);
    const [row] = rows;
    assert.equal(row.identifier, "magic-link:" + token);
    assert.deepEqual(JSON.parse(row.value), { type: "magic-link", email });
    assert(Math.abs(row.expires_at - row.created_at - 600000) < 1000);
    return url;
  };
  const failed = async (url) =>
    (await request(url)).check(302, "", {
      "content-type": "application/json",
      location: origin + errorCallbackURL + "&error=INVALID_TOKEN",
    });
  const url = await link();
  assert.deepEqual(await sessions(), []);
  const ip = client();
  const response = await request(url, undefined, ip);
  const rows = await sessions();
  assert.equal(rows.length, 1);
  const [s] = rows;
  assert.equal(s.sign_in_method, "email");
  assert.equal(s.sign_in_license_id, null);
  assert.equal(s.ip_address, ip["cf-connecting-ip"]);
  assert.equal(s.user_agent, "worker-contract");
  assert(Math.abs(s.expires_at - s.created_at - 7776000000) < 1000);
  const cookie = cookieFor(s.token, vars);
  response.check(302, "", {
    location: origin + callbackURL,
    "content-type": "application/json",
    cookies: [cookie + "; Max-Age=7776000; Path=/; HttpOnly; SameSite=Lax"],
  });
  assert.deepEqual(await verification(), []);
  await failed(url);
  const expired = await link();
  await sql("update verification set expires_at=1");
  await failed(expired);
  assert.deepEqual(await verification(), []);
  assert.deepEqual(await sessions(), rows);
  const [u] = await sql("select * from user where id=?", s.user_id);
  assert.equal(u.email_verified, 1);
  assert.equal(u.role, "user");
  const session = () => request("/api/auth/get-session", undefined, { cookie });
  (await session()).check(
    200,
    {
      needsRefresh: false,
      session: {
        id: s.id,
        token: s.token,
        expiresAt: iso(s.expires_at),
        createdAt: iso(s.created_at),
        updatedAt: iso(s.updated_at),
        userId: u.id,
        ipAddress: s.ip_address,
        userAgent: "worker-contract",
        signInMethod: "email",
        signInLicenseId: null,
      },
      user: {
        id: u.id,
        name: "",
        email,
        emailVerified: true,
        role: "user",
        image: null,
        createdAt: iso(u.created_at),
        updatedAt: iso(u.updated_at),
      },
    },
    { "cache-control": "no-store" },
  );

  // The parity recorder covers rendered HTML. Check the portal's routing decisions here.
  const page = async (path, auth, status, location) => {
    const res = await request(path, undefined, { cookie: auth });
    assert.equal(res.status, status, path);
    assert.equal(res.headers.get("location"), location, path);
    assert.equal(res.headers.get("cache-control"), privateCache);
    assert.equal(res.headers.get("content-type"), "text/html; charset=utf-8");
    assert.match(res.data, /^<!DOCTYPE html>/i);
    return res;
  };
  for (const [returnTo, location] of [
    [callbackURL, callbackURL],
    ["https://other.example.test/", dashboard],
    ["//other.example.test", dashboard],
    [signIn, dashboard],
  ])
    await page(
      signIn + "?" + new URLSearchParams({ returnTo }),
      cookie,
      307,
      location,
    );
  await page("/en/user/customers", cookie, 307, dashboard);
  const customers = await page("/en/user/customers", admin.cookie, 200, null);
  assert.match(customers.data, /Customer Management/);

  (await request("/en/user/auth/sign-out", {}, { cookie, origin })).check(
    307,
    "",
    {
      location: origin + signIn,
      cookies: [
        ...clear.map((c) => c + "; Path=/; Max-Age=0; HttpOnly; SameSite=lax"),
        locale,
      ],
    },
  );
  assert.deepEqual(await sessions(), []);
  (await session()).check(200, null, {
    "cache-control": "no-store",
    cookies: clear.map(
      (c) => c + "; Max-Age=0; Path=/; HttpOnly; SameSite=Lax",
    ),
  });
}
