# Design brief for #292

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
/filters is a sibling of /sources. It uses the same dark radar style, and each saved filter gets the same entry anatomy as a source, so reading it takes no learning. The design keeps the approved tokens from #267 exactly, so no new look needs approval.

## Hierarchy
- **Header**: eyebrow, then a serif display headline ("Jedno zdanie, *wiele źródeł.*") and a lead that links to /sources.
- **Eyebrow**: shows counts, for example `Filtry · 3 zapisane · 2 w użyciu`. It turns to the stop colour when a name is rejected or a remove is refused.
- **Board**: a board head with a hairline rule, then one entry per filter:
  - mono ordinal (`F01`) and a usage state (accent `2 źródła`, or muted `Nieużywany`);
  - serif name;
  - the sentence as an italic quote with a left rule;
  - criteria chips;
  - a **Używają / Used by** strip on the field colour that lists the source display names, each with an accent ring.
- **Unused filter**: the strip is dashed and reads "Żadne źródło nie używa tego filtra."
- **Actions**: Zmień nazwę (a link to `?rename={id}#rename`) and Usuń (a POST form with antiforgery). They are the mono pill buttons of /sources, top right, and wrap under the entry on mobile.
- **Aside**: "Jak działa filtr" explains the four rules: filter, rename changes only the name, remove only when unused, new filters come from /sources.

## States
- **filters-pl**: three filters, one with a long name and long source names that wrap.
- **filters-rename-pl**: the entry being renamed lifts onto a surface panel with a shadow. A serif input replaces the name. It has the hint "only the name changes", a 100-character limit note, then Zapisz nazwę (primary) and Anuluj (quiet link to /filters).
- **filters-rename-rejected-pl**: a stop notice "Nic nie zapisano.", a fixed `.field-error` under the input with aria-invalid, and an **empty** input, because an overlong name is never echoed (AC5).
- **filters-refused-pl**: a stop notice names both sources and points to /sources. The refused entry gets a stop edge on the left, a stop-tinted Used-by strip and the state `W użyciu · 2 źródła`.
- **filters-removed-en**: the English texts, with an accent status notice "Filter removed."
- **filters-empty-pl**: a dashed panel with a radar glyph, a serif title, one line on how filters are born, and a primary button to /sources (AC2).

The nav has `Filtry`/`Filters` right after Sources, with aria-current.

## For the developer
- Fold `filters.css` into `Styles/site.css`. The `site.css` here only mirrors the existing app styles.
- Use tokens only, keep the class names, and reuse `.notice`, `.field`, `.field-error`, `.btn` and `.link-btn`.
- Each aria-label on the actions names the filter.
- The rename input carries `maxlength` and the real limit from #290.
- The refusal notice lists the source names from the store, never from the request.

### Screens

**Filtry (lista)**: Three saved filters in Polish: one used by two sources, one with a long name and three sources, and one unused, each with rename and remove (AC1, AC3).

`mockup/filters-pl.html`; screenshots `screens/filters-pl-desktop.png`, `screens/filters-pl-mobile.png`

**Filtry, zmiana nazwy**: GET ?rename=1: the entry is lifted onto a panel with the name input, the 'only the name changes' hint, Save and Cancel (AC4).

`mockup/filters-rename-pl.html`; screenshots `screens/filters-rename-pl-desktop.png`, `screens/filters-rename-pl-mobile.png`

**Filtry, nazwa odrzucona**: Overlong name posted: 'Nothing was saved' notice, a fixed error under the field, and the input left empty so the value isn't echoed (AC5).

`mockup/filters-rename-rejected-pl.html`; screenshots `screens/filters-rename-rejected-pl-desktop.png`, `screens/filters-rename-rejected-pl-mobile.png`

**Filtry, usunięcie odmówione**: Remove of a used filter refused: a stop notice naming both sources and the refused entry marked with a stop edge (AC6).

`mockup/filters-refused-pl.html`; screenshots `screens/filters-refused-pl-desktop.png`, `screens/filters-refused-pl-mobile.png`

**Filters, removed (English)**: After removing an unused filter, in English: a removed notice and the remaining filter (AC7, AC13).

`mockup/filters-removed-en.html`; screenshots `screens/filters-removed-en-desktop.png`, `screens/filters-removed-en-mobile.png`

**Filtry, pusto**: No saved filters: an empty panel saying filters are made on /sources, with a primary link there (AC2).

`mockup/filters-empty-pl.html`; screenshots `screens/filters-empty-pl-desktop.png`, `screens/filters-empty-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Quiet dark rows where status shows as small mono labels and dots, not as heavy colour blocks. That is why the usage state sits as a small line above each filter.
- [The F-List 2026](https://www.awwwards.com/sites/the-f-list-2026): Showing relationships as plain, scannable lists of names under each item. That gave the 'Used by' strip of source names under each filter.

