import { hc } from "hono/client";
import superjson from "superjson";
import { ApiError } from "./errors";

export const client = hc;
export async function read<T>(call: Promise<{ok:boolean; json(): Promise<{json:T}>}>): Promise<T> {
  const res = await call;
  const body = await res.json();
  if (!res.ok) throw new ApiError((body as unknown as {error:ConstructorParameters<typeof ApiError>[0]}).error);
  return superjson.deserialize(body as Parameters<typeof superjson.deserialize>[0]);
}
