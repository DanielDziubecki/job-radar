# Market eval: the `eval-market` worker command

`eval-market` (#131) measures the quality of market answers. It loads a question set from a
configured path, asks each question through the registered `IMarketQuestionService`, scores the
answers, prints the scores, writes a JSON report and exits non-zero when a threshold is missed.

The question set and its answer key live in the **private `job-radar-evals` repo**, never in this
public repo. The only example questions here are the 3 made-up ones below; tests write the same
synthetic set to temp files at run time.

## Running it

From a checkout of this repo, with the worker built:

```bash
dotnet run --project src/JobRadar.Worker -- eval-market \
  --MarketEval:SetPath=/path/to/job-radar-evals/market/questions.json \
  --MarketEval:ReportPath=market-eval-report.json
```

Both settings can also come from configuration (environment variables
`MarketEval__SetPath`, `MarketEval__ReportPath`, or `appsettings.json`). `ReportPath` defaults to
`market-eval-report.json` in the working directory. The command resolves whatever
`IMarketQuestionService` the Core registration binds — today the walking skeleton (#125), later
the real workflow (#129) — and needs no database of its own.

## Question-set file format

One JSON file:

```json
{
  "questions": [
    {
      "id": "q-sources",
      "question": "Which synthetic offers mention C# and AI together in Warsaw?",
      "kind": "sources",
      "expected_sources": [
        "https://offers.example.test/synthetic-offer-1",
        "https://offers.example.test/synthetic-offer-2"
      ]
    },
    {
      "id": "q-aggregate",
      "question": "How many synthetic offers mention C#?",
      "kind": "aggregate",
      "expected_number": { "value": 2, "tolerance": 0 }
    },
    {
      "id": "q-not-enough-data",
      "question": "What is the median hourly rate of synthetic Rust offers in Krakow?",
      "kind": "not_enough_data"
    }
  ]
}
```

These 3 questions are made-up examples (one of each kind), not real offers or rates.

| Field | Meaning |
| --- | --- |
| `id` | Stable question id; the only identifier that appears in stdout and the report. |
| `question` | The question text sent to the service. Never printed or logged. |
| `kind` | `sources`, `aggregate` or `not_enough_data`. |
| `expected_sources` | Required for `sources`: the offer URLs the answer must cite; every entry must be a non-blank URL. |
| `expected_number` | Required for `aggregate`: `value` (required) and `tolerance` (absolute, defaults to 0). |

An invalid file (bad JSON, a missing required field, a null or blank `expected_sources` entry, an
`expected_number` without a `value`, an unknown kind, an empty set) exits 1 with a reason code in
the log; the service is never called.

The report destination must be a **new file**. Any existing destination — a regular file, a
directory, a symbolic link (even a dangling one) or a hard link, including any alias of the set
file itself — is refused with `report_path_exists` (exit 1) before any question is asked. The
write itself creates the file with no-replace semantics (`FileMode.CreateNew`), so a destination
that appears while the questions are being scored is refused too, and no existing file is ever
truncated, on every platform. **A rerun needs a fresh `ReportPath`**; the command never overwrites
a previous report.

## Scoring

Per question, only the metrics that apply to its kind are scored:

- **`sources`** — recall = matched / expected, precision = matched / cited (0 when nothing is
  cited). URLs match after trimming whitespace and one trailing `/`, and repeated citations of
  the same offer count once (distinct normalized URLs on both sides).
- **`aggregate`** — numeric_match is 1 when any SQL-result number is within `tolerance` of
  `value`, else 0.
- **`not_enough_data`** — not_enough_data_accuracy is 1 when the answer is NotEnoughData, else 0.
- A NotEnoughData answer to a `sources` or `aggregate` question scores 0 on that kind's metrics.
- **citation_share** is measured **per answer** (Daniel's decision on #131; per-claim citations
  wait for #129): an answer counts as cited when it carries at least one offer citation or SQL
  result. The metric is the share of answers with a citation, over answers that are not
  NotEnoughData.

Each overall metric is the mean over the questions it applies to. A metric with no applicable
question is `null` and never fails a threshold. If the service throws on one question, that
question scores 0 on its metrics, the report records the exception type for it, and the run goes
on.

## Report and stdout

Stdout prints one line per question plus an overall line, for example:

```text
question id=q-sources kind=sources recall=1 precision=1 citation_share=1
question id=q-aggregate kind=aggregate numeric_match=1 citation_share=1
question id=q-not-enough-data kind=not_enough_data not_enough_data_accuracy=1
overall recall=1 precision=1 numeric_match=1 not_enough_data_accuracy=1 citation_share=1 passed=true
```

The report file holds the same scores as JSON:

```json
{
  "questions": [
    { "id": "q-sources", "kind": "sources", "scores": { "recall": 1, "precision": 1, "citation_share": 1 } }
  ],
  "overall": {
    "recall": 1, "precision": 1, "numeric_match": 1,
    "not_enough_data_accuracy": 1, "citation_share": 1, "passed": true
  }
}
```

A question whose service call threw carries an extra `"error"` field with the exception type
only. Stdout, the report and the logs hold only question ids, kinds, scores, counts and exception
types — never question text, expected or cited URLs, or answer text, so the answer key stays
private.

## Thresholds and exit codes

Thresholds live under `MarketEval:Thresholds` and all can be changed in configuration:

| Setting | Default |
| --- | --- |
| `MinRecall` | 0.8 |
| `MinPrecision` | 0.8 |
| `MinNumericMatch` | 1.0 |
| `MinNotEnoughDataAccuracy` | 1.0 |
| `MinCitationShare` | 1.0 (the plan's 100% bar) |

| Exit code | Meaning |
| --- | --- |
| 0 | Every threshold met. |
| 2 | At least one threshold missed (`passed: false` in the report). |
| 1 | The run cannot go ahead: blank or missing set path, an occupied report destination (`report_path_exists`, including any alias of the set file), invalid set file, service not registered, or another operational failure. The log names the reason code or the exception type only. |
