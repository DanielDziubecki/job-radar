# Design brief for #371

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This adds one quiet action to the board that is already approved. The tokens are exactly those of #356, the newest approved style, and nothing else on /sources changes. 'Run again' / 'Ponów' is the same mono, uppercase, pill-shaped `link-btn` as Edit and Remove. It sits **first** in `.source-actions`, so a row reads *run, edit, remove*: the action that gets the owner unstuck comes first, and the destructive one stays last.

The button has a single accent: its circular-arrow glyph is `--color-accent`. On hover it fills with `--color-accent-soft`, with `--color-accent-strong` text, which mirrors how Remove fills with `--color-stop-soft`. Green means run and red means remove, so the two ends of the row stay easy to tell apart without a loud primary button in every row. Focus uses the global `:focus-visible` ring (`--shadow-focus`).

## Screens
- **sources-run-again.html** (EN, 7 rows) shows every case of the rule. Rows that are failed, can't be read any more (`board_unreadable`), succeeded or never fetched show Run again, and so does the legacy RSS row, where it goes before Disable. A row with a pending request shows the existing Running… strip and **no** button. A disabled row has **no** button. A long source name wraps in the serif title while the action row stays intact. At 390 px the actions drop under the title and wrap, as they already do.
- **sources-requested-pl.html** (PL) is the page right after pressing Ponów. There is no success notice: the row itself turns into 'W toku… · Zlecono 23 gru 2026, 09:40 UTC' with the sweep, its Ponów disappears, and the board has `data-run-pending="true"`. The other rows keep Ponów.
- **sources-run-refused.html** (EN) shows a post for a disabled source. It uses the existing `.notice.notice-stop` with `role="alert"` and the alert glyph, under the lead, from its own property, so 'Nothing was saved.' never appears. Suggested text: EN 'This source is disabled, so no run was requested. Enable it first, then run it again.' / PL 'To źródło jest wyłączone, więc nie zlecono uruchomienia. Najpierw je włącz, potem ponów.'

## What the developer must keep
- Add exactly two rules to `src/JobRadar.Api/Styles/sources.css`: `.link-run svg { color: var(--color-accent) }` and `.link-run:hover { color: var(--color-accent-strong); border-color: var(--color-accent-soft); background: var(--color-accent-soft) }`. The button is `class="link-btn link-run"`.
- Use the inline SVG glyph from the mockup (a 16×16 open circle with an arrowhead at the top right, stroke 1.25, `aria-hidden`). The aria-label names the source.
- Order inside `.source-actions`: RunNow form, then Toggle (RSS) or Edit, then Delete. Render it only when `Enabled` and `RunRequestedAt` is null.
- Everything else (list, strips, notices, layout) is the approved style, unchanged. `site.css` and `sources.css` in the mockup copy the live styles only so the mockup can render on its own.

## References
The Awwwards searches found nothing that fit this screen, so the idea comes from the product's own approved pattern: the hover fill of Remove, mirrored in the accent colour.

### Screens

**Sources: Run again per row (EN)**: Rows that are failed, unreadable, succeeded or never fetched, plus a legacy RSS row, each with Run again. A pending row shows Running… and no button; a disabled row has no button; a long name wraps.

`mockup/sources-run-again.html`; screenshots `screens/sources-run-again-desktop.png`, `screens/sources-run-again-mobile.png`

**Źródła: po kliknięciu Ponów (PL)**: Right after the post: the row shows W toku… with the Zlecono time and no Ponów, the board has data-run-pending=true, and the other rows keep Ponów. Polish labels.

`mockup/sources-requested-pl.html`; screenshots `screens/sources-requested-pl-desktop.png`, `screens/sources-requested-pl-mobile.png`

**Sources: run refused for a disabled source (EN)**: A post for a disabled source is refused: a role=alert stop notice under the lead, with no 'Nothing was saved.'. The disabled row has no button; the enabled row keeps Run again.

`mockup/sources-run-refused.html`; screenshots `screens/sources-run-refused-desktop.png`, `screens/sources-run-refused-mobile.png`

