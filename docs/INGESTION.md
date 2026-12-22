# Ingestion: sources, settings and the ingestion job

The worker pulls raw offers from every **enabled** source and stores them in `raw_offers`
(see `docs/DATABASE.md`). `Fixture` reads synthetic offers from a directory, `Rss` reads one public RSS 2.0 or Atom
feed, `NoFluffJobs` searches the No Fluff Jobs board, and `JustJoinIt` reads public job offers from the justjoin.it
search API.

## Code

| Where | What |
| --- | --- |
| `src/JobRadar.Core/Ingestion/IOfferSource.cs` | `IOfferSource` (a source), `IOfferSourceFactory` (creates sources of one `Kind`), `OfferSourceSettings` (what a source is given) |
| `src/JobRadar.Core/Ingestion/OfferSourceRegistry.cs` | Creates every enabled source from configuration; disabled sources are never created |
| `src/JobRadar.Core/Ingestion/FixtureOfferSource.cs` | The `Fixture` source |
| `src/JobRadar.Core/Ingestion/RssOfferSource.cs` | The `Rss` source (RSS 2.0 and Atom) |
| `src/JobRadar.Core/Ingestion/NoFluffJobsOfferSource.cs` | The `NoFluffJobs` board adapter |
| `src/JobRadar.Core/Ingestion/JustJoinItOfferSource.cs` | The `JustJoinIt` source |
| `src/JobRadar.Core/Ingestion/IngestionJob.cs` | One run over every enabled source, with a per-source summary |

The job is the first stage of the daily pipeline (`src/JobRadar.Core/Pipeline/DailyPipeline.cs`), which the
worker runs once a day at `Pipeline:RunAt` in `Pipeline:TimeZone` (see "The daily pipeline" below). Nothing runs it
at worker startup.

## Settings (`Ingestion` section)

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
under the same rules and gives each hop 30 seconds, body included. A failure is a `SourceFetchFailedException` with
a fixed reason (`non_public`, `bad_scheme`, `credentials`, `timeout`, `redirect_limit`, `http_status` with the
status number, `transport`), never the URL or the response. Its requests are left out of automatic HTTP tracing;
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

`NoFluffJobs` uses the shared public-only fetcher for `GET https://nofluffjobs.com/api/posting`, the assumed public,
login-free search endpoint. Live confirmation of the access method and wire contract is a post-deploy check (#170);
tests use only synthetic responses. The shipped `nofluffjobs` source is disabled and names no kind (so `run-pipeline`, which accepts only `Fixture`, still starts); to read it, set `Ingestion__Sources__nofluffjobs__Kind=NoFluffJobs` with `Enabled=true`. It needs no `Directory`, `Url` or
private-data guard opt-in.

Set `Ingestion__Sources__nofluffjobs__Technology` and/or `Ingestion__Sources__nofluffjobs__City` to the desired board
slugs. The request sends a single URL-encoded `criteria` value containing `technology=<value>` and/or `city=<value>`,
separated by one space when both are set, for example `criteria=technology%3Dnet%20city%3Dwarszawa`. Filter values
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

The adapter uses the public, login-free JSON search API: `GET https://justjoin.it/api/offers/search`
through the shared fetcher, with no `Directory` setting and no private-data guard. The live response
contract is checked on staging (#171); adapter tests use only synthetic responses.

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

`src/JobRadar.Worker/Pipeline/PipelineHostedService.cs` is the worker's only job scheduler. Once a day it runs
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
