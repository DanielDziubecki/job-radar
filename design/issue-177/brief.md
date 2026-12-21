# Design brief for #177

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The CV history becomes one more row in the offer card's record. It uses the dark Job Radar style already approved for the digest (#65, #67), with the tokens from `design/issue-136/tokens.json` unchanged. Each card already reads Why → Gaps → Your rating. A **CV** row now sits between Gaps and the rating row. It uses the same 96px mono-caps label column (`--space-xxxl`), so it looks like part of the card and not like a widget added on top.

## Version list (latest.html, AC1–AC3, AC6)
- The label reads `CV` with the version count under it (`3 versions`, `1 version`). On mobile the count sits inline next to the label.
- The versions are an `<ol>`, **newest first**, joined by a 1px vertical line (`--color-line-strong`). Each version has a small node on that line. The node of the newest version is filled (`--color-ink-soft`); older ones are hollow. Versions are separated by dashed hairlines.
- Each row shows the creation time on the left and the status pill on the right. The time is `ShortDate · Time`, e.g. `Mon, 21 Dec 2026 · 07:12`, with the clock time in `--color-ink`. It sits in a `<time datetime>` element and uses the page time zone. The spec critic asked for the date because versions span days.
- The status pills use the mono font at the `meta` size, and each status has its own icon, so colour is never the only signal. **Generating**: dashed border, dashed-ring icon in the accent colour. **Ready**: check icon, `--color-accent-soft` fill, accent border, `--color-accent-strong` text. **Failed**: cross icon, `--color-stop-soft` fill, `--color-stop` border, ink text. The labels are exactly `Generating`, `Ready` and `Failed`.
- A 👎 item keeps its versions (card 02). An unrated item with no versions shows no CV row at all (card 03, AC7).
- The Ready pill leaves room on the row's right for #183's download link later. This ticket adds no link.

## Upload first (details-no-cv.html, AC4)
This appears when an item is rated 👍, has no versions, and no CV exists. The CV row then holds one line on `--color-accent-soft` with a dashed accent border: a document-upload icon, **A CV must be uploaded first.**, then `Upload your CV →` linking to `/cv`. The unrated card next to it shows nothing.

## Locked (details-locked.html, AC5)
This is the same as today: the existing banner and the per-card locked note, and no CV row even on a 👍 card.

## For the developer
Use `digest.css` from the mockup: the `.cv`, `.cv-label`, `.cv-count`, `.cv-list`, `.cv-time`, `.status-*` and `.cv-needed` rules go into `src/JobRadar.Api/Styles/site.css`. Keep the section → h3 → ol structure, the aria-labels, the icon per status, the newest-first order, and the rule that a locked page renders nothing.

### Screens

**Latest digest with CV history**: Guard open: a 👍 card with three versions (Generating, Ready, Failed, newest first), a 👎 card that keeps its Ready version, an unrated card with no CV row, and a 👍 card with one Generating version.

`mockup/latest.html`; screenshots `screens/latest-desktop.png`, `screens/latest-mobile.png`

**Archived digest, 👍 without a CV**: Guard open, no CV uploaded: the 👍 card shows 'A CV must be uploaded first' with a link to /cv; the unrated card shows no CV row.

`mockup/details-no-cv.html`; screenshots `screens/details-no-cv-desktop.png`, `screens/details-no-cv-mobile.png`

**Archived digest, private data locked**: Guard closed: the existing banner and locked notes, with no CV row, status, time or upload message, even on the 👍 card.

`mockup/details-locked.html`; screenshots `screens/details-locked-desktop.png`, `screens/details-locked-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Dark product dashboard with quiet metadata: states shown as small outlined chips on a calm surface, with emphasis kept for the one live state, not loud coloured badges.

