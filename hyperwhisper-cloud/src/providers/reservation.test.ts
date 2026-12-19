import { describe, expect, test } from 'bun:test';
import { maxReservationUsdPerMinute, type ReservationRateInput } from './reservation';
import { SYNC_DEFAULT_MODEL, couldRouteThroughSync } from './assemblyai';
import {
  estimatedUsdPerMinute,
  fallbackChainFor,
  ALL_STT_PROVIDER_IDS,
  ASSEMBLYAI_SYNC_USD_PER_MINUTE,
  getProviderDef,
} from '../lib/stt-models';

/** A long-enough clip that no provider's short-clip routing tier applies, so a
 * case can isolate the plain catalog-rate signal. */
const LONG_CLIP_SECONDS = 600;
/** Short and non-medical with an explicit language — AssemblyAI sync's target case. */
const SHORT_CLIP_SECONDS = 6;

function input(overrides: Partial<ReservationRateInput> = {}): ReservationRateInput {
  return {
    provider: 'deepgram',
    medical: false,
    hasInitialPrompt: false,
    estimatedSeconds: LONG_CLIP_SECONDS,
    ...overrides,
  };
}

describe('maxReservationUsdPerMinute — chain pricing', () => {
  test('reserves the most expensive member of the fallback chain, not the requested provider', () => {
    // Deepgram ($0.0055/min) falls back to Groq then ElevenLabs ($0.00983/min).
    // A reservation sized at Deepgram's own rate would be short if the request
    // actually lands on ElevenLabs.
    const reserved = maxReservationUsdPerMinute(input({ provider: 'deepgram' }));
    const chainRates = fallbackChainFor('deepgram').map((p) => estimatedUsdPerMinute(p));
    expect(reserved).toBe(Math.max(...chainRates));
    expect(reserved).toBeGreaterThan(estimatedUsdPerMinute('deepgram'));
  });

  test('a self-only provider reserves exactly its own catalog rate', () => {
    expect(maxReservationUsdPerMinute(input({ provider: 'azure-mai' })))
      .toBe(estimatedUsdPerMinute('azure-mai'));
  });

  test('the requested model prices the primary; siblings price at their own default', () => {
    // universal-2 is cheaper than the assemblyai-stt-3-7 default, and AssemblyAI
    // is self-only, so the requested model is the whole answer here.
    const universal2 = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'universal-2' }));
    const universal3Pro = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'assemblyai-stt-3-7' }));
    expect(universal2).toBeLessThan(universal3Pro);
    expect(universal2).toBe(estimatedUsdPerMinute('assemblyai', 'universal-2'));
  });

  test('the medical add-on applies to the primary only', () => {
    const plain = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'universal-2' }));
    const medical = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'universal-2', medical: true }));
    expect(medical).toBeGreaterThan(plain);
  });
});

describe('maxReservationUsdPerMinute — keyterm surcharge', () => {
  test('a sibling that meters keyterms is reserved for, even when the primary does not', () => {
    // Deepgram charges no surcharge, but its chain ends at ElevenLabs
    // (scribe_v2), which forwards the initial_prompt and bills +20%.
    const base = maxReservationUsdPerMinute(input({ provider: 'deepgram' }));
    const withPrompt = maxReservationUsdPerMinute(input({ provider: 'deepgram', hasInitialPrompt: true }));
    expect(withPrompt).toBeGreaterThan(base);
  });

  test('a chain whose members all ignore keyterms reserves the same with and without a prompt', () => {
    // The route used to name the metering providers itself
    // (`p === 'elevenlabs' || p === 'assemblyai'`). The flag now goes to every
    // member unconditionally, so this asserts the registry — not the caller —
    // is what scopes the add-on.
    for (const provider of ['mistral', 'azure-mai', 'google-chirp'] as const) {
      const base = maxReservationUsdPerMinute(input({ provider }));
      const withPrompt = maxReservationUsdPerMinute(input({ provider, hasInitialPrompt: true }));
      expect(withPrompt).toBe(base);
    }
  });

  test('keyterms are free on AssemblyAI universal-2 and billed on assemblyai-stt-3-7', () => {
    const u2 = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'universal-2' }));
    const u2Prompt = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'universal-2', hasInitialPrompt: true }));
    expect(u2Prompt).toBe(u2);

    const pro = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'assemblyai-stt-3-7' }));
    const proPrompt = maxReservationUsdPerMinute(input({ provider: 'assemblyai', model: 'assemblyai-stt-3-7', hasInitialPrompt: true }));
    expect(proPrompt).toBeGreaterThan(pro);
  });
});

describe('maxReservationUsdPerMinute — AssemblyAI sync premium route', () => {
  const syncEligible = { provider: 'assemblyai' as const, estimatedSeconds: SHORT_CLIP_SECONDS, language: 'en' };

  test('model-gated: a sync-shaped clip for any selectable model reserves only that model\'s async rate', () => {
    // Since 2026-12 sync runs only universal-3-6-pro and a request runs the
    // model it asked for, so no registry row can take sync and none reserves
    // the sync premium (it used to, for every row, because sync then ran
    // universal-3-5-pro whatever was requested).
    for (const model of [undefined, ...getProviderDef('assemblyai').models.map((m) => m.id)]) {
      if (model === 'dictation') continue; // its own endpoint; priced separately
      const reserved = maxReservationUsdPerMinute(input({ ...syncEligible, model }));
      expect(reserved, String(model)).toBe(estimatedUsdPerMinute('assemblyai', model));
      expect(reserved, String(model)).toBeLessThan(ASSEMBLYAI_SYNC_USD_PER_MINUTE);
    }
  });

  test('the reservation follows the adapter gate: a sync model on a sync-shaped clip reserves the sync rate', () => {
    // No row is a sync model today; this pins the retained path for a future
    // sync-capable row so it cannot under-reserve.
    const shape = { medical: false, language: 'en', estimatedSeconds: SHORT_CLIP_SECONDS };
    expect(couldRouteThroughSync({ ...shape, model: SYNC_DEFAULT_MODEL })).toBe(true);
    const reserved = maxReservationUsdPerMinute(input({ ...syncEligible, model: SYNC_DEFAULT_MODEL }));
    expect(reserved).toBeGreaterThanOrEqual(ASSEMBLYAI_SYNC_USD_PER_MINUTE);
    // And for every row the gate and the reservation agree that sync is out.
    for (const row of getProviderDef('assemblyai').models) {
      expect(couldRouteThroughSync({ ...shape, model: row.id }), row.id).toBe(false);
    }
  });

  test('a clip over the sync threshold reserves only the async catalog rate', () => {
    const reserved = maxReservationUsdPerMinute(input({
      ...syncEligible, model: 'universal-2', estimatedSeconds: 200,
    }));
    expect(reserved).toBe(estimatedUsdPerMinute('assemblyai', 'universal-2'));
    expect(reserved).toBeLessThan(ASSEMBLYAI_SYNC_USD_PER_MINUTE);
  });

  test('medical and auto/absent language both fall outside sync, so neither reserves the sync rate', () => {
    // Over-reserving here would wrongly reject a low-balance account for a
    // request that can only ever take the cheaper async path.
    const medical = maxReservationUsdPerMinute(input({ ...syncEligible, model: 'universal-2', medical: true }));
    expect(medical).toBeLessThan(ASSEMBLYAI_SYNC_USD_PER_MINUTE);

    for (const language of [undefined, 'auto', 'AUTO', '   ']) {
      const reserved = maxReservationUsdPerMinute(input({ ...syncEligible, model: 'universal-2', language }));
      expect(reserved).toBe(estimatedUsdPerMinute('assemblyai', 'universal-2'));
    }
  });

  test('a chain with no premium-route member is unaffected by a sync-shaped request', () => {
    // Deepgram's chain is deepgram/groq/elevenlabs, none of which has a premium
    // route, so a short clip must not inflate its reservation at all.
    const short = maxReservationUsdPerMinute(input({ provider: 'deepgram', estimatedSeconds: SHORT_CLIP_SECONDS, language: 'en' }));
    const long = maxReservationUsdPerMinute(input({ provider: 'deepgram' }));
    expect(short).toBe(long);
  });

  test('EVERY provider whose chain can reach AssemblyAI reserves the sync rate when that member could take sync', () => {
    // The premium route is evaluated for each chain member, not only for the
    // requested provider: fallback forwards the same audio, language and content
    // type, so a sibling reaches its own premium tier on the same terms. This
    // holds vacuously today (AssemblyAI is self-only, and its default is not a
    // sync model) and is here so that adding 'assemblyai' to another provider's
    // fallbackChain — a one-line registry edit — cannot silently under-reserve.
    for (const provider of ALL_STT_PROVIDER_IDS) {
      const reachesAssemblyAI = fallbackChainFor(provider).includes('assemblyai');
      const reserved = maxReservationUsdPerMinute(input({
        provider, estimatedSeconds: SHORT_CLIP_SECONDS, language: 'en',
      }));
      // A sibling is reached with its default model; the primary with none here.
      const memberCouldSync = couldRouteThroughSync({
        model: undefined, medical: false, language: 'en', estimatedSeconds: SHORT_CLIP_SECONDS,
      });
      if (reachesAssemblyAI && memberCouldSync) {
        expect(reserved).toBeGreaterThanOrEqual(ASSEMBLYAI_SYNC_USD_PER_MINUTE);
      }
    }
  });
});

describe('maxReservationUsdPerMinute — scribe_v3 and voxtral-small-transcribe-3 rows', () => {
  test('a request for either new row reserves at least what that row bills', () => {
    const scribeV3 = getProviderDef('elevenlabs').models.find((m) => m.id === 'scribe_v3')!;
    const surcharge = scribeV3.addOns?.keytermsSurcharge ?? 0;
    const v3PromptedRate = scribeV3.estimatedUsdPerMinute * (1 + surcharge);
    expect(maxReservationUsdPerMinute(input({ provider: 'elevenlabs', model: 'scribe_v3', hasInitialPrompt: true })))
      .toBeGreaterThanOrEqual(v3PromptedRate - 1e-12);
    expect(maxReservationUsdPerMinute(input({ provider: 'mistral', model: 'voxtral-small-transcribe-3' })))
      .toBeGreaterThanOrEqual(estimatedUsdPerMinute('mistral', 'voxtral-small-transcribe-3'));
  });

  test('a request with no model still reserves at the default rows', () => {
    expect(maxReservationUsdPerMinute(input({ provider: 'mistral' })))
      .toBe(maxReservationUsdPerMinute(input({ provider: 'mistral', model: 'voxtral-mini-transcribe-3-0' })));
    expect(maxReservationUsdPerMinute(input({ provider: 'elevenlabs' })))
      .toBe(maxReservationUsdPerMinute(input({ provider: 'elevenlabs', model: 'scribe_v2' })));
  });
});
