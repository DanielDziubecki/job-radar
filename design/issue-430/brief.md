# Design brief for #430

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This adds one sentence to the approved /sources board. The tokens are exactly those of #372, the newest approved style, and nothing else on the page changes. The idea: **a spending limit that stopped a run is a brake that worked, not an error.** The row looks like a successful fetch, with one calm note under it that says the rest comes at the next run.

## The run_cost_limit note
- The fetch succeeded, so the strip stays the green-labelled `fetch-ok` strip (Last fetch, time, pages, offers read and saved), with its counts unchanged.
- Under it is the #356 `fetch-note` sentence with a new modifier, `fetch-note-limit`. Its top hairline is `--color-line-strong` instead of stop-soft, and its glyph is a small gauge whose needle sits at the end of the dial (16×16, stroke 1.25, `aria-hidden`), in `--color-ink-soft`. No red, no `Reason` code: `run_cost_limit` is an internal marker, and the sentence says it in plain words.
- EN: 'This run stopped at its spending limit. The offers it didn't read will be read at the next run.' PL: 'To uruchomienie zatrzymało się na limicie kosztów. Oferty, których nie odczytało, zostaną odczytane przy następnym uruchomieniu.' (AC10, AC11)
- It shows whenever `FailureReason == run_cost_limit` in the 'Last fetch' branch, on a Succeeded row too. Put it in **its own `@if` next to the existing `failed && FailureReason` block** and leave the existing notes as they are, so the merge with #431 stays simple. A row that is running (stage or request) shows the live strip instead, as today.

## Screens
- **sources-cost-limit.html** (EN): two sources from the same stopped run carry the note (one has a long name that wraps). One source from that run had nothing left to read and shows a plain Last fetch. A fourth row is in a run-now (Running…, Cancel / reset), where no note shows.
- **sources-cost-limit-pl.html** (PL): one row stopped at the limit. One row was read in full by the next run, so its marker is cleared and the note is gone (AC12). A `run_now_timeout` row keeps its red note, to show the neutral limit note next to a real failure.
- At 390 px the note wraps under the counters across the full strip width, and the actions drop under the title, as they already do.

## What the developer must keep
Add exactly the rules under 'New in #430' in the mockup's `sources.css` (`.source .fetch .fetch-note-limit` and `.fetch-note-limit svg`) to `src/JobRadar.Api/Styles/sources.css`. Keep the gauge SVG paths as in the mockup and the `ReasonRunCostLimit` texts above. Everything above that line in the mockup CSS is a copy of the live styles, there only so the mockup renders on its own.

## References
The Awwwards searches found nothing that fits a one-line status note. The idea comes from the product's own `fetch-note` pattern (#356, #372), with neutral colour for an outcome that is not a failure.

### Screens

**Sources: run stopped at its spending limit (EN)**: Two sources of a run stopped at its limit show a successful Last fetch plus the neutral limit sentence; one source of the same run with nothing unread shows no note; a run-now row shows the live strip.

`mockup/sources-cost-limit.html`; screenshots `screens/sources-cost-limit-desktop.png`, `screens/sources-cost-limit-mobile.png`

**Źródła: limit kosztów (PL)**: Polish sentence on a stopped row; a row read in full by the next run with the marker cleared (AC12); a run_now_timeout row with its red note for contrast.

`mockup/sources-cost-limit-pl.html`; screenshots `screens/sources-cost-limit-pl-desktop.png`, `screens/sources-cost-limit-pl-mobile.png`

