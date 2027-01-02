# Cross-Platform Backup Schema

This folder defines the universal backup format for HyperWhisper. macOS and Windows use this schema as the live contract for cross-platform backup compatibility; the Linux port uses the same contract and is represented by a checked-in fixture while its platform importer is implemented.

## Overview

- **Schema file**: `hyperwhisper-backup.schema.json` (JSON Schema Draft 2020-12)
- **Format**: Single `.hwbackup.json` plain JSON file
- **Schema version**: `2` (version 1 = legacy macOS-only format)
- **Examples**: `examples/` folder has sample exports from each platform, and one with password-protected keys

## How It Works

Both platforms export to the same universal JSON format. On import, each platform:
1. Detects the format (ZIP = legacy Windows `.hwbackup`, JSON with `version` = legacy macOS, JSON with `schemaVersion` = universal)
2. Reads shared fields (modes, vocabulary, settings, API keys)
3. Reads `platformExtensions.<thisPlatform>` for platform-specific fields
4. Reads `protectedKeys` on macOS only, with the user's password (see its section below)
5. Reads a foreign slice only under the rule below, and **preserves** every foreign slice for round-trip fidelity

**Shared fields** live at the top level of each object (mode, vocabulary, settings) and are portable between platforms. **Platform-specific fields** go into `platformExtensions.<platform>` at each level. When one platform imports another's backup, it reads the shared fields and its own slice, and writes every other platform's slice back out unchanged on the next export. See `examples/` for exact shapes.

**The one rule for reading a foreign slice.** A head reads a field from another platform's slice
only when that field means the same thing there, and only as a FALLBACK: its own slice is read
first, and an explicit own-slice value — `false` and `0` included — always wins. When its own slice
has no value, the head reads the foreign slices in the fixed order `macos`, `windows`, `linux`
(skipping its own) and takes the first value of the right type. A foreign slice is never written
into, and every field not listed here is carried, not read. Where the table says "whole slice", the
head treats its own slice, when present, as the complete record of those fields and reads the foreign
slice only when its own slice is absent or unreadable (not a JSON object, or it does not deserialize):
Windows omits a null field on export, so a missing key in a readable own slice means "none", and
reading through it would bring a stale preserved value back. An unreadable own slice holds no record,
so the peer's values beat the defaults.

**One exception: the newer .NET slice wins (#1716).** When a mode holds a readable `windows` AND a
readable `linux` slice, the slice with the strictly newer `modifiedDate` is the whole record of the
per-mode fields both .NET heads share (the second row below, plus `enableScreenOCR`), whichever
head is importing. Each head preserves the other's slice unchanged, so after a Windows → Linux (edit)
→ Windows trip the file holds the edit in `linux` and the OLD values in the preserved `windows`
slice; without this rule Windows restored the old values. A tie, or a missing `modifiedDate` on
either side, keeps the own slice, so an unedited trip restores exactly what it did before. A date
with no offset is read as UTC (both heads store UTC). macOS never takes part: it writes none of
these fields.

The same rule covers `cloudAccuracyTier`, `cloudPostProcessingModel` and `localPostProcessingModel`
(#1747), which Linux writes only at the TOP level and Windows writes at the top level AND in its
`windows` slice, where the slice value overrides the top-level one (the core fold,
`normalize_universal_mode_value`, for the first two). When the `linux` slice wins — a newer
`modifiedDate` on Windows; any readable `linux` slice the `windows` slice does not beat on Linux —
each head reads these three from the top level and ignores the `windows` slice's copies (it hands
the core the mode without that slice). When the `windows` slice wins — or is the only readable
slice — its copies still override, on both heads: the core fold reads the first two, and each head
reads `localPostProcessingModel` from that slice itself, else from the top level.
The fields read this way today:

| Field | Read by | Foreign source |
|---|---|---|
| per-mode `enableScreenOCR` | macOS, Windows, Linux | every other head's per-mode slice, same name (#1481, #1498) |
| per-mode `customVocabulary`, `localEngine`, `localParakeetModel`, `providerType`, `modelType`, `isSystemProvided`, `createdDate`, `modifiedDate` | Windows, Linux | the other .NET head's per-mode slice (`linux` for Windows, `windows` for Linux), same names; whole slice, when the mode has no readable own slice OR the peer slice's `modifiedDate` is newer (#1716). macOS writes none of them (#1712) |
| `soundEffectsVolume` (settings) | Linux | `platformExtensions.macos.settings.audio.soundEffectsVolume` |
| `customEndpoints` (settings) | Linux | `platformExtensions.windows.settings.customEndpoints`, only when the file has no `linux.settings` object at all |

> **Current cross-platform reality (as of 2026-06).** BOTH platforms now read/write the **full**
> universal v2 format — settings, modes, and vocabulary. The mapping tables below describe a live
> code path on each side: **all three platforms now build the `settings` block in the Rust shared
> core's `hw-backup` adapter** (macOS through its 7→5 category map, Windows and Linux through the
> flat `(native, universal)` pairs tables below). Modes and vocabulary are still mapped natively on
> each head, apart from the shared cloud-routing normalization. macOS's full universal
> export/import ships behind the `backup.useUniversalV2Export` flag (default OFF) while it beds in; a
> **vocabulary-only** `.hwbackup.json` (only the `vocabulary` key present — see
> `examples/vocab-only.hwbackup.json`) remains the always-on, flag-independent interchange unit, and
> on import each platform merges words by `word` (case-insensitive — never a wipe).

<important if="you are adding or modifying a setting, or editing the settings field-mapping tables">

Settings use a grouped structure. Platform-specific settings go into `platformExtensions.<platform>.settings`.

The macOS extension blob is **category-keyed**: macOS-only settings are nested under
`platformExtensions.macos.settings.{audio,general,storage,advanced,shortcuts,aiModel}`, each holding
only that category's macOS-only keys (the promoted cross-platform keys below are excluded). On import
every key routes home by its recorded category — there is no per-key allowlist, so a NEW macOS-only
key automatically round-trips into the correct category instead of drifting. See
`examples/macos-export.hwbackup.json` for the exact shape, and `shared-core-rs/crates/hw-backup`
(`mapping.rs`: `macos_settings_to_universal` / `universal_to_macos_settings`) for the adapter.

**All three platforms build this block in the shared core** (`hw-backup` `mapping.rs`). macOS uses
the 7→5 category adapter above. Windows and Linux use flat adapters driven by `(native, universal)`
PAIRS tables, because their native settings are flat:

| Universal category | Windows table | Linux table |
|---|---|---|
| `general` | `WINDOWS_GENERAL_PAIRS` | `LINUX_GENERAL_PAIRS` |
| `textOutput` | `WINDOWS_TEXT_OUTPUT_PAIRS` | `LINUX_TEXT_OUTPUT_PAIRS` |
| `storage` | `WINDOWS_STORAGE_PAIRS` | `LINUX_STORAGE_PAIRS` |
| `streaming` | `WINDOWS_STREAMING_PAIRS` | `LINUX_STREAMING_PAIRS` |
| `advanced` | `WINDOWS_ADVANCED_PAIRS` | `LINUX_ADVANCED_PAIRS` |

Windows needs PAIRS rather than macOS's bare key list because its native names diverge
(`pasteResultText` ← `AutoPasteEnabled`, and all six `Streaming*`) and `settings.json` is
**PascalCase** — `SettingsService.Save()` uses a plain `JsonSerializerOptions` with no naming policy.
Windows' native values reach the core through `SettingsService.BuildBackupSettingsSnapshot()`, which
carries ONLY the promoted keys — never `RecordingsFolder`, `LastSelectedMicrophone` or any other
device-local value. The Linux tables are a near-identity map (`PortableSettingsService`'s dotted keys
ARE the universal keys) plus the export DEFAULTS, which is what makes an untouched Linux profile
export all 23 shared keys. **Adding a universal setting on Windows or Linux means adding a row to the
matching table**, not editing a native mapper.

| Universal Key | macOS Source | Windows Source (`WINDOWS_*_PAIRS` row → native) |
|---|---|---|
| `general.launchMinimized` | `GeneralSettingsManager.launchMinimized` | `WINDOWS_GENERAL_PAIRS` → `SettingsData.LaunchMinimized` |
| `general.showRecordingWindow` | `GeneralSettingsManager.showRecordingWindow` | `WINDOWS_GENERAL_PAIRS` → `SettingsData.ShowRecordingWindow` |
| `general.checkForUpdatesAutomatically` | `GeneralSettingsManager.checkForUpdatesAutomatically` | `WINDOWS_GENERAL_PAIRS` → `SettingsData.CheckForUpdatesAutomatically` |
| `general.enableErrorLogging` | `GeneralSettingsManager.enableErrorLogging` | `WINDOWS_GENERAL_PAIRS` → `SettingsData.EnableErrorLogging` |
| `general.shareAnonymousSpeedData` | `GeneralSettingsManager.shareAnonymousSpeedData` | `WINDOWS_GENERAL_PAIRS` → `SettingsData.ShareAnonymousSpeedData` |
| `general.enableSoundEffects` | `AudioSettingsManager.enableSoundEffects` | `WINDOWS_GENERAL_PAIRS` → `SettingsData.EnableSoundEffects` |
| `textOutput.pasteResultText` | `SettingsManager.pasteResultText` | `WINDOWS_TEXT_OUTPUT_PAIRS` → `SettingsData.AutoPasteEnabled` (the rename) |
| `textOutput.removeFillerWords` | `SettingsManager.removeFillerWords` | `WINDOWS_TEXT_OUTPUT_PAIRS` → `SettingsData.RemoveFillerWords` |
| `textOutput.restoreClipboardAfterPaste` | `SettingsManager.restoreClipboardAfterPaste` | `WINDOWS_TEXT_OUTPUT_PAIRS` → `SettingsData.RestoreClipboardAfterPaste` |
| `textOutput.hideFromClipboardHistory` | `SettingsManager.hideFromClipboardHistory` | `WINDOWS_TEXT_OUTPUT_PAIRS` → `SettingsData.HideFromClipboardHistory` |
| `textOutput.clipboardRestoreDelaySeconds` | `SettingsManager.clipboardRestoreDelaySeconds` | `WINDOWS_TEXT_OUTPUT_PAIRS` → `SettingsData.ClipboardRestoreDelaySeconds` (setter clamps to 1–60) |
| `textOutput.autocapitalizeInsert` | `SettingsManager.autocapitalizeInsert` | `WINDOWS_TEXT_OUTPUT_PAIRS` → `SettingsData.AutocapitalizeInsert` |
| `textOutput.storeWordTimestamps` | `SettingsManager.storeWordTimestamps` | **No pairs row and no native property, by design.** Preserved, not interpreted: `SettingsData.BackupUnknownSettings["textOutput"]["storeWordTimestamps"]` (see the unknown-key block below). Linux maps `PortableSettingsService` `textOutput.storeWordTimestamps` (local Whisper word/segment timestamps) |
| `storage.storeAsM4A` | `StorageSettingsManager.storeAsM4A` | `WINDOWS_STORAGE_PAIRS` → `SettingsData.StoreAsM4A` |
| `storage.keepAudioFiles` | `SettingsManager.keepAudioFiles` (macOS `advanced` category) | `WINDOWS_STORAGE_PAIRS` → `SettingsData.KeepAudioFiles` (default `true`). Windows PERSISTS and round-trips the value but does not yet act on it — retention on Windows runs off `autoDeleteEnabled` / `autoDeleteDaysOld`, and there is no Storage-page toggle. Before it existed the value was discarded outright |
| `advanced.maxRecordingDuration` | `SettingsManager.maxRecordingDurationSeconds` (seconds, 0 = no limit; macOS treats the value `300` — the old never-exposed default — as unset on import) | `WINDOWS_ADVANCED_PAIRS` → `SettingsData.MaxRecordingDuration`, in seconds. **A backup may set this cap up to 1 hour and can never switch it off** — see the table below |
| `advanced.typingSpeedWPM` | — (HomeStatsBar `@AppStorage("homeStats.typingSpeedWPM")` — macOS keeps this device-local, not exported) | `WINDOWS_ADVANCED_PAIRS` → `SettingsData.TypingSpeedWPM` |

**`advanced.maxRecordingDuration` is a SAFETY limit, so it is the one key an imported file cannot set
freely.** Windows defaults to 20 minutes and enforces a hard 1-hour ceiling
(`RecordingDurationLimit.DefaultSeconds` / `.CeilingSeconds`, the two presets of Settings → Storage →
Max recording duration). The rules below are applied in the shared core
(`universal_to_windows_settings`, so all three bindings answer identically and
`shared-conformance/backup-vectors.json` can pin them) and again in
`SettingsService.MaxRecordingDurationSeconds`, so no writer — not even a hand-edited
`settings.json` — can raise the ceiling:

| Universal value (seconds) | Windows result |
|---|---|
| `300` — macOS's never-exposed legacy default | ABSENT: keep the live value, exactly as macOS does |
| `<= 0` — macOS's "no limit" | ABSENT: Windows has no "off"; an unbounded recording is the failure mode the guard exists for |
| `1`–`3600` (Linux and macOS both default to `3600`) | applied verbatim; a value that is not a preset gets its own picker row |
| `> 3600` | clamped to `3600` |

**The universal `streaming` block is deprecated.** Streaming mode was removed from Windows and
Linux (macOS never exported the block). Windows and Linux no longer write it, and on import they
skip it: none of its values is applied, and the import goes on. The schema keeps it as an optional,
`deprecated` object so older backups stay valid, and the core's `WINDOWS_STREAMING_PAIRS` /
`LINUX_STREAMING_PAIRS` rows stay until the core's own live code is removed; the heads drop the
block before and after calling the core. The table below documents the historical mapping.

Historically the block was Windows- and Linux-only — macOS does not export it. Its six
Windows native properties are all separately named, which is why `WINDOWS_STREAMING_PAIRS` exists.
`StreamingShortcut` is a `KeyboardShortcut`, not a scalar: it crosses as its `ToPersistedString()`
form, and `FromPersistedString` stays native.

| Universal Key | Windows Source (`WINDOWS_STREAMING_PAIRS` row → native) | Linux Source |
|---|---|---|
| `streaming.enabled` | `SettingsData.StreamingEnabled` | `streaming.enabled` |
| `streaming.provider` | `SettingsData.StreamingProvider` (setter falls back to `hyperwhisperCloud` for an unknown value) | `streaming.provider` (stored verbatim) |
| `streaming.language` | `SettingsData.StreamingLanguage` | `streaming.language` (stored verbatim) |
| `streaming.deepgramModel` | `SettingsData.StreamingDeepgramModel` (setter collapses anything but `nova-3-medical` to `nova-3-general`) | `streaming.deepgramModel` (stored verbatim) |
| `streaming.fastFormatting` | `SettingsData.StreamingFastFormatting` | `streaming.fastFormatting` |
| `streaming.shortcut` | `SettingsData.StreamingShortcut` (persisted string; setter re-canonicalises it) | `streaming.shortcut` (stored verbatim) |

The core renames and regroups; it never interprets a value. Every rewrite in the Windows column above
happens in a `SettingsService` setter on import, exactly where it did before — which is why the same
universal blob restores differently on Windows and on Linux.

macOS-only shortcut settings live under `platformExtensions.macos.settings.shortcuts` (the
category-keyed extension above) and round-trip losslessly through the universal v2 adapter:

| Extension Key (`platformExtensions.macos.settings.shortcuts.*`) | macOS Source | Windows Source |
|---|---|---|
| `pushToTalkMode` | `SettingsManager.pushToTalkMode` (raw value) | — |
| `pushToTalkLastMode` | `SettingsManager.pushToTalkLastMode` (optional last enabled key, raw value) | — |
| `pushToTalkDoublePressEnabled` | `SettingsManager.pushToTalkDoublePressEnabled` | — |
| `quickCaptureEnabled` | DEPRECATED: Quick Capture was removed. Not written by new exports; read from an older backup and ignored | — |
| `quickCaptureModeId` | DEPRECATED, as `quickCaptureEnabled` | — |
| `keyboardShortcuts` | The KeyboardShortcuts combo of every `KeyboardShortcuts.Name` (`Extensions/KeyboardShortcuts+Names.swift`), keyed by its raw value: `{"carbonKeyCode": Int, "carbonModifiers": Int}` (the Carbon values the package itself persists), or `null` for an action with no shortcut. Written by `BackupKeyboardShortcuts` (#1481) | — |

`keyboardShortcuts` restore rules (macOS, v1 and v2 alike): an absent map leaves every shortcut
as it is — a backup written before #1481 has none; a name absent from the map leaves that shortcut
alone; `null` clears it, exactly as clearing the recorder does; a name this build does not register
is ignored. The core needs no change for it: it carries the macOS `shortcuts` category whole.

Windows-only settings (go into `platformExtensions.windows.settings`; not yet
shared at the top level). `autoIncreaseMicVolume` is also round-tripped by macOS
under `platformExtensions.macos.settings`:

| Key | Windows Source | Notes |
|---|---|---|
| `unloadIdleModels` | `SettingsData.UnloadIdleModels` | Optional Boolean, off by default. When on, unload local speech models after one idle minute. When off, Whisper retains its five-minute worker timeout. |
| `toggleShortcut`, `cancelShortcut`, `changeModeShortcut`, `pushToTalk.customShortcut` | `KeyboardShortcut.ToPersistedString()` | Windows chords may end in `Mouse4` or `Mouse5`, including with modifiers. |
| `autoIncreaseMicVolume` | `SettingsData.AutoIncreaseMicVolume` | Bool; macOS also round-trips this key |
| `autocapitalizeInsert` | `SettingsData.AutocapitalizeInsert` | Bool |
| `customEndpoints` | `SettingsData.CustomEndpoints` | Array of custom OpenAI-compatible endpoints (`id`, `name`, `endpointURL`, `modelName`, …). Required so modes whose `postProcessingProvider` is `custom:<uuid>` resolve after restore. API keys are stored separately in Credential Manager and are NOT round-tripped; see the stored-key rule below. |

Linux-only settings go into `platformExtensions.linux.settings` (including `themeMode` with `system`, `light`, or `dark`, and `minimizeToTray`):

| Key | Linux Source | Notes |
|---|---|---|
| `localWhisperBackend` | Linux local Whisper backend preference | `auto`, `cpu`, `vulkan`, or `cuda12`; process-wide selection takes effect after restart. |
| `allowLocalWhisperCpuFallback` | Linux local Whisper fallback preference | Bool; permits CPU when the selected GPU runtime cannot start. |
| `autostartEnabled` | Linux autostart preference | Bool; controls the per-user XDG autostart entry. |
| `toggleShortcutModifiers` | Linux transcription shortcut modifiers | `ShortcutModifiers` names, comma separated. |
| `toggleShortcutKey` | Linux transcription shortcut key | Stable portable key name. |
| `cancelShortcutModifiers` | Linux active-session cancellation modifiers | `None` for the default session-scoped Escape binding. |
| `cancelShortcutKey` | Linux active-session cancellation key | Stable portable key name; registered only while recording. |
| `changeModeShortcutModifiers` | Linux mode-cycle shortcut modifiers | `ShortcutModifiers` names, comma separated. |
| `changeModeShortcutKey` | Linux mode-cycle shortcut key | Stable portable key name. |
| `streamingShortcutModifiers` | DEPRECATED. Linux dedicated live-transcription modifiers; ignored on import, no longer exported | `ShortcutModifiers` names, comma separated. |
| `streamingShortcutKey` | DEPRECATED. Linux dedicated live-transcription key; ignored on import, no longer exported | Stable portable key name. |
| `pushToTalkMode` | Linux push-to-talk mode | `Disabled`, `Modifier`, or `CustomShortcut`. |
| `pushToTalkModifier` | Linux modifier-only push-to-talk input | Stable `ModifierSide` name. |
| `pushToTalkShortcutModifiers` | Linux custom push-to-talk modifiers | `ShortcutModifiers` names, comma separated. |
| `pushToTalkShortcutKey` | Linux custom push-to-talk key | Stable portable key name. |
| `pushToTalkDoublePressLock` | Linux push-to-talk latch preference | Bool. |
| `autoIncreaseMicVolume` | Linux temporary microphone boost | Bool; restored after every recording. |
| `keepMicrophoneWarm` | Linux microphone keep-warm preference | Bool. |
| `audioEnvironmentPolicy` | Linux other-audio behavior | `unchanged`, `duck`, `mute`, or `muffle`. |
| `autoDeleteEnabled` | Linux recording-history retention preference | Bool; enables startup/hourly transcript and app-owned audio cleanup. |
| `autoDeleteDaysOld` | Linux recording-history retention age | Integer clamped to 1–365 days. |
| `customEndpoints` | Linux custom post-processing endpoints | Windows-compatible array of `id`, `name`, `endpointURL`, and `modelName`; credentials remain in secure storage and are never exported; see the stored-key rule below. |
| `soundEffectsVolume` | Linux recording cue volume | Number clamped to 0–1; Linux also accepts the equivalent macOS audio-extension value when importing a macOS backup. |

**The stored-key rule for `customEndpoints` (Windows and Linux).** A custom endpoint's API key is
stored under the endpoint's `id` and belongs to the address the user saved it for. An import keeps
that key only when the endpoint is already present locally and the imported `endpointURL` is the same
address (`LlmPostProcessing.IsSameCustomEndpointAddress`; any doubt counts as different). For every
other imported `id`, one that is not present locally included, the importer removes the stored key
FIRST and writes the endpoint after it. If the key cannot be removed, that endpoint is not applied
and the local one, if any, stays. Endpoints are applied last, after the database step, so a failed
import removes no key. If the endpoint list itself cannot be saved, the removed keys are put back,
but only after settings.json is read and seen to hold the old list; otherwise they stay removed, and
the import says that endpoints were left out. A key is never on disk next to an address it was not
saved for, not even after a crash between these steps. macOS neither exports nor imports custom endpoints.

The Linux `selectedModeId` setting is intentionally device-local and is not exported: a
mode selection is transient UI state, and importing it could silently change the active
recording workflow on another device.
</important>

<important if="you are adding or modifying a Mode property, or editing the mode field-mapping tables">

Mode names use one cross-platform storage rule. Normalize to NFC, remove boundary grapheme
clusters that contain only whitespace, controls, format characters, or combining marks, and use
`Untitled` when no visible grapheme remains. Preserve joiners and variation selectors inside a
visible emoji grapheme. Windows and Linux apply this rule through
`normalize_universal_mode_json`; macOS mirrors it in `ModeNamePolicy` for every native write and
backup restore. Add shared cases to `shared-conformance/backup-vectors.json` under
`modeNameNormalization`; Rust, macOS, Windows, and Linux must all run every row.

Shared mode fields (top-level in the schema):

| Field | macOS (Core Data) | Windows (EF Core) |
|---|---|---|
| `id` | `Mode.id` (UUID) | `Mode.Id` (Guid) |
| `name` | `Mode.name` | `Mode.Name` |
| `preset` | `Mode.preset` | `Mode.Preset` |
| `language` | `Mode.language` | `Mode.Language` |
| `model` | `Mode.model` | `Mode.Model` |
| `isDefault` | `Mode.isDefault` | `Mode.IsDefault` |
| `sortOrder` | `Mode.sortOrder` (Int16) | `Mode.SortOrder` (int) |
| `punctuation` | `Mode.punctuation` | `Mode.Punctuation` |
| `capitalization` | `Mode.capitalization` | `Mode.Capitalization` |
| `profanityFilter` | `Mode.profanityFilter` | `Mode.ProfanityFilter` |
| `removeTrailingPeriod` | `Mode.removeTrailingPeriod` | `Mode.RemoveTrailingPeriod` |
| `englishSpelling` | `Mode.englishSpelling` | `Mode.EnglishSpelling` |
| `cloudProvider` | `Mode.cloudProvider` | `Mode.CloudProvider` |
| `cloudTranscriptionModel` | `Mode.cloudTranscriptionModel` | `Mode.CloudTranscriptionModel` |
| `cloudTranscriptionDomain` | `Mode.cloudTranscriptionDomain` | `Mode.CloudTranscriptionDomain` |
| `postProcessingMode` | `Mode.postProcessingMode` (Int16) | `Mode.PostProcessingMode` (int) |
| `postProcessingProvider` | `Mode.postProcessingProvider` | `Mode.PostProcessingProvider` |
| `languageModel` | `Mode.languageModel` | `Mode.LanguageModel` |
| `userSystemPrompt` | `Mode.userSystemPrompt` | `Mode.UserSystemPrompt` |
| `customInstructions` | `Mode.customInstructions` | `Mode.CustomInstructions` |
| `geminiCustomPrompt` | `Mode.geminiCustomPrompt` | `Mode.GeminiCustomPrompt` |
| `cloudPostProcessingModel` | `Mode.cloudPostProcessingModel` | `Mode.CloudPostProcessingModel` |

**Two of those values cross as tokens, not as free text, and both fall back silently when they are
wrong** — so read this before changing what either one stores.

`postProcessingProvider` spells HyperWhisper Cloud **`hyperwhispercloud`**. That is what every
platform now derives and what a fresh install seeds on all three
(`shared-core-rs/crates/hw-catalog/src/mode_seed.rs`). Two older spellings, `hyperwhisper` and
`hyperwhisper_cloud`, are still in existing backups and in values a client supplied over the Local API
— that surface is *tolerant on read, verbatim on write* on every head, so a restored file can carry any
of the three. Every reader folds all three onto the same provider (macOS
`PostProcessingProvider.init?(rawValue:)`, Windows `PostProcessingProvider.FromString`, Linux
`LinuxPostProcessingRouter`). Keep it that way: an unrecognised provider does not fail the restore, it
makes post-processing a silent no-op. The `custom:<uuid>` form travels in this same field and resolves
through `settings.customEndpoints`.

`cloudPostProcessingModel` is `"<engineId>:<modelId>"` (e.g. `anthropic:claude-haiku-4-5`) on all
three platforms. Do not drop the engine prefix — macOS' `CloudPostProcessingModel.fromStorageValue`
falls back to **Grok** on a value it cannot split, so a bare model id restores as a different vendor
with no error anywhere.

Windows-only mode fields (go into `platformExtensions.windows`):

| Field | Windows Property | Default on Import |
|---|---|---|
| `modelType` | `Mode.ModelType` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else same as `model` |
| `localEngine` | `Mode.LocalEngine` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else `"whisper"` |
| `localParakeetModel` | `Mode.LocalParakeetModel` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else `null` |
| `providerType` | `Mode.ProviderType` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else `"cloud"` when `model` is `"cloud"` or `cloudProvider` is set, otherwise `"local"`. A restored Cloud mode with a blank `cloudProvider` stores `"hyperwhisper"` (#1690) |
| `cloudAccuracyTier` | `Mode.CloudAccuracyTier` | the top-level value when a newer `linux` slice wins (#1747), else this slice's, else the provider fold's or the top level's, else `"High"` |
| `enableScreenOCR` | `Mode.EnableScreenOCR` | a newer `linux` slice's (by `modifiedDate`), else the `windows` slice's, else the `macos`, then the `linux`, slice's `enableScreenOCR`, else `false` |
| `customVocabulary` | `Mode.CustomVocabulary` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else `null` |
| `isSystemProvided` | `Mode.IsSystemProvided` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else `false` |
| `createdDate` | `Mode.CreatedDate` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else current UTC time |
| `modifiedDate` | `Mode.ModifiedDate` | the `linux` slice's (no `windows` slice, or a newer `linux` `modifiedDate`), else current UTC time |

Linux writes the same eight per-mode fields (and `enableScreenOCR`, above) under the same names in
`platformExtensions.linux`, and always writes every key
(`null` included). Each .NET head reads them from its own slice when the mode has a readable one, else from
the other .NET head's slice (#1712): Windows `UniversalBackupMapper.ReadPeerModeExtensions`, Linux
`ApplicationBackupExport.ParseMode` (`PeerModeSlice`). So a mode's per-mode vocabulary and
local engine survive a Windows → Linux or Linux → Windows restore. When the mode carries both slices,
the one with the newer `modifiedDate` wins instead (#1716, `PeerSliceIsNewer` on both heads), so an
edit made on the other .NET head survives the round trip back.

`enableScreenOCR` is per-mode on all three heads, but the shared `Mode` object has no property for
it, so each head writes it in its OWN slice: Windows `platformExtensions.windows`, Linux
`platformExtensions.linux`, macOS `platformExtensions.macos` (below). Every head reads it under
the foreign-slice rule in "How It Works": its own slice first (or, on a .NET head, the newer .NET
slice — #1716), then the others in the order
`macos`, `windows`, `linux`. So macOS falls back to `windows` then `linux`, Windows
(`UniversalBackupMapper.MapToMode`) to `macos` then `linux`, and Linux
(`ApplicationBackupExport.ParseMode`) to `macos` then `windows`, and screen OCR survives a restore
on any head. Only a JSON Bool counts; an own-slice `false` beats a foreign `true`.

macOS-only mode fields (go into `platformExtensions.macos`; added by #1481 — before it a macOS
restore turned both OFF on every mode):

| Field | macOS (Core Data) | Absent on Import |
|---|---|---|
| `enableScreenOCR` | `Mode.enableScreenOCR` | the `windows` / `linux` slice's `enableScreenOCR`, else the value of the local mode the row replaces or updates (same id, else the same-name row `.replace` deletes), else `false` |
| `useStreamingTranscription` | `Mode.useStreamingTranscription` | the value of the local mode the row replaces or updates, else `false` |

The legacy v1 macOS backup carries both as plain optional fields on each mode object, with the same
absent-value rule (`PersistenceController.importModes`).
</important>

<important if="you are changing per-mode platformExtensions, foreign-slice retention, or unknown-key round-trip behavior">

**Foreign-slice passthrough (all platforms).** On import, each platform captures every *other*
platform's per-mode `platformExtensions` slice and persists it, then re-emits it on the next export
— so a Windows mode's `platformExtensions.windows` survives a macOS round-trip, and a macOS slice
survives a Windows round-trip. Linux slices obey the same rule. Storage: macOS
`Mode.foreignPlatformExtensions` (Core Data, raw JSON); Windows and the shared C# Linux core use
`Mode.ForeignPlatformExtensions` (EF Core, raw JSON column). Each platform's own slice always wins
over a stale preserved copy on re-export. On import, a preserved .NET slice can still win when its
`modifiedDate` is newer (#1716, "How It Works"). A mac→v2→Windows→v2→mac trip retains the `windows` mode
slice, and Linux-authored slices must likewise survive trips through either existing platform.

**Foreign-slice passthrough, TOP LEVEL (all platforms).** The same rule applies to the backup's
TOP-LEVEL `platformExtensions` map, not just the per-mode ones: on import each platform preserves
every *other* platform's top-level slice and re-emits it on the next export, and its OWN slice —
rebuilt from live settings — always overwrites a stale preserved copy. Until issue #288 this worked
on **Linux only**: Windows' `BuildPlatformExtensions` returned `{"windows": …}` and nothing else, and
macOS's `encodeBackupV2` built the map purely from the Rust core's settings record, which only ever
holds `macos`. Both now preserve.

| Platform | Storage | What it holds | Merged back in |
|---|---|---|---|
| macOS | `UserDefaults` key `backup.foreignPlatformExtensions` (raw JSON) | the non-`macos` slices only | `BackupManager.mergingForeignTopLevelExtensions(into:stored:)`, called from `encodeBackupV2` |
| Windows | `SettingsData.BackupForeignPlatformExtensions` (raw JSON, `settings.json`) | the non-`windows` slices only | `UniversalBackupMapper.BuildPlatformExtensions` |
| Linux | the `backup.platformExtensions` setting (`PortableSettingsService`) | the WHOLE imported map, including `linux` | `ApplicationBackupExport`, which overwrites the `linux` slice on the way out |

The two storage strategies differ and that is fine — the observable contract is identical, and
`shared-conformance/backup-vectors.json`'s `unknownKeyRoundTrip` rows record both. Capture is a
REPLACE, never a merge, on every head: the store describes the LAST IMPORTED file, so a backup with
no foreign slice CLEARS it. Merging would re-publish a slice from an unrelated file under a different
user's export. macOS's `deepMerged(over:)` / `currentSettingsBaseline()` is a whole-blob apply of the
seven macOS settings categories and knows nothing about this field — do not route it through there.

**Unknown-key fidelity.** The shared core preserves any unknown top-level / settings-category /
mode / vocabulary key verbatim through a parse → re-serialize round-trip (serde `flatten`), so a
backup written by a newer build does not lose data when re-exported by an older one. That is the
CORE's guarantee; each head then needs somewhere to keep the keys between an import and the next
export, because the DTO is discarded at the end of the import.

On Windows that store is **`SettingsData.BackupUnknownSettings`** (raw JSON), a MIRROR of the
universal `settings` tree so every key keeps its SECTION:

```json
{ "textOutput": { "storeWordTimestamps": true }, "someFutureSection": { "a": 1 } }
```

A key unknown inside a known section nests under that section's name; a whole unknown section sits at
the top of the same object. That is unambiguous, because the five known section names are declared
properties and therefore never reach the settings-root extension bag. On export the blob is
re-attached to the typed DTOs' `[JsonExtensionData]` bags, so `System.Text.Json` emits each key at
exactly its original nesting level — `textOutput.storeWordTimestamps` comes back **under
`textOutput`, never at the document root**, which would be a schema violation. Unknown TOP-LEVEL keys
ride separately in `SettingsData.BackupUnknownRootKeys`; `platformExtensions` is never among them
because it has its own store above. **These are three separate fields with three shapes and three
merge points — do not collapse them.**

Two known gaps, named rather than papered over:

- **Windows mode / vocabulary unknown keys are NOT persisted.** `UniversalMode` and
  `UniversalVocabularyItem` carry the `[JsonExtensionData]` bag, so an unknown key survives the DTO,
  but their homes are EF entities (`Data/Entities/Mode.cs`, `VocabularyItem`) and a store would need
  a real EF migration — out of scope for #288. Settings keys, which is where
  `storeWordTimestamps` lives, are fully covered.
- **Linux drops unknown SETTINGS keys.** `ApplicationBackupExport.ApplySharedSettings` →
  `CopyCategory` is a per-category ALLOWLIST, so an unknown key inside a known category and a whole
  unknown category are both dropped on import. Linux's top-level `platformExtensions` passthrough is
  unaffected. Fixing this was not in #288's scope.
</important>

<important if="you are touching protectedKeys, or API keys / the licence key in a backup">

**`protectedKeys` is an optional top-level object that holds the API keys and the licence key,
encrypted with a password.** The Mac app writes it, with the same shape in version 1 and version 2
files, and then writes no `apiKeys` and no `licenseKey` member. When the user ticks no keys, or none
is stored, the object is absent. Code: `app/macos/hyperwhisper/Managers/BackupKeyProtection.swift`.

| Field | Value |
|---|---|
| `formatVersion` | `1` |
| `contents` | what is inside, in this order: `apiKeys`, `licenseKey` (readable without the password, so an import sheet can offer them) |
| `kdf` | `PBKDF2-HMAC-SHA256`, 32-byte key |
| `iterations` | written as `600000`; a reader accepts `100000`–`5000000` and refuses anything else before it derives a key |
| `salt` | 16 random bytes, base64 |
| `cipher` | `AES-256-GCM` |
| `nonce` | 12 random bytes, base64 |
| `ciphertext` | encrypted bytes followed by the 16-byte tag, base64 |

- **Plaintext**: a UTF-8 JSON object with the members named in `contents`: `apiKeys` (the flat object
  described below) and `licenseKey` (a string).
- **Password**: the UTF-8 bytes of its Unicode NFC form. The app asks for at least 8 characters.
- **Additional authenticated data**: these lines joined by one `\n`, no newline at the end:
  `hyperwhisper-backup-protected-keys`, `formatVersion`, `contents` joined by `,`, `kdf`,
  `iterations`, `salt`, `cipher`, `nonce` (the last ones exactly as the file spells them).
- **Fixed example**: `examples/protected-keys.hwbackup.json`, with made-up keys and the password
  `Café-example-2027`. `BackupKeyProtectionTests.swift` opens it. A change that makes it stop opening
  needs a new `formatVersion`.

Who reads it: only the Mac app. Windows and Linux import every other section and show one sentence
that the keys have to be added by hand (`settings.backup.import.protectedKeys`). They never keep the
object for a later export. The Mac app still imports plain `apiKeys` / `licenseKey` from older files,
and Windows and Linux still write plain `apiKeys` in their own exports.
</important>

<important if="you are adding or changing an API key provider">

API keys are a flat object with lowercase provider-name keys. Both platforms map to their native secure storage (macOS Keychain, Windows SettingsService). Unknown keys are silently ignored on import.

Multi-word providers squash to one lowercase word — `assemblyai`, `elevenlabs`, `geminitranscribe` — **not** the camelCase catalog id. Windows also accepts the camelCase spelling on import as a tolerance, but exports the lowercase one.

One vendor can own more than one key. `gemini` is the legacy Gemini post-processing / transcription key and `geminitranscribe` is Google Gemini 3.5 Transcribe (BYOK): same `AIza` key shape, different APIs, and a user may hold different keys for the two. That pairing is the trap this section exists for — when only the *new* key is missing from the export, the old one still restores, so the machine looks configured and the new provider is silently unset.

Meta Muse uses the lowercase `meta` member. Each platform maps it to the isolated secure account `MetaApiKey`; it never shares HyperWhisper Cloud credentials.
</important>

<important if="you are adding or changing a field on Mode, VocabularyItem, settings, or an API key provider on either platform">

**You MUST update this schema when:**
- Adding a new property to `Mode` entity on either platform (add to shared fields if cross-platform, or to the platform extensions table)
- Adding a new property to `VocabularyItem` on either platform
- Adding a new setting that exists on both platforms
- Adding a new API key provider
- Changing the type or semantics of an existing shared field

**Update checklist:**
1. Update `hyperwhisper-backup.schema.json` with the new field
2. Update the field mapping tables above
3. Update example files in `examples/`
4. Update the platform-specific import code to handle the new field (with a sensible default for imports from the other platform)
</important>

<important if="you need to edit backup import/export code on either platform">

| Platform | Export/Import Service | Backup Models |
|---|---|---|
| macOS | `app/macos/hyperwhisper/Managers/BackupManager.swift` | `app/macos/hyperwhisper/Models/BackupModels.swift` |
| Windows | `app/windows/HyperWhisper/Services/BackupService.cs` + `Services/UniversalBackupMapper.cs` | `app/windows/HyperWhisper/Models/UniversalBackupModels.cs` |
| Linux | Shared C# backup service/mapper (during the Linux port) | Shared C# universal backup models |
| Shared core | `shared-core-rs/crates/hw-backup` — universal⇄records mapping, all three settings adapters (macOS 7→5 categories; Windows and Linux flat pairs tables), lossless `extra` passthrough, and structural validation | `crates/hw-backup/src/records.rs` |

The shared core is sans-I/O: it parses, maps, and validates in memory; each platform owns reading and writing the `.hwbackup.json` bytes and persisting the resulting records.
</important>

<important if="you are changing a settings mapping table, the mode normalizer, or backup-vectors.json">

`shared-conformance/backup-vectors.json` is the golden conformance file for this schema, and FOUR
suites read it. Change one head and the other three fail, which is the point.

| Suite | Runs | CI job |
|---|---|---|
| `shared-core-rs/crates/hw-core/tests/backup_vectors.rs` | every group except `unknownKeyRoundTrip`, straight off the FFI with no app around it | Shared Core Tests, Linux CI |
| `app/macos/hyperwhisperTests/BackupConformanceVectorTests.swift` | `macosSettings` (macOS's own adapter) and `modeNormalization` (a binding check) | macOS CI |
| `app/macos/hyperwhisperTests/BackupTopLevelExtensionsTests.swift` | the `macos` rows of `unknownKeyRoundTrip` | macOS CI |
| `app/shared-dotnet/HyperWhisper.Backup.Application.Tests` | the Linux adapters, `macosSettings`, and the `linux` rows of `unknownKeyRoundTrip` | Linux CI, Windows CI |
| `app/windows/HyperWhisper.SmokeTests` | `windowsSettings`, `modeNormalization` and the `windows` rows of `unknownKeyRoundTrip`, over the real `SettingsService` | Windows CI |

Rules for the file itself:

- The 132 `modeNormalization` rows are FROZEN. A row may be ADDED; an existing one may not move
  without a deliberate behaviour change, and two suites assert the count.
- A row pins VALUES, never JSON formatting. Every suite compares number-representation-insensitively,
  so write `10` and not `10.0`.
- A `modeNormalization` row must carry ONE `expected`. The per-head `expectedWindows` /
  `expectedLinux` shape recorded a drift that phase 1b removed; re-introducing it is rejected.
- `setterRewrittenNativeKeys` exempts a `windowsSettings` import key's VALUE from the core-only
  suites, because the `SettingsService` setters own the final answer. It never exempts the key's
  presence. Add one only with the setter that justifies it.
</important>
