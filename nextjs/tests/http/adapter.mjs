import assert from "node:assert/strict";
import { privateCache } from "./fixtures.mjs";

// The only transport-specific part of the portal tests. Dates cross this
// boundary as ISO strings, including dates with superjson annotations.
const mutations = new Set([
  "download.recordDownload",
  "customer.stripePortalUrl",
  "customer.issueAccountKey",
  "customer.rotateAccountKey",
  "customer.deleteAccountKey",
  "admin.customers.grant",
  "admin.customers.updateEmail",
  "admin.customers.addCredits",
  "admin.customers.refund",
]);

export function adapter(request) {
  return async function call(name, input, cookie) {
    const screen = name.startsWith("download.");
    const path = screen ? "/api/app/" + name.replace(".", "/") : "/api/trpc/" + name;
    const portArg = process.argv.find(arg => arg.startsWith("--port="));
    const portIndex = process.argv.indexOf("--port");
    const origin = "http://localhost:" + (portArg?.slice(7) ?? (portIndex === -1 ? "8787" : process.argv[portIndex + 1]));
    const payload = { json: input ?? null };
    const post = mutations.has(name);
    const query =
      !post && input !== undefined
        ? "?input=" + encodeURIComponent(JSON.stringify(payload))
        : "";
    const response = await request(
      path + query,
      post ? payload : undefined,
      { ...(cookie ? { cookie } : {}), ...(screen && post ? {origin} : {}) },
    );
    const { status, data } = response;
    assert.equal(
      response.headers.get("content-type"),
      "application/json",
      name,
    );
    assert.equal(
      response.headers.get("cache-control"),
      status === 404 || status === 500 ? privateCache : null,
      name,
    );
    assert.deepEqual(response.cookies, [], name);
    if (screen) {
      return data.error
        ? { ok:false, status, code:data.error.code, message:data.error.message }
        : { ok:true, status, data:data.json };
    }
    if (data.error) {
      const error = data.error.json;
      assert.equal(error.data.httpStatus, status, name);
      assert.equal(error.data.path, name);
      return {
        ok: false,
        status,
        code: error.data.code,
        message: error.message,
      };
    }
    return { ok: true, status, data: data.result.data.json };
  };
}
