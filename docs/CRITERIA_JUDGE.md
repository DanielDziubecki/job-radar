# Criteria judge (Jev on OpenRouter's Decisions API)

`ICriteriaJudge` (`src/JobRadar.Core/Criteria/CriteriaJudge.cs`) judges one offer text against a source's
non-numeric criteria (`SourceCriteria`, see `docs/INGESTION.md`). It returns `meets`, `fails` or `unclear` with the
probability of each answer per criterion, plus the reported cost, or one typed failure. A salary floor is never sent:
code compares it after extraction.

## Settings

| Setting | Meaning |
| --- | --- |
| `Llm:Steps:CriteriaJudge:Model` | The model, pinned to `typesafe/jev-1.14-20261014` in the worker's `appsettings.json`. Blank means `NotConfigured`. |
| `Llm:Limits:CriteriaJudge:MaxInputTokens` | The largest request body in UTF-8 bytes (default 16000). A larger body is not sent (`InputTooLarge`); the offer is never shortened. |
| `Llm:BaseUrl` | Only its scheme and host are used; the path is always `/api/alpha/decisions`. |
| `Criteria:DropProbability` | The lowest 'fails' probability that drops an offer before extraction (`CriteriaDropRule`), in (0, 1], default 0.9. |

The key comes from `ILlmApiKeyProvider` (`Llm__ApiKey`), as for every other OpenRouter call.

With a judge model set, the cost approval prices a `criteria-judge` step and needs more settings; see
[RAILWAY.md](RAILWAY.md), "Cost approval", "Criteria judge".

## The assumed contract

The Decisions API is alpha; see OpenRouter's docs (https://openrouter.ai/docs). The shape below is the one recorded
from real calls on 2026-12-22 (issue #242). Anything else is an unknown answer shape.

Request, `POST /api/alpha/decisions` with `Authorization: Bearer <key>`:

```json
{
  "model": "typesafe/jev-1.14-20261014",
  "state": "<the offer text, and only here>",
  "questions": {
    "c1": {
      "type": "choice",
      "instructions": "<criteria-judge.md with the criterion's description>",
      "criteria": { "meets": "…", "fails": "…", "unclear": "…" }
    }
  },
  "provider": { "zdr": true, "data_collection": "deny", "allow_fallbacks": false }
}
```

Response:

```json
{
  "answers": {
    "c1": { "type": "choice", "choice": "meets", "probabilities": { "meets": 0.91, "fails": 0.04, "unclear": 0.05 } },
    "c2": { "type": "refusal" }
  },
  "usage": { "cost": 0.00003612 }
}
```

Code validates the answer: one answer per requested criterion and no other ids, a choice of `meets`, `fails` or
`unclear`, and all three probabilities between 0 and 1 (they need not add up to 1). A `refusal` gives that criterion
the status `Refused` and no verdict.

## Failures

`NotConfigured` (blank model, missing key, invalid base URL, malformed limit; nothing sent), `InputTooLarge` (nothing
sent), `Unreachable` (transport error or timeout), `ErrorStatus` (non-2xx; the status is kept, the body is never read)
and `UnknownAnswerShape`. A cancellation the caller requested is thrown. The span `decisions <model>` carries the model,
the cost and the failure type only; no offer text, criterion or response body reaches logs or spans.

## Post-deploy staging checklist

- [ ] On staging, call the judge once on a synthetic offer ("Backend developer, B2B contract, fully remote, C#") with
      two synthetic criteria (a contract and a work mode).
- [ ] The result is a success with two verdicts and a cost above 0.
- [ ] The `decisions typesafe/jev-1.14-20261014` span shows `gen_ai.request.model` and `gen_ai.usage.cost`.
- [ ] If the answer is `UnknownAnswerShape`, the real contract differs from the one above: fix this page and the parser.
