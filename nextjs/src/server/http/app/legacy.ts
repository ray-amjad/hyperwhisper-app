// Delete this adapter and its registration one release after the switch.
// Already-open tabs send one procedure per request, with SuperJSON input.
import superjson from "superjson";
import type { Failure } from "@/src/lib/api/errors";
import type { HttpApp } from "../mount";
import { groups } from "./register";

function failure(
  path: string,
  httpStatus: number,
  code: string,
  message: string,
) {
  const number =
    httpStatus === 400
      ? -32600
      : httpStatus === 500
        ? -32603
        : -32000 - (httpStatus - 400);
  const error = superjson.serialize({
    message,
    code: number,
    data: { code, httpStatus, path },
  });
  return Response.json({ error }, { status: httpStatus });
}

export function registerLegacy(app: HttpApp) {
  const operations = new Map(
    Object.entries(groups).flatMap(([name, group]) =>
      group.routes
        .filter((route) => route.method !== "ALL")
        .map(
          ({ path, method }) =>
            [
              name + path.replaceAll("/", "."),
              { group, path, method },
            ] as const,
        ),
    ),
  );
  app.on(["GET", "POST"], "/api/trpc/:procedure", async (c) => {
    const name = c.req.param("procedure");
    const op = operations.get(name);
    if (!op)
      return failure(
        name,
        404,
        "NOT_FOUND",
        `No procedure found on path "${name}"`,
      );
    if (op.method !== c.req.method) {
      const kind = op.method === "GET" ? "query" : "mutation";
      return failure(
        name,
        405,
        "METHOD_NOT_SUPPORTED",
        `Unsupported ${c.req.method}-request to ${kind} procedure at path "${name}"`,
      );
    }

    // Keep the original credentials, Origin, body and query. Only the path
    // changes, so policy, validation and error handling stay in the group.
    const url = new URL(c.req.url);
    url.pathname = op.path;
    const response = await op.group.fetch(
      new Request(url, c.req.raw),
      c.env,
      c.executionCtx,
    );
    const body = await response.json<{ error?: Failure }>();
    if (body.error)
      return failure(
        name,
        response.status,
        body.error.code,
        body.error.message,
      );
    return Response.json({ result: { data: body } });
  });
}
