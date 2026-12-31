import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { setTimeout as delay } from "node:timers/promises";

import { sql } from "drizzle-orm";
import { drizzle } from "drizzle-orm/node-postgres";
import { migrate } from "drizzle-orm/node-postgres/migrator";
import { Pool } from "pg";

import { USE_D1 } from "../src/db/backend";
import * as schema from "../src/db/schema";

import { moduleMock, moduleUrl } from "./module-mock";

void test("validation during rotation cannot restore an old device", async (t) => {
  // PGlite has one session. Start a private Postgres on a Unix socket only.
  if (USE_D1) return t.skip("Postgres row locks only");
  const bin = spawnSync("pg_config", ["--bindir"], {
    encoding: "utf8",
  }).stdout?.trim();

  if (!bin || !existsSync(join(bin, "initdb")) || !process.getuid?.()) {
    return t.skip(
      "requires local PostgreSQL server tools and a non-root Unix user",
    );
  }

  const dir = mkdtempSync(join(tmpdir(), "rotation-"));
  const cluster = ["-D", dir];
  const initdb = join(bin, "initdb");
  const ctl = join(bin, "pg_ctl");
  const log = join(dir, "log");
  const options = "-F -c listen_addresses= -k .";
  const pool = new Pool({
    host: dir,
    user: "postgres",
    database: "postgres",
    max: 2,
  });

  t.after(async () => {
    await pool.end();
    if (existsSync(join(dir, "postmaster.pid"))) {
      execFileSync(ctl, [...cluster, "-m", "immediate", "stop"]);
    }
    rmSync(dir, { recursive: true, force: true });
  });
  execFileSync(initdb, [...cluster, "-U", "postgres", "-A", "trust", "-N"]);
  execFileSync(ctl, [...cluster, "-l", log, "-o", options, "start"]);

  const db = drizzle(pool, { schema });

  await migrate(db, {
    migrationsFolder: new URL("../drizzle", import.meta.url).pathname,
  });
  moduleMock.module(moduleUrl("../src/db/index.ts"), { namedExports: { db } });
  const L = await import("../src/lib/db-layer");
  const email = "owner@example.test";

  await db.insert(schema.user).values({ id: "owner", name: "owner", email });
  const key = await L.insertAccountKey({
    userId: "owner",
    email,
    key: "before",
  });

  assert.ok(key);
  await L.upsertDeviceValidation(key, "device");

  const { write } = await db.transaction(async (tx) => {
    // Nest rotation in a savepoint so its locks survive until this outer commit.
    t.mock.method(db, "transaction", tx.transaction.bind(tx), { times: 1 });
    const rotation = await L.rotateAccountKey({ ...key, expectedKey: key.key });

    assert.equal(rotation.status, "rotated");
    assert.equal(rotation.devicesCleared, 1);

    // The second connection still sees the old key under READ COMMITTED.
    const old = await L.findAccountByKey(key.key);

    assert.ok(old);
    const write = L.upsertDeviceValidation(old, "device");

    // Wait for actual contention. Without FOR SHARE the insert also waits,
    // but on the deleted device row, then restores it after commit.
    async function waitForBlock() {
      const deadline = Date.now() + 5000;

      while (Date.now() < deadline) {
        const { rows } = await tx.execute(sql`
          SELECT 1 FROM pg_locks
          WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))
        `);

        if (rows.length) return true;
        await delay(10);
      }
      assert.fail("validation never blocked on rotation");
    }

    const blocked = await Promise.race([waitForBlock(), write]);

    assert.equal(blocked, true, "validation finished before commit");

    return { write };
  });

  await write;
  assert.equal((await L.getDevicesForLicense(key.id)).total, 0);
});
