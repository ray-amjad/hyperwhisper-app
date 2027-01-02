import type { Context } from 'hono';
import { readClientInfo } from '../lib/client-info';
import { planGeoRouting } from '../providers/geo-availability';
import { rejectRequestOptions } from '../providers/request-options';
import { flyProxyOverheadMs, logEvent } from '../lib/logging';
import { rawQuery } from '../lib/query';
import { checkRequestLabels } from '../lib/request-labels';
import { readRequestAccountKey } from '../lib/account-key';
import { generateRequestId, getFlyRequestId } from '../lib/request-id';
import { errorResponse } from '../lib/responses';
import {
  MEDICAL_DOMAIN,
  resolveModel,
  type SttProviderId,
} from '../lib/stt-models';
import {
  authDiagnosticsForLog,
  type AuthContext,
} from '../middleware/auth';
import { releaseRequestHold } from '../middleware/credit-holds';
import { openTranscribeRequestGate } from '../middleware/request-gate';
import { firstCreditCheck, prepareTranscriptionAudio } from './transcribe-audio';
import {
  extractDomain,
  extractModel,
  extractProvider,
  isLatencyOptOut,
  validateStreamingHeaders,
} from './transcribe-request';
import { clientOffersLatencyOptOut } from '../lib/latency-eligibility';
import { flyMachineId, machineLabels } from '../lib/fly-machine';
import { audioMemoryGate, type AudioMemoryLease } from '../lib/audio-memory';

export interface PreparedTranscriptionRequest {
  requestId: string;
  startTime: number;
  clientIP: string;
  provider: SttProviderId;
  model: string;
  domain: string | undefined;
  contentType: string;
  language: string | undefined;
  initialPrompt: string | undefined;
  mode: string | undefined;
  clientPlatform: string;
  clientVersion: string;
  auth: AuthContext;
  audioBuffer: ArrayBuffer;
  latencyOptOut: boolean;
  latencyReportable: boolean;
}

/** Retry-After on the 503 for an upload the machine had no room for in time. */
const AUDIO_MEMORY_RETRY_AFTER_SECONDS = 5;

/**
 * Validate and prepare one transcription request before provider routing starts.
 * Early failures keep their existing response and stop before the audio buffer
 * reaches the fallback chain.
 *
 * `onAudioMemoryLease` receives the upload's memory lease as soon as it is
 * granted. The caller releases it once the audio is no longer needed, on every
 * exit, a throw in here included.
 */
export async function prepareTranscriptionRequest(
  c: Context,
  onAudioMemoryLease: (lease: AudioMemoryLease) => void,
): Promise<PreparedTranscriptionRequest | Response> {
  const requestId = generateRequestId();
  const startTime = performance.now();
  const flyRequestId = getFlyRequestId(c);

  // Local header/options failures still run the IP-only check. Valid keyed
  // requests defer it so the gate can run IP, block, cached licence, key and
  // the first hold in one ordered Redis script.
  let logAdmissionReady = (): void => {};
  const gate = openTranscribeRequestGate(c, {
    endpoint: '/transcribe',
    onIpAdmitted: () => logEvent(requestId, startTime, 'transcribe.ip_check_done', { flyRequestId }),
    onAdmissionReady: () => logAdmissionReady(),
  });
  const clientIP = gate.clientIP;

  const rejectEarly = async (
    reason: string,
    fields: Record<string, unknown>,
    response: Response,
  ): Promise<Response> => {
    const rejection = await gate.checkIp();
    if (rejection) {
      logEvent(requestId, startTime, 'transcribe.request_rejected', {
        reason: rejection.reason,
        flyRequestId,
      });
      return rejection.response;
    }
    logEvent(requestId, startTime, 'transcribe.request_rejected', { reason, flyRequestId, ...fields });
    return response;
  };

  const providerSelection = extractProvider(c);
  if (!providerSelection.ok) {
    return rejectEarly(
      'invalid_provider',
      { provided: providerSelection.provided },
      errorResponse(400, 'Invalid STT provider',
        `Unknown X-STT-Provider "${providerSelection.provided}".`,
        { requestId, provided: providerSelection.provided },
      ),
    );
  }
  const provider = providerSelection.provider;

  // Resolve + validate the requested model against the server-side registry.
  // An unknown model for the provider is rejected (fail-closed) rather than
  // silently routed to the provider default at a possibly different price.
  const requestedModel = extractModel(c);
  const modelResolution = resolveModel(provider, requestedModel);
  if (!modelResolution.ok) {
    return rejectEarly('invalid_model', { provider, requestedModel }, errorResponse(400, 'Invalid STT model', modelResolution.reason, {
      requestId, provider, requested_model: requestedModel, valid_models: modelResolution.validModels,
    }));
  }
  const model = modelResolution.model.id;

  const domain = extractDomain(c);
  // Medical add-on only applies where the provider meters it (AssemblyAI today).
  const medical = domain === MEDICAL_DOMAIN;

  const headerValidation = validateStreamingHeaders(c, provider, model);
  if (!headerValidation.ok) {
    return rejectEarly('invalid_streaming_headers', { provider, status: headerValidation.response.status }, headerValidation.response);
  }

  const { contentType, contentLength } = headerValidation;
  // rawQuery, not c.req.query(): Hono's decoder adds an HTML-form `+` → space
  // step, corrupting values like a `C++` vocabulary term. See lib/query.ts.
  const language = rawQuery(c.req.url, 'language');
  const initialPrompt = rawQuery(c.req.url, 'initial_prompt');
  const mode = rawQuery(c.req.url, 'mode');
  // Both ride along to the charge, so a value outside the known shape is
  // refused before any credit is held or any vendor is paid (lib/request-labels.ts).
  const labelCheck = checkRequestLabels({ mode, language });
  if (!labelCheck.ok) {
    return rejectEarly(`invalid_${labelCheck.field}`, {
      // Never the value itself: it is caller-supplied and unbounded.
      length: (labelCheck.field === 'mode' ? mode : language)?.length,
    }, errorResponse(400, `Invalid ${labelCheck.field}`, labelCheck.message, { requestId }));
  }
  // Per-model option rules (language, domain) live in the providers layer; the
  // route only turns a rejection into the 400. See providers/request-options.ts.
  const optionsRejection = rejectRequestOptions(provider, model, { language, domain });
  if (optionsRejection !== null) {
    return rejectEarly('invalid_dictation_options', {
      // Caller-supplied query value, so cap what reaches the log.
      language: language?.slice(0, 35),
      hasDomain: Boolean(domain),
    }, errorResponse(400, 'Invalid Dictation options', optionsRejection, { requestId }));
  }

  // Some providers are unreachable from the region this machine runs in. The
  // providers layer owns which ones, from where, and where to send the request
  // instead — the route only carries out the plan it is handed, before doing
  // any auth/credit work. A replay adds ~50-80ms vs ~6s of certain failure.
  // See providers/geo-availability.ts.
  const geoPlan = planGeoRouting(provider, contentLength);
  if (geoPlan.action === 'replay') {
    const rejection = await gate.checkIp();
    if (rejection) {
      logEvent(requestId, startTime, 'transcribe.request_rejected', { reason: rejection.reason, flyRequestId });
      return rejection.response;
    }
    logEvent(requestId, startTime, 'transcribe.fly_replay', {
      flyRequestId,
      provider,
      fromRegion: geoPlan.fromRegion,
      toRegion: geoPlan.toRegion,
      reason: geoPlan.reason,
    });
    c.header('fly-replay', `region=${geoPlan.toRegion}`);
    return c.body(null, 200);
  }
  // The body was too large for Fly to replay, so the request stays in this
  // region and the unreachable provider comes out of the chain below.
  if (geoPlan.action === 'drop_from_chain') {
    logEvent(requestId, startTime, 'transcribe.fly_replay_skipped_oversized', {
      flyRequestId,
      provider,
      flyRegion: geoPlan.fromRegion,
      contentLength,
      replayMaxBytes: geoPlan.replayMaxBytes,
    });
  }

  const proxyOverheadMs = flyProxyOverheadMs(c.req.header('Fly-Request-Start'));
  const { clientPlatform, clientVersion } = readClientInfo(c);
  const { licenseKey, accountKeySource } = readRequestAccountKey(c);
  logAdmissionReady = () => logEvent(requestId, startTime, 'transcribe.request_start', {
    flyRequestId,
    clientPlatform,
    clientVersion,
    flyRegion: machineLabels().region,
    flyMachineId: flyMachineId(),
    proxyOverheadMs,
    provider,
    model: model || 'default',
    domain: domain || 'none',
    contentType,
    contentLength,
    language: language || 'auto',
    hasInitialPrompt: Boolean(initialPrompt),
    mode: mode || 'default',
    accountKeySource,
  });

  // Auth (header or query param) — Cloud is licensed-only; a valid account key is required.
  // Per-key rate limit after auth, before the audio is buffered or any
  // credits are held (middleware/rate-limit.ts, #2010).
  // The first hold rides along only while the upload would not have to wait for
  // memory: a waiting upload holds no credits.
  const admission = await gate.admitKey(
    licenseKey,
    audioMemoryGate.hasRoom(provider, contentLength)
      ? firstCreditCheck({ sizeBytes: contentLength, provider, model, medical, initialPrompt, language })
      : undefined,
  );
  if (!admission.ok) {
    logEvent(requestId, startTime, 'transcribe.request_rejected', {
      reason: admission.reason,
      flyRequestId,
      status: admission.response.status,
      ...(admission.reason === 'auth_failed' ? authDiagnosticsForLog(admission.authDiagnostics) : {}),
    });
    return admission.response;
  }
  logEvent(requestId, startTime, 'transcribe.auth_done', authDiagnosticsForLog(admission.authDiagnostics));

  // Room for the upload before its body is read (lib/audio-memory.ts). After
  // auth, so a caller without a key can never take any. If the room went to
  // another request while the key was checked, the hold taken with that check
  // is given back before this one waits.
  let memoryLease = audioMemoryGate.tryAcquire(provider, contentLength);
  if (!memoryLease) {
    [memoryLease] = await Promise.all([
      audioMemoryGate.acquire(provider, contentLength, c.req.raw.signal),
      releaseRequestHold(admission.auth),
    ]);
  }
  if (!memoryLease) {
    logEvent(requestId, startTime, 'transcribe.request_rejected', {
      reason: 'audio_memory_busy',
      flyRequestId,
      status: 503,
      contentLength,
      clientAborted: c.req.raw.signal.aborted,
    });
    const response = errorResponse(503, 'Service unavailable',
      'This server is busy with other large uploads. Please try again.', { requestId });
    response.headers.set('Retry-After', String(AUDIO_MEMORY_RETRY_AFTER_SECONDS));
    return response;
  }
  onAudioMemoryLease(memoryLease);
  if (memoryLease.waitedMs > 0) {
    logEvent(requestId, startTime, 'transcribe.audio_memory_waited', {
      waitedMs: memoryLease.waitedMs,
      contentLength,
    });
  }

  const audioPreparation = await prepareTranscriptionAudio({
    c,
    requestId,
    startTime,
    flyRequestId,
    provider,
    contentType,
    contentLength,
    model,
    medical,
    initialPrompt,
    language,
    auth: admission.auth,
    clientIP,
  });
  if (!audioPreparation.ok) {
    return audioPreparation.response;
  }

  const latencyOptOut = isLatencyOptOut(c);
  const latencyEligibleClient = clientOffersLatencyOptOut(clientPlatform, clientVersion);

  return {
    requestId,
    startTime,
    clientIP,
    provider,
    model,
    domain,
    contentType,
    language,
    initialPrompt,
    mode,
    clientPlatform,
    clientVersion,
    auth: admission.auth,
    audioBuffer: audioPreparation.audioBuffer,
    latencyOptOut,
    latencyReportable: !latencyOptOut && latencyEligibleClient,
  };
}
