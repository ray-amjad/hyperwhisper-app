/**
 * Which database the site runs on. One switch, read once at module load:
 *
 *  - unset or "postgres": PlanetScale Postgres through Hyperdrive (today).
 *  - "postgres-readonly": the same database, but every write is refused. Only
 *    for the minutes of the final copy to D1, so nothing written to Postgres
 *    can be missed (`docs/d1-cutover.md`).
 *  - "d1": Cloudflare D1, through the `DB` binding.
 *  - "d1-readonly": D1 with every write refused, for the way back.
 *
 * The tables in `./schema` resolve to one dialect for the life of the process,
 * so the mode is read here and never again. An unknown value throws: guessing
 * would serve licence and credit answers from the wrong database.
 */
const MODES = ["postgres", "postgres-readonly", "d1", "d1-readonly"] as const;

export type DatabaseMode = (typeof MODES)[number];

export function parseDatabaseMode(value: string | undefined): DatabaseMode {
  const name = value?.trim() || "postgres";
  const mode = MODES.find((known) => known === name);

  if (!mode) throw new Error(`Unknown DATABASE_MODE "${name}"`);

  return mode;
}

const mode = parseDatabaseMode(process.env.DATABASE_MODE);

export const USE_D1 = mode === "d1" || mode === "d1-readonly";

/** Reads answer, writes throw {@link WRITES_PAUSED}. */
export const READ_ONLY = mode.endsWith("-readonly");

export const WRITES_PAUSED = "Database writes are paused";

/**
 * The table this process uses. The D1 definition is typed as its Postgres twin:
 * both read and write the same JavaScript values (Date, "12.50", boolean,
 * string[]), which `tests/d1-schema.test.ts` holds them to, so every query
 * built with the query builder is written once.
 */
export function pickTable<T>(postgres: T, d1: unknown): T {
  return USE_D1 ? (d1 as T) : postgres;
}
