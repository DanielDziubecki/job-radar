# Job Radar on Railway

Job Radar runs on [Railway](https://railway.com): a Postgres database, the `worker` and the `api`,
each in two environments, `production` and `staging`. The ai-factory deploys them after a merge:
staging first, the Playwright smoke suite against it (`make e2e`), then production, the health
check, and a rollback if it fails (ai-factory ADR-062).

The project is code: [`.railway/railway.ts`](../.railway/railway.ts), read by Railway's CLI
(`railway config plan|apply`). The SDK it imports is pinned in `.railway/package.json` and its
lockfile.

## What the file owns

- `postgres`: Railway's Postgres image. Job Radar keeps embeddings in `real[]` columns, so no
  extension is needed.
- `worker`: built from `src/JobRadar.Worker/Dockerfile`. Its pre-deploy command,
  `dotnet JobRadar.Worker.dll migrate`, applies the migrations before the new code runs; a failed
  migration stops the deploy. No public domain.
- `api`: built from `src/JobRadar.Api/Dockerfile`, listening on 8080. Railway sends traffic to a new
  deployment only once `/health` answers 200. `/health` stays 503 until the worker's pre-deploy
  `migrate` has applied every migration the api build contains (its `schema` check compares the
  build's migrations with `__EFMigrationsHistory`), and turns 200 without a restart once they are.
  Two separate limits apply. First, `migrate` gives each SQL command Npgsql's default 30 s command
  timeout and has no deadline for the migration as a whole: a command blocked longer than that (for
  example waiting on a lock) fails `migrate`, so the worker's pre-deploy fails. Second, the new api
  gets traffic only if its `/health` returns 200 within `healthcheckTimeout` (120 s). If it doesn't,
  for example because `migrate` failed or ran too long, that api deployment fails and the previous api
  keeps serving. Finishing the migration within 120 s is not enough on its own: each of its commands
  must also stay within 30 s, and the new api must still reach 200 inside its own window. This works
  only because migrations stay expand-only (see `docs/DATABASE.md`), so the previous api runs on the
  newer schema; later M1 tickets rely on it.
- The variables: `ConnectionStrings__JobRadar` (built from references to the database, so no
  password is in the file) and `Digest__FeedbackBaseUrl` (the api's own public domain).

Every other variable on these services is owned by the file too, except the ones in `ignore`: the
secrets `Llm__ApiKey` and `Digest__LinkSigningKey`, and the optional `Telemetry__*` and
`Profile__Path`. Those live only in Railway. A variable added by hand in Railway and not ignored
shows up in the next plan as a removal.

Not in the file, because Railway's IaC does not cover them yet: the environments themselves, the
api's generated `*.up.railway.app` domains, and turning off automatic deploys. The bootstrap does
the first two; the third is one click per service.

## Setting it up (once)

On a machine with the Railway CLI 5.42.1+ (`npm i -g @railway/cli`), Node 22+, git and openssl:

1. Sign up at railway.com with GitHub and take the Hobby plan. When Railway asks to install its
   GitHub app, give it only this repository.
2. `railway login`
3. `bash scripts/railway-bootstrap.sh` from this repository. It creates the project, applies the
   file to `production`, duplicates it to `staging` and applies it there, asks for the OpenRouter
   key in a hidden prompt, generates the link-signing key, names the domains
   `job-radar.up.railway.app` and `job-radar-staging.up.railway.app` (when free), and deploys
   `origin/main` once in each environment. It asks before each apply and is safe to run again.
4. In Railway, for `worker` and `api` in both environments: Settings → Source → automatic deploys
   → Disable. Railway's IaC creates a GitHub service with a deploy trigger on `main`; left on,
   every merge would reach production before staging and the smoke tests.
5. The tokens for the ai-factory: Project → Settings → Tokens, one project token for `staging` and
   one for `production`, typed into the ai-factory's `scripts/setup-railway.sh` on the VPS (ai-factory
   `docs/SETUP.md`, "Railway").

The worker's profile (`Profile__Path`, [PROFILE.md](PROFILE.md)) is a file outside this repository;
until it is set in Railway, the worker runs without one, as it does outside Development.

## Changing it

A change to `.railway/` is a PR like any other. After the merge, from a checkout linked to the
project (`railway link`):

```bash
npm ci --prefix .railway --ignore-scripts
railway config plan --environment staging      # read it
railway config apply --environment staging
railway config plan --environment production
railway config apply --environment production
```

`apply` changes settings only; it does not deploy. The next deploy picks the change up. Run the
plan after any change made by hand in Railway: what it wants to undo is drift.
