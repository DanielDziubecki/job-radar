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
secrets `Llm__ApiKey` and `Digest__LinkSigningKey`, the api's Google sign-in settings `Auth__*` and
its proxy networks `ForwardedHeaders__*` (see "Google sign-in" below), and the optional
`Telemetry__*` and `Profile__Path`, and `PrivateData__*` (see "Private data" below). Those live only in Railway. A variable added by hand in Railway and not ignored
shows up in the next plan as a removal.

Not in the file, because Railway's IaC does not cover them yet: the environments themselves, the
api's generated `*.up.railway.app` domains, and turning off automatic deploys. The bootstrap does
the first two; the third is one click per service.

## Setting it up (once)

On a machine with the Railway CLI 5.42.1+ (`npm i -g @railway/cli`), Node 22+, git and openssl.
The api refuses to start without its Google sign-in settings, and the bootstrap deploys the api
right after it has named the domains, so on a fresh project the services are created and the api's
settings set **before** the bootstrap runs. The bootstrap checks for them before it deploys each
environment and stops there if any is missing (step 6):

1. Sign up at railway.com with GitHub and take the Hobby plan. When Railway asks to install its
   GitHub app, give it only this repository.
2. `railway login`
3. Create the Google OAuth client ("Google sign-in" below). Its callback URIs only need the domain
   names the bootstrap will give the api, `job-radar.up.railway.app` and
   `job-radar-staging.up.railway.app`; nothing has to be deployed for that.
4. Create the services without deploying, from this repository:
   ```bash
   npm ci --prefix .railway --ignore-scripts    # the pinned SDK railway.ts imports
   railway init --name job-radar
   railway config apply --environment production
   railway environment new staging --duplicate production --json | cat
   railway config apply --environment staging
   ```
   These are the bootstrap's first steps; it skips them when it finds the project and
   environments already there.
5. Set `Auth__OwnerEmail`, `Auth__Google__ClientId`, `Auth__Google__ClientSecret` and
   `ForwardedHeaders__KnownNetworks` on `api` in both environments, each with `--skip-deploys`
   ("Google sign-in" below).
6. `bash scripts/railway-bootstrap.sh` from this repository. It finds the project and environments,
   shows the plan and asks before each apply, asks for the OpenRouter key in a hidden prompt,
   generates the link-signing key, names the domains `job-radar.up.railway.app` and
   `job-radar-staging.up.railway.app` (when free), and deploys `origin/main` once in each
   environment, now with every api setting in place. Before deploying in each environment
   (production, then staging) it checks that `api` has `Auth__OwnerEmail`, `Auth__Google__ClientId`,
   `Auth__Google__ClientSecret` and `ForwardedHeaders__KnownNetworks`; if any is missing it stops
   without deploying that environment, naming the missing variables (never values). It only checks
   that they exist, not that they are right. A stop in staging does not undo production's deploy, and
   running the script again after step 5 deploys production once more. It is safe to run again. If it could not name
   a domain as planned, add the domain it printed to the Google client's redirect URIs before
   signing in.
7. In Railway, for `worker` and `api` in both environments: Settings → Source → automatic deploys
   → Disable. Railway's IaC creates a GitHub service with a deploy trigger on `main`; left on,
   every merge would reach production before staging and the smoke tests.
8. The tokens for the ai-factory: Project → Settings → Tokens, one project token for `staging` and
   one for `production`, typed into the ai-factory's `scripts/setup-railway.sh` on the VPS (ai-factory
   `docs/SETUP.md`, "Railway").

The worker's profile (`Profile__Path`, [PROFILE.md](PROFILE.md)) is a file outside this repository;
until it is set in Railway, the worker runs without one, as it does outside Development.

## Private data

The worker and the API read and write private data (the profile, score reasons and gaps, digests, 👍/👎
ratings) only while the private-data guard is open ([PROFILE.md](PROFILE.md), "The private-data guard").
On Railway it opens only when Railway's own `RAILWAY_ENVIRONMENT_NAME` is `staging` **and**
`PrivateData__Enabled=true` is set on the service. Production never opens it, whatever the flag says,
until encryption of private data at rest ships.

- `PrivateData__Enabled=true` is set **only in staging**, by hand in Railway, on `worker` and `api`
  (both check the guard). It is **never** set in production. `PrivateData__*` is in the `ignore` list
  of `.railway/railway.ts`, so the file neither sets nor removes it, and setting it is a manual
  operator step, not part of `config apply`.
- With the flag missing (or anything other than `true`), staging behaves like production: ingestion,
  extraction and deduplication run; ranking, digest and delivery are skipped; `/digest/feedback`
  answers 503.
- **Accepted risk (Daniel's decision):** the guard trusts Railway's environment name, not the database
  it is pointed at. A staging service whose `ConnectionStrings__JobRadar` were changed by hand to the
  production database would open the guard there and read and write private data in production.
  `railway.ts` builds the connection string from each environment's own `postgres` references, so
  this takes a manual change in Railway. Daniel has accepted this risk. Check the staging variables (`railway config plan --environment staging`) after any manual
  change there.

## Google sign-in (the api)

The api has a single owner, who signs in with Google (OpenID Connect, authorization code with PKCE).
Every route except `/health`, `/signin`, the callback `/signin-oidc` and `/denied` needs that owner's
session. The api **refuses to start** unless all three `Auth` settings are set, and the start error
names the missing setting, so a missing one keeps `/health` from ever answering 200 and the previous
deployment keeps serving.

| Variable (api, both environments) | Value |
| --- | --- |
| `Auth__OwnerEmail` | The one Google account allowed in. Google must report it as verified. |
| `Auth__Google__ClientId` | The OAuth client id below. |
| `Auth__Google__ClientSecret` | The OAuth client secret below. A secret: typed into Railway only. |
| `ForwardedHeaders__KnownNetworks` | The network Railway's proxy connects from, as CIDR (comma-separated for several). |

### The Google OAuth client (once)

1. Google Cloud console → APIs & Services → OAuth consent screen: an External app in Testing (or
   published), with the owner's account as a test user. Scopes: `openid` and `email` only.
2. Credentials → Create credentials → OAuth client ID → Web application. Authorized redirect URIs,
   exactly:
   - `https://job-radar-staging.up.railway.app/signin-oidc`
   - `https://job-radar.up.railway.app/signin-oidc`

   (or the api's actual domain in each environment; Google compares the whole URI). No JavaScript
   origins are needed.
3. Copy the client id and secret into the variables above, in `staging` and `production`, e.g.
   `printf '%s' "$secret" | railway variable set Auth__Google__ClientSecret --stdin --skip-deploys --service api --environment staging`.

### Proxy settings

Railway terminates TLS at its edge and forwards plain HTTP to the api with `X-Forwarded-Proto` and
`X-Forwarded-For`. The api trusts those headers (one hop only) **only** from the networks in
`ForwardedHeaders__KnownNetworks`; empty trusts loopback only. Without the right network the api
believes it runs on `http`, sends Google an `http://…/signin-oidc` callback, and Google refuses it as a
redirect URI mismatch. Set it to the private range Railway's proxy connects from in your project
(see Railway's networking docs; check it on staging). The staging smoke suite (`make e2e` with
`E2E_BASE_URL`) proves it: its `/signin` test requires a Google redirect whose `redirect_uri` starts
with `https://` and ends in `/signin-oidc`. An invalid CIDR stops the api at startup, naming
`ForwardedHeaders:KnownNetworks`.

### Before merging the sign-in change (#62), and before any promotion after it

1. Create the OAuth client and set the four variables above in **both** `staging` and `production`
   (with `--skip-deploys`). Production must have them before the factory promotes: otherwise the
   new api never passes `/health` there.
2. From the PR branch, `npm ci --prefix .railway --ignore-scripts`, then
   `railway config plan --environment staging` and `railway config plan --environment production`:
   neither may remove an `Auth__*` or `ForwardedHeaders__*` variable (both are in `ignore`).
3. After the factory deploys staging: sign in at `https://<staging domain>/` as the owner (the home
   page shows your email), and once with another Google account (it lands on "This account is not
   allowed in", with no session). If the OAuth app is in Testing, that other account must be a test
   user too. On that page press "Try another account": Google must show its account chooser; pick the
   owner and the home page loads. After promotion, production's `/health` answers 200.

Sessions last 8 hours (sliding). The api's Data Protection keys are not persisted, so every redeploy
signs the owner out and old forms expire; sign in again.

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
