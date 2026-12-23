---
area: sources-pipeline
code: [src/JobRadar.Core/Ingestion, src/JobRadar.Core/Pipeline/DailyPipeline.cs, src/JobRadar.Worker/Pipeline, src/JobRadar.Worker/RunPipelineCommand.cs, src/JobRadar.Core/Storage/OfferSourceStore.cs, src/JobRadar.Api/Pages/Sources.cshtml.cs, src/JobRadar.Api/Sources/BoardSetupFlow.cs, src/JobRadar.Api/Pages/Filters.cshtml.cs]
tests: [tests/JobRadar.Worker.Tests/Pipeline/SourcesRoundTripTests.cs, tests/JobRadar.Worker.Tests/Pipeline/RunPipelineCommandTests.cs, tests/JobRadar.Worker.Tests/Pipeline/SchedulerGateTests.cs, tests/JobRadar.Worker.Tests/Pipeline/RunNowServiceTests.cs, tests/JobRadar.Api.Tests/Filters/FiltersPageTests.cs, tests/JobRadar.Api.Tests/Sources/SourcesPageTests.Board.cs]
docs: [docs/INGESTION.md, docs/DATABASE.md, docs/runbooks/railway.md]
tickets: [72, 163, 168, 169, 170, 234, 240, 243, 246, 247, 261, 262, 263, 264, 265, 266, 267, 268, 270, 271, 272, 292, 293, 295, 301, 305, 307, 308]
verified: 2026-12-23
---
# Sources and the daily pipeline

## Role
Once a day the worker fetches offers, extracts them, removes duplicates, ranks them and publishes a digest. The owner
manages the sources on `/sources`: a website (justjoin.it, No Fluff Jobs, or a job board by its address) and a name. justjoin.it and No Fluff Jobs take a filter choice: a saved filter, a new one (name and sentence, read by 'Check filter' without board fields, confirmed, saved with the source) or none. A board by address takes a plain sentence, is set up and test-read first and saved only from that preview. Older RSS / Atom rows can only be listed, toggled (`?handler=Toggle`) or removed.

## How to get there
- Stages in order: `DailyPipeline.cs`. The schedule: `PipelineHostedService.cs`. 'Run now': `RunNowService.cs` (`ManagedSourceKey`). A manual run: `RunPipelineCommand.cs`.
- One adapter per kind in `src/JobRadar.Core/Ingestion`. Every HTTP adapter fetches through `PublicSourceFetcher`. A board added by address runs a saved `ReadPlan`
  (host-bound URLs) in `GenericBoardOfferSource`, sharing `FeedEntries` (`RssOfferSource.cs`); HTML via sandboxed `HtmlSelectors`; it is a managed `Board` source, plan in `offer_sources.read_plan`, built by `GenericBoardOfferSourceFactory`. One offer's own page: `BoardOfferPageReader` (plan's `DetailPart`, fixed reason codes); `IngestionJob` opens it for new or `not_fully_read_since` offers within `Ingestion:OfferPages:MaxPerRun`, after a listing pre-check by `ICriteriaJudge` (`BoardOfferPagesTests`). Tests: `ReadPlanJsonTests`, `GenericBoardOfferSourceTests`, `GenericBoardHtmlListingTests`, `HtmlSelectorsTests`, `BoardOfferPageReaderTests`. `BoardSetupAnalyzer` (`board-setup` step, ZDR) proposes that plan from at most `MaxPages` fenced pages; robots.txt only warns. Tests: `BoardSetupAnalyzerTests`. `BoardTestRead` test-reads a candidate plan (no options, then each option alone, 2 pages each) and keeps an option only when `ICriteriaJudge` shows it narrows without hiding a match. It then checks the first `OfferPageCap` samples: their offer page (`BoardOfferPageReader`, when the plan has a `DetailPart`) or listing content goes through one `extraction` call each (nothing stored), giving `FieldChecks` (pay / contract type / requirements found) and `OfferPages` (not used / working / not working), shown in the /sources preview. Tests: `BoardTestReadTests`. Both take one required `BoardSetupBudget` per setup (`Llm:Limits:BoardSetup:MaxCalls`/`MaxUsd`), checked before every model, judge and extraction call; at the cap they stop with `setup_cost_limit`; `BoardSetupService` makes a fresh one per add. Tests: `BoardSetupBudgetTests`.
- A filter becomes `SourceCriteria` through `SourceFilterParser` (`source-filter` step, ZDR; descriptions in the `AppLanguage` the caller passes, Polish when none is stored; `ParseWithoutBoardFieldsAsync` offers no board fields); `BoardFieldsStep` (`board-fields` prompt) adds a board's fields by id, never changes criteria, falls back with a fixed code. Tests: `SourceFilterParserTests`, `BoardFieldsStepTests`.
- `ExtractionJob` asks `ICriteriaJudge` (`src/JobRadar.Core/Criteria`, OpenRouter's Decisions API, `docs/CRITERIA_JUDGE.md`) once per content
  hash; a `CriteriaDropRule` drop is Failed/`criteria_failed`, counted as `CriteriaDropped`, not `Failed`; `eval criteria-judge` measures that rule. Tests: `OpenRouterDecisionsJudgeTests`. Sources with one `filter_id` and equal criteria without board fields (`SourceCriteria.WithoutBoardFields`) share a judged check of a content hash: it is copied at cost 0, found only under their current archive keys. Tests: `ExtractionJobStorageTests`.
- On save `SourcesModel.OnPostAsync` runs `BoardFieldsStep` for the kind, then writes the new `source_filters` row (if any) and the source with `filter_id` in one transaction; a fallback sets `SavedBoardFieldsFailed`. Same filter and kind on edit keeps the copy, no call. Tests: `SourcesPageTests` (`SourcesPageTests.SavedFilters.cs`).
- Saved filters (`SourceFilterStore`): created on `/sources`; listed, renamed (name only), removed (refused while a source uses it) and given a new sentence on `/filters` (`Filters.cshtml.cs`). A sentence edit copies the criteria to every source with `filter_id` = the filter, each with its own `BoardFieldsStep` fields, through `OfferSourceStore.EditAsync`: new archive keys, so only offers fetched afterwards are judged. Tests: `FiltersPageTests`.
- A managed source's criteria reach its adapter as `OfferSourceSettings.Criteria`. The board adapters send only full-cover criteria for a field on their `SearchFields` list (which the parser and `BoardFieldsStep` offer the model); the rest is judged after fetching.

| | Scheduled run | Run now | `run-pipeline` |
| --- | --- | --- | --- |
| Managed sources (`/sources`) | read, and the result is recorded | only the requested one, result recorded | **not read** |
| Configured sources (`Ingestion:Sources`) | read | **not read** | read; only `Fixture` is accepted |
| Offers judged, extracted, ranked; digest | every due one; published | only the source's own; none (preview) | every due one; per flags |
| Scheduler paused | skipped | request ends Failed, `scheduler_paused` | runs anyway |
| Another run in progress | waits for the lock, no time limit | the same | the same |

## How to verify
- `SourcesRoundTripTests` goes from an RSS source seeded through `OfferSourceStore` to an archived offer and the result shown on `/sources` on reload. `SourcesPageTests` covers the form with a keyed fake `source-filter` chat client; the pending-run list refresh
  (`?handler=Board`) and the scripted Check (`JobRadar-Fragment: check` → `_SourceCheck.cshtml`, `docs/UI.md`) have browser tests on routed pages, local only: `e2e/tests/sources-board.spec.ts`, `e2e/tests/sources-check.spec.ts`.
- Tests never call a job board: use synthetic responses. The boards are not reachable from the sandbox either.

## Keep in mind
- Saving a source fetches nothing by itself. The next scheduled run does, or 'Run now' (`run_requested_at`, picked up within a minute). Every Check filter call (/sources, /filters CheckSentence) and /filters ConfirmSentence board-fields call first takes one use via `UsageAllowance.TryTakeAsync` with kind `source_filter` (#301), only when a call would be sent (not for an empty filter, no criteria or a board without search fields); a refusal makes no call. The /sources save board step (#293) is not gated yet. Tests seed an approval (`SourceFilterAllowanceSeeds`).
- The justjoin.it / No Fluff Jobs confirm is stateless: the check's text and criteria JSON travel in hidden fields and are re-validated on save. A Board confirm is not: `IBoardSetupService` (setup + test read) result is kept in memory by `PendingBoardSetups` (30 min, tied to the edited Id) and the form carries only `PendingSetup`; a restart loses it (`setup_expired`). The scripted Check skips Board: its setup posts the full page. Tests fake `IBoardSetupService`.
- Offers of a managed source are stored under its generated `src-…` key, never its display name. The name is private:
  logs use an alias.
- Changing a source's kind, URL, filter, criteria or a Board's read plan (compared as JSON) gives it a new key and clears the last result; `filter_id` alone doesn't, and the `OfferSourceStore.EditAsync` overloads without `filterId` keep it. Archived offers stay.
- A failed non-Board source fails the Ingestion stage and stops the run (no digest that day); a skipped one doesn't. A Board source that can't be read (any fetch failure, first read included; all entries unparsable; nothing read on a key with archived offers) is Failed/`board_unreadable`, doesn't stop the run and shows on `/sources` as 'Can't be read any more'. Only zero offers on a board that never had any stays a success.
