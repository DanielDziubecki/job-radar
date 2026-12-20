# Design brief for #125

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: a quiet question box and an answer that shows its sources
/ask uses the approved dark Job Radar style from #62, #64 and #69: graphite background, Georgia headlines, small mono uppercase labels, thin rules and one radar-green accent. **The tokens are exactly those in `design/issue-69/tokens.json`, with nothing added.** The page has two jobs:
1. Take one question.
2. Show what came back: either an answer with numbered sources and computed tables, or an honest "Not enough data".

## Layout
The page keeps the /profile layout: a 640 px left column, the `usage` aside on the right and the 720 px breakpoint. The top bar gets a fifth link, **Ask**, after CV, marked with `aria-current="page"`.
- **Question panel:** a `panel` with the serif field label "Your question", a hint saying the question is not stored or logged, a 4-row `.field` textarea (`maxlength=1000`), and an `editor-foot` with the mono character count and the primary pill button. The button reads "Ask" on GET and "Ask again" once an answer is shown.
- **Answer section:** under the form, opened by a mono "ANSWER" label followed by a hairline rule. The answer text is set in Georgia at `lead` size so it reads like prose, not UI.
- **Sources:** a numbered list (01, 02…) in the style of the digest's ranked list. The title is the link and the URL sits under it in muted mono, so you can see where it goes before you click. A citation that fails `DigestRenderer.IsHttpUrl` gets a muted number, plain title text, a dashed "no link" tag and the encoded URL as text, with no href.
- **SQL results:** one `figure` per result. The table's `caption` is the result's title in serif; headers are mono uppercase and cells are mono, except the first column, which uses sans. The table scrolls sideways inside its own focusable region on mobile.

## Screens
- **ask:** the GET page, with a grey dot and an empty textarea.
- **ask-not-enough-data:** the fake service's answer. The question is shown again in the textarea and the eyebrow reads "Ask · Not enough data". Below sits a dashed, colourless box with an empty-radar glyph, the fixed heading "Not enough data" (h2) and the answer's text. There are no sources and no tables. It uses neither green nor red on purpose: this is no error, and no success either.
- **ask-answered:** the AC3 stub: a green dot, the answer text, three sources (two https links and one that is not linkable) and one table.
- **ask-rejected:** an over-long question. It shows a red dot, a red `role=alert` notice saying "Nothing was asked.", the textarea with `aria-invalid`, the inline `field-error`, and the count in red. A blank question uses the same layout with the message "Write a question first."

## For the developer
- **Merge the CSS:** fold `ask.css` into `Styles/site.css`, using tokens only. `mockup/site.css` is just a copy of the existing shared classes. The page needs no JavaScript.
- **Keep exactly:**
  - the fixed "Not enough data" h2
  - links only for http(s) citations; any other citation is plain text with no href
  - the URL shown under each source title
  - a `<caption>` for every result table
  - the two fixed validation messages
  - the ask form with its own antiforgery token
  - no answer section on a refused question
  - the hint and aside wording that the question is never stored or logged

### Screens

**Ask: empty form**: GET /ask: Ask marked current in the top bar, the question panel with an empty textarea, the 1,000-character limit and the Ask button, and the 'How answers work' aside.

`mockup/ask.html`; screenshots `screens/ask-desktop.png`, `screens/ask-mobile.png`

**Ask: not enough data**: POST with the fake service: the question shown again in the textarea, then a neutral dashed box with the fixed 'Not enough data' heading and the answer text. No sources and no tables.

`mockup/ask-not-enough-data.html`; screenshots `screens/ask-not-enough-data-desktop.png`, `screens/ask-not-enough-data-mobile.png`

**Ask: answered with sources and a table**: Status=Answered: serif answer text, numbered sources (two https links with their URL shown, one non-http source as plain text tagged 'no link'), and one SQL result table with a caption, headers and cells.

`mockup/ask-answered.html`; screenshots `screens/ask-answered-desktop.png`, `screens/ask-answered-mobile.png`

**Ask: question refused**: POST with a question over 1,000 characters: red alert 'Nothing was asked.', the invalid textarea with its inline error, the count in red, and no answer section. The aside lists the blank and too-long messages.

`mockup/ask-rejected.html`; screenshots `screens/ask-rejected-desktop.png`, `screens/ask-rejected-mobile.png`

### References (inspiration only, from Awwwards)

- [Kestrel - Awwwards Nominee](https://www.awwwards.com/sites/kestrel): An agentic tool where the user asks in plain language: the question box comes first, and the answer is laid out under it as a calm reading surface, not a chat log.
- [Traffic Doctor - Awwwards Nominee](https://www.awwwards.com/sites/traffic-doctor): Data tables that stay readable: small uppercase column labels, numbers in mono, and the row's name in a different face. Here that becomes the SQL result table.
- [The BrAIn - Awwwards Nominee](https://www.awwwards.com/sites/the-brain): From the approved style: one bright colour on dark means 'live'. Green marks only a real answer and its links. The not-enough-data state stays neutral grey.

