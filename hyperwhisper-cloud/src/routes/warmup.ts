import type { Context } from 'hono';
import { authDiagnosticsForLog, type AuthDiagnostics } from '../middleware/auth';
import { openRequestGate } from '../middleware/request-gate';
import { checkRateLimit } from '../middleware/rate-limit';
import { bearerAccountKey } from '../lib/account-key';
import { backgroundWork } from '../lib/background-work';
import { readClientInfo } from '../lib/client-info';
import { logEvent } from '../lib/logging';
import { generateRequestId, getClientIP } from '../lib/request-id';

const warmupLicenseChecks = backgroundWork('warmup_license_checks');

export type WarmupLicenseCheck = (c: Context, licenseKey: string, clientIP: string) => Promise<AuthDiagnostics | undefined>;

const checkWarmupLicense: WarmupLicenseCheck = async (c, licenseKey, clientIP) => {
  if ((await checkRateLimit('ip', clientIP)).limited) return;

  const gate = await openRequestGate(c, { endpoint: '/warmup', buckets: [] });
  if (!gate.ok) return;

  const admission = await gate.admitKey(licenseKey);
  const diagnostics = admission.ok
    ? admission.authDiagnostics
    : admission.reason === 'auth_failed'
      ? admission.authDiagnostics
      : undefined;
  return diagnostics?.source === 'api' ? diagnostics : undefined;
};

export function createWarmupRoute(checkLicense: WarmupLicenseCheck = checkWarmupLicense) {
  return (c: Context) => {
    c.header('Cache-Control', 'no-store');

    const licenseKey = bearerAccountKey(c.req.header('Authorization'));
    if (licenseKey) {
      const clientIP = getClientIP(c);
      const { clientPlatform, clientVersion } = readClientInfo(c);
      const requestId = generateRequestId();
      const startTime = performance.now();

      warmupLicenseChecks.track(Promise.resolve().then(async () => {
        try {
          const diagnostics = await checkLicense(c, licenseKey, clientIP);
          if (!diagnostics) return;
          logEvent(requestId, startTime, 'warmup.license_checked', {
            ...authDiagnosticsForLog(diagnostics),
            clientPlatform,
            clientVersion,
          });
        } catch {
          // A warmup lookup must never affect its already-sent response.
        }
      }));
    }

    return c.body(null, 204);
  };
}

export const warmupRoute = createWarmupRoute();
