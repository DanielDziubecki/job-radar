# Design brief for #424

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
No new look. This ticket adds one plain sentence to the existing /sources fetch strip. The tokens are exactly those of #372, the newest approved style on main, so the design can go on without a new approval round (ADR-098).

## What changes on the row
A row whose last result is Failed with `extraction_stopped` looks like any failed row today:
- the red-tinted `.fetch-failed` strip;
- the `dot-stop` label 'Last fetch failed' / 'Ostatnie pobranie nieudane';
- the time, pages scanned, offers read and **offers saved, which keep the counts ingestion wrote**;
- `Reason <code class="fetch-code">extraction_stopped</code>`.

After the reason comes the #356 `.fetch-note`, on its own line under a `stop-soft` hairline, in sans `font-size-small` and `ink`. In `_SourcesBoard.cshtml` this is one more `else if (reason == "extraction_stopped")` with `L["ReasonExtractionStopped"]`.

**Glyph:** a new 16 px inline SVG in `stop`, `aria-hidden`. It shows three dots (offers) running into a vertical bar (the stop): `<circle cx=2.75/6/9.25 cy=8 r=1.1 fill>` and `<path d="M13 3.5v9" stroke-width=1.5 round>`. It is told apart from the clock (timeout), the triangle (failed) and the stop square (cancelled). It stays red, not muted like run_cancelled: the owner didn't choose this, and offers are waiting.

No button is added. Run again / Ponów is already in the row.

## States shown
- `sources-extraction-stopped.html` (EN) has three rows:
  - a run-now that stopped, with a long wrapping board name, criteria chips and 30 offers saved;
  - a `run_now_timeout` row with its existing sentence, for contrast;
  - a successful source, untouched (a scheduled run whose offers weren't in the streak keeps Succeeded).
- `sources-extraction-stopped-pl.html` (PL) shows a scheduled run: source A is Failed with extraction_stopped and keeps its counts (48 read, 41 saved), and source B is still Succeeded. The longer Polish sentence wraps cleanly at 390 px.

## Copy (resx key `ReasonExtractionStopped`)
- EN: 'Extraction stopped early: too many offers in a row failed the same way. The remaining offers wait for the next run.'
- PL: 'Ekstrakcja zatrzymała się wcześniej: zbyt wiele ofert z rzędu nie powiodło się w ten sam sposób. Pozostałe oferty czekają na następne uruchomienie.'

The sentence contains no failure code, threshold or offer count.

## Developer must keep
- **No CSS change.** `.source .fetch .fetch-note` and `.fetch-note svg` already exist in `src/JobRadar.Api/Styles/sources.css`. The mockup CSS is a copy of the live styles, there only so the mockup renders on its own.
- Only the markup branch, the SVG above, and the two resx values.
- Tokens used: `--color-stop`, `--color-stop-soft`, `--color-ink`, `--font-sans`, `--font-size-small`, `--line-height-body`, `--space-xs`, `--space-sm`.
- The right-hand aside is page context only. Leave it unchanged.

## Inspiration
One Awwwards search, for status and monitoring sites, gave only loose matches that add nothing to this one line. None is listed as a reference. The direction is the product's own #356/#372 reason note.

### Screens

**Sources: extraction stopped early (English)**: A run-now row Failed with extraction_stopped, a long wrapping name and its counts kept, with the new sentence and glyph. A run_now_timeout row for contrast and an untouched successful row.

`mockup/sources-extraction-stopped.html`; screenshots `screens/sources-extraction-stopped-desktop.png`, `screens/sources-extraction-stopped-mobile.png`

**Źródła: ekstrakcja zatrzymana (Polish)**: Scheduled run: source A is Failed with extraction_stopped, keeps its read and saved counts and shows the Polish sentence. Source B, whose offers weren't in the streak, stays Succeeded.

`mockup/sources-extraction-stopped-pl.html`; screenshots `screens/sources-extraction-stopped-pl-desktop.png`, `screens/sources-extraction-stopped-pl-mobile.png`

