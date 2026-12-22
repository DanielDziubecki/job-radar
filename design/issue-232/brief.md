# Design brief for #232

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This is a translation ticket, so the approved dark style stays exactly as it is. Every token is copied from `design/issue-229/tokens.json`, the newest approved one, and no value is new. The /cv layout from #69 is unchanged: the document card, the upload well, the `.usage` facts column and the locked panel. What changes is the language. Every text the page writes itself comes from `Cv.resx` / `Cv.pl.resx`, and the size and date follow the request culture.

## Screens
- **cv-empty-pl**: the empty state in Polish. Eyebrow 'CV · Jeszcze nie przesłane', headline 'Pokaż radarowi *swoje CV.*' (the italic accent stays on the last phrase, as in English), the 'Obecne CV / Brak CV.' card, the upload form ('Wybierz swoje CV', 'Prześlij CV', 'PDF lub DOCX · do 5 MB · tekst, nie skany') and the four 'Co dzieje się z plikiem' facts.
- **cv-stored-pl**: right after `?stored=1`. The 'Zapisano.' notice and the card labels Typ / Rozmiar / Przesłano. The size reads **1,2 MB** and the date **22 gru 2026, 09:15 UTC** (pl-PL, pattern `d MMM yyyy, HH:mm` + ' UTC'). `fictional-cv.pdf` is shown verbatim.
- **cv-refused-pl**: `?refused=unsupported_type` with a stored DOCX. It has the red alert, the 'Nadal używane' tag, the short field error 'To nie PDF ani DOCX.', the invalid well and 'Dlaczego plik jest odrzucany'. It also tests the longest case: an English file name that wraps over three lines and stays untranslated (AC9).
- **cv-locked-pl**: the closed guard (503). The full-sentence Polish headline, the 'Nie jest tu pokazywane.' panel, 'CV ukryte · przesyłanie odrzucane', 'Wróć na stronę główną' and 'Dlaczego jest zablokowane'.
- **cv-stored-en**: the same stored state in English, to compare against: '1.2 MB', '22 Dec 2026', today's texts.

## Script messages (AC6)
The three fallback texts are rendered onto `#cv-form` as `data-msg-busy`, `data-msg-refused` and `data-msg-failed`. The script reads them through `form.dataset` and holds no English of its own. Razor's attribute encoding keeps this safe.

## What the developer must keep
- The tokens and every class name exactly as they are. No new values.
- The three small #232 rules at the end of `mockup/cv.css`. `.doc-meta dd` gets `tabular-nums` and `nowrap`, so '1,2 MB' and the date never break. `.eyebrow` and `.kept` may wrap, because the Polish eyebrows are longer. `h1` gets `overflow-wrap: break-word; hyphens: auto`, so long Polish words break cleanly at 390px. Add them to the /cv block of `src/JobRadar.Api/Styles/site.css`.
- PDF, DOCX, the brand, '5 MB' and '10 sekund' stay as they are. Bytes under 1 KB read 'B' in Polish and 'bytes' in English. The `<time datetime>` attribute stays invariant ISO.
- The Polish wording in the mockup is a proposal for the resources. The developer may refine it, but should keep its length roughly the same.

Awwwards searches for multilingual and upload pages found nothing new and relevant. The references are those behind the approved #69 /cv design, and they still hold.

### Screens

**/cv in Polish, no CV yet**: Empty state in Polish (AC1): eyebrow, headline, lead, the 'Brak CV.' card, the upload form and its facts, with the script messages as data attributes (AC6).

`mockup/cv-empty-pl.html`; screenshots `screens/cv-empty-pl-desktop.png`, `screens/cv-empty-pl-mobile.png`

**/cv in Polish, just stored**: ?stored=1 in Polish (AC2): the 'Zapisano.' notice, the Typ/Rozmiar/Przesłano labels, '1,2 MB', '22 gru 2026, 09:15 UTC' and fictional-cv.pdf shown verbatim.

`mockup/cv-stored-pl.html`; screenshots `screens/cv-stored-pl-desktop.png`, `screens/cv-stored-pl-mobile.png`

**/cv in Polish, wrong file type refused**: ?refused=unsupported_type in Polish (AC3): the red alert, 'Nadal używane', the field error, the refusal facts, and a long English DOCX name that wraps untranslated (AC9).

`mockup/cv-refused-pl.html`; screenshots `screens/cv-refused-pl-desktop.png`, `screens/cv-refused-pl-mobile.png`

**/cv in Polish, guard closed**: The locked 503 page in Polish (AC5): headline, lead, 'Nie jest tu pokazywane.' panel, the locked box, back link and 'Dlaczego jest zablokowane' facts; no CV metadata or form.

`mockup/cv-locked-pl.html`; screenshots `screens/cv-locked-pl-desktop.png`, `screens/cv-locked-pl-mobile.png`

**/cv in English, just stored**: The same stored state in English for comparison (AC7): today's texts, '1.2 MB' with a decimal point and the 'Dec' month abbreviation.

`mockup/cv-stored-en.html`; screenshots `screens/cv-stored-en-desktop.png`, `screens/cv-stored-en-mobile.png`

### References (inspiration only, from Awwwards)

- [Mosby's Files](https://www.awwwards.com/sites/mosbys-files): The file itself is the object on screen: the paper-sheet glyph with a type badge stays the same in both languages, so only the words change.
- [Henc](https://www.awwwards.com/sites/henc): A calm serif voice with lots of air carries the longer Polish headlines without crowding; the metadata stays mono under a hairline.
- [The BrAIn](https://www.awwwards.com/sites/the-brain): One bright colour on dark means 'live': green for the stored CV and 'Nadal używane', red only for a refusal, in either language.

