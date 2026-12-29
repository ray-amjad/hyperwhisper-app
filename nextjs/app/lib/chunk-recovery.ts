import { createPath, type Location } from "react-router";

const retryKey = "chunk-retry";
const initialDocument = location.href;
let navigating = false;

declare global {
  interface Window {
    recoverChunk: (error: unknown) => Promise<never> | { default: () => never };
  }
}

export function recoverChunk(error: unknown) {
  // Route imports run before history changes. A lazy article can fail after
  // the router has committed the new location but before React paints it.
  const router = (
    window as Window & {
      __reactRouterDataRouter?: {
        state: { navigation: { location?: Location }; location: Location };
      };
    }
  ).__reactRouterDataRouter;
  const target =
    router?.state.navigation.location ?? router?.state.location ?? location;
  const url = new URL(createPath(target), location.origin);
  try {
    // Keep query strings (which can include keys) out of persistent storage.
    if (
      !navigating &&
      url.origin === location.origin &&
      sessionStorage.getItem(retryKey) !== url.pathname
    ) {
      sessionStorage.setItem(retryKey, url.pathname);
      navigating = true;
      if (url.href === location.href) location.reload();
      else location.assign(url.href);
    }
  } catch {
    // Without a durable guard a retry could loop.
  }
  // If the chunk is still unavailable during hydration, keep the complete
  // server document readable instead of replacing it with an error page.
  if (
    navigating ||
    (url.href === initialDocument && location.href === initialDocument)
  )
    return new Promise<never>(() => {});
  // The router itself unconditionally reloads on a rejected route import.
  // Surface a persistent failure through the nearest boundary instead.
  return {
    default: () => {
      throw error;
    },
  };
}
