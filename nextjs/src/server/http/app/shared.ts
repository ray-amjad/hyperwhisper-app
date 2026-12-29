import { zValidator } from "@hono/zod-validator";
import type { Context, MiddlewareHandler, TypedResponse } from "hono";
import { HTTPException } from "hono/http-exception";
import superjson from "superjson";
import { z } from "zod";
import type { Serialized } from "@/src/lib/api/client";
import { ApiError, status } from "@/src/lib/api/errors";
import { getPortalSession } from "@/src/lib/auth";
import { isAdminSession } from "@/src/lib/session-sign-in-method";
import { reportError } from "@/sentry.server.config";
import type { AppEnv } from "@/workers/platform/scope";

export const isPublic: MiddlewareHandler = async (_c, next) => next();
export const ownOrigin: MiddlewareHandler = async (c, next) => {
  if (
    !["GET", "HEAD", "OPTIONS"].includes(c.req.method) &&
    c.req.header("origin") !== new URL(c.req.url).origin
  )
    throw new ApiError({ code: "FORBIDDEN", message: "Invalid origin" });
  await next();
};

function requireSession(admin: boolean): MiddlewareHandler {
  return async (c, next) => {
    const session = await getPortalSession(c.req.raw);
    if (!session?.user)
      throw new ApiError({
        code: "UNAUTHORIZED",
        message: admin
          ? "You must be signed in"
          : "You must be signed in to access this resource",
      });
    if (admin && !isAdminSession(session))
      throw new ApiError({
        code: "FORBIDDEN",
        message: "Admin access required",
      });
    c.set("session", session);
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

export function screenError(error: Error, c: Context<AppEnv>) {
  if (error instanceof ApiError) {
    const { code, message, issues } = error;
    return Response.json(
      { error: { code, message, issues } },
      { status: status[code] },
    );
  }
  if (error instanceof HTTPException && error.status === 400)
    return Response.json(
      { error: { code: "BAD_REQUEST", message: error.message } },
      { status: 400 },
    );
  reportError(error, c.req.method, c.req.routePath, "route");
  return Response.json(
    {
      error: {
        code: "INTERNAL_SERVER_ERROR",
        message: "Internal server error",
      },
    },
    { status: 500 },
  );
}
