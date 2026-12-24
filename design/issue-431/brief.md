# Design brief for #431

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This adds one line to the approved /sources board. The tokens are exactly those of #372, the newest approved style, and nothing else on the page changes. The idea is to give the good news inside the bad news. The run timed out, so the strip stays the existing red `fetch-failed`. What the run did finish is shown in the accent green: work that is saved and will not be paid for again.

## The new line
- Inside the same `p.fetch`, right after `Reason run_now_timeout` and before the existing `ReasonRunNowTimeout` note, add `span.fetch-resume`. It is a full-width row with the same hairline top rule (`--color-stop-soft`) and sans `--font-size-small` text as the #356 `fetch-note`, so the strip reads: facts, code, progress, explanation.
- Its content is `span.fetch-resume-text`: a 16px glyph (a quarter-filled circle, `aria-hidden`, `--color-accent`) and the sentence. The two counts are `<strong>` in `--color-accent-strong`, bold, tabular figures.
- After the text there is a thin `<progress value=done max=total aria-hidden=true>`: `--space-xs` tall, `--color-line-strong` track, `--color-accent` fill, at most `--space-label` wide. It is decoration only; the sentence carries the meaning. At 390 px it drops onto its own line under the sentence.
- Text (resx `TimeoutProgress_Zero/_One/_Few/_Many`, {0}=done, {1}=total, plural chosen by total). EN: `<strong>{0}</strong> of <strong>{1}</strong> offers read, the rest at the next run`. PL: `<strong>{0}</strong> z <strong>{1}</strong> ofert przeczytanych, reszta przy następnym uruchomieniu`. In _One the PL text is `z {1} oferty przeczytanej`. In _Few and _Many it is `ofert przeczytanych`, because after 'z' Polish always takes the genitive.
- Show it only when total > 0 and done < total. Otherwise the row is exactly as on main.

## Screens
- **sources-timeout.html** (EN) has four rows. The first timed out at 160 of 382, with a long wrapping name and four chips. The second timed out with no raw offers and has no line. The third failed with `run_now_failed` and the fourth succeeded; both look as on main.
- **sources-timeout-pl.html** (PL) has a large board at 160 z 382, the AC4 shape at 3 z 5, and a `run_cancelled` row (#372) with no line.

## What the developer must keep
Add to `src/JobRadar.Api/Styles/sources.css` exactly the rules under 'New in #431' in the mockup's `sources.css`: `.fetch-resume`, `.fetch-resume-text` and its svg, `.fetch-resume strong`, the `progress` rules, and the 720px media rule. Everything above that line is a copy of the live styles, there only so the mockup renders on its own. Keep the glyph colour, the strong counts and the order code → progress → note.

## References
The Awwwards search found nothing that fits this one-line status. The idea comes from the product's own patterns: the #370 progress bar and the #356 note row.

### Screens

**Sources: timed-out run shows how far it got (EN)**: A run_now_timeout row with '160 of 382 offers read, the rest at the next run' and a small accent bar (long wrapping name). A zero-offer timeout row, a run_now_failed row and a Succeeded row all look as on main.

`mockup/sources-timeout.html`; screenshots `screens/sources-timeout-desktop.png`, `screens/sources-timeout-mobile.png`

**Źródła: przerwane uruchomienie z postępem (PL)**: Polish rows: '160 z 382 ofert przeczytanych, reszta przy następnym uruchomieniu' and the AC4 shape '3 z 5'. A run_cancelled row has no counts line.

`mockup/sources-timeout-pl.html`; screenshots `screens/sources-timeout-pl-desktop.png`, `screens/sources-timeout-pl-mobile.png`

