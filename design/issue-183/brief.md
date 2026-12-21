# Design brief for #183

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
Nothing new in the look. The download is one more column in the CV history that #177 already approved. It uses the dark Job Radar style, and the tokens are copied exactly from `design/issue-177/tokens.json`. Each offer card still reads Why → Gaps → CV → Your rating. The only change is that a **Ready** version row now ends in a **Download PDF** link.

## The CV history as a ledger (latest.html, AC1–AC3)
- `.cv-list` is now a three-column grid: time | status | download. Each `<li>` is a `subgrid`, so the status pills line up in one column, and the download links line up in another, right-aligned. Generating and Failed rows leave the third column empty. They have **no link and no disabled button**, as AC3 requires.
- The link is a quiet outlined pill: `--color-field` fill, a `--color-line-strong` border and `--color-ink` text, with a download-arrow icon in `--color-accent` and the word `PDF` in mono `--color-muted`. On hover and focus the border turns `--color-accent` and the text `--color-accent-strong`. The focus ring is the shared `--shadow-focus`. The green Ready pill stays the row's state, and the link stays its action, so the two don't compete.
- The visible text is `Download PDF`. A visually hidden suffix (`, CV version of Sat, 19 Dec 2026, 08:47`) gives each link a unique accessible name, because one card can have several Ready rows.
- `href` is `/cv/offers/{offerId}/versions/{uploadId}/download`, built from the row's identity, never from the digest item or the current upload.
- Card 01 shows four versions: Generating (no link), Ready, an older Ready after a CV replacement, and Failed (no link). Card 02 is rated 👎 and keeps its Ready link (AC2). Card 03 is unrated with no CV row. Card 04 has only a Generating version and no link.

## Mobile (390 px)
The list has two columns. Time and status share the first line. The download becomes a full-width, centred tap target below them, `--space-xxl` tall to match the vote buttons. The timeline node moves to the first line.

## Locked (details-locked.html, AC4)
Unchanged from #177: the banner and the per-card locked notes, with no CV section and no download link, even on a 👍 offer that has Ready versions.

## For the developer
- Take `.cv-list`, `.cv-list li`, `.cv-time`, `.cv-list .status`, `.cv-download*`, `.visually-hidden` and the mobile rules from `mockup/digest.css` into `src/JobRadar.Api/Styles/site.css`. They replace the flex layout #177 used for `.cv-list li`.
- In `_Digest.cshtml`, render the `<a class="cv-download">` only when `version.Status == Ready` and the page is not locked. Put it after the status span, with the SVG `aria-hidden` and the hidden suffix built from the row's ShortDate and Time. Don't add a `download` attribute: the server sets the attachment filename.
- Tokens only, no raw values.

### Screens

**Latest digest with PDF downloads**: Guard open. Ready rows get an aligned Download PDF link and Generating or Failed rows get none. It shows two Ready versions on one offer, a 👎 offer that keeps its link, an unrated card, and a card with only a Generating version.

`mockup/latest.html`; screenshots `screens/latest-desktop.png`, `screens/latest-mobile.png`

**Archived digest, private data locked**: Guard closed: the banner and locked notes, with no CV section and no download link, even on a 👍 offer that has Ready versions.

`mockup/details-locked.html`; screenshots `screens/details-locked-desktop.png`, `screens/details-locked-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): On a calm dark surface, the state is a small chip and the action is a quieter outlined control beside it. Only the live state carries colour, so the action doesn't shout over the status.

