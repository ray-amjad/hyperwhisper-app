import assert from "node:assert/strict";
import test from "node:test";

import { createDownloadRecorder } from "../server/api/routers/download-appcast";

import { db, loadDbLayer } from "./credit-ledger-harness";

async function welcomeRecorder() {
  const { upsertEmail } = await loadDbLayer();
  const sent: string[] = [];
  const record = createDownloadRecorder({
    clientIP: () => "203.0.113.7",
    limit: async () => ({ limited: false }),
    getDisposableDomains: async () => new Set<string>(),
    upsertEmail,
    sendWelcomeEmail: async ({ customerEmail }) => {
      sent.push(customerEmail);

      return { success: true };
    },
    latestDownloadUrl: async () => null,
    origin: "https://example.test",
    supportEmail: "support@example.test",
  });

  return { record, sent };
}

void test("each download address gets one welcome, even on concurrent submissions", async () => {
  const { record, sent } = await welcomeRecorder();
  const input = { email: "visitor@example.test", headers: new Headers() };
  const results = await Promise.all([record(input), record(input)]);

  results.push(await record(input));

  for (const result of results) {
    assert.equal(result.downloadUrl, "https://example.test/api/download");
  }
  await record({ ...input, email: "another@example.test" });
  assert.deepEqual(sent, [input.email, "another@example.test"]);
});

void test("domain case does not repeat a welcome or change the submitted spelling", async () => {
  const { record, sent } = await welcomeRecorder();
  const submit = (email: string) => record({ email, headers: new Headers() });
  const variants = ["reader@EXAMPLE.test", "reader@example.test"];

  await Promise.all(variants.map(submit));
  assert.equal(sent.length, 1);
  assert.ok(variants.includes(sent[0]));

  await submit("reader@Example.test");
  await submit("Reader@example.test");
  assert.deepEqual(sent.slice(1), ["Reader@example.test"]);
  const rows = await db.query.emails.findMany();

  for (const address of variants) {
    assert.ok(rows.some((row) => row.email === address));
  }
});
