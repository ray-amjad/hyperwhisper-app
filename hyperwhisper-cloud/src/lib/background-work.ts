// BACKGROUND WORK — WHAT A SHUTDOWN WAITS FOR (#2031)
//
// The registry `graceful-shutdown.ts` drains. The modules that make the work
// register into it, so the shutdown imports none of them. The work is
// fire-and-forget writes made after the response is flushed (credit deductions,
// credit-hold releases, latency reports). Each module makes one
// `backgroundWork(kind)` tracker at load and `track`s every promise.

type Tracked = Set<Promise<unknown>>;

const trackers = new Map<string, Tracked>();

export interface BackgroundWork {
  /** Register a promise the shutdown must wait for. Returns it unchanged. */
  track<T>(work: Promise<T>): Promise<T>;
  /** Wait for what is pending now, up to `timeoutMs`; see {@link drainTracked}. */
  drain(timeoutMs: number): Promise<number>;
}

/**
 * Resolve when every promise pending when it is called has settled, or after
 * `timeoutMs`, whichever comes first. Resolves to how many were pending; none
 * resolves at once.
 */
async function drainTracked(pending: Tracked, timeoutMs: number): Promise<number> {
  const pendingCount = pending.size;
  if (pendingCount === 0) return 0;

  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<void>((resolve) => { timer = setTimeout(resolve, timeoutMs); });
  await Promise.race([Promise.allSettled([...pending]), timeout]);
  clearTimeout(timer);
  return pendingCount;
}

/** The tracker for one kind of background work; one per kind, made at module load. */
export function backgroundWork(kind: string): BackgroundWork {
  let pending = trackers.get(kind);
  if (!pending) {
    pending = new Set();
    trackers.set(kind, pending);
  }
  const set = pending;
  return {
    track(work) {
      set.add(work);
      work
        .catch(() => {}) // the owner logs its own failures
        .finally(() => set.delete(work));
      return work;
    },
    drain: (timeoutMs) => drainTracked(set, timeoutMs),
  };
}

/**
 * Drain every kind together, each up to `timeoutMs` (the grace period is one
 * budget, not one per kind). Resolves to how many were pending, per kind.
 */
export async function drainBackgroundWork(timeoutMs: number): Promise<Record<string, number>> {
  const kinds = [...trackers.keys()];
  const counts = await Promise.all(kinds.map((kind) => drainTracked(trackers.get(kind)!, timeoutMs)));
  return Object.fromEntries(kinds.map((kind, i) => [kind, counts[i]]));
}
