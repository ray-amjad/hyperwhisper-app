/**
 * The names the /latency page prints, mirrored from the catalog the desktop
 * apps read.
 *
 * The source of truth is `shared-app-classification/cloud-stt-catalog.json`.
 * That file sits outside this Next.js app's build root, so it is copied here
 * rather than imported; `tests/latency-report-validation.test.ts` reads the real
 * catalog as data and fails when this copy drifts from it.
 *
 * Two names are mirrored, and they are the two the apps show:
 *
 *  - `vendorDisplayName` — the app's Provider dropdown. A row on the page is a
 *    vendor, so it is named the way the app names it. Chirp and Gemini both
 *    carry `vendor: "google"`, so the app collapses them into one **Google**
 *    row and picking a Gemini model under it is what switches the backend
 *    provider (macOS `CloudSTTCatalog.cloudTierVendorGroups` /
 *    `tierOwningModel`). The page does the same, so a visitor comparing the page
 *    against their own Provider dropdown sees one list, not two spellings of
 *    one.
 *  - a model's `displayName` — the app's Model dropdown, printed on the model
 *    rows the page shows when "Break down by model" is on.
 *
 * Names are never invented here. The page used to keep its own vendor-only
 * labels ("Microsoft MAI-Transcribe", "SpaceXAI Grok") because a provider row blends
 * every model of that provider and a label naming one model would be wrong for
 * most of the rows under it. That reasoning still holds — it is why the vendor
 * row is a vendor NAME and the model rows underneath are where models get named
 * — but the labels themselves now come from the catalog, so the page cannot
 * drift from the app by an edit in one place.
 *
 * An unmapped provider or model still renders — it shows its raw backend id — so
 * something added to the edge service appears on the page immediately, looking
 * unfinished rather than being silently dropped.
 */
export type CatalogModel = {
  /** The model id the edge service reports. Empty when the provider takes none. */
  id: string;
  displayName: string;
  isDefault?: boolean;
};

export type CatalogEntry = {
  /** Backend provider id, as stored in `stt_latency_samples.provider`. */
  sttProvider: string;
  /** Catalog `vendor` key — what collapses Chirp and Gemini into one row. */
  vendor: string;
  vendorDisplayName: string;
  /** In catalog order, which is the order the app's Model dropdown lists them. */
  models: readonly CatalogModel[];
};

/** Mirrors `cloud-stt-catalog.json`'s `providers[]`, in catalog order. */
export const STT_CATALOG: readonly CatalogEntry[] = [
  {
    sttProvider: "groq",
    vendor: "groq",
    vendorDisplayName: "Groq",
    models: [
      { id: "whisper-large-v3-turbo", displayName: "Whisper Large v3 Turbo", isDefault: true },
      { id: "whisper-large-v3", displayName: "Whisper Large v3" },
    ],
  },
  {
    sttProvider: "deepgram",
    vendor: "deepgram",
    vendorDisplayName: "Deepgram",
    models: [
      { id: "nova-3-general", displayName: "Nova 3 General", isDefault: true },
      { id: "nova-3-medical", displayName: "Nova 3 Medical" },
    ],
  },
  {
    sttProvider: "grok",
    vendor: "xai",
    vendorDisplayName: "SpaceXAI",
    models: [
      { id: "grok-voice-transcribe-2.0", displayName: "Grok Voice Transcribe 2", isDefault: true },
    ],
  },
  {
    sttProvider: "azure-mai",
    vendor: "azure",
    vendorDisplayName: "Microsoft",
    models: [
      { id: "mai-transcribe-2", displayName: "MAI-Transcribe 2", isDefault: true },
      { id: "mai-transcribe-2.5", displayName: "MAI-Transcribe 2.5" },
    ],
  },
  {
    sttProvider: "gemini-transcribe",
    vendor: "google",
    vendorDisplayName: "Google",
    models: [
      { id: "gemini-transcribe-1", displayName: "Gemini Transcribe 1", isDefault: true },
      { id: "gemini-3.5-transcribe-live", displayName: "Gemini 3.5 Transcribe Live" },
    ],
  },
  {
    sttProvider: "elevenlabs",
    vendor: "elevenlabs",
    vendorDisplayName: "ElevenLabs",
    models: [
      { id: "scribe_v2", displayName: "Scribe v2", isDefault: true },
      { id: "scribe_v3", displayName: "Scribe v3" },
    ],
  },
  {
    sttProvider: "openai",
    vendor: "openai",
    vendorDisplayName: "OpenAI",
    models: [
      { id: "gpt-transcribe", displayName: "GPT Transcribe", isDefault: true },
      { id: "gpt-live-transcribe", displayName: "GPT Live Transcribe" },
    ],
  },
  {
    sttProvider: "assemblyai",
    vendor: "assemblyai",
    vendorDisplayName: "AssemblyAI",
    models: [
      { id: "assemblyai-stt-3-7", displayName: "STT-3.7", isDefault: true },
      { id: "universal-2", displayName: "Universal-2" },
      { id: "dictation", displayName: "Dictation" },
    ],
  },
  {
    sttProvider: "mistral",
    vendor: "mistral",
    vendorDisplayName: "Mistral",
    models: [
      { id: "voxtral-mini-transcribe-3-0", displayName: "Voxtral Mini Transcribe 3", isDefault: true },
      { id: "voxtral-small-transcribe-3", displayName: "Voxtral Small Transcribe 3" },
    ],
  },
  {
    sttProvider: "soniox",
    vendor: "soniox",
    vendorDisplayName: "Soniox",
    models: [
      { id: "stt-async-v6", displayName: "Async v6", isDefault: true },
    ],
  },
  {
    sttProvider: "gemini",
    vendor: "google",
    vendorDisplayName: "Google",
    models: [
      { id: "gemini-3.8-flash", displayName: "Gemini 3.8 Flash", isDefault: true },
      { id: "gemini-3.5-flash-lite", displayName: "Gemini 3.5 Flash Lite" },
    ],
  },
  {
    sttProvider: "meta",
    vendor: "meta",
    vendorDisplayName: "Meta",
    models: [
      { id: "muse-voice-transcribe-1.0", displayName: "Muse Voice Transcribe 1", isDefault: true },
    ],
  },
];

const ENTRY_BY_PROVIDER = new Map(STT_CATALOG.map((entry) => [entry.sttProvider, entry]));

/**
 * The provider ids the ingest route stores, derived from the catalog mirror
 * rather than listed a second time.
 *
 * A hand-kept second copy drifts silently and asymmetrically: a provider added
 * to the mirror above renders on the page while every row the edge service
 * reports for it is rejected at ingest as an unknown provider, so the row stays
 * permanently empty and nothing says why. Deriving makes "these two lists match
 * 1:1" true by construction instead of by comment.
 *
 * The edge service keeps its own copy (hyperwhisper-cloud's `SttProviderId`) —
 * that one is justified: it is a different deployable across a service
 * boundary, which is exactly what the ingest is validating.
 */
export const KNOWN_PROVIDERS: readonly string[] = STT_CATALOG.map(
  (entry) => entry.sttProvider,
);

/**
 * Providers the page no longer draws, even though the window still holds their
 * rows.
 *
 * This is NOT the same as "absent from STT_CATALOG". An unmapped provider
 * renders under its raw backend id on purpose — that is how something added to
 * the edge service shows up here immediately, looking unfinished rather than
 * being silently dropped (see the file header). A RETIRED provider is the
 * opposite case: the apps dropped it, no client can select it any more, and its
 * stored rows are history. Drawing it invites a visitor to shop for a provider
 * their app does not offer, and a raw id like `google-chirp` reads as a row
 * someone forgot to finish rather than one deliberately left behind.
 *
 * Nothing is deleted. The rows stay for the retention the privacy page states,
 * WINDOW_DAYS ages them out of the aggregate on its own, and this list only
 * stops them being drawn in the meantime. Ingest already refuses new rows for
 * them, because KNOWN_PROVIDERS is derived from the catalog above.
 *
 *  - `google-chirp` — Google Cloud Speech-to-Text V2 Chirp 3. Replaced by
 *    geminiTranscribe as the Google HyperWhisper Cloud tier at catalog v8
 *    (2026-08-27); the app's picker has not offered it since.
 */
export const RETIRED_PROVIDERS: readonly string[] = ["google-chirp"];

/**
 * Models the catalog dropped while the window still holds their rows, by
 * backend provider id, each with the name the app's Model dropdown last gave it.
 *
 * Unlike a retired provider, a retired model stays on the page: its rows are
 * real measurements of that model, and this page reports what a measurement
 * WAS. So the row keeps its own line under the vendor, named as the app named
 * it, sorted after every catalogued model. It is never folded into its
 * successor's row, even when the backend now serves the old id as the new
 * model (Ray, 2026-10-18, #1978): those timings came from the old model.
 *
 * Without an entry here a retired id falls through to the unmapped case and
 * prints its raw id, which reads as a row someone forgot to finish.
 *
 *  - `grok-voice-transcribe-1.0` — removed from every catalog in #1974 (#1908);
 *    hyperwhisper-cloud aliases it to 2.0 for old app builds.
 *  - `stt-async-v5` — renamed to `stt-async-v6` in every catalog (#3030);
 *    Soniox removes v5 on 2026-12-15 and the cloud aliases it to v6.
 *  - `gemini-2.5-pro`, `gemini-2.5-flash` — their speech-to-text rows left every
 *    catalog (#3009); Google auto-routes both from 2026-12-01, and the cloud
 *    serves both as 3.8 Flash.
 *  - `gemini-2.5-flash-lite`, `gemini-3.1-pro-preview` — their speech-to-text
 *    rows left every catalog in the 2026-12-15 model review; saved modes move
 *    to 3.5 Flash Lite and 3.8 Flash. (The BYOK-only 3.1 Flash Lite and 3.6
 *    Flash rows left too, but the edge service never served them, so the
 *    window holds no rows of theirs.)
 *  - `gemini-3.5-transcribe` — replaced by Google's drop-in upgrade
 *    `gemini-transcribe-1` in the same review.
 *  - `whisper-1`, `gpt-4o-transcribe`, `gpt-4o-mini-transcribe`,
 *    `gpt-4o-mini-transcribe-2025-12-15` — dropped in the same review (OpenAI
 *    shuts them off on 2027-02-26); saved modes move to GPT Transcribe, and the
 *    cloud serves the old ids as GPT Transcribe.
 */
export const RETIRED_MODELS: Readonly<Record<string, readonly CatalogModel[]>> = {
  grok: [{ id: "grok-voice-transcribe-1.0", displayName: "Grok Voice Transcribe 1" }],
  soniox: [{ id: "stt-async-v5", displayName: "Async v5" }],
  gemini: [
    { id: "gemini-2.5-pro", displayName: "Gemini 2.5 Pro" },
    { id: "gemini-2.5-flash", displayName: "Gemini 2.5 Flash" },
    { id: "gemini-2.5-flash-lite", displayName: "Gemini 2.5 Flash Lite" },
    { id: "gemini-3.1-pro-preview", displayName: "Gemini 3.1 Pro" },
  ],
  "gemini-transcribe": [{ id: "gemini-3.5-transcribe", displayName: "Gemini 3.5 Transcribe" }],
  openai: [
    { id: "gpt-4o-transcribe", displayName: "GPT-4o Transcribe" },
    { id: "gpt-4o-mini-transcribe", displayName: "GPT-4o Mini Transcribe" },
    { id: "whisper-1", displayName: "Whisper" },
    { id: "gpt-4o-mini-transcribe-2025-12-15", displayName: "GPT-4o Mini Transcribe (2025-12-15)" },
  ],
};

function resolveRetiredModel(
  providerId: string,
  modelId: string | null,
): CatalogModel | undefined {
  if (!modelId) return undefined;
  return RETIRED_MODELS[providerId]?.find((model) => model.id === modelId);
}

/** The name the app's Provider dropdown shows for a vendor key. */
export function vendorDisplayName(vendorKey: string): string {
  const entry = STT_CATALOG.find((candidate) => candidate.vendor === vendorKey);
  return entry?.vendorDisplayName ?? vendorKey;
}

/**
 * The catalog model one stored row names. A null model and an empty one are the
 * same thing, and neither resolves: this page reports what a measurement WAS,
 * and a row that names no model cannot be given one after the fact.
 *
 * Grok is why the case is live, and why resolving is wrong here. Its endpoint
 * took no model parameter until Grok Voice Transcribe 2.0 (2026-09-19), so every
 * grok row older than that date stores null — and those rows measured 1.0, the
 * only model xAI then served. Resolving a blank to the entry's default would
 * print "Grok Voice Transcribe 2" over timings taken from a model that did not
 * exist yet, and would put a second row of that name beside the real one for as
 * long as both sit in the retained window.
 *
 * This is the opposite of what a blank means on the WIRE, where
 * `grok::resolve_model` and `hw-catalog::models::entry()` do take the default —
 * correctly, because there the question is what to send next, not what already
 * ran.
 */
function resolveModel(providerId: string, modelId: string | null): CatalogModel | undefined {
  const entry = ENTRY_BY_PROVIDER.get(providerId);
  if (!entry || !modelId) return undefined;
  return entry.models.find((model) => model.id === modelId);
}

/**
 * The label a model row carries. Named from the catalog when the row names a
 * model, and `UNREPORTED_MODEL_LABEL` when it does not — never the provider id,
 * which read as a model name in lower case beside real ones.
 */
export const UNREPORTED_MODEL_LABEL = "Model not reported";

/** The name the app's Model dropdown shows for one stored row's model. */
export function modelDisplayName(providerId: string, modelId: string | null): string {
  if (!modelId) return UNREPORTED_MODEL_LABEL;
  return (
    (resolveModel(providerId, modelId) ?? resolveRetiredModel(providerId, modelId))
      ?.displayName ?? modelId
  );
}

/**
 * Whether a stored row's model is the one a fresh pick of its VENDOR lands on.
 *
 * Scoped to the vendor, not the entry, because a row on the page is a vendor.
 * Google owns two entries and each marks a default of its own —
 * gemini-transcribe-1 and gemini-3.8-flash — but selecting Google in the app
 * lands on the vendor group's
 * first entry in catalog order and then on that entry's default
 * (`VendorGroup.defaultEntry` / `CloudSTTCatalog.defaultModel`), so exactly one
 * of the two is what a visitor would actually get. Badging both would tell them
 * a choice exists that the app never offers.
 */
export function isDefaultModel(providerId: string, modelId: string | null): boolean {
  const entry = ENTRY_BY_PROVIDER.get(providerId);
  if (!entry) return false;
  const first = STT_CATALOG.find((candidate) => candidate.vendor === entry.vendor);
  if (!first || first.sttProvider !== providerId) return false;
  const fallsBackTo = first.models.find((model) => model.isDefault) ?? first.models[0];
  return fallsBackTo !== undefined && fallsBackTo === resolveModel(providerId, modelId);
}

/**
 * Catalog position of one (provider, model) pair, used to order the model rows
 * under a vendor exactly as the app's Model dropdown orders them. A pair the
 * catalog does not know sorts last, so a model the edge service starts reporting
 * before this mirror is updated appears at the bottom of its vendor instead of
 * silently taking someone else's place. A row that names no model sorts last for
 * the same reason — it belongs under the named ones, not among them. A retired
 * model (`RETIRED_MODELS`) sits between the two: after every catalogued model,
 * before an unknown or unreported one.
 */
export function modelSortIndex(providerId: string, modelId: string | null): number {
  let index = 0;
  const resolved = resolveModel(providerId, modelId);
  for (const entry of STT_CATALOG) {
    for (const model of entry.models) {
      if (resolved && entry.sttProvider === providerId && model === resolved) return index;
      index += 1;
    }
  }
  const retired = resolveRetiredModel(providerId, modelId);
  for (const [retiredProvider, models] of Object.entries(RETIRED_MODELS)) {
    for (const model of models) {
      if (retired && retiredProvider === providerId && model === retired) return index;
      index += 1;
    }
  }
  return Number.MAX_SAFE_INTEGER;
}
