# Avalonia localization bridge

`AvaloniaLocalizationBridge` adapts the shared, authoritative Windows resource
catalog to Avalonia without copying translations or changing provider/model IDs.
Create one bridge on the UI thread and keep it for the application lifetime.

Linux-only desktop wording lives in `Resources/LinuxStrings.resx`. Every supported
culture has a Linux satellite catalog. `generate-satellites.py` copies only values
whose invariant English text is an exact semantic match in the human-reviewed macOS
catalog; it never calls a translation service. A key without a translation uses the
invariant English fallback.
Shared keys continue to use the existing 40 translated satellite catalogs.

The exception is `linux-specific-translations.json`: hand-written translations of
Linux-only keys a feature spec required in every locale (the Settings → Sound
microphone picker, `linux.settings.sound.microphone.*`), or whose macOS translation differs
only in its placeholder syntax (`linux.modes.provider.needsKey`), and the file failure texts
(`linux.file.error.*`), taken from the macOS translations. The generator merges them
into every satellite as written. They still await native-speaker review.

Every Linux-only text that the app or its tray shows has a translation in every supported
language. Where macOS or Windows has the same text, theirs is used. The rest was translated by
machine and still awaits native-speaker review. Keys that no window uses any more stay in
English, and so do signs and product names. A test finds a visible text without a translation.

The status messages (`linux.uiStatus.*`) have translations in every supported language.
These translations still await native-speaker review.

Do not treat catalog presence as human translation approval. A release claiming full
Linux UI-language parity must record native-speaker review of every Linux-specific key
as an external content gate. Provider/model IDs, paths, shortcut tokens, protocol
values, and command examples remain opaque and must not be translated.

- Bind `bridge["common.cancel"]` for simple dynamic text. The bridge raises the
  `Item[]` property notification after `SetCulture`.
- Use `bridge.Bind(...)` or `bridge.BindFormat(...)` when a view needs an
  independently observable `LocalizedResource.Value`; dispose that resource
  with the view.
- Bind the window's `FlowDirection` to `bridge.FlowDirection` so Arabic and
  other RTL cultures mirror Avalonia layout automatically.
- Use `GetRequired`/`Format` for validated keys and placeholder counts. The
  indexer is intentionally the only missing-key-tolerant surface.
- Keep routing identifiers outside localization. `ProviderIdentifier` and
  `ModelIdentifier` document and enforce that boundary.
