# Database: offer storage and migrations

How JobRadar's Postgres storage behaves, and why. Column types, lengths, checks, keys and indexes are in
`src/JobRadar.Core/Storage/OfferDbContext.cs`, and what each migration adds is in `src/JobRadar.Core/Storage/Migrations`;
this file doesn't repeat them. Operator procedures are apart, so a normal change doesn't need to read them: every
backup, `Down` and restore is in [runbooks/database-rollback.md](runbooks/database-rollback.md).

| Table | Holds |
| --- | --- |
| `raw_offers` | Each offer as fetched, payload verbatim. Unique on `(source, external_id)`. `not_fully_read_since` (timestamptz, nullable, #271): when a Board offer of a plan with a detail part was stored with its listing content only; null when fully read or for any other source. Once its page is read the row is upgraded in place (payload `content` replaced, other listing fields kept, new `content_hash` and `fetched_at`, marker cleared), so extraction and the criteria check run again on the new hash. `AddRawOfferNotFullyRead` adds only this column; Down drops it and keeps every row. |
| `offers` | The normalized record, one per raw offer, with a nullable `dedup_group_id` and the generated `search_vector`. |
| `offer_salary_ranges` | An offer's salary ranges, in order. |
| `offer_extractions` | The extraction state, one row per extracted raw offer. A raw offer with no row, or a row for another content hash, is extracted (at LLM cost) on the next run. A `Failed` row with reason `answer_empty` or `answer_truncated` for the current hash is extracted again while `empty_answer_retries` (0 for new content, one more per re-extraction of the same hash) is below `Extraction:MaxEmptyAnswerRetries` (default 1, 0 turns it off); no other failure reason is retried. `cost_usd` is null when no cost was reported. A `Failed` row with reason `criteria_failed` and 0 attempts is an offer its source's criteria dropped before extraction, not an extraction failure. |
| `offer_embeddings` | The deduplication embedding, one row per embedded offer. Used only while its `model` is the pinned `Llm:Embeddings:Model` and its `text_hash` matches the offer's current text; otherwise the offer is embedded again (at LLM cost). |
| `offer_scores` | The ranking outcome per offer and profile version. `profile_version` is `owner_profile.version`, or the profile file's SHA-256 when there is no row. `Failed`: no score, reason or gaps. `Rejected` (the screening model): none of those and no failure reason, attempts 1 and the screening cost. `Cut` (the prefilter): the same, but attempts 0 and no cost. |
| `digests` | One row per composed digest, empty ones included, with the profile version whose scores it used. |
| `digest_items` | One row per offer a digest listed, with its publication snapshot and optional `criteria_marks` (jsonb: an array of the marks shown, such as `uncertain: B2B` or `not checked`; `[]` when none; null for items recorded before the marks). The 👍/👎 link tokens carry its `id`. An offer listed in a digest cannot be deleted. |
| `digest_feedback` | The current 👍/👎 vote of a digest item. Personal data: never logged. |
| `cost_approvals` | One row per approval `cost-project` recorded, valid for 30 days, with the application helper's monthly submit allowance (`application_helper_submits_per_month`, null when the projection had no helper step), and the /ask question and source-filter call allowances (`market_questions_per_month`, `source_filter_calls_per_month`, null when their block was off). Nothing private. |
| `application_helper_submits` | One row per counted use of a paid action with a monthly allowance: an `id`, its UTC `submitted_at` (indexed) and its `kind` (`application_helper`, the default, `market_question` for /ask, #300, or `source_filter` for one source-filter model call, #301), nothing else. Nothing private. |
| `owner_profile` | The owner's profile, at most one row. Personal data: never logged. |
| `owner_cv` | The owner's current CV, at most one row: the file and its extracted text. `upload_id` is fresh for every accepted upload, even of identical bytes. Private data: never logged. |
| `owner_material` | The owner's projects and notes, one row per item. Private data: never logged. |
| `material_chunks` | The embedded chunks of the CV and of each project or note, derived from `owner_cv` and `owner_material` (`source_kind`, `source_id`, `ordinal`, unique together). No foreign key; `MaterialIndexer` replaces stale chunks and removes orphans. Private data: never logged. |
| `cv_versions` | One tailored CV version per offer and CV upload. Private data: never logged. |
| `cv_tailoring_attempts` | One row per committed paid tailoring attempt (offer, upload, attempt 1–3, `reserved_at`); the monthly allowance counts these. No foreign key. |
| `offer_sources` | The offer sources the owner manages in the app, with each one's last fetch result (null until the first), optional confirmed `criteria` (jsonb), a `Board` source's `read_plan` (jsonb, canonical `ReadPlan` JSON; null for every other kind) and a pending run-now request (`run_requested_at`, null when none) the saved filter it uses (`filter_id`, nullable, restricting foreign key to `source_filters`) and the run progress (`run_stage`, `run_started_at`, `progress_updated_at`, `pages_scanned`, `pages_total`, `offers_scanned`, `offers_saved`; all nullable, #368). No foreign key to `raw_offers`. |
| `source_filters` | The saved filters (#290): a `name` (not unique, at most 100 characters), the owner's `sentence` and its confirmed `criteria` (jsonb, `SourceCriteria` without any `boardField` key), and created and updated times. A filter a source's `filter_id` points to can't be deleted. |
| `offer_criteria_checks` | The last criteria check of a raw offer from a source with criteria, keyed by `raw_offer_id` (foreign key to `raw_offers`, restrict): the content hash it was judged on, `outcome` (`Checked`, `Dropped` or `NotChecked`), `verdicts` (jsonb: criterion id, meets/fails/unclear, probability), a fixed reason code, cost and `checked_at`. |
| `pipeline_scheduler` | One row: `paused` (set by `scheduler pause` / `resume`; due runs are then skipped) and `last_run_started_at`, set when a due scheduled run starts, even one then skipped while paused. Manual `run-pipeline` runs never change it. A missing row means not paused. |
| `profile_embeddings` | The profile embedding for the vector prefilter, one row per profile version and model. No foreign key: the version may be a profile file's hash. |
| `app_settings` | One row (`id` = 1): `language`, `pl` or `en`, set by the header's language switch when the owner is signed in. A missing row means Polish. Not private and not behind the private-data guard, so it works in production. |

## Search indexes: `offer_embeddings.embedding` and `offers.search_vector`

Two derived columns make the archive searchable for the hybrid retriever; the database keeps both current:

- `offer_embeddings.embedding` is `vector(1536)`, the dimension of the pinned `openai/text-embedding-3-small`
  (`OfferEmbedding.SearchDimensions`), with an HNSW cosine index. A trigger copies `vector` into it when that has
  exactly 1536 elements and sets NULL otherwise, so deduplication works with any vector length.
- `offers.search_vector` is a stored generated `tsvector` over the title (weight A), company (B) and skills (C), with
  a GIN index. It uses the `simple` configuration (no stemming) because offers mix Polish and English. The skill
  arrays are joined through the IMMUTABLE helper `offer_search_skills_text`, because a generated column may call only
  immutable functions and `array_to_string` isn't one. The offer description is not indexed.

The `real[]` `offer_embeddings.vector` stays the source of truth: `DeduplicationJob` writes it and compares vectors in
memory. Dropping it is a contracting change that needs its own plan across two deploys. `embedding` is not mapped in
EF, and `Offer.SearchVector` is read-only: EF reads it back after every save and never writes it.

`VectorQueries.NearestOfferIdsAsync` returns the ids of the offers nearest to a query vector by cosine distance (ties by
ascending offer id), optionally among given candidates. It is raw SQL, because `embedding` is not mapped. The query
vector must have exactly 1536 elements; rows with a NULL `embedding` or of another model are never returned.

`profile_embeddings.embedding` pins no dimension, because the embedding model is configuration. The ranking prefilter
writes one row per profile version and model, and reuses it while the text hash matches.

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

### Application helper submits: `application_helper_submits` and `cost_approvals.application_helper_submits_per_month`

`cost-project` stores the approved monthly helper allowance on the approval; rows recorded before
`AddApplicationHelperSubmits` keep null. A POST of `/offers/{id}/application`, once the guard, schema and offer checks
pass, takes in one transaction under a `pg_advisory_xact_lock` the allowance of the newest unexpired approval of its
environment with a non-null allowance (`CostApprovals.FindApplicationHelperAllowanceAsync`, the hash is not matched)
and counts the `application_helper` rows whose `submitted_at` is later than now minus 31 days. Below the allowance it inserts one row and
commits before the model call, so a failed call still counts; otherwise it inserts nothing and calls no model. Rows are
never updated or deleted by the app; older rows just stop counting. Down of `AddApplicationHelperSubmits` drops only the
table and the column.

The check lives in `UsageAllowance.TryTakeAsync` and counts only the rows of its own `kind`: the helper counts and
writes `application_helper`, /ask counts and writes `market_question` against `market_questions_per_month`
(`CostApprovals.FindMarketQuestionAllowanceAsync`). /ask runs it after its own blank and length checks and before the
first model or embedding call. /sources Check filter, /filters CheckSentence and each /filters ConfirmSentence
board-fields call count and write `source_filter` against `source_filter_calls_per_month`
(`CostApprovals.FindSourceFilterAllowanceAsync`, #301), one use per model call they would send. `AddUsageKind` adds the non-null `kind` column with default `application_helper`, so
earlier rows stay helper uses; its Down drops only the column.

### Market and source-filter allowances: `cost_approvals.market_questions_per_month` and `source_filter_calls_per_month`

`cost-project` stores the approved monthly /ask question and source-filter call allowances on the approval, each null
while its volume is unset; rows recorded before `AddMarketAndSourceFilterAllowances` keep null.
`CostApprovals.FindMarketQuestionAllowanceAsync` and `FindSourceFilterAllowanceAsync` return the allowance of the
newest unexpired approval of the environment that has one (by `created_at`, then `id`; the hash is not matched). Down
of `AddMarketAndSourceFilterAllowances` drops only the two columns.

## The owner's profile: `owner_profile`

The `/profile` page (docs/PROFILE.md) writes the one row; the worker reads it once per run as the run's profile
snapshot. `version` is the lowercase SHA-256 hex of the UTF-8 canonical JSON
`{"preferences":<text>,"hardFilters":<hard_filters>}` (no whitespace, preferences after CRLF→LF): saving the same
text keeps the version (only `updated_at` changes), any other text gives a new one, and the next run then scores
every passing offer again at LLM cost. Old-version `offer_scores` rows stay.

The row is private, is read and written only through an open private-data guard, and can't be recreated from anything
else: any rollback past `AddOwnerProfile` needs its backup first (the rollback runbook).

## The owner's CV: `owner_cv`

`POST /profile/cv` (docs/PROFILE.md) replaces the one row, only after the new file's text was read; a refused upload
leaves every column as it was. The row is private and is read and written only through an open private-data guard.
Nothing else holds the file: reverting `AddOwnerCv` needs its backup first (the rollback runbook).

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
  `result_text`, `evidence` and `next_attempt_at` null.
- `Failed` (retry scheduled, `AddCvVersionRetrySchedule`): as final, but `source_text` kept and `next_attempt_at` set
  to the earliest retry time. Readers that only show `status` treat both alike.

The worker's `CvTailoringHostedService` polls this table on its own (not on the digest schedule). For each
`Generating` or retry-due row, while the guard is open and the tailoring cost approval holds, it takes a per-version
session advisory lock and commits `attempts + 1` before it reads `source_text` or sends. That reservation, under
`pg_advisory_xact_lock`, counts the `cv_tailoring_attempts` rows with `reserved_at` in the last 31 days (by when each
attempt was reserved, not by `queued_at`), which must stay below the approved `TailoringAttemptsPerMonth`; then it
increments `attempts` and inserts the attempt's row with the reservation time, all in one transaction. A version
queued long ago therefore still counts when it is tried. The table has no foreign key, so deleting an offer keeps its
spent attempts. `AddCvTailoringAttempts` backfilled one row per attempt committed before it, dated at the migration
time because `cv_versions` stores no attempt time: those attempts count for 31 days after the deploy, so tailoring may
stop until they leave the window. A
transient failure (no HTTP status, 408, 429, 5xx) schedules the next attempt 1 minute after the first and 5 minutes
after the second; at most 3 attempts. A `Generating` row with `attempts > 0` that nobody holds the lock for was
interrupted: it is recorded `Failed` (`attempt_interrupted`) without replaying the call, with the remaining wait
below the cap. Outcome updates are conditioned on `attempts`, so a stale worker can't overwrite a newer attempt.

## The owner's material: `owner_material`

The `/material` page adds, edits and deletes the owner's projects and notes through `OwnerMaterialStore`, only
through an open private-data guard. Nothing else holds this text: any rollback past `AddOwnerMaterial` needs a backup
proven to restore first (the rollback runbook).

## Chunks of the CV and material: `material_chunks`

`MaterialIndexer.IndexAsync` (run on demand, through an open private-data guard) cuts the CV's extracted text and
each item's body with `SourceChunker` (paragraph-aware, at most 800 characters) and embeds them with the pinned
`Llm:Embeddings:Model`, marked as profile data (`provider.zdr=true`, `data_collection=deny`). A source is embedded
again only when its chunk hashes or the model differ from the stored rows; then all its rows are replaced. Rows of a
deleted item, or of a CV that is gone or blank, are removed. Everything is derived: a rollback past
`AddMaterialChunks` loses nothing the next run can't rebuild (at embedding cost).

## Managed offer sources: `offer_sources`

`OfferSourceStore` (`src/JobRadar.Core/Storage/OfferSourceStore.cs`) adds, edits, removes and lists managed sources
and records each fetch result. The display name is never the archive key: offers from a managed source are stored in
`raw_offers` under its generated `archive_key`.

- **Rename or enable/disable** keeps the archive key and the last fetch result.
- **Replacing the kind, URL, filter or criteria** keeps the row's `id` but gives it a fresh archive key and resets the
  four fetch-status columns and the seven run-progress columns to null, in the same update. Criteria are compared as JSON values (whitespace and key order
  don't count). The edit overload without criteria keeps the stored criteria.
- A **`Board` source** (a job board added by its address, #263) needs a valid `ReadPlan` in `read_plan`, stored in its
  canonical JSON form; every other kind has none. Saving a Board without a valid plan, or a plan on another kind, throws
  an `ArgumentException` naming `readPlan` and changes nothing. A plan whose canonical JSON changed is a replace (fresh
  key, status reset); the same plan with its keys in another order changes nothing. The edits without a plan keep the
  stored one. The scheduled run reads a Board through `GenericBoardOfferSourceFactory` from the saved plan, with no
  model call. `AddBoardReadPlan` adds only the nullable column; Down drops it.
- **Removing** deletes only the `offer_sources` row. Adding the same settings again gets a fresh archive key.
- Archived offers are **never deleted or rekeyed**: offers under an old key stay in `raw_offers` (and `offers`) as
  they were.
- A new key is checked against every `offer_sources.archive_key` and every distinct `raw_offers.source` and drawn
  again on a collision. Configured sources (`Ingestion:Sources`) may not use a name starting with `src-` (any case),
  and the rehearsal batch uses `rehearsal`, so configured, rehearsal and managed archives stay disjoint.
- A fetch result is recorded against the archive key that was fetched: the `UPDATE` matches the row's current
  `archive_key`, so a result for a replaced or removed source's old key changes nothing.
- A **run request** is set by `RequestRunAsync(id)` (`run_requested_at` = now, UTC; false for an unknown id), listed by
  `ListRunRequestsAsync()` (oldest request first) and cleared by `ClearRunRequestAsync(id, archiveKey)`, one `UPDATE`
  matching both the id and the current archive key. A replace keeps the request, so clearing it with the old key
  changes nothing and the request runs the new settings.
- **Run progress** (#368): `StartRunAsync(archiveKey, at)` sets `run_stage` to `ingestion`, zeroes pages, offers
  scanned and offers saved, nulls `pages_total` and sets both times. `ReportProgressAsync(archiveKey, stage, pages,
  pagesTotal, offers, at)` changes only a row whose `run_stage` is not null. `RecordFetchResultAsync` also writes
  `offers_saved` (from `OfferSourceFetchResult.OffersSaved`) and clears `run_stage`, or with a `nextStage` moves a
  running row to it; it keeps the scan counters. `EndRunAsync(archiveKey)` clears only `run_stage`;
  `ResetRunAsync(id)` clears `run_stage` and `run_requested_at`. Every write but the reset matches the current archive
  key, and returns false when no row changed. Times must be UTC. `AddSourceRunProgress` adds only these columns; Down
  drops them.

The owner can recreate source settings in the app after a rollback.

### Saved filters: `source_filters` and `offer_sources.filter_id`

`SourceFilterStore` (`src/JobRadar.Core/Storage/SourceFilterStore.cs`) adds, renames, lists (each filter with the
sources that use it, by id) and removes saved filters. Removal refuses while a source's `filter_id` points to the filter
and returns those sources; the foreign key (`ON DELETE RESTRICT`) refuses it in SQL too. A saved filter's criteria carry
no board fields; `SourceFilter` refuses criteria that aren't valid `SourceCriteria` JSON or that have one.

- A source keeps its **own `filter` and `criteria` copy**, board fields included: the adapters read that copy, not the
  saved filter. Source edits don't keep `filter_id` in step with the copy yet (M1-T4 and M1-T5 do that).
- `AddSourceFilters` turned every board source (`JustJoinIt`, `NoFluffJobs`) with a `filter` and `criteria` into a
  saved filter: its criteria with each criterion's `boardField` key removed (order kept), grouped on the exact sentence
  and the stripped criteria as jsonb, so the same filter on two boards became one. Groups were named `Filter 1`,
  `Filter 2`, … by their lowest source id. RSS sources and board sources without a filter or criteria keep a null
  `filter_id`. Down drops only `filter_id` and `source_filters`; the sources' own copies are untouched.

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
[Langfuse score contract replay](runbooks/langfuse-score-replay.md) confirms both on Cloud with a
synthetic score; the integration tests match each score to the exported server span of its own POST.

The send is skipped when no Langfuse keys are set or
while the private-data guard is closed, and a Langfuse failure never fails the vote (the database is
the source of truth); each failed attempt logs one Warning carrying only the status or exception
type. Each click adds about **2 Langfuse units** (the score plus the client span of its POST) to the
rating trace that is already exported. At the default digest size (up to 10 offers a day), rating
every item once a day is about 300 clicks a month, about **600 units** — far below the 50,000-unit
Hobby limit (D7).

The API is the writer of `digest_feedback`, so a rollback counts it as a writer that stays stopped until the ratings are
restored.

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
