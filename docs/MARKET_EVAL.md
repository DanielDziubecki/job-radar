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
`market-eval-report.json` in the working directory. The command asks the **real market workflow**
(`MarketQuestionService`, #129/#130), so it needs what `/Ask` needs: `ConnectionStrings:JobRadar`
(the offer archive), `Llm:ApiKey`, the market step models
`Llm:Steps:Market{Classify,Filters,Rerank,Answer}:Model`, `Llm:Embeddings:Model` and the prompt
settings. Without a connection string it exits 1 (the log names `InvalidOperationException`) before
any question is asked. A missing key or model is not caught at startup: each question fails with
`LlmNotConfiguredException` and scores 0. The whole run uses one DI scope.

## Running against staging

The staging database is reachable only from inside Railway, so the eval runs in the deployed
staging worker, like the other worker commands in [runbooks/railway.md](runbooks/railway.md).

1. Check that the worker in staging has the market model variables, set by hand in Railway (kept
   by the `worker/Llm__Steps__*` ignore pattern in `.railway/railway.ts`):
   `Llm__Steps__MarketClassify__Model`, `Llm__Steps__MarketFilters__Model`,
   `Llm__Steps__MarketRerank__Model`, `Llm__Steps__MarketAnswer__Model`, plus the existing
   `Llm__ApiKey`, `Llm__Embeddings__Model` and `Prompts__*`. Never print the key.
2. Open the worker container: `railway ssh --service worker --environment staging`, then `cd /app`.
3. Copy the private 30-question set from your `job-radar-evals` checkout into the container at a
   temp path **outside the repo and outside `/app`**, e.g. `/tmp/market-eval/questions.json`.
4. Run it with a **fresh** report path, also outside `/app`:

   ```bash
   dotnet JobRadar.Worker.dll eval-market \
     --MarketEval:SetPath=/tmp/market-eval/questions.json \
     --MarketEval:ReportPath=/tmp/market-eval/report-$(date +%Y%m%d%H%M%S).json
   ```

5. Note the `overall` line from stdout (scores and `passed=`), then delete the set and the report:
   `rm -rf /tmp/market-eval`. Never copy the report into this repo.
6. If **every** question carries `error=LlmNotConfiguredException`, a setting is missing: fix it
   and rerun. Record such a run as not run, never as a missed threshold.
7. On the staging `/Ask` page (signed in as the owner), submit one question of your own and note
   only whether it returned a real answer with citations (yes/no). Do not record the question.
8. Fill in "Results" below with only the date, the question count, the overall scores, the
   thresholds and met/not met, and the `/Ask` yes/no. Commit only this file.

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

## Results

The latest run of the private 30-question set against staging. Only overall numbers are recorded
here: no question ids, question text, URLs or answers.

| Field | Value |
| --- | --- |
| Date | pending |
| Number of questions | pending (30 expected) |
| recall | pending (threshold 0.8) |
| precision | pending (threshold 0.8) |
| numeric_match | pending (threshold 1.0) |
| not_enough_data_accuracy | pending (threshold 1.0) |
| citation_share | pending (threshold 1.0) |
| All thresholds met | pending |
| Staging `/Ask` returned a real answer with citations | pending |
