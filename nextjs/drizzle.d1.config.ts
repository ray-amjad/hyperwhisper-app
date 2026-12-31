import { defineConfig } from "drizzle-kit";

/** `npm run db:generate:d1`. The D1 schema's own migration history. */
export default defineConfig({
  dialect: "sqlite",
  schema: ["./src/db/d1/schema.ts", "./src/db/d1/credit-deductions.ts"],
  out: "./drizzle-d1",
});
