/**
 * The latency table on D1: the two queries of `src/server/http/api/internal/latency` and
 * `src/content/latency.ts` that the query builder cannot share.
 */
import { sql } from "drizzle-orm";

import { runBatch } from "./client";

import type { AggregateRow } from "@/src/content/latency";
import type { sttLatencySamples } from "@/src/db/schema";

/**
 * Insert one report's rows. They go in as one JSON parameter: 20 samples of 11
 * columns are past the 100 bound parameters D1 allows in a statement.
 */
export async function insertLatencySamples(
  samples: Array<typeof sttLatencySamples.$inferInsert & { createdAt: Date }>,
): Promise<void> {
  const rows = samples.map((s) => [
    crypto.randomUUID(),
    s.provider,
    s.model ?? null,
    s.flyRegion,
    s.audioSeconds ?? null,
    s.durationBucket,
    s.latencyMs,
    s.ok ? 1 : 0,
    s.failureKind ?? null,
    s.attempt,
    s.createdAt.getTime(),
  ]);

  await runBatch([
    sql`INSERT INTO stt_latency_samples (id, provider, model, fly_region,
        audio_seconds, duration_bucket, latency_ms, ok, failure_kind, attempt,
        created_at)
      SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3, value ->> 4,
        value ->> 5, value ->> 6, value ->> 7, value ->> 8, value ->> 9,
        value ->> 10
      FROM json_each(${JSON.stringify(rows)})`,
  ]);
}

/** `percentile_cont(q)` over a ranked cell: linear between the two neighbours. */
function percentile(q: number) {
  const position = sql`(1 + (cell_size - 1) * ${q})`;
  const below = sql`cast(${position} as integer)`;

  return sql`sum(CASE
    WHEN place = ${below} THEN latency_ms * (1 - (${position} - ${below}))
    WHEN place = ${below} + 1 THEN latency_ms * (${position} - ${below})
    ELSE 0 END)`;
}

/**
 * The twin of the GROUPING SETS query in `src/content/latency.ts`. SQLite has
 * neither grouping sets nor percentiles, so each attempt is written twice (once
 * for its vendor's row, once for its model's) and ranked within its cell. A
 * provider missing from `vendors` is its own vendor.
 */
export async function aggregateLatency(input: {
  bucket: string;
  since: Date;
  recentSince: Date;
  vendors: Record<string, string>;
  retired: string[];
}): Promise<AggregateRow[]> {
  const [rows] = await runBatch([
    sql`WITH attempt AS MATERIALIZED (
        SELECT coalesce(v.value, s.provider) AS vendor, s.provider, s.model,
          s.fly_region AS region, s.latency_ms, s.ok, s.created_at
        FROM stt_latency_samples s
        LEFT JOIN json_each(${JSON.stringify(input.vendors)}) v
          ON v.key = s.provider
        WHERE s.duration_bucket = ${input.bucket}
          AND s.created_at >= ${input.since.getTime()}
          AND s.provider NOT IN
            (SELECT value FROM json_each(${JSON.stringify(input.retired)}))
      ), cell AS (
        SELECT vendor, NULL AS provider, NULL AS model, region, latency_ms, ok,
          created_at FROM attempt
        UNION ALL
        SELECT vendor, provider, model, region, latency_ms, ok, created_at
          FROM attempt
      ), ranked AS (
        SELECT *,
          row_number() OVER (PARTITION BY vendor, provider, model, region
            ORDER BY latency_ms) AS place,
          count(*) OVER (PARTITION BY vendor, provider, model, region)
            AS cell_size
        FROM cell
      )
      SELECT vendor, provider, model, region, count(*) AS samples,
        ${percentile(0.5)} AS p50, ${percentile(0.95)} AS p95,
        ${percentile(0.99)} AS p99, avg(1.0 - ok) AS error_rate,
        max(created_at) >= ${input.recentSince.getTime()} AS recent
      FROM ranked GROUP BY vendor, provider, model, region`,
  ]);

  return rows.map((row) => ({
    vendor: String(row.vendor),
    provider: row.provider === null ? null : String(row.provider),
    model: row.model === null ? null : String(row.model),
    region: String(row.region),
    samples: String(row.samples),
    p50: String(row.p50),
    p95: String(row.p95),
    p99: String(row.p99),
    errorRate: String(row.error_rate),
    recent: Boolean(row.recent),
  }));
}
