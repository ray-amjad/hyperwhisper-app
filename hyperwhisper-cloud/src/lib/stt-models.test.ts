import { describe, expect, test } from 'bun:test';
import {
  ALL_STT_PROVIDER_IDS,
  estimatedUsdPerMinute,
  fallbackChainFor,
  formatProviderName,
  getProviderDef,
  isSelfOnly,
  isValidProviderId,
  resolveModel,
  servedNameFor,
  type SttProviderId,
} from './stt-models';

describe('isValidProviderId', () => {
  test('accepts known providers (legacy + new)', () => {
    for (const id of ['deepgram', 'groq', 'openai', 'gemini', 'gemini-transcribe', 'assemblyai', 'mistral', 'soniox', 'meta']) {
      expect(isValidProviderId(id)).toBe(true);
    }
  });

  test('rejects unknown / spoofed providers', () => {
    expect(isValidProviderId('totally-made-up')).toBe(false);
    expect(isValidProviderId('')).toBe(false);
    expect(isValidProviderId('DEEPGRAM')).toBe(false); // case-sensitive; route lower-cases first
  });
});

describe('resolveModel', () => {
  test('empty request resolves to the provider default', () => {
    // Was gpt-4o-transcribe until 2026-09-11; OpenAI deprecated that id on
    // 2026-08-26, so the default must not sit on it.
    const r = resolveModel('openai', undefined);
    expect(r.ok).toBe(true);
    if (r.ok) expect(r.model.id).toBe('gpt-transcribe');

    const blank = resolveModel('openai', '   ');
    expect(blank.ok).toBe(true);
    if (blank.ok) expect(blank.model.id).toBe('gpt-transcribe');
  });

  test('no provider default is a model its vendor has deprecated', () => {
    // The OpenAI default was a deprecated id for 16 days before anyone noticed.
    // Pin the general rule, not just the one instance.
    const deprecated = new Set([
      'whisper-1', 'gpt-4o-transcribe', 'gpt-4o-mini-transcribe', 'gpt-4o-mini-transcribe-2025-12-15',
      'gemini-2.5-flash-lite', 'gemini-3.1-pro-preview', 'gemini-3.5-transcribe',
    ]);
    for (const providerId of ALL_STT_PROVIDER_IDS) {
      const { defaultModel } = getProviderDef(providerId);
      expect(
        deprecated.has(defaultModel),
        `${providerId} defaults to the deprecated model ${defaultModel}`,
      ).toBe(false);
    }
  });

  // Ray's model review (15 Dec, agreed 17 Dec 2026): every retired id, and the
  // live row an old app version that still sends it is served by. Nothing here
  // may fail closed on a saved setting.
  const RETIRED_TO_SUCCESSOR: Array<[SttProviderId, string, string]> = [
    ['openai', 'whisper-1', 'gpt-transcribe'],
    ['openai', 'gpt-4o-transcribe', 'gpt-transcribe'],
    ['openai', 'gpt-4o-mini-transcribe', 'gpt-transcribe'],
    ['openai', 'gpt-4o-mini-transcribe-2025-12-15', 'gpt-transcribe'],
    ['gemini', 'gemini-2.5-flash-lite', 'gemini-3.5-flash-lite'],
    ['gemini', 'gemini-3.1-flash-lite', 'gemini-3.5-flash-lite'],
    ['gemini', 'gemini-3.1-flash-lite-preview', 'gemini-3.5-flash-lite'],
    ['gemini', 'gemini-3.6-flash', 'gemini-3.8-flash'],
    // NOT gemini-transcribe-1: aliases are per provider, and the gemini adapter
    // would send a transcribe id to :generateContent (TRAP 1).
    ['gemini', 'gemini-3.1-pro-preview', 'gemini-3.8-flash'],
    ['gemini', 'gemini-3-flash-preview', 'gemini-3.8-flash'],
    ['gemini', 'gemini-2.5-pro', 'gemini-3.8-flash'],
    ['gemini', 'gemini-2.5-flash', 'gemini-3.8-flash'],
    ['gemini-transcribe', 'gemini-3.5-transcribe', 'gemini-transcribe-1'],
  ];

  test('each retired model id resolves to its successor, and is no row of its own', () => {
    for (const [provider, retired, successor] of RETIRED_TO_SUCCESSOR) {
      const r = resolveModel(provider, retired);
      expect(r.ok, `${provider}/${retired} must not 400`).toBe(true);
      if (r.ok) expect(r.model.id, `${provider}/${retired}`).toBe(successor);
      expect(getProviderDef(provider).models.map((m) => m.id)).not.toContain(retired);
      expect(estimatedUsdPerMinute(provider, retired)).toBe(estimatedUsdPerMinute(provider, successor));
    }
  });

  test('the OpenAI registry is exactly gpt-transcribe + gpt-live-transcribe, all retired ids aliased', () => {
    const openai = getProviderDef('openai');
    expect(openai.models.map((m) => m.id).sort()).toEqual(['gpt-live-transcribe', 'gpt-transcribe']);
    expect(openai.aliases).toEqual({
      'whisper-1': 'gpt-transcribe',
      'gpt-4o-transcribe': 'gpt-transcribe',
      'gpt-4o-mini-transcribe': 'gpt-transcribe',
      'gpt-4o-mini-transcribe-2025-12-15': 'gpt-transcribe',
    });
    // No OpenAI row is token-billed any more.
    for (const m of openai.models) expect(m.billing.kind).toBe('perMinute');
  });

  test('every alias in every provider targets a live row, and no alias key is itself a row', () => {
    // An alias whose target is not in `models` turns a working request into a
    // 400 (resolveModel fails closed on the canonical id). An alias key that is
    // also a row would silently shadow that row.
    let aliasCount = 0;
    for (const providerId of ALL_STT_PROVIDER_IDS) {
      const def = getProviderDef(providerId);
      const ids = new Set(def.models.map((m) => m.id));
      for (const [from, to] of Object.entries(def.aliases ?? {})) {
        aliasCount += 1;
        expect(ids.has(to), `${providerId} aliases ${from} to ${to}, which is not in its models`).toBe(true);
        expect(ids.has(from), `${providerId} alias key ${from} is also a live row`).toBe(false);
      }
    }
    expect(aliasCount).toBeGreaterThanOrEqual(RETIRED_TO_SUCCESSOR.length);
  });

  test('no gemini alias targets a gemini-transcribe model (TRAP 1)', () => {
    for (const to of Object.values(getProviderDef('gemini').aliases ?? {})) {
      expect(to).not.toContain('transcribe');
    }
  });

  test('rejects a model that belongs to a different provider (fail-closed)', () => {
    const r = resolveModel('openai', 'nova-3-medical');
    expect(r.ok).toBe(false);
    if (!r.ok) {
      expect(r.validModels).toContain('gpt-transcribe');
      expect(r.validModels).not.toContain('nova-3-medical');
    }
  });

  test('single-model providers resolve their one model from a blank request', () => {
    // Every client built before xAI exposed a `model` parameter (2026-09-19)
    // sends no `X-STT-Model` for grok, so this branch is the live path, not an
    // edge case.
    for (const requested of [undefined, '', '   ']) {
      const grok = resolveModel('grok', requested);
      expect(grok.ok).toBe(true);
      if (grok.ok) expect(grok.model.id).toBe('grok-voice-transcribe-2.0');
    }
  });

  test('flags preview models', () => {
    const r = resolveModel('gemini-transcribe', 'gemini-3.5-transcribe-live');
    expect(r.ok).toBe(true);
    if (r.ok) expect(r.model.isPreview).toBe(true);
    // The stable batch model is not a preview.
    const stable = resolveModel('gemini-transcribe', 'gemini-transcribe-1');
    expect(stable.ok).toBe(true);
    if (stable.ok) expect(stable.model.isPreview).toBe(false);
  });

  test('resolves the new OpenAI transcription models', () => {
    const transcribe = resolveModel('openai', 'gpt-transcribe');
    expect(transcribe.ok).toBe(true);
    if (transcribe.ok) expect(transcribe.model.id).toBe('gpt-transcribe');

    const live = resolveModel('openai', 'gpt-live-transcribe');
    expect(live.ok).toBe(true);
    if (live.ok) expect(live.model.id).toBe('gpt-live-transcribe');
  });

  test('AssemblyAI assemblyai-stt-3-7 resolves and is now the provider default', () => {
    const explicit = resolveModel('assemblyai', 'assemblyai-stt-3-7');
    expect(explicit.ok).toBe(true);
    if (explicit.ok) expect(explicit.model.id).toBe('assemblyai-stt-3-7');

    const defaulted = resolveModel('assemblyai', undefined);
    expect(defaulted.ok).toBe(true);
    if (defaulted.ok) expect(defaulted.model.id).toBe('assemblyai-stt-3-7');

    // Retired ids remain accepted only as compatibility aliases, one hop.
    for (const retired of ['universal-3-5-pro', 'universal-3-pro', 'slam-1']) {
      const legacy = resolveModel('assemblyai', retired);
      expect(legacy.ok, retired).toBe(true);
      if (legacy.ok) expect(legacy.model.id, retired).toBe('assemblyai-stt-3-7');
    }
    expect(getProviderDef('assemblyai').models.map((m) => m.id)).not.toContain('universal-3-5-pro');
  });

  test('the retired gemini-3-flash-preview id is served as gemini-3.8-flash', () => {
    const legacy = resolveModel('gemini', 'gemini-3-flash-preview');
    expect(legacy.ok).toBe(true);
    if (legacy.ok) expect(legacy.model.id).toBe('gemini-3.8-flash');
  });

  test('the deprecated gemini-2.5-pro id is served and billed as gemini-3.8-flash (#3009)', () => {
    // Google auto-routes 2.5 Pro to 3.8 Flash from 2026-12-01. Its row is gone,
    // so a shipped client still sending it is served the successor, not a 400.
    const legacy = resolveModel('gemini', 'gemini-2.5-pro');
    expect(legacy.ok).toBe(true);
    if (legacy.ok) expect(legacy.model.id).toBe('gemini-3.8-flash');
    expect(getProviderDef('gemini').models.map((m) => m.id)).not.toContain('gemini-2.5-pro');
    // The alias cannot raise the bill: the retired 2.5 Pro row reserved $0.0075/min.
    expect(estimatedUsdPerMinute('gemini', 'gemini-2.5-pro')).toBeLessThanOrEqual(0.0075);
    // 2.5 Flash went the same way (Ray, #3009): served and billed as 3.8 Flash at
    // its existing rate.
    const flash = resolveModel('gemini', 'gemini-2.5-flash');
    expect(flash.ok).toBe(true);
    if (flash.ok) expect(flash.model.id).toBe('gemini-3.8-flash');
    expect(getProviderDef('gemini').models.map((m) => m.id)).not.toContain('gemini-2.5-flash');
    expect(estimatedUsdPerMinute('gemini', 'gemini-2.5-flash')).toBe(estimatedUsdPerMinute('gemini', 'gemini-3.8-flash'));
  });

  test('the gemini registry is exactly 3.8 Flash + 3.5 Flash Lite (Dec 2026 review)', () => {
    const gemini = getProviderDef('gemini');
    expect(gemini.models.map((m) => m.id).sort()).toEqual(['gemini-3.5-flash-lite', 'gemini-3.8-flash']);
    expect(gemini.defaultModel).toBe('gemini-3.8-flash');
  });

  test('gemini-3.5-flash-lite reserves 0.0011/min and pins thinking to minimal', () => {
    const r = resolveModel('gemini', 'gemini-3.5-flash-lite');
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.model.estimatedUsdPerMinute).toBe(0.0011);
    expect(estimatedUsdPerMinute('gemini', 'gemini-3.5-flash-lite')).toBe(0.0011);
    expect(r.model.thinking).toEqual({ thinkingLevel: 'minimal' });
    expect(r.model.isPreview).toBeFalsy();
    // $0.30/1M input on every modality, $2.50/1M output.
    expect(r.model.billing).toEqual({
      kind: 'tokens', textInputPerToken: 0.30 / 1e6, audioInputPerToken: 0.30 / 1e6, outputPerToken: 2.50 / 1e6,
    });
    // The reservation covers ~1,920 audio tok/min + ~200 out tok/min.
    expect(1920 * 0.30e-6 + 200 * 2.50e-6).toBeLessThanOrEqual(0.0011);
  });

  test('the retired grok-voice-transcribe-1.0 id is served as 2.0, not a 400 (#1908)', () => {
    // xAI ended 1.0 on 2026-10-02 and reroutes it to 2.0 at the same price. A
    // shipped client can still send it as X-STT-Model.
    const legacy = resolveModel('grok', 'grok-voice-transcribe-1.0');
    expect(legacy.ok).toBe(true);
    if (legacy.ok) expect(legacy.model.id).toBe('grok-voice-transcribe-2.0');
    // It is no longer a row of its own.
    expect(getProviderDef('grok').models.map((m) => m.id)).toEqual(['grok-voice-transcribe-2.0']);
    // The alias cannot raise the bill: 1.0's retired row reserved $0.00167/min.
    expect(estimatedUsdPerMinute('grok', 'grok-voice-transcribe-1.0')).toBeLessThanOrEqual(0.00167);
  });

  test('gemini-transcribe resolves both speech models and defaults to the pre-recorded one', () => {
    expect(getProviderDef('gemini-transcribe').defaultModel).toBe('gemini-transcribe-1');
    expect(getProviderDef('gemini-transcribe').models.map((m) => m.id).sort())
      .toEqual(['gemini-3.5-transcribe-live', 'gemini-transcribe-1']);
    const defaulted = resolveModel('gemini-transcribe', undefined);
    expect(defaulted.ok).toBe(true);
    if (defaulted.ok) expect(defaulted.model.id).toBe('gemini-transcribe-1');

    const live = resolveModel('gemini-transcribe', 'gemini-3.5-transcribe-live');
    expect(live.ok).toBe(true);
    if (live.ok) expect(live.model.id).toBe('gemini-3.5-transcribe-live');

    // The LLM models belong to the `gemini` provider, not this one, and vice
    // versa — the two are different upstream endpoints (see TRAP 1 in
    // providers/gemini-transcribe.ts) and must not cross-resolve.
    expect(resolveModel('gemini-transcribe', 'gemini-2.5-flash').ok).toBe(false);
    expect(resolveModel('gemini', 'gemini-3.5-transcribe').ok).toBe(false);
    expect(resolveModel('gemini', 'gemini-transcribe-1').ok).toBe(false);
  });

  test('gemini-transcribe-1 reserves 0.0033/min at $1.25 in / $7.50 out per 1M', () => {
    const r = resolveModel('gemini-transcribe', 'gemini-transcribe-1');
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.model.estimatedUsdPerMinute).toBe(0.0033);
    expect(r.model.billing).toEqual({
      kind: 'tokens', textInputPerToken: 1.25 / 1e6, audioInputPerToken: 1.25 / 1e6, outputPerToken: 7.50 / 1e6,
    });
  });

  test('gemini-transcribe advertises real vocabulary support, unlike the Gemini LLM entry', () => {
    // `custom_vocabulary` is a first-class field on /v1beta/interactions; the
    // LLM path can only ask nicely in the prompt.
    for (const id of ['gemini-transcribe-1', 'gemini-3.5-transcribe-live']) {
      const r = resolveModel('gemini-transcribe', id);
      expect(r.ok).toBe(true);
      if (r.ok) expect(r.model.supportsVocabulary).toBe(true);
    }
    const llm = resolveModel('gemini', 'gemini-2.5-flash');
    if (llm.ok) expect(llm.model.supportsVocabulary).toBe(false);
  });

  test('Soniox stt-async-v6 resolves and is now the provider default (#3030)', () => {
    const explicit = resolveModel('soniox', 'stt-async-v6');
    expect(explicit.ok).toBe(true);
    if (explicit.ok) expect(explicit.model.id).toBe('stt-async-v6');

    const defaulted = resolveModel('soniox', undefined);
    expect(defaulted.ok).toBe(true);
    if (defaulted.ok) expect(defaulted.model.id).toBe('stt-async-v6');

    // Soniox removes v5 on 2026-12-15; v4 and v5 are both one hop to v6.
    for (const retired of ['stt-async-v4', 'stt-async-v5']) {
      const legacy = resolveModel('soniox', retired);
      expect(legacy.ok).toBe(true);
      if (legacy.ok) expect(legacy.model.id).toBe('stt-async-v6');
    }
    expect(getProviderDef('soniox').models.map((m) => m.id)).toEqual(['stt-async-v6']);
    // v6 keeps v5's price (Ray, #3030): the reservation is unchanged.
    expect(estimatedUsdPerMinute('soniox', 'stt-async-v5')).toBe(0.00167);
    expect(estimatedUsdPerMinute('soniox', 'stt-async-v6')).toBe(0.00167);
  });

  test('Meta Muse resolves only its exact batch model', () => {
    const defaulted = resolveModel('meta', undefined);
    expect(defaulted.ok).toBe(true);
    if (defaulted.ok) {
      expect(defaulted.model.id).toBe('muse-voice-transcribe-1.0');
      expect(defaulted.model.supportsVocabulary).toBe(true);
    }
    expect(resolveModel('meta', 'muse-voice-transcribe-live').ok).toBe(false);
  });

  test('ElevenLabs scribe_v1 is retired and now unresolvable (fail-closed)', () => {
    const r = resolveModel('elevenlabs', 'scribe_v1');
    expect(r.ok).toBe(false);
    if (!r.ok) {
      expect(r.validModels).not.toContain('scribe_v1');
      expect(r.validModels).toContain('scribe_v2');
    }
  });
});

// 15 Dec 2026 lineup review: universal-3-5-pro, nova-2-general/-medical,
// mai-transcribe-1.5 and voxtral-mini-latest left Cloud; STT-3.7, MAI 2.5 and
// Voxtral Mini Transcribe 3 joined. PARITY: hw-catalog model_alias.
describe('lineup change (15 Dec 2026): retired ids, aliases and new rows', () => {
  const RETIRED: Record<string, [SttProviderId, string]> = {
    'universal-3-5-pro': ['assemblyai', 'assemblyai-stt-3-7'],
    'universal-3-pro': ['assemblyai', 'assemblyai-stt-3-7'],
    'slam-1': ['assemblyai', 'assemblyai-stt-3-7'],
    'nova-2': ['deepgram', 'nova-3-general'],
    'nova-2-general': ['deepgram', 'nova-3-general'],
    'nova-2-medical': ['deepgram', 'nova-3-medical'],
    'mai-transcribe-1.5': ['azure-mai', 'mai-transcribe-2'],
    'voxtral-mini-latest': ['mistral', 'voxtral-mini-transcribe-3-0'],
  };

  test('each retired id resolves to its successor and is no longer a row', () => {
    for (const [retired, [provider, successor]] of Object.entries(RETIRED)) {
      const r = resolveModel(provider, retired);
      expect(r.ok, retired).toBe(true);
      if (r.ok) expect(r.model.id, retired).toBe(successor);
      expect(getProviderDef(provider).models.map((m) => m.id), retired).not.toContain(retired);
    }
  });

  test('no alias target is itself an alias key (one hop, never a chain)', () => {
    for (const provider of ALL_STT_PROVIDER_IDS) {
      const aliases = getProviderDef(provider).aliases ?? {};
      for (const [from, to] of Object.entries(aliases)) {
        expect(Object.hasOwn(aliases, to), `${provider}: ${from} -> ${to} lands on another alias key`).toBe(false);
      }
    }
  });

  test('no alias key is still a live row', () => {
    // OpenAI used to keep its retiring rows a release; #3216 removed them.
    for (const provider of ALL_STT_PROVIDER_IDS) {
      const ids = new Set(getProviderDef(provider).models.map((m) => m.id));
      for (const from of Object.keys(getProviderDef(provider).aliases ?? {})) {
        expect(ids.has(from), `${provider}: alias key ${from} is also a row`).toBe(false);
      }
    }
  });

  test('aliases match whole ids only: prefixes and longer ids never borrow a successor', () => {
    // `nova-2` must not swallow `nova-2-drivethru`; the Cloud has no medical
    // AssemblyAI row, so `universal-3-5-pro-medical` must 400 rather than land
    // on the non-medical successor and silently drop the domain.
    expect(resolveModel('deepgram', 'nova-2-drivethru').ok).toBe(false);
    expect(resolveModel('deepgram', 'nova-2-general-x').ok).toBe(false);
    expect(resolveModel('assemblyai', 'universal-3-5-pro-medical').ok).toBe(false);
    expect(resolveModel('assemblyai', 'universal-3-pro-medical').ok).toBe(false);
    expect(resolveModel('assemblyai', 'universal-3-6-pro').ok).toBe(false);
    expect(resolveModel('mistral', 'voxtral-mini').ok).toBe(false);
    // mai-transcribe-2 and 2.5 are distinct rows; neither resolves to the other.
    const v2 = resolveModel('azure-mai', 'mai-transcribe-2');
    const v25 = resolveModel('azure-mai', 'mai-transcribe-2.5');
    expect(v2.ok && v2.model.id).toBe('mai-transcribe-2');
    expect(v25.ok && v25.model.id).toBe('mai-transcribe-2.5');
    expect(resolveModel('azure-mai', 'mai-transcribe-1').ok).toBe(false);
  });

  test('defaults: STT-3.7 and Voxtral Mini 3 are defaults, MAI 2.5 is not', () => {
    expect(getProviderDef('assemblyai').defaultModel).toBe('assemblyai-stt-3-7');
    expect(getProviderDef('mistral').defaultModel).toBe('voxtral-mini-transcribe-3-0');
    expect(getProviderDef('azure-mai').defaultModel).toBe('mai-transcribe-2');
    expect(getProviderDef('deepgram').defaultModel).toBe('nova-3-general');
  });

  test('new rows bill their list rates (3.5 / 1.67 / 3.5 credits per minute)', () => {
    expect(estimatedUsdPerMinute('assemblyai', 'assemblyai-stt-3-7') * 1000).toBeCloseTo(3.5, 6);
    expect(estimatedUsdPerMinute('azure-mai', 'mai-transcribe-2.5') * 1000).toBeCloseTo(1.6667, 3);
    expect(estimatedUsdPerMinute('mistral', 'voxtral-mini-transcribe-3-0') * 1000).toBeCloseTo(3.5, 6);
    // STT-3.7 keeps Universal-3.5 Pro's add-ons: medical +$0.15/hr, keyterms +$0.05/hr.
    expect(estimatedUsdPerMinute('assemblyai', 'assemblyai-stt-3-7', true, false)).toBeCloseTo((0.21 + 0.15) / 60, 10);
    expect(estimatedUsdPerMinute('assemblyai', 'assemblyai-stt-3-7', false, true)).toBeCloseTo((0.21 + 0.05) / 60, 10);
  });

  test('MAI 2.5 and Voxtral Mini 3 are flagged preview; STT-3.7 is not', () => {
    const preview = (p: SttProviderId, id: string) => getProviderDef(p).models.find((m) => m.id === id)?.isPreview ?? false;
    expect(preview('azure-mai', 'mai-transcribe-2.5')).toBe(true);
    expect(preview('mistral', 'voxtral-mini-transcribe-3-0')).toBe(true);
    expect(preview('assemblyai', 'assemblyai-stt-3-7')).toBe(false);
    expect(getProviderDef('azure-mai').models.find((m) => m.id === 'mai-transcribe-2.5')?.supportsVocabulary).toBe(true);
  });
});

describe('estimatedUsdPerMinute', () => {
  test('is model-specific within a provider', () => {
    const transcribe = estimatedUsdPerMinute('openai', 'gpt-transcribe');
    const live = estimatedUsdPerMinute('openai', 'gpt-live-transcribe');
    expect(transcribe).toBeLessThan(live);
  });

  test('adds the medical add-on only for AssemblyAI', () => {
    const base = estimatedUsdPerMinute('assemblyai', 'assemblyai-stt-3-7', false);
    const medical = estimatedUsdPerMinute('assemblyai', 'assemblyai-stt-3-7', true);
    expect(medical).toBeGreaterThan(base);

    // A provider that doesn't meter medical ignores the flag.
    const deepgram = estimatedUsdPerMinute('deepgram', 'nova-3-medical', true);
    const deepgramPlain = estimatedUsdPerMinute('deepgram', 'nova-3-medical', false);
    expect(deepgram).toBe(deepgramPlain);
  });

  test('unknown model falls back to the provider dearest rate (no throw)', () => {
    expect(() => estimatedUsdPerMinute('openai', 'nonexistent-model')).not.toThrow();
    expect(estimatedUsdPerMinute('openai', 'nonexistent-model')).toBeGreaterThan(0);
  });

  test('an unknown model reserves at the dearest model, whatever the array order', () => {
    // Fail-closed for an id we cannot resolve: hold enough for the worst case.
    // This used to read `models[0]`, which quietly made array ORDER a billing
    // invariant — reordering a provider's rows could under-reserve, and an
    // under-reservation lets a request deduct more than was held for it.
    for (const provider of ALL_STT_PROVIDER_IDS) {
      const dearest = Math.max(
        ...getProviderDef(provider).models.map((model) => model.estimatedUsdPerMinute),
      );
      expect(estimatedUsdPerMinute(provider, 'no-such-model-id')).toBe(dearest);
    }
  });

  test('each Azure MAI model reserves at the rate it bills', () => {
    // The preflight REFUSES when the balance is under the estimate, so a rate
    // padded "for safety" turns affordable requests away. v2 reserved at 1.5's
    // 0.006 while billing $0.10/hr, which refused a 4-minute request from a
    // 15-credit balance that would have billed ~6.7.
    expect(estimatedUsdPerMinute('azure-mai', 'mai-transcribe-2')).toBeCloseTo(0.10 / 60, 8);
    expect(estimatedUsdPerMinute('azure-mai', 'mai-transcribe-2.5')).toBeCloseTo(0.10 / 60, 8);
    // The retired 1.5 id is served (and reserved) as v2, below its old 0.006.
    expect(estimatedUsdPerMinute('azure-mai', 'mai-transcribe-1.5')).toBeCloseTo(0.10 / 60, 8);

    // And the default a model-less request resolves to is v2's own rate, not
    // the provider's dearest — that path is `resolveModel`, not the fallback.
    expect(estimatedUsdPerMinute('azure-mai')).toBeCloseTo(0.10 / 60, 8);
  });

  test('a flat-rate row never reserves below the rate it bills', () => {
    // The reservation is derived from the row's `billing`; a row may author a
    // rounded `reserveUsdPerMinute`, but only ever upward.
    for (const provider of ALL_STT_PROVIDER_IDS) {
      for (const model of getProviderDef(provider).models) {
        const { billing } = model;
        if (billing.kind === 'tokens') continue;
        const billed = billing.kind === 'perMinute' ? billing.usdPerMinute : billing.usdPerHour / 60;
        expect(model.estimatedUsdPerMinute).toBeGreaterThanOrEqual(billed);
      }
    }
  });
});

describe('getProviderDef', () => {
  test('new proxy providers are self-only; the cheap trio + grok are not', () => {
    expect(getProviderDef('openai').selfOnly).toBe(true);
    expect(getProviderDef('assemblyai').selfOnly).toBe(true);
    expect(getProviderDef('meta').selfOnly).toBe(true);
    expect(getProviderDef('grok').selfOnly).toBe(false);
    expect(getProviderDef('deepgram').selfOnly).toBe(false);
  });

  test('async providers are flagged for the polling path', () => {
    expect(getProviderDef('assemblyai').async).toBe(true);
    expect(getProviderDef('soniox').async).toBe(true);
    expect(getProviderDef('openai').async).toBe(false);
  });
});

describe('fallbackChainFor', () => {
  // These four are the historical chains the transcribe route used to hold in
  // its own FALLBACK_CHAINS map. Pinned here so moving the policy into the
  // registry cannot quietly reorder or drop a provider.
  test('the cheap trio and grok keep their historical cross-provider chains', () => {
    expect(fallbackChainFor('deepgram')).toEqual(['deepgram', 'groq', 'elevenlabs']);
    expect(fallbackChainFor('groq')).toEqual(['groq', 'deepgram', 'elevenlabs']);
    expect(fallbackChainFor('elevenlabs')).toEqual(['elevenlabs', 'deepgram', 'groq']);
    expect(fallbackChainFor('grok')).toEqual(['grok', 'deepgram', 'groq', 'elevenlabs']);
  });

  test('every other provider is a chain of one — no silent substitution', () => {
    for (const id of ['azure-mai', 'google-chirp', 'openai', 'gemini', 'gemini-transcribe', 'assemblyai', 'mistral', 'soniox', 'meta'] as SttProviderId[]) {
      expect(fallbackChainFor(id)).toEqual([id]);
    }
  });

  test('every provider attempts itself first', () => {
    for (const id of ALL_STT_PROVIDER_IDS) {
      expect(fallbackChainFor(id)[0]).toBe(id);
    }
  });

  test('no chain repeats a provider — a repeat would bill the same upstream twice', () => {
    for (const id of ALL_STT_PROVIDER_IDS) {
      const chain = fallbackChainFor(id);
      expect(new Set(chain).size).toBe(chain.length);
    }
  });

  // The route filters its own copy (it drops ElevenLabs in a geo-blocked
  // region). That must not edit the registry for every later request the
  // machine serves.
  test('returns a fresh array the caller may mutate', () => {
    const first = fallbackChainFor('deepgram');
    first.pop();
    expect(fallbackChainFor('deepgram')).toEqual(['deepgram', 'groq', 'elevenlabs']);
  });
});

describe('isSelfOnly', () => {
  // Pinned as a set, not re-derived from the chains: asserting
  // `isSelfOnly(id) === fallbackChainFor(id).length === 1` would restate the
  // implementation and could not fail. This list is the policy itself — adding
  // a provider to a cross-provider chain, or shortening one, has to be a
  // deliberate edit here too.
  const SELF_ONLY: SttProviderId[] = [
    'azure-mai', 'google-chirp', 'openai', 'gemini', 'gemini-transcribe', 'assemblyai', 'mistral', 'soniox', 'meta',
  ];

  test('exactly the single-upstream providers are self-only', () => {
    const actual = ALL_STT_PROVIDER_IDS.filter(isSelfOnly).sort();
    expect(actual).toEqual([...SELF_ONLY].sort());
  });

  test('the cheap trio and grok keep a sibling to fall back to', () => {
    for (const id of ['deepgram', 'groq', 'elevenlabs', 'grok'] as SttProviderId[]) {
      expect(isSelfOnly(id)).toBe(false);
    }
  });

  // `selfOnly` is derived, so a def whose flag is missing would read as
  // `undefined` — which is falsy, and would silently turn every self-only 502
  // into a 429. Assert the type, not just the truthiness.
  test('every provider def carries a real boolean, never undefined', () => {
    for (const id of ALL_STT_PROVIDER_IDS) {
      expect(typeof getProviderDef(id).selfOnly).toBe('boolean');
    }
  });
});

describe('servedNameFor', () => {
  // The label a caller sees in X-STT-Provider, in the metering row and in the
  // 413 / 415 / 502 messages. Pinned as a table, not re-derived from the
  // registry: `servedNameFor(id) === getProviderDef(id).servedName ?? id`
  // restates the implementation and could not fail.
  const SERVED_NAMES: Record<SttProviderId, string> = {
    deepgram: 'deepgram',
    elevenlabs: 'elevenlabs',
    groq: 'groq',
    grok: 'xai-grok',
    'azure-mai': 'azure-mai',
    'google-chirp': 'google-chirp',
    openai: 'openai',
    gemini: 'gemini',
    'gemini-transcribe': 'gemini-transcribe',
    assemblyai: 'assemblyai',
    mistral: 'mistral',
    soniox: 'soniox',
    meta: 'meta',
  };

  test('every registered provider serves the label the clients already see', () => {
    for (const id of ALL_STT_PROVIDER_IDS) {
      expect(servedNameFor(id)).toBe(SERVED_NAMES[id]);
    }
  });

  // The route, the smoke test and the response header all read this one
  // function now, so an empty label would ship a header of "/model".
  test('never returns an empty label', () => {
    for (const id of ALL_STT_PROVIDER_IDS) {
      expect(servedNameFor(id).length).toBeGreaterThan(0);
    }
  });

  test('grok is the only provider whose label differs from its id', () => {
    const renamed = ALL_STT_PROVIDER_IDS.filter((id) => servedNameFor(id) !== id);
    expect(renamed).toEqual(['grok']);
  });
});

describe('formatProviderName', () => {
  test('appends the model that actually ran', () => {
    expect(formatProviderName('deepgram', 'nova-3-medical')).toBe('deepgram/nova-3-medical');
    expect(formatProviderName('openai', 'gpt-transcribe')).toBe('openai/gpt-transcribe');
  });

  test('uses the served label, not the provider id', () => {
    expect(formatProviderName('grok', 'grok-4')).toBe('xai-grok/grok-4');
  });

  // A caller can still reach the completion path with no model id, and the
  // label has to stand alone rather than trail a bare slash.
  test('a provider with no model id serves the label alone', () => {
    expect(formatProviderName('grok', '')).toBe('xai-grok');
    expect(formatProviderName('deepgram', '')).toBe('deepgram');
  });
});

// ONE parity block for every provider the cloud routes ↔
// shared-app-classification/cloud-stt-catalog.json. The two are hand-synced (the
// catalog is not in the Docker image, so the registry cannot import it):
//
//   * ids — a client sends a catalog `models[].id` as X-STT-Model; an id the
//     registry lacks is a fail-closed 400 (#1019 broke exactly this for gemini).
//   * default — a client with no model chosen sends the catalog `isDefault` row,
//     a client that sends none gets the registry `defaultModel`; they must agree.
//   * price — clients caption `creditsPerMinute` (credits = USD/min × 1000) and
//     the nextjs site publishes it; the cloud bills `billing`. A flat-rate row
//     must match within the catalog's rounding.
describe('cloud STT registry ↔ cloud-stt-catalog.json parity', () => {
  interface CatalogModel { id: string; isDefault: boolean; creditsPerMinute: number }
  interface CatalogProvider {
    id: string;
    sttProvider: string;
    cloudTier?: { creditsPerMinute: number } | null;
    models: CatalogModel[];
  }
  const STT_CATALOG_PATH = `${import.meta.dir}/../../../shared-app-classification/cloud-stt-catalog.json`;
  const loadCatalog = async () =>
    ((await Bun.file(STT_CATALOG_PATH).json()) as { providers: CatalogProvider[] }).providers;

  // The catalog writes credits to at most 2 decimals (0.667, 1.67, 9.83) or
  // unrounded (10.3333333333); half of the last 2-dp step covers both.
  const CREDIT_TOLERANCE = 0.005;

  // Token-billed rows have no flat per-minute USD to compare: billing comes from
  // the upstream `usage` object (rates in cost-calculator.ts) and the row only
  // authors a preflight reservation. Each one is listed by name so a NEW token
  // row (or a flat row turning into one) must be classified here on purpose.
  const TOKEN_BILLED_SKIPS: Record<string, string> = {
    'gemini/gemini-3.8-flash': 'token-billed (input + output tokens); priced per usage, not per minute',
    'gemini/gemini-3.5-flash-lite': 'token-billed (input + output tokens); 1.1 credits/min is its reservation, pinned above',
    'gemini-transcribe/gemini-transcribe-1': 'token-billed; 3.3 credits/min is pinned in cost-calculator.test.ts',
    'gemini-transcribe/gemini-3.5-transcribe-live': 'token-billed and live-only (WebSocket route); estimate tracks words, not seconds',
  };

  function flatUsdPerMinute(provider: SttProviderId, modelId: string): number | undefined {
    const row = getProviderDef(provider).models.find((m) => m.id === modelId);
    if (!row) throw new Error(`registry ${provider} has no model ${modelId}`);
    const { billing } = row;
    if (billing.kind === 'perMinute') return billing.usdPerMinute;
    if (billing.kind === 'perHour') return billing.usdPerHour / 60;
    return undefined;
  }

  test('every catalog provider is a routable registry provider', async () => {
    for (const p of await loadCatalog()) {
      expect(isValidProviderId(p.sttProvider), `${p.id} → sttProvider ${p.sttProvider}`).toBe(true);
    }
  });

  test('every catalog model id is a registry row and resolves (through its alias, if retired)', async () => {
    for (const p of await loadCatalog()) {
      const provider = p.sttProvider as SttProviderId;
      const def = getProviderDef(provider);
      for (const m of p.models) {
        expect(def.models.map((row) => row.id), `${provider}/${m.id}`).toContain(m.id);
        const r = resolveModel(provider, m.id);
        expect(r.ok, `${provider}/${m.id}`).toBe(true);
        // A retired id is served by its named replacement; every other id is
        // served as itself.
        if (r.ok) expect(r.model.id, `${provider}/${m.id}`).toBe(def.aliases?.[m.id] ?? m.id);
      }
    }
  });

  test('the registry defaultModel is the catalog isDefault row, and a blank model resolves to it', async () => {
    for (const p of await loadCatalog()) {
      const provider = p.sttProvider as SttProviderId;
      const defaults = p.models.filter((m) => m.isDefault);
      expect(defaults.map((m) => m.id), `${provider} has exactly one isDefault`).toHaveLength(1);
      expect(getProviderDef(provider).defaultModel, provider).toBe(defaults[0].id);
      const r = resolveModel(provider, undefined);
      expect(r.ok, provider).toBe(true);
      if (r.ok) expect(r.model.id, provider).toBe(defaults[0].id);
    }
  });

  test('#1019: the gemini catalog default is gemini-3.8-flash', async () => {
    const gemini = (await loadCatalog()).find((p) => p.sttProvider === 'gemini')!;
    expect(gemini.models.find((m) => m.isDefault)!.id).toBe('gemini-3.8-flash');
  });

  test('every flat-rate row bills the catalog creditsPerMinute (USD/min × 1000)', async () => {
    let checked = 0;
    for (const p of await loadCatalog()) {
      const provider = p.sttProvider as SttProviderId;
      for (const m of p.models) {
        const key = `${provider}/${m.id}`;
        const usd = flatUsdPerMinute(provider, m.id);
        if (usd === undefined) {
          expect(TOKEN_BILLED_SKIPS[key], `${key} is token-billed: add it to TOKEN_BILLED_SKIPS with a reason`).toBeDefined();
          continue;
        }
        expect(TOKEN_BILLED_SKIPS[key], `${key} is flat-rate now: drop its TOKEN_BILLED_SKIPS entry`).toBeUndefined();
        expect(Math.abs(usd * 1000 - m.creditsPerMinute), `${key}: ${usd * 1000} vs ${m.creditsPerMinute}`)
          .toBeLessThanOrEqual(CREDIT_TOLERANCE);
        checked++;
      }
    }
    // 18 flat rows today (whisper-1 left in Dec 2026); a catalog that silently
    // lost its rows must not pass.
    expect(checked).toBeGreaterThanOrEqual(18);
  });

  test('cloudTier.creditsPerMinute is the flat rate of the registry default', async () => {
    for (const p of await loadCatalog()) {
      if (!p.cloudTier) continue; // provider has no cloud-tier caption to pin
      const provider = p.sttProvider as SttProviderId;
      const def = getProviderDef(provider).defaultModel;
      const usd = flatUsdPerMinute(provider, def);
      if (usd === undefined) {
        // Token-billed default: no flat rate (see TOKEN_BILLED_SKIPS).
        expect(TOKEN_BILLED_SKIPS[`${provider}/${def}`]).toBeDefined();
        continue;
      }
      expect(Math.abs(usd * 1000 - p.cloudTier.creditsPerMinute), provider).toBeLessThanOrEqual(CREDIT_TOLERANCE);
    }
  });

  test('every TOKEN_BILLED_SKIPS entry is a real token-billed catalog row (no stale skips)', async () => {
    const catalogKeys = new Set(
      (await loadCatalog()).flatMap((p) => p.models.map((m) => `${p.sttProvider}/${m.id}`)),
    );
    for (const key of Object.keys(TOKEN_BILLED_SKIPS)) {
      expect(catalogKeys.has(key), key).toBe(true);
      const [provider, ...rest] = key.split('/');
      expect(flatUsdPerMinute(provider as SttProviderId, rest.join('/')), key).toBeUndefined();
    }
  });
});
