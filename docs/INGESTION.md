# Ingestion: sources, settings and the ingestion job

The worker pulls raw offers from every **enabled** source and stores them in `raw_offers`
(see `docs/DATABASE.md`). No real job-board adapter exists yet: those wait for M0's
`docs/DATA_SOURCES.md`. The only source kind is `Fixture`, which reads synthetic offers from a
directory.

## Code

| Where | What |
| --- | --- |
| `src/JobRadar.Core/Ingestion/IOfferSource.cs` | `IOfferSource` (a source), `IOfferSourceFactory` (creates sources of one `Kind`), `OfferSourceSettings` (what a source is given) |
| `src/JobRadar.Core/Ingestion/OfferSourceRegistry.cs` | Creates every enabled source from configuration; disabled sources are never created |
| `src/JobRadar.Core/Ingestion/FixtureOfferSource.cs` | The `Fixture` source |
| `src/JobRadar.Core/Ingestion/IngestionJob.cs` | One run over every enabled source, with a per-source summary |
| `src/JobRadar.Worker/Ingestion/IngestionHostedService.cs` | Runs the job at startup and then every `Ingestion:Interval` |

## Settings (`Ingestion` section)

| Setting | Unit / format | Default | Rule |
| --- | --- | --- | --- |
| `Ingestion:UserAgent` | text | none | Required, non-empty. Every source gets it; use an identifiable value with a contact URL. |
| `Ingestion:Interval` | time span (`d.hh:mm:ss`) | `1.00:00:00` (24 h) | From `00:00:00.001` (1 ms) to `49.17:02:47.2940` (2^32-2 ms, the timer's limit). The worker enforces it. |
| `Ingestion:Sources:<name>:Enabled` | `true` / `false` | `false` | Disabled sources are skipped. |
| `Ingestion:Sources:<name>:Kind` | text | none | Required when enabled; `Fixture` is the only kind. |
| `Ingestion:Sources:<name>:RateLimit` | requests per minute | `10` | Must be greater than 0. Passed to the source, not enforced by the worker. |
| `Ingestion:Sources:<name>:Cadence` | time span | `1.00:00:00` | Must be greater than 0. Passed to the source, not enforced by the worker. |
| `Ingestion:Sources:<name>:Directory` | path | none | Required for an enabled `Fixture` source. |

`<name>` is stored as `raw_offers.source`, so an enabled source's name may be at most 100 characters. Invalid settings stop the worker at startup with an
`OptionsValidationException` naming the setting. The shipped `appsettings.json` has the
`fixture` source disabled. To use it, set for example
`Ingestion__Sources__fixture__Enabled=true` and `Ingestion__Sources__fixture__Directory=/path`.

`Interval` is how often the worker runs the job. `Cadence` and `RateLimit` describe how a
source wants to be polled. Sources get them through `OfferSourceSettings` and apply them
themselves (the fixture source makes no requests, so it ignores them).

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
  **failed**. Only a directory that can't be listed fails the whole source.
- A file whose `externalId` was already read in the same run is skipped and counted **failed**.
  The first file in ordinal order wins.

Each skipped file gets a warning that names the file and the reason, never its content.

**Fixtures must be synthetic**: made-up offers only, never copied from a job board. The test
fixtures live in `tests/JobRadar.Worker.Tests/Ingestion/Fixtures/`.
