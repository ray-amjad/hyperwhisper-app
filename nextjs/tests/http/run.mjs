import assert from "node:assert/strict";
import { parseArgs } from "node:util";
import { withWorker } from "./worker.mjs";
import { http, mailbox, seed } from "./fixtures.mjs";
import { fakeServices } from "./outbound.mjs";

const { values } = parseArgs({
  options: {
    legacy: { type: "boolean" },
    "app-dir": { type: "string", default: "." },
    port: { type: "string", default: "8787" },
  },
});
const port = Number(values.port);
assert(Number.isInteger(port) && port > 0 && port < 65536);
const stripe = fakeServices();
await withWorker(values["app-dir"], port, stripe.outbound, async (ctx) => {
  const request = http(ctx.origin);
  for (const name of [
    "checkout",
    "webhooks",
    "account-links",
    "licenses",
    "internal",
    "signin",
    "procedures",
  ]) {
    const { default: test } = await import("./" + name + ".mjs");
    stripe.calls.length = 0;
    const people = await seed(ctx);
    console.log("Running", name);
    await test({
      legacy: values.legacy,
      ...ctx,
      ...people,
      request,
      stripe,
      mail: mailbox(),
    });
    stripe.check();
    console.log("PASS", name);
  }
});
