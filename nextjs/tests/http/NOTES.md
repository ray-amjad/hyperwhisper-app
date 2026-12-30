# Worker HTTP contracts

From the repository's `nextjs/` directory, point the runner at a built app with its dependencies installed and a free local port.

```sh
node tests/http/run.mjs --app-dir . --port 8787
```

Use Node 22.23 or later. The target directory supplies Wrangler, its Worker config, the build and `drizzle-d1/*.sql`. The runner starts Wrangler in local mode, supplies disposable bindings, migrates a fresh D1 through the running Worker's Miniflare instance and reseeds it between groups. Amounts in the ledger are integer hundredths of a credit. The runner removes its persistence directory on exit.

Worker fetches go to an in-process fake for Stripe and the appcast. Unexpected destinations fail the run. The local EMAIL binding writes HTML and plain text under `.wrangler/tmp/email`. The tests read new messages before Wrangler removes its session directory. Run one suite per app directory at a time.

Pass `--legacy` for the previous site or to exercise the old-tab adapter on the new Worker. The same procedure assertions run on both transports.

The portal has 18 mounted procedures across customer (8), admin (8) and download (2). Only `adapter.mjs` handles their transport. The site parity recorder covers rendered HTML separately.

## Observed behavior

- A deduction larger than the available balance reports the requested amount in `credits_deducted`, even at zero. The ledger only spends the available balance.
- Activation returns a new ID without recording the device. Deactivation returns success for unknown and revoked keys and leaves existing device validations in place.
- An expired link and a previously used link both redirect with `error=INVALID_TOKEN`.
- The checkout redirect groups repeated query parameters and encodes spaces as `+`. The test includes a query where this changes the original order and encoding.
