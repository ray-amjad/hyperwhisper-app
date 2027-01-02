const PROCESS_START_MS = performance.now();

export function machineUptimeMs(): number {
  return Math.round(performance.now() - PROCESS_START_MS);
}

type JsonLogLevel = 'log' | 'warn' | 'error';

/** Emit one machine-readable line without letting an unserializable detail fail its request. */
export function logJsonEvent(level: JsonLogLevel, event: string, details: Record<string, unknown> = {}): void {
  let line: string;
  try {
    line = JSON.stringify({ event, ...details });
  } catch {
    // Keep serializable details when a single value such as BigInt or a cycle fails.
    const fields: string[] = [];
    try {
      for (const [key, value] of Object.entries(details)) {
        try {
          const serialized = JSON.stringify(value);
          if (serialized !== undefined) fields.push(`${JSON.stringify(key)}:${serialized}`);
        } catch {
          // Skip only the field that cannot be represented as JSON.
        }
      }
      line = `{"event":${JSON.stringify(event)}${fields.length > 0 ? `,${fields.join(',')}` : ''}}`;
    } catch {
      line = JSON.stringify({ event })!;
    }
  }
  console[level](line);
}

export function logEvent(
  requestId: string,
  startTime: number,
  event: string,
  details: Record<string, unknown> = {},
) {
  logJsonEvent('log', event, {
    requestId,
    elapsedMs: Math.round(performance.now() - startTime),
    ...details,
  });
}

// Parses Fly-Request-Start (unix ms or RFC1123 date) and returns proxy overhead ms.
// Fly's edge sets this header when it accepts the connection; comparing to handler
// start reveals time spent in the Fly proxy / queue before user code runs.
export function flyProxyOverheadMs(
  header: string | undefined,
  nowMs: number = Date.now(),
): number | undefined {
  if (!header) return undefined;
  const asNumber = Number(header);
  const proxyMs = Number.isFinite(asNumber) ? asNumber : Date.parse(header);
  if (!Number.isFinite(proxyMs)) return undefined;
  const overhead = nowMs - proxyMs;
  return overhead >= 0 && overhead < 60_000 ? overhead : undefined;
}
