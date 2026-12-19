import { describe, expect, test } from 'bun:test';
import {
  GEMINI_TRANSCRIBE_AUDIO_TOKENS_PER_SECOND,
  computeAssemblyAISyncTranscriptionCost,
  computeAssemblyAITranscriptionCost,
  computeAzureMaiTranscriptionCost,
  computeDeepgramTranscriptionCost,
  computeElevenLabsTranscriptionCost,
  computeGeminiTranscribeCost,
  computeGeminiTranscribeLiveCost,
  computeGeminiTranscriptionCost,
  computeGoogleChirpTranscriptionCost,
  computeGroqTranscriptionCost,
  computeMistralTranscriptionCost,
  computeMetaMuseTranscriptionCost,
  computeOpenAITranscriptionCost,
  computeSonioxTranscriptionCost,
  computeXaiTranscriptionCost,
  countCjkChars,
  creditsForCost,
  estimateGeminiTranscribeOutputTokens,
  estimatePromptInputReservationUsd,
  estimateSonioxContextTokens,
  estimateUsageFromChars,
  formatUsd,
  isGroqUsage,
  roundUsd,
  usdForCredits,
  usdToCredits,
  type GroqUsage,
} from './cost-calculator';
import { computeAnthropicCost, computeLLMChatCost, LLM_PROVIDERS, type LLMProvider } from './llm-models';
import {
  getProviderDef,
  resolveModel,
  SCRIBE_V3_KEYTERMS_SURCHARGE,
  SCRIBE_V3_USD_PER_MINUTE,
  VOXTRAL_SMALL_TRANSCRIBE_3_USD_PER_MINUTE,
  VOXTRAL_MINI_TRANSCRIBE_3_USD_PER_MINUTE,
  MAI_TRANSCRIBE_2_5_USD_PER_MINUTE,
  ASSEMBLYAI_STT_3_7_USD_PER_MINUTE,
} from './stt-models';

describe('new STT provider cost functions', () => {
  test('Mistral Voxtral (default Voxtral Mini Transcribe 3) bills $0.0035/min', () => {
    expect(computeMistralTranscriptionCost(120)).toBeCloseTo(0.007, 6);
  });

  test('Meta Muse bills $0.003/min', () => {
    expect(computeMetaMuseTranscriptionCost(60)).toBeCloseTo(0.003, 6);
    expect(computeMetaMuseTranscriptionCost(120)).toBeCloseTo(0.006, 6);
  });

  test('Soniox bills the blended ~$0.10/hr rate (audio + output, no context)', () => {
    expect(computeSonioxTranscriptionCost(3600)).toBeCloseTo(0.10, 6);
  });

  test('Soniox adds the custom-context input-text token cost on top of the audio blend', () => {
    const base = computeSonioxTranscriptionCost(3600);
    // 1000 context tokens @ $3.50/1M async = +$0.0035.
    const withContext = computeSonioxTranscriptionCost(3600, 1000);
    expect(withContext).toBeCloseTo(base + 1000 * (3.50 / 1e6), 6);
    expect(withContext).toBeGreaterThan(base);
  });

  test('ElevenLabs keyterm prompting adds a +20% surcharge on base', () => {
    const base = computeElevenLabsTranscriptionCost(60);
    const withKeyterms = computeElevenLabsTranscriptionCost(60, true);
    expect(base).toBeCloseTo(0.00983, 6);
    expect(withKeyterms).toBeCloseTo(0.00983 * 1.2, 6);
  });

  test('AssemblyAI medical add-on stacks on the base model', () => {
    const base = computeAssemblyAITranscriptionCost(60, 'assemblyai-stt-3-7', false);
    const medical = computeAssemblyAITranscriptionCost(60, 'assemblyai-stt-3-7', true);
    expect(base).toBeCloseTo(0.0035, 6);
    expect(medical).toBeCloseTo(0.0060, 6); // 0.0035 + 0.0025 add-on
  });

  test('AssemblyAI keyterms add-on charges for assemblyai-stt-3-7 but is free on universal-2', () => {
    // assemblyai-stt-3-7: keyterms layers the ~$0.05/hr prompt add-on on top of base.
    const proBase = computeAssemblyAITranscriptionCost(60, 'assemblyai-stt-3-7', false, false);
    const proKeyterms = computeAssemblyAITranscriptionCost(60, 'assemblyai-stt-3-7', false, true);
    expect(proKeyterms).toBeGreaterThan(proBase);
    // 60s @ $0.05/hr = $0.05/60 ≈ $0.000833 add-on.
    expect(proKeyterms - proBase).toBeCloseTo(0.05 / 60, 6);

    // universal-2: keyterms are free/beta — must NOT be charged.
    const u2Base = computeAssemblyAITranscriptionCost(60, 'universal-2', false, false);
    const u2Keyterms = computeAssemblyAITranscriptionCost(60, 'universal-2', false, true);
    expect(u2Keyterms).toBe(u2Base);
  });

  test('OpenAI whisper-1 is duration-billed; gpt-4o is token-billed', () => {
    expect(computeOpenAITranscriptionCost('whisper-1', { durationSeconds: 60 })).toBeCloseTo(0.006, 6);

    const gpt4o = computeOpenAITranscriptionCost('gpt-4o-transcribe', {
      durationSeconds: 60, inputTokens: 1_000_000, outputTokens: 0,
    });
    expect(gpt4o).toBeCloseTo(2.50, 6); // 1M input tokens @ $2.50/1M
  });

  test('OpenAI gpt-transcribe / gpt-live-transcribe are flat per-minute billed, not token-billed', () => {
    // $0.0045/min and $0.017/min respectively — verified against OpenAI's
    // pricing docs. A large (would-be-expensive-if-token-billed) input/output
    // token count must NOT affect the bill for these two models.
    const gptTranscribe = computeOpenAITranscriptionCost('gpt-transcribe', {
      durationSeconds: 60, inputTokens: 1_000_000, outputTokens: 1_000_000,
    });
    expect(gptTranscribe).toBeCloseTo(0.0045, 6);

    const gptLiveTranscribe = computeOpenAITranscriptionCost('gpt-live-transcribe', {
      durationSeconds: 60,
    });
    expect(gptLiveTranscribe).toBeCloseTo(0.017, 6);
  });

  test('OpenAI gpt-4o-mini-transcribe-2025-12-15 bills at the mini token rates', () => {
    // The snapshot is what a gpt-4o-mini-transcribe request is aliased to, so it
    // must bill like the row it replaces, not at the dearer gpt-4o-transcribe
    // rates a plain id comparison would have fallen through to.
    const usage = { durationSeconds: 60, inputTokens: 1_000_000, outputTokens: 1_000_000 };
    const snapshot = computeOpenAITranscriptionCost('gpt-4o-mini-transcribe-2025-12-15', usage);
    expect(snapshot).toBeCloseTo(1.25 + 5.00, 6);
    expect(snapshot).toBe(computeOpenAITranscriptionCost('gpt-4o-mini-transcribe', usage));
    expect(computeOpenAITranscriptionCost('gpt-4o-mini-transcribe-2025-12-15', { durationSeconds: 60 }))
      .toBeCloseTo(0.003, 6);
  });

  test('OpenAI gpt-4o fails closed to a per-minute floor when usage is missing', () => {
    // No token counts → must NOT bill $0; falls back to duration estimate.
    const floored = computeOpenAITranscriptionCost('gpt-4o-transcribe', { durationSeconds: 60 });
    expect(floored).toBeCloseTo(0.006, 6);
    const miniFloored = computeOpenAITranscriptionCost('gpt-4o-mini-transcribe', { durationSeconds: 60 });
    expect(miniFloored).toBeCloseTo(0.003, 6);
  });

  test('Gemini bills from audio+output tokens, fails closed when usage absent', () => {
    // 1 minute of audio = 1920 audio tokens; 2.5-flash-lite audio @ $0.30/1M.
    // (2.5 Flash was the case here until its row was retired, #3009.)
    const exact = computeGeminiTranscriptionCost('gemini-2.5-flash-lite', {
      audioInputTokens: 1920, outputTokens: 0,
    });
    expect(exact).toBeCloseTo(0.000576, 6);

    // Missing usage → fall back to duration estimate (never $0).
    const floored = computeGeminiTranscriptionCost('gemini-2.5-flash-lite', {
      audioInputTokens: 0, outputTokens: 0, fallbackDurationSeconds: 60,
    });
    expect(floored).toBeCloseTo(0.000576, 6);
  });

  test('Gemini bills text-input tokens at the text rate (not $0, not the audio rate)', () => {
    // 2.5-flash-lite: audio $0.30/1M, text $0.10/1M. A vocab-heavy prompt's text
    // tokens must be charged — at the cheaper text rate, not dropped and not
    // billed as audio.
    const audioOnly = computeGeminiTranscriptionCost('gemini-2.5-flash-lite', {
      audioInputTokens: 1920, textInputTokens: 0, outputTokens: 0,
    });
    const withText = computeGeminiTranscriptionCost('gemini-2.5-flash-lite', {
      audioInputTokens: 1920, textInputTokens: 1000, outputTokens: 0,
    });
    expect(audioOnly).toBeCloseTo(0.000576, 6);
    // +1000 text tokens @ $0.10/1M = +0.0001, NOT +0.0003 (audio rate).
    expect(withText).toBeCloseTo(0.000576 + 0.0001, 7);
  });

  test('Gemini Pro applies the >200k long-context tier (input + output rates rise)', () => {
    // 3.1-pro-preview: <=200k input $2.00/1M, output $12/1M; >200k input $4.00/1M, output $18/1M.
    // (2.5 Pro was the case here until its row was retired, #3009.)
    // Prompt = audio + text; cross the 200k boundary and the whole bill switches tier.
    const under = computeGeminiTranscriptionCost('gemini-3.1-pro-preview', {
      audioInputTokens: 100_000, textInputTokens: 0, outputTokens: 1000,
    });
    expect(under).toBeCloseTo(100_000 * (2.00 / 1e6) + 1000 * (12 / 1e6), 8);

    const over = computeGeminiTranscriptionCost('gemini-3.1-pro-preview', {
      audioInputTokens: 250_000, textInputTokens: 0, outputTokens: 1000,
    });
    expect(over).toBeCloseTo(250_000 * (4.00 / 1e6) + 1000 * (18 / 1e6), 8);
    // Per-token cost is strictly higher above the threshold.
    expect(over / 251_000).toBeGreaterThan(under / 101_000);
  });

  test('Gemini flat (non-Pro) models have no long-context tier', () => {
    // 2.5-flash-lite stays at $0.30/1M audio even past 200k tokens (1M context, flat).
    const big = computeGeminiTranscriptionCost('gemini-2.5-flash-lite', {
      audioInputTokens: 300_000, textInputTokens: 0, outputTokens: 0,
    });
    expect(big).toBeCloseTo(300_000 * (0.30 / 1e6), 8);
  });

  test('estimatePromptInputReservationUsd charges token-billed providers and not others', () => {
    const prompt = 'a'.repeat(400); // ~100 tokens at 4 chars/token
    // Gemini: charged at the model's text-input rate (2.5-flash-lite $0.10/1M).
    expect(estimatePromptInputReservationUsd('gemini', 'gemini-2.5-flash-lite', prompt)).toBeCloseTo(100 * (0.10 / 1e6), 9);
    // OpenAI gpt-4o-transcribe: $2.50/1M input. mini: $1.25/1M.
    expect(estimatePromptInputReservationUsd('openai', 'gpt-4o-transcribe', prompt)).toBeCloseTo(100 * (2.50 / 1e6), 9);
    expect(estimatePromptInputReservationUsd('openai', 'gpt-4o-mini-transcribe', prompt)).toBeCloseTo(100 * (1.25 / 1e6), 9);
    expect(estimatePromptInputReservationUsd('openai', 'gpt-4o-mini-transcribe-2025-12-15', prompt)).toBeCloseTo(100 * (1.25 / 1e6), 9);
    // whisper-1, gpt-transcribe, gpt-live-transcribe are duration-billed → no prompt-token charge.
    expect(estimatePromptInputReservationUsd('openai', 'whisper-1', prompt)).toBe(0);
    expect(estimatePromptInputReservationUsd('openai', 'gpt-transcribe', prompt)).toBe(0);
    expect(estimatePromptInputReservationUsd('openai', 'gpt-live-transcribe', prompt)).toBe(0);
    // Soniox charges custom-context as async input-text tokens (~0.3 tok/char @ $3.50/1M).
    expect(estimatePromptInputReservationUsd('soniox', 'stt-async-v4', prompt))
      .toBeCloseTo(Math.ceil(prompt.length * 0.3) * (3.50 / 1e6), 9);
    // Duration-billed providers and absent prompts → 0.
    expect(estimatePromptInputReservationUsd('deepgram', 'nova-3-general', prompt)).toBe(0);
    expect(estimatePromptInputReservationUsd('mistral', undefined, prompt)).toBe(0);
    expect(estimatePromptInputReservationUsd('gemini', 'gemini-2.5-flash-lite', undefined)).toBe(0);
  });

  test('Gemini bills output tokens (which include upstream thinking tokens)', () => {
    // The adapter sums candidatesTokenCount + thoughtsTokenCount into
    // outputTokens, so the cost fn must charge for output. With output tokens
    // present the bill is strictly higher than audio-input alone.
    const withOutput = computeGeminiTranscriptionCost('gemini-3.1-pro-preview', {
      audioInputTokens: 1920, outputTokens: 1000,
    });
    const withoutOutput = computeGeminiTranscriptionCost('gemini-3.1-pro-preview', {
      audioInputTokens: 1920, outputTokens: 0,
    });
    expect(withOutput).toBeGreaterThan(withoutOutput);
  });

  // ── Gemini 3.5 Transcribe (the dedicated speech models) ───────────────────
  // These numbers come from live calls to /v1beta/interactions with the sample
  // clip: 236 audio tokens + 1 text token for 9.456 s of speech, and
  // total_output_tokens: 0 on every response.

  test('Gemini 3.5 Transcribe bills audio at 25 tok/s — NOT the LLM path 32 tok/s', () => {
    // A minute of audio is 1,500 tokens here, 1,920 on :generateContent. Billing
    // this model with the LLM constant would over-charge by 28%.
    expect(GEMINI_TRANSCRIBE_AUDIO_TOKENS_PER_SECOND).toBe(25);
    const oneMinuteAudioOnly = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 60 * GEMINI_TRANSCRIBE_AUDIO_TOKENS_PER_SECOND,
      outputTokens: 0,
    });
    expect(oneMinuteAudioOnly).toBeCloseTo(1500 * (2.00 / 1e6), 9); // $0.0030
  });

  test('the measured live response bills to ~5.3 credits/min, matching the catalog 5.5', () => {
    // Exactly what the API returned for the 9.456 s sample: 236 audio + 1 text
    // input tokens, no output tokens reported, 119-character transcript.
    const transcript = 'Hello, this is a test of HyperWhisper transcription. Let us meet on Tuesday, no, Wednesday, um, at the Kalamazoo office.';
    const outputTokens = estimateGeminiTranscribeOutputTokens(transcript);
    const costUsd = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 236, textInputTokens: 1, outputTokens,
    });

    const perMinute = costUsd * (60 / (236 / GEMINI_TRANSCRIBE_AUDIO_TOKENS_PER_SECOND));
    // cloud-stt-catalog.json's cloudTier.creditsPerMinute is 5.5 (USD/min ×
    // 1000); shared-app-classification/AGENTS.md allows ≤10% drift from what
    // this file actually bills.
    expect(perMinute * 1000).toBeGreaterThan(5.5 * 0.9);
    expect(perMinute * 1000).toBeLessThan(5.5 * 1.1);
  });

  test('output tokens are estimated from the transcript, because the API reports 0', () => {
    // ~4 chars/token, the same heuristic as the reservation/fallback estimates.
    expect(estimateGeminiTranscribeOutputTokens('')).toBe(0);
    expect(estimateGeminiTranscribeOutputTokens('a'.repeat(400))).toBe(100);

    // Billing audio alone (what reading total_output_tokens would give) is far
    // cheaper than the truth — the estimate is what stops the under-charge.
    const audioOnly = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 1500, outputTokens: 0,
    });
    const withOutput = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 1500, outputTokens: 188,
    });
    expect(withOutput).toBeGreaterThan(audioOnly);
    expect(withOutput - audioOnly).toBeCloseTo(188 * (12.00 / 1e6), 9);
  });

  test('text-input tokens bill at the same rate as audio on this endpoint', () => {
    const withText = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 1000, textInputTokens: 500, outputTokens: 0,
    });
    expect(withText).toBeCloseTo(1500 * (2.00 / 1e6), 9);
  });

  test('a missing usage object falls back to a duration estimate rather than $0', () => {
    const failClosed = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 0, outputTokens: 0, fallbackDurationSeconds: 60,
    });
    expect(failClosed).toBeGreaterThan(0);
    // Same ~$0.0053/min the token path produces for a minute of speech.
    expect(failClosed).toBeCloseTo(0.0053, 4);
  });

  test('a PARTIAL usage object falls back too — a missing AUDIO count, not a zero total', () => {
    // The shape the production caller actually produces: output tokens are
    // ESTIMATED from the transcript, so they are >= 1 on every real response and
    // the total is never zero. Keying the fallback on the total made it dead
    // code and billed a minute of speech at 24x under.
    const estimatedOutputOnly = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 0, textInputTokens: 1, outputTokens: 188, fallbackDurationSeconds: 60,
    });
    expect(estimatedOutputOnly).toBeCloseTo(0.0053, 4);

    // The fallback is a FLOOR, never a discount: a usage object that reports
    // more than the estimate keeps its own figure.
    const talkative = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 0, outputTokens: 5000, fallbackDurationSeconds: 60,
    });
    expect(talkative).toBeCloseTo(5000 * (12.00 / 1e6), 9);
  });

  test('a reported audio-token count is trusted verbatim — the fallback stays out of it', () => {
    // A real 1-second clip must not be inflated to a 10-minute size estimate.
    const measured = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 25, outputTokens: 4, fallbackDurationSeconds: 600,
    });
    expect(measured).toBeCloseTo(25 * (2.00 / 1e6) + 4 * (12.00 / 1e6), 9);
  });

  test('CJK output tokens are estimated denser than the Latin 4 chars/token', () => {
    // Gemini's tokenizer spends ~1 token per 1-1.5 Han/Kana characters. Pricing
    // Japanese at 4 chars/token under-bills the output half several times over;
    // the estimate below is a deliberate floor at 2 chars/token.
    const japanese = 'これはハイパーウィスパーの書き起こしのテストです。';
    expect(countCjkChars(japanese)).toBe(japanese.length);
    expect(estimateGeminiTranscribeOutputTokens(japanese))
      .toBe(Math.ceil(japanese.length / 2));
    expect(estimateGeminiTranscribeOutputTokens(japanese))
      .toBeGreaterThan(Math.ceil(japanese.length / 4));

    // Latin text is unchanged, and accented Latin / Cyrillic is NOT counted as
    // CJK — those tokenize close enough to the 4 chars/token figure.
    expect(estimateGeminiTranscribeOutputTokens('a'.repeat(400))).toBe(100);
    expect(countCjkChars('déjà vu, привет')).toBe(0);

    // A mixed transcript charges each script at its own ratio.
    expect(estimateGeminiTranscribeOutputTokens(`${'a'.repeat(400)}${japanese}`))
      .toBe(Math.ceil(100 + japanese.length / 2));
  });

  test('an unknown model falls back to the dearest (live) rate, never $0', () => {
    const known = computeGeminiTranscribeCost('gemini-3.5-transcribe-live', {
      audioInputTokens: 1500, outputTokens: 188,
    });
    expect(computeGeminiTranscribeCost('gemini-3.5-transcribe-vnext', {
      audioInputTokens: 1500, outputTokens: 188,
    })).toBe(known);
  });

  test('the live model is billed at its own higher rate (~1.75x)', () => {
    const live = computeGeminiTranscribeLiveCost(60);
    const prerecorded = computeGeminiTranscribeCost('gemini-3.5-transcribe', {
      audioInputTokens: 1500, outputTokens: 188,
    });
    expect(live).toBeGreaterThan(prerecorded);
    // 1,500 audio tokens at $3.50/1M + ~188 output tokens at $21.00/1M.
    expect(live).toBeCloseTo(1500 * (3.50 / 1e6) + 187.5 * (21.00 / 1e6), 6);
    // Catalog figure for the live entry is 9.6 credits/min (≤10% drift rule).
    expect(live * 1000).toBeGreaterThan(9.6 * 0.9);
    expect(live * 1000).toBeLessThan(9.6 * 1.1);
  });

  test('the live cost prefers a real transcript length when the session provides one', () => {
    const estimated = computeGeminiTranscribeLiveCost(60);
    // A near-silent minute produced almost no text — billing the per-second
    // output estimate anyway would over-charge.
    expect(computeGeminiTranscribeLiveCost(60, 8)).toBeLessThan(estimated);
    // A very talkative minute costs more than the estimate.
    expect(computeGeminiTranscribeLiveCost(60, 2000)).toBeGreaterThan(estimated);
  });

  test('the live cost never decreases as the transcript grows, and silence is the floor', () => {
    // Regression guard. Treating 0 chars as "unknown" and pricing it at the
    // ~150 wpm per-second estimate made the curve fall off a cliff at 1
    // character: 60 s billed 9.2 credits for silence and 5.3 for one letter, so
    // every session below 150 wpm cost less than saying nothing, and a stuck
    // push-to-talk minute over-billed by 74%.
    const audioOnly = 60 * 25 * (3.50 / 1e6);
    expect(computeGeminiTranscribeLiveCost(60, 0)).toBeCloseTo(audioOnly, 9);

    let previous = computeGeminiTranscribeLiveCost(60, 0);
    for (const chars of [1, 2, 3, 4, 5, 8, 40, 100, 748, 749, 750, 1000, 2000, 10_000]) {
      const cost = computeGeminiTranscribeLiveCost(60, chars);
      expect(cost).toBeGreaterThanOrEqual(previous);
      previous = cost;
    }

    // Silence is the cheapest a 60 s session can be, and specifically cheaper
    // than the same minute spoken at a normal 150 wpm.
    const spokenMinute = computeGeminiTranscribeLiveCost(60, 749);
    expect(computeGeminiTranscribeLiveCost(60, 0)).toBeLessThan(spokenMinute);
    // The omitted-argument form is the reservation estimate, and is unchanged:
    // it means "no transcript figure exists yet", not "zero characters".
    expect(computeGeminiTranscribeLiveCost(60)).toBeGreaterThan(computeGeminiTranscribeLiveCost(60, 0));
    expect(computeGeminiTranscribeLiveCost(60)).toBeCloseTo(spokenMinute, 4);
  });

  test('usdForCredits inverts usdToCredits, so a balance can clamp a charge', () => {
    expect(usdForCredits(4.6)).toBeCloseTo(0.0046, 9);
    expect(creditsForCost(usdForCredits(4.6))).toBe(4.6);
    expect(usdForCredits(0)).toBe(0);
    expect(usdForCredits(-5)).toBe(0);
    expect(usdForCredits(Number.NaN)).toBe(0);
  });

  test('gemini-transcribe reserves vocabulary tokens at the input rate', () => {
    const prompt = 'x'.repeat(400); // 100 tokens at 4 chars/token
    expect(estimatePromptInputReservationUsd('gemini-transcribe', 'gemini-3.5-transcribe', prompt))
      .toBeCloseTo(100 * (2.00 / 1e6), 9);
    expect(estimatePromptInputReservationUsd('gemini-transcribe', 'gemini-3.5-transcribe-live', prompt))
      .toBeCloseTo(100 * (3.50 / 1e6), 9);
    expect(estimatePromptInputReservationUsd('gemini-transcribe', 'gemini-3.5-transcribe', undefined)).toBe(0);
  });

  test('Groq turbo is billed at $0.04/hr, large-v3 at $0.111/hr', () => {
    // 1 hour of audio — exact rate check.
    expect(computeGroqTranscriptionCost(3600, 'whisper-large-v3-turbo')).toBeCloseTo(0.04, 6);
    expect(computeGroqTranscriptionCost(3600, 'whisper-large-v3')).toBeCloseTo(0.111, 6);
    // turbo is ~2.8x cheaper than large-v3.
    expect(computeGroqTranscriptionCost(3600, 'whisper-large-v3-turbo'))
      .toBeLessThan(computeGroqTranscriptionCost(3600, 'whisper-large-v3'));
  });

  test('Groq with no model defaults to the turbo rate', () => {
    // Omitting the model should use the turbo rate (provider default = whisper-large-v3-turbo).
    expect(computeGroqTranscriptionCost(3600)).toBeCloseTo(0.04, 6);
    expect(computeGroqTranscriptionCost(3600, undefined)).toBeCloseTo(0.04, 6);
  });

  test('Groq enforces the 10-second minimum billable floor', () => {
    // A 5-second clip is billed as if it were 10 seconds.
    const floor = computeGroqTranscriptionCost(10, 'whisper-large-v3-turbo');
    const shorter = computeGroqTranscriptionCost(5, 'whisper-large-v3-turbo');
    expect(shorter).toBe(floor);
  });
});

describe('flat per-audio-minute STT rates', () => {
  test('each duration-billed provider charges its own published rate', () => {
    // One audio minute at each provider's documented rate. These are the
    // numbers we actually pay upstream, so a silent edit here is a margin bug.
    expect(computeDeepgramTranscriptionCost(60)).toBeCloseTo(0.0055, 6);   // $0.0055/min
    expect(computeAzureMaiTranscriptionCost(60)).toBeCloseTo(0.10 / 60, 6); // $0.10/hour
    expect(computeGoogleChirpTranscriptionCost(60)).toBeCloseTo(0.016, 6); // $0.016/min
    expect(computeXaiTranscriptionCost(3600)).toBeCloseTo(0.10, 6);        // $0.10/hour
  });

  test('flat per-minute rates scale linearly with duration', () => {
    // No minimum-billable floor on these providers (unlike Groq), so half the
    // audio is half the cost and zero audio is free.
    expect(computeDeepgramTranscriptionCost(30)).toBeCloseTo(computeDeepgramTranscriptionCost(60) / 2, 6);
    expect(computeGoogleChirpTranscriptionCost(120)).toBeCloseTo(computeGoogleChirpTranscriptionCost(60) * 2, 6);
    expect(computeAzureMaiTranscriptionCost(0)).toBe(0);
  });

  test('Azure MAI bills per model, and an unknown model bills at the dearest rate', () => {
    // v2 is published at $0.10/hour (a limited-time offer); 2.5 has no separate
    // published price and bills v2's (open question for Ray).
    expect(computeAzureMaiTranscriptionCost(3600, 'mai-transcribe-2')).toBeCloseTo(0.10, 6);
    expect(computeAzureMaiTranscriptionCost(60, 'mai-transcribe-2')).toBeCloseTo(0.10 / 60, 6);
    expect(computeAzureMaiTranscriptionCost(60, 'mai-transcribe-2.5')).toBeCloseTo(MAI_TRANSCRIBE_2_5_USD_PER_MINUTE, 6);

    // Absent or unrecognised model falls back to the dearest row, so a bad
    // model string can never under-bill.
    const dearest = Math.max(...getProviderDef('azure-mai').models.map((m) => m.estimatedUsdPerMinute));
    expect(computeAzureMaiTranscriptionCost(60)).toBeCloseTo(dearest, 6);
    expect(computeAzureMaiTranscriptionCost(60, 'mai-transcribe-99')).toBeCloseTo(dearest, 6);

    // An inherited Object.prototype key is an unrecognised model, not a rate.
    // A bare index lookup returns the Object constructor for 'constructor', so
    // `?? fallback` never fires and the invoice reads NaN.
    for (const proto of ['constructor', 'toString', 'hasOwnProperty', '__proto__']) {
      expect(computeAzureMaiTranscriptionCost(60, proto)).toBeCloseTo(dearest, 6);
    }
  });

  test('every model the registry routes to azure-mai has a billing rate', () => {
    // Sibling of azure-mai.test.ts's "every model the registry routes here has
    // a wire string". That map is guarded; this one was not, so a third MAI
    // model added to `stt-models.ts` would have shipped billing silently at
    // another row's rate — the reservation would be right and the charge wrong.
    const models = getProviderDef('azure-mai').models;
    expect(models.length).toBeGreaterThan(1);
    for (const model of models) {
      // The published rate for a model the registry knows must equal the rate
      // that model reserves at, to the cent-per-hour.
      expect(computeAzureMaiTranscriptionCost(3600, model.id))
        .toBeCloseTo(model.estimatedUsdPerMinute * 60, 6);
    }
  });

  test('AssemblyAI sync bills its own $0.45/hr rate, above every async tier', () => {
    // The sync product runs only universal-3-6-pro and is priced above the
    // async tiers. Reserving at the async rate would under-bill. (AssemblyAI's
    // pricing page listed Sync at $0.30/hr in 2026-12; the code keeps 0.45 on
    // purpose pending Ray — nothing routes through sync today anyway.)
    expect(computeAssemblyAISyncTranscriptionCost(3600)).toBeCloseTo(0.45, 6);
    expect(computeAssemblyAISyncTranscriptionCost(60))
      .toBeGreaterThan(computeAssemblyAITranscriptionCost(60, 'assemblyai-stt-3-7', true, true));
  });
});

describe('credit conversion', () => {
  test('1 credit is $0.001', () => {
    expect(usdToCredits(0.001)).toBeCloseTo(1, 9);
    expect(usdToCredits(0.005)).toBeCloseTo(5, 9);
    expect(usdToCredits(1)).toBeCloseTo(1000, 9);
  });

  test('a non-positive or non-finite cost converts to 0 credits but is charged the 0.1 floor', () => {
    // A $0 / NaN / Infinity cost must never convert to 0 credits, or a broken
    // upstream usage object becomes free transcription. The plain conversion
    // agrees with usdForCredits (0 → 0); the floor is creditsForCost's alone.
    expect(usdToCredits(0)).toBe(0);
    expect(usdToCredits(-1)).toBe(0);
    expect(usdToCredits(Number.NaN)).toBe(0);
    expect(usdToCredits(Number.POSITIVE_INFINITY)).toBe(0);
    expect(creditsForCost(0)).toBe(0.1);
    expect(creditsForCost(-1)).toBe(0.1);
    expect(creditsForCost(Number.NaN)).toBe(0.1);
    expect(creditsForCost(Number.POSITIVE_INFINITY)).toBe(0.1);
  });

  test('creditsForCost rounds UP to the next tenth of a credit', () => {
    // $0.00551 = 5.51 credits → 5.6, never 5.5.
    expect(creditsForCost(0.00551)).toBeCloseTo(5.6, 9);
    // $0.00983 (one ElevenLabs minute) = 9.83 credits → 9.9.
    expect(creditsForCost(0.00983)).toBeCloseTo(9.9, 9);
  });

  test('creditsForCost leaves a value already on a tenth alone', () => {
    // The `- Number.EPSILON` in roundUpToTenth exists for this: an exact
    // 0.6/5.5 credits must not inflate to 0.7/5.6 through float dust.
    expect(creditsForCost(0.0006)).toBeCloseTo(0.6, 9);
    expect(creditsForCost(0.0055)).toBeCloseTo(5.5, 9);
  });

  test('creditsForCost floors at 0.1 credits', () => {
    expect(creditsForCost(0)).toBe(0.1);
    expect(creditsForCost(-0.5)).toBe(0.1);
    expect(creditsForCost(Number.NaN)).toBe(0.1);
    // A sub-tenth-of-a-credit cost still bills the 0.1 minimum.
    expect(creditsForCost(0.0000001)).toBe(0.1);
    expect(creditsForCost(0.0001)).toBe(0.1);
  });

  test('creditsForCost never bills less than the underlying cost', () => {
    // Property sweep across an irrational-ish step so tenth boundaries are
    // hit from both sides: credits * $0.001 must always cover the USD cost.
    for (let i = 1; i <= 5000; i++) {
      const costUsd = i * 0.0000137;
      const billedUsd = creditsForCost(costUsd) * 0.001;
      expect(billedUsd).toBeGreaterThanOrEqual(costUsd - 1e-12);
    }
  });

  test('creditsForCost is monotonic in cost', () => {
    // A more expensive transcription can never bill fewer credits.
    let previous = 0;
    for (let i = 0; i <= 400; i++) {
      const credits = creditsForCost(i * 0.00013);
      expect(credits).toBeGreaterThanOrEqual(previous);
      previous = credits;
    }
  });
});

describe('USD rounding and formatting', () => {
  test('roundUsd removes binary floating-point dust', () => {
    expect(roundUsd(0.1 + 0.2)).toBe(0.3);
    expect(roundUsd(0.0055 * 3)).toBe(0.0165);
  });

  test('roundUsd rounds at the 6th decimal', () => {
    expect(roundUsd(0.0000005)).toBe(0.000001);  // half rounds up
    expect(roundUsd(0.00000049)).toBe(0);        // below half rounds to zero
    expect(roundUsd(1.23456749)).toBe(1.234567);
  });

  test('formatUsd always emits exactly 6 decimal places', () => {
    // The value goes out on the X-Total-Cost-Usd response header, so the
    // width is part of the wire contract, not cosmetic.
    expect(formatUsd(0.006)).toBe('0.006000');
    expect(formatUsd(0)).toBe('0.000000');
    expect(formatUsd(12)).toBe('12.000000');
  });

  test('formatUsd rounds before formatting rather than truncating', () => {
    expect(formatUsd(0.1 + 0.2)).toBe('0.300000');
    expect(formatUsd(1.23456789)).toBe('1.234568');
  });
});

describe('LLM chat costs', () => {
  const usage = (prompt: number, completion: number): GroqUsage => ({
    prompt_tokens: prompt,
    completion_tokens: completion,
    total_tokens: prompt + completion,
  });

  test('Anthropic bills prompt and completion tokens at the Haiku 5.5 base rates', () => {
    // Up to 100K input tokens: $0.10/1M input, $0.50/1M output.
    expect(computeAnthropicCost('claude-haiku-5-5', 100_000, 0)).toBeCloseTo(0.01, 9);
    expect(computeAnthropicCost('claude-haiku-5-5', 0, 1_000_000)).toBeCloseTo(0.50, 6);
  });

  test('Anthropic switches the whole request to the long-prompt tier above 100K input tokens', () => {
    // Exactly 100K is still the base tier.
    expect(computeAnthropicCost('claude-haiku-5-5', 100_000, 1000)).toBeCloseTo(0.01 + 0.0005, 9);
    // Above it, EVERY token of the request bills at $0.50 / $2.50 per 1M,
    // output included, not just the tokens past the threshold.
    expect(computeAnthropicCost('claude-haiku-5-5', 110_000, 1000)).toBeCloseTo(110_000 * 0.50 / 1e6 + 1000 * 2.50 / 1e6, 9);
    // The step is at the boundary itself: one token past 100K is 5x the price.
    expect(computeAnthropicCost('claude-haiku-5-5', 100_001, 0)).toBeGreaterThan(computeAnthropicCost('claude-haiku-5-5', 100_000, 0) * 4.9);
    expect(computeAnthropicCost('claude-haiku-5-5', 1_000_000, 0)).toBeCloseTo(0.50, 6);
    expect(computeAnthropicCost('claude-haiku-5-5', 1_000_000, 1_000_000)).toBeCloseTo(3.00, 6);
  });

  test('Anthropic decides the tier from uncached input + cache write + cache read', () => {
    // 40K + 40K + 40K = 120K total input: long tier, though no one bucket passes 100K.
    const long = computeAnthropicCost('claude-haiku-5-5', 40_000, 1000, 40_000, 40_000);
    const expected = 40_000 * 0.50 / 1e6
      + 1000 * 2.50 / 1e6
      + 40_000 * 0.50 / 1e6 * 1.25
      + 40_000 * 0.50 / 1e6 * 0.10;
    expect(long).toBeCloseTo(expected, 9);
    // 30K + 30K + 30K = 90K: base tier.
    const base = computeAnthropicCost('claude-haiku-5-5', 30_000, 1000, 30_000, 30_000);
    expect(base).toBeCloseTo(30_000 * 0.10 / 1e6 + 1000 * 0.50 / 1e6 + 30_000 * 0.10 / 1e6 * 1.25 + 30_000 * 0.10 / 1e6 * 0.10, 9);
    // Output tokens never count toward the threshold.
    expect(computeAnthropicCost('claude-haiku-5-5', 1000, 500_000)).toBeCloseTo(1000 * 0.10 / 1e6 + 500_000 * 0.50 / 1e6, 9);
  });

  test('Anthropic prices cache writes at 1.25x input and cache reads at 0.10x input in both tiers', () => {
    for (const tokens of [50_000, 1_000_000]) {
      const input = computeAnthropicCost('claude-haiku-5-5', tokens, 0);
      const cacheWrite = computeAnthropicCost('claude-haiku-5-5', 0, 0, tokens, 0);
      const cacheRead = computeAnthropicCost('claude-haiku-5-5', 0, 0, 0, tokens);
      expect(cacheWrite).toBeCloseTo(input * 1.25, 6);
      expect(cacheRead).toBeCloseTo(input * 0.10, 6);
      // A cache read must be the cheapest of the three, or caching costs money.
      expect(cacheRead).toBeLessThan(input);
      expect(input).toBeLessThan(cacheWrite);
    }
  });

  test('Anthropic sums all four token buckets and defaults the cache buckets to 0', () => {
    // 1000 of each: 0.0001 + 0.0005 + 0.000125 + 0.00001.
    expect(computeAnthropicCost('claude-haiku-5-5', 1000, 1000, 1000, 1000)).toBeCloseTo(0.000735, 9);
    // Omitting the cache arguments must not add a charge.
    expect(computeAnthropicCost('claude-haiku-5-5', 1000, 1000)).toBeCloseTo(0.0006, 9);
    expect(computeAnthropicCost('claude-haiku-5-5', 1000, 1000)).toBe(computeAnthropicCost('claude-haiku-5-5', 1000, 1000, 0, 0));
  });

  test('the single-model chat providers bill their published token rates', () => {
    // Cerebras $0.35/$0.75 per 1M, Groq $0.15/$0.60, xAI Grok 4.1 Fast $1.25/$2.50.
    expect(computeLLMChatCost('cerebras', 'gpt-oss-120b', usage(1_000_000, 1_000_000))).toBeCloseTo(0.35 + 0.75, 6);
    expect(computeLLMChatCost('groq', 'openai/gpt-oss-120b', usage(1_000_000, 1_000_000))).toBeCloseTo(0.15 + 0.60, 6);
    expect(computeLLMChatCost('grok', 'grok-4.3', usage(1_000_000, 1_000_000))).toBeCloseTo(1.25 + 2.50, 6);
    // Groq GPT-OSS is the cheapest of the three on identical usage.
    expect(computeLLMChatCost('groq', 'openai/gpt-oss-120b', usage(1000, 1000))).toBeLessThan(computeLLMChatCost('cerebras', 'gpt-oss-120b', usage(1000, 1000)));
    expect(computeLLMChatCost('cerebras', 'gpt-oss-120b', usage(1000, 1000))).toBeLessThan(computeLLMChatCost('grok', 'grok-4.3', usage(1000, 1000)));
  });

  test('the formerly multi-model chat providers bill retired ids at their one row', () => {
    // OpenAI is down to one model, gpt-6-luna: its rate is pinned by the "bills
    // every id at the one gpt-6-luna rate" test in src/providers/llm-dispatch.test.ts
    // and by the catalog-parity block below. Gemini is down to 3.8 Flash: 2.5
    // Flash (#3009) and 2.5 Flash Lite (PP row dropped 2026-12-17) bill as the
    // default, like any id without a row of its own.
    expect(computeLLMChatCost('openai', 'gpt-5.6-luna', usage(1_000_000, 1_000_000)))
      .toBe(computeLLMChatCost('openai', 'gpt-6-luna', usage(1_000_000, 1_000_000)));
    expect(computeLLMChatCost('gemini', 'gemini-2.5-flash', usage(1_000_000, 1_000_000)))
      .toBe(computeLLMChatCost('gemini', 'gemini-3.8-flash', usage(1_000_000, 1_000_000)));
    expect(computeLLMChatCost('gemini', 'gemini-2.5-flash-lite', usage(1_000_000, 1_000_000)))
      .toBe(computeLLMChatCost('gemini', 'gemini-3.8-flash', usage(1_000_000, 1_000_000)));
    expect(computeLLMChatCost('mistral', 'mistral-small-latest', usage(1_000_000, 1_000_000))).toBeCloseTo(0.15 + 0.60, 6);
    // gemini-3.8-flash deliberately has NO hand-written price line here. Its
    // rate — and every other model's, including any added after it — is pinned
    // by the catalog-parity block below, which compares the two price copies to
    // each other instead of restating the numbers a third time. That matters
    // for 3.8 in particular: its $0.75/$3.75 is INTRODUCTORY and expires
    // 2026-12-31, and the 2027 update should be a two-file edit, not a four.
    // The "never billed at the 2.5-flash default rate by accident" guard that
    // used to sit here could not fail on its own (the two assertions above it
    // already pinned both values exactly, and bun:test stops at the first
    // failing expect). The real version of that guard is the per-provider
    // allowlist test in src/providers/llm-dispatch.test.ts.
  });

  test('an unknown chat model falls back to the provider default rate, never $0', () => {
    // Catalog or response-header drift must fail closed: a model id we do not
    // recognise bills at the provider default, not free.
    const tokens = usage(1_000_000, 1_000_000);
    expect(computeLLMChatCost('openai', 'gpt-9-imaginary', tokens)).toBe(computeLLMChatCost('openai', 'gpt-6-luna', tokens));
    expect(computeLLMChatCost('gemini', 'gemini-99-ultra', tokens)).toBe(computeLLMChatCost('gemini', 'gemini-3.8-flash', tokens));
    // The retired Nemo id is no longer allowlisted; old clients still sending
    // it resolve to the Mistral default rate.
    expect(computeLLMChatCost('mistral', 'open-mistral-nemo', tokens)).toBe(computeLLMChatCost('mistral', 'mistral-small-latest', tokens));
    expect(computeLLMChatCost('openai', '', tokens)).toBeGreaterThan(0);
  });

  test('zero usage costs nothing at the chat layer', () => {
    // The 0.1-credit minimum is applied later by creditsForCost, not here —
    // the raw USD figure for zero tokens is genuinely 0.
    expect(computeLLMChatCost('groq', 'openai/gpt-oss-120b', usage(0, 0))).toBe(0);
    expect(computeLLMChatCost('openai', 'gpt-6-luna', usage(0, 0))).toBe(0);
    expect(creditsForCost(computeLLMChatCost('groq', 'openai/gpt-oss-120b', usage(0, 0)))).toBe(0.1);
  });
});

// ---------------------------------------------------------------------------
// cloud-pp-catalog.json  <->  llm-models.ts price parity
//
// shared-app-classification/CLAUDE.md calls this a CRITICAL invariant:
// `pricePerMInput` / `pricePerMOutput` in that catalog are DISPLAY/estimate
// only, the registry rates in llm-models.ts are what ACTUALLY bills, and the two are
// independent copies that "silently drift if you touch only one". Until this
// block, nothing read the catalog and compared them — every price had a
// hand-written assertion that restated the number instead.
//
// Three properties this block is built for:
//
//   * GENERIC. It iterates every provider and every model the catalog ships, so
//     a model added tomorrow is covered without anyone writing a new assertion.
//   * It RESTATES NO PRICE. It asserts the two copies AGREE. A price change
//     (gemini-3.8-flash's introductory $0.75/$3.75 expires 2026-12-31) stays a
//     two-file edit — the catalog row and its llm-models.ts row — and this test
//     needs no edit at all.
//   * It goes through the EXPORTED billing entry points, not the module-private
//     rate tables, so it needs no new export and it exercises the real billing
//     path. Billing 1M input tokens yields exactly `pricePerMInput` dollars.
//     That is also what makes a MISSING registry row visible: llmModelRow falls
//     back to the provider default's row for an id it has no row for, and the
//     default's price will not equal the new model's catalog price.
//
// The catalog is read at RUNTIME rather than imported, matching the idiom in
// language-codes.test.ts: the Fly image only copies `src/`, so a static import
// of a sibling package's JSON would resolve here and not in the container.

const PP_CATALOG_PATH = `${import.meta.dir}/../../../shared-app-classification/cloud-pp-catalog.json`;

interface PpCatalogModel {
  id: string;
  pricePerMInput: number;
  pricePerMOutput: number;
}

interface PpCatalogProvider {
  id: string;
  llmProvider: string;
  models: PpCatalogModel[];
}

const ONE_M = 1_000_000;
const ONE_M_INPUT: GroqUsage = { prompt_tokens: ONE_M, completion_tokens: 0, total_tokens: ONE_M };
const ONE_M_OUTPUT: GroqUsage = { prompt_tokens: 0, completion_tokens: ONE_M, total_tokens: ONE_M };

/**
 * USD actually billed for exactly 1M input / 1M output tokens for a
 * (catalog `llmProvider`, model) pair — the registry rows in llm-models.ts
 * expressed in the catalog's own per-1M units. Undefined for a provider the
 * registry does not know.
 */
function billedPerM(provider: string, model: string): { input: number; output: number } | undefined {
  if (!(LLM_PROVIDERS as readonly string[]).includes(provider)) return undefined;
  const llmProvider = provider as LLMProvider;
  if (llmProvider === 'anthropic') {
    // The catalog lists the base (<=100K-token prompt) tier, so price 100K input
    // tokens and scale: 1M input tokens in ONE request would land in the long tier.
    return { input: computeAnthropicCost(model, ONE_M / 10, 0) * 10, output: computeAnthropicCost(model, 0, ONE_M) };
  }
  return {
    input: computeLLMChatCost(llmProvider, model, ONE_M_INPUT),
    output: computeLLMChatCost(llmProvider, model, ONE_M_OUTPUT),
  };
}

async function ppCatalogProviders(): Promise<PpCatalogProvider[]> {
  const catalog = (await Bun.file(PP_CATALOG_PATH).json()) as { providers: PpCatalogProvider[] };
  if (!Array.isArray(catalog.providers) || catalog.providers.length === 0) {
    throw new Error('cloud-pp-catalog.json has no providers — the parity test would pass vacuously');
  }
  return catalog.providers;
}

describe('cloud-pp-catalog.json price parity (the critical pricing-sync invariant)', () => {
  test('every catalog provider has a billing entry point in cost-calculator', async () => {
    const unbillable = (await ppCatalogProviders())
      .filter(provider => !billedPerM(provider.llmProvider, ''))
      .map(provider => `${provider.id} (llmProvider=${provider.llmProvider})`);
    expect(unbillable).toEqual([]);
  });

  test('every catalog model bills at exactly its catalog price', async () => {
    const catalogSays: string[] = [];
    const weBill: string[] = [];

    for (const provider of await ppCatalogProviders()) {
      if (!billedPerM(provider.llmProvider, '')) continue; // already reported by the test above
      expect(provider.models.length).toBeGreaterThan(0);
      for (const model of provider.models) {
        const billed = billedPerM(provider.llmProvider, model.id)!;
        catalogSays.push(`${provider.id}/${model.id} in=${model.pricePerMInput} out=${model.pricePerMOutput}`);
        weBill.push(`${provider.id}/${model.id} in=${billed.input} out=${billed.output}`);
      }
    }

    expect(weBill.length).toBeGreaterThan(0);
    expect(weBill).toEqual(catalogSays);
  });
});

describe('usage-object fallbacks and guards', () => {
  test('estimateUsageFromChars converts at ~4 chars per token, rounding up', () => {
    // 10 prompt chars → 3 tokens, 5 completion chars → 2 tokens.
    expect(estimateUsageFromChars(10, 5)).toEqual({
      prompt_tokens: 3,
      completion_tokens: 2,
      total_tokens: 5,
    });
    // Exact multiples do not gain a token.
    expect(estimateUsageFromChars(400, 400)).toEqual({
      prompt_tokens: 100,
      completion_tokens: 100,
      total_tokens: 200,
    });
    // A single character still costs one token.
    expect(estimateUsageFromChars(1, 0).prompt_tokens).toBe(1);
    expect(estimateUsageFromChars(0, 0)).toEqual({
      prompt_tokens: 0,
      completion_tokens: 0,
      total_tokens: 0,
    });
  });

  test('the char estimate is what makes a missing usage object bill non-zero', () => {
    // openai-compat-chat.ts feeds this estimate to computeLLMChatCost when the upstream
    // response omits `usage`. A 2000-char prompt must produce a real charge.
    const estimated = estimateUsageFromChars(2000, 800);
    expect(computeLLMChatCost('groq', 'openai/gpt-oss-120b', estimated)).toBeGreaterThan(0);
  });

  test('isGroqUsage accepts a complete numeric usage object', () => {
    expect(isGroqUsage({ prompt_tokens: 1, completion_tokens: 2, total_tokens: 3 })).toBe(true);
    // Extra fields from a newer vendor schema do not disqualify it.
    expect(isGroqUsage({ prompt_tokens: 0, completion_tokens: 0, total_tokens: 0, cached_tokens: 5 })).toBe(true);
  });

  test('isGroqUsage rejects anything that would bill $0 by accident', () => {
    expect(isGroqUsage(null)).toBe(false);
    expect(isGroqUsage(undefined)).toBe(false);
    expect(isGroqUsage('usage')).toBe(false);
    expect(isGroqUsage(42)).toBe(false);
    expect(isGroqUsage([])).toBe(false);
    expect(isGroqUsage({})).toBe(false);
    // Missing one field.
    expect(isGroqUsage({ prompt_tokens: 1, completion_tokens: 2 })).toBe(false);
    // String-typed counts (a real vendor drift) must not pass.
    expect(isGroqUsage({ prompt_tokens: '1', completion_tokens: 2, total_tokens: 3 })).toBe(false);
  });

  test('estimateSonioxContextTokens converts at ~0.3 tokens per char, rounding up', () => {
    expect(estimateSonioxContextTokens('abcdefghij')).toBe(3); // ceil(10 * 0.3)
    expect(estimateSonioxContextTokens('a')).toBe(1);          // ceil(0.3)
    expect(estimateSonioxContextTokens('')).toBe(0);
    expect(estimateSonioxContextTokens(undefined)).toBe(0);
  });

  test('the Soniox token estimate is the same one the context charge uses', () => {
    // estimatePromptInputReservationUsd('soniox', ...) must reserve exactly
    // what computeSonioxTranscriptionCost later bills for the same terms.
    const contextText = 'kubernetes, kubectl, etcd, containerd';
    const tokens = estimateSonioxContextTokens(contextText);
    const reserved = estimatePromptInputReservationUsd('soniox', 'stt-async-v4', contextText);
    const billedContext = computeSonioxTranscriptionCost(60, tokens) - computeSonioxTranscriptionCost(60, 0);
    expect(reserved).toBeCloseTo(billedContext, 9);
  });
});

// computeElevenLabsTranscriptionCost / computeMistralTranscriptionCost billed the
// DEFAULT row whatever model ran. Each provider had one Cloud row, so the bug was
// latent; the first second row (scribe_v3, voxtral-small-transcribe-3) would have
// billed at the default's rate. A probe row with a rate no real row has proves
// the requested row is the one read, independent of which rows the registry
// holds today.
describe('ElevenLabs and Mistral bill the requested model row, not the default', () => {
  function withProbeRow(
    provider: 'elevenlabs' | 'mistral',
    usdPerMinute: number,
    addOns: Record<string, unknown> | undefined,
    run: (id: string) => void,
  ): void {
    const models = getProviderDef(provider).models as unknown as Array<Record<string, unknown>>;
    const id = `probe-${provider}-billing-row`;
    models.push({
      id,
      supportsVocabulary: true,
      billing: { kind: 'perMinute', usdPerMinute },
      estimatedUsdPerMinute: usdPerMinute,
      ...(addOns ? { addOns } : {}),
    });
    try {
      run(id);
    } finally {
      models.splice(models.findIndex((m) => m.id === id), 1);
    }
  }

  test('Mistral bills the requested row', () => {
    withProbeRow('mistral', 0.5, undefined, (id) => {
      expect(computeMistralTranscriptionCost(120, id)).toBeCloseTo(1.0, 6);
    });
  });

  test('ElevenLabs bills the requested row, keyterms surcharge from that row', () => {
    const elevenDefault = getProviderDef('elevenlabs').models.find(
      (m) => m.id === getProviderDef('elevenlabs').defaultModel,
    )!;
    withProbeRow('elevenlabs', 0.5, elevenDefault.addOns as Record<string, unknown> | undefined, (id) => {
      expect(computeElevenLabsTranscriptionCost(60, false, id)).toBeCloseTo(0.5, 6);
      expect(computeElevenLabsTranscriptionCost(60, true, id)).toBeGreaterThan(0.5);
    });
  });

  test('every registry row bills at its own rate', () => {
    for (const row of getProviderDef('mistral').models) {
      expect(computeMistralTranscriptionCost(60, row.id)).toBeCloseTo(row.estimatedUsdPerMinute, 6);
    }
    for (const row of getProviderDef('elevenlabs').models) {
      expect(computeElevenLabsTranscriptionCost(60, false, row.id)).toBeCloseTo(row.estimatedUsdPerMinute, 6);
    }
  });

  test('no model, or an id with no row, still bills the default row', () => {
    expect(computeMistralTranscriptionCost(120)).toBeCloseTo(0.007, 6);
    expect(computeMistralTranscriptionCost(120, 'not-a-model')).toBeCloseTo(0.007, 6);
    expect(computeElevenLabsTranscriptionCost(60, false, 'not-a-model')).toBeCloseTo(0.00983, 6);
    expect(computeElevenLabsTranscriptionCost(60, true, undefined)).toBeCloseTo(0.00983 * 1.2, 6);
  });
});

// Rates are the PROPOSED ones pending Ray (Ask #3771). The tests read the named
// constants, so changing a rate means editing stt-models.ts and the catalog only.
describe('Cloud rows for scribe_v3 and voxtral-small-transcribe-3', () => {
  test('both ids resolve, and neither is the provider default', () => {
    for (const [provider, id] of [['elevenlabs', 'scribe_v3'], ['mistral', 'voxtral-small-transcribe-3']] as const) {
      const resolved = resolveModel(provider, id);
      expect(resolved.ok).toBe(true);
      if (resolved.ok) expect(resolved.model.id).toBe(id);
      expect(getProviderDef(provider).defaultModel).not.toBe(id);
    }
    const noModel = resolveModel('elevenlabs');
    expect(noModel.ok && noModel.model.id).toBe('scribe_v2');
    const noMistralModel = resolveModel('mistral');
    expect(noMistralModel.ok && noMistralModel.model.id).toBe('voxtral-mini-transcribe-3-0');
  });

  // roundUsd keeps 6 decimals, so compare at that precision.
  test('scribe_v3 bills its own rate, with its own keyterms surcharge', () => {
    expect(computeElevenLabsTranscriptionCost(60, false, 'scribe_v3')).toBeCloseTo(SCRIBE_V3_USD_PER_MINUTE, 6);
    expect(computeElevenLabsTranscriptionCost(60, true, 'scribe_v3'))
      .toBeCloseTo(SCRIBE_V3_USD_PER_MINUTE * (1 + SCRIBE_V3_KEYTERMS_SURCHARGE), 6);
    // scribe_v2 is untouched.
    expect(computeElevenLabsTranscriptionCost(60, false, 'scribe_v2')).toBeCloseTo(0.00983, 6);
    expect(computeElevenLabsTranscriptionCost(60, true, 'scribe_v2')).toBeCloseTo(0.00983 * 1.2, 6);
  });

  test('voxtral-small-transcribe-3 bills its own rate; Voxtral Mini 3 bills its own', () => {
    expect(computeMistralTranscriptionCost(60, 'voxtral-small-transcribe-3'))
      .toBeCloseTo(VOXTRAL_SMALL_TRANSCRIBE_3_USD_PER_MINUTE, 6);
    expect(computeMistralTranscriptionCost(60, 'voxtral-mini-transcribe-3-0'))
      .toBeCloseTo(VOXTRAL_MINI_TRANSCRIBE_3_USD_PER_MINUTE, 6);
  });
});

// 15 Dec 2026 lineup rows. Each rate must equal its cloud-stt-catalog.json
// creditsPerMinute / 1000 (the catalog the clients price from), and the
// charge must equal it too.
describe('lineup rows bill the catalog rate (cloud-stt-catalog.json parity)', () => {
  const STT_CATALOG_PATH = `${import.meta.dir}/../../../shared-app-classification/cloud-stt-catalog.json`;
  async function catalogCredits(provider: string, id: string): Promise<number> {
    const catalog = await Bun.file(STT_CATALOG_PATH).json() as {
      providers: Record<string, { sttProvider?: string; models?: Array<{ id: string; creditsPerMinute: number }> }>;
    };
    for (const p of Object.values(catalog.providers)) {
      if (p.sttProvider !== provider) continue;
      const row = p.models?.find((m) => m.id === id);
      if (row) return row.creditsPerMinute;
    }
    throw new Error(`${provider}/${id} not in cloud-stt-catalog.json`);
  }

  test('assemblyai-stt-3-7 is 3.5 credits/min, with the Pro-tier add-ons', async () => {
    expect(await catalogCredits('assemblyai', 'assemblyai-stt-3-7')).toBe(3.5);
    expect(ASSEMBLYAI_STT_3_7_USD_PER_MINUTE * 1000).toBeCloseTo(3.5, 9);
    expect(computeAssemblyAITranscriptionCost(60, 'assemblyai-stt-3-7', false, false)).toBeCloseTo(0.0035, 6);
    expect(computeAssemblyAITranscriptionCost(3600, 'assemblyai-stt-3-7', true, false)).toBeCloseTo(0.21 + 0.15, 6);
    expect(computeAssemblyAITranscriptionCost(3600, 'assemblyai-stt-3-7', false, true)).toBeCloseTo(0.21 + 0.05, 6);
  });

  test('mai-transcribe-2.5 is 1.67 credits/min', async () => {
    expect(await catalogCredits('azure-mai', 'mai-transcribe-2.5')).toBe(1.67);
    expect(Math.abs(MAI_TRANSCRIBE_2_5_USD_PER_MINUTE * 1000 - 1.67)).toBeLessThanOrEqual(0.005);
    expect(computeAzureMaiTranscriptionCost(3600, 'mai-transcribe-2.5')).toBeCloseTo(0.10, 6);
  });

  test('voxtral-mini-transcribe-3-0 is 3.5 credits/min', async () => {
    expect(await catalogCredits('mistral', 'voxtral-mini-transcribe-3-0')).toBe(3.5);
    expect(VOXTRAL_MINI_TRANSCRIBE_3_USD_PER_MINUTE * 1000).toBeCloseTo(3.5, 9);
    expect(computeMistralTranscriptionCost(60, 'voxtral-mini-transcribe-3-0')).toBeCloseTo(0.0035, 6);
  });
});
