# HyperWhisper website

React Router 8 renders the marketing pages, blog, documentation and account
portal. Hono serves the APIs and webhooks on the same Cloudflare Worker.

Use Node 22.23+ and local values in the ignored `.dev.vars` file.
See [.dev.vars.example](.dev.vars.example) for the variable names.

```sh
npm ci
npm run cf:build
npx wrangler d1 migrations apply DB --local
npm run dev
```

Run `npm run typecheck`, `npm run lint`, `npm test` and `npm run test:d1`.
To test the built Worker on a free port, run
`node tests/http/run.mjs --app-dir . --port 8791`.

## Switching over and going back

The production workflow builds the Worker, applies D1 migrations and deploys
with Wrangler. Record the previous version ID before switching. Follow the
[deployment and rollback runbook](DEPLOY-CLOUDFLARE.md#switching-over-and-going-back).
