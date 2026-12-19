# Design brief for #62

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: a radar scope at night
Daniel asked for a dark version of the same pages. It keeps the serif/mono pairing and the one radar-green accent. The mood is a scope in a dark room:
- **Background:** near-black graphite (`paper`, #0e1013). Panels sit one step lighter (`surface`) under a soft dark shadow.
- **Text:** warm off-white (`ink`). Body copy is `ink-soft`; labels are `muted`.
- **Accent:** the green is now brighter (`accent`, #3ccf91), because the earlier #0b6b4f is too dark to read on black. Green marks links, the signed-in dot, the focus ring, the radar sweep and the italic accent in the home headline.
- **Hierarchy:** a large Georgia headline set against small uppercase mono labels, with hairline rules (`line`) in place of boxes.

## Shared layout (Pages/Shared/_Layout.cshtml)
- **Top bar:** a hairline rule underneath. On the left, the serif wordmark with a small radar-ring SVG in the accent colour. On the right, when signed in, the owner email in muted mono and an outlined pill **Sign out** button inside a `POST /signout` form that carries the antiforgery hidden field.
- **Eyebrow:** every page opens with a mono uppercase label and a status dot. A green dot with a soft halo means signed in, red means denied, grey means nothing recorded.
- **Radar:** at 1440 px a large decorative radar sits to the right of the text column (`aria-hidden`). It is green on home, red on denied, and still with no sweep on the feedback page.
- **Footer:** one mono line.
- **At 390 px (the 720 px breakpoint):** the radar and the email are hidden, the headline drops to `title` size and the facts stack.
- **Skip link:** a skip-to-content link appears on focus.

## Screens
- **home.html (GET /):**
  - the headline "Good morning. *The radar is yours.*" and a lead line naming the signed-in email in mono (long emails wrap)
  - an empty-state panel saying the digest, profile and CV are not here yet, with three "soon" rows on dashed rules
  - a facts list: the session lasts 8 hours, a deploy signs you out, old rating links no longer rate
- **denied.html (GET /denied, 403):**
  - a red eyebrow "403 · Access denied" and the headline "This account is not allowed in." (AC5 needs the text *not allowed*)
  - three numbered causes: another account, an unverified email, a sign-in that didn't finish
  - a green primary pill to /signin, with the note "No cookie was set."
  - no session block and no sign-out form
- **feedback-link.html (GET /digest/feedback, 200):**
  - a grey eyebrow and the headline "Rating links no longer record ratings."
  - a reassurance that earlier ratings are kept
  - a "Why the change" panel and a quiet link home
  - the 400 and 503 pages reuse this pattern with different text

There is no sign-in page of our own, because /signin redirects to Google.

## Tokens
The CSS uses only `var(--…)`. On dark surfaces the primary button is green with dark `on-accent` text (about 9:1). All text pairs pass WCAG AA: muted on paper is about 6.8:1, stop on paper about 6.6:1. Focus is a 1 px accent outline plus `--shadow-focus`.

## The developer must keep exactly
- the dark palette
- the serif/mono pairing
- the eyebrow-dot pattern
- the pill buttons: green primary, outlined quiet
- the hairline rules
- the 'not allowed' wording
- the antiforgery form in the layout
- the 720 px breakpoint
- inline SVG only

`site.css` can become one stylesheet in wwwroot.

### Screens

**Home (signed in), dark**: GET / for the verified owner: layout with owner email and antiforgery sign-out form, headline, empty state (no digest, profile or CV pages yet) and session facts.

`mockup/home.html`; screenshots `screens/home-desktop.png`, `screens/home-mobile.png`

**Not allowed (403), dark**: GET /denied after a foreign, unverified or failed sign-in: red eyebrow, 'not allowed' headline, three likely causes, 'no cookie was set' and a button to /signin. No sign-out form.

`mockup/denied.html`; screenshots `screens/denied-desktop.png`, `screens/denied-mobile.png`

**Rating link, read-only (200), dark**: GET /digest/feedback signed in with a valid token: rating links no longer record ratings, earlier ratings are kept, why, and a link home. Pattern for the 400 and 503 pages.

`mockup/feedback-link.html`; screenshots `screens/feedback-link-desktop.png`, `screens/feedback-link-mobile.png`

### References (inspiration only, from Awwwards)

- [Henc - Awwwards Nominee](https://www.awwwards.com/sites/henc): A sober dark setting where a calm serif voice and lots of air carry authority. I used that as the base: graphite background, off-white serif headlines, few words.
- [The BrAIn - Awwwards Nominee](https://www.awwwards.com/sites/the-brain): A dark technology mood where a single luminous colour signals 'live'. I turned it into the one bright radar-green used for status, sweep and focus only.
- [Traffic Doctor - Awwwards Nominee](https://www.awwwards.com/sites/traffic-doctor): Small technical labels in monospace beside friendly copy, kept from the approved direction as the mono uppercase eyebrows and fact labels.

