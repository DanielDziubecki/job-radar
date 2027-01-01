# Ingestion: sources, settings and the ingestion job

The worker pulls raw offers from every **enabled** source and stores them in `raw_offers`
(see `docs/DATABASE.md`). `Fixture` reads synthetic offers from a directory, `Rss` reads one public RSS 2.0 or Atom
feed, and `Board` reads a job board added by its address from its saved read plan.

> **Legacy (#365, #366):** the justjoin.it and No Fluff Jobs adapters are gone. Managed `JustJoinIt` and `NoFluffJobs`
> rows on `/sources` are legacy rows: they stay stored with their archived offers and are listed (and removable) on
> `/sources` and `/filters`, but the scheduled run never reads them, a **Run now** on one is cleared without a fetch
> (its last result stays), and a new sentence on `/filters` skips them.

Live sources are **managed in the app** at `/sources` (owner only). The `Ingestion:Sources:<name>` settings are for
synthetic `Fixture` setup only. The M0 source-selection gate is superseded (docs/PRODUCT_PLAN.md, D2): nothing waits
for M0 or `docs/DATA_SOURCES.md` before a source is used.

## The owner's responsibility

The owner decides which sources the app reads, and answers for it. Before enabling a source, check its terms of
service and robots.txt and confirm that both **automated reading** and **storing** its offers (the archive, RAG) are
permitted. Being publicly reachable without a login is not permission. Do not enable:

- LinkedIn, or any source that requires a login;
- a source whose terms or robots.txt forbid automated access;
- a source that allows reading but not storing its offers;
- a job board behind a sign-in, or one that can only be read by getting around bot protection (CAPTCHAs, anti-bot
  challenges);
- a page that isn't a job board (an arbitrary page by URL).

Adding or enabling a source is not a blanket approval of a board: check again when its terms change.

Milestone M1 makes the **board** kind the only way to add a source: any job board added by
its address (see "Adding a job board by its address" below). For a board the same duty applies: check the board's
terms and robots.txt for automated reading and storing **before** confirming it. The test read's robots.txt warning
is a reminder, not a check of the terms.

## Setting up a source in `/sources`

Open `/sources` (the **Sources** link in the app's navigation) and fill in **Add a source**:

| Control | What to enter |
| --- | --- |
| **Name** | Your own label, up to 100 characters. It is never the archive key: offers are stored under a generated `src-…` key (docs/DATABASE.md, "Managed offer sources"). |
| **Board address** | The public page where the job board lists its offers. Every new source is a job board added by its address (see "Adding a job board by its address" below); there is no website choice. |
| **Filter** | One choice. A **saved filter** (listed first, by id, each with the names of the sources that use it, since names need not be unique), **New filter** (preselected) or **No filter** (read the whole board). |
| **Filter name** *(New filter)* | The name the new filter is saved under, up to 100 characters. It starts as the source's name; change it if you like. |
| **What you want** *(New filter)* | A plain Polish or English sentence, up to 2,000 characters, for example `tylko zdalnie, remote zarobki na b2b od 100zł/h`. |
| **Enabled** | On: the daily run reads the source. Off: it is kept with its settings and archive, but skipped. |
| **Run now** | Asks the worker to fetch the source right after saving (sets `run_requested_at`). Needs **Enabled** on. |

For a **New filter**, **Check filter** makes one call on the api's `source-filter` step
(`SourceFilterParser.ParseWithoutBoardFieldsAsync`, so no criterion carries a board field) and lists the criteria it
read, by their descriptions, plus every part of the sentence it couldn't use. Nothing is saved yet. To correct a
criterion, edit the sentence and check again; otherwise **Confirm and save** stores the new saved filter
(`source_filters`: name, sentence, confirmed criteria) and the source in one transaction. A save with a sentence that
wasn't checked, or that changed after its check, an empty sentence, or a blank or too long filter name is refused with
"Nothing was saved." and writes neither table. If the step has no model configured or the call fails, the page says
"The filter could not be checked." and saves nothing. A **saved filter** needs no check; picking one never changes
it. **No filter** saves the source with no filter, no criteria and no saved filter, and makes no call.
The descriptions are written in the app's stored language (Polish when none is stored), whatever language the
sentence is in; board field values stay in the board's own form. Criteria already saved are not rewritten when the
language changes, and the confirm doesn't depend on it.

On save, the source stores `filter_id` and its own copy: the filter's sentence in `offer_sources.filter` and its
criteria plus the board fields `BoardFieldsStep` works out for the source's website in `offer_sources.criteria`. When
that step fails (or its criteria differ from the confirmed ones), the source is still saved with the confirmed
criteria and no board fields, and the page says that its offers are judged after the fetch. Picking another filter
or another website replaces the copy (a fresh board-fields call, a new archive key, 'Never fetched'); **No filter**
clears it. A rename or toggle with the same filter and website keeps the copy and the key and makes no call.

**Board search and criteria:** no kind has a list of board search fields any more (`SourceFilterParser.FieldsOf` is
empty for every kind since the justjoin.it and No Fluff Jobs adapters were deleted, #366). A Board source narrows its
listing only with the search options its saved read plan carries; every criterion is otherwise judged after fetching.

For one filter used on several boards (milestone M1), `BoardFieldsStep` works out a board's fields for the confirmed
criteria with one call on the same `source-filter` step (prompt `board-fields`): it sends only the criteria and the
board's field names and copies each valid answer onto the criterion with that id, so the criteria never change. Since
no kind has a field list now, it always returns `no_board_fields` without a call. On a failed call, a bad answer or a
board with no field list it returns the criteria with no board fields and a fixed
code on its `board-fields` span; those offers are judged after fetching.

**justjoin.it**, **No Fluff Jobs** and **RSS / Atom** sources can no longer be added (#364). Their older rows stay
listed with their address and can be removed, but not edited; only RSS rows can also be enabled or disabled
(**Enable** / **Disable**).

### Adding a job board by its address (milestone M1)

Adding a board works in this order:

1. The owner enters the board's address and a filter written as a plain sentence.
2. Setup works out how to read the board, in this order: the board's public JSON API; if there is none, an RSS/Atom
   feed; only when the board has neither, its HTML listing pages. Each fetched page is reduced before it reaches the
   model (`PageReducer`): no scripts or styles, JSON embedded in the page kept, long repeats and arrays shortened with
   a count, so a listing far into the page still fits the call. When the address doesn't show the listing, setup
   opens further pages on the board's own host one at a time, as the model asks (for example the job-list link, then
   one offer page), up to 10 fetches per setup within the setup's call and USD caps. When it finds no job list after
   exploring, it ends with `no_listing_found`. Before a plan is accepted, setup reads its first listing page once (no
   further listing page, no offer page, no model call; a page already fetched costs nothing). When that read gives no
   offers, the plan and a fixed reason (never page text) go back to the model, at most twice; when no plan finds offers
   it ends with `plan_matched_nothing`. An answer the app rejects (invalid, off the host, a broken plan), a `no_offers`
   before exploring, a repeated page or a page that can't be fetched also goes back with a fixed reason code on a
   `correction:` line (never the answer or page text), within the same two corrections, before the refusal.
   A feed with one small mistake, an undeclared namespace prefix, is read again leniently (DTDs stay prohibited and
   nothing is resolved); a feed that is still unreadable goes back with the fixed reason `feed_unreadable`. A plan whose
   first page gives offers is then test-read (step 3): when its checked samples have a valid extraction answer but none
   has a company, location, required skill or salary, the plan goes back as not job offers within the same two
   corrections, and the setup ends with `not_job_offers`. When the plan's detail content is a CSS selector, its sampled
   offer pages answered (2xx) and none gave text, the plan goes back with `detail_content_empty`: the selector and how
   many elements each step of it matches on one sample page (never page text), within the same two corrections; when
   they run out, the latest plan is accepted list only, as before. That latest plan is also kept: when the setup would
   later end in a refusal that is not about the board (anything but sign-in required, blocked or not job offers), or a
   later plan's test read fails, it is accepted list only with its own test read instead. An answer cut off at the
   output limit is never read; it goes back as `answer_truncated` within the same two corrections. Offer pages fetched once in a setup are kept in
   memory for that setup only and never requested again by a later test read.
   A refusal on /sources (the single form and each failed batch row) is one plain sentence per code that says what
   was tried: the pages opened and, after a plan was tried (`plan_matched_nothing`, `setup_cost_limit`), the reading
   attempts. `no_offers` now means only that the test read found the job list empty. See "What `/sources` says
   after a failed setup" below.
3. A test read shows a preview with a few offers, and a warning when the board's robots.txt disallows the path.
4. Nothing is saved until the owner confirms. Confirm only after checking the board's terms and robots.txt (see
   "The owner's responsibility").
5. The daily run reads the board from the saved read plan, with no setup model call. When the listing doesn't carry an
   offer's full content, it opens each new offer's own page once, within a cap per run; offers not fully read in one
   run are retried in a later one.

   For a plan with a detail part, each offer that is new or marked not fully read is first stored with its listing
   payload and `raw_offers.not_fully_read_since` set. When the source's criteria have a non-salary criterion, the
   criteria judge rates that listing payload (the drop rule of `Criteria:DropProbability`); a clear fail is saved as the
   offer's `Dropped` check, its page is never opened and extraction reuses the check. Otherwise, while
   `Ingestion:OfferPages:MaxPerRun` (default 100, 0–1000, shared by every board in one run, run-now included) lasts,
   its page is read in listing order through the same paced fetcher as the listing, and the row is upgraded in place
   with the page's content and the marker cleared. An offer over the cap or whose page fails stays marked and is tried
   again when a later run lists it; a page failure never fails the source. A fully read offer is not opened again,
   even when its listing text changes. At the default pacing of 10 requests a minute, 100 pages take about 10 minutes.
   A kept offer is judged twice (on its listing, then by extraction on its full content), so
   `CostProjection:Volumes:JudgedOffersPerDay` must count the listing pre-check of every new board offer too.

The api's settings for the check (configuration keys; on Railway use `__` for `:`):

| Key | Default | Meaning |
| --- | --- | --- |
| `Llm:Steps:SourceFilter:Model` | none | The chat model for **Check filter**. Without it every check shows the fixed failure message. |
| `Llm:Limits:SourceFilter:MaxInputTokens` | 16000 | Estimated input tokens above which the call is not sent. |
| `Llm:Limits:SourceFilter:MaxOutputTokens` | 1024 | The answer's token cap. |
| `Llm:Steps:BoardSetup:Model` | none | The chat model of board setup (`BoardSetupAnalyzer`, step 2 above; ZDR). Without it setup refuses with `setup_failed`. |
| `Llm:Limits:BoardSetup:MaxInputTokens` / `MaxOutputTokens` | 400000 / 2048 | Its request size limit and answer cap. |
| `Llm:Limits:BoardSetup:MaxCalls` | 30 | The most model calls one setup makes: the setup calls and the test read's criteria-judge calls together (one `BoardSetupBudget` per setup). A whole number of at least 1. |
| `Llm:Limits:BoardSetup:MaxUsd` | 0.20 | The reported USD at which one setup makes no further call. A decimal above 0. A call's cost is known only after it returns, so one setup can go over it by at most one call's cost. |

#### What `/sources` says after a failed setup

A failed setup shows one plain sentence for its refusal code, with the pages opened and, where a plan was tried, the
reading attempts. **Nothing is saved for any of them.**

| Code | Cause in plain words |
| --- | --- |
| `sign_in_required` | The board shows its offers only after a sign-in; the radar reads only public boards. |
| `blocked` | The board refused the radar's requests (HTTP 403 or 429). |
| `no_offers` | The job list was found, but the test read showed no offers on it. |
| `no_listing_found` | The radar opened pages of the board looking for its job list and found none. |
| `plan_matched_nothing` | Something like a job list was found, but none of the reading attempts read an offer. |
| `not_job_offers` | A list was found, but what the reading attempts read were not job offers. |
| `setup_failed` | The radar couldn't work out how to read the board (or the setup model is not configured); try again. |
| `setup_cost_limit` | The setup reached its call or USD cap before it finished. |
| `test_read_failed` | The test read of the plan failed; try again. |

A setup that reaches either cap stops with the fixed code `setup_cost_limit`: it spends nothing more, shows no plan or
preview to confirm, and nothing is saved. Set both caps on the api and the worker alike (the worker's `cost-project`
prices them, see docs/RAILWAY.md).

The check, save and refusal logs carry only lengths, counts and fixed reason codes, never the name or the sentence.

Saving without **Run now** is **not** a fetch: the page says the source "will be read on the next daily run", and its
row shows **Never fetched** until then. With **Run now** the row shows **Running…** and the source list updates itself
every 5 seconds until the worker clears the request (without JavaScript, a reload shows the current state). Changing the website, filter or criteria gives the source a new
archive key and resets its fetch status to **Never fetched**. The next fetch stores the listing under the new key, so
its offers are judged and extracted again, at the cost of a first fetch: one judge call and at most one extraction per
offer read. Renaming or enabling/disabling keeps both. Removing a source keeps its archived offers.

## When sources are fetched, and what `/sources` shows

Managed sources are fetched by two worker steps, never by anything else:

- The **scheduled daily run**: once a day at `Pipeline:RunAt` (default `06:00` in `Europe/Warsaw`), as the first step
  of the daily pipeline (see "The daily pipeline"). It reads every enabled managed source, each with the shared polite
  fetcher, and records the result on that source's row. A run skipped because the scheduler is paused
  (docs/runbooks/railway.md) fetches nothing. Disabled sources are not fetched and keep their last result.
- A **run-now** (`RunNowService`, `src/JobRadar.Worker/Pipeline/RunNowService.cs`): **Run now** on `/sources` records a
  request (`run_requested_at`). About once a minute the worker picks up the pending requests, oldest first, and handles
  each under the same run lock as the daily run, so the two never overlap (a run-now waits while a daily run holds the
  lock). It runs the daily pipeline for that one source as a preview: only that source is fetched (no configured
  source, no other managed source), only raw offers under its archive key are judged by its criteria and extracted,
  deduplication runs as usual, and only canonical offers whose own raw offer is under that key are ranked. Other
  waiting offers stay for the next daily run. **No digest is recorded or delivered.** The cost approval, the LLM limits
  and the polite fetcher apply as in the daily run. The row records the fetch result as a daily run does; a fetch
  failure records the fetcher's reason code (for example `timeout` or `response_too_large`), or `source_failed` when
  the failure is not the fetcher's, and no later stage runs. While the scheduler is paused, the request ends as a failed
  fetch with reason `scheduler_paused` and nothing is read. A request for a disabled source is cleared without a fetch.
  A run-now never moves `scheduler status`'s last scheduled run start. The row shows offers read, not how many the
  criteria judge dropped.

The manual `run-pipeline` command (with or without `--rehearsal`, `--preview` or `--batch`) **never** fetches managed
sources and never changes their status. It accepts only `Fixture` sources.

Each source row shows one of:

| What you see | Meaning |
| --- | --- |
| **Running…** with the request time | A run was requested with **Run now** and the worker hasn't finished it yet. The source list updates itself while a run is pending; without JavaScript a reload shows the current state. |
| **Never fetched** ("Read on the next daily run" when enabled) | No result yet: no scheduled run has fetched it since it was added or its kind, address, filter or criteria changed. |
| **Last fetch** with a time (UTC) and **N offers read**, N > 0 | The run at that time read the source successfully. N counts the offers it stored as new, updated or unchanged (entries it could not parse are not counted). |
| **Last fetch** with **0 offers read** | A successful fetch that returned no offers. Not an error, but no evidence that the source works either. |
| **Last fetch failed**, time, count and **Reason** | The fetch failed at that time. The count is what it stored before failing. The reason is a fixed code: the fetcher's reason (`timeout`, `response_too_large`, `http_status`, `transport`, …) when the fetch itself failed, else `source_failed` (details are never shown or logged, by design), or `scheduler_paused` for a run-now refused while the scheduler was paused. The next daily run tries again. |
| **Last fetch** plus 'This run stopped at its spending limit. The offers it didn't read will be read at the next run.' | The fetch succeeded, but the extraction run reached `Extraction:MaxUsdPerRun` before it read every offer of this source (reason `run_cost_limit`, not shown as a code). The offers it didn't start stay due and are read by the next run, which has its full limit again; that run's fetch result clears the sentence. |
| **Can't be read any more**, time and **Reason** `board_unreadable` | A board added by its address can't be read: its fetch failed (an HTTP error such as 403 included, first read too), every entry failed to parse, or it read nothing although it read offers before. Its layout probably changed. No offer count is shown, the run and the digest went on without it, and the next daily run tries again. |

A failed source does not stop other sources from being read, but it fails that run's Ingestion stage, so the rest of
that day's pipeline (extraction through digest) does not run. A Board source that can't be read is the exception: it is recorded as
`board_unreadable`, the Ingestion stage still succeeds, and the digest is published from the other sources.

## Post-deploy checklist (staging)

Run this after the daily worker and `/sources` are deployed to staging. Run one check per board.
No live board calls happen in CI or the factory sandbox. Use a **newly added** source for each check, so its archive
key holds only offers from this run.

### Job boards added by address

This checks the live setup model on boards it has never seen. CI covers the same path only with invented boards
and a fake model (`UnseenBoardsEndToEndTests`).

1. Pick two or three real job boards that no prompt, test or code in this repository names (`grep -ri <host> src/`
   finds nothing), ideally one with a public JSON API, one with only an RSS/Atom feed and one with only HTML listing
   pages. For each, confirm that its current terms and robots.txt permit automated reading and storage (see "The
   owner's responsibility"). Skip a board behind a sign-in or a bot challenge.
2. In `/sources`, choose **Job board (by address)**, type the board's address, a name and a filter sentence with at
   least one criterion the board can apply itself (for example "remote only") and one it can't. Press **Set up and
   test-read**.
3. Read the preview. **Pass** only if it shows sample offers from this board, and for each checked sample the marks
   for pay, contract type and requirements (Found or Not found, not only Not checked). For a board whose listing
   holds only titles or snippets, the preview must say the fields came from the offer page and offer pages are
   **Working**.
4. Check the criteria: for each criterion the preview lists as applied by the board, open the board in a browser with
   and without that search option. **Pass** only if the option gives fewer offers and every offer it shows matches
   that criterion. A criterion listed as judged after reading needs no board check.
5. **Confirm and save** with **Enabled** on. The row shows **Never fetched**.
6. Wait for the next scheduled run (`Pipeline:RunAt`, scheduler not paused), then reload `/sources`. **Pass** only if
   the row shows a **Last fetch** after step 5 and **offers read > 0**.
7. Inspect the archive read-only (a `psql` session as in docs/runbooks/railway.md, "The connection"):
   `SELECT archive_key FROM offer_sources WHERE display_name = '<name>';`, then
   `SELECT external_id, not_fully_read_since, payload FROM raw_offers WHERE source = '<archive_key>' ORDER BY id LIMIT 20;`
   **Pass** only if every inspected offer matches the filter's applied criteria, and for a board with offer pages
   the payloads carry the offer page's full text with `not_fully_read_since` empty (up to
   `Ingestion:OfferPages:MaxPerRun` per run).

**Fails the check:** a refusal on a board whose terms allow reading (note its code), a preview without offers or
with every mark Not checked, an applied criterion whose option doesn't narrow or hides a matching offer, a row that
shows **Can't be read any more**, **Never fetched** after the run or **0 offers read**, archived offers that don't
match the filter, or listing snippets where the offer page should be. Anything other than every **Pass** above is a
Fail.

### The owner's boards with `board-check`

The owner's 18 boards (#412) and the outcome each one is expected to give are in
`src/JobRadar.Worker/BoardCheck/boards.json`, published to `/app/BoardCheck/boards.json` in the worker image. The
`board-check` command runs the real setup and test read on each of them with no filter, prints one row per board and
saves nothing. It runs **only by hand on the staging worker**, never in CI, the factory sandbox or on a schedule: it
calls the live boards and the model with the app's key. It never signs in and never works around a 403, a CAPTCHA or
a bot challenge: such a board ends as `blocked` or `sign_in_required`, and that is the recorded result.

1. On `worker` in staging, check that `Llm__ApiKey` and `Llm__Steps__BoardSetup__Model` are set (the test read also
   uses the extraction model, `Llm__Steps__Extraction__Model`). When either model is blank, the command sets up no
   board and prints one `refused=model_not_configured\tsetting=<setting name>` line per missing model (exit 2).
   Each board's setup stays under `Llm:Limits:BoardSetup:MaxCalls` / `MaxUsd`.
2. Open the container shell (docs/runbooks/railway.md, "Where to run the commands") and run the check:
   ```bash
   railway ssh --service worker --environment staging
   cd /app
   dotnet JobRadar.Worker.dll board-check --max-usd 1
   ```
   `--max-usd` is the run cap in USD (default 1). Before each board the command compares the spend so far with it; at
   or above it the remaining boards are listed as `not_reached` and not set up, so a run can go over the cap by at
   most one board's spend. `--file <path>` checks another data file in the same format.
3. Read the table. It is tab-separated, one row per board in file order, with the columns:
   - `address`: the board's address from the data file.
   - `outcome`: `plan:<method>` (`plan:JsonApi`, `plan:Feed` or `plan:HtmlListing`) when the setup and its test read
     worked, otherwise the refusal code (`sign_in_required`, `blocked`, `no_offers`, `no_listing_found`,
     `plan_matched_nothing`, `not_job_offers`, `setup_failed`, `setup_cost_limit`, `test_read_failed`), or `error:<type>` when the setup threw.
   - `warnings`: warning codes, for example `robots_disallows_listing`, or `-`.
   - `first_page_offers`: offers on the first listing page of the test read, `-` without a plan.
   - `offer_text`: `yes` / `no` when an offer's own page was (not) readable, `-` when the plan doesn't use offer pages.
   - `calls`, `usd`: model calls and USD the board's setup spent.
   - `result`: `ok` when the outcome is one of the entry's `accept` codes (`plan` accepts any method) and, if the entry
     lists `warnings`, exactly those warnings came back; `MISMATCH` otherwise.

   The last line is `total` with the boards checked, calls, USD, mismatches and boards not reached. The command exits
   `0` when every row is `ok`, `1` on a `MISMATCH` or a board not reached, and `2` (`refused=<reason>`) for bad
   arguments or a missing or invalid data file.
4. For the five key boards (justjoin.it, nofluffjobs.com, remotera.ai, wearedevelopers.com, remoteli.io), fill the
   table in [runbooks/board-setup-check.md](runbooks/board-setup-check.md), which also records the `board-setup`
   span's calls and USD, boards that need a headless browser and the cost cap. For the other boards, copy one row per board (outcome, warnings, offers, offer page readable, calls, USD, ok or
   MISMATCH), the `total` line, the date and the `worker` deployment's commit SHA. For each `MISMATCH`, say what was
   expected (the entry's `accept`) and what came back. Boards not reached go into a second run with a higher cap or a
   smaller `--file`.

### HTML listing read plans

A `ReadPlan` with the method `HtmlListing` carries `ListingSelectors`: `itemSelector` (one offer on a listing page),
`linkSelector` (within an item; its `href` is the offer link, or the item's own `href` when the item is an `<a>` and
nothing matches), optional `titleSelector` and `contentSelector`, and optional `nextPageSelector`. Paging is either
the next-page link (`nextPageSelector`; the listing URL has no `{page}` token) or a page parameter (the `{page}` token,
first page = the paging's start); a plan with both, or with an invalid CSS selector, is refused when it is built.
Pages are fetched through the source's `PublicSourceFetcher` and parsed by `HtmlSelectors` with no loader and no
scripting, so parsing never fetches a script, image, stylesheet or frame and never runs a script.

Reading stops at the first of: the paging's `maxPages` (at most 20); a page where the item selector matches nothing
(on the first page this yields zero items without failing); no next-page link; a next-page link that is not http(s),
is off the board's host (and its subdomains) or was already fetched. A bad next link stops quietly. A fetch failure
fails the source.

Each item yields an offer with external id = the absolute offer URL (resolved against the page URL; `sha256:` + hex
when longer than 200 characters) and the payload `{ "externalId", "url", "title", "content", "html" }`: the trimmed
text of the title and content matches (`null` when absent) and the item's raw outer HTML. A bad item fails with
`entry N` (1-based across pages) and the RSS codes: `missing_id_and_link` (no link match or an empty `href`),
`invalid_offer_url` (not http(s), or a host off the board's host) or `duplicate_id` (the first is kept).

## Code

| Where | What |
| --- | --- |
| `src/JobRadar.Core/Ingestion/IOfferSource.cs` | `IOfferSource` (a source), `IOfferSourceFactory` (creates sources of one `Kind`), `OfferSourceSettings` (what a source is given) |
| `src/JobRadar.Core/Ingestion/OfferSourceRegistry.cs` | Creates every enabled source from configuration; disabled sources are never created |
| `src/JobRadar.Core/Ingestion/FixtureOfferSource.cs` | The `Fixture` source |
| `src/JobRadar.Core/Ingestion/RssOfferSource.cs` | The `Rss` source (RSS 2.0 and Atom) |
| `src/JobRadar.Core/Ingestion/GenericBoardOfferSource.cs` | Reads a board from its saved `ReadPlan` (`ReadPlan.cs`): JSON API, feed or HTML listing |
| `src/JobRadar.Core/Ingestion/HtmlSelectors.cs` | Sandboxed HTML parsing with CSS selectors (AngleSharp; no loader, no scripting), for listings and offer pages |
| `src/JobRadar.Core/Ingestion/IngestionJob.cs` | One run over every enabled source, with a per-source summary |

The job is the first stage of the daily pipeline (`src/JobRadar.Core/Pipeline/DailyPipeline.cs`), which the
worker runs once a day at `Pipeline:RunAt` in `Pipeline:TimeZone` (see "The daily pipeline" below). Nothing runs it
at worker startup.

## Settings (`Ingestion` section)

Per-source settings (`Ingestion:Sources:<name>`) are reserved for **synthetic `Fixture`** setup: staging rehearsals
and tests. The validator also accepts the kind `Rss` there, but configuration is not a supported way to set up a live
source: use `/sources`.

| Setting | Unit / format | Default | Rule |
| --- | --- | --- | --- |
| `Ingestion:UserAgent` | text | none | Required, non-empty. Every source gets it; use an identifiable value with a contact URL. |
| `Ingestion:Sources:<name>:Enabled` | `true` / `false` | `false` | Disabled sources are skipped. |
| `Ingestion:Sources:<name>:Kind` | text | none | Required when enabled; `Fixture` or `Rss` for the worker (the legacy `JustJoinIt` and `NoFluffJobs` are rejected), and only `Fixture` for `run-pipeline`, which never reads live or managed sources. Any other kind is rejected, even on a disabled source and even when a factory for it is registered; a disabled source may omit `Kind`. |
| `Ingestion:Sources:<name>:RateLimit` | requests per minute | `10` | Must be greater than 0. Passed to the source, not enforced by the worker. |
| `Ingestion:Sources:<name>:Cadence` | time span | `1.00:00:00` | Must be greater than 0. Passed to the source, not enforced by the worker. |
| `Ingestion:Sources:<name>:Directory` | path | none | Required for an enabled `Fixture` source. |
| `Ingestion:Sources:<name>:Address` | text | none | Optional. Passed to the source verbatim (e.g. a feed URL); the source's reader interprets it. |
| `Ingestion:Sources:<name>:Filter` | text | none | Optional. Passed to the source verbatim; the source's reader interprets it. |
| `Ingestion:Sources:<name>:Url` | absolute http(s) URL | none | Required for an enabled `Rss` source: the feed it reads. |
| `Ingestion:OfferPages:MaxPerRun` | offer pages per run | `100` | 0 to 1000. The most offer pages one run opens over all Board sources with a detail part; 0 opens none (every new offer is stored not fully read). |
| `Ingestion:Fetch:MaxResponseBytes` | bytes | `33554432` (32 MiB) | Positive. The largest body one fetched response may have; a larger one fails with `response_too_large`. If a board's pages fail that way on staging, raise it there (`Ingestion__Fetch__MaxResponseBytes`). |

`<name>` is stored as `raw_offers.source`, so an enabled source's name may be at most 100 characters. No source
name, enabled or not, may start with `src-` (in any case): that prefix is reserved for the generated archive keys of
managed sources (`offer_sources`, see `docs/DATABASE.md`), so configured and managed archives never share a key. Invalid settings stop the worker at startup with an
`OptionsValidationException` naming the setting. The shipped `appsettings.json` has the
`fixture` source disabled. To use it, set for example
`Ingestion__Sources__fixture__Enabled=true` and `Ingestion__Sources__fixture__Directory=/path`.

`Cadence` and `RateLimit` describe how a
source wants to be polled. Sources get them through `OfferSourceSettings` and apply them
themselves (the fixture source makes no requests, so it ignores them).

HTTP sources fetch through the shared `PublicSourceFetcher` (`src/JobRadar.Core/Ingestion/PublicSourceFetcher.cs`),
one per source from `PublicSourceFetcherFactory.Create(settings)`. It gives each source its pacing: a request
(each page and each redirect hop) starts at least 60/`RateLimit` seconds after that source's previous one. It sends
`Ingestion:UserAgent`, reaches only http(s) URLs without credentials whose host resolves to public addresses only
(resolved once per hop, connected only to the vetted address, never through a proxy), follows at most 5 redirects
under the same rules and gives each hop 30 seconds, body included. It reads each body (redirect bodies too) as a
stream up to `Ingestion:Fetch:MaxResponseBytes`: an announced `Content-Length` above the cap is refused before
reading, and reading stops as soon as the cap is passed. A failure is a `SourceFetchFailedException` with
a fixed reason (`non_public`, `bad_scheme`, `credentials`, `timeout`, `redirect_limit`, `http_status` with the
status number, `response_too_large`, `transport`), never the URL or the response. Its requests are left out of automatic HTTP tracing;
its own `ingestion.fetch` span and log carry the source name and outcome only, and `http.client.*` metrics keep no
host, port or path tags.

## What a run stores

For each offer the job computes the content hash (lowercase SHA-256 hex of the payload's UTF-8
bytes) and saves it by `(source, external id)`:

- no row yet: inserted (**new**);
- a row with a different content hash: its payload, hash and `fetched_at` are replaced in place,
  the row keeps its id (**updated**);
- a row with the same hash: left untouched (**unchanged**).

So running the job again over the same input stores nothing new. Each run returns and logs, per
enabled source, the counts of new, updated, unchanged and failed entries. A source that throws
(for example, its directory doesn't exist, or it can't even be created because its factory throws or its kind is unknown) is logged as an error with the exception type and
marked `SourceFailed`. Its counts hold whatever it processed before it threw. The other sources
still run and the worker keeps going.

## Fixture format

One offer per `*.json` file in the configured directory (subdirectories are not read). Files are
read in ordinal file-name order. Each file is a JSON object with non-empty string fields
`externalId`, `url` and `content`. Other fields are allowed. The stored payload is the file's
text, verbatim.

- A file with invalid JSON, or without one of the three fields, is skipped and counted **failed**.
- A file whose `externalId` is longer than 200 characters (the `raw_offers.external_id` limit) is
  skipped and counted **failed**; later files are still read.
- A file whose `externalId` contains a NUL character (PostgreSQL text can't hold it), or with a
  field that can't be decoded (for example a lone surrogate escape such as `\ud800`), is skipped and
  counted **failed**.
- A file that is listed but can't be read (it vanished or became unreadable) is skipped and counted
  **failed**. Only an existing directory that can't be listed fails the whole source (a missing one is skipped, below).
- A file whose `externalId` was already read in the same run is skipped and counted **failed**.
  The first file in ordinal order wins.

Each skipped file gets a warning that names the file and the reason, never its content.

A Fixture source reads only while the private-data guard is open (docs/PROFILE.md) and its directory exists:
otherwise it is **skipped** with the reason `guard_closed` or `folder_missing`, reads nothing, logs the reason at
Information and does not fail the Ingestion stage; the run's report names the outcome (`IngestionRunSummary.Fixture`:
`off`, `guard_closed`, `folder_missing` or `ingested`).

**Fixtures must be synthetic**: made-up offers only, never copied from a job board. The fixtures live in
`src/JobRadar.Worker/Fixtures/`: the worker image ships them in `/app/Fixtures` for staging rehearsals
(docs/runbooks/railway.md, "Staging rehearsal"), and the worker and API tests copy them to `Ingestion/Fixtures/` in their
output.

## RSS and Atom feeds

An `Rss` source fetches its `Url` once per run through its `PublicSourceFetcher` and reads RSS 2.0 (`rss/channel/item`)
or Atom (`feed/entry`); the root element picks the format. The XML is parsed with DTDs prohibited and no resolver, so
parsing never makes a request. A fetch failure, a body that is not well-formed XML (including any DTD) or a root that is
neither `rss` nor an Atom `feed` fails the source (`SourceFailed`).

Each item/entry is stored with:

- external id: the `guid` (RSS) or `id` (Atom), else the link. One longer than 200 characters is stored as
  `sha256:` + the lowercase SHA-256 hex of its text, so the key fits `raw_offers.external_id` and stays the same
  across runs;
- payload: a JSON object `{ "externalId", "url", "title", "content", "publishedAt" }`. `url` is the offer link (RSS
  `link`; Atom: the first `link` whose `rel` is `alternate` or absent), resolved against the feed URL. `content` is
  RSS `description` or Atom `content`, else `summary`, verbatim (HTML kept). `publishedAt` is RSS `pubDate` or Atom
  `published`, else `updated`, in UTC. A missing title, content or unparseable date is `null`.

An entry is skipped and counted **failed**, with a warning naming only its 1-based ordinal (`entry 3`) and a fixed
reason code, when it has neither id nor link (`missing_id_and_link`), it has no offer link or the link does not
resolve to an absolute http(s) URL (`invalid_offer_url`), or it repeats an external id already read in the run
(`duplicate_id`; the first entry wins). An id never substitutes for the offer link. The other entries are still stored.

## The daily pipeline

`src/JobRadar.Worker/Pipeline/PipelineHostedService.cs` is the worker's only daily scheduler (a run-now of one source, above, takes the same run lock). Once a day it runs
`IDailyPipeline`: ingestion, extraction, deduplication, ranking (hard filter, then the optional pgvector
prefilter behind `Ranking:PrefilterTopN` (default 0 = off), which keeps only the N due offers nearest the
profile and stores the rest as done `Cut` score rows, then optional cheap-model
screening behind `Ranking:Cascade:Enabled` (default false), then scoring), digest (compose and
record) and delivery, in that order, one run at a time. The digest is **published in the app** (the owner's
`/digests/latest`, `/digests` and `/digests/{id}` pages, docs/PROFILE.md) when the Digest stage's transaction commits.
File delivery is opt-in (`Digest:Delivery:Enabled`, default `false`): while it is off, Delivery is `Skipped` with the
reason `delivery disabled`, no file is written (even with a `Digest:Delivery:Directory` set), the run summary says
`Delivered` false, and the run is not a failure. The first stage that fails stops the run: the later stages
don't run and nothing is delivered. Ingestion fails when any enabled source failed (a skipped source is not a failure). After deduplication each run
evaluates the private-data guard (docs/PROFILE.md): while it is closed, ranking, digest and delivery are `Skipped`,
nothing private is read or written (no score, digest, rating or file, and profile.md is not read), and the run is not
a failure: it logs the reason code at Information and tags `pipeline.run` with
`jobradar.pipeline.private_data_locked` and no Error status. Ingestion, extraction and deduplication run either way.
With the guard open, the Ranking stage first takes the run's one profile snapshot (docs/PROFILE.md): the
`owner_profile` row, else profile.md, and passes the same snapshot to ranking and to the digest, so a save during the
run never splits its versions. With neither a row nor a profile file, ranking, digest and delivery are `Skipped`
with the reason `no profile` (`PipelineStageOutcome.SkipReason`): no score or digest is written, nothing is delivered,
the run logs the reason at Information, tags `pipeline.run` with `jobradar.pipeline.skip_reason` and is not a failure.
A configured profile file that is missing or malformed (with no row) still fails that run's Ranking stage. A run is never started at worker
startup and a missed or overrunning run is not caught up.

| Setting | Unit / format | Default | Rule |
| --- | --- | --- | --- |
| `Pipeline:RunAt` | local time of day (`hh:mm:ss`) | `06:00:00` | From `00:00:00` to below `24:00:00`. A time skipped by a clock change runs at the change; a repeated one runs once, at its first occurrence. |
| `Pipeline:Deadline` | local time of day (`hh:mm:ss`) | `07:00:00` | Same range. On the run's local date when later than `RunAt`, otherwise on the next one. The run logs whether it delivered on time. |
| `Pipeline:TimeZone` | IANA time zone id | `Europe/Warsaw` | Must be known to the system (tzdata). |
| `Extraction:MaxUsdPerRun` | USD (invariant decimal) | `2.00` | Above 0, no upper cap. The most one run (scheduled or run-now) spends on its criteria-judge and extraction calls together; each run starts from zero. Before each call the run reserves that call's upper bound (the step's `CostProjection:Prices` entry at its full `Llm:Limits`) and starts no call that doesn't fit; calls in flight finish and are saved, and offers not started stay due for the next run. Without a valid price entry the bound is 0, so calls stop only once the reported spend reaches the limit. Not counted: the ingestion offer-page criteria pre-check (capped by `Ingestion:OfferPages:MaxPerRun`), ranking, embeddings and board setup. A zero, negative, blank or non-numeric value stops the worker at startup naming the setting. |
| `Extraction:MaxParallel` | offers in flight | `5` | 1 to 20. The most offers one run checks against their criteria and extracts at the same time; 1 checks and extracts one offer at a time. An invalid value stops the worker at startup naming the setting. |
| `Extraction:StopAfterConsecutiveFailures` | offers | `10` | 1 to 1000. After this many offers in a row failed with the same failure code (criteria drops and deferred offers don't count; a success resets it) the run stops and leaves the other due offers for the next run. A run-now source, or in a scheduled run each managed source with an offer in the streak whose result was Succeeded, is recorded Failed `extraction_stopped`, its counts kept. An invalid value stops the worker at startup naming the setting. |
| `Digest:Delivery:Enabled` | `true` / `false` | `false` | Whether the Delivery stage writes the digest file. Off: Delivery is `Skipped` and on-time is measured at the publication commit. |
| `Digest:Delivery:Directory` | path | blank | Used only with `Digest:Delivery:Enabled=true`. Where the file sink writes `digest-<id>.html`, owner-only (`0600` on Unix). Blank passes startup; with delivery on, the delivery stage then fails naming it. The directory must be private to the worker's user and not writable by untrusted users: the digest holds the ranking and signed feedback links. Each digest is first written to a temporary file and then published with an atomic no-replace operation (a hard link, link(2), on Unix), so the directory's filesystem must support hard links (e.g. ext4, xfs, btrfs, tmpfs). Delivery fails, with no copy or rename fallback and never overwriting, when the filesystem lacks them or `digest-<id>.html` already exists; concurrent sends of one digest deliver it once. |

Invalid `Pipeline` settings stop the worker at startup with an `OptionsValidationException` naming the setting.
Each run is one `pipeline.run` span with a child span per stage (`pipeline.<stage>`), each tagged
`jobradar.pipeline.stage` and `jobradar.pipeline.cost_usd` (0 for stages that call no model); `pipeline.run` carries
the total cost (extraction + deduplication + ranking), `jobradar.pipeline.cost_complete` and
`jobradar.pipeline.on_time`. When a cost-bearing stage throws before reporting its cost (for example a second
embedding batch failing after a paid first one), the total is only the subtotal of the stages that reported one, and
`cost_complete` is false in the span, the run summary and the not-delivered log. With file delivery off (the default),
on time means the digest's transaction committed by the deadline (`ComposedDigest.PublishedAt`, the clock read right
after the commit), and the run logs "published … on time" at Information or "published … late" at Warning. With
`Digest:Delivery:Enabled=true`, on time means the sender returned by the deadline. Either way, logging and export
afterwards don't count. `Digest:LinkSigningKey` and `Digest:FeedbackBaseUrl` are optional for a run: with either
blank the digest is still composed and published, without 👍/👎 links in the file body (docs/DATABASE.md).
