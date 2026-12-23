# Design brief for #309

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The Prepare application page in Polish, in the approved dark Job Radar style. The tokens are the ones from `design/issue-267/tokens.json`, unchanged. The layout is the same as #141. Only the page's own text changes language. This ticket is a translation, so the design work is mostly about the words: Polish that reads like the other Polish pages (Material.pl, the digest pages) and still fits the same spacing.

## Screens
- **application-pl**: the form state. Polish back link, eyebrow, lead, checkbox text and hint, the button *Przygotuj aplikację*, the footer and the *Jak to powstaje* aside. The offer has no company, so the line shows *Nie podano firmy* in the muted italic style (`company-none`, colour `muted`). It has two salary ranges with the Polish period words (*godz.*, *mies.*), the same words as `DigestPageModel.pl.resx` (AC6). The amounts, currency and contract type stay as stored.
- **application-answered-pl**: the answered state with the cover letter ticked. Section headings are *Dopasowanie*, *Punkty do rozmowy* and *List motywacyjny*. Counts use the Polish plural forms (*2 twierdzenia*, *3 punkty*, *2 zdania*). The removed note reads *Usunięto 2 twierdzenia: brak pasującego źródła*. The claim texts, the source labels (*CV §2*, *Project: Fictional orca project*, *Note: Fictional lynx note*), the chunks and the letter stay in English exactly as returned. They carry `lang="en"` so screen readers pronounce them correctly.
- **application-no-material-pl**: the not-enough-material panel. *Za mało materiałów do tej oferty.*, the buttons *Dodaj materiał* (/material) and *Sprawdź swoje CV* (/cv), and the *Dlaczego jest pusto* aside. A long Polish offer title wraps.
- **application-locked-pl**: the locked page (503/403). It has no form and no claims, and uses the same locked wording as Material.pl.resx (*Dlaczego zablokowane*, *Gdzie działa*, *Produkcja*).

## Wording rules for the developer
- The English resource values stay word for word as on main.
- The Polish counts are full phrases with the number in them, so the developer needs keys with the number inside, like the digest ones (`Claims_One/Few/Many`: *{0} twierdzenie / twierdzenia / twierdzeń*; `Points_*`: *punkt / punkty / punktów*; `Sentences_*`: *zdanie / zdania / zdań*; `Removed_*`: *Usunięto {0} twierdzenie / twierdzenia / twierdzeń*).
- Polish words come in a different order from the English ones, so the removed note keeps the bold phrase as one resource with `{0}` inside it.
- Polish texts are longer. On mobile, `.part-title` now wraps so the count can drop below the heading, and the action buttons may wrap. These are the only CSS changes from #141, and they use tokens only.

## Keep exactly
Markup, classes and ids stay as they are. The page still has exactly 3 forms (prepare, /signout, /language) and no mailto. The tokens, the accent green used only for the status dot, part numbers, citation icons and the primary button, and the serif headings stay as they are.

### Screens

**Prepare application, form (Polish)**: Form state in Polish: back link, eyebrow, lead, checkbox and hint, submit button, footer and the 'how it's built' aside. The offer has no company and two salary ranges, showing the Polish not-given text and period words.

`mockup/application-pl.html`; screenshots `screens/application-pl-desktop.png`, `screens/application-pl-mobile.png`

**Prepare application, answered (Polish)**: Answered state with the cover letter: Polish headings, plural counts and removed note ('2 twierdzenia'). The claims, source labels, chunks and letter stay in English exactly as returned.

`mockup/application-answered-pl.html`; screenshots `screens/application-answered-pl-desktop.png`, `screens/application-answered-pl-mobile.png`

**Prepare application, not enough material (Polish)**: Not-enough-material panel in Polish with the Add material (/material) and Check your CV (/cv) buttons and the 'why it's empty' aside. A long Polish offer title wraps.

`mockup/application-no-material-pl.html`; screenshots `screens/application-no-material-pl-desktop.png`, `screens/application-no-material-pl-mobile.png`

**Prepare application, locked (Polish)**: The locked page shown with 503 and 403: Polish eyebrow, headline, lead, panel, locked box, back button and the 'why it's locked' facts. No form, no claims.

`mockup/application-locked-pl.html`; screenshots `screens/application-locked-pl-desktop.png`, `screens/application-locked-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [CSArts](https://www.awwwards.com/sites/csarts): A site that shows the same content in two languages without changing its typography or rhythm: the translation fits the existing hierarchy instead of reshaping it.
- [Syntico GmbH](https://www.awwwards.com/sites/syntico-gmbh): Small uppercase mono labels over calm technical body text in a non-English UI. This confirms the existing eyebrow and fact-label treatment works for longer Polish words.

