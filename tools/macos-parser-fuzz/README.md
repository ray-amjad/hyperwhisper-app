# macOS parser fuzz driver

A coverage-light, time-boxed driver over the Swift parsers the macOS app uses
on user-chosen input: audio-container sniffing, the transcript word-diff LCS,
backup `JSONValue`, and mode-name normalization.

`JSONValue` and `ModeNamePolicy` are vendored here because their production
files import Core Data. Keep those two copies in sync with:

- `app/macos/hyperwhisper/Models/BackupModels.swift` (`JSONValue`)
- `app/macos/hyperwhisper/CoreData/PersistenceController+Models.swift` (`ModeNamePolicy`)

`AudioContainerSniffer` and `WordDiffEngine` are compiled from the production
sources.

## Run it

```bash
swiftc -O -o /tmp/macos-parser-fuzz \
  tools/macos-parser-fuzz/main.swift \
  tools/macos-parser-fuzz/JSONValue.swift \
  tools/macos-parser-fuzz/ModeNamePolicy.swift \
  app/macos/hyperwhisper/Utilities/AudioContainerSniffer.swift \
  app/macos/hyperwhisper/Managers/Transcription/Support/WordDiffEngine.swift
/tmp/macos-parser-fuzz --seconds 3600
```
