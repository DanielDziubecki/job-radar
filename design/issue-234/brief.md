# Design brief for #234

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This ticket translates the page. It does not redesign it. Every token is identical to `design/issue-245/tokens.json` (the newest approved style, the same as #229, #233, #235 and #240). The layout is the approved #240 /sources: the owner's sentence as a serif quote, the radar's reading as a numbered list, chips on rows and the Running… sweep. The pages are shown in Polish with the #229 two-row top bar and PL pressed. The work is the copy, Polish plurals, pl-PL dates and numbers, and checking that the longer Polish labels ('Ostatnie pobranie nieudane', 'Odczyt przy najbliższym codziennym przebiegu') still fit at 1440 and 390 px.

## Screens
- **sources-pl**: the board after a save with Run now. It shows 'Zapisano i uruchomiono.', the eyebrow 'Źródła · włączone: 4 z 5' and five rows in every fetch state: W toku… (Zlecono 22 gru 2026, 09:14 UTC), Ostatnie pobranie nieudane with `http-status-429`, Ostatnie pobranie, Jeszcze nie pobrano, and a disabled legacy RSS row ('· starsze źródło, bez edycji', Włącz/Usuń). Names, URLs, filters and the English criteria chips stay exactly as stored. That includes 'Fictional English feed & co' and 'Zażółć gęślą jaźń'.
- **sources-empty-pl**: the h1 'Skieruj radar *na portal z ofertami.*', 'Twoje źródła · 0', the dashed empty box 'Jeszcze nie masz źródeł.' and the add form ('Do 100 znaków', Sprawdź filtr, Włączone, Uruchom teraz, Dodaj źródło).
- **sources-checked-pl**: 'Krok 2 z 2 · potwierdź', 'Radar odczytał *3 kryteria*', the aspect labels Tryb pracy / Umowa / Minimalna stawka, 'Nie do użycia · 1 fragment' with Polish „…” quotes, Sprawdź ponownie, Anuluj, Potwierdź i zapisz.
- **sources-check-failed-pl**: the 'Nie udało się sprawdzić filtra.' notice, the 'Nie sprawdzono' eyebrow, values kept, nothing saved.
- **sources-rejected-pl**: the 'Nie zapisano' eyebrow and 'Nic nie zostało zapisane.', filter_too_long with 'Wysłano 2 001 z 2 000 dozwolonych znaków' (non-breaking space), plus the run_now_disabled error.
- **sources-edit-pl**: 'Edytuj źródło', the tag 'Ostatni zapis 2 sty 2031', stored Name and Filter values, 'Zmiana filtra zeruje historię pobrań', Anuluj / Zapisz zmiany, and a row date '2 sty 2031, 03:04 UTC'.

## Copy rules the developer must keep
- **Plurals through DigestCountFormat.Category**: offers read 1 'przeczytana oferta', 2–4 'przeczytane oferty', 0 and 5+ 'przeczytanych ofert'; criteria '1 kryterium / 3 kryteria / 5 kryteriów'; parts '1 fragment / 2 fragmenty / 5 fragmentów'.
- **The enabled count and the footer count avoid plurals**: 'włączone: N z M' and 'Zapisze zdanie i te kryteria: N'.
- **Dates use DigestCountFormat.DisplayCulture** (from the spec critique), so English stays byte-identical ('Sep', not 'Sept'). The `datetime` attribute stays 'O'. Numbers use N0 in the current culture.
- **aria-labels are translated** ('Edytuj źródło: …', 'Usuń źródło: …', 'Włącz/Wyłącz źródło: …'), with the stored name inside unchanged. The chips list is labelled 'Potwierdzone kryteria'.
- Brand labels (justjoin.it, No Fluff Jobs, RSS / Atom) and failure codes stay as they are.

## CSS
`site.css` is the shared style, unchanged. `sources.css` is the #240 file plus small rules marked #234, to fold into `src/JobRadar.Api/Styles/site.css`:
- `white-space: nowrap` on the fetch strip's date, count and reason, on `.link-btn` and on `.editing-tag`;
- the counter right-aligned;
- Polish „” around unusable parts.

No new tokens and no raw values.

### Screens

**Źródła: board after a save with Run now (Polish)**: Five rows in every fetch state (W toku…, nieudane with http-status-429, ostatnie pobranie, jeszcze nie pobrano, legacy RSS disabled), Polish plurals and pl-PL dates, stored names, URLs and filters as written, and the add form.

`mockup/sources-pl.html`; screenshots `screens/sources-pl-desktop.png`, `screens/sources-pl-mobile.png`

**Źródła: empty (Polish)**: No sources: Polish h1, 'Twoje źródła · 0', the dashed empty box 'Jeszcze nie masz źródeł.', the add form and the 'Jak działa źródło' aside.

`mockup/sources-empty-pl.html`; screenshots `screens/sources-empty-pl-desktop.png`, `screens/sources-empty-pl-mobile.png`

**Źródła: filter checked (Polish)**: Check result: 'Krok 2 z 2 · potwierdź', 'Radar odczytał 3 kryteria', Polish aspect labels with English criteria as stored, 'Nie do użycia · 1 fragment', Sprawdź ponownie / Potwierdź i zapisz.

`mockup/sources-checked-pl.html`; screenshots `screens/sources-checked-pl-desktop.png`, `screens/sources-checked-pl-mobile.png`

**Źródła: filter could not be checked (Polish)**: Check failed: the 'Nie udało się sprawdzić filtra.' notice, the 'Nie sprawdzono' eyebrow, typed values kept, empty board.

`mockup/sources-check-failed-pl.html`; screenshots `screens/sources-check-failed-pl-desktop.png`, `screens/sources-check-failed-pl-mobile.png`

**Źródła: save refused (Polish)**: 'Nie zapisano' and 'Nic nie zostało zapisane.', filter_too_long with the pl-PL-grouped counter 'Wysłano 2 001 z 2 000', and the run_now_disabled error under the switches.

`mockup/sources-rejected-pl.html`; screenshots `screens/sources-rejected-pl-desktop.png`, `screens/sources-rejected-pl-mobile.png`

**Źródła: editing a source (Polish)**: Edit state: 'Edytuj źródło', 'Ostatni zapis 2 sty 2031', stored Name and Filter with diacritics and &, 'Zmiana filtra zeruje historię pobrań', Anuluj / Zapisz zmiany, the row being edited marked.

`mockup/sources-edit-pl.html`; screenshots `screens/sources-edit-pl-desktop.png`, `screens/sources-edit-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): On a dark dashboard, only one live status gets the accent and motion. Kept as the W toku… strip while every translated label stays still and quiet.

