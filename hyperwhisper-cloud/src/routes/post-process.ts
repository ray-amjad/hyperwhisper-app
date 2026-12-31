// POST-PROCESS ROUTE
// POST /post-process - standalone text correction via LLM

import type { Context } from 'hono';
import { buildCorrectionRequest, defaultModelFor, extractLLMProvider, fallbackProviderFor, servedLLMName, callWithRetry, resolveLLMModel, shouldFallback, type LLMProvider } from '../providers/llm-provider';
import { LLMRequestError } from '../providers/llm-errors';
import { readClientInfo } from '../lib/client-info';
import { generateRequestId } from '../lib/request-id';
import { buildTranscriptUserContent, extractCorrectedText, stripCleanMarkers } from '../lib/text-processing';
import { creditsForCost, formatUsd } from '../lib/cost-calculator';
import { computeAnthropicCost, computeLLMChatCost, correctionOutputLimit, estimateCorrectionTokens } from '../lib/llm-models';
import { ANTHROPIC_WRAPPER_INSTRUCTION } from '../providers/anthropic';
import { LLM_REQUEST_TIMEOUT_CEILING_MS } from '../providers/llm-fetch';
import { MAX_POST_PROCESS_BODY_BYTES } from '../lib/constants';
import { validateContentLength } from '../lib/request-limits';
import { errorResponse, invalidContentTypeResponse } from '../lib/responses';
import { authDiagnosticsForLog } from '../middleware/auth';
import { openRequestGate } from '../middleware/request-gate';
import { deductCredits, logDeductionFailure, validateCredits } from '../middleware/credits';
import { withCreditHoldScope } from '../middleware/credit-holds';
import { logEvent } from '../lib/logging';
import { isRecord } from '../lib/utils';
import { readAccountKey } from '../lib/account-key';
import { evaluateCompletionResponse } from '../lib/llm-completion';
import { machineLabels } from '../lib/fly-machine';
import { countRepeat, readRecordingId, watchCharge } from '../lib/recording-repeat';

const MAX_TEXT_LENGTH = 100_000;
const MAX_PROMPT_LENGTH = 100_000;
const MIN_POST_PROCESS_HOLD = 1;
// The one 500 message a client sees. A failure's own text can carry an
// upstream provider's error body or a server env-var name (#2066), so it goes
// to the logs only; the client keeps the requestId to find that log line.
const LLM_FAILURE_MESSAGE = 'The language model request failed. Please try again.';

/** For a failure's log line: why the provider's account cannot pay, when that was the cause. */
function quotaExhaustedField(error: unknown): { quotaExhausted?: string } {
  return error instanceof LLMRequestError && error.quotaExhausted ? { quotaExhausted: error.quotaExhausted } : {};
}

interface PostProcessBody {
  text?: string;
  prompt?: string;
}

function rawResponseLength(raw: unknown): number | undefined {
  if (typeof raw === 'string') {
    return raw.length;
  }

  try {
    return JSON.stringify(raw).length;
  } catch {
    return undefined;
  }
}

export async function postProcessRoute(c: Context) {
  // The credit hold `validateCredits` takes is released when this returns or
  // throws, unless the deduction below took it over (#2008).
  const startTime = performance.now();
  const deadline = new AbortController();
  const timer = setTimeout(() => deadline.abort(), LLM_REQUEST_TIMEOUT_CEILING_MS);
  try {
    const signal = AbortSignal.any([c.req.raw.signal, deadline.signal]);
    return await withCreditHoldScope(() => handlePostProcess(c, startTime, signal));
  } finally {
    clearTimeout(timer);
  }
}

async function handlePostProcess(c: Context, startTime: number, signal: AbortSignal) {
  const requestId = generateRequestId();
  // A busy event loop can reach settlement before the deadline timer runs.
  const expired = () => signal.aborted || performance.now() - startTime >= LLM_REQUEST_TIMEOUT_CEILING_MS;
  const cancelled = () => errorResponse(504, 'Post-processing failed', LLM_FAILURE_MESSAGE, { requestId });
  // IP block now; auth + the per-key rate limit once the body is read.
  const gate = await openRequestGate(c, { endpoint: '/post-process' });
  if (!gate.ok) {
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: gate.reason });
    return gate.response;
  }
  logEvent(requestId, startTime, 'post_process.ip_check_done');

  // Media types are case-insensitive (RFC 9110 §8.3.1), so `Application/JSON`
  // is a JSON body too (#2326). The 400 still echoes the header as sent.
  const rawContentType = c.req.header('Content-Type') || '';
  if (!rawContentType.toLowerCase().includes('application/json')) {
    // The header is caller-supplied, so cap what reaches the log.
    logEvent(requestId, startTime, 'post_process.request_rejected', {
      reason: 'invalid_content_type',
      contentType: rawContentType.slice(0, 100),
    });
    return invalidContentTypeResponse('application/json', rawContentType);
  }

  // Size gate BEFORE parsing: `c.req.json()` buffers the whole body, and auth
  // runs only after it, so without this an anonymous caller could make the
  // machine hold up to Bun's 128 MB default per request.
  const sizeCheck = validateContentLength(c.req.header('Content-Length'), MAX_POST_PROCESS_BODY_BYTES);
  if (!sizeCheck.ok) {
    logEvent(requestId, startTime, 'post_process.request_rejected', {
      reason: sizeCheck.response.status === 413 ? 'payload_too_large' : 'invalid_content_length',
      status: sizeCheck.response.status,
      contentLength: sizeCheck.contentLength,
      maxBytes: MAX_POST_PROCESS_BODY_BYTES,
    });
    return sizeCheck.response;
  }

  let parsed: unknown;
  try {
    parsed = await c.req.json();
  } catch {
    // Never log the parse error: its message can quote the body.
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: 'invalid_json' });
    return errorResponse(400, 'Invalid JSON', 'Request body must be valid JSON');
  }
  // `null`, a number, a string or an array is valid JSON but not a body: reading
  // `body.text` off `null` would throw and surface as a 500.
  if (!isRecord(parsed) || Array.isArray(parsed)) {
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: 'body_not_object' });
    return errorResponse(400, 'Invalid JSON', 'Request body must be a JSON object');
  }
  const body: PostProcessBody = parsed;

  const text = typeof body.text === 'string' ? body.text.trim() : '';
  if (!text) {
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: 'missing_text' });
    return errorResponse(400, 'Missing field', 'Request body must include "text" field');
  }
  if (text.length > MAX_TEXT_LENGTH) {
    logEvent(requestId, startTime, 'post_process.request_rejected', {
      reason: 'text_too_long',
      textLength: text.length,
      maxLength: MAX_TEXT_LENGTH,
    });
    return errorResponse(400, 'Text too long', `Text must be ${MAX_TEXT_LENGTH} characters or less`, {
      max_length: MAX_TEXT_LENGTH,
      actual_length: text.length,
    });
  }

  const prompt = typeof body.prompt === 'string' ? body.prompt.trim() : '';
  if (!prompt) {
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: 'missing_prompt' });
    return errorResponse(400, 'Missing field', 'Request body must include "prompt" field');
  }

  const provider = extractLLMProvider(c.req.raw);
  const model = resolveLLMModel(provider, c.req.raw);

  const { clientPlatform, clientVersion } = readClientInfo(c);
  logEvent(requestId, startTime, 'post_process.request_start', {
    flyRegion: machineLabels().region,
    clientPlatform,
    clientVersion,
    provider,
    model,
    inputChars: text.length,
    promptChars: prompt.length,
  });

  // Hold for the whole input and a correction about as long as the text.
  // An oversized prompt still gets the usual 402 on a short balance, but
  // never ties up a hold or reaches an upstream even on a funded account.
  const oversizedPrompt = prompt.length > MAX_PROMPT_LENGTH;
  const userContent = buildTranscriptUserContent(text);
  const payload = buildCorrectionRequest(prompt, userContent);
  const input = estimateCorrectionTokens(prompt) + estimateCorrectionTokens(userContent);
  const output = Math.ceil(estimateCorrectionTokens(text));
  function estimateCallUsd(provider: LLMProvider, model: string) {
    if (provider === 'anthropic') {
      // The wrapper also counts towards Anthropic's long-prompt tier.
      const wrapped = input + estimateCorrectionTokens(`\n\n${ANTHROPIC_WRAPPER_INSTRUCTION}`);
      return computeAnthropicCost(model, Math.ceil(wrapped), output);
    }
    // Gemini's max_tokens covers visible output and thinking. Reserve the
    // same limit sent upstream, and allow one input token per UTF-8 byte
    // including message framing so dense prompts also fit the hold.
    const reserveGemini = provider === 'gemini' && !oversizedPrompt;
    const promptTokens = reserveGemini ? Buffer.byteLength(JSON.stringify(payload.messages)) : Math.ceil(input);
    const completionTokens = reserveGemini ? correctionOutputLimit(provider, model, userContent) : output;
    if (completionTokens === undefined) throw new Error(`llm-models: ${provider}/${model} has no maxOutputTokens`);
    return computeLLMChatCost(provider, model, {
      prompt_tokens: promptTokens, completion_tokens: completionTokens, total_tokens: promptTokens + completionTokens,
    });
  }

  // Reserve only for a model that can fit the estimated visible correction.
  function fits(provider: LLMProvider, model: string) {
    const limit = correctionOutputLimit(provider, model, userContent);
    return limit === undefined || output <= limit;
  }
  const skipPrimary = !oversizedPrompt && !fits(provider, model);
  let providerUsed = skipPrimary ? fallbackProviderFor(provider) : provider;
  let modelUsed = skipPrimary ? defaultModelFor(providerUsed) : model;
  const noFit = skipPrimary && !fits(providerUsed, modelUsed);
  const estimatedCredits = noFit ? 0 : Math.max(MIN_POST_PROCESS_HOLD, creditsForCost(estimateCallUsd(providerUsed, modelUsed)));
  let llmResponse: Awaited<ReturnType<typeof callWithRetry>> | undefined;
  let hadLeakage = false;

  // Auth, then the per-key rate limit before the credit hold (#2010).
  const admission = await gate.admitKey(
    readAccountKey((field) => parsed[field]),
    oversizedPrompt || noFit ? undefined : { credits: estimatedCredits, provisional: false },
  );
  if (!admission.ok) {
    logEvent(requestId, startTime, 'post_process.request_rejected', admission.reason === 'auth_failed'
      ? { reason: 'auth_failed', ...authDiagnosticsForLog(admission.authDiagnostics) }
      : { reason: admission.reason, status: admission.response.status });
    return admission.response;
  }
  logEvent(requestId, startTime, 'post_process.auth_done', authDiagnosticsForLog(admission.authDiagnostics));

  if (noFit) return unchargedOriginal('estimated_output_too_long');
  const creditCheck = await validateCredits(admission.auth, estimatedCredits, { hold: !oversizedPrompt });
  if (!creditCheck.ok) {
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: 'insufficient_credits' });
    return creditCheck.response;
  }
  if (oversizedPrompt) {
    logEvent(requestId, startTime, 'post_process.request_rejected', { reason: 'prompt_too_long', promptLength: prompt.length });
    return errorResponse(400, 'Prompt too long', `Shorten the prompt to ${MAX_PROMPT_LENGTH} characters or fewer.`, {
      max_length: MAX_PROMPT_LENGTH,
      actual_length: prompt.length,
    });
  }
  if (expired()) return cancelled();
  logEvent(requestId, startTime, 'post_process.credits_done');

  // A failed attempt adds no cost. A successful but leaked reply is already
  // billable, so reserve its actual cost plus the next call before retrying.
  let heldCredits = estimatedCredits;
  const coverAttempt = async (next: LLMProvider, nextModel: string, spentUsd = 0) => {
    const required = creditsForCost(spentUsd + estimateCallUsd(next, nextModel));
    if (required <= heldCredits) return;
    const check = await validateCredits(admission.auth, required);
    if (!check.ok) return check.response;
    heldCredits = required;
  };

  function fallbackFailed(error: unknown) {
    if (expired()) return cancelled();
    logEvent(requestId, startTime, 'post_process.request_fail', {
      reason: 'llm_fallback_failed',
      provider: providerUsed,
      error: error instanceof Error ? error.message : String(error),
      ...quotaExhaustedField(error),
    });
    return errorResponse(500, 'Post-processing failed', LLM_FAILURE_MESSAGE, { requestId });
  }

  if (skipPrimary) {
    logEvent(requestId, startTime, 'post_process.llm_fallback_start', { requestedProvider: provider, provider: providerUsed });
  } else {
    logEvent(requestId, startTime, 'post_process.llm_attempt_start', { provider, attempt: 1 });
  }

  try {
    // Only the fallback retries a 429 (#1568), even when it is the first call.
    llmResponse = await callWithRetry(providerUsed, payload, requestId, modelUsed, { retryRateLimit: skipPrimary, signal });
  } catch (error) {
    if (skipPrimary) return fallbackFailed(error);
    logEvent(requestId, startTime, 'post_process.llm_attempt_fail', {
      provider,
      attempt: 1,
      error: error instanceof Error ? error.message : String(error),
      ...quotaExhaustedField(error),
    });

    if (expired()) return cancelled();
    if (shouldFallback(error)) {
      providerUsed = fallbackProviderFor(provider);
      modelUsed = defaultModelFor(providerUsed);
      if (!fits(providerUsed, modelUsed)) return unchargedOriginal('estimated_output_too_long');
      const refused = await coverAttempt(providerUsed, modelUsed);
      if (expired()) return cancelled();
      if (refused) return refused;

      logEvent(requestId, startTime, 'post_process.llm_fallback_start', { requestedProvider: provider, provider: providerUsed });

      try {
        llmResponse = await callWithRetry(providerUsed, payload, requestId, modelUsed, { signal });
      } catch (fallbackError) {
        return fallbackFailed(fallbackError);
      }
    } else {
      logEvent(requestId, startTime, 'post_process.request_fail', {
        reason: 'llm_failed_no_fallback',
        provider,
        error: error instanceof Error ? error.message : String(error),
      });
      return errorResponse(500, 'Post-processing failed', LLM_FAILURE_MESSAGE, { requestId });
    }
  }

  if (expired()) return cancelled();
  logEvent(requestId, startTime, 'post_process.llm_attempt_done', {
    provider: providerUsed,
    outputChars: rawResponseLength(llmResponse.raw),
    costUsd: llmResponse.costUsd,
  });

  const charge = watchCharge(logDeductionFailure(requestId, startTime, '/post-process'));
  // Counts a repeated charge after it lands; changes nothing about it.
  const countCharge = (recorded: Promise<number>) => countRepeat({ recorded, failed: charge.failed }, {
    requestId,
    startTime,
    accountKey: admission.auth.identifier,
    recordingId: readRecordingId(c),
    operation: 'post_process',
    content: { text },
    requestedProvider: provider,
    requestedModel: model,
    answeringProvider: providerUsed,
    answeringModel: modelUsed,
    costUsd,
    clientPlatform,
    clientVersion,
  });

  let correctedText: string;
  let costUsd = llmResponse.costUsd;

  try {
    const evaluation = evaluateCompletionResponse(llmResponse.raw, text);

    if (evaluation.accepted) {
      correctedText = evaluation.text;
    } else if (evaluation.failure === 'output_limit') {
      return unchargedOriginal(evaluation.reason);
    } else if (evaluation.failure === 'prompt_leakage') {
      hadLeakage = true;
      // Recomputed only for the outputChars metric below — evaluateCompletionResponse
      // already extracted this successfully, so this call cannot throw.
      const leakedText = stripCleanMarkers(extractCorrectedText(llmResponse.raw));
      logEvent(requestId, startTime, 'post_process.prompt_leakage_detected', {
        provider: providerUsed,
        inputChars: text.length,
        outputChars: leakedText.length,
      });

      // Cerebras and Groq normally fall back to each other. After a
      // failover that hop would go straight back to the failed primary.
      const next = fallbackProviderFor(providerUsed);
      const alternateProvider = next === provider ? 'anthropic' : next;
      const alternateModel = defaultModelFor(alternateProvider);
      if (expired()) return cancelled();
      if (!fits(alternateProvider, alternateModel)) return unchargedOriginal('estimated_output_too_long');
      const refused = await coverAttempt(alternateProvider, alternateModel, costUsd);
      if (expired()) return cancelled();

      if (refused) {
        // As with a failed retry, keep the original and settle only the first reply.
        correctedText = text;
      } else {
        logEvent(requestId, startTime, 'post_process.llm_leakage_retry_start', { requestedProvider: providerUsed, provider: alternateProvider });

        try {
          const retryResponse = await callWithRetry(alternateProvider, payload, requestId, alternateModel, { signal });

          // Bill the retry the moment it succeeds, before any evaluation step
          // below can throw — otherwise a successful (and billed-by-the-provider)
          // retry's cost would be silently dropped if extraction failed.
          providerUsed = alternateProvider;
          modelUsed = alternateModel;
          costUsd += retryResponse.costUsd;

          const retryEvaluation = evaluateCompletionResponse(retryResponse.raw, text);

          if (retryEvaluation.accepted) {
            correctedText = retryEvaluation.text;
          } else if (retryEvaluation.failure === 'output_limit') {
            return unchargedOriginal(retryEvaluation.reason);
          } else if (retryEvaluation.failure === 'prompt_leakage') {
            logEvent(requestId, startTime, 'post_process.prompt_leakage_persisted', {
              provider: alternateProvider,
              fallbackToRaw: true,
            });
            correctedText = text;
          } else {
            logEvent(requestId, startTime, 'post_process.llm_incomplete', {
              provider: alternateProvider,
              state: retryEvaluation.state,
              reason: retryEvaluation.failure === 'empty_cleaned_text' ? 'empty_cleaned_text' : retryEvaluation.reason,
              fallbackToRaw: true,
            });
            correctedText = text;
          }
        } catch (retryError) {
          logEvent(requestId, startTime, 'post_process.llm_leakage_retry_fail', {
            provider: alternateProvider,
            error: retryError instanceof Error ? retryError.message : String(retryError),
            ...quotaExhaustedField(retryError),
            fallbackToRaw: true,
          });
          correctedText = text;
        }
      }
    } else {
      // incomplete_response or empty_cleaned_text: keep the
      // raw transcript without spending on an alternate-provider retry.
      logEvent(requestId, startTime, 'post_process.llm_incomplete', {
        provider: providerUsed,
        state: evaluation.state,
        reason: evaluation.failure === 'empty_cleaned_text' ? 'empty_cleaned_text' : evaluation.reason,
        fallbackToRaw: true,
      });
      correctedText = text;
    }
  } catch (extractError) {
    if (expired()) return cancelled();
    // The LLM call already succeeded (and cost us money) — bill the user
    // even though we can't return usable text.
    const failedDeduction = deductCredits(
      admission.auth,
      costUsd,
      {
        post_processing_cost_usd: costUsd,
        input_length: text.length,
        output_length: 0,
        endpoint: '/post-process',
        llm_provider: providerUsed,
      },
      { requestId, onFailure: charge.onFailure }
    );
    failedDeduction.recorded.catch(console.error);
    countCharge(failedDeduction.recorded);

    logEvent(requestId, startTime, 'post_process.request_fail', {
      reason: 'extract_failed',
      provider: providerUsed,
      costUsd,
      error: extractError instanceof Error ? extractError.message : String(extractError),
    });
    return errorResponse(500, 'Post-processing failed', LLM_FAILURE_MESSAGE, { requestId });
  }

  if (expired()) return cancelled();
  const deduction = deductCredits(
    admission.auth,
    costUsd,
    {
      post_processing_cost_usd: costUsd,
      input_length: text.length,
      output_length: correctedText.length,
      endpoint: '/post-process',
      llm_provider: providerUsed,
    },
    { requestId, onFailure: charge.onFailure }
  );
  deduction.recorded.catch(console.error);
  countCharge(deduction.recorded);
  // What was charged, capped at the hold, never this route's own pricing.
  const creditsUsed = await deduction.credits;

  return finish(correctedText, costUsd, creditsUsed);

  function unchargedOriginal(reason: string) {
    if (expired()) return cancelled();
    logEvent(requestId, startTime, 'post_process.llm_incomplete', {
      provider: providerUsed, state: 'output_limit', reason, fallbackToRaw: true, charged: false,
    });
    // A zero-dollar deduction would still charge the minimum. Let the scope
    // release any hold without settling it.
    return finish(text, 0, 0);
  }

  function finish(corrected: string, costUsd: number, creditsUsed: number) {
    const finalProvider = llmResponse ? servedLLMName(providerUsed, modelUsed) : undefined;
    logEvent(requestId, startTime, 'post_process.request_done', {
      finalProvider,
      inputChars: text.length,
      outputChars: corrected.length,
      costUsd,
      creditsUsed,
      hadLeakage,
    });

    c.header('X-Request-ID', requestId);
    if (finalProvider) c.header('X-LLM-Provider', finalProvider);
    c.header('X-Total-Cost-Usd', formatUsd(costUsd));
    c.header('X-Credits-Used', creditsUsed.toFixed(1));

    return c.json({ corrected, cost: { usd: costUsd, credits: creditsUsed } });
  }
}
