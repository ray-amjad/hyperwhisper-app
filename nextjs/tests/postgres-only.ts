/**
 * Import this FIRST in a test whose fake database speaks Postgres (it reads the
 * generated SQL text or answers as `pg` does). It keeps such a file on Postgres
 * under `npm run test:d1`; `d1-routes.test.ts` covers the same code on D1.
 */
process.env.DATABASE_MODE = "postgres";
