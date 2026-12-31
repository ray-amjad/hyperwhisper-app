import type { Context } from 'hono';
import type { AuthContext } from '../middleware/auth';
import { validateCredits } from '../middleware/credits';
import { computeSonioxTranscriptionCost, creditsForCost, estimatePromptInputReservationUsd, estimateSonioxContextTokens } from '../lib/cost-calculator';
import { logEvent } from '../lib/logging';
import { errorResponse } from '../lib/responses';
import type { SttProviderId } from '../lib/stt-models';
import { estimateSecondsFromBytes } from '../providers/utils';
import { providerAudioReservation } from '../providers/audio-reservation';
import { modelVariant } from '../providers/model-variants';
// The providers layer's own answer to "what is the worst USD/min this request
// could be billed at", so the route never needs a provider's add-on eligibility
// or an adapter's internal routing gate. See providers/reservation.ts.
import { maxReservationUsdPerMinute } from '../providers/reservation';

/**
 * Preflight credit reservation: turn an audio duration into the credits to
 * hold. The duration is `exactAudioSeconds` when the provider boundary read it
 * from the buffered body (every route but AssemblyAI dictation's and Meta's
 * reads it from the container, #2483), else a size-only estimate.
 *
 * Which providers the request could reach, what each of them would charge, and
 * which of them has a routing tier priced above its own catalog are all
 * `maxReservationUsdPerMinute`'s to answer. What is left here is the
 * byte→seconds→credits arithmetic, plus the prompt-token allowance, which is
 * still `lib/cost-calculator.ts`'s and is applied to the primary provider only
 * — see the note in providers/reservation.ts for when that has to move.
 * `model`/`medical` are optional to keep the historical two-field call
 * (`sizeBytes` + `provider` only) working.
 */
export interface ReservationEstimateInput {
  sizeBytes: number;
  provider: SttProviderId;
  model?: string;
  medical?: boolean;
  initialPrompt?: string;
  language?: string;
  /** A measured duration, when the body has been read; otherwise the size decides. */
  exactAudioSeconds?: number;
}

export function estimateCreditsForProviderFallbacks({
  sizeBytes,
  provider,
  model,
  medical = false,
  initialPrompt,
  language,
  exactAudioSeconds,
}: ReservationEstimateInput): number {
  const estimatedSeconds = exactAudioSeconds
    ?? providerAudioReservation(provider, sizeBytes, model).estimatedAudioSeconds;
  const usdPerMinute = maxReservationUsdPerMinute({
    provider,
    model,
    medical,
    hasInitialPrompt: Boolean(initialPrompt),
    language,
    estimatedSeconds,
  });
  // Token-billed providers (Gemini, Gemini Transcribe) charge the prompt text as
  // input tokens on top of the audio. Reserve that flat cost for the primary
  // provider (these are self-only chains) so a large vocabulary prompt on a
  // short clip can't be deducted beyond what was reserved.
  const promptReservationUsd = estimatePromptInputReservationUsd(provider, model, initialPrompt);
  const estimatedCostUsd = (estimatedSeconds / 60) * usdPerMinute + promptReservationUsd;
  // The byte estimate for a silent job with no reported duration can exceed
  // the measured WAV duration even at Soniox's lower audio-only rate.
  const silentFallbackUsd = provider === 'soniox'
    ? computeSonioxTranscriptionCost(estimateSecondsFromBytes(sizeBytes), estimateSonioxContextTokens(initialPrompt), 'no_speech')
    : 0;
  return creditsForCost(Math.max(estimatedCostUsd, silentFallbackUsd));
}

/**
 * The first credit check `prepareTranscriptionAudio` makes: the provisional floor
 * when the exact reservation waits for the body, else the reservation itself.
 * The request gate takes it as a hold in its own round trip, so it is priced
 * here, once, for both.
 */
export function firstCreditCheck(
  input: Omit<ReservationEstimateInput, 'exactAudioSeconds'>,
): { credits: number; provisional: boolean } {
  const reservation = providerAudioReservation(input.provider, input.sizeBytes, input.model);
  return reservation.requiresBufferedBody
    ? {
      credits: estimateCreditsForProviderFallbacks({ ...input, exactAudioSeconds: reservation.preBufferAudioSeconds }),
      provisional: true,
    }
    : { credits: estimateCreditsForProviderFallbacks(input), provisional: false };
}

/**
 * Read a body into one buffer of its declared size, and stop at the first
 * chunk past it. `receivedBytes` is then larger than the declared size and
 * `audio` is incomplete; the rest of the body is never read.
 */
async function readDeclaredBody(
  body: ReadableStream<Uint8Array> | null,
  declaredBytes: number,
): Promise<{ audio: ArrayBuffer; receivedBytes: number }> {
  const audio = new Uint8Array(declaredBytes);
  let receivedBytes = 0;
  const reader = body?.getReader();
  while (reader) {
    const { done, value } = await reader.read();
    if (done) break;
    const offset = receivedBytes;
    receivedBytes += value.byteLength;
    if (receivedBytes > declaredBytes) {
      await reader.cancel().catch(() => {});
      break;
    }
    audio.set(value, offset);
  }
  return {
    audio: receivedBytes < declaredBytes ? audio.buffer.slice(0, receivedBytes) : audio.buffer,
    receivedBytes,
  };
}

interface PrepareTranscriptionAudioInput {
  c: Context;
  requestId: string;
  startTime: number;
  flyRequestId?: string;
  provider: SttProviderId;
  contentType: string;
  contentLength: number;
  model: string;
  medical: boolean;
  initialPrompt?: string;
  language?: string;
  auth: AuthContext;
  clientIP: string;
}

type PrepareTranscriptionAudioResult =
  | { ok: true; audioBuffer: ArrayBuffer }
  | { ok: false; response: Response };

export async function prepareTranscriptionAudio({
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
  auth,
  clientIP,
}: PrepareTranscriptionAudioInput): Promise<PrepareTranscriptionAudioResult> {
  let receivedBytes = 0;
  const readAudioBuffer = async (): Promise<ArrayBuffer> => {
    const uploadStart = performance.now();
    let body: ArrayBuffer;
    if (modelVariant(provider, model)) {
      // The header gate held the declared size to the model's own cap, so
      // stopping there bounds the read by that cap, whatever the body sends.
      ({ audio: body, receivedBytes } = await readDeclaredBody(c.req.raw.body, contentLength));
    } else {
      body = await c.req.arrayBuffer();
      receivedBytes = body.byteLength;
    }
    const uploadMs = Math.round(performance.now() - uploadStart);
    const uploadBytesPerSec = uploadMs > 0
      ? Math.round((receivedBytes / uploadMs) * 1000)
      : undefined;
    logEvent(requestId, startTime, 'transcribe.buffer_read_done', {
      audioBytes: receivedBytes,
      uploadMs,
      uploadBytesPerSec,
    });
    return body;
  };

  const audioReservation = providerAudioReservation(provider, contentLength, model);

  // Some providers need the buffered audio to calculate an exact reservation.
  // Before that allocation, check the provider boundary's safe duration floor.
  if (audioReservation.requiresBufferedBody) {
    const { credits: minimumEstimatedCredits } = firstCreditCheck({
      sizeBytes: contentLength, provider, model, medical, initialPrompt, language,
    });
    // The floor is held PROVISIONALLY while the body is read: it is counted
    // against every other hold on the balance, so a key cannot buffer more
    // uploads at once than its balance covers floors for (each one can be
    // 128 MB of memory). No other request's exact hold counts it, so
    // concurrent floors cannot starve each other's exact hold below, which
    // replaces this one (#2483).
    const minimumCreditCheck = await validateCredits(auth, minimumEstimatedCredits, { provisional: true });
    if (!minimumCreditCheck.ok) {
      logEvent(requestId, startTime, 'transcribe.request_rejected', {
        reason: 'credits_failed_before_buffer',
        flyRequestId,
        status: minimumCreditCheck.response.status,
        estimatedCredits: minimumEstimatedCredits,
      });
      return minimumCreditCheck;
    }
    logEvent(requestId, startTime, 'transcribe.credits_minimum_done', {
      estimatedCredits: minimumEstimatedCredits,
    });
  }

  // Read before reservation only when the provider boundary needs the body.
  // A local input error deliberately skips the final credit check and continues
  // to the adapter, which returns the existing client-facing response.
  let audioBuffer: ArrayBuffer | undefined;
  let exactAudioSeconds: number | undefined;
  let skipCreditValidationForLocalInputError = false;
  if (audioReservation.requiresBufferedBody) {
    audioBuffer = await readAudioBuffer();
    const resolvedReservation = audioReservation.resolveBufferedAudio(audioBuffer, contentType);
    if (resolvedReservation.kind === 'duration') {
      exactAudioSeconds = resolvedReservation.audioSeconds;
    } else {
      skipCreditValidationForLocalInputError = true;
    }
  }

  // The raw request values go in as they arrived — the initial_prompt, the
  // domain and the language are all things the reservation prices for itself.
  // See providers/reservation.ts for which of them cost what, and why.
  const estimatedCredits = estimateCreditsForProviderFallbacks({
    sizeBytes: contentLength, provider, model, medical, initialPrompt, language, exactAudioSeconds,
  });
  if (!skipCreditValidationForLocalInputError) {
    const creditCheck = await validateCredits(auth, estimatedCredits);
    if (!creditCheck.ok) {
      logEvent(requestId, startTime, 'transcribe.request_rejected', {
        reason: 'credits_failed',
        flyRequestId,
        status: creditCheck.response.status,
        estimatedCredits,
      });
      return creditCheck;
    }
    logEvent(requestId, startTime, 'transcribe.credits_done', { estimatedCredits });
  } else {
    logEvent(requestId, startTime, 'transcribe.credits_skipped_invalid_audio', { provider });
  }

  audioBuffer ??= await readAudioBuffer();

  // The credit check above trusted the declared Content-Length. Reject bodies
  // that arrive larger than declared so a client can't under-declare to pass
  // validateCredits cheaply and then stream a bigger payload we'd pay the
  // provider for (issue ray-amjad/hyperwhisper#263). Honest clients always
  // send a body that matches Content-Length exactly.
  if (receivedBytes > contentLength) {
    logEvent(requestId, startTime, 'transcribe.request_rejected', {
      reason: 'content_length_mismatch',
      flyRequestId,
      declaredBytes: contentLength,
      actualBytes: receivedBytes,
    });
    return {
      ok: false,
      response: errorResponse(400, 'Content-Length mismatch',
        `Request body (${receivedBytes} bytes) exceeds the declared Content-Length (${contentLength} bytes)`,
        { requestId, declared_bytes: contentLength, actual_bytes: receivedBytes },
      ),
    };
  }

  return { ok: true, audioBuffer };
}
