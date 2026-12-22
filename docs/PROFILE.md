# Profile: format, location and what is logged

The owner's profile lives in Postgres: the one `owner_profile` row (docs/DATABASE.md), edited on the api's
`/profile` page. The legacy `profile.md` (a CV summary, must-haves, deal-breakers and preferences) is the fallback a
run uses only when there is no row. The real file is private and never enters this repository.
`profile.example.md` at the repository root is a made-up example in the format below; copy it to
`private/profile.md` (git-ignored) to start.

## The profile in the app: `/profile`

`/profile` (owner only, M1-T3's sign-in) has one box, **What I'm looking for**, with a note that its text goes to the
ranking model and filters out no offer, and below it a separate **Hard filters** section (next part). The CV comes in a
later step.

- Every GET and POST checks, in order: sign-in, the private-data guard, schema readiness, and only then the database.
  A closed guard shows the locked page with no stored text or filter (GET 503, preferences POST 403, hard-filters POST
  503) and never queries `owner_profile`; a schema without `AddOwnerProfile` answers 503, like `/health`.
- A save needs the page's antiforgery token. The text is stored with CRLF→LF and must be 1–8,000 characters
  (.NET string length after that) and not blank or whitespace only. A rejected save re-renders the form with 200 and
  its message, changes nothing, and logs one Information event `profile save rejected: {Reason}, length {Length}`
  (`too_long` or `blank`, never the text).
- The version is the lowercase SHA-256 hex of the UTF-8 canonical JSON `{"preferences":…,"hardFilters":…}` (the
  stored hard filters, `[]` when none). Saving the same text keeps it; any change gives a new version, and the next run
  scores every passing offer again.

### Hard filters

The section says **"Matching offers are dropped before ranking."**: a matching offer is never sent to the ranking
model and never reaches the digest. Free-text preferences are not a hard filter and drop no offer on
their own; with the optional vector prefilter enabled (`Ranking:PrefilterTopN`, default off) they shape
the profile embedding that decides which offers reach scoring. The form posts to
`/profile?handler=HardFilters` (antiforgery on) and has nine inputs:

| Input | Rule (`src/JobRadar.Core/Profile/HardFilters.cs`, with `ProfileParser`'s deal-breaker rules) |
| --- | --- |
| Company, Seniority, Contract type, Location, Skill | Values separated by commas, each trimmed, order kept; free text. Blank: no rule. An empty value between commas is refused. |
| Work mode | The same list syntax; each value is `remote`, `hybrid`, `office`, `on-site` or `onsite` (any case). |
| Salary floor: Amount, Currency, Per | All three blank: no floor. Partly filled is refused. Otherwise the amount is an invariant decimal ≥ 0 (`180.50`, not `1,5`), the currency 3 ASCII letters (stored upper case) and the period `hour`, `day`, `month` or `year`. |

- A refused save answers 422, changes nothing (filters and version stay), shows a fixed message next to each failing
  field and re-renders that field empty: the submitted value is never shown again. It logs one Information event
  `hard filters save rejected: fields {Fields}` with field names only.
- A valid save stores the filters in `owner_profile.hard_filters` (no migration: the column is M1-T5's) through
  `OwnerProfileStore.SaveHardFiltersAsync`, which checks the guard against the database it uses before any SQL. A
  change gives a new profile version; the event `hard filters saved: {RuleCount} rules, version {ProfileVersion}`
  carries no value. Save the preferences first: without a row the save answers 409.
- Stored JSON: one object per non-empty kind, in the order company, seniority, contract-type, work-mode, location,
  skill, salary-below — `{"kind":"work-mode","values":["on-site"]}`, `{"kind":"salary-below","amount":180.50,"period":"hour","currency":"PLN"}`.
- The snapshot maps them to `DealBreaker`s in that same order (one per non-empty kind), so `HardFilter` (below)
  applies them unchanged.

### The run report: hard-filter rejections

`PipelineRunSummary.HardFilterRejections` (count and offer ids, ascending) lists the canonical offers `HardFilter`
rejected in a run's **completed** Ranking stage (`RankingRunSummary.RejectedOfferIds`). Skipped (already scored) and
ineligible offers are not listed. It is empty when Ranking was skipped (closed guard, no profile), did not run, or
failed, even if it had filtered offers before failing. It is content-free: ids only, never offer or filter text.

## The run's profile snapshot

Each open-guard pipeline run takes **one** `ProfileSnapshot` (`src/JobRadar.Core/Profile/ProfileSnapshot.cs`) at its
start, before ingestion, and its Ranking stage passes the same instance to `RankingJob` and `DigestComposer`, so every
score and the digest of a run carry one profile version, even when the owner saves during the run. A failure to take
it fails that run's Ranking stage; a guard closed at the start skips the private stages as a guard closed after
deduplication does.

1. **The `owner_profile` row**, when there is one: version `owner_profile.version`; the ranking request carries the
   saved text between `PreferencesStart` and `PreferencesEnd`, the CV-summary and must-have sections are empty, and
   the deal-breakers are the stored hard filters (legacy `profile.md` deal-breakers are not merged in).
   `profile.md` is never opened.
2. **Else `profile.md`** (the lazy fallback below): version the SHA-256 of the file's bytes.
3. **Else no profile**: ranking, digest and delivery are `Skipped` with the reason `no profile`, logged at Information;
   the run succeeds and writes no score or digest (docs/INGESTION.md).

A configured file that is missing, unreadable or malformed (and no row) fails that run's Ranking stage with
`ProfileLoadException`; the worker keeps running, and saving a row fixes the next run.

### Ranking input mode, the CV cap and the cost-approval gate

With the `owner_profile` row, the snapshot also resolves, once at the start of the run. The row, the approval and the
CV are read in one repeatable-read transaction (`RunStartInputsReader`) with one startup cutoff. The transaction first
takes a `SHARE` lock on `owner_profile`, `cost_approvals` and `owner_cv`, so writes to them wait until the reads end
(milliseconds; a CV upload, profile save or `cost-project` started then simply commits after). Then it samples the
run-start instant (`TimeProvider` now) and fixes the database snapshot all three reads see: no commit can land between
the lock, the instant and the snapshot. An approval valid at that instant holds for the whole run, even if it expires
while the snapshot is fixed. A row, approval or CV committed after the cutoff, whatever its `created_at`, is invisible
to the run and applies from the next run. The settings the approval is checked against are copied once at the same cutoff, after the
lock is held and right before the start instant, so a configuration reload before the cutoff is judged as the run's
settings and one after it applies from the next run:

- **The cost approval**: `CostApprovals.FindValidAsync` for the current settings and environment (docs/DATABASE.md,
  `cost_approvals`), recorded at or before the run-start instant and unexpired at it. A preset model (`@…`), a setting
  changed since approving, an expired approval or one recorded after the run started gives none. The
  settings checked are the ones the LLM clients actually send with (`EffectiveLlmSettings`: the `LlmOptions` the
  process bound when it built them, and the bound `MaxAttempts`): when a configuration reload changes the live
  settings but not the clients', the two hash differently and there is no approval (fallback).
- **CV-backed** (`RankingInputMode.CvBacked`) when there is a valid approval **and** an uploaded CV (`owner_cv`): the
  CV's extracted text, capped at `Ranking:MaxCvTokens` UTF-8 bytes (default 4000, at least 1; cut at the last whole
  character, never padded; a CV at or under the cap is sent unchanged), goes between `CvSummaryStart` and
  `CvSummaryEnd` of every ranking request. The score version is the lowercase SHA-256 hex of the UTF-8 JSON
  `{"profileVersion":<owner_profile.version>,"inputMode":"cv-backed","cv":<SHA-256 hex of the capped CV>}`.
- **Fallback** (`RankingInputMode.Fallback`) otherwise: no CV text is read or sent, the CV-summary section is empty,
  and the version is `owner_profile.version` as before, so fallback scores stay valid. The `profile.md` fallback
  never uses the uploaded CV.

The approval is not checked again during the run: an approval recorded, an expiry or a CV replacement after the run
started (even while the snapshot's own first reads are in flight, or during ingestion, extraction, deduplication or ranking) takes effect from the next run, and every score and the digest of a run carry its starting version. A restored approval gives back the same
CV-backed version (same profile and CV), so offers already scored under it are not sent again. The capped CV is added
to the redaction when the snapshot is taken. `PipelineRunSummary.RankingInputMode` reports the mode of a run whose
Ranking stage completed (null otherwise).

Keep `Ranking:MaxCvTokens` well under `Llm:Limits:Ranking:MaxInputTokens`: a CV-backed request over the ranking
limit is stored Failed (`input_too_large`) under the CV-backed version and skipped while its content is unchanged.

### Pre-score candidates

Ranking and the digest share one candidate set (`src/JobRadar.Core/Ranking/PreScoreCandidates.cs`): canonical offers
whose dedup group has no member in a published digest (a committed `digests` row) and whose raw offer has a Succeeded
extraction for its current content hash, with no date cutoff. A repost joining a shown group is neither scored nor
listed again; offers scored in a run whose digest was never published stay candidates. Ranking then checks score
freshness and the hard filters; the digest selects Succeeded current scores and the top `Digest:MaxOffers`.

**Redaction is run-fed:** nothing opens `profile.md` to build the telemetry redaction. When the snapshot reads the row
or the file, it adds that text to the shared redaction before ranking emits any span or log, so from then on that
text is exported only as a `[REDACTED profile ...]` marker. The matching rules are unchanged.

## Code

| Where | What |
| --- | --- |
| `src/JobRadar.Core/Profile/ProfileParser.cs` | Parses the text into `Profile` / `DealBreaker` |
| `src/JobRadar.Core/Profile/ProfileOptions.cs` | Resolves `Profile:Path` |
| `src/JobRadar.Core/PrivateData/PrivateDataGuard.cs` | The fail-closed private-data guard every private read and write checks |
| `src/JobRadar.Core/Profile/ProfileFile.cs` | Reads the file lazily, at most once per process, through an open guard (text and SHA-256), and fills the redaction; every open goes through `IProfileFileReader` |
| `src/JobRadar.Core/Profile/ProfileSnapshot.cs` | The per-run snapshot and its source: the `owner_profile` row, then the file, then "no profile"; the input mode, capped CV and score version under the cost approval |
| `src/JobRadar.Core/Ranking/PreScoreCandidates.cs` | The pre-score candidates ranking and the digest share |
| `src/JobRadar.Core/Ranking/CvCap.cs` | The UTF-8 byte cap of the CV (`Ranking:MaxCvTokens`) |
| `src/JobRadar.Core/Profile/OwnerProfileStore.cs` | Reads and saves the `owner_profile` row, and its hard filters through the guard |
| `src/JobRadar.Core/Profile/HardFilters.cs` | The hard filters: per-field validation, stored JSON and the mapping to `DealBreaker`s |
| `src/JobRadar.Core/Storage/OwnerProfile.cs` | The row: validation (8,000 characters, not blank) and the canonical version |
| `src/JobRadar.Api/Pages/Profile.cshtml(.cs)` | The `/profile` page |
| `src/JobRadar.Api/Pages/Cv.cshtml(.cs)` | The `/cv` page: the current CV's name, type, size and date (guard closed: 503, no metadata) |
| `src/JobRadar.Api/Cv/CvUploadEndpoint.cs` | `POST /profile/cv`: the guarded CV upload (see "The CV: `/cv`" below) |
| `src/JobRadar.Api/Cv/CvDownloadEndpoint.cs` | `GET /cv/offers/{offerId}/versions/{uploadId}/download`: a Ready CV version as a PDF (see "Downloading a tailored CV" below) |
| `src/JobRadar.Core/Cv/OwnerCvStore.cs` | Reads and replaces the `owner_cv` row, through the guard |
| `src/JobRadar.Core/Cv/CvTextExtractor.cs` | Reads the text of a PDF or DOCX in memory |
| `src/JobRadar.Core/Profile/ProfileServices.cs` | `IProfileProvider`: the first load (`profile.load` span and log) |
| `src/JobRadar.Core/Profile/ProfileServiceCollectionExtensions.cs` | `AddJobRadarProfile` |

## The CV: `/cv`

`/cv` (owner only) shows the current CV's name, type, size and upload date, and a form whose script posts a new file
to `POST /profile/cv` with the antiforgery token in the `RequestVerificationToken` header. Before reading any of the
body, the endpoint answers 401 when signed out (no redirect), 503 when the private-data guard is closed, 400 without a
valid header token (a form-field token is not accepted), 429 while another upload runs, and 413 when the declared
length is over the limit. The file (PDF or DOCX, at most 5 MB, its bytes matching its extension) streams into memory
with no temp file, its text is read in the API process within 10 s, and only then does it replace the `owner_cv` row.
A refusal answers 422 with a fixed code (`unsupported_type`, `malformed`, `no_text`, `timeout`) and keeps the current
CV. Logs and spans carry only the outcome code, the type and the size, never the file name or text. For the MVP a
parse that runs past 10 s is not cancelled; it finishes in the background.

### Downloading a tailored CV

On the digest pages each **Ready** row of an offer's CV history links to
`GET /cv/offers/{offerId}/versions/{uploadId}/download` (owner only), built from that row's offer and upload, so the
link stays the same after a new CV upload or a 👎. The endpoint answers 401 when signed out (no redirect), sends a
non-owner to `/denied`, and answers 503 while the private-data guard is closed, all before any query. Otherwise it
reads only the saved approved text (`result_text`) of that exact version in Ready status and renders it as a PDF in
the API process, returned as an attachment named `tailored-cv.pdf` with `Cache-Control: no-store`; nothing is stored
or sent anywhere else. A Generating, Failed, missing or mismatched version, or a Ready one without usable text, is
404. Logs carry only the outcome code. The locked digest shows no download links.

## Format

The file has four level-2 headings (`## `), each exactly once, in any order. Headings are matched
case-insensitively:

| Heading | Content |
| --- | --- |
| `## CV summary` | Free text. Trimmed; must not be blank. |
| `## Must-haves` | Bullets only. May be empty. |
| `## Deal-breakers` | Bullets in the deal-breaker syntax below. May be empty. |
| `## Preferences` | Bullets only. May be empty. |

- Lines before the first `## ` heading (a title, notes) are ignored.
- Any other level-2 heading, including an empty `##`, is an error (`unknown section heading`).
- A bullet is a line starting with `- ` or `* `; both markers work in every section. Blank lines
  are allowed. Any other line in a bullet section is an error. Bullet text is trimmed.
- LF and CRLF line endings both work.

### Deal-breakers

Each bullet is `<key>: <value>[, <value>...]`. The key is lower case and one of:

| Key | Meaning |
| --- | --- |
| `company` | Reject offers from these companies |
| `seniority` | Reject offers at these seniority levels |
| `contract-type` | Reject offers whose every known contract type is excluded |
| `work-mode` | Reject offers with these work modes |
| `location` | Reject offers whose every known location is excluded |
| `skill` | Reject offers requiring these skills |
| `salary-below` | Reject offers paying below a floor (see below) |

Values are separated by commas, trimmed, kept in order, and none may be empty
(`work-mode: on-site, hybrid`). See "Applying deal-breakers" below for how they are matched.

`salary-below` takes exactly `<amount> <CCY>/<period>`, e.g. `salary-below: 180.50 PLN/hour`:

- `amount`: an invariant decimal (`.` as separator, no thousands separator), at least 0;
- `CCY`: exactly 3 ASCII letters, stored upper case (`pln` becomes `PLN`). Like the offer
  storage, it is not checked against the ISO 4217 list;
- `period`: `hour`, `day`, `month` or `year` (lower case).

### Applying deal-breakers

`HardFilter.Evaluate` (`src/JobRadar.Core/Ranking/HardFilter.cs`) checks one normalized offer
against `Profile.DealBreakers` before any LLM scoring. It returns `Passed` and every rule that
rejected the offer as its kind and 0-based index in the deal-breaker list, in profile order. It
is a pure function: no I/O, logging or spans, and the result holds no profile text.

- **Matching:** values match by equality after normalization (case, diacritics and extra
  whitespace are ignored: `Kraków` = `krakow`). There is no substring matching: `Java` does not
  match `JavaScript`.
- **`company`, `seniority`, `work-mode`:** reject when the offer's value is one of the listed
  values. For `work-mode`, `on-site` and `onsite` also match the extracted value `office`.
- **`skill`:** rejects when any required skill is listed. Nice-to-have skills never reject.
- **`contract-type` and `location`:** all bullets of the same key form one excluded set. The offer
  is rejected only when **every** one of its values of that kind is excluded; then every bullet
  that matched one of them is recorded. An offer with one acceptable option (`UoP` and `B2B`
  against `contract-type: UoP`) passes.
- **Contract types** of an offer are its contract types plus the contract type of each salary
  range.
- Several bullets of another key each reject on their own match and are each recorded.
- **Missing data passes:** a missing company, seniority or work mode, no contract types, no
  locations or no required skills never reject.

**Missing salary rule (`salary-below`):** only salary ranges in the floor's currency
(case-insensitive) and period are compared; there is no currency or period conversion. A range's
upper amount is its max, or its min when the max is unknown. The offer is rejected only when at
least one comparable range exists and every comparable upper amount is below the floor (an amount
equal to the floor passes). An offer with no salary ranges, or only ranges in another currency or
period, passes. The floor applies to ranges of every contract type.

**Profile filters and source criteria together:** the profile's hard filters apply to every
offer, from any source. A managed source with confirmed criteria adds its own check,
`SourceCriteriaDecision` (`src/JobRadar.Core/Ranking/SourceCriteriaDecision.cs`), which applies only
to offers archived under that source; for a canonical offer only its own raw offer's source counts,
never the sources of its duplicates. Configured sources, RSS sources and sources without criteria add
nothing. An offer is ranked only when both pass; a rejection by either is counted the same way (not
scored, not listed, in `RejectedOfferIds`).

- **Source salary floor:** ranges are compared after converting the period in code (1 day = 8
  hours, 1 month = 160 hours, 1 year = 12 months), so 12,000 PLN/month is 75 PLN/hour. Currencies
  are not converted: a range in another currency is not comparable. As above, the offer is rejected
  only when at least one comparable range exists and every comparable upper amount is below the
  floor; no salary, or no comparable range, keeps the offer (it shows `Salary not given` when it has
  no ranges).
- **Marks in the digest:** a non-salary criterion the check answered `unclear` or `fails` (a
  high-probability `fails` is never extracted) shows `uncertain: <criterion>`, in criteria order. An
  offer whose check is `NotChecked`, or that has no check, shows `not checked`.

## Where the file is: `Profile:Path`

| `Profile:Path` (env `Profile__Path`) | Environment | Result |
| --- | --- | --- |
| fully qualified path (`/srv/profile.md`, `C:\profile\profile.md`) | any | used as is |
| any other path (relative, or on Windows drive-relative on the content root's drive such as `C:profile.md`) | any | resolved against the content root, never the working directory |
| on Windows, drive-relative on another drive (`Q:profile.md`), root-relative (`\profile.md`, `/profile.md`), or a same-drive prefix followed by another drive (`C:Q:profile.md`) | any | fails as `file could not be read`, reported (message and `profile.path`) exactly as configured; no file is read |
| blank | Development | `<content root>/private/profile.md`; if that file is missing, **not configured** |
| blank | anything else | **not configured** |

A setting that is only whitespace counts as blank; any other value is used exactly as written,
leading or trailing spaces included. A path that can't be resolved (for example, one holding a NUL)
fails as `file could not be read`.

Not configured: the first open use of the profile (`IProfileProvider.GetProfile`) logs `Profile is not
configured` once at Information and throws `ProfileLoadException` saying `Profile:Path is not set`.
The run's snapshot source treats that as "no profile" when there is no `owner_profile` row: the private
stages are skipped and the run succeeds.

Where the file lives on the VPS and how it is backed up is decided before the first deploy
(product plan, open question 5); only the configured path changes.

## The private-data guard

The profile, the score reasons and gaps built from it, digests and 👍/👎 ratings are private data.
`PrivateDataGuard` decides, every time it is asked, whether they may be read or written. It opens only
on positive evidence:

| Mode | When |
| --- | --- |
| Staging | The process variable `RAILWAY_ENVIRONMENT_NAME` is `staging` (case-insensitive), `PrivateData:Enabled` (env `PrivateData__Enabled`) is `true` (case-insensitive; `1`, `yes`, blank or anything else is not), and the host environment is not Development. |
| LocalDevelopment | The host environment is Development, there is no `RAILWAY_*` variable in the process or in configuration, and every host of `ConnectionStrings:JobRadar` is `localhost`, `127.0.0.1`, `::1` or `postgres` (the docker-compose service). |

Everything else keeps it closed, with a fixed reason code: `MissingMarkers` (no Railway variable
outside Development), `ConflictingSignals` (Development with a Railway variable or a database host that
is not local, missing or unparsable; or a `RAILWAY_*` key in configuration that the process environment
doesn't hold with the same value: markers come only from the process), `StagingNotEnabled`,
`Production` (Railway production never opens it, whatever the flag says) and
`UnknownRailwayEnvironment` (another, blank or missing environment name). Process variables whose
names differ only in case (a case-sensitive environment allows them) and whose values differ are also
`ConflictingSignals`, whichever one is read first. Evaluating it never throws.
On Railway, only staging sets the flag (docs/RAILWAY.md, "Private data").

The guard caches nothing: a change to configuration or the environment takes effect on the next
run, call or request. Who checks it:

- the daily pipeline, after deduplication: while it is closed, Ranking, Digest and Delivery are
  `Skipped` and the run is not a failure (docs/INGESTION.md);
- `RankingJob`, `DigestComposer` and `FileDigestSender`, before any profile, database or file access:
  called directly while it is closed, they throw `PrivateDataLockedException`, which carries only the
  reason code;
- every database context that ranking and composition resolve, before its first
  command: in LocalDevelopment the connection string that context actually holds must also point at a
  local host, so a configuration reload between the guard's check and the write can't send private rows
  to another database (`PrivateDataLockedException` with `ConflictingSignals`; the API answers 503);
- `IProfileProvider.GetProfile` and `ProfileFile` on every access, even once the file was read: while
  the guard is closed they throw `PrivateDataLockedException`. `GetProfile` checks again just before it
  returns, so a caller that waited for another caller's first load, or whose own load ran while the
  guard closed, gets the lock and not the profile;
- the ranking job before every model request that carries the profile, retries included: once the
  guard closes mid-run no further request is sent and the run ends with `PrivateDataLockedException`;
- not ratings: `/digest/feedback` and `POST /digests/items/{id}/rating` work while the guard is closed, and the
  digest pages read each item's vote in both states (#67, docs/DATABASE.md);
- the API's digest pages (`/digests/latest`, `/digests`, `/digests/{id}`, owner only), through `IDigestReader`, on
  every request. Open (and, in LocalDevelopment, bound to the context's database), detail and latest show each item's
  snapshot with its reason and gaps. Closed, the reader uses a locked projection whose query names neither
  `digest_items.reason` nor `digest_items.gaps`: the pages show title, company, URL and salary as published, a banner
  ("Reasons and gaps are hidden here.") and, per item, "Reason and gaps hidden while private data is locked." The
  archive (`/digests`) shows only each digest's date and offer count in either state. The pages never read
  `offer_scores`; a pre-snapshot item shows "not recorded" for reason and gaps in both states (docs/DATABASE.md).

## Loading: lazy, inside an open run

Nothing reads `profile.md` at startup: a worker with a closed guard never reads it, and a missing or
malformed file never stops the worker from starting. A run with an `owner_profile` row never reads it.
The first open run that has no row (its Ranking stage) reads it once; the text and hash stay cached for the process, so after an edit restart
the worker. The read runs inside the `profile.load` span. That first read fills the telemetry redaction with the file's raw text (a malformed file's
too) before anything is parsed, logged or traced, so every later span and log is redacted. Once
filled, the redaction stays on for the life of the process, even if the guard closes later.

## Run-time failures

When a configured profile file can't be loaded and there is no `owner_profile` row, the open run's Ranking stage fails with `ProfileLoadException`
(Digest and Delivery don't run) and later uses get the same cached error. The worker keeps running.
`ProfileLoadException` names `Profile:Path`, the resolved path and a fixed reason:

| Case | Reason |
| --- | --- |
| The file does not exist | `file not found` |
| The path can't be read (for example, it is a directory) | `file could not be read` |
| The file is larger than 256 KiB (`ProfileFile.MaxBytes`, 262144 bytes counting any BOM; a file of exactly that size loads) | `file could not be read` |
| The file breaks the format | `file is malformed`, with the section label (or `unknown section heading`), the 1-based line number when exactly one line is at fault, and a fixed reason |

The message never quotes the file. The `profile.load` span ends with status Error and the fixed
reason as its description.

## What is logged and traced

Only the path, whether the file is present, and the lowercase SHA-256 hex of the file bytes, once,
at the first load in an open run (never at startup, never while the guard is closed):

- log (Information): `Profile loaded from {ProfilePath} sha256={ProfileSha256}`, or
  `Profile is not configured`;
- span `profile.load` (source `JobRadar`), with tags `profile.path` (when a path is resolved),
  `profile.present` and `profile.sha256` (when the file was read).

The profile's text never appears in a log or span. In addition, the raw file text (even a
malformed one) feeds the telemetry redaction from the moment it is read, so profile text that other
code puts in a span or log is exported as a `[REDACTED profile ...]` marker.

## Profile version and ranking

The run's snapshot version is the **profile version** of every score in `offer_scores` and of the digest
(docs/DATABASE.md): `owner_profile.version` for the row, or the SHA-256 of the file bytes (the `profile.sha256`
above) for the fallback; in CV-backed mode, the CV-backed version above. Any change gives a new version (for the file, even whitespace, after a restart): every passing candidate (never shown in a published digest) becomes due again, at LLM cost; with the cascade enabled, only those that pass the cheap screening reach the strong ranking model. Rows of the old version stay
in the table.

With `Ranking:PrefilterTopN` above 0 (default 0 = off) and more offers due than it keeps, the job first
embeds the profile text (the CV summary and the preferences between their delimiter lines) once per
profile version into `profile_embeddings`, with the profile-data marker, and embeds the due offers
without a current embedding. It keeps the N due offers nearest the profile by pgvector cosine distance
and stores every other due offer as a done `Cut` row (docs/DATABASE.md): a cut offer never reaches a
chat model and never refills a later run's slots. An oversized profile text or a failed embedding call
skips the prefilter (a reason code is logged) and ranks every due offer. The run summary reports
`Prefiltered`; the prefilter's spans and logs carry only counts, ids and reason codes.

With `Ranking:Cascade:Enabled=true` (default false), each offer that passes the hard filter and the
prefilter is first screened by the cheap model keyed `Llm:Steps:Screening`: an obvious misfit is stored as a
`Rejected` row (docs/DATABASE.md) and ranking ends for it before the strong call; every other
outcome falls through to strong ranking. Both the screening and the ranking call send the CV
summary, must-haves and preferences (not the deal-breakers, which `HardFilter` applies before
either call) to the model with the profile-data marker, so OpenRouter gets `provider.zdr = true`
and `data_collection = "deny"`. The `ranking.screen` span carries only the offer id, the profile
version and an outcome code (reject, maybe or a fixed fall-through reason); the `ranking.offer`
span and the ranking logs carry only the offer id, the profile version, status, attempts, the
score and a failure reason code.
