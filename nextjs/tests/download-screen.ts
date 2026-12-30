import { encode, read, type Serialized } from "../src/lib/api/client";
import type { Failure } from "../src/lib/api/errors";

// Import after the test has installed its collaborators. Exercise the
// middleware and the same wire format the browser uses.
export async function downloadRequest(
  path: string,
  type: "mutation" | "query",
  input?: unknown,
  ip = "203.0.113.7",
) {
  const { download } = await import("../src/server/http/app/download");
  return download.request("/" + path, {
    method: type === "mutation" ? "POST" : "GET",
    headers: {
      "cf-connecting-ip": ip,
      origin: "http://localhost",
      "content-type": "application/json",
    },
    body: type === "mutation" ? JSON.stringify(encode(input)) : undefined,
  });
}
export async function callDownload(
  ...args: Parameters<typeof downloadRequest>
) {
  const result = await downloadRequest(...args);
  return read(
    Promise.resolve({
      ok: result.ok,
      json: () =>
        result.json() as Promise<Serialized<unknown> | { error: Failure }>,
    }),
  );
}
