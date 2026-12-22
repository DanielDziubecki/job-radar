# Design brief for #130

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: the approved /ask page, plus one honest failure notice
This ticket is mostly wiring. On screen, the only new thing is the friendly error notice. Everything else on /ask stays exactly as approved in #125. **The tokens are exactly those of `design/issue-183/tokens.json` (which match #125), with nothing added**, so this design can go on without a new approval of the style.

## Screens
- **ask-answered:** the real workflow's Answered state (AC2/AC3). It shows the serif answer text, a numbered Sources list where every cited offer is an `<a class="source-title" href="https://…">` with its URL in muted mono underneath, and the SQL result as a captioned `<table>` under 'Computed from the archive'. It is unchanged from #125 apart from realistic content. It shows the page the integration test asserts.
- **ask-failed:** `LlmRequestFailedException` (AC4). The question stays in the textarea so the owner can press **Ask again**. The eyebrow gets the red dot and reads 'Ask · Not answered'. Under the form, in the place the answer would take, sits one `role="alert"` notice built on the existing `.notice.notice-stop`, with a red left rule, a dashed-radar glyph, the fixed serif line 'The answer service failed. No answer this time.', a fixed reassurance sentence, and then, after a dashed hairline, a mono 'ERROR TYPE' label and the short type name in a small mono chip. No answer section is rendered.
- **ask-timeout:** the same notice with `TimeoutException`, and a long question that wraps in the textarea.

The Not-enough-data, rejected and empty states don't change. See design/issue-125.

## Why it looks like this
Red is kept for 'something went wrong' (it is the rejected state's colour), while Not enough data stays neutral grey, as #125 decided. The type name sits in its own chip, apart from the prose, so it reads as a diagnostic label, not a message. This follows the Traffic Doctor idea of mono for machine values.

## For the developer: keep exactly
- Fold only the `/* #130 */` block of `mockup/ask.css` (`.failure*`) into `Styles/site.css`. The rest of that file is the existing #125 CSS, copied for the mockup. Tokens only.
- Markup: `<div class="notice notice-stop failure" role="alert">` → svg + `.failure-body` with `p.failure-title`, `p.failure-text`, `dl.failure-type` (`dt` Error type, `dd > code` = `GetType().Name`).
- The title and the text are fixed strings. Never render the exception's message, a stack trace or the question inside the notice.
- The textarea keeps the submitted question, the button reads 'Ask again', the eyebrow reads 'Ask · Not answered' with `dot-stop`, and the status stays 200.
- A cancelled request (AC8) shows no notice.

### Screens

**Ask: answered by the real workflow**: The Answered state: serif answer text, two cited offers as clickable https links with their URL shown, and one SQL result table under 'Computed from the archive'. Unchanged #125 styling.

`mockup/ask-answered.html`; screenshots `screens/ask-answered-desktop.png`, `screens/ask-answered-mobile.png`

**Ask: LLM request failed**: A red role=alert notice in place of the answer, with a fixed friendly message and the type name LlmRequestFailedException in a mono chip. The question stays in the textarea, the button reads Ask again, and no answer section is shown.

`mockup/ask-failed.html`; screenshots `screens/ask-failed-desktop.png`, `screens/ask-failed-mobile.png`

**Ask: timeout**: The same failure notice with TimeoutException, and a long question that wraps in the textarea.

`mockup/ask-timeout.html`; screenshots `screens/ask-timeout-desktop.png`, `screens/ask-timeout-mobile.png`

### References (inspiration only, from Awwwards)

- [Kestrel - Awwwards Nominee](https://www.awwwards.com/sites/kestrel): In an agentic tool, the result area under the question box is a calm reading surface. A failure takes that same place as one plain statement, not a chat bubble or a modal.
- [Traffic Doctor - Awwwards Nominee](https://www.awwwards.com/sites/traffic-doctor): Machine values set in mono with a small uppercase label. Here that becomes the 'Error type' label and the type-name chip, kept apart from the human sentence.
- [The BrAIn - Awwwards Nominee](https://www.awwwards.com/sites/the-brain): One bright colour on dark carries the meaning: green only for a real answer, red only for a failure, and grey for 'not enough data'.

