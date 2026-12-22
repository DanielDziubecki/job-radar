# Design brief for #141

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: a cited brief, in the radar's own voice

The page keeps Job Radar's dark, editorial style: serif headlines, mono labels, one green accent. It reads like an annotated document. Every claim sits on a hairline row with its sources right under it, as small chips you can open. The offer is the subject and the answer is the body. The facts rail on the right (`.usage`, as on /material and /ask) says how the answer was built: only your material, unsupported claims removed, nothing sent, nothing stored.

## Screens
- **digest.html**: each digest item gets one new row between Why/Gaps and the rating. It has a mono `APPLY` label in the same 96 px label column as Why/Gaps, and an outlined pill **Prepare application** with a document icon, in the same family as the Download PDF pill. It links to `/offers/{offerId}/application`. Its accessible name carries the offer title (`.visually-hidden`). On a phone it is a full-width tap target.
- **application.html** (GET): back link, eyebrow `Application · Not prepared yet`, the offer title as h1 at title size (long titles wrap), then company, salary and URL in one mono line, and a lead. One panel holds a real checkbox (unticked) labelled *Also write a cover letter*, the primary **Prepare application** button and the mono footnote *nothing is sent or stored*.
- **application-answered.html** (POST, letter ticked): the form stays on top with the box ticked and the button reads **Prepare again**. Under a ruled `YOUR APPLICATION` heading, a dashed strip says **2 claims removed:** no matching source: a count only, never the removed text. Then three numbered sections, `01` Fit summary, `02` Talking points and `03` Cover letter, each with a count. Fit claims are set in serif at lead size. Talking points get an accent dot. The letter is one surface sheet with an accent left edge, its sentences split by dashed rules, and a closing line that says Job Radar sends nothing. Every claim ends with `SOURCES` and one chip per cited chunk: `CV §n`, `Project: <title>` or `Note: <title>`, with a matching icon. Each chip is a native `<details>`/`<summary>`. Open, it fills with the accent, takes a full line and shows the chunk as a `blockquote.chunk` on the field colour. No JavaScript.
- **application-no-material.html**: the form stays, and a panel with the dashed-ring radar mark says *Not enough material for this offer.* It explains that nothing was guessed, offers **Add material** (primary, `/material`) and *Check your CV*, and shows no claim sections.
- **application-locked.html**: a copy of the /material locked pattern (lock mark, dashed `locked-box`, *Why it's locked* rail). It has no form, no claims and no chunk text.

Without the cover letter, the page is the answered state without section 03.

## Tokens
The tokens are the same as design/issue-183 (and #136): no new token. `accent` is used only for the dot, the section numbers, the chip icons, an open chip and the primary button. The letter edge uses `space-xs` with `accent`.

## Keep exactly
- Add `application.css` to `Styles/site.css` as written. Its class names (`tick`, `helper`, `part`, `claim`, `cites`, `cite`, `chunk`, `removed`, `letter`) were picked so they don't clash with the existing `.sources`, `.source`, `.check` and `.answer` rules.
- Add the `.apply` block from the end of `digest.css` to site.css.
- The chips must stay `<details>`, and the removed count must show the number only.

### Screens

**Digest with Prepare application**: The latest digest with two items, one with a long wrapping title. Each item has the new Apply row with a Prepare application pill linking to /offers/{offerId}/application.

`mockup/digest.html`; screenshots `screens/digest-desktop.png`, `screens/digest-mobile.png`

**Application page, before submit**: GET state: the offer's title, company, salary and URL, then the form with an unticked cover-letter checkbox and the Prepare application button. No claims yet.

`mockup/application.html`; screenshots `screens/application-desktop.png`, `screens/application-mobile.png`

**Application prepared**: POST with the cover letter ticked: removed-claims count, then fit summary, talking points and cover letter. Each claim has source chips (CV §n, Project:, Note:), and one is open to show its chunk text.

`mockup/application-answered.html`; screenshots `screens/application-answered-desktop.png`, `screens/application-answered-mobile.png`

**Not enough material**: POST where the helper had nothing to cite: the form, then an empty-state panel with the Add material link to /material and no claim sections. The offer title is long and wraps.

`mockup/application-no-material.html`; screenshots `screens/application-no-material-desktop.png`, `screens/application-no-material-mobile.png`

**Locked**: Guard closed (503 on GET, 403 on POST): lock panel and the why-locked rail. No form, no claims, no chunk text.

`mockup/application-locked.html`; screenshots `screens/application-locked-desktop.png`, `screens/application-locked-mobile.png`

### References (inspiration only, from Awwwards)

- [Henc](https://www.awwwards.com/sites/henc): A restrained law-firm style: content set as numbered sections with hairline rules and sober type. I used it for the 01/02/03 section headings and the claim rows.
- [EXACT](https://www.awwwards.com/sites/exact-1): A sober two-colour palette where one accent marks structure, not decoration. Here the green appears only on numbers, source icons, open sources and the primary action.

