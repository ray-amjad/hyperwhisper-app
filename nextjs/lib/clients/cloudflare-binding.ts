import { requestScope } from "@/lib/platform/request-scope";

/** Callers decide how to handle a missing binding outside the Worker. */
export function cloudflareBinding<T>(name: string): T | undefined {
  return requestScope()?.env[name] as T | undefined;
}
