# Design brief for #372

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This adds one action to the approved /sources board. The tokens are exactly those of #370/#371 (the newest approved style), and nothing else on the page changes. The idea is that the way out of a run is always visible but never loud.

'Cancel / reset' ('Anuluj / zresetuj') is the same mono, uppercase, pill-shaped `link-btn` as Run again, Edit and Remove. It **takes Run again's place, first in `.source-actions`**, so a row reads *cancel, edit, remove* while it is busy and *run, edit, remove* when idle. One slot holds the run control and swaps between the two states.

## The button
- `class="link-btn link-cancel"`. Unlike the other link buttons it has a hairline outline at rest (`--color-line-strong`) and `--color-ink` text. That makes it the one thing to press in a busy row without a filled primary button.
- The glyph is a stop square inside a circle (16×16, stroke 1.25, `aria-hidden`), in `--color-ink-soft`. It is not red, because red is kept for Remove and the stalled strip. Hover: `--color-surface` fill, `--color-ink-soft` border.
- **Stalled row:** the `li` gets `source-stalled` (when `Model.IsStalled(source)`). The outline and glyph turn `--color-stop`, and hover fills with `--color-stop-soft`. A stuck run is where the button matters most.
- Focus uses the global `:focus-visible` ring (`--shadow-focus`). The aria-label names the source: 'Cancel or reset source run: {0}' / 'Anuluj lub zresetuj uruchomienie źródła: {0}'.
- It is shown when `RunRequestedAt` or `RunStage` is set, whatever `Enabled` is. The mockup shows it on a disabled stalled row. Run again then needs `Enabled && RunRequestedAt is null && RunStage is null`.

## The run_cancelled note
The run is recorded as Failed, so the strip stays the existing `fetch-failed` with `Reason run_cancelled`. Its reason line uses the #356 `fetch-note`, plus a modifier `fetch-note-cancelled` that makes the glyph (the same stop square) `--color-ink-soft` instead of stop-red. The owner chose this outcome, so the row should not look like an error. Suggested text: EN 'You cancelled this run before it finished. Offers it had already saved are kept. Run it again when you want a full read.' PL 'Anulowano to uruchomienie przed jego końcem. Oferty, które zdążyło zapisać, zostają. Ponów je, gdy zechcesz pełnego odczytu.'

## Screens
- **sources-cancel.html** (EN) shows the rows of AC1:
  - a requested row (Running…);
  - an active scheduled run (stage and counters, no request);
  - a stalled, disabled row with a long wrapping name and the red-outlined button;
  - a row cancelled earlier that shows run_cancelled and has Run again back;
  - an idle row with Run again only.
- **sources-cancelled-pl.html** (PL) is the page right after pressing Anuluj / zresetuj. There is no success notice: the row is idle again with Ponów and its earlier last result. A second row shows the worker's run_cancelled outcome, and a third row is still requested and keeps Anuluj / zresetuj. At 390 px the actions drop under the title and wrap, as they already do.

## What the developer must keep
Add exactly these rules to `src/JobRadar.Api/Styles/sources.css`: `.link-cancel`, `.link-cancel svg`, `.link-cancel:hover`, `.source-stalled .link-cancel` (plus its svg and hover), and `.fetch-note-cancelled svg`, as written in the mockup's `sources.css` under 'New in #372'. Everything above that line in the mockup CSS is a copy of the live styles, there only so the mockup renders on its own.

## References
The Awwwards search found nothing that fits this small control. The idea comes from the product's own pattern: the run/remove pill pair from #371, plus an outline at rest for the one action a busy row needs.

### Screens

**Sources: Cancel / reset on busy rows (EN)**: Requested, active (stage, no request) and stalled-and-disabled rows show Cancel / reset instead of Run again. A row cancelled earlier shows run_cancelled with Run again back. An idle row has Run again only. A long name wraps.

`mockup/sources-cancel.html`; screenshots `screens/sources-cancel-desktop.png`, `screens/sources-cancel-mobile.png`

**Źródła: po kliknięciu Anuluj / zresetuj (PL)**: Right after the cancel post: the row is idle with Ponów and its last result unchanged, with no notice. A second row shows the worker's run_cancelled note. A third row is still requested and keeps Anuluj / zresetuj. Polish labels.

`mockup/sources-cancelled-pl.html`; screenshots `screens/sources-cancelled-pl-desktop.png`, `screens/sources-cancelled-pl-mobile.png`

