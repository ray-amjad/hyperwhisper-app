/**
 * Prints the program that copies PlanetScale to D1, or compares the two:
 *
 *   tsx scripts/d1-copy/build.ts <empty|copy|compare> <config.json> [table ...]
 *
 * The output runs in the tool gateway (`program.js`). The config file names the
 * two gateway accounts, the source `{ organization, database, branch }` and the
 * target D1 id; it stays out of this public repo. The tables, their order
 * (parents first) and every conversion come from `tables.ts`.
 */
import { readFileSync } from "node:fs";

import { tables } from "./tables";

export function build(action: string, config: object, only: string[]): string {
  if (!["empty", "copy", "compare"].includes(action)) {
    throw new Error("Usage: build.ts <empty|copy|compare> <config.json> [table ...]");
  }
  const chosen = tables().filter((t) => !only.length || only.includes(t.name));

  if (only.length && chosen.length !== only.length) throw new Error("Unknown table");
  const program = readFileSync(new URL("./program.js", import.meta.url), "utf8");

  return `const CONFIG = ${JSON.stringify({ ...config, action, tables: chosen })};\n${program}`;
}

if (process.argv[1]?.endsWith("build.ts")) {
  const [action, file, ...only] = process.argv.slice(2);

  process.stdout.write(build(action, JSON.parse(readFileSync(file, "utf8")), only));
}
