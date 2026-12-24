# Runbook: Railway operator procedures

For the operator. What Railway runs and which variables it needs is in [../RAILWAY.md](../RAILWAY.md); a normal change
doesn't need this file.

## Setting it up (once)

On a machine with the Railway CLI 5.42.1+ (`npm i -g @railway/cli`), Node 22+, git and openssl.
The api refuses to start without its Google sign-in settings, and the bootstrap deploys the api
right after it has named the domains, so on a fresh project the services are created and the api's
settings set **before** the bootstrap runs. The bootstrap checks for them before it deploys each
environment and stops there if any is missing (step 6):

1. Sign up at railway.com with GitHub and take the Hobby plan. When Railway asks to install its
   GitHub app, give it only this repository.
2. `railway login`
3. Create the Google OAuth client ("Google sign-in" in [../RAILWAY.md](../RAILWAY.md)). Its callback URIs only need the domain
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
   ("Google sign-in" in [../RAILWAY.md](../RAILWAY.md)).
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

## Before merging the sign-in change (#62), and before any promotion after it

1. Create the OAuth client and set the four variables in [../RAILWAY.md](../RAILWAY.md), "Google sign-in", in **both** `staging` and `production`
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
`finish` verifies the target again (a wrong or unverified project stops it before any write or scheduler call,
`reason=target_check_failed`; on the verified job-radar project a failed or incomplete staging service listing
reads FAIL with `reason=service_check_failed`, but `finish` still restores through the same verified database
path and still resumes and confirms the scheduler), records the deployments and scheduler status **before** the restore and again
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
exported `PGPASSWORD`, …), then exports only the verified values with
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
   "Cost approval" in [../RAILWAY.md](../RAILWAY.md)). No approval: fail, go to `finish --result fail`.
3. On `/profile`: save **fictional** preferences containing a made-up canary word 1 (note it privately), and
   **clear all hard filters**. Note the time of the save (step 11 finds its API trace by it).
4. On `/cv`: upload a **fictional** CV containing a second made-up canary word 2. Note the time of the upload.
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
11. **Find the API and rehearsal traces, then search for both canaries.** In Langfuse (project `job-radar`), first
    find four traces: the staging API traces (service `job-radar-api`) of the profile save (step 3, the `POST
    /profile` request at the time you noted) and of the CV upload (step 4, the `POST /profile/cv` request at the
    time you noted), and the trace of the preview run and the trace of the publishing run (service
    `job-radar-worker`, around the times you ran them; the one-shot command exports them without the scheduler
    running). If any of the four traces is missing, an empty canary search proves nothing: fail. Then search for
    both canaries in all four traces and in the Railway logs of **both** services (`api` and `worker`, staging):
    neither canary may appear. A hit is a private-data leak: fail.
12. `bash scripts/staging-check.sh finish --digest <digest_id> --result pass` — it records the deployments and
    scheduler status before the restore and again after it, immediately before resuming, restores the owner rows,
    resumes, confirms running and prints the evidence line. PASS only when everything held **and** a numeric digest
    id was given; `--result pass` without a digest id still restores and resumes but reads FAIL
    (`reason=missing_digest`). A failed or incomplete staging service listing on the verified project also reads
    FAIL (`reason=service_check_failed`), after the restore and the confirmed resume.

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
  or an API trace (the profile save or the CV upload, service `job-radar-api`) is missing from Langfuse, so the
  canary search proves nothing;
- `finish` cannot list the staging services, or the list lacks `postgres`, `api` or `worker`;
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
`target_check_failed` for a wrong or unverified project, where `finish` stops before any write or resume;
`service_check_failed` for a failed or incomplete service listing on the verified project, where `finish` still
restores and resumes). Post the line on the issue with the yes/no checks (CV-backed mode, rejection ids exactly the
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

## Worker logs on Railway

During the staging run the `HeartbeatService` lines seemed to stop while EF Core `Executed DbCommand` lines kept
coming. The heartbeat was not blocked: `HeartbeatTests.HeartbeatsKeepComingAtEachIntervalWhileALongPipelineRunIsInProgress`
shows a heartbeat at every interval while a pipeline run is still going. The likely cause is that Railway drops log
lines under that volume (not measured). So the shipped `appsettings.json` of both the worker and the api caps the
categories `Microsoft.EntityFrameworkCore` and `Npgsql` at Warning: their warnings and errors still log, the command
lines don't. To see them again for a while, set a Railway variable on the service, for example
`Logging__LogLevel__Microsoft.EntityFrameworkCore=Information` (or `Logging__LogLevel__Npgsql=Information`), and
delete it afterwards.

## Measuring one himalayas.app run-now on staging (M1, #431)

After the deploy that brings parallel extraction (#429) and resuming after a timeout (#431), measure one run-now of the
himalayas.app board on staging. Record only the numbers below, privately or in the milestone issue: no offer text, no
source name or URL beyond `himalayas.app`, no keys.

- [ ] On `/sources` (staging), press 'Run again' on the himalayas.app row once; note the time you pressed it.
- [ ] Wait until the row leaves 'Running…'. Write down its last result: Succeeded, or Failed with the reason code.
- [ ] **Offers read (done of total):** on a `run_now_timeout` row, the line 'X of Y offers read, the rest at the next run';
      on a Succeeded row, all offers saved are read (Y = the row's offers saved).
- [ ] **Duration:** in the worker's logs on Railway, the run-now line for the source id, `Run-now of source {id} finished
      in {DurationMs} ms` or `… failed after {DurationMs} ms: run_now_timeout`.
- [ ] **Cost (USD):** the worker's `Extraction run: … total cost {TotalCostUsd} USD …` line of that run (missing when the run
      timed out), or in Langfuse (project `job-radar`) the sum of the `extraction` and criteria judge costs of the run's traces.
- [ ] If the run timed out, press 'Run again' once more and record the same three values: the second run should read only
      the rest, so its cost covers only the offers not yet done.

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
   [database-rollback.md](database-rollback.md) "Restoring the whole database" restores. Then, in a private SQL session, note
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
[database-rollback.md](database-rollback.md) "Restoring the whole database"; never overwrite writes made after the dump
without a recovery plan agreed with Daniel. Writes reopen (`scheduler resume`) only after a
verified cutover or a verified rollback.

**Warning:** once #126's `AddOfferSearchIndexes` has created the extension and its vector columns, an image
without pgvector breaks them. Revert that migration first (its revert path in
[database-rollback.md](database-rollback.md)) before returning to an image without pgvector. The revert removes the search
columns, indexes and trigger but deliberately leaves the `vector` extension installed, so before the image
switch an administrator must confirm the extension can be removed (`DROP EXTENSION vector`) without
affecting other dependents.
