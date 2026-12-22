# Design brief for #235

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
No new look. The tokens match `design/issue-245/tokens.json` (the same as #229), so the approved dark /ask from #125 and #130 stays as it is, now in Polish. That means the serif display heading with one green italic word, mono tracked caps for eyebrows and labels, a recessed field panel, the red stop notice, the dashed nodata box and the radar aside. The only new component is the #229 header with PL pressed. Nothing about layout or colour changes. This ticket is about wording and number formatting.

## Screens (all Polish, `lang="pl"`)
- **ask-pl**: the empty state. Eyebrow 'Zapytaj · Archiwum ofert', heading 'Zadaj rynkowi *pytanie.*' with the second half in green italic, the same as 'a question.' today. The limit reads 'Do **1 000** znaków'.
- **ask-answered-pl**: the counter reads '**94** z 1 000 znaków', the button 'Zapytaj ponownie', the headings 'Odpowiedź', 'Źródła' and 'Wyliczone z archiwum', and the unlinked tag 'bez linku'. The answer text, the citation titles and URLs, and the SQL table (caption, columns, cells from Core) appear as returned. They are marked `lang="en"` in the mockup only to show they are not translated.
- **ask-not-enough-data-pl**: 'Za mało danych' plus a resource paragraph. It never shows answer.Text.
- **ask-rejected-pl**: a 1,234-character question, with the stop notice 'Nic nie zostało wysłane.', the field error 'Pytanie ma więcej niż 1 000 znaków.', the counter '**1 234** z 1 000 znaków' in count-over red, and the aside 'Czego wymaga pytanie'.
- **ask-failed-pl / ask-timeout-pl**: the same translated failure notice ('Usługa odpowiedzi zawiodła.' and 'Typ błędu'). The `<code>` chip holds `LlmRequestFailedException` or `TimeoutException`, unchanged.

## What the developer must keep
- The existing CSS and markup structure of /ask: same classes, ids and aria. The only additions are the three small `#235` rules at the end of `mockup/ask.css`: the eyebrow may wrap, the counter's number never breaks at the pl group separator, and on phones the nodata box stacks. Move them into `Styles/site.css`.
- Numbers use N0 in the current culture. pl-PL gives a non-breaking space ('1 000', '1 234'). en keeps '1,000'. The '1 000' inside every sentence is formatted too, not hard-coded.
- The English values stay word for word as today. The English nodata value equals `NotEnoughDataText`.
- The Polish wording in the mockup is a proposal the developer may polish. Keep its tone: short, plain and in the second person ('Twoje pytanie', 'Zapytaj ponownie').

Awwwards searches for multilingual or editorial type found nothing new worth taking. The references are the ones the approved style already rests on.

### Screens

**/ask, empty, Polish**: The empty form in Polish: eyebrow, heading, lead, label, hint, placeholder, 'Do 1 000 znaków', the 'Zapytaj' button and the 'Jak powstają odpowiedzi' aside. PL is pressed in the header.

`mockup/ask-pl.html`; screenshots `screens/ask-pl-desktop.png`, `screens/ask-pl-mobile.png`

**/ask, answered, Polish**: Polish chrome around an answer: counter '94 z 1 000 znaków', 'Odpowiedź', 'Źródła', 'bez linku', 'Wyliczone z archiwum'. Answer text, citations, URLs and SQL table are shown as returned.

`mockup/ask-answered-pl.html`; screenshots `screens/ask-answered-pl-desktop.png`, `screens/ask-answered-pl-mobile.png`

**/ask, not enough data, Polish**: The 'Za mało danych' box, with its explanation taken from the resource for MarketAnswerStatus.NotEnoughData, never from answer.Text.

`mockup/ask-not-enough-data-pl.html`; screenshots `screens/ask-not-enough-data-pl-desktop.png`, `screens/ask-not-enough-data-pl-mobile.png`

**/ask, too long, Polish**: A 1,234-character question refused: the Polish stop notice, the field error with '1 000', the counter '1 234 z 1 000 znaków' in count-over, and the 'Czego wymaga pytanie' aside.

`mockup/ask-rejected-pl.html`; screenshots `screens/ask-rejected-pl-desktop.png`, `screens/ask-rejected-pl-mobile.png`

**/ask, service failed, Polish**: The Polish failure notice ('Usługa odpowiedzi zawiodła.', 'Typ błędu') with LlmRequestFailedException unchanged in the code chip, and the 'Zapytaj ponownie' button.

`mockup/ask-failed-pl.html`; screenshots `screens/ask-failed-pl-desktop.png`, `screens/ask-failed-pl-mobile.png`

**/ask, timeout, Polish**: The same translated failure notice for the timeout case, with TimeoutException unchanged in the code chip.

`mockup/ask-timeout-pl.html`; screenshots `screens/ask-timeout-pl-desktop.png`, `screens/ask-timeout-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [MONOLOG](https://www.awwwards.com/sites/monolog): Small tracked mono caps as the quiet utility voice (eyebrows, labels, the PL/EN switch), so the longer Polish labels still read as type and not as UI clutter.
- [RUNOUT](https://www.awwwards.com/sites/runout): Dark minimal chrome with a single bright accent for the active state; green marks only the answered dot, the italic heading word and the pressed language.

