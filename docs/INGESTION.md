# Ingestion: sources, settings and the ingestion job

The worker pulls raw offers from every **enabled** source and stores them in `raw_offers`
(see `docs/DATABASE.md`). `Fixture` reads synthetic offers from a directory, `Rss` reads one public RSS 2.0 or Atom
feed, `NoFluffJobs` searches the No Fluff Jobs board, and `JustJoinIt` reads public job offers from the justjoin.it
search API.

> **Retired (#365):** managed `JustJoinIt` and `NoFluffJobs` rows on `/sources` are legacy rows. They stay stored with
> their archived offers, but the scheduled run never reads them, a **Run now** on one is cleared without a fetch (its
> last result stays), and a new sentence on `/filters` skips them. The justjoin.it and No Fluff Jobs sections below
> describe the adapters until they are deleted.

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

Besides justjoin.it, No Fluff Jobs and RSS / Atom feeds, milestone M1 adds the **board** kind: any job board added by
its address (see "Adding a job board by its address" below). For a board the same duty applies: check the board's
terms and robots.txt for automated reading and storing **before** confirming it. The test read's robots.txt warning
is a reminder, not a check of the terms.

## Setting up a source in `/sources`

Open `/sources` (the **Sources** link in the app's navigation) and fill in **Add a source**:

| Control | What to enter |
| --- | --- |
| **Website** | **justjoin.it** or **No Fluff Jobs**. There is no address to type: the source stores the board's fixed search endpoint (`JustJoinItOfferSource.SearchEndpoint`, `NoFluffJobsOfferSource.ListingEndpoint`) as its URL. |
| **Name** | Your own label, up to 100 characters. It is never the archive key: offers are stored under a generated `src-…` key (docs/DATABASE.md, "Managed offer sources"). |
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

**Board search and criteria:** the justjoin.it and No Fluff Jobs adapters always call their fixed search endpoint;
they don't read the filter sentence itself. A managed board source's confirmed criteria narrow that search only where
the board's own field covers a criterion fully: the adapter sends a criterion only when it is marked 'covers fully'
for one of the fields on that adapter's list (see the access notes below). Every other criterion (a contract type,
a salary floor, a descriptive wish, a partial cover or another board's field) stays out of the request and is
judged after fetching. Without such criteria the source reads the board's unfiltered listing (up to 20 pages).
The adapters trust the board with the values they send: offers of a managed source are not checked again on the
client. The post-deploy checklist below confirms the field names on staging.

For one filter used on several boards (milestone M1), `BoardFieldsStep` works out a board's fields for the confirmed
criteria with one call on the same `source-filter` step (prompt `board-fields`): it sends only the criteria and the
board's field names and copies each valid answer onto the criterion with that id, so the criteria never change. On a
failed call, a bad answer or a board with no field list it returns the criteria with no board fields and a fixed
code on its `board-fields` span; those offers are judged after fetching.

An existing justjoin.it or No Fluff Jobs row opens with its saved filter picked. A row with a filter sentence but no
saved filter opens with **New filter** and its sentence filled in; saving it needs a check and a confirmation. **RSS / Atom** sources can no longer be added: older RSS rows stay listed with their address and can be
enabled, disabled (**Enable** / **Disable**) or removed, but not edited.

### Adding a job board by its address (milestone M1)

The board kind is being built in milestone M1; until it ships, **Website** offers only the two boards above. Adding a
board works in this order:

1. The owner enters the board's address and a filter written as a plain sentence.
2. Setup works out how to read the board, in this order: the board's public JSON API; if there is none, an RSS/Atom
   feed; only when the board has neither, its HTML listing pages.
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
| **Can't be read any more**, time and **Reason** `board_unreadable` | A board added by its address can't be read: its fetch failed (an HTTP error such as 403 included, first read too), every entry failed to parse, or it read nothing although it read offers before. Its layout probably changed. No offer count is shown, the run and the digest went on without it, and the next daily run tries again. |

A failed source does not stop other sources from being read, but it fails that run's Ingestion stage, so the rest of
that day's pipeline (extraction through digest) does not run. A Board source that can't be read is the exception: it is recorded as
`board_unreadable`, the Ingestion stage still succeeds, and the digest is published from the other sources.

## Post-deploy checklist (staging)

Run this after both board adapters, the daily worker and `/sources` are deployed to staging. Run one check per board.
No live board calls happen in CI or the factory sandbox. Use a **newly added** source for each check, so its archive
key holds only offers from this run.

### justjoin.it

1. Confirm that the board's current terms and robots.txt permit automated reading and storage (see "The owner's responsibility").
2. In `/sources`, add a source: Website **justjoin.it** and a filter sentence (for example "only .NET offers"),
   chosen so that current offers match. **Check filter**, confirm, leave **Enabled** on and save. The row shows
   **Never fetched**.
3. Wait for the next scheduled run (`Pipeline:RunAt`) and make sure the scheduler is not paused.
4. Reload `/sources`. **Pass** only if the row shows **Last fetch** with a time after step 2 and **offers read > 0**.
5. Inspect what was archived, read-only (a `psql` session as in docs/runbooks/railway.md, "The connection"):
   `SELECT archive_key FROM offer_sources WHERE display_name = '<name>';` then
   `SELECT external_id, fetched_at, payload FROM raw_offers WHERE source = '<archive_key>' ORDER BY id LIMIT 20;`
   **Pass** only if every inspected offer matches the filter (for example its `category` is the one you set).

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
7. Inspect the archive read-only, as in the justjoin.it check: the source's `archive_key`, then
   `SELECT external_id, not_fully_read_since, payload FROM raw_offers WHERE source = '<archive_key>' ORDER BY id LIMIT 20;`
   **Pass** only if every inspected offer matches the filter's applied criteria, and for a board with offer pages
   the payloads carry the offer page's full text with `not_fully_read_since` empty (up to
   `Ingestion:OfferPages:MaxPerRun` per run).

**Fails the check:** a refusal on a board whose terms allow reading (note its code), a preview without offers or
with every mark Not checked, an applied criterion whose option doesn't narrow or hides a matching offer, a row that
shows **Can't be read any more**, **Never fetched** after the run or **0 offers read**, archived offers that don't
match the filter, or listing snippets where the offer page should be. Anything other than every **Pass** above is a
Fail.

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

## No Fluff Jobs

1. Confirm that the board's current terms and robots.txt permit automated reading and storage.
2. In `/sources`, add a source: Website **No Fluff Jobs** and a filter sentence (for example "only .NET offers"),
   chosen so that current offers match. **Check filter**, confirm, leave **Enabled** on and save.
3. Wait for the next scheduled run, as above.
4. Reload `/sources`. **Pass** only if the row shows a fresh **Last fetch** with **offers read > 0**.
5. Inspect the archived offers under the new source's `archive_key`, as above. **Pass** only if they match the
   filter (for example the posting's technology).

**Fails the check:** **Never fetched** or a fetch time from before the source was added, **Last fetch failed**,
**0 offers read**, or archived offers that don't match the filter. Neither the count nor the digest proves that the
filter worked: only the archived offers do. Only full-cover criteria reach the board's search (see "Board search and
criteria" above), so check step 5 against those; for a source with a remote-only full-cover criterion, every archived
offer must be remote, or the board ignored the field name.

## Code

| Where | What |
| --- | --- |
| `src/JobRadar.Core/Ingestion/IOfferSource.cs` | `IOfferSource` (a source), `IOfferSourceFactory` (creates sources of one `Kind`), `OfferSourceSettings` (what a source is given) |
| `src/JobRadar.Core/Ingestion/OfferSourceRegistry.cs` | Creates every enabled source from configuration; disabled sources are never created |
| `src/JobRadar.Core/Ingestion/FixtureOfferSource.cs` | The `Fixture` source |
| `src/JobRadar.Core/Ingestion/RssOfferSource.cs` | The `Rss` source (RSS 2.0 and Atom) |
| `src/JobRadar.Core/Ingestion/GenericBoardOfferSource.cs` | Reads a board from its saved `ReadPlan` (`ReadPlan.cs`): JSON API, feed or HTML listing |
| `src/JobRadar.Core/Ingestion/HtmlSelectors.cs` | Sandboxed HTML parsing with CSS selectors (AngleSharp; no loader, no scripting), for listings and offer pages |
| `src/JobRadar.Core/Ingestion/NoFluffJobsOfferSource.cs` | The `NoFluffJobs` board adapter |
| `src/JobRadar.Core/Ingestion/JustJoinItOfferSource.cs` | The `JustJoinIt` source |
| `src/JobRadar.Core/Ingestion/IngestionJob.cs` | One run over every enabled source, with a per-source summary |

The job is the first stage of the daily pipeline (`src/JobRadar.Core/Pipeline/DailyPipeline.cs`), which the
worker runs once a day at `Pipeline:RunAt` in `Pipeline:TimeZone` (see "The daily pipeline" below). Nothing runs it
at worker startup.

## Settings (`Ingestion` section)

Per-source settings (`Ingestion:Sources:<name>`) are reserved for **synthetic `Fixture`** setup: staging rehearsals
and tests. The validator still accepts the kinds `Rss`, `NoFluffJobs` and `JustJoinIt` there, and their rows are
described below as adapter inputs, but configuration is not a supported way to set up a live source: use `/sources`.

| Setting | Unit / format | Default | Rule |
| --- | --- | --- | --- |
| `Ingestion:UserAgent` | text | none | Required, non-empty. Every source gets it; use an identifiable value with a contact URL. |
| `Ingestion:Sources:<name>:Enabled` | `true` / `false` | `false` | Disabled sources are skipped. |
| `Ingestion:Sources:<name>:Kind` | text | none | Required when enabled; `Fixture`, `Rss`, `NoFluffJobs` or `JustJoinIt` for the worker, and only `Fixture` for `run-pipeline`, which never reads live or managed sources. Any other kind is rejected, even on a disabled source and even when a factory for it is registered; a disabled source may omit `Kind`. |
| `Ingestion:Sources:<name>:RateLimit` | requests per minute | `10` | Must be greater than 0. Passed to the source, not enforced by the worker. |
| `Ingestion:Sources:<name>:Cadence` | time span | `1.00:00:00` | Must be greater than 0. Passed to the source, not enforced by the worker. |
| `Ingestion:Sources:<name>:Directory` | path | none | Required for an enabled `Fixture` source. |
| `Ingestion:Sources:<name>:Address` | text | none | Optional. Passed to the source verbatim (e.g. a feed URL); the source's reader interprets it. |
| `Ingestion:Sources:<name>:Filter` | text | none | Optional. Passed to the source verbatim; the source's reader interprets it. |
| `Ingestion:Sources:<name>:Url` | absolute http(s) URL | none | Required for an enabled `Rss` source: the feed it reads. |
| `Ingestion:Sources:<name>:Technology` | board slug | none | Optional No Fluff Jobs technology filter, e.g. `net`. |
| `Ingestion:Sources:<name>:City` | board slug | none | Optional No Fluff Jobs city filter, e.g. `warszawa`. |
| `Ingestion:Sources:<name>:Technologies` | comma-separated category slugs | none | Optional for `JustJoinIt`, for example `net,python`. |
| `Ingestion:Sources:<name>:Cities` | comma-separated city names | none | Optional for `JustJoinIt`, for example `Warszawa,Łódź`. |
| `Ingestion:OfferPages:MaxPerRun` | offer pages per run | `100` | 0 to 1000. The most offer pages one run opens over all Board sources with a detail part; 0 opens none (every new offer is stored not fully read). |
| `Ingestion:Fetch:MaxResponseBytes` | bytes | `33554432` (32 MiB) | Positive. The largest body one fetched response may have; a larger one fails with `response_too_large`. If No Fluff Jobs or justjoin.it pages fail that way on staging, raise it there (`Ingestion__Fetch__MaxResponseBytes`). |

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

## No Fluff Jobs

Access notes. `NoFluffJobs` uses the shared public-only fetcher for `GET https://nofluffjobs.com/api/posting`, the assumed public,
login-free search endpoint. Live confirmation of the access method and wire contract is the post-deploy checklist
above; tests use only synthetic responses. The owner must still confirm that the board's terms permit automated
reading and storage before enabling it. Set it up in `/sources` (Website **No Fluff Jobs**). The shipped `nofluffjobs`
configuration entry is disabled and names no kind (so `run-pipeline`, which accepts only `Fixture`, still starts); it
is not a supported live setup. The adapter needs no `Directory`, `Url` or private-data guard opt-in.

Supported filter format: a technology slug and/or a city slug, from the `Technology` and `City` adapter settings of a
configured source, plus a managed source's full-cover criteria for the terms on `NoFluffJobsOfferSource.SearchFields`:
`technology` (the posting's technology slug) and `city` (a location slug; `city=remote` keeps fully remote postings).
Each is a full cover because the board matches the posting's own field. The request sends a single URL-encoded `criteria` value containing `technology=<value>` and/or `city=<value>`,
separated by one space (configured terms first, then criteria terms in criteria order), for example `criteria=technology%3Dnet%20city%3Dwarszawa`. Filter values
are not normalized; if neither is set, the parameter is omitted.

Requests use 1-based `page`, with a maximum of 20 pages per run. Each response must be a JSON object with a
`postings` array and integer `totalCount`. The adapter stops when a page is empty or the collected offer count
reaches `totalCount`. A fetch failure or invalid response document fails the source; an empty first page does not.

Each posting's string or numeric `id` is the external ID. IDs longer than 200 characters become `nfj-` followed by
the lowercase SHA-256 hex of the ID's UTF-8 bytes, keeping the archive key stable. The payload retains the posting's
fields. An absolute HTTP(S) `url` is kept verbatim; a relative slug is placed under `https://nofluffjobs.com/pl/job/`
so extraction can copy the full absolute offer URL exactly. Malformed or repeated entries are skipped individually,
identified by their 1-based ordinal across the run and a fixed reason code: `not_an_object`, `missing_id`,
`missing_url` (including unusable URLs), or `duplicate_id` (first valid occurrence wins). Valid neighbors still ingest.

## JustJoinIt

Access notes. The adapter uses the public, login-free JSON search API: `GET https://justjoin.it/api/offers/search`
through the shared fetcher, with no `Directory` setting and no private-data guard. The live response
contract is checked on staging (the post-deploy checklist above); adapter tests use only synthetic responses. The
owner must still confirm that the board's terms permit automated reading and storage before enabling it. Set it up in
`/sources` (Website **justjoin.it**).

Supported filter format: category slugs and/or city names, from the `Technologies` and `Cities` adapter settings of
a configured source, plus a managed source's full-cover criteria for the fields on `JustJoinItOfferSource.SearchFields`:
`categories` (the offer's category slug), `cities` (the offer's city name) and `workplaceType` (`remote`, `hybrid` or
`office`). Each is a full cover because the offer carries exactly one value of that field and the board matches it.
Criteria parameters follow the configured ones in that field order, values joined by commas and URL-escaped, for
example `&cities=Warszawa&workplaceType=remote`. Only the configured `Technologies`/`Cities` are matched again on the
client.

- `Technologies` sends category slugs as `categories=net,python`; `Cities` sends board city names as
  `cities=Warszawa` (multiple names also use commas). Whitespace around each value is trimmed, empty
  values are ignored, and each value is URL-escaped. Unset filters are omitted from the request.
  The adapter also matches returned `category` and `city` values case-insensitively: any value within a
  filter matches, and when both filters are set, both must match. Non-matches are not failures.
- Requests start at `page=1` with `pageSize=100`. The response has an offer array in `data` and paging
  integers in `meta` (`page`, `pageSize`, `totalPages`). The adapter requests pages in order up to
  `meta.totalPages`, stopping on an empty `data` array or after 20 pages, whichever comes first.
  A fetch failure or invalid page envelope fails the source; already processed entries are counted.
- The slug is the stable external id. The raw payload keeps the returned offer fields and sets `url`
  to `https://justjoin.it/offers/{slug}`, escaping the slug as a path segment.
- Malformed entries report only their 1-based run ordinal (`entry-2`, for example) and a fixed
  reason: `not_an_object`, `invalid_slug` (missing, empty, undecodable or unusable as a stored id or
  path segment), `invalid_entry` (other undecodable fields), or `duplicate_slug` (the first yielded
  offer wins). Valid neighbors are still processed.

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
