import assert from "node:assert/strict";
import test from "node:test";

import { createDownloadRecorder } from "../server/api/routers/download-appcast";
import { loadDbLayer } from "./credit-ledger-harness";

test("each download address gets one welcome, even on concurrent submissions", async () => {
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
  const input = { email: "visitor@example.test", headers: new Headers() };
  const results = await Promise.all([record(input), record(input)]);
  results.push(await record(input));

  for (const result of results) {
    assert.equal(result.downloadUrl, "https://example.test/api/download");
  }
  await record({ ...input, email: "another@example.test" });
  assert.deepEqual(sent, [input.email, "another@example.test"]);
});
