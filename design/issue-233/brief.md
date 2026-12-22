# Design brief for #233

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This is a translation, not a redesign. Every token matches `design/issue-229/tokens.json` (the newest approved style) and the layout is the approved /material design from #136. The pages are shown in Polish with the #229 two-row top bar and the language switch, with PL pressed. The work here is copy, number and date formatting, and making sure the longer Polish labels still fit at 1440 px and 390 px.

## Screens
- **material-pl**: the list after a save. It shows the Polish 'Zapisano.' status, the add form with the counters 'Do 200 znaków' and 'Do 20 000 znaków', and three rows. One row has a long Polish title with diacritics that wraps. One title is English and is shown exactly as stored, because stored titles and bodies are never translated.
- **material-empty-pl**: nothing stored yet. The h1 is 'Pokaż radarowi swoje projekty.' and the shelf shows the dashed empty box in Polish.
- **material-edit-pl**: editing a project. It shows 'Edytuj projekt', the tag 'Ostatni zapis 11 gru 2026', the counters '2 431 z 20 000 znaków', Anuluj / Zapisz zmiany, the row marker 'edytowany powyżej' and the 'Edycja' aside.
- **material-rejected-pl**: a description that is too long. It shows the 'Nie zapisano' eyebrow, the 'Nic nie zostało zapisane.' alert, the field error, the over-limit counter 'Wysłano 20 001 z 20 000 dozwolonych znaków' and the 'Czego wymaga zapis' aside.
- **material-locked-pl**: the guard is closed. The headline, lead, panel, locked box, 'Wróć na stronę główną' and the 'Dlaczego zablokowane' facts are Polish, and no stored data appears.

## Copy rules the developer must keep
- **Counts avoid Polish plurals.** The row count reads 'znaki: 6 912' and the eyebrow 'Materiały · pozycje: 3', so they read correctly for any number. Limits use 'z N znaków', which is correct for 200 and 20 000.
- **Numbers and dates come from the current culture.** Write them with `ToString("N0")` and `"d MMM yyyy"` in the current culture. pl-PL groups digits with a non-breaking space ('20 000') and gives month names like 'gru'. The limits 200 and 20 000 are formatted from the constants, not typed as text. The visible stamp keeps ', HH:mm UTC'. The `datetime` attribute stays invariant ISO with Z.
- **aria-labels are translated** ('Edytuj projekt: …', 'Usuń notatkę: …'), and the stored title inside them stays as written.
- **Polish quotes in the rejected aside**: „Wpisz tytuł.”, „Wpisz opis.”, „Wybierz projekt albo notatkę.”

## CSS
`site.css` is the current shared style (#136 plus #229), copied unchanged. `material.css` is the #136 file plus two small rules marked #233, to fold into `src/JobRadar.Api/Styles/site.css`:
- `.item-meta time, .item-meta .n { white-space: nowrap }` keeps the stamp and the count whole.
- `white-space: nowrap` on `.link-btn`, plus right-aligned counters.

No new tokens, and no raw values.

### Screens

**Materiały: list after a save (Polish)**: Polish list state with the 'Zapisano.' notice, the add form and three rows, one with a long wrapping Polish title and one with an English title kept as stored. Shows Polish dates ('18 gru 2026, 17:02 UTC') and grouping ('6 912').

`mockup/material-pl.html`; screenshots `screens/material-pl-desktop.png`, `screens/material-pl-mobile.png`

**Materiały: empty (Polish)**: Nothing stored yet: the Polish h1, the form with 'Do 20 000 znaków', the dashed empty shelf and the 'Do czego służą materiały' aside.

`mockup/material-empty-pl.html`; screenshots `screens/material-empty-pl-desktop.png`, `screens/material-empty-pl-mobile.png`

**Materiały: editing a project (Polish)**: Edit state: 'Edytuj projekt', 'Ostatni zapis 11 gru 2026', the stored title and body as written, counters with Polish grouping, Anuluj / Zapisz zmiany, the 'edytowany powyżej' row and the 'Edycja' aside.

`mockup/material-edit-pl.html`; screenshots `screens/material-edit-pl-desktop.png`, `screens/material-edit-pl-mobile.png`

**Materiały: save rejected (Polish)**: Description over the limit: the 'Nie zapisano' eyebrow, the alert, the Polish field error, 'Wysłano 20 001 z 20 000 dozwolonych znaków' and the 'Czego wymaga zapis' aside.

`mockup/material-rejected-pl.html`; screenshots `screens/material-rejected-pl-desktop.png`, `screens/material-rejected-pl-mobile.png`

**Materiały: locked (Polish)**: Guard closed (503): the Polish headline, lead, panel, locked box, back link and 'Dlaczego zablokowane' facts. No stored data is shown.

`mockup/material-locked-pl.html`; screenshots `screens/material-locked-pl-desktop.png`, `screens/material-locked-pl-mobile.png`

