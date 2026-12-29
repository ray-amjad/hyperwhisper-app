import { useEffect, useLayoutEffect, useState } from "react";
import { useLocation, useNavigation } from "react-router";

const retryKey = "chunk-retry";
let hydrated = false;
let missingChunk = false;

declare global {
  interface Window {
    recoverChunk: typeof recoverChunk;
  }
}

export function documentHydrated(pathname: string) {
  if (missingChunk) return;
  hydrated = true;
  try {
    if (sessionStorage.getItem(retryKey) === pathname)
      sessionStorage.removeItem(retryKey);
  } catch {
    // Recovery is disabled when storage is unavailable.
  }
}

function retry() {
  try {
    // Keep query strings (which can include keys) out of persistent storage.
    if (sessionStorage.getItem(retryKey) !== location.pathname) {
      sessionStorage.setItem(retryKey, location.pathname);
      location.reload();

      return true;
    }
  } catch {
    // Without a durable guard a retry could loop.
  }

  return false;
}

export function recoverChunk(error: unknown, article = false) {
  // A lazy article can fail while hydrating the initial document. Suspend
  // hydration so a persistent failure leaves the server HTML readable.
  if (article && !hydrated) {
    retry();

    return new Promise<never>(() => {});
  }

  // Rejecting a route import makes the router reload unconditionally. Return
  // a component instead. Only the navigation that commits it needs the chunk.
  function MissingChunk() {
    const target = useLocation();
    const navigation = useNavigation();
    const [failed, setFailed] = useState(false);

    // The root also commits when this fallback renders. Keep its retry guard.
    useLayoutEffect(() => {
      missingChunk = true;
      return () => {
        missingChunk = false;
      };
    }, []);

    useEffect(() => {
      const state = history.state as { key?: string } | null;

      if (
        navigation.state !== "idle" ||
        target.key !== (state?.key ?? "default")
      )
        return;
      if (!retry()) setFailed(true);
    }, [navigation.state, target.key]);
    if (failed) throw error;

    return null;
  }

  return { default: MissingChunk };
}
