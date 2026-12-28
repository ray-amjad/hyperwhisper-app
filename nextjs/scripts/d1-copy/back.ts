/**
 * The way back after the site has already written to D1: put D1's rows into
 * Postgres, whole, in ONE transaction. Postgres either becomes what D1 holds or
 * stays exactly as it was.
 *
 *   tsx scripts/d1-copy/back.ts --yes-replace-postgres
 *
 * Needs PLANETSCALE_DATABASE_URL, CLOUDFLARE_API_TOKEN (D1: Read),
 * CLOUDFLARE_ACCOUNT_ID and D1_DATABASE_ID. Pause the site's writes first
 * (`docs/d1-cutover.md`). It prints row counts, never a row.
 */
import { tables } from "./tables";

/** Runs one read on D1 and returns its rows. */
export type ReadD1 = (
  sql: string,
  params: string[],
) => Promise<Array<{ r: string }>>;

/** One Postgres connection (a transaction needs the same one throughout). */
export type QueryPg = (
  sql: string,
  params?: unknown[],
) => Promise<{ rows: unknown[] }>;

const list = (names: string[]) => names.map((name) => `"${name}"`).join(", ");

export async function copyBack(
  readD1: ReadD1,
  pg: QueryPg,
): Promise<Record<string, number>> {
  const copied: Record<string, number> = {};
  const all = tables();

  await pg("BEGIN");
  try {
    await pg(`TRUNCATE ${list(all.map((table) => table.name))}`);
    for (const table of all) {
      const names = table.columns.map((column) => column.name);
      const at = names.indexOf(table.key);
      const values = table.columns
        .map((column, i) => column.back(`(value ->> ${i})`))
        .join(", ");
      let after = "";
      let size = table.page;

      copied[table.name] = 0;
      while (size === table.page) {
        const page = await readD1(
          `SELECT json_array(${list(names)}) AS r FROM "${table.name}"
            WHERE "${table.key}" > ? ORDER BY "${table.key}" LIMIT ${table.page}`,
          [after],
        );
        const rows = page.map((row) => JSON.parse(row.r) as unknown[]);

        size = rows.length;
        if (size === 0) break;
        after = String(rows[size - 1][at]);
        await pg(
          `INSERT INTO "${table.name}" (${list(names)})
            SELECT ${values} FROM json_array_elements($1::json)`,
          [JSON.stringify(rows)],
        );
        copied[table.name] += size;
      }
    }
    await pg("COMMIT");
  } catch (error) {
    await pg("ROLLBACK");
    throw error;
  }

  return copied;
}

async function main(): Promise<void> {
  if (!process.argv.includes("--yes-replace-postgres")) {
    throw new Error("Refusing to run without --yes-replace-postgres");
  }
  const need = (name: string): string => {
    const value = process.env[name];

    if (!value) throw new Error(`${name} is not set`);

    return value;
  };
  const url = `https://api.cloudflare.com/client/v4/accounts/${need(
    "CLOUDFLARE_ACCOUNT_ID",
  )}/d1/database/${need("D1_DATABASE_ID")}/query`;
  const token = need("CLOUDFLARE_API_TOKEN");
  const { Client } = await import("pg");
  const client = new Client({
    connectionString: need("PLANETSCALE_DATABASE_URL"),
  });

  await client.connect();
  try {
    const copied = await copyBack(
      async (sql, params) => {
        const response = await fetch(url, {
          method: "POST",
          headers: {
            authorization: `Bearer ${token}`,
            "content-type": "application/json",
          },
          body: JSON.stringify({ sql, params }),
        });
        const body = (await response.json()) as {
          success: boolean;
          result: Array<{ results: Array<{ r: string }> }>;
        };

        if (!body.success) throw new Error(`D1 answered ${response.status}`);

        return body.result[0].results;
      },
      (sql, params) => client.query(sql, params),
    );

    console.log(JSON.stringify(copied, null, 2));
  } finally {
    await client.end();
  }
}

if (process.argv[1]?.endsWith("back.ts")) {
  main().catch((error: unknown) => {
    // A pg error can quote a row in `detail`; its message and code do not.
    const { message, code } = error as { message?: string; code?: string };

    console.error("Copy back failed; Postgres is unchanged.", { message, code });
    process.exitCode = 1;
  });
}
