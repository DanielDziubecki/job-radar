# Design brief for #363

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This is the approved dark /sources style, with the tokens kept exactly as on main (design/issue-371, the same as #362). The ticket adds one option to the #362 'Add several boards' form, so it is built from parts the owner already knows: the #293 new-filter block (accent left rule, serif sentence field, 'Check filter' under it), the #307/#301 check strips and the #362 summary. The one new visual idea is the **fan**: a small accent pill reading '1 filter' joined by a hairline to one tick per pasted address. It shows 'checked once, shared by every board' without asking anyone to read a paragraph.

## Screens
- **sources-batch-new**: 'New filter' sits beside 'No filter' in the specials row, two columns on desktop and stacked on mobile. Its hint reads 'Checked once, shared by every board.' Below it: an optional name field whose placeholder is the default ('Shared filter'), with a hint saying an empty name is saved under that default; the sentence; and 'Check filter' with a hint saying it is one model call for the whole list. The fan is drawn in outline only (dashed, muted), with the tick count equal to the number of pasted addresses. The footer reads 'Check the filter before you set up the boards'.
- **sources-batch-checked**: the standard reading box (numbered criteria, aspect labels, 'Not saved yet'), with the fan drawn solid in accent at its foot. The caption says 'Saved as "<name>" and shared by all 5 boards. No board is checked again.' The hidden CheckedFilter/Criteria fields sit in the check region. The button becomes 'Check again' and the footer count reads 'Saves 1 filter · sets up 5 boards'.
- **sources-batch-changed** (filter_changed): the sentence field is aria-invalid. A red strip (`.check-refused`, same shape as #307's failed check) shows the existing FilterChanged text, a one-line reason and a dashed receipt: 'No filter saved · No board set up'. The panel label reads 'Nothing started'. `unchecked_filter` and `empty_sentence` use the same strip with their own existing texts.
- **sources-batch-limit-pl**: the #301 allowance strip, unchanged, inside the batch form, in Polish. No hidden fields are rendered. The receipt reads 'Bez wywołania modelu · Nic nie zapisano · Żaden portal nie ruszył'. 'Not approved' and 'check failed' are the same #301/#307 strips.
- **sources-batch-done-pl**: the #362 summary, unchanged. Each new source row's filter quote reads 'Wspólny filtr · <sentence>': the default name, shared by all five rows.

## For the developer
- Copy only the 'New in #363' block of mockup/sources.css into src/JobRadar.Api/Styles/sources.css; everything above it is already there.
- Show `.new-filter` only while the new choice is checked, with CSS `:has()` (`#batch-choice-new`), so no script is needed.
- The fan has as many ticks as the parsed address count (at most 20) and is decorative (`aria-hidden`); the caption carries the meaning.
- Keep the receipts listing what did not happen.
- Use tokens only. /filters needs no new design.

### Screens

**Batch form: New filter picked, not checked**: Five addresses pasted and 'New filter' chosen: an empty optional name with 'Shared filter' as placeholder, a sentence, 'Check filter', and the fan in outline waiting for the check.

`mockup/sources-batch-new.html`; screenshots `screens/sources-batch-new-desktop.png`, `screens/sources-batch-new-mobile.png`

**Batch form: filter checked once**: The reading with 4 criteria, the hidden CheckedFilter/Criteria fields and the solid fan: one filter shared by 5 boards. The footer reads 'Saves 1 filter · sets up 5 boards'.

`mockup/sources-batch-checked.html`; screenshots `screens/sources-batch-checked-desktop.png`, `screens/sources-batch-checked-mobile.png`

**Batch submit refused: filter changed**: The sentence was edited after the check: a red strip with the FilterChanged text and a receipt saying no filter was saved and no board set up. The same strip is used for unchecked_filter and empty_sentence.

`mockup/sources-batch-changed.html`; screenshots `screens/sources-batch-changed-desktop.png`, `screens/sources-batch-changed-mobile.png`

**Batch check refused by the allowance (Polish)**: Polish UI with the monthly limit used up: the #301 allowance strip in the batch form, no model call, no hidden criteria fields, and the default name 'Wspólny filtr' as placeholder.

`mockup/sources-batch-limit-pl.html`; screenshots `screens/sources-batch-limit-pl-desktop.png`, `screens/sources-batch-limit-pl-mobile.png`

**Batch finished with the shared filter (Polish)**: The #362 summary with all 5 added, and the new source rows each showing 'Wspólny filtr · <sentence>': one default-named filter shared by every board.

`mockup/sources-batch-done-pl.html`; screenshots `screens/sources-batch-done-pl-desktop.png`, `screens/sources-batch-done-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): A quiet dark control surface where one accent marks the one live connection. Used for the fan: a single accent line joining one filter to many boards.

