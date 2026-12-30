#!/usr/bin/env node
// @ts-check
/**
 * Compares two recordings (scripts/site-parity/record.mjs).
 *   node scripts/site-parity/diff.mjs before.json after.json [--full] [--live] [--only TEXT]
 * Exits 1 on any difference that is not in the short IGNORED list below.
 */
import { readFileSync } from "node:fs";

const [beforePath, afterPath, ...flags] = process.argv.slice(2);
// --live: one side is the real site, whose own origin is the canonical one.
const live = flags.includes("--live");
const full = flags.includes("--full");
const only = flags.includes("--only") ? flags[flags.indexOf("--only") + 1] : "";
/** @type {(p: string) => Record<string, any>} */
const load = (p) => JSON.parse(live ? readFileSync(p, "utf8").replaceAll("https://www.hyperwhisper.com", "ORIGIN") : readFileSync(p, "utf8"));
const before = load(beforePath), after = load(afterPath);

/** Random or clock values, and headers only Next's own router read. */
const mask = (/** @type {string} */ text) => text
  .replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/g, "UUID")
  .replace(/\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z/g, "TIME")
  .replace(/(session_token=)[^;\n]+/g, "$1X").replace(/(session_data=)[^;\n]+/g, "$1X").replace(/Expires=[^;\n]+/gi, "Expires=X");
/** @type {(name: string, value: unknown) => unknown} */
const norm = (name, value) => {
  if (value === undefined) return undefined;
  if (name === "vary") return String(value).split(",").map((v) => v.trim().toLowerCase()).filter((v) => !/^(rsc|next-router-)/.test(v)).sort().join(", ") || undefined;
  if (name === "content-type") return String(value).toLowerCase().replace(/;\s*/, "; ");
  // A cached page's remaining seconds.
  if (name === "cache-control" && /stale-while-revalidate/.test(String(value))) return String(value).replace(/=\d+/g, "=N");
  if (name === "link") return String(value).split(/,\s*(?=<)/).filter((v) => !/rel="?preload/.test(v)).join(", ") || undefined;
  return JSON.parse(mask(JSON.stringify(value)));
};
/** @type {Map<string, { count: number, samples: string[] }>} */
const groups = new Map();
/** @type {(kind: string, key: string, a: unknown, b: unknown) => void} */
const report = (kind, key, a, b) => {
  const g = groups.get(kind) ?? { count: 0, samples: [] };
  g.count++;
  if (full || g.samples.length < 5) g.samples.push(`${key}\n      - ${short(a)}\n      + ${short(b)}`);
  groups.set(kind, g);
};
const short = (/** @type {unknown} */ v) => { const s = typeof v === "string" ? v : JSON.stringify(v) ?? "(none)"; return s.length > 300 ? `${s.slice(0, 300)}…` : s; };
/** @type {(a: string, b: string) => [string, string]} First point where two long strings part. */
const around = (a, b) => { let i = 0; while (i < a.length && a[i] === b[i]) i++; return [`@${i} …${a.slice(Math.max(0, i - 60), i + 160)}`, `@${i} …${b.slice(Math.max(0, i - 60), i + 160)}`]; };

let same = 0;
const keys = Object.keys(before).filter((k) => !only || k.includes(only));
for (const key of keys) {
  const a = before[key], b = after[key];
  if (!b) { report("missing after", key, a.status, undefined); continue; }
  let ok = true;
  const fail = (/** @type {string} */ kind, /** @type {unknown} */ x, /** @type {unknown} */ y) => { ok = false; report(kind, key, x, y); };
  for (const name of new Set([...Object.keys(a), ...Object.keys(b)])) {
    if (name === "html") continue;
    const x = norm(name, a[name]), y = norm(name, b[name]);
    if (JSON.stringify(x) !== JSON.stringify(y)) fail(name, ...(name === "body" && typeof x === "string" && typeof y === "string" ? around(x, y) : /** @type {[unknown, unknown]} */ ([x, y])));
  }
  if (a.html && b.html) for (const part of ["title", "lang", "dir", "metas", "links", "jsonLd", "text", "flow", "classes"]) {
    const x = norm(part, a.html[part]), y = norm(part, b.html[part]);
    if (JSON.stringify(x) === JSON.stringify(y)) continue;
    if (Array.isArray(x) && Array.isArray(y) && part !== "jsonLd") {
      const left = [...x], right = []; for (const item of y) { const i = left.indexOf(item); if (i < 0) right.push(item); else left.splice(i, 1); }
      fail(`html ${part}${left.length || right.length ? "" : " order"}`, left.slice(0, 8), right.slice(0, 8));
    } else fail(`html ${part}`, ...(typeof x === "string" && typeof y === "string" ? around(x, y) : /** @type {[unknown, unknown]} */ ([x, y])));
  } else if (a.html || b.html) fail("html or not", Boolean(a.html), Boolean(b.html));
  if (ok) same++;
}
for (const [kind, g] of [...groups].sort((x, y) => y[1].count - x[1].count)) console.log(`\n## ${kind}: ${g.count}\n    ${g.samples.join("\n    ")}`);
console.log(`\n${same} of ${keys.length} the same`);
process.exit(same === keys.length ? 0 : 1);
