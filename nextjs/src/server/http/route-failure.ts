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

// Keep only a local JS/TS filename and coordinates from a V8 frame. Function
// names, absolute paths and even frame-shaped lines in the message are private.
const location =
  /^ +at (?:async )?(?:[^\n(]+ \()?(?:file:\/\/)?\/?(?:[\w.-]+\/)*([\w.-]+\.[cm]?[jt]sx?:\d+:\d+)\)?$/m;

function routeError(description: string, error: unknown) {
  const report = new Error(description);

  if (isDbError(error)) report.name = "DatabaseError";
  else if (error instanceof TypeError) report.name = "TypeError";
  else if (error instanceof ReferenceError) report.name = "ReferenceError";
  else if (error instanceof RangeError) report.name = "RangeError";
  else if (error instanceof SyntaxError) report.name = "SyntaxError";

  if (error instanceof Error) {
    try {
      const header = Error.prototype.toString.call(error) + "\n";
      const stack = error.stack;
      const frame =
        stack?.startsWith(header) && location.exec(stack.slice(header.length));

      if (frame) report.stack = report.toString() + "\n    at " + frame[1];
    } catch {
      // An unreadable stack must not change the route's response.
    }
  }

  return report;
}

export function reportRouteFailure(
  req: Request,
  operation: "activate" | "validate" | "credits" | "payment",
  description: string,
  error?: unknown,
) {
  const route =
    operation === "payment"
      ? "/api/webhooks/stripe"
      : new URL(req.url).pathname.startsWith("/api/account/")
        ? `/api/account/${operation}`
        : `/api/license/${operation}`;

  console.error(description, ...databaseDiagnostics(error));
  reportError(routeError(description, error), req.method, route, "route");
}
