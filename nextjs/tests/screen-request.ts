import { Hono } from "hono";
import { encode, read, type Serialized } from "@/src/lib/api/client";
import type { Failure } from "@/src/lib/api/errors";
import type { AppEnv } from "@/workers/platform/scope";

// Load only after the test installs its collaborators.
export async function screenRequest(request: Request) {
  const { register } = await import("@/src/server/http/app/register");
  const app = new Hono<AppEnv>();
  register(app);
  return app.request(request);
}

export async function callScreen(
  group: { request(request: Request): Response | Promise<Response> },
  path: string,
  type: "query" | "mutation",
  input?: unknown,
  headers = new Headers(),
) {
  const url = new URL("/" + path, "https://hyperwhisper.test");
  const post = type === "mutation";
  if (!post && input !== undefined)
    url.searchParams.set("input", JSON.stringify(encode(input)));
  const request = new Request(url, {
    method: post ? "POST" : "GET",
    headers,
    body: post ? JSON.stringify(encode(input)) : undefined,
  });
  if (post) {
    request.headers.set("origin", url.origin);
    request.headers.set("content-type", "application/json");
  }
  const res = await group.request(request);
  return read(
    Promise.resolve({
      ok: res.ok,
      json: () =>
        res.json() as Promise<Serialized<unknown> | { error: Failure }>,
    }),
  );
}
