# Design brief for #293

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The approved dark radar style of /sources (#234/#307) stays, and **the tokens are exactly those of #307/#309**. The look doesn't change. The new piece is a **Filter** fieldset between Name and the switches. It is one radio group, `FilterChoice`, laid out as cards:

- **Saved filters · N** (mono label with a hairline). One card per saved filter, in `ListAsync` order. Each card has a serif name and a mono line below: `Used by Fictional JJIT, …`, or an italic *Not used by any source*. This is how two filters with the same name are told apart, and a long name wraps.
- **New filter** and **No filter**: two smaller sans cards side by side (stacked at 390 px), each with an icon (+ and a struck circle) and a one-line hint.
- The chosen card turns accent-soft with an accent border and a filled ring. Focus uses `shadow-focus`.

## States
- **Add** (`sources-add`): 'New filter' is preselected (AC1). An indented block with an accent left rule holds the **Filter name** field, prefilled from the source name with the hint 'Taken from the source's name', then the serif sentence and **Check filter** with the #307 check region.
- **New filter checked** (`sources-new-checked`): the approved reading box, with no board fields. A dashed `reading-note` says the source adds justjoin.it's own fields on save and the saved filter keeps none. The footer counts '1 filter and 1 source'.
- **Pick a saved filter** (`sources-pick-saved`): the picked card expands a read-only preview with the sentence quote and the criteria chips, so there is nothing to check. A `picked-note` says No Fluff Jobs' fields are added to this source's copy only (AC4).
- **Saved with fallback** (`sources-saved-fallback`): a split notice, the #294 pattern. The accent row says the source was saved. The stop row says the board's search fields couldn't be worked out and its **offers are judged after the fetch** (AC5). The new filter now lists both of its users.
- **Edit, Polish** (`sources-edit-pl`): filter A is preselected and its note says that keeping the same filter and board keeps the history (AC9). A source with 'No filter' shows 'Bez filtra'.
- **Refused** (`sources-refused`): a stop notice, and the fixed `.field-error` on Filter name and on the sentence (AC10). The text is kept.

## For the developer
- Fold the rules marked `#293` in `mockup/sources.css` into `Styles/site.css`. New classes: `.filter-choice`, `.choice-group`, `.choice-list`, `.choice-specials`, `.choice`, `.choice-card`, `.choice-ring`, `.choice-name`, `.choice-users`, `.choice-preview`, `.new-filter`, `.picked-note`, `.reading-note`, `.notice-split`.
- The New-filter block is always rendered and is hidden by `:has(#choice-new:not(:checked))`, so it works without script. Keep `id="choice-new"`. sources-check.js should run only while New filter is checked.
- The radio inputs cover their whole card (opacity 0) so the label stays the click target. Tokens only.
- All new strings go into both resx files (en and pl).

### Screens

**Add source: filter choice**: AC1/AC2: two saved filters (one used by Fictional JJIT, one unused, with a long wrapping name), then New filter (preselected, name prefilled 'Remote .NET', empty sentence) and No filter.

`mockup/sources-add.html`; screenshots `screens/sources-add-desktop.png`, `screens/sources-add-mobile.png`

**New filter checked**: AC2/AC3: after the no-board check. Filter name changed to 'My remote filter', 5 criteria without board fields, a note that board fields are added per source on save, and Confirm and save.

`mockup/sources-new-checked.html`; screenshots `screens/sources-new-checked-desktop.png`, `screens/sources-new-checked-mobile.png`

**Second source picks the saved filter**: AC4: a No Fluff Jobs source picks 'My remote filter'. The card shows its sentence and criteria read-only, and a note says only this source's copy gets the board fields.

`mockup/sources-pick-saved.html`; screenshots `screens/sources-pick-saved-desktop.png`, `screens/sources-pick-saved-mobile.png`

**Saved, board step fell back**: AC5: a split notice (saved, plus 'offers are judged after the fetch'). The list shows three sources, two of them using the same filter; the filter card lists both users.

`mockup/sources-saved-fallback.html`; screenshots `screens/sources-saved-fallback-desktop.png`, `screens/sources-saved-fallback-mobile.png`

**Edytuj źródło (Polish)**: AC9/AC12: editing a source with saved filter A preselected, all new strings in Polish, and a note that the same filter and board keep the history. Another source shows 'Bez filtra'.

`mockup/sources-edit-pl.html`; screenshots `screens/sources-edit-pl-desktop.png`, `screens/sources-edit-pl-mobile.png`

**Save refused**: AC10: a blank filter name and an unchecked sentence. Stop notice, fixed field errors, typed values kept, nothing saved. The source name is long and wraps.

`mockup/sources-refused.html`; screenshots `screens/sources-refused-desktop.png`, `screens/sources-refused-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Quiet dark cards where only the active choice gets the accent. Here the picked filter card glows and the rest stay muted, and who uses a filter is a small mono line, not a badge.

