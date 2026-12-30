import { describeDbError, isDbError } from "@/lib/shared/db-error";
import { isRecord } from "@/src/lib/type-guards";
import { reportError } from "@/sentry.server.config";

// Keep the parameterized SQL and identifiers, never the driver's free-form reason.
export function databaseDiagnostics(error: unknown) {
  if (!isDbError(error)) return [];
  const fields = describeDbError(error);

  if (!isRecord(fields)) return [];
  const { kind, code, query, constraint, table, column } = fields;

  return [{ kind, code, query, constraint, table, column }];
}

// Use a fixed description. Even a nested exception can quote a request body.
export function reportRouteFailure(
  req: Request,
  operation: "activate" | "validate" | "credits" | "stripe",
  description: string,
  error?: unknown,
) {
  const route =
    operation === "stripe"
      ? "/api/webhooks/stripe"
      : new URL(req.url).pathname.startsWith("/api/account/")
        ? `/api/account/${operation}`
        : `/api/license/${operation}`;

  console.error(description, ...databaseDiagnostics(error));
  reportError(new Error(description), req.method, route, "route");
}
