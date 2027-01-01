# AGENTS.md

> ⚠️ **This is the PUBLIC, open-source repository** (`ray-amjad/hyperwhisper-app`, Apache-2.0, world-readable). Everything committed here is public forever.
> - **Never** commit secrets, API keys, license keys, signing keys, customer data, personal paths/emails, or internal infra/business details. Secrets live in **Infisical only** (see the secrets note below) — it syncs to GitHub Actions / Cloudflare Workers / Fly.
> - Internal-only material stays **out**: `.claude/`, `.codex/`, `app/ios/`, `tasks/`, `notes/`, `plans/` are gitignored — keep them that way. **Exception:** `.claude/skills/` **is** tracked (repo-shareable skills ship with the project). Since it's public, treat everything under `.claude/skills/` like any other committed file: **no secrets, API keys, tokens, or personal paths** in a skill's `SKILL.md` or scripts. `.env` files inside skills stay gitignored — put secrets there (or in Infisical), never inline.
> - HyperWhisper Cloud is the paid moat: entitlement is **enforced server-side**. Never add a client-side bypass, fake/test license key, or debug backdoor.

HyperWhisper — macOS / Windows / iOS speech-to-text app with a Fly.io transcription backend, React Router and Hono marketing site, which also serves the docs at /docs.

## Project map

- `app/macos` — macOS app (Swift / SwiftUI)
- `app/windows` — Windows app (C# / WPF / .NET 10)
- `app/ios` — iOS app
- `hyperwhisper-cloud` — Fly.io edge transcription service
- `nextjs` — React Router pages and Hono APIs on one Worker. Run npm ci in this directory. See the [switch and rollback procedure](nextjs/DEPLOY-CLOUDFLARE.md#switching-over-and-going-back).
- `nextjs/src/content/docs` — documentation pages (MDX), served by `nextjs` at /docs
- `shared-types` — TypeScript types shared across projects (Drizzle types)
- `shared-backup` — Cross-platform backup schema (JSON Schema + CLAUDE.md)
- `shared-prompts` — Post-processing prompt templates shared across platforms
- `shared-models` — Cross-platform per-model metadata catalog (`models-catalog.json`)
- `shared-app-classification` — App-type & cloud-STT catalogs (`app-type-catalog.json`, `cloud-stt-catalog.json`)
- `integrations` — External integrations (`hyperwhisper-mcp`)
- `tasks` — Development tasks & planning (file under `windows/` or `macos/`)
- `tools` — Native build scripts (parakeet-engine, sherpa-onnx)
- `commands` — Platform-specific CLI utilities
- `routines` — Scheduled automation routines
- `.claude/merge-gate.md` — what may squash-merge without Ray, and what stays held for his go-ahead

<important if="you changed anything and are about to push, open a pull request or merge">

**Run `bash tools/check.sh` on the exact commit and paste its last lines in the pull request.** GitHub runs no checks on a pull request or on `main`: only deploys, releases, a weekly dependency audit and a daily check of the download links. The script runs what the files you touched need.

The macOS and Windows apps and the Linux package cannot be built in a sandbox. When you touched one, the last lines name the workflow to start by hand on your branch (`gh workflow run macos-ci.yml --ref <branch>`); it must be green on that commit before the merge.
</important>

<important if="you are writing or changing text that customers read: a screen, a message, an error, an email or a landing page">
One idea per sentence. At most 40 words in one block (a paragraph, a list item, a card description). Say what to do first, and leave out how it works inside. Never cut a limit, a deadline, a price or a security warning to get there: use another short block. `node tools/check-copy-length.mjs` fails on new or reworded text that is longer. If a text must be longer, put `copy-length: <reason>` in a comment above it. Legal pages, blog posts, guides, comparison pages and lessons are not covered.
</important>

<important if="you are adding, rotating, or referencing any secret, API key, or credential">

**Infisical is the single source of truth for all secrets**, and auto-syncs out to:

- **GitHub Actions** — Production (and Preview) **environment** secrets, NOT repo-level. CI jobs that need them must declare `environment: Production` (e.g. `macos-release` / `windows-release`).
- **Cloudflare Workers** — `nextjs` runtime secrets on the Worker `hyperwhisper-web-prod` (production only). Build-time values (`NEXT_PUBLIC_*`) are set in `.github/workflows/nextjs-deploy.yml`; see `nextjs/DEPLOY-CLOUDFLARE.md`.
- **Fly.io** — `hyperwhisper-cloud` runtime secrets.

Rotate or add a secret **in Infisical only** — never edit GitHub/Cloudflare/Fly directly or the next sync overwrites your change. Never commit secret values to the repo.
</important>

<important if="you are adding or modifying Mode properties, settings, or vocabulary fields on either platform">

Update the shared backup schema and field mappings in `shared-backup/` in the same change — its `CLAUDE.md` documents the required edits.
</important>

<important if="you regenerated the UniFFI bindings in shared-core-rs/bindings">

`shared-core-rs/bindings/` is the only place a binding is authored. Never vendor a copy of the **C#** binding — every .NET head compiles it once, through `app/shared-dotnet/HyperWhisper.SharedCore`. The macOS **Swift** copies (`app/macos/hyperwhisper/RustCore/hyperwhisper_core.swift`, `app/macos/hyperwhisper/Libraries/hyperwhisper_coreFFI.h`) stay, because `project.pbxproj` references those paths, but they must be byte-identical to the source.

```bash
tools/check-binding-drift.sh --fix   # refresh the Swift copies, then commit them with the source
tools/check-binding-drift.sh         # tools/check.sh runs this
```

`shared-core-rs/build-bindings.sh` runs the `--fix` step for you.
</important>

<important if="you are adding, editing, or reverting a Drizzle migration in nextjs/drizzle">

**Migrations are append-only once they are merged.** The migrator keeps one watermark and runs a migration only when its journal `when` is greater than the last applied one. So editing an already-merged migration's SQL never runs in production, and a new entry stamped with a `when` that is not past every entry above it is skipped for good. Both failures are silent.

- To undo a migration, add a **new** one (next number, fresh `when` from `date +%s000`) that reverses it. Never edit, rename, delete, or re-stamp an existing entry.
- `tools/check.sh` checks this, and the website deploy checks it again before it migrates.
- To run only this check:

```bash
tools/check.sh --only "migration order"
```
</important>

<important if="you just deployed the website, or are about to check or tail its logs">

The website (`nextjs/`) runs on **Cloudflare Workers** (Worker `hyperwhisper-web-prod`, built and deployed by `.github/workflows/nextjs-deploy.yml` on push to `main`; runbook `nextjs/DEPLOY-CLOUDFLARE.md`). It is no longer on Vercel, so the `vercel` CLI and Vercel log recipes do not apply to it.

- Only check logs when the change touched `nextjs/` or otherwise affects the website runtime. macOS / Windows / iOS / Fly.io backend / integrations / routines / shared schemas / CI-only changes don't hit the Worker — skip log monitoring for those.
- Deploy status: `gh run list -w nextjs-deploy.yml -L 5`, then `cd nextjs && npx wrangler deployments list --name hyperwhisper-web-prod 2>&1`.
- Live errors: `cd nextjs && npx wrangler tail hyperwhisper-web-prod --status error --format pretty 2>&1` (it streams until stopped, so run it under a timeout or Monitor). Past logs are in Workers Logs (observability is on in `wrangler.jsonc`).
</important>

<important if="you changed nextjs/drizzle or nextjs/src/db, or are wondering when website migrations run">

`.github/workflows/nextjs-deploy.yml` applies the D1 migrations in `nextjs/drizzle-d1` on every deploy to `main` (environment `Production`), after the build and just before the new Worker goes live. Keep migrations expand-first (additive and backward compatible), because the old Worker is still serving while the migration lands.
</important>
