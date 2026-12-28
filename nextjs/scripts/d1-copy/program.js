/* global tools, CONFIG */
/**
 * Runs INSIDE the tool gateway (`build.ts` puts CONFIG in front of it), so no
 * customer row ever reaches the machine that starts it. It returns only counts,
 * timings and, for a mismatch, how many rows or column totals differ. Never a
 * value.
 *
 * The source is only read, through the gateway's read-only query tool. The
 * gateway runs a subset of JavaScript: arrow functions, no classes, no `new`.
 */
const quote = (text) => `'${String(text).replace(/'/g, "''")}'`;

const source = async (query, what) => {
  const result = await tools.planetscale.execute_read_query({
    accountId: CONFIG.sourceAccount,
    input: { ...CONFIG.source, use_replica: false, query },
  });
  const rows = result.structuredContent?.rows;

  // A SQL error arrives as text, not as a throw. Its text could quote a value.
  if (!rows) throw `source read failed: ${what}`;

  return rows;
};

const target = async (batch) => {
  const result = await tools.cloudflare.d1_query({
    accountId: CONFIG.targetAccount,
    input: { path: { database_id: CONFIG.target }, body: { batch } },
  });
  const body = result.structuredContent ?? JSON.parse(result.content[0].text);

  if (body.success !== true) throw "D1 refused a statement";

  return body.result;
};

/** One page of the source as arrays, in primary-key order (byte order). */
const readSource = async (table, after) => {
  const list = table.columns.map((c) => c.source).join(", ");
  const key = `${table.key}::text COLLATE "C"`;
  const [row] = await source(
    `SELECT coalesce(json_agg(r ORDER BY k), '[]')::text AS page FROM (
      SELECT json_build_array(${list}) AS r, ${key} AS k FROM "${table.name}"
      ${after === null ? "" : `WHERE ${key} > ${quote(after)}`}
      ORDER BY ${key} LIMIT ${table.page}) p`,
    table.name,
  );

  return JSON.parse(row.page);
};

const readTarget = async (table, after) => {
  const list = table.columns.map((c) => `"${c.name}"`).join(", ");
  const [result] = await target([
    {
      sql: `SELECT json_array(${list}) AS r FROM "${table.name}"
        ${after === null ? "" : `WHERE "${table.key}" > ?`}
        ORDER BY "${table.key}" LIMIT ${table.page}`,
      params: after === null ? [] : [after],
    },
  ]);

  return result.results.map((row) => JSON.parse(row.r));
};

const pages = async (read, table, visit) => {
  const at = table.columns.findIndex((c) => c.name === table.key);
  let after = null;
  let size = table.page;

  while (size === table.page) {
    const rows = await read(table, after);

    size = rows.length;
    if (size > 0) {
      await visit(rows);
      after = rows[size - 1][at];
    }
  }
};

const copy = async (table) => {
  const names = table.columns.map((c) => `"${c.name}"`).join(", ");
  const values = table.columns.map((_, i) => `value ->> ${i}`).join(", ");
  const sql = `INSERT INTO "${table.name}" (${names})
    SELECT ${values} FROM json_each(?)`;
  let copied = 0;

  await pages(readSource, table, async (rows) => {
    // D1 takes 2 MB in one parameter. A character is at most 3 bytes.
    const pieces = [[]];
    let size = 0;

    rows
      .map((row) => JSON.stringify(row))
      .forEach((text) => {
        if (size > 0 && size + text.length > 600000) {
          pieces.push([]);
          size = 0;
        }
        pieces[pieces.length - 1].push(text);
        size += text.length + 1;
      });
    for (const piece of pieces) {
      await target([{ sql, params: [`[${piece.join(",")}]`] }]);
    }
    copied += rows.length;
  });

  return { copied };
};

/**
 * Totals each database works out by itself, so a fault in the row reader below
 * cannot hide a fault in the copy: per column, how many values are set and the
 * sum of the numbers, or of the lengths of the texts.
 */
const totals = async (table) => {
  const parts = (side) =>
    table.columns
      .map((c) => {
        const value = side === "source" ? c.source : `"${c.name}"`;
        const measure = c.number ? value : `length(${value})`;

        return `count(${value}), coalesce(sum(${measure}), 0)`;
      })
      .join(", ");
  const [row] = await source(
    `SELECT json_build_array(count(*), ${parts("source")})::text AS t
      FROM "${table.name}"`,
    table.name,
  );
  const [result] = await target([
    {
      sql: `SELECT json_array(count(*), ${parts("target")}) AS t
        FROM "${table.name}"`,
      params: [],
    },
  ]);
  const left = JSON.parse(row.t).map(Number);
  const right = JSON.parse(result.results[0].t).map(Number);

  return left.filter((value, i) => value !== right[i]).length;
};

/** Every value of every row, both sides, plus the totals above. */
const compare = async (table) => {
  const at = table.columns.findIndex((c) => c.name === table.key);
  const read = async (reader) => {
    const rows = {};

    await pages(reader, table, async (page) => {
      page.forEach((row) => {
        rows[row[at]] = JSON.stringify(row);
      });
    });

    return rows;
  };
  const [left, right] = await Promise.all([read(readSource), read(readTarget)]);
  const keys = Object.keys(left);

  return {
    source: keys.length,
    target: Object.keys(right).length,
    missing: keys.filter((key) => right[key] === undefined).length,
    extra: Object.keys(right).filter((key) => left[key] === undefined).length,
    changed: keys.filter(
      (key) => right[key] !== undefined && right[key] !== left[key],
    ).length,
    differentTotals: await totals(table),
  };
};

const report = {};

if (CONFIG.action === "empty") {
  const names = CONFIG.tables.map((table) => table.name).reverse();

  await target(
    names.map((name) => ({ sql: `DELETE FROM "${name}"`, params: [] })),
  );
  report.emptied = names;
} else {
  for (const table of CONFIG.tables) {
    const started = Date.now();
    const result =
      CONFIG.action === "copy" ? await copy(table) : await compare(table);

    report[table.name] = { ...result, ms: Date.now() - started };
  }
}

return report;
