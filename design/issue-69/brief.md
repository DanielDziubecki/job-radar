# Design brief for #69

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: one document on file, a calm way to replace it
/cv keeps the dark Job Radar system approved in #62 and #64: graphite paper, Georgia headlines, mono uppercase labels, hairline rules and one radar-green accent. The tokens are exactly those in `design/issue-64/tokens.json`, with nothing added. The page has two jobs, in this order:
1. Show which CV is on file: its name, type, size and upload date.
2. Let the owner replace it, knowing that a failed upload changes nothing.

## Layout
The top bar, footer, skip link, eyebrow dot, pill buttons, the 640 px left column, the right `usage` aside and the 720 px breakpoint are all unchanged.
- **Current CV card:** a small paper-sheet glyph carrying a mono type badge (PDF/DOCX, green on dark). Beside it the file name is the serif `title`. It uses `overflow-wrap:anywhere`, so a long file name wraps instead of overflowing. Under a hairline, a three-column mono row gives Type, Size and Uploaded (`<time>` in UTC). On mobile this row becomes two columns plus a full-width date.
- **Upload panel:** a recessed `field` well with a dashed border. It turns solid green on `:focus-within`. It holds the native file input, with a pill-shaped selector button. Under it, the mono limit line "PDF or DOCX · up to 5 MB · text, not scans" and the primary "Upload CV" button, full width on mobile.
- **Aside "What happens to the file":** Read, Kept (one CV, replaced only on success), Ranking (later runs) and Privacy (never logged).

## Screens
- **cv-empty**: grey dot, headline "Give the radar *your CV.*". The card has a dashed outline glyph and "No CV on file."
- **cv**: after a 200 response or on GET with a row. Green dot, a green `role=status` notice "Stored.", and the card with a long DOCX name that wraps.
- **cv-refused**: after a 422 or 413 response. Red dot, a red `role=alert` notice with the fixed human message, and the line saying the current CV is unchanged. The card gets a green "Still in use" tag on the old PDF. The well has a red border, `aria-invalid` and an inline error. The aside lists the human message for each code:
  - unsupported_type: "Not PDF or DOCX"
  - too_large / 413: "Over 5 MB"
  - malformed: "Can't be opened"
  - no_text: "No text"
  - timeout: "Took too long"
- **cv-locked**: the 503 page when the guard is closed. Lock mark, "Not shown here." and a dashed "CV hidden · uploads refused" box. No name, type, size or date.
- **home**: the CV row becomes a solid, ready row with "Upload CV →" linking to /cv, under the preferences row.

## For the developer
- **Merge the CSS:** fold `cv.css` into `Styles/site.css`, using tokens only. The page script posts the form with the `RequestVerificationToken` header and swaps in the notice and card. Without JavaScript the page must still render the current state.
- **Keep exactly:**
  - the "current CV is unchanged" wording on every refusal
  - one fixed message per code, never parser text
  - the locked page showing no metadata
  - `accept=.pdf,.docx`
  - the 5 MB limit line
  - the inline error tied to the input through `aria-describedby`
  - the 720 px breakpoint

### Screens

**CV on file, just stored**: GET /cv with a row, or after a 200 upload: 'Stored' status notice, current CV card (long DOCX name wrapping, type, size, UTC date) and the replace form.

`mockup/cv.html`; screenshots `screens/cv-desktop.png`, `screens/cv-mobile.png`

**No CV yet**: GET /cv with owner_cv empty: dashed empty card 'No CV on file.', the upload well with the PDF/DOCX, 5 MB and no-scans limits, and the 'What happens to the file' facts.

`mockup/cv-empty.html`; screenshots `screens/cv-empty-desktop.png`, `screens/cv-empty-mobile.png`

**Upload refused, previous CV kept**: After a 422 or 413 response (shown: no_text): red alert with the fixed message saying the current CV is unchanged, the old PDF tagged 'Still in use', invalid well with an inline error, and the aside listing the message for each code.

`mockup/cv-refused.html`; screenshots `screens/cv-refused-desktop.png`, `screens/cv-refused-mobile.png`

**CV not available (guard closed)**: The 503 page when the private-data guard is closed: lock mark, 'Not shown here.', 'CV hidden · uploads refused'. No file name, type, size or date, and no form.

`mockup/cv-locked.html`; screenshots `screens/cv-locked-desktop.png`, `screens/cv-locked-mobile.png`

**Home with link to /cv**: The home page's setup list: the CV row is now ready and links 'Upload CV →' to /cv; digest and hard filters stay 'soon'.

`mockup/home.html`; screenshots `screens/home-desktop.png`, `screens/home-mobile.png`

### References (inspiration only, from Awwwards)

- [Mosby's Files - Awwwards SOTD](https://www.awwwards.com/sites/mosbys-files): An archive that treats the file itself as the object on screen. Here that becomes a small paper-sheet glyph with a type badge, so the CV on file reads as a document, not a table row.
- [Henc - Awwwards Nominee](https://www.awwwards.com/sites/henc): From the approved #62/#64 direction: a calm serif voice with lots of air. Here it sets the file name in serif with mono metadata under a hairline.
- [The BrAIn - Awwwards Nominee](https://www.awwwards.com/sites/the-brain): One bright colour on dark means 'live'. Green marks only the stored CV, the 'Still in use' tag and focus; red marks only a refusal.

