import { createContext } from "react-router";
import type { Bindings } from "./platform/scope";

export const cloudflareContext = createContext<{
  env: Bindings;
  ctx: ExecutionContext;
}>();
