# Design brief for #356

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
No new look. This ticket adds one quiet line to the existing /sources fetch strip. It keeps the newest approved tokens on main (#267/#309) exactly, so the design can go on without a new approval round (ADR-098).

## What changes on the row
A Failed row looks as it does today: the red-tinted `.fetch-failed` strip with the `dot-stop` label 'Last fetch failed' / 'Ostatnie pobranie nieudane', the time, '0 offers read' and `Reason <code class="fetch-code">…</code>`.

For `run_now_timeout` and `run_now_failed` only, a new `.fetch-note` span goes last inside that same `<p class="fetch fetch-failed">`:
- **Its own line:** `flex-basis: 100%`, with a `stop-soft` hairline above it.
- **Sans, not mono:** `font-size-small`, in `ink`. It reads as a plain-language explanation under the data fields, not as another code.
- **A small glyph:** a 16 px inline SVG in `stop`, a clock for the timeout and a warning triangle for the failure. It tells the two cases apart at a glance and is `aria-hidden`, because the sentence says everything.

No button is added. 'Run now' already lives in the editor, and the sentence just says to ask for a new run.

## States shown
- `sources-run-now-failed.html` (EN) has four rows: a long wrapping title with `run_now_timeout`, a source with `run_now_failed`, one with `source_failed` that renders as today without any sentence, and a successful fetch.
- `sources-run-now-failed-pl.html` shows the same reasons in Polish. The Polish sentences are longer and wrap cleanly at 390 px.

## Copy (resx keys `ReasonRunNowTimeout`, `ReasonRunNowFailed`)
- EN timeout: 'The run took longer than the run-now time limit and was stopped. Ask for a new run to try again.'
- EN failed: 'The run stopped on an unexpected error before it finished. Ask for a new run to try again.'
- PL timeout: 'Uruchomienie trwało dłużej niż limit czasu dla „Uruchom teraz” i zostało przerwane. Zleć nowe uruchomienie, by spróbować ponownie.'
- PL failed: 'Uruchomienie przerwał nieoczekiwany błąd, zanim się zakończyło. Zleć nowe uruchomienie, by spróbować ponownie.'

The sentences contain no exception text, no duration and no setting value.

## Developer must keep
- Add only the `.fetch-note` rule (and its `svg` rule) from `mockup/sources.css` ('New in #356') to `src/JobRadar.Api/Styles/sources.css`. Make the selector `.source .fetch .fetch-note`, so it beats the existing `.source .fetch > span { white-space: nowrap }`. Everything else in the mockup CSS is already in the app.
- Tokens only: `--color-stop`, `--color-stop-soft`, `--color-ink`, `--font-sans`, `--font-size-small`, `--line-height-body`, `--space-xs`, `--space-sm`, `--space-md`, `--space-hair`.
- The right-hand 'How a source works' panel is page context in the mockup only. Leave `Sources.resx` and the aside unchanged.

## Inspiration
I made one Awwwards search, for status and monitoring sites. It gave only one loose match: the uptime site Status Is UP. Its details add nothing to this direction, so it is not listed as a reference. The direction comes from the product's own approved #267 strip.

### Screens

**Sources: run-now timed out or failed (English)**: Board rows with run_now_timeout (long wrapping title) and run_now_failed, each with its sentence; a source_failed row unchanged with no sentence; a successful fetch for contrast.

`mockup/sources-run-now-failed.html`; screenshots `screens/sources-run-now-failed-desktop.png`, `screens/sources-run-now-failed-mobile.png`

**Źródła: run-now przerwany albo nieudany (Polish)**: The same reasons in Polish: 'Ostatnie pobranie nieudane', the code, and the longer Polish sentences wrapping; source_failed row unchanged.

`mockup/sources-run-now-failed-pl.html`; screenshots `screens/sources-run-now-failed-pl-desktop.png`, `screens/sources-run-now-failed-pl-mobile.png`

