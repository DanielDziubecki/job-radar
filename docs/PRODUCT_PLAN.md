# Product plan: Job Radar

> The factory planner turns this file into milestones and tickets. Changes to this file
> re-open planning. Decisions marked OPEN must be escalated, not guessed.

## One-liner
A personal agent that reads every new IT job offer each day, picks the few that truly fit
me, explains why, and answers questions about the job market with sources.

## Problem
Senior engineers changing direction (here: .NET → AI engineering) face thousands of
offers across several job boards. Board filters are keyword-based: they miss good fits
described in other words and let through bad ones. Checking manually takes 20–40 minutes
a day, the same offer appears on several boards, and there is no memory of what was
already seen or how the market is moving (which skills rise, what rates are paid).

A chat assistant cannot do this: it does not read the boards every day, does not remember
what I have seen, and has no archive of offers to answer market questions from.

## Users
| User | Goal | Frequency |
| --- | --- | --- |
| Me (primary, only user until M4) | See the 3–10 best new offers each morning with reasons; understand the market | daily |
| Other developers (later, if it works for me) | Same, with their own profile | daily |

## Outcomes (what "done" looks like)
1. Every morning by 07:00 I receive a digest of new offers ranked by fit, each with a
   one-paragraph reason and the gaps ("missing: LangGraph, Python").
2. Reading the digest takes under 5 minutes and I rarely need to open the boards myself.
3. I can rate each offer 👍/👎 in one tap; ratings improve ranking and form the eval set.
4. I can ask market questions ("which companies hire .NET + AI on B2B above 200 PLN/h in
   Warsaw?") and get an answer that cites specific offers.
5. For a chosen offer I get application arguments built only from my CV and notes, with
   every claim traceable to a source.
6. Quality, cost and latency of every step are visible in Langfuse and tested in CI.

## Scope by milestone

### M0 — Data access spike (time-boxed, 1 week)
- For each candidate source (justjoin.it, No Fluff Jobs, optionally others), find out:
  official API or feed (e.g. RSS), terms of service on automated access, robots.txt,
  rate limits, which fields are available (description, salary, skills, dates).
- Write `docs/DATA_SOURCES.md` with a go/no-go per source and the access method.
- Output of this milestone is a decision, not production code. Prefer official feeds;
  a source whose terms forbid automated access is dropped (escalate if unclear).
- Also pick candidate models on OpenRouter for extraction, ranking and embeddings (Polish
  and English text), and confirm ZDR endpoints exist for each.

### M1 — Walking skeleton + daily digest
- .NET 10 solution: worker service (scheduled ingestion), API, Postgres.
- Ingest new offers once a day from the approved source(s); store raw + normalized.
- Structured extraction with an LLM into a typed record: title, company, seniority,
  contract types, salary ranges per contract (amount, currency, period), work mode,
  locations, required skills, nice-to-have skills, posted date, URL.
- Deduplicate (same offer on several boards or reposted): exact keys first, then
  embedding similarity.
- My profile as a file (`profile.md`: CV summary, must-haves, deal-breakers, preferences).
- Ranking v1: hard filters (deal-breakers) → LLM scoring with reason and gaps.
- Daily digest delivered by e-mail (D1), with 👍/👎 links per offer.
- OpenTelemetry everywhere; LLM spans exported to Langfuse.

### M2 — Retrieval-based ranking, feedback and evals
- Embeddings for offers and profile in pgvector; vector prefilter picks the top N
  candidates before LLM scoring (cost control).
- Model cascade: cheap model rejects obvious misfits, stronger model ranks the rest.
- 👍/👎 feedback from the digest; stored as Langfuse scores and in the database.
- Eval sets: (a) extraction — 100 offers with hand-checked fields; (b) ranking — my
  labelled offers. Metrics in the quality bar. Evals run in CI on prompt/model changes.
- Prompts versioned in Langfuse prompt management (D4).

### M3 — Market questions (RAG over the offer archive)
- Hybrid retrieval over all stored offers: vector + Postgres full-text + metadata filters
  (date range, salary, location, contract, seniority).
- Agentic workflow (Microsoft Agent Framework): classify question → build filters →
  retrieve → rerank → answer with citations to offer URLs, or say "not enough data".
- Aggregate questions (counts, salary medians, skill trends) answered by SQL tools, not by
  the LLM estimating numbers.
- Eval set of 30 market questions with expected sources/answers.

### M4 — Grounded application helper
- RAG over my own material: CV, project descriptions, notes.
- For a chosen offer: fit summary, talking points, optional cover letter.
- Every claim cites a source chunk from my material; ungrounded claims are removed.
- Eval: share of claims traceable to sources (target 100%), LLM-judge for relevance.

## Not doing
- No auto-applying or contacting recruiters on my behalf.
- No LinkedIn or any source that requires login or forbids automated access.
- No multi-user SaaS, accounts or billing before M4 is proven for me.
- No mobile app; the digest arrives where I already read messages.
- No model training or fine-tuning.
- No storing personal data about recruiters beyond what is in the public offer.

## Constraints
- Stack: .NET 10, ASP.NET Core, worker service, Microsoft Agent Framework (workflows),
  Postgres + pgvector, OpenTelemetry → Grafana and Langfuse. Built by the software factory.
- Hosting: the existing VPS (Docker Compose). Langfuse hosting: see open question 1.
- Ingestion cadence: at most a few times a day per source, polite rate limits, identifiable
  user agent; follow each source's terms as decided in M0.
- Privacy: my CV and profile never leave my infrastructure except in LLM calls; no CV data
  in logs or traces (redact in spans).
- Budget: LLM cost ≤ 30 USD/month for my single-user usage. Cost per 1,000 offers
  processed is tracked and reported.
- Model access (D6): all runtime LLM and embedding calls go through **OpenRouter**, one
  API key stored as a secret on the VPS, never a personal chat/coding-tool login.
  - OpenAI-compatible endpoint `https://openrouter.ai/api/v1`, used from .NET through
    `Microsoft.Extensions.AI` / the OpenAI client with a custom endpoint, so Agent
    Framework works unchanged and the provider can be swapped by configuration.
  - Chat models and embeddings (`/embeddings`) through the same key.
  - Model per step is configuration (cheap model for filtering/extraction, stronger model
    for ranking and answers); prefer OpenRouter presets with a fallback chain over
    hard-coded model slugs.
  - Privacy: requests carrying my CV or profile set `provider.zdr = true` and
    `data_collection = "deny"` (or the same as account defaults).
  - Embedding model is pinned: changing it requires re-embedding the archive, so it is a
    tracked decision with an eval run, not a config tweak.
  - Cost: record OpenRouter's reported usage/cost per call on the Langfuse span.

## Where private things live
This repository is public. Nothing personal is committed to it, not even as an example.

| What | Where | Never in |
| --- | --- | --- |
| `profile.md` (CV summary, must-haves, deal-breakers, preferences) | On the VPS, outside the repo, mounted read-only into the app; locally in `private/` (git-ignored) | the public repo, logs, traces, issues, PRs |
| CV, project descriptions, notes (M4 material) | Same as `profile.md` | the public repo, logs, traces, issues, PRs |
| Eval answer keys and my labelled offers (👍/👎 ranking set, hand-checked extraction set, market-question answers) | Private repo `job-radar-evals`, no agent access | the public repo, agent sandboxes |
| Secrets (OpenRouter key, Langfuse keys, SMTP credentials, database password) | Secrets on the VPS only | the repo, logs, agent-visible files |
| Offer archive, feedback, embeddings | Postgres on the VPS | the repo (tests use synthetic or public sample offers) |

- The code reads private material through configuration (a path or a secret), never from a
  path inside the repo. Tests and examples use a fictional profile.
- Spans and logs redact CV and profile content (see Constraints → Privacy).
- OPEN: the exact location of `profile.md` and the M4 material on the VPS, and how they are
  backed up.

## Quality bar
| Metric | Target |
| --- | --- |
| Extraction: salary fields exactly correct | ≥ 95% on the extraction eval set |
| Extraction: required skills F1 | ≥ 0.9 |
| Duplicate offers in a digest | 0 known duplicates |
| Ranking: precision of top 5 (my 👍 rate) | ≥ 60% after M2, tracked weekly |
| Market answers: every factual claim cites an offer or an SQL result | 100% |
| Application helper: claims traceable to my material | 100% |
| Digest delivered by 07:00 | ≥ 95% of days |
| LLM cost | within budget, alert at 80% |

Every bug fix starts with a failing test; every prompt change runs the eval sets in CI.

## Product decisions (2026-12-02)
| # | Decision |
| --- | --- |
| D1 | Digest channel: **e-mail**. |
| D2 | Data sources are decided by the M0 research, done in a separate session; results go to `docs/DATA_SOURCES.md`. |
| D3 | Observability and evals: **Langfuse** (traces, scores, datasets, experiments). |
| D4 | Prompt versions: **Langfuse prompt management**. The app caches prompts and falls back to a repo copy if Langfuse is unreachable; CI evals pin a prompt version. |
| D5 | Budget: 30 USD/month for LLM usage is accepted. Measure real cost in M1 and revisit. |
| D6 | Runtime model access through **OpenRouter** (chat + embeddings). Claude and Codex subscriptions are used for building (the factory), not by the running app. |

## Open product questions
1. Langfuse hosting: cloud free tier or self-hosted on the VPS? Default: cloud free tier
   until data volume or privacy requires self-hosting.
2. After M4: keep it personal, or open it to other developers? Decide after using it for
   a month.
