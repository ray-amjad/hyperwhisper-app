import { zValidator } from "@hono/zod-validator";
import type { Context, MiddlewareHandler, TypedResponse } from "hono";
import { HTTPException } from "hono/http-exception";
import superjson from "superjson";
import { z } from "zod";
import type { Serialized } from "@/src/lib/api/client";
import { ApiError, status } from "@/src/lib/api/errors";
import { screenCaller, type Caller } from "@/src/lib/portal/caller";
import { DB_ERROR_MESSAGE, isDbError } from "@/lib/shared/db-error";
import { databaseDiagnostics } from "@/src/server/http/route-failure";
import { reportError } from "@/sentry.server.config";
import type { AppEnv } from "@/workers/platform/scope";

export const isPublic: MiddlewareHandler = async (_c, next) => next();
// Group middleware also matches the worker’s automatic OPTIONS and 405
// handlers. Those have no screen operation to authorize.
function hasOperation(c: Context) {
  return c.req.matchedRoutes.some((route) => route.method !== "ALL");
}

export const ownOrigin: MiddlewareHandler = async (c, next) => {
  if (
    hasOperation(c) &&
    !["GET", "HEAD", "OPTIONS"].includes(c.req.method) &&
    c.req.header("origin") !== new URL(c.req.url).origin
  )
    throw new ApiError({ code: "FORBIDDEN", message: "Invalid origin" });
  await next();
};

export type ScreenEnv = AppEnv & { Variables: { caller: Caller } };

function requireSession(admin: boolean): MiddlewareHandler<ScreenEnv> {
  return async (c, next) => {
    if (!hasOperation(c)) return next();
    const caller = await screenCaller(c.req.raw);
    if (!caller.user)
      throw new ApiError({
        code: "UNAUTHORIZED",
        message: admin
          ? "You must be signed in"
          : "You must be signed in to access this resource",
      });
    if (admin && !caller.isAdmin)
      throw new ApiError({
        code: "FORBIDDEN",
        message: "Admin access required",
      });
    c.set("caller", { ...caller, user: caller.user });
    await next();
  };
}
export const requireUser = requireSession(false);
export const requireAdmin = requireSession(true);

/** Decode the screen API envelope before validating the application fields. */
export function jsonBody<S extends z.ZodType>(schema: S) {
  return z.preprocess((value: Serialized<z.input<S>>, ctx) => {
    try {
      return superjson.deserialize(value);
    } catch {
      ctx.issues.push({
        code: "custom",
        message: "Invalid request body",
        input: value,
      });
      return z.NEVER;
    }
  }, schema);
}

/** A single encoded query parameter keeps numbers, nulls and strings distinct. */
export function queryBody<S extends z.ZodType>(schema: S) {
  return z.preprocess((query: { input?: string }, ctx) => {
    if (query.input === undefined) return undefined;
    try {
      return superjson.parse(query.input);
    } catch {
      ctx.issues.push({
        code: "custom",
        message: "Invalid query",
        input: query.input,
      });
      return z.NEVER;
    }
  }, schema);
}

export function input<T extends "query" | "json" | "form", S extends z.ZodType>(
  target: T,
  schema: S,
) {
  return zValidator(target, schema, (result) => {
    if (!result.success)
      throw new ApiError({
        code: "BAD_REQUEST",
        message: result.error.message,
        issues: result.error.issues,
      });
  });
}

// The phantom type survives hc inference while rich values cross as superjson.
export function answer<T>(_c: Context, data: T) {
  return Response.json(superjson.serialize(data)) as Response &
    TypedResponse<Serialized<T>, 200, "json">;
}

export function screenError(error: Error, c: Context) {
  const failure =
    error instanceof ApiError
      ? error
      : error instanceof HTTPException && error.status === 400
        ? new ApiError({ code: "BAD_REQUEST", message: error.message })
        : new ApiError({
            code: "INTERNAL_SERVER_ERROR",
            message: error.message,
            cause: error,
          });
  const { code, issues } = failure;
  const serverError = status[code] >= 500;
  // A provider or an application error may wrap a failed query several times.
  const seen = new Set<object>();
  let cause: unknown = error;
  while (cause && typeof cause === "object" && !seen.has(cause)) {
    if (isDbError(cause)) break;
    seen.add(cause);
    cause = "cause" in cause ? cause.cause : undefined;
  }
  const dbError = isDbError(cause);
  const message = serverError && dbError ? DB_ERROR_MESSAGE : failure.message;

  // A database error's message and stack can carry bound parameters (#1049).
  const dev = process.env.NODE_ENV === "development";
  if (serverError || dev) {
    // A refusal in middleware still names the matched operation, never raw user input.
    const path =
      c.req.matchedRoutes.find((r) => r.method !== "ALL")?.path ??
      c.req.routePath;
    // Handled errors can wrap provider responses or user input. Keep the
    // original reply, but only report the code and registered operation.
    const handled = serverError && error instanceof ApiError;
    const report = handled ? new Error(code) : error;
    const detail = dbError ? DB_ERROR_MESSAGE : handled ? undefined : message;
    const line = `Screen API failed on ${c.req.method} ${path}: ${code}${detail ? ` - ${detail}` : ""}`;

    if (serverError) {
      console.error(line, ...databaseDiagnostics(cause));
      reportError(report, c.req.method, path, "route");
    } else console.debug(line);
    if (dev && !dbError && report.stack) console.error(report.stack);
  }
  return Response.json(
    { error: { code, message, issues } },
    { status: status[code] },
  );
}
