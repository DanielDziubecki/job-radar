# Job Radar on Railway

Job Radar runs on [Railway](https://railway.com): a Postgres database, the `worker` and the `api`,
each in two environments, `production` and `staging`. The ai-factory deploys them after a merge:
staging first, the Playwright smoke suite against it (`make e2e`), then production, the health
check, and a rollback if it fails (ai-factory ADR-062).

The project is code: [`.railway/railway.ts`](../.railway/railway.ts), read by Railway's CLI
(`railway config plan|apply`). The SDK it imports is pinned in `.railway/package.json` and its
lockfile.

## What the file owns

- `postgres`: the `pgvector/pgvector:0.8.1-pg17` image, the same string as the `image:` in
  `docker-compose.yml` and `PostgresImage.Name` in
  `tests/JobRadar.Api.Tests/Support/PostgresImage.cs`; the three must stay equal. Railway Postgres
  must provide pgvector (0.8 or later, as in that image): the `AddOfferSearchIndexes` migration
  (#126) runs `CREATE EXTENSION IF NOT EXISTS vector`, and either the role in
  `ConnectionStrings__JobRadar` may create the extension or an admin installs it beforehand.
  Otherwise `migrate` exits non-zero, the worker's pre-deploy fails and the previous API keeps
  serving. Changing this image touches the live data volume:
  it goes through "Postgres image cutover" below, never the plain plan-and-apply.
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
  password is in the file), `Digest__FeedbackBaseUrl` (the api's own public domain) and, on `api`
  only, `Llm__ApiKey` as a reference to the worker's secret (`${{worker.Llm__ApiKey}}`), so no key
  value is in the file ("/Ask on the api" below).

Every other variable on these services is owned by the file too, except the ones in `ignore`: the
worker's secret `Llm__ApiKey` and `Digest__LinkSigningKey`, the api's Google sign-in settings `Auth__*` and
its proxy networks `ForwardedHeaders__*` (see "Google sign-in" below), the optional
`Telemetry__*` and `Profile__Path`, `PrivateData__*` (see "Private data" below), and the worker's LLM and cost settings `Llm__Steps__*`,
`Llm__Embeddings__*`, `Llm__Limits__*`, `CostProjection__*` and `Ranking__Cascade__*` ("Cost approval" below), the worker's prompt settings `Prompts__*` ("Prompts" below), and the api's market settings `Llm__Steps__Market{Classify,Filters,Rerank,Answer}__Model`, `Llm__Embeddings__Model` and `Llm__Limits__*` ("/Ask on the api" below). Those live only in Railway. A variable added by hand in Railway and not ignored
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

The owner's profile is the `owner_profile` row, edited on the api's `/profile` page while the private-data guard is
open ([PROFILE.md](PROFILE.md)). The legacy file (`Profile__Path`) is only the fallback when there is no row; with
neither, each run skips ranking, digest and delivery ("no profile") and still succeeds. The worker's pre-deploy
`migrate` adds the table (`AddOwnerProfile`); back up `owner_profile` before any rollback past it
([DATABASE.md](DATABASE.md), "The owner's profile").

## /Ask on the api

The market workflow behind `/Ask` runs in `api` and needs the same OpenRouter access the worker has:

- `Llm__ApiKey` on `api` is managed by `.railway/railway.ts` as a reference to the worker's secret
  (`${{worker.Llm__ApiKey}}`), resolved per environment. No key value is in the file, and the
  bootstrap does not change.
- Set by hand in Railway on `api`, kept by `ignore` (values never in the repo):
  `Llm__Steps__MarketClassify__Model`, `Llm__Steps__MarketFilters__Model`,
  `Llm__Steps__MarketRerank__Model`, `Llm__Steps__MarketAnswer__Model`, `Llm__Embeddings__Model`
  and the optional `Llm__Limits__*` (unset = code defaults).
- `Llm__Embeddings__Model` on `api` must equal the worker's: query vectors must match the archive's
  pinned model.
- Set the model variables in staging, where the milestone runs `/Ask`. Production may leave them
  unset; `/Ask` then reports that the LLM is not configured. The key reference resolves in both
  environments, because the bootstrap sets the worker key in both.

After setting them, check `railway config plan --environment staging` (the apply steps in "Setting
it up" above) to confirm the file leaves them alone. Config apply does not deploy: the next staging
deployment picks the variables up. Before the eval (M1-T9), verify with one `/Ask` request in
staging; never print the key.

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

## Staging rehearsal: `run-pipeline` and `scheduler`

The worker image ships the synthetic fixture offers in `/app/Fixtures` (`src/JobRadar.Worker/Fixtures`; the image
build fails without them). Three one-shot worker commands rehearse the daily pipeline in staging. Each prints only
`key=value` lines on stdout, logs to stderr (content-free) and exits 0 (no stage failed), 1 (a stage or the command
failed) or 2 (refused, or bad arguments):

- `dotnet JobRadar.Worker.dll run-pipeline [--rehearsal | --batch <id>] [--preview]` runs the daily pipeline once
  under the run lock it shares with the scheduler (a Postgres advisory lock; it waits as long as a run holds it) and
  prints `run_id=`, `digest_id=<id|none>`, `fixture=<off|guard_closed|folder_missing|ingested|rehearsal>`,
  `input_mode=<cv|fallback|none>` (the ranking input of the run's snapshot: CV-backed under a valid cost approval,
  the fallback input, or `none` when the Ranking stage did not complete), `hard_filter_rejections=<count>` and
  `hard_filter_rejection_ids=<ids>` (the offers the hard filters rejected before scoring, in order) and
  `status=<succeeded|failed>`. `--rehearsal` first ingests a fresh batch: one offer per `*.json` template in
  `Ingestion__Sources__fixture__Directory`, whose title, company, URL and external id carry a new 12-hex
  `rehearsal_id`, so the exact dedup keys (URL, company and title, content hash) can't match an earlier batch. The run
  then selects only from that batch. Expected, not guaranteed: embedding similarity keeps every batch offer in a group
  of its own, and the run publishes a populated digest that lists only that batch's offers. A run can still finish
  with an empty digest or none; the release-candidate check below verifies the outcome. `--batch <id>` ingests nothing
  and selects only from that earlier batch, with the same expectation. With either it adds `rehearsal_id=`, `batch_offers=`,
  `batch_embedded=` (offers with a current embedding for the configured model) and `batch_new_groups=` (dedup groups of
  the batch with no member outside it and in no earlier digest). `--preview` ranks and selects but writes no digest
  and delivers nothing; it adds `preview_offer_ids=` (the would-be digest, in order). A rehearsal preview also adds
  `preview_offer_companies=` (each top-N offer's company, comma-separated in the same order), so a Company filter can
  be saved from the report alone. Both batch modes refuse with
  `refused=guard_closed` while the private-data guard is closed, before any query; `--rehearsal` refuses with
  `refused=folder_missing` without the folder. The guard is checked again once the run lock is held, so a guard that
  closed during the wait still refuses. Any other argument (a misspelled `--preview`, say) refuses with
  `refused=bad_arguments` and runs nothing. In a batch run, an offer whose extraction or ranking request failed
  (deferred) fails the run (`status=failed`, exit 1) before anything is previewed or published, so a preview never lists
  a partial ranking that a later publication would change: run the same `--batch <id> [--preview]` again. It ignores
  the scheduler's paused flag. A run without a batch (every scheduled run, a plain `run-pipeline`) never selects
  rehearsal offers, so a previewed batch stays eligible until `--batch <id>` publishes it.
- `scheduler` takes exactly one action; any extra argument gives `refused=bad_arguments` (exit 2) and changes nothing.
- `dotnet JobRadar.Worker.dll scheduler pause` sets `pipeline_scheduler.paused`, then waits (no time limit) for a run
  in progress to end; once it prints `scheduler=paused`, no run is in progress and every due scheduled run is skipped
  (logged at Information) until `dotnet JobRadar.Worker.dll scheduler resume` prints `scheduler=resumed`.
- `dotnet JobRadar.Worker.dll scheduler status` prints `scheduler=<paused|running>`, `run_in_progress=<true|false>`
  (whether a run holds the run lock right now, probed without waiting) and `last_scheduled_run_start=<UTC|none>`
  (when the last due scheduled run started processing, even one then skipped while paused; manual `run-pipeline`
  runs never change it). It changes nothing. The final staging check below reads it as its evidence that no
  scheduled run happened during the check.

The Fixture settings are **staging only**: `worker/Ingestion__Sources__fixture__*` is in the `ignore` list of
`.railway/railway.ts`, like `PrivateData__*` and the model settings (`worker/Llm__Steps__*`, `worker/Llm__Embeddings__*`),
so the file neither sets nor removes them. **Production gets none of these settings**: there the fixture source stays
off, the guard stays closed (a Fixture source would be skipped with `guard_closed` anyway) and `/health` stays 200.

### Where to run the commands

Run every command below **inside the deployed staging `worker` container**, where `/app/Fixtures` and
`/app/JobRadar.Worker.dll` exist: `railway ssh --service worker --environment staging` (or the "SSH" / shell of the
running `worker` deployment in the Railway dashboard, which is the same container), then `cd /app` once. Do **not**
use `railway shell` or `railway run`: both run on your own machine with the service's variables injected, so they
see no `/app/Fixtures` and `run-pipeline --rehearsal` refuses with `refused=folder_missing`.

### The runbook

1. **Set the variables in staging only**, by hand on `worker`: `PrivateData__Enabled=true` (also on `api`),
   `Ingestion__Sources__fixture__Directory=/app/Fixtures` (leave `Ingestion__Sources__fixture__Enabled` unset or
   `false`: the scheduled run then ingests no Fixture offers), the model settings (`Llm__Steps__Extraction__Model`,
   `Llm__Steps__Ranking__Model`, `Llm__Embeddings__Model`) and `Llm__ApiKey`. Redeploy the worker. Note the commit SHA
   of the `worker` deployment (Railway → `worker` → Deployments): the evidence names it.
2. **Preflight.** The profile is saved on the API's `/profile` page (without one, Ranking and Digest are skipped with
   `no profile` and no digest is published). Its hard filters must let a made-up offer through: the rehearsal offers
   are titled `Rehearsal Engineer …` at `Rehearsal Company …` with arbitrary extracted fields, so a company, skill,
   seniority, work-mode, contract, location or salary deal-breaker can reject them all. Remove such deal-breakers for
   the rehearsal (note them privately and restore them afterwards).
3. **Private baseline** (off the issue, never posted): note the digests listed on `/digests`, and open at least one
   earlier digest's page (`/digests/<id>`) that has a rated item; note which item and its rating. Ratings are given on
   a digest's page, not on `/digests`. If an earlier populated digest exists but nothing on it is rated, rate one item
   now. If staging has no earlier populated digest, the preservation check is **blocked**: record it as `blocked`,
   never as a pass.
4. **Open the container shell** and go to the app folder (see "Where to run the commands"):
   ```bash
   railway ssh --service worker --environment staging
   cd /app
   ```
5. **Pause** once, for the whole rehearsal: `dotnet JobRadar.Worker.dll scheduler pause`. Wait for
   `scheduler=paused`. From here on, step 10 (resume) is **mandatory**, whatever happens, including an early abort.
6. **Optional: rehearse with preview**: `dotnet JobRadar.Worker.dll run-pipeline --rehearsal --preview`. Note
   `rehearsal_id`, `preview_offer_ids` and `preview_offer_companies`; `digest_id` is `none`. Then publish that batch with
   `dotnet JobRadar.Worker.dll run-pipeline --batch <rehearsal_id>` (the quoted id); its digest is expected to list
   exactly `preview_offer_ids`, in order. This pair is a debugging aid, not part of the release-candidate check.
7. **Release-candidate run 1**: `dotnet JobRadar.Worker.dll run-pipeline --rehearsal`. It passes when it exits 0 and
   prints `batch_offers=3`, `batch_embedded=3`, `batch_new_groups=3` (one offer per template: `offer-001.json` to
   `offer-003.json`), `status=succeeded` and a `digest_id` other than `none`. If it does not pass, skip run 2 and go to
   step 10.
8. **Release-candidate run 2**: `dotnet JobRadar.Worker.dll run-pipeline --rehearsal` again, right after run 1. It
   passes on the same conditions, and its `rehearsal_id` and `digest_id` must both differ from run 1's.
9. **Read back**, signed in as the owner on the staging API: open `/digests/<digest_id>` for each run. Each has at
   least one item, and every item's title carries that run's `rehearsal_id`. Then revisit the baseline: every baseline
   digest is still on `/digests`, and the baseline rated item still shows the same rating.
10. **Resume**, always (after a pass, a failure or an abort): `dotnet JobRadar.Worker.dll scheduler resume`. Confirm
    `scheduler=resumed` before posting anything. If it is not printed, run it again until it is.

### Reading the counts

The three counts are a pass check, not a diagnosis; anything other than `batch_offers=batch_embedded=batch_new_groups=3`
fails the rehearsal. Likely causes, to investigate in the follow-up:

- `batch_offers` lower than 3: the image shipped fewer templates (`/app/Fixtures`).
- `batch_embedded` lower than `batch_offers`: an offer has no current embedding for the configured model (model
  settings, limits) or its extraction failed.
- `batch_new_groups` lower than `batch_offers`: an offer was not extracted or grouped, or, when `batch_embedded`
  equals `batch_offers`, possibly a similarity merge by the deployed embedding model, either of two offers inside the
  batch or of a batch offer with an existing group (an older offer, or a group already in an earlier digest).

### Failure path

A rehearsal **fails** when any pass condition above is unmet: a non-zero exit, `status=failed`, a count lower than
`batch_offers` (or `batch_offers` other than 3), `digest_id=none`, the same `rehearsal_id` or `digest_id` in both runs,
or a readback that finds a digest missing or empty, an item title without its run's `rehearsal_id`, a baseline digest
missing from `/digests` or a changed baseline rating. Then: stop (skip the remaining runs), run step 10 and confirm
`scheduler=resumed`, post the failing `key=value` lines and the yes/no checks as below, marked **failed**, and open a
follow-up ticket. Do not change code or settings to make it pass inside the rehearsal.

Sample: failed (low count)
```text
rehearsal_id=<12 hex>
batch_offers=3
batch_embedded=3
batch_new_groups=2
status=succeeded
```

Sample: failed readback (counts pass, digest empty), most likely the profile or its hard filters (preflight), not
a dedup merge
```text
batch_offers=3
batch_embedded=3
batch_new_groups=3
status=succeeded
digest_id=<id>
readback: digest has at least one item: no
```

### Evidence to post

On the issue or its PR, content-free only:

- the deployed `worker` commit SHA;
- for each run, the printed `key=value` lines (`run_id`, `digest_id`, `fixture`, `rehearsal_id`, `batch_offers`,
  `batch_embedded`, `batch_new_groups`, `status`) and its exit code;
- the `scheduler=paused` and `scheduler=resumed` lines;
- the readback checks as yes/no (or `blocked`): each new digest has at least one item; every item title carries its
  run's `rehearsal_id`; every baseline digest is still on `/digests`; the baseline rating is unchanged.

Never post offer text or titles, the profile, hard filters, reasons, ratings, logs or screenshots.

For production, list the worker's variable names in Railway (never their values) and check that no
`Ingestion__Sources__fixture__*`, `PrivateData__*`, `Llm__Steps__*` or `Llm__Embeddings__*` setting exists, and that
`/health` answers 200.

## Final staging check (M1)

The milestone ends with one proof on **one staging build, with the scheduler paused**: CV-backed ranking under a
cost approval, a stored 👍, and a hard filter that removes an offer from the would-be top N of the **same
unpublished batch**. Run it after #66 (M1-T7), #67 (M1-T8), #68 (M1-T9) and #71 (M1-T12) have merged and deployed,
on a build that also carries this checklist's own worker evidence contracts (the part of #101 it ships):
`scheduler status` (paused/running, run in progress, last scheduled run start), the run's `input_mode` (CV-backed or
fallback), the publishing run's hard-filter rejection ids and the rehearsal preview's offer-to-company mapping
(`preview_offer_companies`). The helper and this checklist are gated on those
contracts: `start` fails before any pause or write when `scheduler status` is unavailable, and the preflight below
fails when the deployed SHA lacks a dependency. The live rehearsal is a post-deploy manual test (the factory cannot
run real staging); production promotion stays as the factory does it (ADR-062).

The helper is `scripts/staging-check.sh`, with its SQL in `scripts/staging-check/`. `start` verifies the target,
prints the active api and worker deployment ids and commit SHAs, writes a state file (start time, ids, commits,
last scheduled run start) to a 0700 directory outside the repository
(`${XDG_STATE_HOME:-~/.local/state}/job-radar/staging-check`; an `XDG_STATE_HOME` inside the checkout is refused),
copies `owner_profile` and `owner_cv` into the
ad-hoc `staging_check_owner_profile` and `staging_check_owner_cv` tables **inside the staging database** (no EF
migration, nothing private on disk), then runs `scheduler pause` and confirms paused with no run in progress.
`finish` verifies the target again, records the deployments and scheduler status **before** the restore and again
**after** it, immediately before resuming (so a deployment that lands during the restore still fails the check),
restores the owner rows in one transaction (deleting a row that did not exist before), drops the backup tables, runs
`scheduler resume`, confirms running and prints one PASS/FAIL evidence line. It never touches `digests`,
`digest_items` or `digest_feedback`: earlier digests and ratings are kept. It resumes the scheduler in every case,
including a failed step, and raw database diagnostics (which can carry a failing row) never reach its output or
files, and the restore transaction keeps them out of the Postgres server logs too: only ids, commits, dates, row
counts and PASS/FAIL. Deployment evidence comes from the Railway deployment list itself: every history record's
UUID `id` and `createdAt`, and the selected active (newest SUCCESS) record's `meta.commitHash` (the CLI's real SHA
field); a history record missing its id or createdAt, an id that is not a Railway UUID, or an active record without
a full 40-hex SHA, makes the list unusable. The scheduler's last scheduled run start must be a UTC timestamp (or
`none`); any other value is refused as unavailable status. The wrong-project refusal is a fixed message: unexpected
metadata values never reach the output or the state files. An older non-Git deployment without commit metadata is
normal history and does not refuse the check.
`start` records its time **before** the first deployment snapshot, so a deployment created during startup (while the
worker SSH, the tunnel and the probe run) is newer than that cutoff and fails the check at `finish` even when the
active id never changes.

Needs: Railway CLI 5.91.2+ (logged in, this checkout linked to `job-radar`), node, bash and `psql` on the operator
machine. Every Railway call the helper makes names `--environment staging`.

### The connection: a tunnel the helper opens and verifies

The staging postgres URL is private-network (`.railway/railway.ts`): it is **not reachable from a checkout**. The
helper opens its own authenticated tunnel, `railway connect postgres --environment staging --ssh --tunnel-only`
(psql through an SSH tunnel authenticated by your Railway login against the linked project's staging `postgres`
service; never `railway connect` without `--ssh`), reads the local port from the tunnel's own output, and closes the
tunnel on exit. It never uses an operator-supplied or ambient port, so a stale or unrelated listener cannot receive
a write. You do not open a tunnel by hand.

The helper reads `PGUSER`, `PGPASSWORD` and `PGDATABASE` from the staging `postgres` service through the Railway
CLI (never printed), clears **every** inherited `PG*` variable first (`PGHOSTADDR`, `PGSERVICE`, `PGOPTIONS`, an
exported `PGPASSWORD`, …; see [DATABASE.md](DATABASE.md)), then exports only the verified values with
`PGHOST=127.0.0.1` and the tunnel port, and runs `psql --no-psqlrc` so no startup file overrides them. Before any
write or pause it proves the connection read-only (`SELECT 'probe=1'`) **and verifies the database identity**:
`current_database()` and `current_user` must equal the staging service's `PGDATABASE` and `PGUSER`. A reachable but
unrelated database is refused (`database identity mismatch`), before any backup, restore or pause. Backup, restore
and recovery all use this same verified connection.

### Preflight (before `start`)

1. **One build with every dependency.** Record the active api and worker commit SHAs (the helper prints them at
   `start`; Railway → service → Deployments shows them too). They must be equal. Matching SHAs alone do not prove
   the build: for each of the four dependency merges (#66, #67, #68, #71) and this checklist's own merge (which
   carries the worker evidence contracts, the part of #101 it ships), take its merge commit SHA from the PR page
   and check `git fetch origin && git merge-base --is-ancestor <merge-sha> <deployed-sha>`. Any missing ancestry,
   or missing evidence, is a **failed preflight**: do not start.
2. **The worker evidence contracts (the part of #101 this checklist ships).** The deployed worker must print all
   three. Verify before starting:
   - `dotnet JobRadar.Worker.dll scheduler status` prints `scheduler=` (paused/running), `run_in_progress=` and
     `last_scheduled_run_start=`. A refusal (`refused=bad_arguments`) means the build lacks the contracts: stop.
     `start` checks this too and fails before any pause or write.
   - `run-pipeline` prints the run's `input_mode` (CV-backed or fallback). Steps 5 and 7 below read it; a build
     that does not print it cannot prove CV-backed ranking: stop. A rehearsal preview also prints
     `preview_offer_companies` beside `preview_offer_ids`; step 6 needs it to save the exact Company filter.
   - the publishing run prints its hard-filter rejection ids (count and ids, before scoring). Step 7 reads them;
     a build that does not print them cannot prove the top-N removal: stop.
   Missing evidence is a **failed preflight**, never a reason to substitute an unchanged digest id.
3. **Timing.** Do not start within an hour of `Pipeline:RunAt`, and the whole check must not span `RunAt`: the
   scheduler fires once a day at that time, and the pause is the only thing keeping it from firing mid-check.
4. **Private baseline** (off the issue, never posted): note every digest id listed on `/digests`, even when the
   archive is empty, and open an earlier digest (`/digests/<id>`) that has a rated item if one exists; note which
   item and its vote. If no earlier item is rated, mark the vote comparison **not applicable** — do not rate one to
   make the check pass, and do not block the check on empty staging. An empty archive is a valid baseline: you
   compare against it in step 10 below (every baseline digest still listed; the earlier vote unchanged where one
   existed), **before** choosing `finish --result pass`.

### The checklist (in order)

Run the worker commands inside the deployed staging worker container (`railway ssh --service worker
--environment staging`, then `cd /app`; see "Where to run the commands"). From here on, `finish` is **mandatory**,
whatever happens, including an early abort.

1. `bash scripts/staging-check.sh start` — must exit 0. It refuses a wrong project, a missing staging service,
   differing api/worker commits, an unusable deployment list (a history record without a UUID id or createdAt, or
   an active record without a full 40-hex `meta.commitHash`), a state directory inside the checkout, an unreachable
   or unrelated database, or existing `staging_check_*` tables (`unfinished check: run finish --result fail`),
   without pausing or writing and without replacing an existing state file. If the pause cannot be confirmed it
   resumes itself; when it cannot confirm the resume it prints `scheduler not resumed` and the recovery commands
   below.
2. `dotnet JobRadar.Worker.dll cost-project` with the deployed pinned settings — **approval required** (exit 0,
   "Cost approval" above). No approval: fail, go to `finish --result fail`.
3. On `/profile`: save **fictional** preferences containing a made-up canary word 1 (note it privately), and
   **clear all hard filters**.
4. On `/cv`: upload a **fictional** CV containing a second made-up canary word 2.
5. `dotnet JobRadar.Worker.dll run-pipeline --rehearsal --preview` — it must print the **CV-backed** input mode
   (`input_mode`; a fallback mode, or no input mode at all, fails the check), the batch id (`rehearsal_id`), the
   would-be top N (`preview_offer_ids`) and each top-N offer's company (`preview_offer_companies`, comma-separated
   in the same order as the ids). Pick one offer **from that list**, preferably one whose company is unique in the
   batch; note its id and the company printed at the same position.
6. On `/profile`: save exactly **one Company hard filter** with the company printed for the chosen id in step 5 —
   the exact value from `preview_offer_companies`, never a guess from a fixture name (everything else stays
   cleared).
7. Publish the **same, still unpublished batch**: `dotnet JobRadar.Worker.dll run-pipeline --batch <rehearsal_id>`.
   It must not print the fallback input mode, and its hard-filter rejection report must name **exactly the chosen
   offer id** (count 1) among the rejections **before scoring**: the offer was in the preview's top N and the
   filter removed it. No rejection report at all fails the check (worker evidence contract missing). Note the `digest_id`.
8. Read the digest back by id, signed in as the owner: `/digests/<digest_id>`. The chosen offer is **absent**; every
   item shows title, company, salary, reason and gaps.
9. Rate one item 👍 and reload the page: the vote stays.
10. **Compare the baseline** (preflight step 4): every baseline digest is still listed on `/digests`, and the
    baseline rated item still shows the same vote where one existed (otherwise not applicable). Any mismatch:
    `finish --result fail`, never `--result pass`.
11. **Find the rehearsal traces, then search for both canaries.** In Langfuse (project `job-radar`), first find
    the trace of the preview run and the trace of the publishing run (service `job-radar-worker`, around the times
    you ran them; the one-shot command exports them without the scheduler running). If either trace is missing,
    an empty canary search proves nothing: fail. Then search for both canaries in the Railway logs of **both**
    services (`api` and `worker`, staging) and in the Langfuse traces: neither canary may appear. A hit is a
    private-data leak: fail.
12. `bash scripts/staging-check.sh finish --digest <digest_id> --result pass` — it records the deployments and
    scheduler status before the restore and again after it, immediately before resuming, restores the owner rows,
    resumes, confirms running and prints the evidence line. PASS only when everything held **and** a numeric digest
    id was given; `--result pass` without a digest id still restores and resumes but reads FAIL
    (`reason=missing_digest`).

**After any failed step, still run `finish`**: `bash scripts/staging-check.sh finish --result fail` (add
`--digest <id>` when you have one). It restores and resumes even without a digest id, and even when the local state
file is lost (the backup lives in the staging database). The original profile and CV are back afterwards; the
fictional rows, the test filter and the canaries are gone.

### Fail conditions

The check **fails** (evidence FAIL, `finish --result fail`) when any of these holds:

- the api and worker commits differ, or a deployment id or commit changes during the check (including while the
  restore runs), or a new api or worker deployment is created after the start cutoff (recorded before the first
  deployment snapshot, so one created during startup counts);
- the deployed SHA lacks one of the four dependency merges or this checklist's own merge (the worker evidence
  contracts), or any worker evidence contract is unavailable
  (`scheduler status`, the run's `input_mode`, the publishing run's rejection ids);
- `cost-project` gives no approval;
- a run prints the fallback input mode;
- the chosen offer is not in the preview's top N;
- a scheduled run executes between preview and publication: the status was not paused with no run in progress, the
  last scheduled run start changed between `start` and `finish`, or the check spanned `Pipeline:RunAt`;
- the publishing run does not print the chosen offer as rejected before scoring (rejection ids not exactly the
  chosen id);
- the chosen offer appears in the published digest;
- the 👍 is not stored after a reload;
- a baseline digest is missing from `/digests`, or an earlier vote that existed changed;
- a canary appears in a staging log or a Langfuse trace, or a rehearsal trace (the preview or the publishing run)
  is missing from Langfuse, so the canary search proves nothing;
- `--result pass` is given without a numeric digest id;
- the restore fails, or the scheduler cannot be confirmed running after the resume.

### The evidence line

`finish` prints one line, content-free, naming all four service-specific SHAs so a worker-only change is visible:

```text
staging-check date=<UTC> start=<start UTC> api_start=<id> api_finish=<id> worker_start=<id> worker_finish=<id> api_commit_start=<sha> api_commit_finish=<sha> worker_commit_start=<sha> worker_commit_finish=<sha> digest=<id|none> result=<PASS|FAIL> reason=<code>
```

`reason` is `ok` on PASS; on FAIL it names the cause (`deployment_changed`, `commit_changed`, `new_deployment`,
`not_paused`, `run_in_progress`, `scheduled_run_changed`, `status_unavailable`, `deployments_unreadable`, `missing_digest`, `result_fail`,
`restore_failed`, `connection_failed`, `state_missing`, `state_update_failed`, `scheduler_not_resumed`,
`target_check_failed`). Post the line on the issue with the yes/no checks (CV-backed mode, rejection ids exactly the
chosen id, offer absent, vote survived the reload, baseline kept or not applicable, canaries absent). Never post
offer text, the profile, the CV, filter values, the canaries, logs or screenshots.

### Manual recovery

**Resume the scheduler** (when `finish` printed `scheduler not resumed`, or the helper cannot run):

```bash
railway ssh --service worker --environment staging
cd /app
dotnet JobRadar.Worker.dll scheduler resume   # repeat until it prints scheduler=resumed
```

**Restore the owner rows**: always through the helper — `bash scripts/staging-check.sh finish --result fail`. It
verifies the linked project, opens and verifies its own staging tunnel, restores in one transaction with raw
database diagnostics withheld, and resumes; it works without a digest id and without a local state file (the backup
lives in the staging database). **Never run `scripts/staging-check/restore.sql` with raw `psql`**: a constraint
failure prints the failing row, which can carry the original profile or CV, and an ambient `PGHOSTADDR` can send the
write to another server. The restore transaction also sets `log_error_verbosity = 'terse'` so a failing row's text
cannot reach the **Postgres server logs** either; only a superuser can set that, so if the staging postgres role
cannot apply the protection the restore refuses before touching a row (Railway's staging `PGUSER` is the superuser
`postgres` role). If the helper itself cannot run, fix its prerequisites (Railway login and a checkout linked
to `job-radar`, node, psql, bash) and run it again; the backup tables stay in the staging database until a verified
restore. The restore is one transaction: on any error it rolls back whole, the owner rows and the backup tables stay
as they were, and `finish` prints the retry command. After a verified restore, confirm the scheduler is running
(above) and re-check `/profile` and `/cv` in the app.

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

## Cost approval: the `cost-project` command

The LLM budget is $30 a month (D5). Before anything priced is allowed to grow (CV-backed ranking, M1-T12, runs only
under a valid approval), run the worker's `cost-project` command in the environment, for example from its Railway
shell:

```bash
dotnet JobRadar.Worker.dll cost-project
```

It reads the deployed settings, projects the **worst-case** monthly bill of every request the worker allows, and at
or under $30 records a row in `cost_approvals` (`docs/DATABASE.md`) for this environment (`RAILWAY_ENVIRONMENT_NAME`).
The approval is bound to a hash of every assumption below and is valid for 30 days; changing a model, a limit, a
retry count, a price field, a volume or `Llm__BaseUrl` invalidates it, so run the command again after any such change.
Nothing runs it automatically.

Exit codes: `0` approved (logged with the projected total, its share of the budget and a per-step breakdown;
above 80% of the budget, $24, it is logged as a warning and the row has `warning = true`); `2` no approval, with one
reason code logged (`unpinned_model`, `unsupported_route`, `missing_price`, `invalid_price`,
`unsupported_token_bound`, `uncovered_charge`, `invalid_limit`, `invalid_volume`, `invalid_retries`,
`invalid_cascade`, `invalid_prefilter`, `unsupported_endpoint` or `over_budget`) and at most the setting's name; `1` an operational failure (the database,
say), logged with the exception type only.

What it needs, all as worker variables in Railway:

- **Pinned models.** `Llm__Steps__Extraction__Model`, `Llm__Steps__Ranking__Model` and `Llm__Embeddings__Model` must
  be plain `vendor/model` slugs (lowercase). A preset (`@…`) or `openrouter/…` router gives `unpinned_model`, a
  `:variant` gives `unsupported_route`. `Llm__BaseUrl` must be unset or the OpenRouter default. With the cascade on
  (below), `Llm__Steps__Screening__Model` must be a pinned slug too, under the same rules.
  The embedding model is pinned to the search schema: `Llm__Embeddings__Model` must stay
  `openai/text-embedding-3-small` (1536 dimensions, the shipped `appsettings.json` default), the model
  `offer_embeddings.embedding vector(1536)` and its HNSW index are built for. Changing it is a tracked
  decision, not a config tweak: it requires re-embedding the archive and an eval run
  (`docs/PRODUCT_PLAN.md`), even when the new model has the same output dimension; a model with other
  output dimensions also needs a migration that changes the column (`docs/DATABASE.md`).
- **All six limits, set explicitly.** `Llm__Limits__Extraction__MaxInputTokens` and `__MaxOutputTokens`,
  `Llm__Limits__Ranking__MaxInputTokens` and `__MaxOutputTokens`, `Llm__Limits__Embeddings__MaxInputTokens` and
  `__MaxBatchSize`, each a whole number of at least 1. These are the limits the worker enforces: a chat request whose
  complete JSON body is over MaxInputTokens UTF-8 bytes is refused before sending (the offer is stored as
  `Failed`/`input_too_large`), every chat request carries `max_tokens` = MaxOutputTokens, an embedding input over its
  limit is never sent, and embedding calls hold at most MaxBatchSize inputs. Nothing is ever truncated. Without these
  settings the worker uses built-in defaults (64000/4096, 64000/2048, 8000 and 16; screening 64000/256), but `cost-project` gives
  `invalid_limit`. Only an absent variable takes its default: a blank one is refused like a malformed one (the call
  fails naming the setting, nothing is sent), so delete a variable to go back to the default. With the cascade on,
  `Llm__Limits__Screening__MaxInputTokens` and `__MaxOutputTokens` are required as well, under the same rules.
- **Retries.** `Extraction__MaxAttempts` and `Ranking__MaxAttempts` (1–5, default 2 when the variable is absent; a
  blank or non-numeric value gives `invalid_retries`). Every attempt is priced in full, failed ones included. Both
  variables are in the config-as-code ignore list (`.railway/railway.ts`), so a config apply keeps a value set in
  Railway.
- **One price entry per model**, `CostProjection__Prices__<n>__…` with `<n>` = 0, 1, 2…, every field required
  (an omitted field is never read as zero). Every entry is validated, also one for a model no step uses:
  - `Model`: the slug, a plain lowercase `vendor/model` slug like the step models (surrounding spaces are trimmed).
    It is checked on every entry, also one for a model no step uses: a preset (`@…`), an `openrouter/…` router, a
    `:variant` or any other malformed slug (`Vendor-B/Rank-2`, `vendor-b`) gives `invalid_price`, so a malformed slug
    can never hide a higher price behind a model no step uses. A typo that still forms a well-formed slug
    (`vendor-b/rank-3` for `vendor-b/rank-2`) is accepted as an entry for a model no step uses: check every `Model`
    against the step models before you run the command.
  - `InputUsdPerMillionTokens`, and for chat models `OutputUsdPerMillionTokens`: the **highest** rates of any
    provider OpenRouter may route the slug to, as invariant decimals (`0.15`, `1.5e-1`), each greater than zero (a
    zero token rate gives `invalid_price`; the output rate may be left out only for an embedding model, by deleting
    the variable: a blank value is malformed and gives `invalid_price`). A minus sign (even on `-0`
    or a value that would round to zero), `NaN` and infinities give `invalid_price`. A value must be exactly
    representable as a decimal: once trailing zeros are dropped it has at most 28 decimal places, and its digits
    scaled to those places must not exceed 79228162514264337593543950335 (so `1.0000000000000000000000000001` and
    `79228162514264337593543950335` are accepted, but `8.0000000000000000000000000001`, `1e-29` and `8e28` give
    `invalid_price`). These rules hold for every numeric price field.
  - `RequestOverheadTokens`: extra input tokens a request may count beyond its bytes (message framing); `0` allowed.
  - `RequestUsd`: any flat per-request charge; `0` allowed.
  - `TokenBound` = `utf8-bytes`: your statement that the model counts at most one input token per UTF-8 byte (plus
    the overhead) and at most `max_tokens` output tokens.
  - `Coverage` = `all-charges`: your statement that the rates plus `RequestUsd` cover every charge on every route,
    failed attempts included. Anything else gives `uncovered_charge`.
  Several entries for one model are allowed; the highest value of each field is used for the projection, and every
  entry is part of the approval's hash, so changing any of them (a lower one included) invalidates the approval.
  The command reads each entry once and uses those same validated values for the projection and the hash, so an
  approval always names the prices it was computed from.
  An entry with any field set but a missing, blank or malformed `Model` gives `invalid_price`: it is never silently
  dropped.
- **Volumes**, upper bounds on paid work with backlog and retries included: `CostProjection__Volumes__ExtractedOffersPerDay`,
  `__RankedOffersPerDay` and `__EmbeddedInputsPerDay` (each at least 1), `__CvReplacementsPerMonth` and
  `__OffersRescoredPerCvReplacement` (each 0 or more). `__RankedOffersPerDay` and `__OffersRescoredPerCvReplacement`
  bound the offers **due before the prefilter**, the backlog and the offers it later marks `Cut` included: the
  ranking step prices every declared due candidate (worst case: a fail-soft skip of the prefilter ranks them all),
  and the prefilter step separately prices the embeddings for that same pool, so declaring only the kept offers
  would leave both ranking calls and paid embedding inputs out of the approval.
- **The ranking cascade.** `Ranking__Cascade__Enabled` (default false when absent; a non-boolean value gives
  `invalid_cascade`) turns on the cheap screening model before strong ranking. While it is on, `cost-project`
  also requires `Llm__Steps__Screening__Model` (pinned), both `Llm__Limits__Screening__*` limits and a price entry
  for the screening model, and prices one screening call per ranked and per rescored offer (never retried, worst
  case: every offer falls through to the strong model). The flag, the screening model and its limits join the
  approval's hash, so turning the cascade on or off invalidates an approval recorded with the other value. While it
  is off, stray screening model and limit settings change neither the projection nor the hash; a screening price
  entry still changes the hash, like any price entry. All of these variables are in the config-as-code ignore list
  (`.railway/railway.ts`), so a config apply keeps values set in Railway.

  **Rolling the cascade out** (manual; nothing enforces approvals at run time today):
  1. Pause the scheduler: `dotnet JobRadar.Worker.dll scheduler pause`.
  2. Set `Ranking__Cascade__Enabled=true`, `Llm__Steps__Screening__Model`, both `Llm__Limits__Screening__*` limits
     and the screening model's `CostProjection__Prices__<n>__*` entry in Railway, and redeploy the worker so it
     picks them up.
  3. Run `dotnet JobRadar.Worker.dll cost-project` until it exits 0 (fix the setting it names and run it again).
     Only then resume (`scheduler resume`) or run `run-pipeline`.
  4. If `cost-project` refuses and the settings cannot be fixed, set `Ranking__Cascade__Enabled` back to false
     (and redeploy) before resuming. Adding or changing any price entry already voids existing approvals, cascade
     on or off, so re-run `cost-project` after any price change.
- **The vector prefilter.** `Ranking__PrefilterTopN` (optional, default 0 = off when absent; a negative or
  non-integer value gives `invalid_prefilter`) keeps only the N due offers nearest the profile by pgvector cosine
  distance before screening and scoring; every other due offer is stored as a done `Cut` score row and never
  reaches a chat model. While it is above 0, `cost-project` adds a `prefilter` step at the embedding model's price:
  31 profile requests a month, 31 × ceil(RankedOffersPerDay / MaxBatchSize) offer batch requests and
  CvReplacementsPerMonth × (1 + ceil(OffersRescoredPerCvReplacement / MaxBatchSize)) requests, each input at the
  full embedding MaxInputTokens and each request with its overhead and RequestUsd, never retried. The value joins
  the approval's hash only while it is on, so turning the prefilter on or off invalidates an approval recorded with
  the other value; with it off the steps and the hash are unchanged. The variable is in the config-as-code ignore
  list (`.railway/railway.ts`), so a config apply keeps a value set in Railway.

  **Rolling the prefilter out** (manual; nothing enforces approvals at run time today):
  1. Pause the scheduler: `dotnet JobRadar.Worker.dll scheduler pause`.
  2. Set `Ranking__PrefilterTopN` in Railway (the volumes must already bound the due candidates before the cut)
     and redeploy the worker so it picks it up.
  3. Run `dotnet JobRadar.Worker.dll cost-project` until it exits 0 (fix the setting it names and run it again).
     Only then resume (`scheduler resume`) or run `run-pipeline`. Until an approval covers the prefilter-on
     settings, a run with an uploaded CV stays in fallback mode: the prefilter runs on the saved preferences
     alone and no request carries the CV.
  4. If `cost-project` refuses and the settings cannot be fixed, delete `Ranking__PrefilterTopN` (or set it to 0)
     and redeploy before resuming.

- **CV tailoring.** A nonblank `Llm__Steps__Tailoring__Model` or a set
  `CostProjection__Volumes__TailoringAttemptsPerMonth` opts in to combined approval. Set both: use a pinned
  lowercase `vendor/model` slug and an explicit allowance from 1 through 10,000,000. The allowance is for the
  whole deployment: first attempts, retries, backlog and potentially billable failures all count toward that
  one monthly limit. It is not a per-version retry limit or a remaining balance.
  Set `Llm__Limits__Tailoring__MaxInputTokens` and `Llm__Limits__Tailoring__MaxOutputTokens` explicitly to positive
  whole numbers. Declare the model under `CostProjection__Prices__<n>__…` as a chat model, with both positive
  token rates, request overhead, flat request charge, `TokenBound=utf8-bytes` and `Coverage=all-charges`.
  The `tailoring` step prices every allowed attempt at the full input cap plus overhead, full output cap and
  flat charge, using the highest declared value for each price field. If the model is blank or absent and the
  allowance is absent, no tailoring step is added and the existing approval behavior is unchanged. All declared
  prices are still validated and hashed, even with tailoring off.

  Set the variables on the Railway worker (the existing ignore patterns in `.railway/railway.ts` preserve them),
  redeploy so the client binds them, and run `dotnet JobRadar.Worker.dll cost-project` in that environment. Check
  for exit `0` and the `tailoring` breakdown. Run it again after changing the model, either limit, the allowance
  or any price declaration, or to renew before the 30-day expiry. This approval does not reserve or consume attempts.

How it prices a 31-day month: each extraction or ranking attempt at MaxInputTokens + RequestOverheadTokens input
tokens, MaxOutputTokens output tokens and RequestUsd, × MaxAttempts; rescoring after CV replacements the same way, at
the ranking model; with the cascade on, one screening call per ranked and per rescored offer at the screening
model and limits (no retries); with the prefilter on, its profile and candidate embeddings as above; embeddings at ceil(EmbeddedInputsPerDay / MaxBatchSize) requests per deduplication attempt, each
input at MaxInputTokens and each request with its overhead and RequestUsd, × 3 attempts a day. The sum is exact (no
intermediate rounding, fractional overheads included), so a total of exactly $30.00 is approved and any charge above
it gives `over_budget`; a reported amount that a decimal
can't hold exactly is rounded up, never down. Measured costs stay
where they were (`gen_ai.usage.cost` on each span, and the run summaries).

## Prompts: Langfuse prompt management

The worker's extraction, ranking and screening steps resolve their system prompts from Langfuse prompt management
(D4): `GET /api/public/v2/prompts/{name}` for `extraction`, `ranking` and `screening`, once per run, cached in memory
for the TTL. When the keys are missing, the base URL is invalid or the call fails, the step uses the embedded repo
copy (`extraction.md`, `ranking.md`, `screening.md`) and logs one warning with the prompt name and a reason code or
status only. Each offer span carries `jobradar.prompt.name`, `jobradar.prompt.version` (the Langfuse integer, or
`embedded`) and `jobradar.prompt.source` (`langfuse` or `embedded`), never the prompt text.

The settings, all worker variables set by hand in Railway (the config-as-code ignore list keeps `worker/Prompts__*`,
so a config apply never removes a pin or a label):

- `Prompts__BaseUrl`: the Langfuse prompt API base; default `https://cloud.langfuse.com` (D7). Must be an absolute
  HTTPS URL with no userinfo, query or fragment; an invalid value sends nothing and falls back to the embedded copy.
- `Prompts__Versions__extraction`, `Prompts__Versions__ranking`, `Prompts__Versions__screening`: a pinned version
  (a positive integer) adds `?version=N` to the fetch. A version wins over a label.
- `Prompts__Labels__extraction`, `Prompts__Labels__ranking`, `Prompts__Labels__screening`: a label adds `?label=X`
  when no version is pinned. With neither, Langfuse serves its `production` label.
- `Prompts__CacheTtl` (default `00:05:00`) and `Prompts__Timeout` (default `00:00:05`). Only successful Langfuse
  answers are cached; a fallback is retried on the next run.

The keys are the same `Telemetry__Langfuse__PublicKey` and `Telemetry__Langfuse__SecretKey` the exporter uses; the
prompt API's Basic auth is built from the key pair alone, so an invalid `Telemetry__Langfuse__Endpoint` disables only
the exporter, never prompts.

**Uploading the repo copies** (one-shot, from the worker's Railway shell):

```bash
dotnet JobRadar.Worker.dll push-prompts
```

It POSTs one text-prompt create per name with the embedded text and **no labels**, and logs the name and the returned
version only. Exit codes: `0` all three created; `2` the keys are missing (nothing sent); `1` an invalid
`Prompts__BaseUrl` or any non-2xx or transport failure.

A push without labels leaves the `production` label alone, but Langfuse still advances its built-in `latest` label
to the new version. A worker fetching `latest` (an explicit `Prompts__Labels__<name>=latest`) therefore picks up a
push without any manual promotion; the default fetch (`production`) does not. When a push must not change the served
prompt, pin the version (`Prompts__Versions__<name>`) or promote a label by hand in Langfuse and fetch that label.

## Postgres image cutover

The `postgres` resource runs `pgvector/pgvector:0.8.1-pg17` so #126's `AddOfferSearchIndexes` migration can run
`CREATE EXTENSION vector`. One declaration in `.railway/railway.ts` covers both environments.
Nothing here is applied automatically: Daniel runs every Railway step by hand, **staging first**,
production only after staging is cut over and verified, and both verified before #126 deploys.
`scripts/railway-bootstrap.sh` (production first) is **not** the upgrade path.

The dump below holds private data (profile, CV, ratings). Keep it on your own machine outside the
repository; never attach it to an issue or PR. Record every check result privately and post only
content-free results (which check passed or failed) on the issue.

**Every SQL session and the dump use an authenticated private path.** Use
`railway connect postgres --environment <env> --ssh` (psql through an SSH tunnel authenticated by
your Railway login), or `railway ssh --service postgres --environment <env>` and `psql` inside the
container. Never `railway connect` without `--ssh` (and never `--no-ssh`): the public TCP proxy
with libpq's default `sslmode=prefer` can send the database credentials unencrypted. This needs a
CLI whose `railway connect --help` lists `--ssh` and `--tunnel-only` (verified with 5.91.2). If
neither private path is available, stop.

### Before any apply: the checks (record the results privately)

Run all four in the environment, before any `config apply` there:

- **(a) Major version.** In a private SQL session: `SHOW server_version;` must give major version
  **17**. The pgvector image is pg17 and cannot open a cluster of another major (the SDK's default
  image, `postgres-ssl:18`, is Postgres 18). Any other major: stop.
- **(b) Live inventory.** Privately record `SHOW data_directory;`, the volume mount path of
  `postgres` in Railway, the `PGDATA` variable on `postgres` in Railway (its exact value, or that
  it is unset), and the **exact current image** of `postgres` (the rollback target).
- **(c) Plan.** `railway config plan --environment <env>` must show the `postgres` change as an
  image change on the **existing** service: no removal, recreation or detach of the volume, and no
  change or removal of any `PG*`, `POSTGRES_*` or `DATABASE_URL` variable and no
  `ConnectionStrings__JobRadar` on `worker` or `api`.
- **(d) Data directory match.** The **effective target `PGDATA`** is the `PGDATA` variable on
  `postgres` in Railway when it is set (recorded in (b)) and plan (c) leaves it unchanged;
  otherwise it is the image default `/var/lib/postgresql/data` (the pgvector image is based on the
  official postgres image, whose default `PGDATA` is the mount root). The check **passes** when
  the effective target `PGDATA` equals the live `data_directory` from (b) on the **existing volume
  mount** of `postgres`: a cluster at the mount root `/var/lib/postgresql/data` with `PGDATA`
  confirmed unset passes, and so does a cluster in a subdirectory (for example
  `/var/lib/postgresql/data/pgdata`) whose kept `PGDATA` equals that exact path on the same volume
  and is left unchanged by plan (c). The check **fails** when the effective target `PGDATA`
  differs from the live `data_directory`, when the path matches but is not on the existing volume
  mount, or when the match cannot be confirmed (`PGDATA` unknown, or plan (c) would change or
  remove it); the stop rule below then applies. The pinned SDK's database helper takes no
  variables, so `railway.ts` cannot pin `PGDATA`.

**Stop rule:** if any check fails or cannot be confirmed, do **not** apply in that environment.
Report on the issue which check failed. A dump-and-restore onto a new pgvector service is the
fallback, and happens only after Daniel approves it there; this runbook does not write that
procedure.

### The cutover (one environment, after every check passed)

1. **Freeze writes.** In the worker container (`railway ssh --service worker --environment <env>`,
   then `cd /app`): `dotnet JobRadar.Worker.dll scheduler pause`, and wait for `scheduler=paused`.
   Run no `run-pipeline` or `cost-project`, and make no profile, CV or rating edits in the API,
   until step 7.
2. **Dump.** In one terminal: `railway connect postgres --environment <env> --ssh --tunnel-only`;
   note the local host and port it prints. In another, on your machine, with a `pg_dump` of major
   version 17 and the password via `PGPASSWORD` or `~/.pgpass` (never on the command line):
   ```bash
   (umask 077 && pg_dump --format=custom --no-owner \
     --host=127.0.0.1 --port=<tunnel port> --username=<PGUSER> --dbname=<PGDATABASE> \
     --file="$HOME/jobradar-backups/jobradar-before-pgvector-<env>.dump")
   ```
   Continue only if it exits 0 and the file is not empty. The custom format is what
   [DATABASE.md](DATABASE.md) "Restoring the data" restores. Then, in a private SQL session, note
   the row counts: `SELECT (SELECT count(*) FROM offers), (SELECT count(*) FROM digests),
   (SELECT count(*) FROM owner_profile);`. Stop the tunnel (Ctrl+C) when the dump is done.
3. `railway config apply --environment <env>`.
4. **Redeploy `postgres`** so the new image runs; `apply` alone does not deploy (dashboard →
   `postgres` → Redeploy, or `railway redeploy --service postgres --environment <env> --yes`).
5. In a private SQL session again: `SHOW data_directory;` and the three row counts must equal the
   values noted before.
6. Run the extension check below.
7. In the worker container: `dotnet JobRadar.Worker.dll scheduler resume`, and wait for
   `scheduler=resumed`.

If step 5 or step 6 fails, go to the rollback below **before** resuming.

### Verifying the vector extension

In a private SQL session to that environment's `postgres`
(`railway connect postgres --environment <env> --ssh`):

```sql
SELECT version();
SELECT name, default_version FROM pg_available_extensions WHERE name = 'vector';  -- one row
BEGIN;
CREATE EXTENSION IF NOT EXISTS vector;
SELECT extversion FROM pg_extension WHERE extname = 'vector';
ROLLBACK;
```

The `BEGIN; … ROLLBACK;` leaves nothing behind: the check proves the extension can be created,
and #126's migration creates it for real.

### Rollback

Restore the previous declaration in `railway.ts`: set `postgres` back to the **exact image
recorded in check (b)** (same name, `DATABASE_URL` output and mount path). Apply it, redeploy
`postgres`, and check `data_directory` and the row counts against the recorded values. Restore the
pre-cutover dump only if the volume is unusable, with the whole-database restore in
[DATABASE.md](DATABASE.md) "Restoring the data"; never overwrite writes made after the dump
without a recovery plan agreed with Daniel. Writes reopen (`scheduler resume`) only after a
verified cutover or a verified rollback.

**Warning:** once #126's `AddOfferSearchIndexes` has created the extension and its vector columns, an image
without pgvector breaks them. Revert that migration first (its revert path in
[DATABASE.md](DATABASE.md)) before returning to an image without pgvector. The revert removes the search
columns, indexes and trigger but deliberately leaves the `vector` extension installed, so before the image
switch an administrator must confirm the extension can be removed (`DROP EXTENSION vector`) without
affecting other dependents.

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

A change to the `postgres` **image** does not follow this sequence: it goes through "Postgres
image cutover" above — staging cut over and verified first, production only after that, and both
verified before #126 deploys.
