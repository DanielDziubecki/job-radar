# Design brief for #245

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This keeps the approved dark editorial digest exactly as it is. The tokens are unchanged from `design/issue-183/tokens.json`, the newest approved style, which is also what `src/JobRadar.Api/Styles/tokens.css` holds. The only new element is the **criteria mark**. It is a small mono chip that sits in `.offer-sub` right after the salary, because the salary and a source's criteria are judged together. Marks are caveats, not verdicts. So they use no green (green means 'good fit' or 'Ready' here) and no red (red means rejected or failed). Shape, icon and text carry the meaning, never colour alone.

## The two marks
- **uncertain: <label>**: a pill with a solid border (`--color-line-strong`) on `--color-surface`, with a half-filled circle icon. The prefix `uncertain:` is in `--color-muted` and the label (`B2B`) in `--color-ink`, so the eye lands on the criterion. There is one chip per mark, in criteria order, and they wrap.
- **not checked**: the same pill with a dashed border and a transparent background, and a dashed circle with a dash inside, all in muted and soft ink. It looks clearly weaker than 'uncertain', because nothing was judged.
- **No marks** (a source without criteria, an RSS or configured source, an older item with null marks, or all criteria met): nothing is rendered, with no wrapper and no placeholder. The card is exactly as today.
- 'Salary not given' keeps its current muted style. A mark can sit next to it (offer 3 in `latest.html`).

## Screens
- `latest.html`, guard open, five offers: 150 PLN/h with no marks; a long wrapping title with `uncertain: B2B`; no salary with two uncertain marks; `not checked`; an RSS offer with no marks.
- `details-locked.html`, guard closed: the marks still show next to the salary. They are source data, not profile data, so this follows the spec. The page also has an older item with null marks that shows none (AC9).

## Mobile (390 px)
`.offer-sub .marks` takes `flex-basis: 100%`, so the chips get their own line under the company and salary instead of breaking the salary in the middle.

## For the developer, keep exactly
- Markup: `<span class="marks"><span class="visually-hidden">Source criteria: </span><span class="mark mark-uncertain">svg + <span><span class="mark-kind">uncertain:</span> B2B</span></span></span>`. For not checked, use `mark mark-unchecked` with the text `not checked`. Render `.marks` only when the list is non-empty.
- The visible text must read exactly `uncertain: B2B` and `not checked` (use the shared constants in DigestRenderer).
- Add the `.marks`, `.mark`, `.mark-kind` and `.mark-unchecked` rules and the 720 px rule from `mockup/digest.css` (the #245 block) to `Styles/site.css`. In `.offer-sub`, change `align-items` to `center` and the row gap to `--space-sm`, so the chips line up with the salary text. Icons are `aria-hidden` and the `title` is only a hint.
- Add the docs/features/digest-ratings.md table row: criteria marks shown / shown.

## References
The Awwwards searches gave little that fits a status chip. I took only an idea from two restrained, mono-labelled dark sites: quiet outlined labels that sit inside a line of text instead of coloured badges.

### Screens

**Latest digest with criteria marks (guard open)**: Five offers: no marks (150 PLN/h meets B2B), 'uncertain: B2B' on a long wrapping title, two uncertain marks next to 'Salary not given', 'not checked', and an RSS offer with no marks.

`mockup/latest.html`; screenshots `screens/latest-desktop.png`, `screens/latest-mobile.png`

**Digest details, private data locked**: Guard closed: reasons are hidden, but 'uncertain: B2B' and 'not checked' still show next to the salary. An older item with null marks shows none (AC9).

`mockup/details-locked.html`; screenshots `screens/details-locked-desktop.png`, `screens/details-locked-mobile.png`

### References (inspiration only, from Awwwards)

- [Status Is UP — Uptime Enablement](https://www.awwwards.com/sites/status-is-up-uptime-enablement): Status is told with a shape and a short word as well as a colour, so a mark still reads in a quiet monochrome UI.
- [RUNOUT](https://www.awwwards.com/sites/runout): Small mono metadata chips that sit inline with the text line, outlined rather than filled, so they add information without shouting.

