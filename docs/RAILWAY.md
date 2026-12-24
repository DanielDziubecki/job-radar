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
  it goes through "Postgres image cutover" in [runbooks/railway.md](runbooks/railway.md), never the plain plan-and-apply.
- `worker`: built from `src/JobRadar.Worker/Dockerfile`. Its pre-deploy command,
  `dotnet JobRadar.Worker.dll migrate`, applies the migrations before the new code runs; a failed
  migration stops the deploy. No public domain.
- `api`: built from `src/JobRadar.Api/Dockerfile`, listening on 8080. Railway sends traffic to a new
  deployment only once `/health` answers 200. `/health` stays 503 until the worker's pre-deploy
  `migrate` has applied every migration the api build contains (its `schema` check compares the
  build's migrations with `__EFMigrationsHistory`), and turns 200 without a restart once they are.
  A slow migration can fail either deploy: the limits are in [DATABASE.md](DATABASE.md), "Startup never migrates".
- The variables: `ConnectionStrings__JobRadar` (built from references to the database, so no
  password is in the file), `Digest__FeedbackBaseUrl` (the api's own public domain) and, on `api`
  only, `Llm__ApiKey` as a reference to the worker's secret (`${{worker.Llm__ApiKey}}`), so no key
  value is in the file ("/Ask on the api" below).

Every other variable on these services is owned by the file too, except the ones in `ignore`: the
worker's secret `Llm__ApiKey` and `Digest__LinkSigningKey`, the api's Google sign-in settings `Auth__*` and
its proxy networks `ForwardedHeaders__*` (see "Google sign-in" below), the optional
`Telemetry__*` and `Profile__Path`, `PrivateData__*` (see "Private data" below), and the worker's LLM and cost settings `Llm__Steps__*`,
`Llm__Embeddings__*`, `Llm__Limits__*`, `CostProjection__*` and `Ranking__Cascade__*` ("Cost approval" below), the worker's prompt settings `Prompts__*` ("Prompts" below), and the api's market, source-filter, application-helper and `/sources` board-setup settings `Llm__Steps__Market{Classify,Filters,Rerank,Answer}__Model`, `Llm__Steps__SourceFilter__Model`, `Llm__Steps__ApplicationHelper__Model` ("Cost approval" below), `Llm__Steps__BoardSetup__Model`, `Llm__Steps__Extraction__Model`, `Llm__Steps__CriteriaJudge__Model`, `Llm__Embeddings__Model` and `Llm__Limits__*` ("/Ask on the api" below). Those live only in Railway. A variable added by hand in Railway and not ignored
shows up in the next plan as a removal.

Not in the file, because Railway's IaC does not cover them yet: the environments themselves, the
api's generated `*.up.railway.app` domains, and turning off automatic deploys. The bootstrap does
the first two; the third is one click per service.

Setting the project up (once), the staging rehearsal, the final staging check and the Postgres image cutover are operator
procedures: [runbooks/railway.md](runbooks/railway.md).

## /Ask on the api

The market workflow behind `/Ask` runs in `api` and needs the same OpenRouter access the worker has:

- `Llm__ApiKey` on `api` is managed by `.railway/railway.ts` as a reference to the worker's secret
  (`${{worker.Llm__ApiKey}}`), resolved per environment. No key value is in the file, and the
  bootstrap does not change.
- Set by hand in Railway on `api`, kept by `ignore` (values never in the repo):
  `Llm__Steps__MarketClassify__Model`, `Llm__Steps__MarketFilters__Model`,
  `Llm__Steps__MarketRerank__Model`, `Llm__Steps__MarketAnswer__Model`, `Llm__Embeddings__Model`,
  `Llm__Steps__SourceFilter__Model` (the `/sources` **Check filter** step, staging),
  `Llm__Steps__BoardSetup__Model`, `Llm__Steps__Extraction__Model` and `Llm__Steps__CriteriaJudge__Model`
  (the `/sources` board setup and its test read, staging) and the optional
  `Llm__Limits__*` (unset = code defaults), including `Llm__Limits__SourceFilter__MaxInputTokens` (16000) and
  `Llm__Limits__SourceFilter__MaxOutputTokens` (1024).
- `Llm__Embeddings__Model` on `api` must equal the worker's: query vectors must match the archive's
  pinned model.
- `Llm__Steps__<Step>__Reasoning` (worker and api): `off` sends OpenRouter's `reasoning` switched off
  (`{"effort":"none"}`) on that step's chat calls, but only when the public models list (GET `{Llm:BaseUrl}/models`,
  read once per process, no key) marks the step's model as supporting `reasoning`; otherwise the field is left out.
  Both `appsettings.json` files ship it for Extraction, Screening, MarketClassify and MarketFilters. Any other value
  fails the step's calls as not configured. Removing the entry (or the variable) sends the body without `reasoning`.
- Set the model variables in staging, where the milestone runs `/Ask` and `/sources`. Production may leave them
  unset; `/Ask` then reports that the LLM is not configured, and **Check filter** that the filter could not be checked. The key reference resolves in both
  environments, because the bootstrap sets the worker key in both.

After setting them, check `railway config plan --environment staging` (the steps in "Changing it" below) to confirm the file leaves them alone. Config apply does not deploy: the next staging
deployment picks the variables up. Before the eval (M1-T9), verify with one `/Ask` request in
staging; never print the key. The eval itself (`eval-market`, [MARKET_EVAL.md](MARKET_EVAL.md)) runs in the
staging worker, which needs the same `Llm__Steps__Market{Classify,Filters,Rerank,Answer}__Model` set by hand on
`worker` (already kept by the `worker/Llm__Steps__*` ignore).

## Private data

The owner's profile is the `owner_profile` row, edited on the api's `/profile` page while the private-data guard is
open ([PROFILE.md](PROFILE.md)). The legacy file (`Profile__Path`) is only the fallback when there is no row; with
neither, each run skips ranking, digest and delivery ("no profile") and still succeeds. The worker's pre-deploy
`migrate` adds the table (`AddOwnerProfile`); back up `owner_profile` before any rollback past it
([runbooks/database-rollback.md](runbooks/database-rollback.md)).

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
- **Spending limit per run.** `Extraction__MaxUsdPerRun` (USD, default `2.00` when the variable is absent; above 0,
  no upper cap; a zero, negative, blank or non-numeric value stops the worker at startup naming
  `Extraction:MaxUsdPerRun`). It caps the criteria-judge and extraction calls of one run, scheduled or run-now, and
  each run starts from zero ([INGESTION.md](INGESTION.md), "The daily pipeline"). Raise it in Railway without a code
  change; it is in the config-as-code ignore list, so a config apply keeps it. It is not part of `cost-project`.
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
  would leave both ranking calls and paid embedding inputs out of the approval. For example, with
  `Ranking__PrefilterTopN=3`, 10 candidates due a day (new offers plus backlog) and five due again after each CV
  replacement, declare `__RankedOffersPerDay=10` and `__OffersRescoredPerCvReplacement=5`, not 3 for either: the 7
  and 2 offers the prefilter marks `Cut` are still embedded and paid. These are declarations for the projection, not
  runtime limits: nothing stops a run from processing more candidates than declared, so set them to the most you
  expect.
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

- **Criteria judge.** A nonblank `Llm__Steps__CriteriaJudge__Model` (Jev, [CRITERIA_JUDGE.md](CRITERIA_JUDGE.md))
  adds a `criteria-judge` step. The worker's `appsettings.json` already sets it to `typesafe/jev-1.14-20261014`, so
  the step is on unless the variable is set blank in Railway. While it is on, `cost-project` requires these worker
  variables (the existing `worker/Llm__*` and `worker/CostProjection__*` ignore patterns keep them):
  - `Llm__Steps__CriteriaJudge__Model`: a pinned lowercase `vendor/model` slug, under the same rules as the other
    models (`unpinned_model`, `unsupported_route`).
  - `Llm__Limits__CriteriaJudge__MaxInputTokens` and `Llm__Limits__CriteriaJudge__MaxOutputTokens`, set explicitly
    to positive whole numbers (`invalid_limit`). The input limit is the one the judge enforces (16000 UTF-8 bytes by
    default). The Decisions API takes no output cap, so the output limit is your declared upper bound on the output
    tokens one judged offer may be billed for.
  - `CostProjection__Volumes__JudgedOffersPerDay`: the most offers judged a day, run-now included, from 1 through
    10,000,000 (`invalid_volume`). Count each new offer of a Board source whose plan has a detail part twice: once
    for the listing pre-check in ingestion and once more when extraction judges its full page.
  - The judge model's `CostProjection__Prices__<n>__*` entry, declared as a chat model with both token rates
    (`missing_price` without it).

  The step prices JudgedOffersPerDay × 31 requests, one per judged offer and never retried, each at
  MaxInputTokens + RequestOverheadTokens input tokens, MaxOutputTokens output tokens and RequestUsd, with the highest
  declared value of each price field. That is a worst case: the expected cost of a typical call is about **$0.00004
  per judged offer for four criteria**, roughly $0.40 a month at a few hundred offers a day. The model, both limits
  and the volume join the approval's hash. With the model blank or unset, stray judge limits or a stray volume change
  neither the projection nor the hash.

  **Turning the judge on or changing it** invalidates the approval:
  1. Set the variables above in Railway and redeploy the worker so it binds them.
  2. Run `dotnet JobRadar.Worker.dll cost-project` before the next run. Check for exit `0` and a `Cost projection
     step criteria-judge` log line (and the `criteria-judge` element in the row's `breakdown`). On exit `2` it logs one
     reason code (`missing_price`, `invalid_volume`, `invalid_limit`, `unpinned_model`, `unsupported_route` or
     `over_budget`) and at most the setting's name: fix that setting and run it again.
  3. Until `cost-project` approves the new settings, the daily run does not stop: it proceeds without an approval,
     so it ranks without the CV (fallback mode), as with the cascade and the prefilter.

- **Application helper.** A set `CostProjection__Volumes__ApplicationHelperSubmitsPerMonth` or a nonblank
  `Llm__Steps__ApplicationHelper__Model` adds an `application-helper` step and records its monthly submit allowance
  on the approval (`cost_approvals.application_helper_submits_per_month`). On the **worker**, where `cost-project`
  runs, set all of these (the `worker/Llm__*` and `worker/CostProjection__*` ignore patterns keep them):
  - `Llm__Steps__ApplicationHelper__Model`: a pinned lowercase `vendor/model` slug (`unpinned_model`,
    `unsupported_route`), with its `CostProjection__Prices__<n>__*` entry declared as a chat model (`missing_price`).
  - `Llm__Limits__ApplicationHelper__MaxInputTokens` and `__MaxOutputTokens`, explicit positive whole numbers
    (`invalid_limit`).
  - `CostProjection__Volumes__ApplicationHelperSubmitsPerMonth`: the submits allowed in any 31 days, from 1 through
    10,000,000 (`invalid_volume`). Every submit counts, failed calls included.

  The step prices every allowed submit as one call (never retried) at MaxInputTokens + RequestOverheadTokens input
  tokens, MaxOutputTokens output tokens and RequestUsd, with the highest declared value of each price field. The
  model, both limits and the allowance join the hash only while the step is on, so without them the steps, total and
  hash are unchanged. Because the worker's own approval check hashes the same worker variables, changing any of them
  means running `cost-project` again for the daily run as well.

  On the **api**, set `Llm__Steps__ApplicationHelper__Model` and both `Llm__Limits__ApplicationHelper__*` to the same
  values as on the worker (`api/Llm__Steps__ApplicationHelper__Model` and `api/Llm__Limits__*` are ignored by the
  file). Nothing checks that they match: the page enforces only the allowance. On each POST of
  `/offers/{id}/application` the api takes the allowance of the newest unexpired approval of its environment
  (`RAILWAY_ENVIRONMENT_NAME`) that has one, and counts the submits of the last 31 days
  (`application_helper_submits`). With no such approval, or the allowance used up, it calls no model and shows
  "The monthly allowance is used up or not approved". Otherwise it records the submit before the model call.

  **After deploying this change, and after changing any helper variable**, the helper stays closed until a new
  approval exists: approvals recorded before it have no helper allowance.
  1. Set the worker and api variables above, and redeploy both services so they bind them.
  2. Run `dotnet JobRadar.Worker.dll cost-project` on the worker. Check for exit `0` and a `Cost projection step
     application-helper` log line.
  3. Submit once on `/offers/{id}/application` and check that it prepares an answer.

- **/ask market questions.** A set `CostProjection__Volumes__MarketQuestionsPerMonth` (1 through 10,000,000,
  `invalid_volume`; blank counts as set) adds the steps `market-classify`, `market-filters`, `market-rerank`,
  `market-answer` and `market-embedding`, and records the monthly question allowance on the approval
  (`cost_approvals.market_questions_per_month`). Each question is priced at its worst case: one call of each market
  step at its full limits (never retried) plus one query embedding of MaxInputTokens with its overhead and RequestUsd.
  On the worker set `Llm__Steps__MarketClassify__Model`, `__MarketFilters__Model`, `__MarketRerank__Model` and
  `__MarketAnswer__Model` (pinned slugs, each with a chat price entry), and both `Llm__Limits__<Step>__MaxInputTokens`
  and `__MaxOutputTokens` for each of the four. The four models, their limits and the volume join the hash only while
  the volume is set; the embedding model is already in it. Without the volume, market models and limits change
  neither the projection nor the hash.
  On each valid POST of `/ask` the api takes the question allowance of the newest unexpired approval of its
  environment that has one and counts the `market_question` rows of `application_helper_submits` in the last 31 days
  (helper submits don't count). With no such approval, or the allowance used up, it sends no chat or embedding request
  and shows "Market questions are not approved" or "The monthly question limit is reached". Otherwise it records the
  question before the first call, so a failed or timed-out question still counts. After deploying this change /ask
  stays closed until `cost-project` records an approval with the volume set.
- **Source-filter calls.** A set `CostProjection__Volumes__SourceFilterCallsPerMonth` (1 through 10,000,000) adds a
  `source-filter` step and records the monthly call allowance (`cost_approvals.source_filter_calls_per_month`). One
  call is one model call on the source-filter step: a Check filter on `/sources`, a sentence check on `/filters`, or
  one per-board call (once per source a shared filter is applied to). Each is priced at the full
  `Llm__Limits__SourceFilter__*` limits at `Llm__Steps__SourceFilter__Model`, never retried; the model, both limits and
  the volume join the hash only while the volume is set. Nothing enforces this allowance yet (#301).
- **Board setup.** Always on: a `board-setup` step prices `CostProjection__Volumes__BoardSetupsPerMonth` setups a
  month (default 4 when unset; 0 is allowed and lists the step at 0; `invalid_volume` when blank, malformed, negative
  or above 10,000,000), each at its full caps: `Llm__Limits__BoardSetup__MaxCalls` requests (default 30, a whole
  number of at least 1) and `Llm__Limits__BoardSetup__MaxUsd` USD (default 0.20, a decimal above 0; `invalid_limit`
  for a bad cap). No price entry is needed. One setup covers the setup model calls and the test read's criteria-judge
  calls; it stops with `setup_cost_limit` at either cap, but may go over MaxUsd by at most one call's cost, which the
  projection doesn't add. Set the two caps on **both** the api (where setup runs on /sources) and the worker (which
  prices them), or on neither for the same code defaults. The volume and both caps join the hash, so the step changed
  every hash when it shipped: rerun `cost-project` after that deploy and after changing any of the three.
  `JudgedOffersPerDay` above must count offers of Board sources too, the daily run's judging of their listing content
  included.

How it prices a 31-day month: each extraction or ranking attempt at MaxInputTokens + RequestOverheadTokens input
tokens, MaxOutputTokens output tokens and RequestUsd, × MaxAttempts; rescoring after CV replacements the same way, at
the ranking model; with the cascade on, one screening call per ranked and per rescored offer at the screening
model and limits (no retries); with the prefilter on, its profile and candidate embeddings as above; with a judge
model set, one criteria-judge call per judged offer (JudgedOffersPerDay × 31) at the judge's limits (no retries); board
setups at BoardSetupsPerMonth × MaxCalls requests and BoardSetupsPerMonth × MaxUsd; embeddings at ceil(EmbeddedInputsPerDay / MaxBatchSize) requests per deduplication attempt, each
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
image cutover" in [runbooks/railway.md](runbooks/railway.md) — staging cut over and verified first, production only after that, and both
verified before #126 deploys.
