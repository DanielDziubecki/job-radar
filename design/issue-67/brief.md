# Design brief for #67

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
Rating is the last line of each offer and uses the digest's existing look: dark paper, serif headlines, mono labels, one green accent. It is not a separate widget. **All tokens are the approved #68 set, unchanged.** Only `digest.css` gains rating and confirmation styles; `site.css` is the #65 shared sheet as it was.

## Digest pages (`latest.html`, `details-locked.html`)
- Each offer ends with a dashed hairline, then a `.rate` form: the mono label **YOUR RATING**, two pill buttons **👍 Good fit** and **👎 Not for me**, and a mono status line on the right (`Not rated yet` or `Rated 👍 · tap 👎 to change`).
- An unrated item shows both buttons quiet: outlined, emoji in greyscale. This keeps four items from shouting at once.
- The current vote is highlighted. 👍 gets an `accent-soft` fill, an `accent` border and `accent-strong` text. 👎 gets a `stop-soft` fill and a `stop` border. Both also show a check mark, so the state never depends on colour alone. The state comes from `aria-pressed="true"`, which the tests assert.
- There is one form per item. Both buttons are `type=submit name=vote value=up|down`, with a hidden `returnUrl` (`/digests/latest#o{position}`) and **one** antiforgery field. Use the form tag helper *or* `@Html.AntiForgeryToken`, not both.
- The `<li>` carries `id="o{position}"`, so the 303 redirect lands on the item, and `.offer:target` gives it a faint green wash as confirmation.
- `details-locked` shows the closed guard. The banner adds "You can still rate every offer." A pre-migration item shows the `current offer data` tag, `not recorded` reason and gaps, and the rating form. A locked snapshot item shows its lock note plus the rating form.
- At 390 px the label sits on its own line, the two buttons split the width equally (taller tap targets) and the status line goes below them.

## Confirmation page (`feedback-confirm.html`, `feedback-confirm-down.html`)
- This replaces the old "Rating links no longer record ratings" copy.
- The headline is "Your *👍* is not recorded yet.", with the emoji in the accent italic. The lead text says opening the link changed nothing.
- A panel labelled **RATING TO RECORD** shows a large round emoji badge (green for up, red for down), the vote name and the item id. Its form POSTs to `/digests/items/{id}/rating` with `vote` and antiforgery: the primary button **Record 👍 rating** next to a quiet **Not now** link.
- A short numbered list explains why a link never writes.
- The radar art shows a live sweep for 👍 and a dim radar for 👎.
- The page never shows or carries the token. The 400 and 503 pages keep their existing #62 copy and design.

## Developer must keep
Token names and values exactly; the `aria-pressed` highlight plus the check mark; one antiforgery field per form; the `#o{position}` anchors; the button labels and the confirmation copy.

### Screens

**Latest digest with rating**: /digests/latest with four items: one rated 👍, two unrated, one rated 👎. Includes a long wrapping title, a missing company and salary, and a pre-migration item. Shows each state of the rating buttons.

`mockup/latest.html`; screenshots `screens/latest-desktop.png`, `screens/latest-mobile.png`

**Archived digest, guard closed**: /digests/{id} with private data locked: a pre-migration item (current offer data tag, reason and gaps not recorded) and a locked snapshot item, both with rating buttons. Covers AC4.

`mockup/details-locked.html`; screenshots `screens/details-locked-desktop.png`, `screens/details-locked-mobile.png`

**Signed link confirmation, 👍**: GET /digest/feedback with a valid 👍 token: says the vote is not recorded yet. Its form POSTs vote=up to /digests/items/{id}/rating; the page shows no token.

`mockup/feedback-confirm.html`; screenshots `screens/feedback-confirm-desktop.png`, `screens/feedback-confirm-mobile.png`

**Signed link confirmation, 👎**: The same confirmation page for a 👎 link, with the red vote badge and vote=down.

`mockup/feedback-confirm-down.html`; screenshots `screens/feedback-confirm-down-desktop.png`, `screens/feedback-confirm-down-mobile.png`

### References (inspiration only, from Awwwards)

- [Readymag WOTY 2026 Voting](https://www.awwwards.com/sites/readymag-woty-2026-voting): A vote is a quiet control until it is cast; then it alone gains colour and a mark. That idea became the pressed-state treatment.
- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): On a dark product UI, small mono status text next to controls reads as calm system feedback. Used for the 'Rated 👍 · tap 👎 to change' line.

