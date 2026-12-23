# Design brief for #352

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The approved dark radar style of /sources (#234/#293/#307) stays, and **the tokens are exactly those of #309**, the newest on main. Nothing new in the look. The change is about hierarchy: on a new source, **Job board (by address)** is the checked Website, and its setup button becomes the form's one confident action. It is an accent pill at the end of the footer with a small radar-sweep icon, the only icon on a primary button in the app. Before, it was a quiet button hidden in the filter row.

## Screens
- **New board** (`sources-board-new`, AC1–AC4): Board checked, Name, then the Board address row (mono). Then the #293 filter choice, unchanged: two saved filters (one with a long wrapping name), with 'New filter' preselected and 'No filter'. The New-filter block holds Filter name and the sentence. Its 'Check filter' row is hidden while Board is checked, because the setup button replaces it. The footer starts with a full-width dashed **setup hint** (SetUpHint), then 'A board is saved only after its test read' and the primary **Set up and test-read** (`formaction=/sources?handler=Check`).
- **Saved filter, Polish** (`sources-board-saved-pl`, AC3/AC4/AC9): a saved filter is picked, so its read-only preview opens and .new-filter is hidden. **Ustaw i odczytaj próbnie** is still visible, because it lives in .form-actions, outside .new-filter. A long URL with a query string stays on one line in mono.
- **Refused** (`sources-board-refused`, AC8): 'No filter' is checked and the dashed stop refusal box (#266) sits under the filter choice. The footer says 'Nothing saved', with Cancel and the primary **Set up again** (redo-arrow icon, SetUpAgain plus SetUpAgainHint).
- **Edit justjoin.it** (`sources-edit-site`, AC5): the source's Website and saved filter are checked. The CSS hides the setup button and its hint, so **Save changes** (btn-add) is the only primary button.
- The preview state ('Confirm and save' as the only primary, AC7) and the editing-board 'Work it out again' state (AC6) keep the approved #266/#272 markup, so they have no new pages.

## For the developer
- Fold only the rules marked `#352` in `mockup/sources.css` into `Styles/sources.css`. New classes: `.btn-setup` and `.setup-hint`.
- In .form-actions, render the setup button **before** `.btn-add`: `class="btn btn-primary btn-setup"`, `type=submit`, `formaction=/sources?handler=Check`, `aria-describedby="setup-hint"`. The first submit button then starts the setup when the owner presses Enter on a Board form. Its hint gets its own `id="setup-hint"`, never `filter-hint`, so ids don't clash.
- Visibility is CSS only, with no script. `.btn-setup` and `.setup-hint` are hidden while a non-Board Website is checked. `.new-filter .check-row` is hidden while Board is checked. The existing Board rules for `.btn-add` and `.count-site`, and the `#choice-new:not(:checked) .new-filter` rule, must never match `.btn-setup`.
- No new resx keys: SetUpBoard, SetUpAgain, SetUpHint and SetUpAgainHint are reused. Tokens only, via `var(--…)`.

### Screens

**Add source: Board by default**: AC1–AC4: GET /sources with Board checked, address row, two saved filters plus New filter (preselected) and No filter, setup hint and the primary 'Set up and test-read' in .form-actions.

`mockup/sources-board-new.html`; screenshots `screens/sources-board-new-desktop.png`, `screens/sources-board-new-mobile.png`

**Dodaj źródło: zapisany filtr (Polish)**: AC3/AC4/AC9: Board with a saved filter picked. .new-filter is hidden and 'Ustaw i odczytaj próbnie' stays visible, with 'Nowy filtr' and 'Bez filtra' and a long address.

`mockup/sources-board-saved-pl.html`; screenshots `screens/sources-board-saved-pl-desktop.png`, `screens/sources-board-saved-pl-mobile.png`

**Board refused, set up again**: AC8: refusal box after a setup with 'No filter' checked. 'Nothing saved', Cancel, and the primary 'Set up again' posting to /sources?handler=Check.

`mockup/sources-board-refused.html`; screenshots `screens/sources-board-refused-desktop.png`, `screens/sources-board-refused-mobile.png`

**Edit a justjoin.it source**: AC5/AC4: editing a saved justjoin.it source with its saved filter preselected. The CSS hides the setup button, so 'Save changes' (btn-add) is the only primary button.

`mockup/sources-edit-site.html`; screenshots `screens/sources-edit-site-desktop.png`, `screens/sources-edit-site-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Quiet dark surfaces where only one control carries the accent. Here the one accent pill in the footer is always the next step, and the hint above it is a muted dashed strip, not a second call to action.

