# Database: offer storage and migrations

JobRadar stores offers, digests, ratings, cost approvals, the owner's profile, CV and material, the scheduler's
state, profile embeddings, queued CV versions and managed offer sources in Postgres in seventeen tables, created by seventeen EF Core
migrations in `src/JobRadar.Core/Storage/Migrations`: `InitialOfferStorage` creates the first three,
`AddOfferExtractions` adds `offer_extractions`, `AddOfferEmbeddings` adds `offer_embeddings`,
`AddOfferScores` adds `offer_scores`, `AddDigests` adds `digests` and `digest_items`,
`AddDigestFeedback` adds `digest_feedback`, `AddCostApprovals` adds `cost_approvals`, `AddOwnerProfile` adds
`owner_profile`, `AddDigestItemSnapshots` adds the publication snapshot columns to `digest_items`, `AddOwnerCv` adds
`owner_cv`, `AddPipelineScheduler` adds `pipeline_scheduler`, `AddOfferSearchIndexes` enables the
pgvector extension and adds the search columns and indexes to `offer_embeddings` and `offers` ("Search indexes" below),
`AddPgvectorStorage` adds `profile_embeddings` ("Profile embeddings" below),
`AddPipelineSchedulerLastRun` adds `pipeline_scheduler.last_run_started_at`, `AddOwnerMaterial` adds `owner_material`,
`AddCvVersions` adds `owner_cv.upload_id` and `cv_versions` ("CV versions" below), and `AddOfferSources` (the latest) adds `offer_sources`:

| Table | Holds |
| --- | --- |
| `raw_offers` | Each offer as fetched: source, external id, `fetched_at` (UTC), payload (verbatim text), content hash. Unique on `(source, external_id)`. |
| `offers` | The normalized extraction record, a nullable `dedup_group_id` and `raw_offer_id`, a required, unique link to its raw offer, and the stored generated `search_vector` (`tsvector`, GIN-indexed; "Search indexes" below). |
| `offer_salary_ranges` | The salary ranges of an offer, in order: contract type, min, optional max, ISO 4217 currency, period (`Hour`, `Day`, `Month`, `Year`). |
| `offer_extractions` | The extraction state, one row per extracted raw offer (`raw_offer_id` is the key): the content hash it was extracted from, status (`Succeeded` or `Failed`), attempts, a failure reason code, the reported cost in USD (`cost_usd`, null when none was reported) and `extracted_at`. A raw offer with no row here, or with a row for another content hash, is extracted (at LLM cost) on the next extraction run. |
| `offer_embeddings` | The deduplication embedding, one row per embedded offer (`offer_id` is the key; deleted with its offer): the embedding `model` id that made it, `text_hash` (lowercase SHA-256 hex of the embedded text), the `vector` (`real[]`) and `embedded_at`. A row is used only while its model is the pinned `Llm:Embeddings:Model` and its hash matches the offer's current text; otherwise the offer is embedded again (at LLM cost) on the next deduplication run. The `embedding` column (`vector(1536)`, HNSW cosine index) mirrors `vector` for 1536-element rows and is NULL for any other length; a trigger keeps it current ("Search indexes" below). |
| `offer_scores` | The ranking outcome, one row per scored offer and profile version (key `(offer_id, profile_version)`; deleted with its offer): `profile_version` (the run's profile version: `owner_profile.version`, or the lowercase SHA-256 hex of the profile file when there is no row), the raw offer's `content_hash` it was scored from, status (`Succeeded`, `Failed`, `Rejected` or `Cut`), `score` (0–100), `reason` (one paragraph), `gaps` (`text[]`, the missing skills in answer order), attempts, a failure reason code, `cost_usd` (null when none was reported) and `scored_at`. Score, reason and gaps are null on a `Failed` row; a `Rejected` row (the cascade's cheap screening model rejected the offer as an obvious misfit) has null score, reason, gaps and failure reason, attempts 1 and the screening call's reported cost; a `Cut` row (the vector prefilter dropped the offer before scoring) has null score, reason, gaps, failure reason and cost, and attempts 0. See "When an offer is scored" below. |
| `digests` | One row per composed digest, empty ones included: identity `id`, `composed_at` (UTC), `profile_version` (the profile version whose scores it used) and `offer_count`. |
| `digest_items` | One row per offer a digest listed: identity `id` (the 👍/👎 link tokens carry it), `digest_id` (deleted with its digest), `offer_id` (an offer listed in a digest cannot be deleted), `position` from 1 (unique per digest), the `score` it was listed with, and the publication snapshot: `title`, `company`, `url` (`text`), `salary_ranges` (`jsonb`), `reason` (`text`) and `gaps` (`text[]`), all nullable. See "Which offers a digest lists" and "What a digest showed" below. |
| `digest_feedback` | The 👍/👎 rating of a digest item, one row per item (`digest_item_id` is the key; deleted with its item): `vote` (`Up` or `Down`) and `recorded_at` (UTC), when the current vote was recorded. Personal data: never logged. See "Ratings: `digest_feedback`" below. |
| `cost_approvals` | One row per approval the worker's `cost-project` command recorded: identity `id`, `environment`, `assumptions_hash` (lowercase SHA-256 hex of every assumption), `projected_monthly_usd`, `warning` (above 80% of the $30 budget), `breakdown` (`jsonb`: per step, its requests and USD a month), `created_at` (the clock truncated to whole microseconds, the column's precision) and `expires_at` (exactly 30 days later). No foreign keys; nothing private. See "Cost approvals: `cost_approvals`" below. |
| `owner_profile` | The owner's profile, **at most one row** (`id` = 1, enforced by the check `CK_owner_profile_single_row`): `preferences` (the "What I'm looking for" text, at most 8,000 characters, LF line endings), `hard_filters` (`jsonb`, default `[]`; nothing writes it until M1-T9), `version` (`character(64)`, see below) and `updated_at` (UTC). Personal data: never logged. See "The owner's profile: `owner_profile`" below. |
| `owner_cv` | The owner's current CV, **at most one row** (`id` = 1, enforced by the check `CK_owner_cv_single_row`): `content` (`bytea`, the uploaded file, at most 5 MB), `file_name`, `extracted_text` (the whole text), `content_type` (`Pdf` or `Docx`), `size_bytes`, `sha256` (`character(64)`, lowercase hex of `content`), `uploaded_at` (UTC) and `upload_id` (`uuid`, default `gen_random_uuid()`: fresh for every accepted upload, even of identical bytes). Private data: never logged. See "The owner's CV: `owner_cv`" below. |
| `owner_material` | The owner's projects and notes, one row per item: identity `id`, `kind` (`Project` or `Note`, enforced by the check `CK_owner_material_kind`), `title` (1–200 characters), `body` (1–20,000 characters, LF line endings) and `updated_at` (UTC). Private data: never logged. See "The owner's material: `owner_material`" below. |
| `cv_versions` | One tailored CV version per offer and CV upload (key `(offer_id, upload_id)`; deleted with its offer): `status` (`Generating`, `Ready` or `Failed`), `source_text` (the CV's exact extracted text when it was queued), `result_text`, `evidence` (`jsonb`), `attempts` (default 0), `failure_reason` and `queued_at` (UTC). Private data: never logged. See "CV versions: `cv_versions`" below. |
| `offer_sources` | The managed offer sources the owner edits in the app, one row per source: identity `id`, `display_name` (1–100 characters, not unique), `archive_key` (unique, generated: `src-` plus 12 lowercase hex characters; the value stored in `raw_offers.source`), `kind` (`Rss`, `JustJoinIt` or `NoFluffJobs`), `url` (absolute http/https), `filter` (nullable, opaque text), `enabled`, `created_at` and `updated_at` (UTC), and the last fetch result: `last_run_at` (UTC), `last_status` (`Succeeded` or `Failed`), `offers_read` and `failure_reason` (a fixed code), all null until the first result. No foreign key to `raw_offers`. See "Managed offer sources: `offer_sources`" below. |
| `pipeline_scheduler` | The daily pipeline scheduler's state, **one row** (`id` = 1, check `CK_pipeline_scheduler_single_row`, seeded `(1, false)` by its migration): `paused`, `updated_at` (UTC) and `last_run_started_at` (UTC, null until the first due run). `paused` is set by `scheduler pause` / `scheduler resume`; while `paused` the worker skips its due runs (docs/RAILWAY.md, "Staging rehearsal"). `last_run_started_at` is set when a due scheduled run starts processing, even one then skipped while paused; `scheduler status` reports it, and the final staging check (docs/RAILWAY.md) compares it across the check. Manual `run-pipeline` runs never change it. A missing row means not paused. |
| `profile_embeddings` | The profile embedding for the vector prefilter, one row per profile version and model (key `(profile_version, model)`): `profile_version` (`character(64)`: `owner_profile.version`, or the profile file's hash), `model` (the embedding model id), `text_hash` (`character(64)`, lowercase SHA-256 hex of the embedded profile text), `embedding` (dimensionless `vector`, NOT NULL) and `embedded_at` (UTC). No foreign key: the version may be a profile-file hash. The ranking prefilter (#116) writes it and reuses a row while the version, model and text hash all match. See "Profile embeddings" below. |

EF Core records applied migrations in `__EFMigrationsHistory`.

## Search indexes: `offer_embeddings.embedding` and `offers.search_vector`

`AddOfferSearchIndexes` (#126) makes the archive searchable for the hybrid retriever. It runs
`CREATE EXTENSION IF NOT EXISTS vector` (pgvector 0.8 or later; the test and Railway image is
`pgvector/pgvector:0.8.1-pg17`) and adds two derived columns, both kept current by the database:

- `offer_embeddings.embedding` is `vector(1536)` — the dimension of the pinned
  `openai/text-embedding-3-small` (`OfferEmbedding.SearchDimensions`). A `BEFORE INSERT OR UPDATE OF vector`
  trigger (`offer_embeddings_sync_vector`, function `sync_offer_embedding_vector`) sets it to the `real[]`
  `vector` cast to `vector` when that vector has exactly 1536 elements, and to NULL otherwise (another
  dimension, empty or NULL), so deduplication keeps working with any fake or legacy vector length.
  `IX_offer_embeddings_embedding` is an HNSW index with `vector_cosine_ops`: cosine nearest-neighbour
  queries (`ORDER BY embedding <=> q LIMIT k`) use it. The migration backfills every existing
  1536-element row.
- `offers.search_vector` is a stored generated `tsvector` over the title (weight A), company (B) and the
  required plus nice-to-have skills (C), in the `simple` configuration (lowercased, no stemming, because
  offers mix Polish and English). `IX_offers_search_vector` is a GIN index:
  `search_vector @@ to_tsquery('simple', …)` uses it. The expression joins the `text[]` skill columns
  through `offer_search_skills_text`, an IMMUTABLE helper the migration creates (`array_to_string` itself
  is not immutable, and a generated column may only call immutable functions). The offer description in
  `raw_offers.payload` is not indexed.

The `real[]` `offer_embeddings.vector` stays the source of truth: `DeduplicationJob` writes it unchanged and
still compares vectors in memory; no application write path changed. Dropping `offer_embeddings.vector` is a
later contracting change: it needs its own migration and rollout, planned across two deploys, only after every
deployed reader and writer no longer depends on it; no migration in this repository drops it.
`embedding` is not mapped in EF;
`VectorQueries.NearestOfferIdsAsync` queries it with raw SQL through the context ("Profile embeddings" below).
`Offer.SearchVector` is mapped read-only: EF reads it back after every save
and never writes it. Reverting `AddOfferSearchIndexes` drops both columns, both indexes, the trigger and both
functions, keeps every row and leaves the extension installed ("Reverting `AddOfferSearchIndexes`" below).

## Profile embeddings: `profile_embeddings`

`AddPgvectorStorage` (#115) adds the storage the vector prefilter (#116) needs. The offer side of pgvector
already exists: `AddOfferSearchIndexes` (#126) created the extension and `offer_embeddings.embedding`
`vector(1536)` with its HNSW cosine index and sync trigger, and that design stays — this migration does not
touch the offer column, its index or its trigger, and deduplication keeps reading and writing the `real[]`
`vector` as before.

`profile_embeddings` holds one row per `(profile_version, model)`: `profile_version` and `text_hash` are
`character(64)`, `model` is `text`, `embedding` is dimensionless `vector` NOT NULL and `embedded_at` is
`timestamptz` NOT NULL. The column pins no dimension: the embedding model is configuration
(`Llm:Embeddings:Model`), so a fixed dimension would break when the model changes. Only the offer search
column keeps #126's fixed `vector(1536)` and its HNSW index.
There is no foreign key: the version may be the profile file's hash, not an `owner_profile` row. The ranking
prefilter (#116) computes and stores the profile embeddings, one call per profile version. Its `Down` drops only
`profile_embeddings` and keeps the `vector` extension, which `AddOfferSearchIndexes` created ("Reverting
`AddPgvectorStorage`" below).

`VectorQueries.NearestOfferIdsAsync(context, model, query, limit)` is the cosine-distance helper over
`OfferDbContext`: it returns the ids of the offers whose stored `embedding` for `model` is nearest to the query
vector, ordered by `<=>` (nearest first, equidistant offers by ascending offer id), at most `limit` of them.
An overload takes the candidate offer ids and restricts the query to them; the ranking prefilter uses it to keep
the N nearest among one run's due offers.
Rows with a NULL `embedding` (a `vector` of another dimension) and rows of other models are never returned.
The query vector must have exactly 1536 elements (`OfferEmbedding.SearchDimensions`), the offer search
column's dimension; the helper rejects any other length.
The query is raw SQL through the context's connection because `embedding` is not mapped in EF; the
`Pgvector.EntityFrameworkCore` plugin (added with this ticket) types the query vector and maps
`ProfileEmbedding.Embedding`. `OfferDbContext` turns the plugin on for every context in its `OnConfiguring`,
so every existing `UseNpgsql(...)` caller keeps working unchanged.

## When an offer is scored: `offer_scores`

The ranking job (`IRankingJob`, run by the daily pipeline; see `docs/INGESTION.md`) looks only at canonical offers (the lowest
`offers.id` of each `dedup_group_id`; offers without a group are not ranked). A canonical offer is:

- **ineligible** when its raw offer's `offer_extractions` row is not `Succeeded` for the raw offer's
  current `content_hash` (not extracted yet, or a re-extraction failed and the offer keeps its old
  fields). It is not sent and its existing score rows are left as they are;
- **skipped** when it has an `offer_scores` row for the current profile version whose
  `content_hash` equals the raw offer's current one. `Failed`, `Rejected` and `Cut` rows count as done
  and are not retried;
- **rejected** when a deal-breaker rejects it (`HardFilter`). Rejections are not stored;
- otherwise **due**: with the prefilter on (`Ranking:PrefilterTopN` above 0, default 0 = off) and more
  offers due than it keeps, the job first embeds the due offers without a current `offer_embeddings`
  row and the profile text (once per profile version, with the profile-data marker), keeps the N due
  offers nearest the profile by pgvector cosine distance (ties by ascending `offers.id`; offers with no
  comparable current vector rank last) and stores every other due offer as a `Cut` row, so a cut offer
  never reaches a chat model and never refills a later run's slots. An oversized profile text or a
  failed embedding call skips the prefilter (a reason code is logged) and ranks every due offer. Then,
  with the cascade on (`Ranking:Cascade:Enabled`, default false), it is first
  screened by the cheap model keyed `Llm:Steps:Screening`. A `{"fit":"reject"}` verdict stores a
  `Rejected` row (null score, reason, gaps and failure reason, attempts 1, the screening call's
  cost) and the offer never reaches the strong model; every other outcome — `maybe`, an invalid
  answer, a failed or over-limit screening request — falls through. The offer then goes to the
  ranking model and its row for this profile version is written or replaced. Turning the cascade
  off does not make unchanged `Rejected` offers due again.

Changing the offer's content (and re-extracting and re-deduplicating it) or editing the profile
file makes offers due again, at LLM cost. Rows of older profile versions stay. A change to the
ranking prompt alone does not make anything due.

## Which offers a digest lists: `digests` and `digest_items`

The digest composer (`IDigestComposer`, run by the daily pipeline before delivery) lists a canonical offer only when it has
a `Succeeded` `offer_scores` row for the current profile version whose `content_hash` equals its
raw offer's current one. `Failed`, `Rejected` and `Cut` rows, stale scores and scores of other profile versions
never qualify. An offer is **shown before** when any offer now in its `dedup_group_id` appears in
`digest_items`: a merge cannot bring back an offer already shown under another member. Of the
qualifying offers not shown before it lists the `Digest:MaxOffers` (3–10, default 10) with the
highest score, ties by the lowest `offers.id`, and writes the `digests` row and all its
`digest_items` in one transaction. With none, it records an empty digest that says so. Composing records the digest
before the pipeline delivers it, so a digest whose delivery fails stays recorded (its offers count as shown); the
pipeline logs its id at Error.

The digest is published in the app when that transaction commits (docs/INGESTION.md, "The daily pipeline").

When `Digest:LinkSigningKey` and `Digest:FeedbackBaseUrl` are both set, each listed offer in the composed bodies (the
file delivery's HTML and the plain text) gets a 👍 and a 👎 link: `Digest:FeedbackBaseUrl` + `?token=` + a token signed
with HMAC-SHA256 under `Digest:LinkSigningKey`, carrying the `digest_items` id, the vote and a
random nonce. Tokens are not stored. The key is a secret (`Digest__LinkSigningKey`, at least 32 bytes). Both settings
are **optional**: when either is blank, composing still succeeds and records the digest, and the bodies have no
feedback line.

## What a digest showed: the `digest_items` snapshot

The composer writes each item's snapshot in the same transaction as the `digests` row: the offer's `title`, `company`
(null when not given) and `url`, its `salary_ranges` as a `jsonb` array in position order of
`{"contractType", "min", "max", "currency", "period"}` (amounts as exact JSON numbers, `max` null when open-ended,
`period` one of `Hour`, `Day`, `Month`, `Year`), and the score's `reason` and `gaps` (in order). **Snapshots are
immutable**: `DigestItem` sets them only when it is created and no code updates them, so re-extracting or rescoring
the offer later never changes what an earlier digest shows. The rule is the application's, not a trigger's.

`reason` and `gaps` are private (they come from the profile): the digest pages select them only while the private-data
guard is open (docs/PROFILE.md). A row with a NULL `title` is a **pre-snapshot item**, recorded before
`AddDigestItemSnapshots`: the pages show the linked offer's current title, company, URL and salary ranges, labelled
"current offer data", and "not recorded" for reason and gaps. Nothing back-fills these rows, and the pages never read
`offer_scores`.

## Cost approvals: `cost_approvals`

The worker's `cost-project` command (`docs/RAILWAY.md`, "Cost approval") inserts a row when the worst-case monthly LLM
cost of the deployed settings is at most $30. `CostApprovals.FindValidAsync` returns the newest row for the current
environment whose `assumptions_hash` equals the hash of the current settings and whose `expires_at` is still in the
future; changing a model, a limit, a retry count, a price declaration, a volume or `Llm:BaseUrl` makes it invalid.
Rows are never updated or deleted by the app. They hold no personal data and can always be recreated by running
`cost-project` again.

Whether a rollback brings rows back depends on the restore path. A whole-database `pg_restore` of a dump taken at the
latest schema ("To restore the whole database instead" in "Restoring the data") brings back `cost_approvals` with its
rows. The data-only load in "Restoring the data" and the revert of `AddCostApprovals` leave the table empty: run
`cost-project` again in each environment that needs an approval. A restored row is not trusted as it is:
`FindValidAsync` runs the projection again first, so the row counts only while the current settings still pass
validation, the environment and `assumptions_hash` match, and `expires_at` is still in the future. If `cost-project`
rejects the current settings, correct them and run `cost-project` again.

## The owner's profile: `owner_profile`

The `/profile` page (docs/PROFILE.md) writes the one row; the worker reads it once per run as the run's profile
snapshot. `version` is the lowercase SHA-256 hex of the UTF-8 canonical JSON
`{"preferences":<text>,"hardFilters":<hard_filters>}` (no whitespace, preferences after CRLF→LF): saving the same
text keeps the version (only `updated_at` changes), any other text gives a new one, and the next run then scores
every passing offer again at LLM cost. Old-version `offer_scores` rows stay.

The row is private and is read and written only through an open private-data guard. It can't be recreated from
anything else, so **back it up before any rollback past `AddOwnerProfile`** (its `Down` drops the table and the saved
text with it):

```bash
install -d -m 700 "$HOME/jobradar-backups"
(umask 077 && pg_dump --format=custom --no-owner --table=owner_profile --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" --file="$HOME/jobradar-backups/owner-profile-before-revert.dump")
```

Once `AddOwnerProfile` is applied again, restore it with
`pg_restore --data-only --table=owner_profile --exit-on-error --dbname=… "$HOME/jobradar-backups/owner-profile-before-revert.dump"`,
check `SELECT count(*), version FROM owner_profile GROUP BY version;` against the source, and delete the dump.

## The owner's CV: `owner_cv`

`POST /profile/cv` (docs/PROFILE.md) replaces the one row, only after the new file's text was read; a refused upload
leaves every column as it was. The row is private and is read and written only through an open private-data guard.
Nothing else holds the file, so **back it up before reverting `AddOwnerCv`**:

```bash
install -d -m 700 "$HOME/jobradar-backups"
(umask 077 && pg_dump --format=custom --no-owner --table=owner_cv --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" --file="$HOME/jobradar-backups/owner-cv-before-revert.dump")
```

Once `AddOwnerCv` is applied again, restore it with
`pg_restore --data-only --table=owner_cv --exit-on-error --dbname=… "$HOME/jobradar-backups/owner-cv-before-revert.dump"`,
check `SELECT file_name, size_bytes, sha256 FROM owner_cv;` against the source, and keep the dump until the
calling rollback has passed its checks. Only a rollback that did not drop `owner_material` may skip the CV restore
in favor of re-uploading on `/cv` after startup.

## CV versions: `cv_versions`

Every accepted 👍 (`POST /digests/items/{id}/rating` with `vote=up`), whether or not the stored vote changed, queues
one version in the rating's own transaction, while the private-data guard is open and a CV is stored: one row for the
item's offer and the CV's current `upload_id`, `status` `Generating`, `source_text` the CV's exact `extracted_text` at
that moment, `attempts` 0 and `queued_at` the vote's time. An existing row for that offer and upload is left as it is
(`ON CONFLICT DO NOTHING`), so repeated, concurrent and cross-digest 👍 and 👍→👎→👍 leave one version; a new upload
followed by 👍 adds one; 👎 removes none. Replacing the CV never changes a queued snapshot. While the guard is closed
(production, or staging not opted in) the rating reads no CV and queues nothing.

The Ready payload contract (written by the job runner, M1-T6; read by the download, M1-T8):

- `Generating`: `source_text` set; `result_text`, `evidence` and `failure_reason` null.
- `Ready`: `result_text` (`text`, the tailored CV) and `evidence` (`jsonb`, an array of exact excerpts of
  `source_text`, in output order) set; `source_text` and `failure_reason` null.
- `Failed` (final): `failure_reason` set (a fixed code, at most 100 characters, never model output); `source_text`,
  `result_text` and `evidence` null.

### Reverting `AddCvVersions`

`Down` drops `cv_versions` (every queued and finished version) and the `owner_cv.upload_id` column, and nothing else:
the current CV keeps every other column and the owner material is untouched. Applying it again recreates
`cv_versions` empty and gives the stored CV a fresh `upload_id`, so the next 👍 on an offer queues a new version for
it. Nothing else holds a version's text; regenerate rather than restore.

For an older rollback, after reverting `AddOfferSources` if applied, run EF `database update AddOwnerMaterial`
with the same project and connection options as below, or the equivalent SQL with writers stopped:

```sql
BEGIN;
DROP TABLE cv_versions;
ALTER TABLE owner_cv DROP COLUMN upload_id;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddCvVersions';
COMMIT;
```

## The owner's material: `owner_material`

The `/material` page adds, edits and deletes the owner's projects and notes through `OwnerMaterialStore`, only
through an open private-data guard. Nothing else holds this text, so **back it up before any rollback past
`AddOwnerMaterial`** (its `Down` drops the table and every stored project and note with it):

```bash
install -d -m 700 "$HOME/jobradar-backups"
(umask 077 && pg_dump --format=custom --no-owner --table=owner_material --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" --file="$HOME/jobradar-backups/owner-material-before-revert.dump")
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
  "SELECT count(*), max(id) FROM owner_material;"
```

Write the count and `max(id)` down: every restore below checks against them.

**Prove the backup restores before any `Down`.** Listing the archive (`pg_restore --list`) is not proof: it names
the contents without restoring a row. Restore the table dump into a scratch database and compare. The scratch
database gets a fresh name for this run, never an existing one; run the block with `set -e` so any failing command
stops the shell. The cleanup trap is registered only after `createdb` succeeded, so nothing is ever dropped except
the scratch database this run has just created:

```bash
set -e
SCRATCH="jobradar_material_check_$(date +%Y%m%d%H%M%S)_$$"
createdb --host=127.0.0.1 --username=jobradar "$SCRATCH"
trap 'dropdb --if-exists --host=127.0.0.1 --username=jobradar "$SCRATCH"' EXIT   # set only once createdb succeeded: drops only this new database
pg_restore --no-owner --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/$SCRATCH" "$HOME/jobradar-backups/owner-material-before-revert.dump"
for db in jobradar "$SCRATCH"; do
  psql "postgresql://jobradar@127.0.0.1:5432/$db" --tuples-only --command \
    "SELECT '$db', count(*), max(id) FROM owner_material;"
done
dropdb --host=127.0.0.1 --username=jobradar "$SCRATCH"
trap - EXIT
```

**Gate before any `Down`:** If the scratch `pg_restore` fails or the scratch count or `max(id)` differs from the
pre-revert record, stop: no `Down` runs. Stop on any other error in this block as well. If `createdb` failed,
nothing was created and nothing is dropped. When the rollback already took and scratch-verified the one full dump at the latest schema (steps 1–3 of
"Reverting all offer migrations"), that verified dump holds `owner_material` and covers this backup: reuse it and
skip the table dump and its scratch restore. For a selective restore, use the command below with that same verified
full dump — never use an archive that was not scratch-verified.

Once `AddOwnerMaterial` is applied again, restore the rows from the archive you scratch-verified. Run exactly one
of these two commands:

```bash
# (a) You verified the table dump:
pg_restore --data-only --table=owner_material --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/owner-material-before-revert.dump"
```

```bash
# (b) You verified the one full dump instead: restore owner_material selectively from it.
pg_restore --data-only --table=owner_material --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"
```

Then move the identity sequence past the restored ids (the `coalesce` also works when the table is empty) and
check against the record:

```bash
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --command \
  "SELECT setval(pg_get_serial_sequence('owner_material','id'), coalesce(max(id),0)+1, false) FROM owner_material;"
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
  "SELECT count(*), max(id) FROM owner_material;"
```

**Separate gate before any writer starts:** If the target restore fails, the `setval` fails, or the target count or
`max(id)` does not match the pre-revert record, do not start the worker or the API. Return to the calling rollback
with both writers stopped; finish its remaining checks before startup or deleting backups. This applies when any
step dropped `owner_material`, including a prerequisite revert.

## Managed offer sources: `offer_sources`

`OfferSourceStore` (`src/JobRadar.Core/Storage/OfferSourceStore.cs`) adds, edits, removes and lists managed sources
and records each fetch result. The display name is never the archive key: offers from a managed source are stored in
`raw_offers` under its generated `archive_key`.

- **Rename or enable/disable** keeps the archive key and the last fetch result.
- **Replacing the kind, URL or filter** keeps the row's `id` but gives it a fresh archive key and resets the four
  fetch-status columns to null, in the same update.
- **Removing** deletes only the `offer_sources` row. Adding the same settings again gets a fresh archive key.
- Archived offers are **never deleted or rekeyed**: offers under an old key stay in `raw_offers` (and `offers`) as
  they were.
- A new key is checked against every `offer_sources.archive_key` and every distinct `raw_offers.source` and drawn
  again on a collision. Configured sources (`Ingestion:Sources`) may not use a name starting with `src-` (any case),
  and the rehearsal batch uses `rehearsal`, so configured, rehearsal and managed archives stay disjoint.
- A fetch result is recorded against the archive key that was fetched: the `UPDATE` matches the row's current
  `archive_key`, so a result for a replaced or removed source's old key changes nothing.

The owner can recreate source settings in the app after a rollback.

## Ratings: `digest_feedback`

The API's `GET /digest/feedback?token=…` answers these links, so `Digest:FeedbackBaseUrl` points
at that route of the API (for example `https://<api host>/digest/feedback`), and the API and the
worker must run with the **same** `Digest:LinkSigningKey`. The API needs no profile.

Since #62 the route is **owner-only and read-only**: opening a link never writes a rating (a mail
scanner or link preview could otherwise rate offers). Since #67 a valid link opens a confirmation page
whose form posts the vote to the in-app rating command below.

- Signed out: `401`, with no redirect to sign-in and no `Location` header.
- Signed in as the owner: a valid token gets `200`, a confirmation page ("Your 👍 is not recorded
  yet.") with a form that POSTs `vote` and the antiforgery field to `/digests/items/{id}/rating`;
  nothing is looked up (an unknown item also gets `200`, and confirming it `404`) and nothing is
  written until the owner confirms. The page carries only the item id and the vote, never the token.
  A missing, malformed or tampered token gets `400`; a blank `Digest:LinkSigningKey` in the API gets
  `503`. A non-blank key shorter than 32 bytes stops the API at startup.
- The private-data guard does not apply to ratings (#67): the answers above are the same whether it
  is open or closed.
- Every response is `Cache-Control: no-store`.
- The token is a capability: the API never logs the token or the key. The request URL is kept out of
  the hosting logs: the API's logger factory caps `Microsoft.AspNetCore.Hosting.Diagnostics` at
  warnings, so no logging setting (not even a provider-specific one) brings it back, and the page
  reads the token from the query itself rather than as a handler argument MVC would log. Spans keep
  ASP.NET Core's default `url.query` redaction.

**The one write path** is `IDigestFeedbackRecorder.RateAsync(digestItemId, vote)`, behind the API's
owner-only `POST /digests/items/{id}/rating` (form fields `vote` = `up` or `down`, any case, the
antiforgery field and an optional local `returnUrl`). The digest pages (`/digests/latest`,
`/digests/{id}`) show 👍/👎 buttons per item posting there, with the current vote marked
`aria-pressed="true"`; the vote can be changed, not cleared.

- Signed out: `401` with no `Location`; a non-owner is redirected to `/denied`.
- A missing or invalid antiforgery token: `400`. A vote other than up/down: `400`. No such item: `404`.
- Stored: `303 See Other` to the local `returnUrl`, else `/digests/{digestId}#o{position}`.
- One upsert under a key-share lock of the item keeps one row per item; a different vote replaces the
  vote and `recorded_at`, the same vote changes nothing.
- Not gated by the private-data guard: votes are stored in every environment, so later work can
  reconcile them. The digest pages read each item's vote in both guard states; reason and gaps stay
  guarded.
- Each stored rating logs one Information event carrying only the item id and the vote.

**Langfuse feedback scores (#118).** After a vote is committed, the recorder sends one best-effort
`user-feedback` score to Langfuse (`POST /api/public/scores`, Basic auth from the same
`Telemetry:Langfuse` keys): value `1` for 👍 and `0` for 👎, `dataType` `NUMERIC`, attached to the
rating request's own exported trace (`traceId`), with metadata carrying only the item's `offerId`
(no comment, and no offer, profile or CV text). The score id is `{environment}-digest-item-{id}`
(the environment from `RAILWAY_ENVIRONMENT_NAME`, else the host environment, trimmed and lowercased),
so it stays the same for an item and environments sharing a project never collide; changing the vote
re-posts the same id and updates the value.

The score is posted while the rating request is still running, so it reaches Langfuse **before** that
request's server span is exported by the batch exporter (`TelemetryServiceCollectionExtensions`). The
sender therefore relies on two Langfuse Cloud behaviours: a score is accepted whose `traceId` is not
ingested yet (trace ingestion is asynchronous), and a score is **upserted by its caller-set `id`**, so
re-posting the same id leaves exactly one score carrying the latest value and `traceId`. The
[Langfuse score contract replay](#langfuse-score-contract-replay) below confirms both on Cloud with a
synthetic score; the integration tests match each score to the exported server span of its own POST.

The send is skipped when no Langfuse keys are set or
while the private-data guard is closed, and a Langfuse failure never fails the vote (the database is
the source of truth); each failed attempt logs one Warning carrying only the status or exception
type. Each click adds about **2 Langfuse units** (the score plus the client span of its POST) to the
rating trace that is already exported. At the default digest size (up to 10 offers a day), rating
every item once a day is about 300 clicks a month, about **600 units** — far below the 50,000-unit
Hobby limit (D7).

### Langfuse score contract replay

A controlled synthetic replay that confirms the two Cloud behaviours above: a score is accepted before
its trace is ingested, and re-posting the same score `id` upserts to one score with the latest value and
`traceId`. Run it **after the deploy, against the staging Langfuse project**, in your own shell (needs
`curl`, `jq` and `openssl`). It uses a synthetic score (name `contract-replay`, id
`staging-contract-replay-{random}`), never a real digest item id or the `user-feedback` name, so it adds
no rating data and does not pollute the eval signal.

**Privacy.** Take the keys from the Railway staging variables into your own shell — already injected by
Railway, or entered at hidden prompts (`read -rs`), never typed into a command that shell history keeps;
they never enter the repo. Only the final **yes / no / inconclusive** outcome is recorded, outside the
public repository. Never commit the keys, the score bodies, or the raw readback output.

**0. Setup — generate the ids before anything is posted.** `B` must be known independently of the
readback, because it is generated here, before the run.

```bash
# In your own shell; the keys come from the Railway staging variables, never from the repo.
export LANGFUSE_HOST="https://cloud.langfuse.com"   # the staging project's EU host
# Use keys already injected into this shell by Railway; otherwise enter them at the hidden prompts.
# `read -rs` does not echo and does not save the value in shell history. Never type a key into an
# `export` command: with normal Bash history enabled, that saves the literal secret in history.
[ -n "${LANGFUSE_PUBLIC_KEY:-}" ] || { read -rs -p 'Langfuse public key: ' LANGFUSE_PUBLIC_KEY; echo; }
[ -n "${LANGFUSE_SECRET_KEY:-}" ] || { read -rs -p 'Langfuse secret key: ' LANGFUSE_SECRET_KEY; echo; }
export LANGFUSE_PUBLIC_KEY LANGFUSE_SECRET_KEY
AUTH="$(printf '%s:%s' "$LANGFUSE_PUBLIC_KEY" "$LANGFUSE_SECRET_KEY" | base64 -w0)"

A="$(openssl rand -hex 16)"; B="$(openssl rand -hex 16)"     # two 32-hex trace ids
SCORE_ID="staging-contract-replay-$(openssl rand -hex 4)"    # synthetic score id
SPAN_A="$(openssl rand -hex 8)"; SPAN_B="$(openssl rand -hex 8)"
echo "A=$A B=$B score=$SCORE_ID"                              # keep B known independently
```

**1. Post both scores before either trace exists.** Both writes must answer 2xx before any trace is
sent; a non-2xx write makes the run **inconclusive** (stop here).

```bash
post_score() {  # $1=value $2=traceId
  curl -sS -o /dev/null -w '%{http_code}' -X POST "$LANGFUSE_HOST/api/public/scores" \
    -H "Authorization: Basic $AUTH" -H 'Content-Type: application/json' \
    -d "{\"id\":\"$SCORE_ID\",\"traceId\":\"$2\",\"name\":\"contract-replay\",\"value\":$1,\"dataType\":\"NUMERIC\"}"
}
S1="$(post_score 1 "$A")"; S2="$(post_score 0 "$B")"
echo "score writes: $S1 $S2"   # both must be 2xx before step 2
```

**2. Only now create traces A and B** (OTLP/HTTP JSON). If JSON OTLP is refused, use the ingestion
fallback below with the same ids.

```bash
NOW_NS="$(date +%s%N)"
trace_body() {  # $1=traceId $2=spanId
  printf '{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"contract-replay"}}]},"scopeSpans":[{"scope":{"name":"contract-replay"},"spans":[{"traceId":"%s","spanId":"%s","name":"contract-replay","kind":1,"startTimeUnixNano":"%s","endTimeUnixNano":"%s"}]}]}]}' "$1" "$2" "$NOW_NS" "$NOW_NS"
}
T1="$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$LANGFUSE_HOST/api/public/otel/v1/traces" \
  -H "Authorization: Basic $AUTH" -H 'Content-Type: application/json' -d "$(trace_body "$A" "$SPAN_A")")"
T2="$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$LANGFUSE_HOST/api/public/otel/v1/traces" \
  -H "Authorization: Basic $AUTH" -H 'Content-Type: application/json' -d "$(trace_body "$B" "$SPAN_B")")"
echo "trace writes: $T1 $T2"
```

Fallback if OTLP JSON is refused — `POST /api/public/ingestion` with one `trace-create` event per trace,
batched in one `{"batch":[…]}`. The two ids are different: each event's envelope `id` is a fresh unique
event id (another `openssl rand -hex 16`, **not** the trace id), while the 32-hex trace id (A or B)
belongs in `body.id`; `timestamp` is an ISO-8601 instant. See Langfuse's
[ingestion API schema](https://langfuse.com/docs/api).

**3. Confirm both traces are visible before reading the score back.** A trace that never becomes
visible makes the run **inconclusive**, not a contract result.

```bash
for T in "$A" "$B"; do
  code=000
  for i in $(seq 1 60); do
    code="$(curl -sS -o /dev/null -w '%{http_code}' "$LANGFUSE_HOST/api/public/traces/$T" -H "Authorization: Basic $AUTH")"
    [ "$code" = 200 ] && break; sleep 3
  done
  echo "trace $T visible: $code"   # must be 200 for both
done
```

**4. Poll both score reads in the same bounded window** (up to ~3 minutes): `GET /api/public/scores/{id}`
and the list filtered by name `contract-replay`, every round. Pass only when the by-id read **and** the
single matching list entry both show value `0` and `traceId` `B`. A failed HTTP or JSON read is not
evidence the score is missing — keep polling; only a `404` on the by-id read answers "no such score".

```bash
RESULT=inconclusive; LAST_GOOD=""
for i in $(seq 1 60); do   # ~3 minutes; both reads in every round
  ID_CODE="$(curl -sS -o by-id.json -w '%{http_code}' "$LANGFUSE_HOST/api/public/scores/$SCORE_ID" -H "Authorization: Basic $AUTH")"
  LIST_CODE="$(curl -sS -o list.json -w '%{http_code}' "$LANGFUSE_HOST/api/public/scores?name=contract-replay" -H "Authorization: Basic $AUTH")"
  # Valid round: the list answers 200 with parseable JSON, and the by-id read answers 200
  # (parseable) or 404. Anything else is a failed read: retry, never conclude "missing".
  if [ "$LIST_CODE" = 200 ] && jq -e . list.json >/dev/null 2>&1 \
     && { [ "$ID_CODE" = 404 ] || { [ "$ID_CODE" = 200 ] && jq -e . by-id.json >/dev/null 2>&1; }; }; then
    if [ "$ID_CODE" = 200 ]; then
      VAL="$(jq -r '.value // empty' by-id.json)"; TID="$(jq -r '.traceId // empty' by-id.json)"
    else
      VAL=""; TID=""   # 404: the by-id read answers "no such score"
    fi
    N="$(jq --arg id "$SCORE_ID" '[.data[] | select(.id==$id)] | length' list.json)"
    LVAL="$(jq --arg id "$SCORE_ID" -r '[.data[] | select(.id==$id)][0].value // empty' list.json)"
    LTID="$(jq --arg id "$SCORE_ID" -r '[.data[] | select(.id==$id)][0].traceId // empty' list.json)"
    LAST_GOOD="by-id value=$VAL traceId=$TID; list matches=$N value=$LVAL traceId=$LTID"
    # Pass only when both reads agree: exactly one score, value 0, traceId B.
    if [ "$N" = 1 ] && [ "$VAL" = 0 ] && [ "$TID" = "$B" ] && [ "$LVAL" = 0 ] && [ "$LTID" = "$B" ]; then
      RESULT=yes; break
    fi
  fi
  sleep 3
done
# Window ended with successful reads showing another state -> no; reads never succeeded -> inconclusive.
[ "$RESULT" = inconclusive ] && [ -n "$LAST_GOOD" ] && RESULT=no
echo "readback: $RESULT — $LAST_GOOD (expected: one score, value=0, traceId=$B)"
```

**5. Clean up** — delete the synthetic score and the local raw readback files, then record only the
outcome outside the repo.

```bash
curl -sS -o /dev/null -w 'delete: %{http_code}\n' -X DELETE "$LANGFUSE_HOST/api/public/scores/$SCORE_ID" \
  -H "Authorization: Basic $AUTH"
rm -f by-id.json list.json   # raw output stays local and is never committed
```

**Result (yes / no / inconclusive).**
- **Yes** — both score writes 2xx, both traces visible, and both reads agree: exactly one score with
  that id, value `0`, `traceId` `B`, in the by-id read and in the single matching list entry. The
  contract holds.
- **No** — setup succeeded (both writes 2xx and both traces visible) but the window ends with
  successful reads showing a dropped score (404 / no list match), two scores for the one id, or a
  value/`traceId` other than `0`/`B` in either read. The contract is disproved; the ordering fix is a
  follow-up ticket.
- **Inconclusive** — any score write non-2xx, a trace never visible, or reads that never succeed
  (HTTP errors or unparseable JSON throughout the window). Failed setup and failed reads are not a
  contract result; fix the setup and run again.

The API is the writer of `digest_feedback`, so every rollback below counts the API as a writer that
stays stopped until the ratings are restored.

## Deduplication groups: `offers.dedup_group_id`

Deduplication (`IDeduplicationJob`, `src/JobRadar.Core/Deduplication`) fills `dedup_group_id` in
two passes. Pass 1 links offers by exact keys, computed in memory and never stored:

- the normalized URL (scheme and host lowercased, http = https, no `www.`, default port,
  fragment, `utm_*` parameters or trailing `/`; an IPv6 host keeps its brackets and user info
  such as `tenant-a@` is kept, so different user info never matches). Each `utm_*` parameter is
  removed with one `&` separator; every other query segment, empty ones and their separators
  included, is kept in order, so `?a=1&&b=2` and `?a=1&b=2` stay apart, and a query left empty
  gets no `?`;
- a SHA-256 over the normalized company, title and set of locations (Unicode full case folding
  from a pinned `CaseFolding.txt` table, so `Σ`/`ς`/`σ`, `ß`/`ss` and `ﬃ`/`ffi` match, without
  diacritics, stripped per Unicode code point so supplementary-plane marks go too, whitespace
  collapsed). The table's header records its source, how to regenerate it and the Unicode licence. An offer without a company has no such key.

Pass 2 links by embedding similarity. Each pass-1 component is embedded once, through its
representative (its lowest `offers.id`), from a canonical text: the title, company, required
skills and a description (the payload's string `content` field when the payload is a JSON object
that has one, otherwise the whole payload), whitespace collapsed and the description cut to
1,000 characters. Two representatives are linked when their raw offers were fetched at most
`Deduplication:Similarity:WindowDays` days apart (default `30`, from 1 to 365, inclusive) and the
cosine similarity of their vectors is at least `Deduplication:Similarity:Threshold` (default
`0.92`, greater than 0 and at most 1). An empty or all-zero vector, or vectors of different
dimensions, never link. Vectors made by another model than the pinned `Llm:Embeddings:Model`
are never compared: changing the model re-embeds every representative on the next run. Invalid
settings stop the worker at startup with an error naming the setting. If an offer needs an
embedding and `Llm:Embeddings:Model` is blank, the run fails before any call.

A run reads the offers, embeds the representatives without a current row in batches of
`Llm:Limits:Embeddings:MaxBatchSize` (default 16), committing each batch's rows, and only then writes the group ids
in one transaction. A representative whose canonical text is over `Llm:Limits:Embeddings:MaxInputTokens` UTF-8 bytes
(default 8000) is never embedded or truncated and takes no part in pass 2, even when it has a current row, which is
kept; it is still grouped by exact keys, does not make the attempt retry, and is counted as `OffersTooLargeToEmbed`
in the run summary. If an
embedding call fails, the run fails without changing any `dedup_group_id`; the batches committed
before the failure are kept, so the next run embeds only the rest.

Ingestion may change an offer while a run is embedding (for example a second worker or a manual
ingestion run saving a new payload). So the write transaction reads the offers again, and if any
representative has no current embedding at that moment (its text changed since the first read,
or it is new), the run writes no group ids in that attempt and retries from a fresh read: it
embeds what is not current and plans again, up to `DeduplicationJob.MaxSnapshotAttempts` (3)
attempts in all, the first included. This keeps a changed offer from silently dropping out of
pass 2 and splitting a group that a fresh vector would still link. When the attempts run out, the
run fails with no `dedup_group_id` changed and keeps the embedding batches already committed; the
next run picks the work up. A change saved after the write transaction's read is handled by the
next run. The run's cost and embedded-offer count cover every attempt; the other counts come from
the attempt that wrote.

Each run links every two offers that share either key or are similar; linked offers form one
group (exact keys link however old the earlier offer is). Groups follow the current keys: they merge when a new offer bridges
them and split when a re-extraction (which resets `dedup_group_id` to null) removes the only
link. A group id that existed at the start of the run stays with the group holding its
lowest-`id` holder at that moment; a merged group keeps the id of the side with the lowest such
holder, and a group without one gets a new id. An offer whose `dedup_group_id` was reset to null
by re-extraction holds no id at the start of the next run, so its `offers.id` never decides which
side keeps the id, even when it is the lowest in its new group. All group-id writes of a run happen in one
transaction, and only changed rows are updated; the embedding batches before it commit on their
own. Similarity pairs are checked only within the time window: representatives are scanned in
`fetched_at` order, so a run's cost grows with the offers inside each window, not with every
pair in the archive. After a run every offer has a group, alone if it matches
nothing.

The canonical offer of a group is not stored: it is the member with the lowest `offers.id`
(`DedupGroupQueries.CanonicalOffers`).

## Applying migrations: the `migrate` command

Migrations are applied only by the worker's explicit `migrate` command. It applies every pending
migration and exits:

- exit code `0`: the database is at the latest migration (running it again changes nothing);
- non-zero exit code: it failed, and an Error-level log entry names the exception type. The
  log never includes the connection string or the password.

It is forward-only: it has no revert mode.

The connection string comes from the same setting the API and worker use,
`ConnectionStrings:JobRadar`, usually set as the environment variable
`ConnectionStrings__JobRadar`. Keep the password in a secret or a git-ignored `.env`, never in
the repository.

```bash
# From a checkout (locally: cp .env.example .env && docker compose up -d --wait first)
export ConnectionStrings__JobRadar='Host=127.0.0.1;Port=5432;Username=jobradar;Password=<secret>;Database=jobradar'
dotnet run --project src/JobRadar.Worker -- migrate
echo $?   # 0 on success

# From a published worker
ConnectionStrings__JobRadar='…' ./JobRadar.Worker migrate
```

The role in the connection string needs `CONNECT` on the database and `CREATE` on the `public`
schema. Without them `migrate` exits non-zero and applies nothing.

`AddOfferSearchIndexes` also needs pgvector: the server must provide it (0.8 or later), and the role must be
allowed to run `CREATE EXTENSION vector`, or an admin must have installed the extension beforehand
(`CREATE EXTENSION vector;`); `CREATE EXTENSION IF NOT EXISTS` then succeeds either way. Without this,
`migrate` exits non-zero when it reaches that migration and its transaction rolls back; on Railway the
worker's pre-deploy fails and the previous API keeps serving (`docs/RAILWAY.md`). `AddPgvectorStorage` runs
`CREATE EXTENSION IF NOT EXISTS vector` too, a no-op once `AddOfferSearchIndexes` has created it.

## Startup never migrates

Neither the API nor the worker applies migrations when it starts. Run `migrate` before you start
a new version that needs a new migration. Until then the worker fails on the missing tables, and
the API's `/health` answers 503: its `schema` check is unhealthy while any migration compiled into
the API build has no row in `__EFMigrationsHistory` (extra rows from a newer build are fine). Once
every one is applied, it turns 200 without a restart and keeps that result for the life of the
process. On Railway this keeps a new API out of traffic until the worker's pre-deploy `migrate` has
run (`docs/RAILWAY.md`). The check reports only status names and logs no migration, table or SQL.

A slow or blocked migration during a deploy meets two separate limits:

- **`migrate`'s per-command timeout.** `migrate` gives each SQL command Npgsql's default 30 s
  command timeout and has no deadline for the migration as a whole. A command blocked longer than
  that (for example waiting on a lock another session holds) fails `migrate`: it exits non-zero,
  the migration's transaction rolls back, and the worker's pre-deploy fails.
- **The API's readiness window.** On Railway a new API gets traffic only if its `/health` returns
  200 within `healthcheckTimeout` (120 s). If it doesn't, for example because `migrate` failed or
  ran too long, that API deployment fails and the previous API keeps serving.

Finishing the migration within 120 s is not enough on its own: every command must also stay within
30 s, and the new API must still answer 200 inside its window. While a migration is in flight,
`/health` answers 503 within its own 10 s bound; it turns 200 without a restart once the migration
commits.

Migrations must stay **expand-only**: add tables, columns and indexes, never drop, rename or
narrow what the running version uses. The previous API keeps serving on the newer schema until
the new one is healthy, and after a failed deploy it stays on that schema. Later M1 tickets rely on
this; a contracting change needs its own plan across two deploys.

## Reverting all offer migrations

Reverting to before `InitialOfferStorage` runs the `Down` of `AddOfferSources`, then of `AddCvVersions`, then of `AddOwnerMaterial`, then of `AddPipelineSchedulerLastRun`, then of `AddPgvectorStorage`, then of `AddOfferSearchIndexes`, then of `AddPipelineScheduler`, then of `AddOwnerCv`, then of `AddDigestItemSnapshots`, then of `AddOwnerProfile`, then of `AddCostApprovals`, then of `AddDigestFeedback`, then of
`AddDigests`, then of `AddOfferScores`, then of `AddOfferEmbeddings`, then of `AddOfferExtractions`
and then of `InitialOfferStorage`, and **drops `offer_sources`, `cv_versions`, `owner_material`, `profile_embeddings`, `pipeline_scheduler`, `owner_cv`, `owner_profile`, `cost_approvals`, `digest_feedback`, `digest_items`, `digests`,
`offer_scores`, `offer_embeddings`, `offer_extractions`, `raw_offers`, `offers` and
`offer_salary_ranges` with all their data**. `migrate` cannot revert. Reverting is a manual
operator step with the EF Core tools, for example:

```bash
dotnet ef database update 0 --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL, which is what the seventeen migrations' `Down` do. Back up `owner_material`, `owner_cv` and `owner_profile` first
("The owner's material", "The owner's CV" and "The owner's profile" above), and prove each backup restores before
step 4: the scratch restore of step 3 covers the one dump, and each table backup needs its own scratch restore
(or the verified one dump, which holds the same rows). `cost_approvals` references nothing. The dump
below, taken at the latest schema, holds its rows, but the data-only load in "Restoring the data" leaves it out, so
after that load the table is empty: run `cost-project` again in each environment that needs an approval. Only the
whole-database restore at the end of that section brings its rows back. `digest_feedback` references
`digest_items`, `digest_items` references `digests` and `offers`, `offer_scores` and
`offer_embeddings` reference `offers` and `offer_extractions` references `raw_offers`, so they are
dropped first, and all seventeen history entries go in the same transaction (`digest_items` is dropped whole, so the
snapshot columns go with it):

```sql
BEGIN;
DROP TABLE offer_sources;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferSources';
DROP TABLE cv_versions;
ALTER TABLE owner_cv DROP COLUMN upload_id;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddCvVersions';
DROP TABLE owner_material;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOwnerMaterial';
ALTER TABLE pipeline_scheduler DROP COLUMN last_run_started_at;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddPipelineSchedulerLastRun';
DROP TABLE profile_embeddings;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddPgvectorStorage';
DROP INDEX "IX_offers_search_vector";
ALTER TABLE offers DROP COLUMN search_vector;
DROP FUNCTION offer_search_skills_text(text[]);
DROP INDEX "IX_offer_embeddings_embedding";
DROP TRIGGER offer_embeddings_sync_vector ON offer_embeddings;
DROP FUNCTION sync_offer_embedding_vector();
ALTER TABLE offer_embeddings DROP COLUMN embedding;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferSearchIndexes';
-- the vector extension stays installed
-- record the scheduler pause before this drop (step 4 below); reapplying seeds paused = false
DROP TABLE pipeline_scheduler;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddPipelineScheduler';
DROP TABLE owner_cv;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOwnerCv';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDigestItemSnapshots';
DROP TABLE owner_profile;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOwnerProfile';
DROP TABLE cost_approvals;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddCostApprovals';
DROP TABLE digest_feedback;
DROP TABLE digest_items;
DROP TABLE digests;
DROP TABLE offer_scores;
DROP TABLE offer_embeddings;
DROP TABLE offer_extractions;
DROP TABLE offer_salary_ranges;
DROP TABLE offers;
DROP TABLE raw_offers;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDigestFeedback';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDigests';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferScores';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferEmbeddings';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferExtractions';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_InitialOfferStorage';
COMMIT;
```

Always follow this procedure exactly, **even when all nine tables are empty**. Empty tables do
not make the dump unnecessary: `digests_id_seq` and `digest_items_id_seq` keep counting after
rows are deleted, and 👍/👎 links already sent carry `digest_items` ids that stay valid (tokens are
signed, not stored). Dropping the tables drops both sequences; recreated, they start again at 1,
and an old link would then vote on a different offer. The dump holds both sequence positions,
and every restore below sets them back.

1. **Stop every offer writer**: the worker and the API, every instance. Confirm none are
   running (for example `docker compose ps` shows them stopped, and
   `SELECT pid, usename, application_name, client_addr FROM pg_stat_activity WHERE datname = 'jobradar';`
   shows no app connections apart from your own session).
2. **Take a dump** of the database into the private backup directory
   `$HOME/jobradar-backups`, **outside the repository checkout**. The dump holds personal data
   (the 👍/👎 ratings in `digest_feedback`), and this repository is public: never write it inside
   the checkout, where it could be staged by mistake. Run every command below from any directory;
   they all use this one absolute path. If your checkout is `$HOME` itself, pick another private
   directory outside it and use that path in every command instead.
   ```bash
   install -d -m 700 "$HOME/jobradar-backups"
   (umask 077 && pg_dump --format=custom --no-owner --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" --file="$HOME/jobradar-backups/jobradar-before-revert.dump")
   ```
   Only your user can read the directory and the file. Delete the dump once the rollback is
   finished and verified.
3. **Prove the dump restores** into a scratch database, and compare row counts and the digest
   sequence positions with the source. The scratch database gets a fresh name for this run, never an
   existing one; run the block with `set -e` so any failing command stops the shell. The cleanup trap is
   registered only after `createdb` succeeded, so nothing is ever dropped except the scratch database this
   run has just created:
   ```bash
   set -e
   SCRATCH="jobradar_restore_check_$(date +%Y%m%d%H%M%S)_$$"
   createdb --host=127.0.0.1 --username=jobradar "$SCRATCH"
   trap 'dropdb --if-exists --host=127.0.0.1 --username=jobradar "$SCRATCH"' EXIT   # set only once createdb succeeded: drops only this new database
   pg_restore --no-owner --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/$SCRATCH" "$HOME/jobradar-backups/jobradar-before-revert.dump"
   for db in jobradar "$SCRATCH"; do
     psql "postgresql://jobradar@127.0.0.1:5432/$db" --tuples-only --command \
       "SELECT '$db', (SELECT count(*) FROM raw_offers), (SELECT count(*) FROM offers), (SELECT count(*) FROM offer_salary_ranges), (SELECT count(*) FROM offer_extractions), (SELECT count(*) FROM offer_embeddings), (SELECT count(*) FROM offer_scores), (SELECT count(*) FROM digests), (SELECT count(*) FROM digest_items), (SELECT count(*) FROM digest_feedback);"
     psql "postgresql://jobradar@127.0.0.1:5432/$db" --tuples-only --command \
       "SELECT '$db', (SELECT last_value FROM digests_id_seq), (SELECT is_called FROM digests_id_seq), (SELECT last_value FROM digest_items_id_seq), (SELECT is_called FROM digest_items_id_seq);"
     psql "postgresql://jobradar@127.0.0.1:5432/$db" --tuples-only --command \
       "SELECT '$db', count(*), max(id) FROM owner_material;"
   done
   dropdb --host=127.0.0.1 --username=jobradar "$SCRATCH"
   trap - EXIT
   ```
   The `pg_restore` must succeed, and the nine counts, the four sequence values and the `owner_material` count and
   `max(id)` must be equal for both databases. If any command fails or the values differ, stop: do not revert. If
   `createdb` failed, nothing was created and nothing is dropped. Write the counts, the sequence values and the
   material count and `max(id)` down: every restore below checks against them.
4. **Only then revert** the migration (the command above). Before reverting, record the scheduler pause,
   `SELECT paused FROM pipeline_scheduler WHERE id = 1;` (step 2 of "The rollback procedure"): the full
   revert drops `pipeline_scheduler`, and reapplying `AddPipelineScheduler` seeds the row as **not paused**,
   so a recorded pause must be restored before any writer starts.
5. **Keep every writer stopped** until the data is restored into the target database (below),
   its row counts and digest sequences are verified, and the scheduler pause recorded in step 4 is
   restored and verified (step 5 of "The rollback procedure").

This dump is "the one dump" that every combined rollback below uses ("One dump for every
rollback"); the standalone path of "Reverting `AddOfferExtractions`" uses its own dump instead.

## Restoring the data

To restore the offers, digests and ratings into the target database after a full revert (for
example once the fixed migration is applied again), with writers still stopped. A dump taken at
the `AddDigestFeedback` schema is restored with all nine tables, `offer_extractions`,
`offer_embeddings`, `offer_scores`, `digests`, `digest_items` and `digest_feedback` included
(`digest_feedback` in a second, separate step after its parent tables are verified):
without the first three every raw offer would be extracted again, every representative offer
embedded again, and every passing offer scored again, at LLM cost, on the next runs; without the
digest tables every offer already sent would count as never shown and could appear in a digest
again; without `digest_feedback` every 👍/👎 rating would be lost.

```bash
# Recreate the schema at the migration the dump was taken from
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate

# Load only the data of the eight parent tables, into the existing tables, in one transaction
# (digest_feedback is not in this load: it is restored separately, after these are verified)
pg_restore --data-only --single-transaction --disable-triggers --exit-on-error \
  --table=raw_offers --table=offers --table=offer_salary_ranges --table=offer_extractions --table=offer_embeddings --table=offer_scores \
  --table=digests --table=digest_items --table=digests_id_seq --table=digest_items_id_seq \
  --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"

# Move the identity sequences past the restored ids (the digest ones never below their dumped position)
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" <<'SQL'
SELECT setval(pg_get_serial_sequence('raw_offers', 'id'), coalesce(max(id), 0) + 1, false) FROM raw_offers;
SELECT setval(pg_get_serial_sequence('offers', 'id'), coalesce(max(id), 0) + 1, false) FROM offers;
SELECT setval(pg_get_serial_sequence('offer_salary_ranges', 'id'), coalesce(max(id), 0) + 1, false) FROM offer_salary_ranges;
SELECT setval('digests_id_seq', greatest(coalesce((SELECT max(id) FROM digests), 0) + 1,
  (SELECT CASE WHEN is_called THEN last_value + 1 ELSE last_value END FROM digests_id_seq)), false);
SELECT setval('digest_items_id_seq', greatest(coalesce((SELECT max(id) FROM digest_items), 0) + 1,
  (SELECT CASE WHEN is_called THEN last_value + 1 ELSE last_value END FROM digest_items_id_seq)), false);
SQL
```

The `digests_id_seq` and `digest_items_id_seq` entries load each sequence's position from the dump.
That position, not `max(id)`, is the lower bound: when the newest digest was deleted before the
dump, `max(id)` is below ids already used, and a 👍/👎 link sent for such an id stays valid
(tokens are signed, not stored). Resetting to `max(id) + 1` would hand that id to a new item, and
the old link would then vote on a different offer. See "Restoring `digests` and `digest_items`"
below for the check.

`offer_extractions`, `offer_embeddings`, `offer_scores` and `digest_feedback` have no identity
sequence: their keys are the raw offer's id, the offer's id, the offer's id with the profile
version, and the digest item's id.

**Re-sync the search embedding after the load.** `--disable-triggers` switches off the
`offer_embeddings_sync_vector` trigger too, so the restored `offer_embeddings` rows have `embedding` NULL.
Before any writer restarts, run:

```bash
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --command \
  "UPDATE offer_embeddings SET vector = vector;"
```

The `UPDATE OF vector` trigger fires for every row and fills `embedding` from the restored `real[]`
(1536-element rows only; any other length stays NULL). `offers.search_vector` is a generated column and
needs no re-sync: it was computed during the load.

`--disable-triggers` needs a superuser; it switches the foreign keys off during the load, so the
order in which these eight tables load does not matter here. Then compare the row counts of the
eight tables (`raw_offers`, `offers`, `offer_salary_ranges`, `offer_extractions`, `offer_embeddings`,
`offer_scores`, `digests` and `digest_items`) with the counts from step 3:

```bash
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
  "SELECT (SELECT count(*) FROM raw_offers), (SELECT count(*) FROM offers), (SELECT count(*) FROM offer_salary_ranges), (SELECT count(*) FROM offer_extractions), (SELECT count(*) FROM offer_embeddings), (SELECT count(*) FROM offer_scores), (SELECT count(*) FROM digests), (SELECT count(*) FROM digest_items);"
```

Then check the digest sequences, as in step 3 of "Restoring `digests` and `digest_items`" below:
each `last_value` must be greater than the value in the dump's `setval` line when that line ends in
`true`, and at least that value when it ends in `false`. This holds when both digest tables were
empty in the dump: their sequences are restored all the same.

Only when the eight counts match and both sequences pass, restore `digest_feedback` from the same
dump with its foreign key checked ("Restoring `digest_feedback`" below), and compare its count
with the one from step 3. Then restore `owner_material` from the archive that was scratch-verified ("The owner's
material: `owner_material`" above): the `pg_restore` must succeed, the `coalesce`-based `setval` must run, and its
count and `max(id)` must equal the ones recorded before the revert. Restore `owner_profile` and `owner_cv` from
their backups and check them against their records too. Then restore the scheduler pause: `migrate` reseeded
`pipeline_scheduler` as not paused, so when the pause recorded before the revert (step 4 of "Reverting all offer
migrations") was `true`, run `scheduler pause` again (or
`UPDATE pipeline_scheduler SET paused = true, updated_at = now() WHERE id = 1;`) and check
`SELECT paused FROM pipeline_scheduler WHERE id = 1;` reads `true` (step 5 of "The rollback procedure").
Start the worker and the API again only when the `digest_feedback` count matches, the `owner_material` count and
`max(id)` match, the profile and CV checks passed, and the recorded pause is restored and verified.

This full data-only restore is only for a database whose nine tables are all empty after a full
revert. After a deliberate rollback of one migration (the sections below), the tables that kept
their rows are never reloaded: reloading them fails on duplicate keys. Restore only the dropped
tables, as each section says.

To restore the whole database instead (schema, history and data, for example onto a new server), follow the steps
below. Keep the worker and the API stopped throughout the restore and checks.
Use only the full archive scratch-verified in step 3 of "Reverting all offer migrations".

```bash
createdb --host=127.0.0.1 --username=jobradar jobradar
pg_restore --no-owner --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"
```

The full restore already loads `owner_material`; do not reload its rows. After `pg_restore` succeeds, run the
`coalesce`-based `setval` and query `count(*)` and `max(id)` on the target (use the final SQL block in "The owner's
material: `owner_material`"). The count and `max(id)` must match the pre-revert record from step 3 of "Reverting all
offer migrations". If the whole restore, sequence reset or comparison fails, do not start either writer. This is
the target-side failure gate in "The owner's material: `owner_material`", separate from scratch verification.

This whole-database restore of a dump taken at the latest schema brings back `cost_approvals` with its rows too. The
dump recreates the `vector` extension, the search columns and `profile_embeddings` (written by the ranking prefilter, #116), so the target server must provide pgvector (0.8 or
later) and the restoring role must be allowed to create the extension. A
restored approval counts only while the current settings still pass validation, the environment and hash match, and
`expires_at` is in the future ("Cost approvals: `cost_approvals`" above); if `cost-project` rejects the current
settings, correct them and run `cost-project` again. The data-only load above restores no approvals: `cost_approvals`
stays empty, so run `cost-project` again in each environment that needs one.

Pass passwords through `PGPASSWORD` or a `~/.pgpass` file, never on the command line.

## One dump for every rollback

Every older rollback below starts from the latest schema (`AddOfferSources` applied), with one exception: the
standalone path of "Reverting `AddOfferExtractions`", for a database whose newest migration is `AddOfferExtractions`.
That path has its own four-table dump (`jobradar-before-revert-extractions.dump`) and never uses or writes the one
below. For every other older rollback, take and verify the dump (steps 1–3 above) **once, before the first revert, that is
before any `Down` runs (before `AddOfferSources` is reverted)**, so it holds `cv_versions`, `owner_material`, `owner_cv`, `owner_profile`, `cost_approvals`,
`digest_feedback`, `digests`, `digest_items` (with its snapshot columns), `offer_scores`, `offer_embeddings`,
`offer_extractions` and `profile_embeddings` (written by the ranking prefilter, #116), and the positions of `digests_id_seq` and `digest_items_id_seq`. Every later step of the rollback reuses that same file: whenever a section below says to take
and verify the dump and this rollback has already done so, skip that step and go on with the verified file. The
selective restores below never load `cost_approvals`; only a whole-database restore of this dump brings its rows back
("Cost approvals: `cost_approvals`" above). Take it even when the digest tables (or
all tables) are empty: the sequence positions still have to be restored. **Never take a second
dump during a rollback**, at any intermediate schema: a dump taken after the digest tables were
dropped holds neither their rows nor their sequence positions, and writing it to
`$HOME/jobradar-backups/jobradar-before-revert.dump` would overwrite the only copy that has them. Keep the dump until
every dropped table is restored and verified.

### The rollback procedure

Every rollback of a migration older than `AddOfferSources` (every one except the standalone
`AddOfferExtractions` path, which runs no `migrate` and restores only `offer_extractions`) follows these steps, in this
order. The sections below give each migration's revert command and its restore; they never replace this order. Never
run an EF `database update <older migration>` before step 2 is done: from the latest schema it runs the `Down` of
every newer migration (including `AddOfferSources` and `AddCvVersions`), and can drop the material, the CV, the
snapshots and the saved profile before they are saved.

0. **Read the actual latest schema** (the newest applied migration):
   ```bash
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
     "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\" DESC LIMIT 1;"
   ```
   The prerequisite reverts of step 3 start at that migration and skip any newer one that was never applied.
1. **Stop every writer and take the one dump**, verified, at that schema (steps 1–3 of "Reverting all offer
   migrations"), before any `Down`.
2. **Save what the restores need, still before any `Down`**: when `AddOwnerMaterial` is applied, back up
   `owner_material` ("The owner's material: `owner_material`" above), prove the backup restores (its scratch restore,
   or the verified one dump of step 1, which holds the same rows) and write down
   `SELECT count(*), max(id) FROM owner_material;`; when `AddOwnerCv` is applied, back up `owner_cv` ("The
   owner's CV: `owner_cv`" above) and write down `SELECT file_name, size_bytes, sha256 FROM owner_cv;`; when
   `AddDigestItemSnapshots` is applied, save the
   snapshots (step 2 of "Reverting `AddDigestItemSnapshots`" below) and write their count down; when `AddOwnerProfile`
   is applied, back up `owner_profile` ("The owner's profile: `owner_profile`" above) and write down
   `SELECT count(*), version FROM owner_profile GROUP BY version;`; when `AddPipelineScheduler` is applied, write down
   the scheduler pause, `SELECT paused FROM pipeline_scheduler WHERE id = 1;` — reapplying that migration seeds the
   row as **not paused**, so a recorded pause must be restored in step 5 before any writer starts.
3. **Prerequisite reverts**, from the latest schema down to the migration being reverted, running only their revert
   commands (EF or SQL): `AddOfferSources` (its section), then `AddCvVersions` (its section), then `AddOwnerMaterial` (its section), then `AddPipelineSchedulerLastRun` (its section), then `AddPgvectorStorage` (its section), then `AddOfferSearchIndexes` (its section), then `AddPipelineScheduler` (its section), then `AddOwnerCv` (its section), then `AddDigestItemSnapshots` (step 3 of its section), then `AddOwnerProfile` (its section), then
   `AddCostApprovals`, then `AddDigestFeedback`, then `AddDigests`, then each newer migration, in the order of the
   sections below. Their restore steps wait for step 5.
4. **Revert the migration itself.**
5. **Reapply and restore**, with both writers stopped: one `migrate` run applies every reverted migration again.
   Restore dropped tables only, oldest migration first. When the digest tables were dropped, always restore
   `digests` and then `digest_items` ("Restoring `digests` and `digest_items`" below; the dump carries their snapshots).
   If `digest_feedback` was dropped, restore it next ("Restoring `digest_feedback`" below). If dropped, restore
   `owner_material` from the archive that was scratch-verified, run the `coalesce`-based `setval` and check its
   count and `max(id)` against step 2. If dropped, restore `owner_profile` from its backup and check its count and
   version against step 2, and if dropped, restore `owner_cv` from its backup and check it against step 2. If the
   rollback dropped the snapshots, run only the snapshot restore and check in step 4 of "Reverting `AddDigestItemSnapshots`"
   (it fills only snapshots still empty) and return here with both writers still stopped.
   **Restore the scheduler pause**: when step 2 recorded
   `paused = true`, run `scheduler pause` again (or
   `UPDATE pipeline_scheduler SET paused = true, updated_at = now() WHERE id = 1;`) and check
   `SELECT paused FROM pipeline_scheduler WHERE id = 1;` reads `true` — `migrate` reseeded the row as not paused.
   `cost_approvals` is not restored: run `cost-project` again.
6. **Start the writers** (the worker and the API) only when every restore of step 5 succeeded, every check passed,
   the `owner_material` count and `max(id)` check included, and the scheduler pause recorded in step 2 is restored.
   Then delete the snapshot file, the material backup, the profile backup and the CV backup.

Tables whose rows survived a revert are never reloaded. `offer_sources` is not restored either: recreate the managed
sources in the app ("Reverting `AddOfferSources`" below).

## Reverting `AddOfferSources` (deliberate rollback)

This is the latest migration, and the first revert of every older rollback ("The rollback procedure" above). Its
`Down` **drops only `offer_sources`**: every managed source's settings and last fetch result. Every other table and
its rows are kept, `raw_offers` and `offers` included: offers archived under a managed source's key stay under that
key, since there is no foreign key between them. Re-enter the source settings in the app rather than restoring the
rows from a backup:

1. **Stop every writer**: the worker and the API, every instance. Write down the managed sources
   (`SELECT display_name, kind, url, filter, enabled FROM offer_sources;`) if you want to re-enter them.
2. **Revert**, with the EF Core tools:

   ```bash
   dotnet ef database update AddCvVersions --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
   ```

   or the same in plain SQL:

   ```sql
   BEGIN;
   DROP TABLE offer_sources;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferSources';
   COMMIT;
   ```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise `migrate` applies it again (an empty table); recreate the sources in the app. Each one gets a fresh
archive key; offers archived under the old keys stay in `raw_offers` untouched. The API's `/health` answers 503
while the schema is behind the build.

## Reverting `AddOwnerMaterial` (deliberate rollback)

It is reverted right after `AddCvVersions` ("The rollback procedure" above). Its
`Down` **drops `owner_material` and every stored project and note**; every other table and its rows are kept. The
material is private and cannot be recreated, so the backup and its proof come before the `Down`:

1. **Stop every writer**: the worker and the API, every instance (as in step 1 of "Reverting all offer migrations").
2. **Back up `owner_material` and prove the backup restores** ("The owner's material: `owner_material`" above):
   take the table dump into `$HOME/jobradar-backups`, write down `SELECT count(*), max(id) FROM owner_material;`,
   and scratch-restore the dump with a matching count and `max(id)` — or reuse the verified one dump when this
   revert is a prerequisite of an older rollback (its steps 1–2 already did both). Listing the archive is not proof.
3. **Revert**, with the EF Core tools:

   ```bash
   dotnet ef database update AddPipelineSchedulerLastRun --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
   ```

   (from the latest schema, revert `AddOfferSources` and then `AddCvVersions` first) or the same in plain SQL:

   ```sql
   BEGIN;
   DROP TABLE owner_material;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOwnerMaterial';
   COMMIT;
   ```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise `migrate` applies it again (an empty table), then restore `owner_material` from the archive that was
scratch-verified, run the `coalesce`-based `setval` and check the count and `max(id)` against the record of step 2,
and only then start the writers again and delete the backup. The API's `/health` answers 503 while the schema is
behind the build.

## Reverting `AddPipelineSchedulerLastRun` (deliberate rollback)

It is reverted right after `AddOwnerMaterial` ("The rollback procedure" above).
Its `Down` **drops only `pipeline_scheduler.last_run_started_at`**: the paused flag and every row of every table are
kept, and the column itself needs no backup (it is evidence the next due run records again).

**When `AddOwnerMaterial` is applied**, the EF command below also runs its `Down` and drops every stored project
and note. Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
The plain-SQL form below drops only the column and never touches `owner_material`. Stop the writers first, then,
with the EF Core tools:

```bash
dotnet ef database update AddPgvectorStorage --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
ALTER TABLE pipeline_scheduler DROP COLUMN last_run_started_at;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddPipelineSchedulerLastRun';
COMMIT;
```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise `migrate` applies it again: the column comes back null for the kept row, and the next due scheduled run
records its start. While the column is gone, `scheduler status` and the final staging check cannot run. The API's
`/health` answers 503 while the schema is behind the build.

If any step of this rollback, including a prerequisite revert, dropped `owner_material`, restore it from the
scratch-verified archive, run the `coalesce`-based `setval`, and match the count and `max(id)` against the
pre-revert record. Keep the worker and the API stopped until all these checks pass.

## Reverting `AddPgvectorStorage` (deliberate rollback)

It is reverted right after `AddPipelineSchedulerLastRun` ("The rollback procedure" above).
Its `Down` **drops only `profile_embeddings`**; every other table and its rows are kept, and the `vector`
extension stays installed (`AddOfferSearchIndexes` created it, and it may predate both migrations). Once the
ranking prefilter (#116) has run, `profile_embeddings` holds rows: back it up before reverting, as for any dropped
table (its rows can be recomputed by re-embedding the profile, at LLM cost).

**When `AddOwnerMaterial` is applied**, the EF command below also runs its `Down` and drops every stored project
and note. Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
The plain-SQL form below drops only `profile_embeddings` and never touches `owner_material`.
Stop the writers first, then, with the EF Core tools:

```bash
dotnet ef database update AddOfferSearchIndexes --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE profile_embeddings;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddPgvectorStorage';
COMMIT;
```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise `migrate` applies it again and recreates `profile_embeddings` empty, so `profile_embeddings` itself needs
no restore. The API's `/health` answers 503 while the schema is behind the build.

If any step of this rollback, including a prerequisite revert, dropped `owner_material`, restore it from the
scratch-verified archive, run the `coalesce`-based `setval`, and match the count and `max(id)` against the
pre-revert record. Keep the worker and the API stopped until all these checks pass.

## Reverting `AddOfferSearchIndexes` (deliberate rollback)

It is reverted right after `AddPgvectorStorage` ("The rollback procedure" above).
Its `Down` **drops only the search columns and their machinery**: `offers.search_vector` and its GIN index,
`offer_embeddings.embedding` and its HNSW index, the `offer_embeddings_sync_vector` trigger and the
`sync_offer_embedding_vector` and `offer_search_skills_text` functions. Every row of every table is kept —
both columns are derived, so they themselves need no backup — and the `vector` extension stays installed (one
preinstalled before the migration survives too). An operator who wants the extension gone runs
`DROP EXTENSION vector` by hand after the revert; the pgvector image still ships it.

**When `AddOwnerMaterial` is applied**, the EF command below also runs its `Down` and drops every stored project
and note. Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
The plain-SQL form below drops only this migration's own objects and never touches `owner_material`.
Stop the writers first, then, with the EF Core tools:

```bash
dotnet ef database update AddPipelineScheduler --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP INDEX "IX_offers_search_vector";
ALTER TABLE offers DROP COLUMN search_vector;
DROP FUNCTION offer_search_skills_text(text[]);
DROP INDEX "IX_offer_embeddings_embedding";
DROP TRIGGER offer_embeddings_sync_vector ON offer_embeddings;
DROP FUNCTION sync_offer_embedding_vector();
ALTER TABLE offer_embeddings DROP COLUMN embedding;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferSearchIndexes';
COMMIT;
```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise, from the latest schema, follow the prerequisites in step 3 of "The rollback procedure": revert
`AddOfferSources`, then `AddCvVersions`, then `AddOwnerMaterial`, then `AddPipelineSchedulerLastRun`, then
`AddPgvectorStorage`: the EF command above would otherwise run their `Down` too. Then
`migrate` applies the migrations again: it recreates the columns, indexes, trigger and functions, backfills
`embedding` from the kept `real[]` vectors and regenerates every `search_vector`, so the search columns need no
restore. The API's `/health` answers 503 while the schema is behind the build.

If any step of this rollback, including a prerequisite revert, dropped `owner_material`, restore it from the
scratch-verified archive, run the `coalesce`-based `setval`, and match the count and `max(id)` against the
pre-revert record. Keep the worker and the API stopped until all these checks pass.

## Reverting `AddPipelineScheduler` (deliberate rollback)

It is reverted right after `AddOfferSearchIndexes` ("The rollback procedure" above). Its
`Down` **drops `pipeline_scheduler`** (the paused flag; with it gone the scheduler is never paused); every other table
and its rows are kept, and the scheduler state itself needs no backup.

**When `AddOwnerMaterial` is applied**, the EF command below also runs the `Down` of `AddOwnerMaterial`,
`AddPipelineSchedulerLastRun` and `AddOfferSearchIndexes` and drops every stored project and note.
Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
The plain-SQL form below drops only `pipeline_scheduler` and never touches `owner_material`.
Stop the writers first, then, with the EF Core tools:

```bash
dotnet ef database update AddOwnerCv --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE pipeline_scheduler;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddPipelineScheduler';
COMMIT;
```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise, record the pause before reverting (`SELECT paused FROM pipeline_scheduler WHERE id = 1;`, step 2 of
"The rollback procedure"): `migrate` applies the migration again and seeds the row as not paused, so when it
was paused, run `scheduler pause` again and check the flag reads `true` before either writer starts (step 5 of
"The rollback procedure"). The API's `/health` answers 503 while the schema is behind the build.

If any step of this rollback, including a prerequisite revert, dropped `owner_material`, restore it from the
scratch-verified archive, run the `coalesce`-based `setval`, and match the count and `max(id)` against the
pre-revert record. Keep the worker and the API stopped until all these checks pass.

## Reverting `AddOwnerCv` (deliberate rollback)

It is reverted right after `AddPipelineScheduler` ("The rollback procedure" above). Its
`Down` **drops `owner_cv` and the stored CV**; every other table and its rows are kept.

**When `AddOwnerMaterial` is applied**, the EF command below also runs the `Down` of every newer migration,
`AddOwnerMaterial` included, and drops every stored project and note.
Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
The plain-SQL form below drops only `owner_cv` and never touches `owner_material`. Stop every writer first,
back up `owner_cv` ("The owner's CV: `owner_cv`" above), and record `SELECT file_name, size_bytes, sha256 FROM owner_cv;`.
If the rollback drops the scheduler table, record its pause before reverting (step 2 of "The rollback procedure").
Then, with the EF Core tools:

```bash
dotnet ef database update AddDigestItemSnapshots --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE owner_cv;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOwnerCv';
COMMIT;
```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
Otherwise, apply the migrations again with `migrate`, then restore `owner_cv` from its backup while both writers
are stopped and check its `file_name`, `size_bytes` and `sha256` against that record.
If the scheduler table was dropped, restore and verify the recorded scheduler pause (steps 2 and 5 of "The rollback procedure").
If any step of this rollback, including a prerequisite revert, dropped `owner_material`, restore it from the scratch-verified archive,
run the `coalesce`-based `setval`, and match the count and `max(id)` against the pre-revert record.
Start the worker and the API only after the CV, scheduler and any required material restore and checks have passed.
If no step dropped `owner_material`, you may instead defer CV recovery and re-upload on `/cv` only after startup;
the scheduler check still applies.

## Reverting `AddDigestItemSnapshots` (deliberate rollback)

It is reverted right after `AddOwnerCv`. Its `Down` drops only the six snapshot columns of `digest_items` (`title`, `company`,
`url`, `salary_ranges`, `reason`, `gaps`), and with them **what every digest composed since showed**; every row of
every table, `digest_items` included, keeps its other columns.

**Step 3's EF command reverts every migration newer than `AddOwnerProfile`, not only this one.** From the latest
schema it also runs the `Down` of `AddOwnerMaterial`, `AddPipelineSchedulerLastRun`, `AddOfferSearchIndexes`, `AddPipelineScheduler` and `AddOwnerCv`,
dropping every stored project and note **and the stored CV**. Run the EF form only when the newest applied migration is
`AddDigestItemSnapshots` itself (its own boundary, where it drops only the snapshot columns). From any newer schema,
follow "The rollback procedure" above — its steps 1–2 take the verified one dump and save `owner_material`, `owner_cv`,
the snapshots and `owner_profile` before any `Down`, and its step 5 restores and checks them all before the writers
restart — or use step 3's plain-SQL form, which drops only the snapshot columns and never touches `owner_material` or
`owner_cv`. Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
Reapplying the migration adds the columns back empty (NULL), so
without a restore those items would show the offers' current data, labelled "current offer data", and "not recorded"
for reason and gaps. The snapshots are personal data (reason and gaps come from the profile): keep their copy in the
private backup directory and delete it once the restore is verified.

1. **Stop every writer**: the worker and the API, every instance (as in step 1 of "Reverting all offer migrations").
2. **Save the snapshots**, keyed by digest item id, before the revert:
   ```bash
   install -d -m 700 "$HOME/jobradar-backups"
   (umask 077 && psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --command \
     "\copy (SELECT id, title, company, url, salary_ranges, reason, gaps FROM digest_items WHERE title IS NOT NULL ORDER BY id) TO '$HOME/jobradar-backups/digest-item-snapshots.csv' WITH (FORMAT csv, HEADER)")
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
     "SELECT count(*) FROM digest_items WHERE title IS NOT NULL;"
   ```
   Write the count down. When this revert is a prerequisite of an older rollback, the one dump was already taken
   before this step ("The rollback procedure" above, steps 1–2).
3. **Revert**, with the EF Core tools:
   ```bash
   dotnet ef database update AddOwnerProfile --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
   ```
   or the same in plain SQL:
   ```sql
   BEGIN;
   ALTER TABLE digest_items DROP COLUMN gaps, DROP COLUMN reason, DROP COLUMN salary_ranges, DROP COLUMN url, DROP COLUMN company, DROP COLUMN title;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDigestItemSnapshots';
   COMMIT;
   ```
4. **Restore and check snapshots only**, with both writers still stopped. For the standalone snapshot rollback,
   run `migrate` after step 3 before restoring. If another rollback called this step, it has already run `migrate`
   and restored the `digest_items` rows if needed. The update fills only empty snapshot columns by digest item id:
   it inserts no row, replaces no other column, and touches neither `digest_feedback` nor any identity sequence.
   ```bash
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --set ON_ERROR_STOP=1 <<SQL
   BEGIN;
   CREATE TEMP TABLE saved_snapshots (id bigint PRIMARY KEY, title text, company text, url text, salary_ranges jsonb, reason text, gaps text[]);
   \copy saved_snapshots FROM '$HOME/jobradar-backups/digest-item-snapshots.csv' WITH (FORMAT csv, HEADER)
   UPDATE digest_items i SET title = s.title, company = s.company, url = s.url, salary_ranges = s.salary_ranges, reason = s.reason, gaps = s.gaps
   FROM saved_snapshots s WHERE i.id = s.id AND i.title IS NULL;
   SELECT count(*) FROM digest_items WHERE title IS NOT NULL;
   COMMIT;
   SQL
   ```
   The count must equal the recorded snapshot count. If another rollback called this step, return to that procedure
   with the worker and the API still stopped. Do not restore other tables, delete backups or start writers here.
5. **Finish a standalone snapshot rollback only.** If any step of this rollback, including a prerequisite revert,
   dropped `owner_material` or `owner_cv`, finish through steps 5–6 of "The rollback procedure" instead.
   Otherwise, start the worker and the API only after the snapshot check passes, then delete `digest-item-snapshots.csv`.

When the rollback goes further back (the sections below), follow "The rollback procedure" above: this revert comes
after the newer reverts (`AddOfferSources`, `AddCvVersions`, `AddOwnerMaterial`, `AddPipelineSchedulerLastRun`, `AddPgvectorStorage`, `AddOfferSearchIndexes`, `AddPipelineScheduler`, `AddOwnerCv`), once the
one dump, the material backup, the CV backup, the snapshot file and the `owner_profile` backup are taken; run only the revert command
(step 3), then go on with the next section. Step 4 here runs at the end of its step 5, once `digest_items` holds its
rows again.

## Reverting `AddOwnerProfile` (deliberate rollback)

Its `Down` **drops `owner_profile` and the saved profile** with it. It runs after `AddDigestItemSnapshots` is reverted
(and its snapshots saved), and only after `owner_profile` is backed up ("The owner's profile: `owner_profile`" above).

**The EF command below reverts every migration newer than `AddCostApprovals`, not only this one.** From the latest
schema it also runs the `Down` of `AddOwnerMaterial`, `AddPipelineSchedulerLastRun`, `AddOfferSearchIndexes`, `AddPipelineScheduler`, `AddOwnerCv` and
`AddDigestItemSnapshots`, dropping every stored project and note, **the stored CV** and the digest snapshots. Run the
EF form only when the newest applied migration is `AddOwnerProfile` itself (its own boundary, where it drops only
`owner_profile`). From any newer schema, follow "The rollback procedure" above — its steps 1–2 take the verified one
dump and save `owner_material`, `owner_cv`, the snapshots and `owner_profile` before any `Down`, and its step 5 restores
and checks them all before the writers restart — or use the plain-SQL form below, which drops only `owner_profile` and
never touches `owner_material`, `owner_cv` or the snapshots.
Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".
Stop every writer first: the API writes the table. With the EF Core tools:

```bash
dotnet ef database update AddCostApprovals --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE owner_profile;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOwnerProfile';
COMMIT;
```

When this is a prerequisite of an older rollback, run only the command above and go on with the next section.
If any step of this rollback, including a prerequisite revert, dropped `owner_material`, finish through steps 5–6
of "The rollback procedure". Use those same steps if any other prerequisite reverted a table or the snapshots.
If only `owner_profile` was dropped, apply the migration again with `migrate`, restore `owner_profile` from its
backup and check its count and version against the record before starting either writer.

## Reverting `AddCostApprovals` (deliberate rollback)

It is a prerequisite revert of every older rollback below, run after the newer migrations in the shared prerequisite
sequence ("The rollback procedure" above, step 3): `AddOfferSources`, `AddCvVersions`, `AddOwnerMaterial`, `AddPipelineSchedulerLastRun`, `AddPgvectorStorage`, `AddOfferSearchIndexes`,
`AddPipelineScheduler`, `AddOwnerCv`, `AddDigestItemSnapshots` and `AddOwnerProfile`. Its `Down` **drops
`cost_approvals` and every recorded approval**; every table still present at that point keeps its rows. Approvals are not
restored: once the migration is applied again the table is empty, so run `cost-project` again in each environment that
needs one (and if it rejects the current settings, correct them and run it again). Reverting it alone still follows
"The rollback procedure" above: the newer migrations are reverted first, after `owner_material` (backed up and
proven), `owner_cv`, the snapshots and `owner_profile` are saved and the scheduler pause is recorded, and all of
them are restored and checked after `migrate`, the `owner_material` count and `max(id)` check included, before any
writer restarts. Before any `Down` in a rollback that can drop `owner_material`, complete steps 1–2 of "The rollback procedure".

When it is a prerequisite revert of an older rollback (the sections below), that rollback has already stopped
every writer, taken and verified the one dump at the latest schema, saved `owner_material`, `owner_cv`, the snapshots and `owner_profile`,
recorded the scheduler pause, and reverted the newer migrations: run only the command below and go back to that section. Do not take the dump again, here or later in
the rollback: a dump taken after this revert holds no `cost_approvals`, and written to
`$HOME/jobradar-backups/jobradar-before-revert.dump` it would overwrite the only copy that has its rows. With the EF
Core tools:

```bash
dotnet ef database update AddDigestFeedback --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE cost_approvals;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddCostApprovals';
COMMIT;
```

`migrate` applies it again (an empty table). If any step of this rollback, including a prerequisite revert, dropped
`owner_material`, finish through steps 5–6 of "The rollback procedure"; leave both writers stopped until those
restore and verification steps pass.

## Reverting `AddDigestFeedback` (deliberate rollback)

Reverting only this migration is a separate, deliberate rollback, not part of a restore. Its `Down` **drops
`digest_feedback` and with it every stored 👍/👎 rating**. The eight older tables and their rows are kept.

The ratings are never given up: after `migrate` applies `AddDigestFeedback` again, the table
**must** be restored from the dump (below) before any writer restarts. Left empty, every rating
(the labels M2 ranking and evals need) would be lost.

Stop the worker and the API first (every instance): an API deployed before #62 writes
`digest_feedback`, and a click handled during the revert would be lost. Take and verify the dump
(steps 1–3 of "Reverting all offer migrations") at the latest schema, before any revert, and save `owner_material`, `owner_cv`, the snapshots,
`owner_profile` and the scheduler pause ("The rollback procedure" above). **Prerequisite reverts: `AddOfferSources`, then `AddCvVersions`, then `AddOwnerMaterial`, then `AddPipelineSchedulerLastRun`, then `AddPgvectorStorage`, then `AddOfferSearchIndexes`, then `AddPipelineScheduler`, then `AddOwnerCv`, then `AddDigestItemSnapshots`, then
`AddOwnerProfile`, then `AddCostApprovals`**: only then run their revert commands, and take no second dump. Then, with the EF Core tools:

```bash
dotnet ef database update AddDigests --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE digest_feedback;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDigestFeedback';
COMMIT;
```

When this revert is a prerequisite of an older rollback (the sections below), the dump is
already taken: run only the command above and go back to that section, which finishes with the
reapply and restore. Otherwise, apply the migration again, restore the ratings, then `owner_material` from the archive
that was scratch-verified (the `coalesce`-based `setval`, its count and `max(id)` checked against step 2 of "The
rollback procedure"), then `owner_profile`, the snapshots and the scheduler pause
(step 5 of "The rollback procedure"):

```bash
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate
```

Start writers only through step 6 of "The rollback procedure", after every applicable step 5 restore (including
`owner_cv` if dropped) and check has passed.

### Restoring `digest_feedback`

Every rollback that reverts `AddDigestFeedback` (this one and every older one below) ends with
these steps, after `migrate` has applied it again, **after** `digests` and `digest_items` are
restored (when the rollback dropped them), and with every writer, the API included, still
stopped. Use **the one dump**. `digest_feedback` references `digest_items`, which must hold its
rows first; `--disable-triggers` is not needed.

```bash
pg_restore --data-only --single-transaction --exit-on-error \
  --table=digest_feedback \
  --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
  "SELECT count(*) FROM digest_feedback;"
```

The count must equal the one from step 3. `digest_feedback` has no identity sequence. If the
count does not match, do not start the worker or the API.

## Reverting `AddDigests` (deliberate rollback)

Reverting `AddDigests` is a separate, deliberate rollback, not part of a restore. Its `Down` **drops `digest_items` and then `digests`, and with them the record of every digest and
of which offers it listed**. `raw_offers`, `offers`, `offer_salary_ranges`, `offer_extractions`,
`offer_embeddings` and `offer_scores` and their rows are kept.

The digest history is never given up: after `migrate` applies `AddDigests` again, both tables
**must** be restored from the dump (below) before any writer restarts. Left empty, every
qualifying offer would count as never shown and could appear in a digest again, and new
`digest_items` would reuse the ids that 👍/👎 links already sent carry, so an old link would vote
on a different offer.

Stop the worker and the API first (every instance), so no digest is composed and no feedback is
handled while you revert. Take and verify the dump (steps 1–3 of "Reverting all offer
migrations") at the latest schema, before any revert, even when both digest tables are empty, and save `owner_material`, `owner_cv`, the
snapshots, `owner_profile` and the scheduler pause ("The rollback procedure" above). **Prerequisite reverts: `AddOfferSources`, then `AddCvVersions`, then `AddOwnerMaterial`, then `AddPipelineSchedulerLastRun`, then `AddPgvectorStorage`, then `AddOfferSearchIndexes`, then `AddPipelineScheduler`, then `AddOwnerCv`, then `AddDigestItemSnapshots`, then
`AddOwnerProfile`, then `AddCostApprovals`, then `AddDigestFeedback`.** Run only their revert commands (EF or SQL, from their
sections above), in that order, and take no second dump; do not run
`migrate` or restore anything yet. Then, with the EF Core tools:

```bash
dotnet ef database update AddOfferScores --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE digest_items;
DROP TABLE digests;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddDigests';
COMMIT;
```

From the latest schema the EF command would also run the `Down` of every newer migration, the material, snapshot and
profile ones included; the prerequisite reverts have done that already, so both forms do the same thing.

When this revert is a prerequisite of an older rollback (the sections below), the dump is
already taken: run only the command above and go back to that section, which finishes with the
reapply and restore. Otherwise, apply the migration again (this applies `AddDigests` and
`AddDigestFeedback`) and restore the digest tables, as the next section says, then
`digest_feedback` ("Restoring `digest_feedback`" above), then `owner_material` from the archive that was
scratch-verified (the `coalesce`-based `setval`, its count and `max(id)` checked against step 2 of "The rollback
procedure"), then `owner_profile`, the snapshots and the scheduler pause (step 5 of "The rollback
procedure"). This is not optional, even when the
tables were empty before the revert: the restore also sets back the two sequence positions.

```bash
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate
```

Start writers only through step 6 of "The rollback procedure", after every applicable step 5 restore (including
`owner_cv` if dropped) and check has passed.

### Restoring `digests` and `digest_items`

Every rollback that reverts `AddDigests` (this one and every older one below) ends with these
steps, after `migrate` has applied `AddDigests` again and with every writer still stopped. Use
**the one dump** taken and verified before any table was dropped. Do not use the full data-only
restore above: the other tables still hold their rows, and reloading them fails on duplicate keys.

1. **Restore `digests`, then `digest_items`**, each with its identity sequence. They are two
   separate `pg_restore` runs, `digests` first: the foreign keys stay on, and `digest_items`
   references `digests` (the order of `--table` options in one run does not set the load order).
   `--disable-triggers` is not needed: `digests` is loaded first, and the other target, `offers`,
   still holds every row.

   ```bash
   pg_restore --data-only --single-transaction --exit-on-error \
     --table=digests --table=digests_id_seq \
     --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"

   pg_restore --data-only --single-transaction --exit-on-error \
     --table=digest_items --table=digest_items_id_seq \
     --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"
   ```

   The `*_id_seq` entries set each identity sequence to its position in the dump, which can be
   ahead of `max(id)` when the newest digest was deleted before the dump.

2. **Move both identity sequences past the restored ids, never below the dumped position.** The
   lower bound is the larger of `max(id) + 1` and the sequence's next value as restored:

   ```bash
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" <<'SQL'
   SELECT setval('digests_id_seq', greatest(coalesce((SELECT max(id) FROM digests), 0) + 1,
     (SELECT CASE WHEN is_called THEN last_value + 1 ELSE last_value END FROM digests_id_seq)), false);
   SELECT setval('digest_items_id_seq', greatest(coalesce((SELECT max(id) FROM digest_items), 0) + 1,
     (SELECT CASE WHEN is_called THEN last_value + 1 ELSE last_value END FROM digest_items_id_seq)), false);
   SQL
   ```

   Never reset them to `max(id) + 1` alone: a 👍/👎 link sent for an id above the remaining rows
   stays valid (tokens are signed, not stored), and a new item with that id would make it vote on
   a different offer.

3. **Check before any writer restarts.** The counts of `digests` and `digest_items` must equal the
   ones from step 3, and each sequence's next value must be at least the one in the dump:

   ```bash
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
     "SELECT (SELECT count(*) FROM digests), (SELECT count(*) FROM digest_items);"
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
     "SELECT last_value, is_called FROM digests_id_seq UNION ALL SELECT last_value, is_called FROM digest_items_id_seq;"
   pg_restore --data-only --table=digests_id_seq --table=digest_items_id_seq --file=- "$HOME/jobradar-backups/jobradar-before-revert.dump" | grep setval
   ```

   `is_called` is `f` after step 2, so `last_value` is the next id. It must be greater than the
   value in the dump's `setval(…, <value>, true)` line, or at least the value when that line ends
   in `false`. This check applies even when both tables were empty in the dump (all digests were
   deleted): their sequences are restored all the same, so ids already carried by sent links are
   never handed out again. If a count or a sequence does not match, do not start the worker or
   the API. When they match, restore `digest_feedback` ("Restoring `digest_feedback`" above)
   before either starts.

## Reverting `AddOfferScores` (deliberate rollback)

Its `Down` **drops `offer_scores` and with it every stored score, reason and gaps**.
`raw_offers`, `offers`, `offer_salary_ranges`, `offer_extractions` and `offer_embeddings` and
their rows are kept.

Know the cost before you do it: once `AddOfferScores` is applied again, `offer_scores` is empty
until it is restored. That is why the restore below is required: started with that restore skipped
or failed, **every passing canonical offer would be scored again by the ranking model, and paid
for, on the next ranking run**, including offers recorded as `Failed`, which are otherwise never
retried. Never start the worker or the API while the restore is skipped or failed. A restore that
succeeded and whose count matches step 3 of "Reverting all offer migrations" is verified even when
that count is 0 (the table was empty in the dump): it meets the restart requirements of step 5 like
any other.

1. **Stop every writer and take the one dump.** Stop the worker and the API (every instance) and
   take and verify the dump at the latest schema (steps 1–3 of "Reverting all offer migrations"),
   before any table is dropped ("One dump for every rollback"), and save `owner_material`, `owner_cv`, the snapshots, `owner_profile` and the scheduler pause ("The
   rollback procedure", step 2). Take no other dump in this rollback.
2. **Prerequisite reverts: `AddOfferSources`, then `AddCvVersions`, then `AddOwnerMaterial`, then `AddPipelineSchedulerLastRun`, then `AddPgvectorStorage`, then `AddOfferSearchIndexes`, then `AddPipelineScheduler`, then `AddOwnerCv`, then `AddDigestItemSnapshots`, then `AddOwnerProfile`, then `AddCostApprovals`, then
   `AddDigestFeedback`, then `AddDigests`.** Run only their
   revert commands (EF or SQL, from their sections above), in that order, with the dump of step 1.
   Take no dump in between. Do not run `migrate` or
   restore anything yet.
3. **Revert `AddOfferScores`**, with the EF Core tools:

   ```bash
   dotnet ef database update AddOfferEmbeddings --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
   ```

   or the same in plain SQL:

   ```sql
   BEGIN;
   DROP TABLE offer_scores;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferScores';
   COMMIT;
   ```

   From the latest schema the EF command would also run the `Down` of every newer migration, the material, snapshot and
   profile ones included; step 2 has done that already, so both forms do the same thing.

If you are also reverting `AddOfferEmbeddings` or `AddOfferExtractions`, stop here and continue
with their sections: they finish with the reapply and restore. Otherwise:

4. **Reapply and restore**, with every writer still stopped, from **the same dump**:

   ```bash
   ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate
   ```

   This applies `AddOfferScores`, `AddDigests`, `AddDigestFeedback` and every newer migration up to `AddOfferSources` again. Then restore
   `offer_scores`; this is required, even if it was empty in the dump. Restore **only**
   `offer_scores` (`--disable-triggers` is not needed: its foreign key's target, `offers`, still
   holds every row):

   ```bash
   pg_restore --data-only --single-transaction --exit-on-error \
     --table=offer_scores \
     --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"
   ```

   The `pg_restore` must succeed. Then check the six offer table counts against step 3 of "Reverting all offer migrations":
   `offer_scores` must equal its step 3 count, and `raw_offers`, `offers`,
   `offer_salary_ranges`, `offer_extractions` and `offer_embeddings` must equal theirs
   (unchanged).

   A restore has succeeded only when its `pg_restore` exits with status 0 and prints no
   `pg_restore: error`. A failed restore is a stop, **even when the count afterwards matches**
   step 3 of "Reverting all offer migrations" (a table that was empty in the dump stays at 0 rows either way):
   do not start the worker or the API, fix the cause and run that same restore again from **the
   same dump** (`--single-transaction` left the table empty). Never take a second dump. If every
   restore succeeded but a count does not match, stop the same way: do not start the worker or
   the API. That is a failed check, not a failed restore, so run no restore again: reloading a
   table that already holds its rows fails on duplicate keys. Keep every writer stopped, find out
   why the count differs (for example a writer that was not stopped, or the wrong database) and
   check the counts again.
5. **Restore the digest tables, always.** Follow "Restoring `digests` and `digest_items`" above
   with the same dump: `digests` then `digest_items`, both sequences with the dumped position as
   a lower bound, both counts and sequences checked against step 3 of "Reverting all offer migrations". This is
   required, even if the digest tables were empty. Then restore `digest_feedback` ("Restoring
   `digest_feedback`" above), then `owner_material` from the archive that was scratch-verified (the `coalesce`-based
   `setval`, its count and `max(id)` checked against step 2 of "The rollback procedure"), then `owner_profile`;
   restore and check `owner_cv` if dropped, then check the snapshots and restore the scheduler pause as in
   step 5 of "The rollback procedure". Start the worker and the API only when all of this holds: every
   `pg_restore` of steps 4 and 5 (`offer_scores`, `digests`, `digest_items`, `digest_feedback`)
   has succeeded; the `offer_scores` and six offer table count checks of step 4 have passed; and
   the digest counts, the digest sequences and the `digest_feedback` count have passed their
   checks. Do not start either while any restore has
   failed or any check has not passed. A failed restore is rerun from the same dump, as step 4
   says. A count or sequence check that fails after its restore succeeded is not fixed by
   reloading: keep both stopped, find the cause of the mismatch and check again, without running
   that restore a second time. Do not reload any other table: they kept their
   rows.

## Reverting `AddOfferEmbeddings` (deliberate rollback)

Its `Down` **drops `offer_embeddings` and with it every stored deduplication embedding**.
`raw_offers`, `offers`, `offer_salary_ranges` and `offer_extractions` and their rows are kept,
and so are the `dedup_group_id` values already written.

Know the cost before you do it: once `AddOfferEmbeddings` is applied again, `offer_embeddings`
and `offer_scores` are empty until they are restored. That is why the restores below are
required: started with either restore skipped or failed, **every representative offer would be
embedded again, and every passing offer scored again, and paid for, on the next runs**. Never
start the worker or the API while a restore is skipped or failed. A restore that succeeded and
whose count matches step 3 of "Reverting all offer migrations" is verified even when that count is
0 (the table was empty in the dump): it meets the restart requirements of step 5 like any other.

1. **Stop every writer and take the one dump.** Stop the worker and the API (every instance) and
   take and verify the dump at the latest schema (steps 1–3 of "Reverting all offer migrations"),
   before any table is dropped ("One dump for every rollback"), and save `owner_material`, `owner_cv`, the snapshots, `owner_profile` and the scheduler pause ("The
   rollback procedure", step 2). Take no other dump in this
   rollback, not even when the database reaches the `AddOfferEmbeddings` schema: by then the
   digest tables and `offer_scores` are gone, and a dump written over
   `$HOME/jobradar-backups/jobradar-before-revert.dump` would destroy the only copy of them.
2. **Prerequisite reverts: `AddOfferSources`, then `AddCvVersions`, then `AddOwnerMaterial`, then `AddPipelineSchedulerLastRun`, then `AddPgvectorStorage`, then `AddOfferSearchIndexes`, then `AddPipelineScheduler`, then `AddOwnerCv`, then `AddDigestItemSnapshots`, then `AddOwnerProfile`, then `AddCostApprovals`, then
   `AddDigestFeedback`, then `AddDigests`, then `AddOfferScores`.** Run only their revert commands
   (EF or SQL, from their sections above), in that order. Do not run `migrate` or restore anything
   in between.
3. **Revert `AddOfferEmbeddings`**, with the EF Core tools:

   ```bash
   dotnet ef database update AddOfferExtractions --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
   ```

   or the same in plain SQL:

   ```sql
   BEGIN;
   DROP TABLE offer_embeddings;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferEmbeddings';
   COMMIT;
   ```

   From the latest schema the EF command would also run the `Down` of every newer migration, the material, snapshot and
   profile ones included; step 2 has done that already, so both forms do the same
   thing.

If you are also reverting `AddOfferExtractions`, stop here and continue with its section at step 3
of its combined path, with the same verified dump: do not run its schema check, do not restart the
preflight and never enter its standalone path. It finishes with the reapply and restore. Otherwise:

4. **Reapply and restore**, with every writer still stopped, from **the same dump**:

   ```bash
   ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate
   ```

   This applies `AddOfferEmbeddings`, `AddOfferScores`, `AddDigests`, `AddDigestFeedback` and every newer
   migration up to `AddOfferSources` again, which recreates the search columns, the sync trigger and `profile_embeddings`.
   Then restore both tables this revert dropped; this is required, even if they were
   empty in the dump. Restore **only** `offer_embeddings` and then `offer_scores` (their
   foreign key's target, `offers`, still holds every row). Run the second `pg_restore` only after
   the first has succeeded:

   ```bash
   pg_restore --data-only --single-transaction --exit-on-error \
     --table=offer_embeddings \
     --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"

   pg_restore --data-only --single-transaction --exit-on-error \
     --table=offer_scores \
     --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump"
   ```

   Both `pg_restore` runs must succeed. The restore of `offer_embeddings` runs without `--disable-triggers`,
   so the `offer_embeddings_sync_vector` trigger fires and fills `embedding` from the restored vectors; no
   re-sync is needed here (unlike the full data-only restore in "Restoring the data"). Then check the six offer table counts against step 3 of "Reverting all offer migrations":
   `offer_embeddings` and `offer_scores` must equal their step 3 counts, and `raw_offers`,
   `offers`, `offer_salary_ranges` and `offer_extractions` must equal theirs (unchanged).

   A restore has succeeded only when its `pg_restore` exits with status 0 and prints no
   `pg_restore: error`. A failed restore is a stop, **even when the count afterwards matches**
   step 3 of "Reverting all offer migrations" (a table that was empty in the dump stays at 0 rows either way):
   do not start the worker or the API, fix the cause and run that same restore again from **the
   same dump** (`--single-transaction` left the table empty). Never take a second dump. If every
   restore succeeded but a count does not match, stop the same way: do not start the worker or
   the API. That is a failed check, not a failed restore, so run no restore again: reloading a
   table that already holds its rows fails on duplicate keys. Keep every writer stopped, find out
   why the count differs (for example a writer that was not stopped, or the wrong database) and
   check the counts again.
5. **Restore the digest tables, always.** Follow "Restoring `digests` and `digest_items`" above
   with the same dump: `digests` then `digest_items`, both sequences with the dumped position as
   a lower bound, both counts and sequences checked against step 3 of "Reverting all offer migrations". This is
   required, even if the digest tables were empty. Then restore `digest_feedback` ("Restoring
   `digest_feedback`" above), then `owner_material` from the archive that was scratch-verified (the `coalesce`-based
   `setval`, its count and `max(id)` checked against step 2 of "The rollback procedure"), then `owner_profile`;
   restore and check `owner_cv` if dropped, then check the snapshots and restore the scheduler pause as in
   step 5 of "The rollback procedure". Start the worker and the API only when all of this holds: every
   `pg_restore` of steps 4 and 5 (`offer_embeddings`, `offer_scores`, `digests`, `digest_items`,
   `digest_feedback`) has succeeded; the six offer table count checks of step 4 have passed; and
   the digest counts, the digest sequences and the `digest_feedback` count have passed their
   checks. Do not start either while any restore has
   failed or any check has not passed. A failed restore is rerun from the same dump, as step 4
   says. A count or sequence check that fails after its restore succeeded is not fixed by
   reloading: keep both stopped, find the cause of the mismatch and check again, without running
   that restore a second time. Do not reload any other table: they kept their
   rows.

## Reverting `AddOfferExtractions` (deliberate rollback)

Its `Down` **drops `offer_extractions` and with it the whole extraction state**. `raw_offers`,
`offers` and `offer_salary_ranges` and their rows are kept.

Know the cost before you do it: once `AddOfferExtractions` is applied again, `offer_extractions`,
`offer_embeddings` and `offer_scores` are empty until they are restored. That is why the restores
below are required: started with any of these restores skipped or failed, **every raw offer
would be due again and re-extracted by the LLM, and paid for, on the next extraction run**
(embeddings and scores likewise), including offers recorded as `Failed`, which are otherwise never
retried. A re-extraction replaces the offer's fields and salary ranges in place and resets its
`dedup_group_id`. Never start the worker or the API while a restore is skipped or failed. A
restore that succeeded and whose count matches step 3 of "Reverting all offer migrations" is
verified even when that count is 0 (the table was empty in the dump): it meets the restart
requirements of step 5 like any other.

### Which path: check the schema first

**If you got here from step 3 of "Reverting `AddOfferEmbeddings`"** (a combined rollback already
in progress: its prerequisite reverts have run and `AddOfferEmbeddings` is reverted), do not run
this check and do not restart the preflight: continue at step 3 of the combined path below, with
the original verified `jobradar-before-revert.dump`.

Otherwise, before anything else, read the newest applied migration:

```bash
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
  "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\" DESC LIMIT 1;"
```

Then follow **exactly one** of the two paths:

- it ends in `_AddOfferSources` (the latest schema), `_AddCvVersions`, `_AddOwnerMaterial`, `_AddPipelineSchedulerLastRun`, `_AddPgvectorStorage`, `_AddOfferSearchIndexes`, `_AddPipelineScheduler`, `_AddOwnerCv`, `_AddDigestItemSnapshots`, `_AddOwnerProfile` or `_AddCostApprovals`:
  the **combined path** below. Revert nothing yet: its step 1 takes the one dump and saves `owner_material`, `owner_cv`, the snapshots,
  `owner_profile` and the scheduler pause (where applied) first, and its step 2 reverts from the newest applied migration down, with no
  second dump;
- it ends in `_AddDigestFeedback` (`AddCostApprovals` was never applied): the **combined path** below, whose step 2
  then starts at `AddDigestFeedback`;
- it ends in `_AddOfferExtractions`, and no rollback is in progress: the **standalone path**
  ("Standalone path: from the `AddOfferExtractions` schema" below).

Anything else: stop. **Never start the standalone path once a combined rollback has begun**,
that is once any migration newer than `AddOfferExtractions` was reverted in this rollback: the
database then only looks like the `AddOfferExtractions` schema, and the tables already dropped
can be brought back only from the combined path's dump. Finish the combined path instead.

### Combined path: from the latest schema

1. **Stop every writer and take the one dump.** Stop the worker and the API (every instance) and
   take and verify the dump at the latest schema (steps 1–3 of "Reverting all offer migrations"),
   before any table is dropped ("One dump for every rollback"), and save `owner_material`, `owner_cv`, the snapshots, `owner_profile` and the scheduler pause ("The
   rollback procedure", step 2). Take no other dump in this
   rollback, not even when the database reaches the `AddOfferExtractions` schema: by then the
   digest tables, `offer_scores` and `offer_embeddings` are gone, and a dump written over
   `$HOME/jobradar-backups/jobradar-before-revert.dump` would destroy the only copy of them.
2. **Prerequisite reverts: `AddOfferSources`, then `AddCvVersions`, then `AddOwnerMaterial`, then `AddPipelineSchedulerLastRun`, then `AddPgvectorStorage`, then `AddOfferSearchIndexes`, then `AddPipelineScheduler`, then `AddOwnerCv`, then `AddDigestItemSnapshots`, then `AddOwnerProfile`, then `AddCostApprovals` (each when it
   is applied), then `AddDigestFeedback`, then `AddDigests`, then `AddOfferScores`, then `AddOfferEmbeddings`.** Run
   only their revert commands (EF or SQL, from their sections above), in that order. Do not run
   `migrate` or restore anything in between.
3. **Revert `AddOfferExtractions`**, with the EF Core tools:

   ```bash
   dotnet ef database update InitialOfferStorage --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
   ```

   or the same in plain SQL:

   ```sql
   BEGIN;
   DROP TABLE offer_extractions;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferExtractions';
   COMMIT;
   ```

   From the latest schema the EF command would also run the `Down` of every newer migration, the material, snapshot and
   profile ones included; step 2 has done that already, so both forms do the same thing.
4. **Reapply and restore**, with every writer still stopped, from **the same dump**. Do not use the
   full data-only restore: `raw_offers`, `offers` and `offer_salary_ranges` still hold their
   rows, so reloading them fails on duplicate keys.

   ```bash
   ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate
   ```

   This applies `AddOfferExtractions`, `AddOfferEmbeddings`, `AddOfferScores`, `AddDigests`,
   `AddDigestFeedback` and every newer migration up to `AddOfferSources` again. Then restore all three tables this revert dropped; this is
   required, even if they were empty in the dump. Restore **only** `offer_extractions`, then
   `offer_embeddings`, then `offer_scores` (their foreign keys' targets, `raw_offers` and
   `offers`, still hold every row; none of them has an identity sequence). The loop stops at the
   first `pg_restore` that fails and names that table:

   ```bash
   for table in offer_extractions offer_embeddings offer_scores; do
     pg_restore --data-only --single-transaction --exit-on-error \
       --table="$table" \
       --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" "$HOME/jobradar-backups/jobradar-before-revert.dump" \
       || { echo "pg_restore of $table failed: stop, do not start the worker or the API" >&2; break; }
   done
   psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
     "SELECT (SELECT count(*) FROM raw_offers), (SELECT count(*) FROM offers), (SELECT count(*) FROM offer_salary_ranges), (SELECT count(*) FROM offer_extractions), (SELECT count(*) FROM offer_embeddings), (SELECT count(*) FROM offer_scores);"
   ```

   All three `pg_restore` runs must succeed. The three restored counts must equal the ones from
   step 3 of "Reverting all offer migrations", and `raw_offers`, `offers` and `offer_salary_ranges` must equal theirs
   (unchanged).

   A restore has succeeded only when its `pg_restore` exits with status 0 and prints no
   `pg_restore: error`. A failed restore is a stop, **even when the count afterwards matches**
   step 3 of "Reverting all offer migrations" (a table that was empty in the dump stays at 0 rows either way):
   do not start the worker or the API, fix the cause and run that same restore again from **the
   same dump** (`--single-transaction` left the table empty). Never take a second dump. If every
   restore succeeded but a count does not match, stop the same way: do not start the worker or
   the API. That is a failed check, not a failed restore, so run no restore again: reloading a
   table that already holds its rows fails on duplicate keys. Keep every writer stopped, find out
   why the count differs (for example a writer that was not stopped, or the wrong database) and
   check the counts again.
   If the loop stopped at a table, the tables before it are already restored: rerun the restore
   for the failed table and every table after it, in the same order, and not for the ones before
   it (reloading them fails on duplicate keys).
5. **Restore the digest tables, always.** Follow "Restoring `digests` and `digest_items`" above
   with the same dump: `digests` then `digest_items`, both sequences with the dumped position as
   a lower bound, both counts and sequences checked against step 3 of "Reverting all offer migrations". This is
   required, even if the digest tables were empty. Then restore `digest_feedback` ("Restoring
   `digest_feedback`" above), then `owner_material` from the archive that was scratch-verified (the `coalesce`-based
   `setval`, its count and `max(id)` checked against step 2 of "The rollback procedure"), then `owner_profile`;
   restore and check `owner_cv` if dropped, then check the snapshots and restore the scheduler pause as in
   step 5 of "The rollback procedure". Start the worker and the API only when all of this holds: every
   `pg_restore` of steps 4 and 5 (`offer_extractions`, `offer_embeddings`, `offer_scores`,
   `digests`, `digest_items`, `digest_feedback`) has succeeded; the six offer table count checks
   of step 4 have passed; and the digest counts, the digest sequences and the `digest_feedback`
   count have passed their checks. Do not start either while any restore has
   failed or any check has not passed. A failed restore is rerun from the same dump, as step 4
   says. A count or sequence check that fails after its restore succeeded is not fixed by
   reloading: keep both stopped, find the cause of the mismatch and check again, without running
   that restore a second time. Do not reload `raw_offers`,
   `offers` or `offer_salary_ranges`: they kept their rows.

### Standalone path: from the `AddOfferExtractions` schema

Only for a database whose newest applied migration is `AddOfferExtractions` (the check above),
with no other rollback in progress. At this schema the database has four offer tables,
`raw_offers`, `offers`, `offer_salary_ranges` and `offer_extractions`, and no digest tables or
digest sequences, so the nine-table preflight of "Reverting all offer migrations" does not work
here (its queries name tables that do not exist yet). This path has its own four-table dump and
checks. It writes its dump to its own file, `jobradar-before-revert-extractions.dump`, and
**never writes to `$HOME/jobradar-backups/jobradar-before-revert.dump`**, which belongs to
combined rollbacks.

The EF commands in this path need a startup project that references
`Microsoft.EntityFrameworkCore.Design`, which none of the repository's projects does. Make a
throwaway one **outside the checkout** (for example `$HOME/jobradar-ef`), once:

```bash
dotnet new console --output "$HOME/jobradar-ef" --name JobRadarEf
dotnet add "$HOME/jobradar-ef" reference "$PWD/src/JobRadar.Core/JobRadar.Core.csproj"   # run from the checkout root
dotnet add "$HOME/jobradar-ef" package Microsoft.EntityFrameworkCore.Design --version 10.0.*
dotnet tool install --global dotnet-ef --version 10.0.*   # if `dotnet ef` is not installed yet
```

**One target for every step.** Every command in this path reaches the database through the same
explicit settings, set once in one shell. That shell first clears **every** inherited `PG*`
variable (`PGHOSTADDR`, `PGSERVICE`, `PGSERVICEFILE`, `PGSYSCONFDIR`, `PGOPTIONS` and the rest), so
no setting left over from another session can send the Postgres tools to a different server than
the EF tools: libpq prefers an inherited `PGHOSTADDR` over `PGHOST`, while Npgsql ignores it. The
host is an IP address, not a name, so no name lookup can differ between the two either. The shell
runs with `set -euo pipefail`, so **any failing command stops the procedure** (it ends the shell:
open it with `bash` from your login shell, so you land back there). Run every step below in this
one shell. Never use `$ConnectionStrings__JobRadar` or a URI typed by hand in this path: a
connection string left over from another database would revert a database that was never checked
or dumped.

```bash
set -euo pipefail
unset $(compgen -e | grep '^PG' || true)   # no inherited libpq routing (PGHOSTADDR, PGSERVICE, …)
export PGHOST=127.0.0.1 PGPORT=5432 PGUSER=jobradar PGDATABASE=jobradar PGPASSFILE="$HOME/.pgpass"   # the database to roll back; PGHOST is an IP address
EF_CONNECTION="Host=$PGHOST;Port=$PGPORT;Username=$PGUSER;Database=$PGDATABASE;Passfile=$PGPASSFILE"
EF_TARGET=(--project src/JobRadar.Core --startup-project "$HOME/jobradar-ef" --connection "$EF_CONNECTION")   # dotnet ef runs from the checkout root
PSQL=(psql --no-psqlrc --set=ON_ERROR_STOP=1 --tuples-only --no-align)
COUNTS="SELECT (SELECT count(*) FROM raw_offers) || ' ' || (SELECT count(*) FROM offers) || ' ' || (SELECT count(*) FROM offer_salary_ranges) || ' ' || (SELECT count(*) FROM offer_extractions);"
NEWEST='SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1;'
TABLE_ID="SELECT to_regclass('offer_extractions')::oid;"
DUMP="$HOME/jobradar-backups/jobradar-before-revert-extractions.dump"
BASELINE="$HOME/jobradar-backups/jobradar-before-revert-extractions.baseline"
```

The password never goes on a command line or into `EF_CONNECTION`: keep it in `~/.pgpass` (mode
600, a line `127.0.0.1:5432:*:jobradar:<password>`), which `psql`, `pg_dump`, `pg_restore`,
`createdb`, `dropdb` and Npgsql (the EF tools) all read. The `*` in it covers the scratch database
too. `PGDATABASE` is the only database name the steps use, apart from the scratch database.

`dotnet ef migrations list` exits with 0 even when it cannot reach the database, and then prints
every migration without `(Pending)`, as if all were applied. So every EF check below requires a
`(Pending)` line: only a connected run prints one.

1. **Stop every writer and check the target.** Stop the worker and the API (every instance).
   Confirm none are running, that the target is at the `AddOfferExtractions` schema, and that the
   EF tools see that same schema:
   ```bash
   docker compose ps   # the worker and the API are stopped
   "${PSQL[@]}" --command "SELECT pid, usename, application_name, client_addr FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid();"
   NEWEST_NOW="$("${PSQL[@]}" --command "$NEWEST")"
   echo "$PGHOST:$PGPORT/$PGDATABASE is at $NEWEST_NOW"
   [[ "$NEWEST_NOW" == *_AddOfferExtractions ]]
   EF_VIEW="$(dotnet ef migrations list "${EF_TARGET[@]}" --no-color --prefix-output)"
   grep -Eq '^data: +[0-9]+_AddOfferExtractions$' <<<"$EF_VIEW"
   grep -Eq '^data: +[0-9]+_AddOfferEmbeddings \(Pending\)$' <<<"$EF_VIEW"
   ```
   The `pg_stat_activity` query must show no app connections. The shell stops unless the newest
   migration ends in `_AddOfferExtractions` and the EF tools, connected, list `AddOfferExtractions`
   as applied and `AddOfferEmbeddings` as pending.
2. **Take the standalone dump** into the private backup directory `$HOME/jobradar-backups`,
   outside the repository checkout (as in step 2 of "Reverting all offer migrations"). Neither the
   dump nor its baseline file may exist yet, so an old dump can never pass for this one; `test`
   stops the shell if one does.
   ```bash
   install -d -m 700 "$HOME/jobradar-backups"
   test ! -e "$DUMP"
   test ! -e "$BASELINE"
   (umask 077 && pg_dump --format=custom --no-owner --file="$DUMP")
   ```
3. **Prove the dump restores** into a new scratch database, and compare the four counts with the
   target. The scratch database gets a fresh name for this run, never the target's, and
   `createdb` stops the shell if a database of that name exists already: nothing is ever dropped
   here except the scratch database this step has just created.
   ```bash
   SCRATCH="jobradar_restore_check_$(date +%Y%m%d%H%M%S)_$$"
   test "$SCRATCH" != "$PGDATABASE"
   createdb "$SCRATCH"
   trap 'dropdb --if-exists "$SCRATCH"' EXIT   # set only once createdb succeeded: drops only this new database
   pg_restore --no-owner --exit-on-error --single-transaction --dbname="$SCRATCH" "$DUMP"
   SOURCE_COUNTS="$("${PSQL[@]}" --command "$COUNTS")"
   SCRATCH_COUNTS="$("${PSQL[@]}" --dbname="$SCRATCH" --command "$COUNTS")"
   echo "target: $SOURCE_COUNTS  scratch: $SCRATCH_COUNTS"
   test -n "$SOURCE_COUNTS"
   test "$SOURCE_COUNTS" = "$SCRATCH_COUNTS"
   dropdb "$SCRATCH"
   trap - EXIT
   SOURCE_TABLE_ID="$("${PSQL[@]}" --command "$TABLE_ID")"
   (umask 077 && printf 'SOURCE_COUNTS=%q\nSOURCE_TABLE_ID=%q\n' "$SOURCE_COUNTS" "$SOURCE_TABLE_ID" > "$BASELINE")
   ```
   The four counts (`raw_offers`, `offers`, `offer_salary_ranges`, `offer_extractions`) must be
   equal for both databases. **If any command above fails or any count differs, the shell stops:
   do not revert.** If `createdb` failed, nothing was created and nothing is dropped; otherwise
   the scratch database is dropped as the shell ends. Find the cause, delete the standalone dump
   and its baseline file, and start again at step 1. The baseline file keeps the four counts and
   the identity of the current `offer_extractions` table for the steps below and for "If the
   shell stops" (write the counts down too).
4. **Only then revert `AddOfferExtractions`**, with every writer still stopped, in plain SQL (the
   form of step 3 of the combined path) through the same `psql` that ran the checks. Do not use
   the EF form of the revert in this path. The check and the revert run in **one transaction**:
   it locks the four tables and drops nothing unless the newest migration still ends in
   `_AddOfferExtractions`, the four counts still equal the baseline and `offer_extractions` is
   still the table that was dumped. Otherwise it rolls back and the shell stops.
   ```bash
   "${PSQL[@]}" --set=counts="$SOURCE_COUNTS" --set=table_id="$SOURCE_TABLE_ID" <<'SQL'
   BEGIN;
   LOCK TABLE raw_offers, offers, offer_salary_ranges, offer_extractions IN ACCESS EXCLUSIVE MODE;
   SELECT set_config('jobradar.counts', :'counts', true), set_config('jobradar.table_id', :'table_id', true);
   DO $$
   BEGIN
     IF (SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1) NOT LIKE '%\_AddOfferExtractions'
        OR (SELECT count(*) FROM raw_offers) || ' ' || (SELECT count(*) FROM offers) || ' ' || (SELECT count(*) FROM offer_salary_ranges) || ' ' || (SELECT count(*) FROM offer_extractions) <> current_setting('jobradar.counts')
        OR to_regclass('offer_extractions')::oid::text <> current_setting('jobradar.table_id') THEN
       RAISE EXCEPTION 'not the checked database or state: nothing reverted';
     END IF;
   END $$;
   DROP TABLE offer_extractions;
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferExtractions';
   COMMIT;
   SQL
   ```
5. **Reapply only `AddOfferExtractions`**, with every writer still stopped. Do **not** use the
   worker's `migrate` command here: it applies every pending migration, up to the latest schema,
   not just this one. First the EF tools must, connected, see the revert that step 4 made through
   `psql` (`AddOfferExtractions` pending, `InitialOfferStorage` applied). In step 1 they saw it
   applied, so this change proves they reach the database that was checked and dumped:

   ```bash
   EF_VIEW="$(dotnet ef migrations list "${EF_TARGET[@]}" --no-color --prefix-output)"
   grep -Eq '^data: +[0-9]+_InitialOfferStorage$' <<<"$EF_VIEW"
   grep -Eq '^data: +[0-9]+_AddOfferExtractions \(Pending\)$' <<<"$EF_VIEW"
   dotnet ef database update AddOfferExtractions "${EF_TARGET[@]}"
   NEWEST_NOW="$("${PSQL[@]}" --command "$NEWEST")"
   [[ "$NEWEST_NOW" == *_AddOfferExtractions ]]
   ```

   The shell stops unless the EF tools saw the revert and the newest migration ends in
   `_AddOfferExtractions` again afterwards.
6. **Restore only `offer_extractions`** from the standalone dump (its foreign key's target,
   `raw_offers`, still holds every row; it has no identity sequence), then check all four counts:

   ```bash
   pg_restore --data-only --single-transaction --exit-on-error --table=offer_extractions --dbname="$PGDATABASE" "$DUMP"
   RESTORED_COUNTS="$("${PSQL[@]}" --command "$COUNTS")"
   echo "before: $SOURCE_COUNTS  after: $RESTORED_COUNTS"
   test "$RESTORED_COUNTS" = "$SOURCE_COUNTS"
   ```

   The `offer_extractions` count must equal the one from step 3, and the other three must be
   unchanged from step 3. Do not reload `raw_offers`, `offers` or `offer_salary_ranges`: they
   kept their rows. If the restore fails or a count differs, the shell stops: follow "If the shell
   stops" below. Never run this restore again without that check: once it has committed,
   reloading fails on duplicate keys.
7. **Keep every writer stopped until all four counts pass.** Only then start the worker and the
   API again. Delete the standalone dump and its baseline file once the rollback is finished and
   verified.

**If the shell stops.** Keep every writer stopped. Before step 4 nothing was changed: find the
cause, delete the standalone dump and its baseline file, and start again at step 1. At step 4 or
later, never take a new dump and never resume by just repeating the step that stopped: a command
can commit and still fail afterwards (a lost connection after the revert's `COMMIT`, a count query
that fails after the restore committed). Keep the dump and the baseline file, open a new shell,
run the settings block above again, then read where the database is:

```bash
source "$BASELINE"
NEWEST_NOW="$("${PSQL[@]}" --command "$NEWEST")"
TABLE_NOW="$("${PSQL[@]}" --command "$TABLE_ID")"
echo "newest: $NEWEST_NOW  offer_extractions: ${TABLE_NOW:-absent} (dumped: $SOURCE_TABLE_ID)  baseline: $SOURCE_COUNTS"
[[ -n "$TABLE_NOW" ]] && "${PSQL[@]}" --command "$COUNTS"
```

Then continue from the first row that matches, and from nowhere else:

| Newest migration | `offer_extractions` | Where it is | Continue at |
| --- | --- | --- | --- |
| ends in `_InitialOfferStorage` | absent | the revert committed | step 5 |
| ends in `_AddOfferExtractions` | the dumped table (same id), four counts equal the baseline | the revert did not commit; nothing changed | step 4 |
| ends in `_AddOfferExtractions` | a new table (other id), 0 rows, other three counts equal the baseline | reapplied; the restore did not commit | step 6 (the restore) |
| ends in `_AddOfferExtractions` | a new table (other id), four counts equal the baseline | the restore committed | step 7 (run only step 6's last three lines first: the count check, no restore) |
| anything else | | unknown | stop: do not restore, do not start any writer; find the cause first |

A baseline with 0 `offer_extractions` rows matches the third and fourth rows alike; either is safe
then (restoring an empty table loads nothing). Restore `offer_extractions` only when the new table
is empty: rows in it mean the restore committed or a writer ran, and reloading fails on duplicate
keys.

## Post-deploy staging checklist: owner material rollback gates

- [ ] Walk the full revert and shared rollback, then each named revert from `AddOwnerMaterial` through
  `AddOfferEmbeddings`, plus the combined `AddOfferExtractions` path. Trace each prerequisite chain, including
  `AddOwnerMaterial` → `AddPipelineSchedulerLastRun` → `AddPgvectorStorage` before `AddOfferSearchIndexes`.
- [ ] At each path's first `Down`, verify both writers are stopped and the private backup was scratch-restored with
  matching `count(*)` and `max(id)` (or reuse the full dump verified that way). Trace a scratch restore error and a
  mismatch: neither allows a `Down`.
- [ ] At each path's final restart, verify no intervening instruction waives the gate. If any step dropped material,
  trace target restore from that archive, the `coalesce`-based `setval`, and the count and `max(id)` check against the
  pre-revert record. Failure at any one keeps both the worker and the API stopped. Confirm that a called snapshot
  restore returns with both stopped and that the CV rollback never needs an in-app upload before startup.
- [ ] Trace both full-revert restore options. For the whole-database option, confirm the verified full archive
  loads material once and that the target sequence reset and count/`max(id)` comparison still gate startup.
- [ ] Rehearse one private scratch restore on a staging copy and compare `count(*)` and `max(id)` before any revert.
