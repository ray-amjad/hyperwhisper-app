# HyperWhisper diagnostics core

This project provides an opt-in, local diagnostics log and support archive for desktop clients.

The archive contract is deliberately narrow. It contains exactly `system.json`,
`capabilities.json`, `logs/events.jsonl` and `logs/hyperwhisper.log`. Events use fixed enums and
contain no free-form message or metadata field. The readable log holds the app's own failure
messages. `DiagnosticText` takes out paths, file names, quoted names, emails, links and keys when a
line is written, and again on export. The log stays on the computer until the user exports it. System strings are length- and character-filtered before export.
Settings, transcripts, audio, prompts, clipboard contents, credentials, account identifiers,
and raw home paths are never inputs to the archive model.

Logs rotate within caller-selected bounds. On Unix, log directories use mode `0700`, and logs
and archives use mode `0600`. Archive creation is cancellable and atomic: a failed export removes
its temporary file and does not publish a partial ZIP.
