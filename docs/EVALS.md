# Evals in CI: the Environment, secrets, datasets and the M2 exit checklist

The extraction and ranking evals (`eval extraction`, `eval ranking`, see `src/JobRadar.Worker/Evals/`) run in CI
against the owner's private datasets. Two workflows run them, both from **main's** code: they check out and build
main, read the PR's prompt files and model pins only as data through the GitHub API, and never check out, build or
run the PR's tree. Their logic is the trusted helper `scripts/eval-workflow.py` (tests:
`tests/JobRadar.Api.Tests/Scripts/EvalWorkflowTests*.cs`). The market-question eval (`eval-market`) is run by hand,
see `docs/MARKET_EVAL.md`.

Datasets and credentials never enter this repository, an issue, a PR or an agent sandbox. They live only in the
private `job-radar-evals` repository and in the GitHub Environment below.

## GitHub Environment

- Name: `evals`, in this repository's Settings → Environments.
- Deployment branches: **selected branches, `main` only**. A job that names the Environment from any other ref gets
  no secret.
- No required reviewers are needed: the manual workflow is dispatched by Daniel himself, and the automatic one runs
  only for prompt-only or model-only PRs that the helper classified as eligible.

## Secrets

Set as Environment secrets of `evals` (Settings → Environments → `evals` → Environment secrets). Names only; the
values are never written down anywhere else.

| Secret | What it is | Given to |
| --- | --- | --- |
| `EVAL_OPENROUTER_API_KEY` | The app's OpenRouter key (or a separate eval key with a spending limit) | the eval runners only, as `Llm__ApiKey` |
| `EVALS_REPO_TOKEN` | A fine-grained token with read-only *Contents* on `job-radar-evals` and nothing else | `actions/checkout` of `job-radar-evals` only |

The job's own `GITHUB_TOKEN` (with `pull-requests: write`) posts the comment; the helper keeps `Llm__ApiKey` away
from `gh` and the GitHub token away from the runners.

## Dataset layout

The workflows check out `job-radar-evals` (its default branch) into a directory outside this repository's tree and
pass these paths to the runners:

```text
job-radar-evals/
  extraction/        # eval extraction --dataset: every *.jsonl file, one case per line
    *.jsonl          # {"id", "payload", "expected": {"salaryRanges": [...], "requiredSkills": [...]}}
  ranking/           # eval ranking --dataset: every *.jsonl file, one case per line
    *.jsonl          # {"id", "label": "up" | "down", "payload", "offer": {typed offer fields}}
    profile.md       # eval ranking --profile: the owner's profile in the profile.md format (docs/PROFILE.md)
  market/            # eval-market only (docs/MARKET_EVAL.md), not used by the workflows
```

Blank lines are skipped; files are read in ordinal order; an invalid line refuses the whole run (exit 2) before any
model call. The exact fields are what `EvalExtractionCommand` and `EvalRankingCommand` parse.

## When each workflow runs

- `.github/workflows/eval.yml` (automatic, #122): on a same-repo PR that changes **only** prompt files under
  `**/Prompts/**` and/or the model pins in `src/JobRadar.Worker/Evals/eval-config.json`. A PR that changes anything
  else as well gets a "skipped" comment pointing to the manual workflow. Fork PRs never get an eval run.
- `.github/workflows/eval-dispatch.yml` (manual, #123): for a PR that changes code **and** prompts or models. Daniel
  reads the diff first, then runs it from the Actions tab on `main` with two inputs:
  - `pr_number`: the PR's number (digits only);
  - `sha`: the full 40-character head commit he reviewed (`git rev-parse HEAD` on the PR branch, or the PR's
    Commits tab).

The manual run refuses, before any secret is used or `job-radar-evals` is checked out: a malformed input, a PR that
does not exist or is closed, a fork PR, a head that is no longer `sha` (push → review again → dispatch again), a
prompt file missing at main's configured path (`refused=pinned_prompt_not_regular_file (<path>)`: a PR that moves or
renames a prompt can't be evaluated until main's `eval-config.json` names the new path), and an invalid model pin.
Thresholds, pipeline values and prompt paths always come from main's `eval-config.json`; from the PR only the
`models` values and the prompt files at main's paths are used. It checks the head again before commenting: if it
moved during the run, no metrics are posted and the run fails.

Both workflows post one comment with only counts, rates, model slugs, cost and each runner's status, never case
content. Metrics are posted even when a runner exits 1 (below threshold) or 3 (operational failure), and the run
still ends **failed** whenever either runner exits nonzero.

### Checking the manual workflow after it lands on main

1. Dispatch it for a same-repo PR that changes code and a prompt, at its head SHA: one metrics comment appears; the
   run is failed if a runner failed.
2. Push a commit to that PR and dispatch with the old SHA: refused, `head_moved`, no comment.
3. Dispatch with a fork PR's number and head SHA: refused, `fork_pr`.
4. Dispatch for a PR whose `eval-config.json` has a bad model slug: refused, `config_invalid_model`.

## M2 exit checklist

M2 is not complete until every box is ticked:

- [ ] Daniel has put both private datasets in `job-radar-evals`: the hand-checked extraction set (`extraction/`) and
      his labelled 👍/👎 ranking set with its profile (`ranking/`).
- [ ] The `evals` Environment exists with the `main`-only branch rule and both secrets set.
- [ ] Staging has the opt-in prefilter and cascade on: `Ranking:PrefilterTopN` > 0 (`Ranking__PrefilterTopN`) and
      `Ranking:Cascade:Enabled` = true (`Ranking__Cascade__Enabled`), see `docs/RAILWAY.md`.
- [ ] One trusted CI eval run (eval.yml or eval-dispatch.yml, from main) against both real sets has **passed**, and its
      metrics comment is linked here or in the milestone issue.
