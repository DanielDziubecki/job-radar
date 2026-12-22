---
area: sources-pipeline
code: [src/JobRadar.Core/Ingestion, src/JobRadar.Core/Pipeline/DailyPipeline.cs, src/JobRadar.Worker/Pipeline, src/JobRadar.Worker/RunPipelineCommand.cs, src/JobRadar.Core/Storage/OfferSourceStore.cs, src/JobRadar.Api/Pages/Sources.cshtml.cs]
tests: [tests/JobRadar.Worker.Tests/Pipeline/SourcesRoundTripTests.cs, tests/JobRadar.Worker.Tests/Pipeline/RunPipelineCommandTests.cs, tests/JobRadar.Worker.Tests/Pipeline/SchedulerGateTests.cs]
docs: [docs/INGESTION.md, docs/DATABASE.md, docs/runbooks/railway.md]
tickets: [72, 163, 168, 169, 170]
verified: 2026-12-22
---
# Sources and the daily pipeline

## Role
Once a day the worker fetches offers, extracts them, removes duplicates, ranks them and publishes a digest. The owner
manages the sources on `/sources`: justjoin.it, No Fluff Jobs, or an RSS or Atom feed.

## How to get there
- Stages in order: `DailyPipeline.cs`. The schedule: `PipelineHostedService.cs`. A manual run: `RunPipelineCommand.cs`.
- One adapter per kind in `src/JobRadar.Core/Ingestion`. Every HTTP adapter fetches through `PublicSourceFetcher`.
- A plain-text board filter becomes `SourceCriteria` through `SourceFilterParser` (the `source-filter` LLM step, ZDR);
  it returns criteria plus the unusable parts, or a fixed failure code. Tests: `SourceFilterParserTests`.
- `ICriteriaJudge` (`src/JobRadar.Core/Criteria`) judges an offer against the non-numeric criteria on OpenRouter's
  Decisions API, not a chat client; contract and staging check in `docs/CRITERIA_JUDGE.md`. Tests: `OpenRouterDecisionsJudgeTests`.
- A managed source's criteria reach its adapter as `OfferSourceSettings.Criteria`. The board adapters send only
  full-cover criteria for a field on their `SearchFields` list (which the parser also offers the model); the rest is judged after fetching.

| | Scheduled run | `run-pipeline` |
| --- | --- | --- |
| Managed sources (`/sources`) | read, and the result is recorded | **not read** |
| Configured sources (`Ingestion:Sources`) | read | read; only `Fixture` is accepted |
| Scheduler paused | skipped | runs anyway |
| Another run in progress | waits for the lock, no time limit | the same |

## How to verify
- `SourcesRoundTripTests` goes from a source saved on `/sources` to an archived offer and the result shown on reload.
- Tests never call a job board: use synthetic responses. The boards are not reachable from the sandbox either.

## Keep in mind
- Saving a source fetches nothing. The next scheduled run does.
- Offers of a managed source are stored under its generated `src-…` key, never its display name. The name is private:
  logs use an alias.
- Changing a source's kind, URL, filter or criteria (compared as JSON) gives it a new key and clears the last result. Archived offers stay.
- A failed source fails the Ingestion stage and stops the run, so no digest that day. A skipped one doesn't.
