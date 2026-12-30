import assert from "node:assert/strict";
import test from "node:test";
import { formatDate, formatDateTime, formatLongUTCDate } from "../lib/format-date";

test("portal and article dates stay on the UTC day across browser time zones", () => {
  const saved = process.env.TZ;
  try {
    const date = "2026-03-01T00:05:00Z";
    for (const zone of ["America/Los_Angeles", "Pacific/Auckland"]) {
      process.env.TZ = zone;
      assert.equal(formatDate(date), "Mar 1, 2026");
      assert.equal(formatDateTime(date), "Mar 1, 2026, 12:05 AM");
      assert.equal(formatLongUTCDate(date), "March 1, 2026");
    }
  } finally {
    if (saved === undefined) delete process.env.TZ;
    else process.env.TZ = saved;
  }
});
