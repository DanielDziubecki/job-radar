# Product plan: Job Radar

> This file is the source the factory plans milestones and tickets from; a change to it re-opens
> planning. Items marked OPEN are decisions Daniel has not made yet.
>
> The repository is **public** (factory ADR-014). Nothing private goes into it: no CV, profile,
> notes, ratings, eval sets or keys. See "Where private things live".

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
| Me (primary; the single owner account, signed in with Google) | See the 3–10 best new offers each morning with reasons; understand the market | daily |
| Other developers (later, if it works for me) | Same, with their own profile | daily |

## Outcomes (what "done" looks like)
1. Every morning by 07:00 the digest is available in the app (in each environment where
   publication is enabled): new offers ranked by fit, each with a one-paragraph reason and the
   gaps ("missing: LangGraph, Python").
2. Reading the digest takes under 5 minutes and I rarely need to open the boards myself.
3. I can rate each offer 👍/👎 in one tap; ratings improve ranking and form the eval set.
4. I can ask market questions ("which companies hire .NET + AI on B2B above 200 PLN/h in
   Warsaw?") and get an answer that cites specific offers.
5. For a chosen offer I get application arguments built only from my CV and notes, with
   every claim traceable to a source.
6. Quality, cost and latency of every step are visible in Langfuse and tested in CI.

## Scope by milestone

### M0 — Data access spike (time-boxed, 1 week)
> **Superseded as the source-selection gate** (M1 offer sources, #171): sources are no longer cleared by
> this research or by `docs/DATA_SOURCES.md` before use. The owner chooses and enables sources in `/sources`
> and is responsible for checking each one first (see "Source permission" under Constraints). The source
> bullets below are kept as the checklist of what to look at; the model, ZDR and Langfuse work is unchanged.
- For each candidate source (justjoin.it, No Fluff Jobs, optionally others), find out:
  official API or feed (e.g. RSS), terms of service on automated access, robots.txt,
  rate limits, which fields are available (description, salary, skills, dates).
- Write `docs/DATA_SOURCES.md` with a go/no-go per source and the access method.
- Output of this milestone is a decision, not production code. Prefer official feeds;
  a source whose terms forbid automated access is dropped (escalate if unclear).
- Also pick candidate models on OpenRouter for extraction, ranking and embeddings (Polish
  and English text), and confirm ZDR endpoints exist for each.
- Per source, also answer: may offers be **stored** (archive, RAG) and **copied** into test
  fixtures or eval sets? A source that allows reading but not storing can't back M3.
- Estimate Langfuse units per month (traces + observations + scores) at the expected daily
  volume; the free Hobby plan allows 50k (D7). Propose sampling if the estimate is above 40k.

### M1 — Personal web app: walking skeleton, in-app digest, profile and CV
- .NET 10 solution: worker service (scheduled ingestion), API, Postgres.
- Frontend: server-rendered Razor Pages inside `JobRadar.Api`; no separate frontend app.
- A single owner signs in with Google; that one account is the only one allowed in.
- Ingest new offers once a day from the sources the owner enables in `/sources` (justjoin.it, No Fluff
  Jobs, public RSS/Atom feeds, and job boards added by their address; see `docs/INGESTION.md`); store raw +
  normalized.
- Structured extraction with an LLM into a typed record: title, company, seniority,
  contract types, salary ranges per contract (amount, currency, period), work mode,
  locations, required skills, nice-to-have skills, posted date, URL.
- Deduplicate (same offer on several boards or reposted): exact keys first, then
  embedding similarity.
- My profile (free-text preferences and structured hard filters) and my CV (uploaded as PDF or
  DOCX) live in Postgres, edited in the app; the repo has only `profile.example.md` with made-up
  content. Private data is read and written only in local Development or in opted-in staging;
  in production it stays locked until the encryption idea ships (see "Follow-up ideas").
- Ranking v1: hard filters (deal-breakers) → LLM scoring with reason and gaps.
- Daily digest published in the app, with 👍/👎 rating per offer.
- OpenTelemetry everywhere; LLM spans exported to Langfuse. Telemetry carries no content: spans,
  exported logs and stdout record exception types only, never messages, stack traces, query
  parameters or request and response bodies.

### M2 — Retrieval-based ranking, feedback and evals
- Embeddings for offers and profile in pgvector; vector prefilter picks the top N
  candidates before LLM scoring (cost control).
- Model cascade: cheap model rejects obvious misfits, stronger model ranks the rest.
- 👍/👎 feedback from the digest; stored as Langfuse scores and in the database.
- Eval sets: (a) extraction — 100 offers with hand-checked fields; (b) ranking — my
  labelled offers. Both live in the private `job-radar-evals` repo, never in this one: the
  labels are personal, the offers may not be republishable (see "Source permission"), and an agent that can read
  the answer key learns to pass it instead of doing the task.
- Evals run in CI on prompt/model changes, safely: a workflow from `main` (not from the PR)
  reads the changed prompt files as data, checks out `job-radar-evals` and calls OpenRouter
  with the app's key from a GitHub Environment limited to `main`. It never runs code from the
  PR, and PRs from forks get no eval run. A PR that changes code and prompts together gets
  its eval run after Daniel has read the diff (manual dispatch).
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
- RAG over my own material: the CV (stored in Postgres since M1), project descriptions and
  notes. Project descriptions and notes live in Postgres (`owner_material`, #136) behind
  PrivateDataGuard, locked in production like the profile and CV.
- For a chosen offer: fit summary, talking points, optional cover letter.
- Every claim cites a source chunk from my material; ungrounded claims are removed.
- Eval: share of claims traceable to sources (target 100%), LLM-judge for relevance.

## Not doing
- No auto-applying or contacting recruiters on my behalf.
- No LinkedIn or any source that requires login or forbids automated access.
- No reading of pages that aren't job boards (arbitrary pages by URL), no boards behind a sign-in, and no
  getting around bot protection (CAPTCHAs, anti-bot challenges). Job boards added by their address are allowed
  (see Constraints → Source permission).
- No multi-user SaaS or billing before M4 is proven for me; the only account is the single
  owner, who signs in with Google.
- No mobile app; the digest is read in the web app.
- No model training or fine-tuning.
- No storing personal data about recruiters beyond what is in the public offer.

## Constraints
- Stack: .NET 10, ASP.NET Core, worker service, Microsoft Agent Framework (workflows),
  Postgres + pgvector, OpenTelemetry → Grafana and Langfuse. Built by the software factory.
- Hosting: Railway (see `docs/RAILWAY.md`): Postgres, the worker and the API, each in a
  `staging` and a `production` environment. Langfuse hosting: see open question 1.
- Ingestion cadence: at most a few times a day per source, polite rate limits, identifiable
  user agent; follow each source's terms as the owner verified them before enabling it.
- Source permission: the owner decides which sources the app reads and is responsible for it. Before
  enabling a source in `/sources`, the owner checks that its terms and robots.txt permit both **automated
  reading** and **storing** its offers (archive, RAG); being publicly reachable is not permission. A source
  that allows reading but not storing is not enabled. LinkedIn, any source that requires login and any
  source that forbids automated access stay excluded (see "Not doing"). A job board added by its address in
  `/sources` is allowed: at setup the app tries the board's public JSON API first, then an RSS/Atom feed, and
  reads its HTML listing pages only when the board has neither. The daily run may open an offer's own page once
  per new offer, within a cap per run. Still excluded: boards behind a sign-in, getting around bot protection
  (for example CAPTCHAs or anti-bot challenges), and pages that aren't job boards (arbitrary pages by URL).
- Privacy: my CV and profile never leave my infrastructure except in LLM calls; no CV data
  in logs or traces. Telemetry is content-free (exception types only, no framework values,
  parameters or bodies), and the `profile.md` redaction stays as a brake: tests prove a span
  built from my profile contains none of its text. Production private data (profile, CV,
  ratings) stays locked until the encryption idea ships; until then it is read and written only
  in local Development or in opted-in staging.
- Budget: LLM cost ≤ 30 USD/month for my single-user usage. Cost per 1,000 offers
  processed is tracked and reported.
- Model access (D6): all runtime LLM and embedding calls go through **OpenRouter**, one
  API key stored as a Railway variable (secret), never a personal chat/coding-tool login.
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
| Profile (free-text preferences, hard filters) and CV | Postgres on Railway (staging only while production private data stays locked until the encryption idea ships); locally the Development database | the public repo, logs, traces, issues, PRs |
| `profile.md` (legacy file profile, until the DB profile replaces it) | A file outside the repo (`Profile__Path`, see `docs/PROFILE.md`); locally in `private/` (git-ignored) | the public repo, logs, traces, issues, PRs |
| Project descriptions, notes (M4 material) | Postgres on Railway (`owner_material`, behind PrivateDataGuard; staging only while production private data stays locked until the encryption idea ships); locally the Development database | the public repo, logs, traces, issues, PRs |
| Eval answer keys and my labelled offers (👍/👎 ranking set, hand-checked extraction set, market-question answers) | Private repo `job-radar-evals`, no agent access | the public repo, agent sandboxes |
| Secrets (OpenRouter key, Langfuse keys, Google sign-in credentials, link-signing key, database password) | Railway variables only | the repo, logs, agent-visible files, agent sandboxes |
| The OpenRouter key the eval workflow uses | a GitHub Environment limited to `main` | the repo, PR workflows, agent sandboxes |
| Offer archive, feedback, embeddings | Postgres on Railway | the repo (tests use synthetic or public sample offers) |

- The profile and CV are read from Postgres. Only the legacy `profile.md` is read from a file,
  through a configured path (`Profile__Path`), never from a path inside the repo. Secrets come
  from configuration. Tests and examples use a fictional profile.
- Telemetry is content-free, and spans and logs redact `profile.md` content (see Constraints → Privacy).
## How the factory builds it
- Agents work in the `job-radar` Incus sandbox (factory ADR-011). They never hold the app's
  OpenRouter key or any production secret (factory ADR-005); their own model access is the
  factory's.
- Job boards are **not** on the sandbox allowlist. Ingestion and extraction are tested with
  recorded fixtures (synthetic, or only from sources whose terms allow storing and copying them; see "Source permission") and fake LLM
  clients; live calls happen only in the deployed app and in the eval workflow.
- Risk areas, always `risk:high`: database migrations, prompts (`**/Prompts/**`), PII
  redaction (`**/Redaction/**`), ingestion from external sources (`**/Ingestion/**`), CI and
  agent configuration.

## Quality bar
| Metric | Target |
| --- | --- |
| Extraction: salary fields exactly correct | ≥ 95% on the extraction eval set |
| Extraction: required skills F1 | ≥ 0.9 |
| Duplicate offers in a digest | 0 known duplicates |
| Ranking: precision of top 5 (my 👍 rate) | ≥ 60% after M2, tracked weekly |
| Market answers: every factual claim cites an offer or an SQL result | 100% |
| Application helper: claims traceable to my material | 100% |
| Digest available in the app by 07:00 (where publication is enabled) | ≥ 95% of days |
| LLM cost | within budget, alert at 80% |

Every bug fix starts with a failing test; every prompt change runs the eval sets in CI.

## Product decisions (2026-12-02)
| # | Decision |
| --- | --- |
| D2 | ~~Data sources are decided by the M0 research, done in a separate session; results go to `docs/DATA_SOURCES.md`.~~ Superseded (M1 offer sources, #171): the owner chooses sources in `/sources` after verifying that automated reading and storage are permitted (Constraints → Source permission); no wait for M0 or `docs/DATA_SOURCES.md`. |
| D3 | Observability and evals: **Langfuse** (traces, scores, datasets, experiments). |
| D4 | Prompt versions: **Langfuse prompt management**. The app caches prompts and falls back to a repo copy if Langfuse is unreachable; CI evals pin a prompt version. |
| D5 | Budget: 30 USD/month for LLM usage is accepted. Measure real cost in M1 and revisit. |
| D6 | Runtime model access through **OpenRouter** (chat + embeddings). Claude and Codex subscriptions are used for building (the factory), not by the running app. |
| D7 | Langfuse: **Cloud, Hobby plan, EU region**, its own project `job-radar`, separate from the factory's (factory ADR-015). Revisit if M0's unit estimate or real usage nears 50k units a month. |
| D8 | The repo is public; private material, ratings and eval sets live outside it ("Where private things live"). |
| D9 | The app's OpenRouter key is not the factory's and is never given to agents. |

## Open product questions
1. ~~Langfuse hosting~~: decided, D7.
2. After M4: keep it personal, or open it to other developers? Decide after using it for
   a month.
4. ~~Hosting the app~~: decided, Railway (`docs/RAILWAY.md`): the factory deploys staging
   then production there.
5. ~~Location and backup of `profile.md` and the M4 material~~: superseded; the profile and CV
   live in Postgres (M1), so they share the database's location and backups. The other M4 material
   (projects, notes) lives in Postgres too (`owner_material`, #136), behind PrivateDataGuard.

## Follow-up ideas (not in M1)
- CV tailoring, for an offer I rate 👍. In the app: the queue (#176), the CV history (#177) and the PDF
  download (#183). In progress: the job that writes each version (#181). Still ideas: gap questions and
  confirmed facts.
- Encryption of private data at rest; production private data stays locked until it ships.

## Blocked
- ~~Source settings (which job boards to read, in the app): blocked pending M0, until a source is
  cleared.~~ Superseded: source settings ship in `/sources` (M1 offer sources); the owner verifies each
  source's permission before enabling it (Constraints → Source permission).
