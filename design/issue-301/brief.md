# Design brief for #301

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This keeps the approved dark radar style. The tokens are **identical** to the newest set on main (#307/#309). Nothing about the look of /sources or /filters changes. #301 adds one state in two places: **the monthly allowance said no**. It should read as a calm, deliberate stop, not an error. The owner's text stays where it was and nothing moves. The visual language is borrowed from the app's own #297 allowance panel: a gauge glyph (an outer ring in `line-strong`, a thick inner ring and a stop square in `--color-stop`), a mono label naming the reason, a serif sentence saying what happened, and a dashed **receipt** line saying what did *not* happen (No model call · Not counted · Nothing saved).

## /sources: Check filter refused (AC1, AC2, AC6)
- The notice lives **inside #307's check region** (`#check-region`, `aria-live=polite`), right under the Check row, so it stands next to the filter on the full page and in the `_SourceCheck` fragment alike.
- `.check-status.check-allowance`: the same strip shape as the failed and timeout strips, so a swap doesn't move the form. It stays on the `field` background, not stop-soft, because it is not a failure. A 4px stop rule runs down its left edge. `role=status`, not alert.
- The rows are the gauge, the label `.check-allowance-label` (`Monthly allowance · not approved` / `· limit reached`), the serif title, one detail line and `ul.receipt`.
- **Not approved** (`sources-not-approved.html`, en): *Check filter isn't approved for this month.*
- **Limit reached** (`sources-limit-reached-pl.html`, pl, no sources, long name and long filter): *Miesięczny limit sprawdzeń filtra został wyczerpany.*
- Name, Website and Filter keep their values, with no reading and no hidden CheckedFilter/Criteria. The foot says *Nothing saved*. The usage aside gains one 'Allowance' fact. No count or remaining balance is shown (non-goal).

## /filters (AC7, AC8)
- **Refused CheckSentence** (`filters-check-refused.html`): a page notice `.notice.notice-allowance` with the same glyph, label, title and receipt. The edit form keeps the sentence and offers **Check again** and Cancel, with no confirm. A `.refused-note` under the textarea says the sentence is kept.
- **Confirm, partly out of allowance** (`filters-applied-limit-pl.html`): #294's split notice gets a third row type, `.notice-row-allowance` (dashed top, stop left rule, field fill, gauge). It names the source with the localized 'monthly limit reached or not approved' line. It is deliberately distinct from #294's board-step failure row (stop-soft fill, ! icon). In the per-source list, the source gets `li.held`: a square stop bullet and an ink-soft note with the reason in stop colour. A long source name wraps.

## Tokens
Unchanged. `--color-stop` appears only in the left rule, the gauge, the mono label and the receipt squares. Titles are `ink`, details are `ink-soft` on `field`/`surface` (AA). Spacing is `space-md`/`space-lg`, corners are `radius-md`.

## Keep exactly
The classes `check-allowance`, `check-allowance-label`, `allowance-mark`, `receipt`, `notice-allowance`, `notice-label`, `notice-row-allowance`, `held` and `refused-note`; `role=status` on the refused states; the strip inside `#check-region`; no confirm and no hidden fields when refused. Every string goes into the en and pl resx files. Fold the rules marked `#301` into `Styles/site.css`.

### Screens

**Sources: Check filter not approved**: AC1 and AC6: a refused check with no valid approval. The allowance strip sits in the check region next to the filter. Name, Website and Filter keep their values, with no reading or hidden fields, and the receipt says nothing was called or saved. English.

`mockup/sources-not-approved.html`; screenshots `screens/sources-not-approved-desktop.png`, `screens/sources-not-approved-mobile.png`

**Sources: monthly limit reached (Polish)**: AC2: the limit-reached variant in Polish, with no sources yet and a long name and filter that wrap, to show the longer pl strings in the same strip.

`mockup/sources-limit-reached-pl.html`; screenshots `screens/sources-limit-reached-pl-desktop.png`, `screens/sources-limit-reached-pl-mobile.png`

**Filters: sentence check refused**: AC7: CheckSentence with the limit reached. A page-level allowance notice, the edit form keeps the sentence with Check again and Cancel and no confirm, and the filter and its sources are unchanged. English.

`mockup/filters-check-refused.html`; screenshots `screens/filters-check-refused-desktop.png`, `screens/filters-check-refused-mobile.png`

**Filters: confirm saved, one source held by the limit (Polish)**: AC8: the confirm saved both sources. One got board fields; the second (long name) was saved without them because of the allowance, shown by a split-notice row and a list line distinct from #294's board-step failure.

`mockup/filters-applied-limit-pl.html`; screenshots `screens/filters-applied-limit-pl-desktop.png`, `screens/filters-applied-limit-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): On a dark dashboard a single ring glyph carries status quietly instead of a banner. Reused here, via the product's own #297 gauge, as the mark of a closed allowance.

