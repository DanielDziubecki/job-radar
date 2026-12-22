# Feature maps

Start here when a ticket touches one of these areas. A map is one short page: what the area does, where its code and
tests are, how to prove a change works, and the traps earlier tickets fell into. The guides in `docs/` have the detail.

| Map | Read it when you touch |
| --- | --- |
| [migrations.md](migrations.md) | a table, a column, an EF entity or anything in `Storage/Migrations` |
| [telemetry-privacy.md](telemetry-privacy.md) | logs, spans, error handling, or any code that sees the profile, the CV or notes |
| [sources-pipeline.md](sources-pipeline.md) | job boards, feeds, `/sources`, the scheduler or `run-pipeline` |
| [digest-ratings.md](digest-ratings.md) | the digest pages, 👍/👎, or what the private-data guard hides |

## Words that are easy to mix up

| Word | Means |
| --- | --- |
| configured source | An entry under `Ingestion:Sources:<name>` in settings. Read by every run. |
| managed source | A source the owner added on `/sources` (table `offer_sources`). Read by the scheduled run and by its own run-now only. |
| canonical offer | The member of a duplicate group with the lowest `offers.id`; the only one ranked and listed. |
| guard open / closed | Whether `PrivateDataGuard` allows private data here. Production is always closed. |
| `Cut` / `Rejected` / `Failed` | Score rows: dropped by the prefilter / dropped by the cheap model / no valid score. |

## Keeping maps true

- The PR that makes a line false fixes or deletes that line. A wrong map is worse than none.
- Add a trap only after it cost a review round, with its ticket in `tickets`. If a test or the code can remove the
  trap, do that instead and delete the line.
- Link to a guide instead of copying it. At most 45 lines per map; one file per area, so tickets rarely conflict.
- Delete a map nobody needs; git keeps the history.
- `FeatureMapTests` fails when a map names a path or a test class that no longer exists. It can't tell whether a
  sentence is still true: `verified` says when somebody last checked the page against the code.
