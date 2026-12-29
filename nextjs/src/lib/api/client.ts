import { hc } from "hono/client";
import superjson from "superjson";
import { ApiError, type Failure } from "./errors";

export const client = hc;

// Carry the type before serialization through Hono's client inference.
export type Serialized<T> = ReturnType<typeof superjson.serialize> & {
  readonly __data?: T;
};
export function encode<T>(value: T): Serialized<T> {
  return superjson.serialize(value);
}

export async function read<T>(
  call: Promise<{
    ok: boolean;
    json(): Promise<Serialized<T> | { error: Failure }>;
  }>,
): Promise<T> {
  const res = await call;
  const body = await res.json();
  if ("error" in body) throw new ApiError(body.error);
  if (!res.ok)
    throw new ApiError({
      code: "INTERNAL_SERVER_ERROR",
      message: "Internal server error",
    });
  return superjson.deserialize<T>(body);
}
