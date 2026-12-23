# Design brief for #294

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The sentence edit happens inside the /filters page from #292. It uses the same dark radar style and keeps the approved tokens from #292/#309 exactly, so the look is unchanged. The edit works like the /sources check and confirm (#240), so Daniel already knows the flow: type, **check**, read what the radar understood, then confirm. The new piece is an **impact panel** between the reading and the confirm button. Before anything is saved, it says who the edit reaches and what it costs.

## Hierarchy
- **Row action**: a new mono pill `Zmień zdanie / Change sentence` (link to `?edit={id}#edit`) sits before Rename and Remove.
- **Edit panel (step 1)**: the entry lifts onto the surface panel, as rename does in #292. It shows a mono label, a muted `Teraz: „…”` line with the current sentence, a serif textarea, a primary `Sprawdź zdanie` button, Cancel, and a hint that checking saves nothing. The Used-by strip stays visible under it.
- **Checked (step 2)**: an accent `Nie zapisano` tag, then `Było: „…”` and the textarea with a quiet `Check again` button. Next come the accent-bordered **reading** (numbered criteria with a mono aspect) and then the **impact panel**:
  - a serif title `Zmiana obejmie *2 źródła*`;
  - one row per source: display name, ring marker and its board kind in mono;
  - three facts: **Ocenione od nowa** (accent label, with a `kosztuje · wywołania modelu` pill): offers the next run fetches are judged with the new criteria. **Bez zmian**: offers stored earlier are not judged again and keep their verdicts. **Po zapisie**: each source gets its own board fields and shows 'Jeszcze nie pobrano'.
  - The footer counts what is saved and has the primary `Zatwierdź i zastosuj` button.
- **Unused filter**: the panel says no source uses it and that nothing is judged again or costs anything. There is no source list (AC7).

## After the save
- **Applied**: an accent status notice, then the filter with its new sentence and chips. In place of the Used-by strip, an `applied` list shows each source with the mono state `Jeszcze nie pobrano` and a note that it got the new criteria plus that board's fields (AC2).
- **Partial**: a split notice. The top part is accent (saved in the filter and 2 sources), the bottom part is stop-tinted and names the source whose board search fields could not be worked out. In the list, that source gets a stop ring and a stop note 'bez pól wyszukiwania tablicy' (AC3).
- **Check failed**: a stop notice 'Nic nie zapisano', the typed sentence kept with aria-invalid and a fixed `.field-error`, and no confirm (AC6). Blank or unchecked submissions (AC5) reuse this layout with their own fixed message.

## For the developer
- Fold `filters.css` into `Styles/site.css`. Its list rules are #292's unchanged. New classes: `.sentence`, `.was`, `.input-filter`, `.reading`, `.criteria`, `.impact`, `.reach`, `.effects`, `.cost-tag`, `.applied`, `.notice-split`.
- Tokens only. Source names come from the store at check time. The warning wording follows main as the spec says (only offers fetched next are judged); if #243 or M1-T6 changes that, reword the three `.effects` lines only.
- Hidden `CheckedSentence` and `Criteria` fields carry the stateless confirm.
- Pages written in Polish need Polish and English resx strings.

### Screens

**Filtry, zmiana zdania (krok 1)**: GET ?edit=1: the used filter lifted onto a panel with the current sentence, a serif textarea, Check sentence and Cancel, and the Used-by strip; nothing saved.

`mockup/filters-edit-pl.html`; screenshots `screens/filters-edit-pl-desktop.png`, `screens/filters-edit-pl-mobile.png`

**Filtry, zdanie sprawdzone (krok 2)**: After the check (AC1): the criteria read, both source names with board kinds, and the warning (next-run offers judged, costs model calls, earlier offers not judged again), then Confirm.

`mockup/filters-checked-pl.html`; screenshots `screens/filters-checked-pl-desktop.png`, `screens/filters-checked-pl-mobile.png`

**Filtry, zdanie zapisane**: After the confirm (AC2): a saved notice, the new sentence and chips, and each source listed with its board fields and 'Jeszcze nie pobrano'.

`mockup/filters-applied-pl.html`; screenshots `screens/filters-applied-pl-desktop.png`, `screens/filters-applied-pl-mobile.png`

**Filtry, zapisane z jednym źródłem bez pól tablicy**: AC3: everything saved, but one board step failed. A split notice names that source, and its row is marked as having criteria without board search fields.

`mockup/filters-applied-partial-pl.html`; screenshots `screens/filters-applied-partial-pl-desktop.png`, `screens/filters-applied-partial-pl-mobile.png`

**Filtry, sprawdzenie nieudane**: AC6 (layout also for AC5): a 'nothing saved' stop notice, the typed long sentence kept with a fixed field error, no confirm offered.

`mockup/filters-check-failed-pl.html`; screenshots `screens/filters-check-failed-pl-desktop.png`, `screens/filters-check-failed-pl-mobile.png`

**Filters, unused filter checked (English)**: AC7 in English: the check of a filter no source uses. The impact panel says no source uses it and nothing is judged again; Confirm and save.

`mockup/filters-checked-unused-en.html`; screenshots `screens/filters-checked-unused-en-desktop.png`, `screens/filters-checked-unused-en-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Quiet dark panels where status is a small mono label with a dot. That shaped the per-source 'Never fetched' state and the small cost pill, not a loud warning banner.
- [Gonski Data Lab](https://www.awwwards.com/sites/gonski-data-lab): Explaining a consequence as a few short labelled facts beside the data. That became the three-line 'judged again / unchanged / after save' list in the impact panel.

