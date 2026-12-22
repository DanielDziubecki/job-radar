# Design brief for #230

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This is a translation ticket, not a new look. The approved dark style from #229 stays exactly as it is: every token below is copied unchanged from `design/issue-229/tokens.json`, the newest approved set. That keeps the serif headline, the mono labels, the single green accent and the radar. What #230 shows is how the digest pages read in Polish. The longer Polish words have to sit in the same rhythm without breaking a line or the ledger grids. Stored offer data stays in the language it was written in, so a Polish page sits next to English titles, reasons and gap names. That mix is intended (AC3).

## Screens (all Polish, owner signed in, PL pressed in the #229 switch)
- **latest**: the headline is the pl-PL culture's output, lowercase with the month in its grammatical form: `poniedziałek, *21 grudnia*`. Four cards cover every card state: 👍 with three CV versions (*3 wersje*, Generowanie / Gotowe / Nieudane, Pobierz PDF, pl-PL short dates such as `niedz., 20 gru 2026`); a card with no company and no salary (*Nie podano firmy*, *Nie podano wynagrodzenia*, both still `.not-given`); 👍 with no CV (*Najpierw trzeba przesłać CV.* plus *Prześlij swoje CV →*, still linking to /cv); and a pre-snapshot item (*bieżące dane oferty* tag, *nie zapisano*). The salary period words are Polish (`PLN/godz.`, `PLN/mies.`); amounts and contract types are unchanged.
- **archive**: every plural form in one list: 1 oferta, 2 oferty, 4 oferty, 5 ofert, brak ofert (muted `.zero`), 12 ofert, 22 oferty. Also the *najnowszy* tag and *7 przeglądów* in the eyebrow.
- **details-locked**: the Polish banner, the per-item locked notice and the rail's *Dane prywatne: zablokowane* row.
- **latest-none**: the nothing-published partial (*Radar działa. Jeszcze nic nie opublikowano.*); /digests uses the same partial with the eyebrow *Archiwum*.
- **details-empty**: *Spokojny poranek* with the Polish empty message.
- **feedback-confirm**: the 👍 confirmation in Polish (*Twoje 👍 nie jest jeszcze zapisane.*, *Zapisz ocenę 👍*, *Nie teraz*). The 👎, 400 and 503 variants use the same layout with their own texts.

## What changed in CSS
Only two small rules in the rating row, marked `#230` in `mockup/digest.css`. `.rate-label` gets `white-space: nowrap`, so *Twoja ocena* doesn't break. `.rate-buttons` and `.vote` wrap and nowrap so that *Nie dla mnie* stays one pill. On phones the vote pills use a slimmer side padding (`--space-sm`), so both still fit on one row at 390 px. `.company.not-given` also drops to regular weight. Everything else matches `src/JobRadar.Api/Styles/site.css` on main.

## The developer must keep
The tokens with no new values. The Polish wording in the mockups is a strong suggestion for the `.pl.resx` values; small corrections are fine. Dates and lowercase weekdays come from the culture data, not from hand-written strings. `<time datetime>`, hrefs, ids, `status-*` classes and `.not-given` stay invariant. The mono, uppercase eyebrow and label treatment applies to the Polish text unchanged.

### Screens

**Latest digest in Polish**: /digests/latest in Polish: pl-PL headline, plural meta, CV history with Polish statuses and dates, not-given labels, the upload-CV notice, a pre-snapshot item, every rating state and the Polish rail.

`mockup/latest.html`; screenshots `screens/latest-desktop.png`, `screens/latest-mobile.png`

**Archive in Polish**: /digests in Polish: pl-PL short dates and every plural form (1 oferta, 2/4/22 oferty, 5/12 ofert, brak ofert), the najnowszy tag and the digest count.

`mockup/archive.html`; screenshots `screens/archive-desktop.png`, `screens/archive-mobile.png`

**Digest details, private data locked**: /digests/{id} in production in Polish: the locked banner, the per-item locked notices, the Dane prywatne row and a not-given company.

`mockup/details-locked.html`; screenshots `screens/details-locked-desktop.png`, `screens/details-locked-mobile.png`

**Nothing published yet**: The Polish nothing-published state shared by /digests/latest and /digests: eyebrow, heading, lead with the NothingPublished line, and the 'What to expect' panel.

`mockup/latest-none.html`; screenshots `screens/latest-none-desktop.png`, `screens/latest-none-mobile.png`

**Digest with no offers**: /digests/{id} for a digest with no items in Polish: 'brak ofert' eyebrow, the Spokojny poranek panel, the empty message and Wcześniejsze przeglądy.

`mockup/details-empty.html`; screenshots `screens/details-empty-desktop.png`, `screens/details-empty-mobile.png`

**Rating link confirmation**: /digest/feedback for a valid 👍 link in Polish: headline, lead, panel, Pasuje, note, Zapisz ocenę 👍 / Nie teraz buttons and the steps list.

`mockup/feedback-confirm.html`; screenshots `screens/feedback-confirm-desktop.png`, `screens/feedback-confirm-mobile.png`

### References (inspiration only, from Awwwards)

- [MONOLOG](https://www.awwwards.com/sites/monolog): Small tracked mono caps as the utility voice. We keep the Polish labels (Dlaczego, Braki, Twoja ocena) in that voice, so longer words still read as quiet labels.
- [RUNOUT](https://www.awwwards.com/sites/runout): Dark chrome with one bright accent for state. It stays the only colour signal for Gotowe, pressed votes and the latest tag in both languages.

