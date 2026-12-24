# Runbook: staging check of board setup on the owner's five boards

For the owner, after the staging deploy that contains the M1 board setup (#407–#411: reduced pages, embedded JSON,
step-by-step exploration, the dry read with corrections, plain-word refusals on `/sources`). It measures whether setup
finds offers on five key boards and what one setup costs against `Llm:Limits:BoardSetup`. Nothing is saved; the boards
and the model are called live with the app's key, so run it only by hand on the staging worker, never in CI.

## Steps

1. Note the date and the commit SHA of the `worker` deployment in staging (Railway dashboard, the deployment's commit).
2. Check the worker's settings as in [../INGESTION.md](../INGESTION.md), "The owner's boards with `board-check`",
   step 1: `Llm__ApiKey`, `Llm__Steps__BoardSetup__Model` and `Llm__Steps__Extraction__Model` are set, and
   `Llm__Limits__BoardSetup__MaxCalls` / `MaxUsd` are the defaults (30 / 0.20) or note the values used.
3. Open the worker shell ([railway.md](railway.md), "Where to run the commands") and run the check on the default
   data file, which holds these five boards among the others:
   ```bash
   railway ssh --service worker --environment staging
   cd /app
   dotnet JobRadar.Worker.dll board-check --max-usd 1
   ```
4. Copy the five boards' rows into the table below: `outcome`, `first_page_offers`, `calls` and `usd` (the totals of
   one setup, analyzer and test read together), and the `total` line. A board shown as `not_reached` goes into a
   second run with a higher `--max-usd`, or with `--file <path>` on a small data file written outside `src/` on the
   worker (for example `/tmp/five.json`, same format as `BoardCheck/boards.json`).
5. In the staging trace backend (Langfuse or Grafana), find each board's `board-setup` span of this run and copy its
   tags `jobradar.board_setup.calls` and `jobradar.board_setup.usd`: the analyzer's part only, without the test read.
   When the span can't be found, write `-` in both span columns and keep the board-check totals.
6. For each board that ended with `no_listing_found`, `plan_matched_nothing` or `no_offers`, open it in a normal
   browser. If it shows offers there, look at view-source: when the offers are neither in the HTML nor in embedded
   JSON (they appear only once JavaScript runs), write `yes` in "JavaScript only" with a short note; otherwise `no`
   with what you saw. For a board with a plan write `no`.
7. Fill "Cost cap" per board (see "Judging the cost cap") and write the closing section.

## Judging the cost cap

The caps per setup are `Llm:Limits:BoardSetup:MaxCalls` (30) and `Llm:Limits:BoardSetup:MaxUsd` (0.20 USD).

- **hit**: the outcome is `setup_cost_limit`.
- **near**: not hit, but total calls ≥ 24 or total USD ≥ 0.16 (80% of either cap).
- **no**: anything else.

## Results

Date: — · `worker` commit SHA: — · caps used: 30 calls / 0.20 USD

| Board | Outcome (`plan:<method>` or refusal code) | First-page offers in the test read | Setup calls (`board-setup` span) | Setup USD (`board-setup` span) | Total calls (with test read) | Total USD (with test read) | JavaScript only (headless browser: yes/no + note) | Cost cap (hit / near / no) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| https://justjoin.it | — | — | — | — | — | — | — | — |
| https://nofluffjobs.com | — | — | — | — | — | — | — | — |
| https://www.remotera.ai | — | — | — | — | — | — | — | — |
| https://www.wearedevelopers.com | — | — | — | — | — | — | — | — |
| https://remoteli.io | — | — | — | — | — | — | — | — |

`total` line of the run: —

## Cost cap: result for Daniel

Required. When any board's cost cap is **hit**, list each such board here with its measured total calls and USD
(and the span's setup part), so Daniel can decide on the caps in a later ticket. Also list boards that came **near**.
Otherwise write "No setup hit the cost cap."

—
