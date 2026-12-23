# Design brief for #272

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The approved dark /sources style stays exactly as it is: the tokens are copied unchanged from #307/#309, and the #266 test-read preview (numbered samples, applied/judged split, terms reminder, Confirm) is kept as built. This ticket adds two things inside that preview: **per-offer field marks** and an **offer-pages status**. The idea is a calm instrument readout. Each checked sample gets a small three-cell strip, Pay · Contract type · Requirements, that reads like a row of gauges under the offer's title and URL.

## Screens
- **sources-board-fields** (AC1, AC2, AC10): a plan with a detail part. Under the preview subtitle sits a quiet `.pages` strip: 'Offer pages · Working · 3 of 3 opened pages read', with an accent dot. Each of the first 3 samples carries a `.fieldcheck`: a mono caption 'From its offer page', then the `.marks` strip. **Found** is accent-strong with a check icon. **Not found** is red text with a cross icon, on a faint stop-soft cell, so a missing pay is visible at a glance (sample 02). Samples 04 and 05 are past `OfferPageCap` and render as plain #266 rows. A `.cap-note` footnote below the list says why. This settles the critic's open point: only checked samples get marks.
- **sources-board-pages-broken** (AC6, AC11): every page failed. A red `.pages-broken` note, styled like the robots warning, says 'No sample offer page could be read' and that the plan's offer-page part doesn't work. Like robots, it never hides Confirm; Cancel saves nothing. Each sample's caption reads 'Offer page not read' with its fixed code (`fetch_failed`, `host_not_allowed`, `not_found_on_page`). All three marks read **Not checked** (muted italic, no icon), followed by one plain sentence per code.
- **sources-board-listing-pl** (AC7, AC8, AC5, Polish): no detail part. The strip reads 'Strony ofert · Nieużywane' with a muted dot, and the captions read 'Z listy ofert' with a list icon. One sample is all found. One is not checked with `extraction_failed`. One is not checked with `cost_limit`. This shows the not-checked reasons (`extraction_unavailable` follows the same pattern) and that the long Polish labels fit.

## Layout and responsiveness
At 1440 px the marks are a 3-column grid separated by hairlines. At 390 px they stack into three rows, with the name on the left and the state on the right. The aside explains Found / Not found / Not checked.

## Tokens
The same tokens as #307/#309. Found uses `accent-strong`. Not found uses `stop` on `stop-soft`. Not checked uses `muted` in italic. Captions and codes use `font-mono` at `meta` size. Cells use `surface` inside the `field` well.

## For the developer
Fold only the 'New in #272' part of `sources.css` into `Styles/site.css`; everything above it is the existing #240/#266 style. Keep these exactly:
- found, not found and not checked are told apart by text and icon, never by colour alone;
- the not-working note never hides Confirm;
- marks appear only on checked samples, plus the cap footnote;
- reason codes are shown small, after a plain sentence;
- every string goes through the `.resx` and `.pl.resx` pairs.

### Screens

**Test read with field checks**: A plan with a detail part, offer pages working: 5 samples, the first 3 checked from their pages. Sample 02 has pay not found; the others are all found. Samples 04 and 05 are plain rows with a cap footnote.

`mockup/sources-board-fields.html`; screenshots `screens/sources-board-fields-desktop.png`, `screens/sources-board-fields-mobile.png`

**Offer pages not working**: Every sample page failed: the red notice that the offer-page part doesn't work, each sample with its code (fetch_failed, host_not_allowed, not_found_on_page) and Not checked marks. Confirm stays.

`mockup/sources-board-pages-broken.html`; screenshots `screens/sources-board-pages-broken-desktop.png`, `screens/sources-board-pages-broken-mobile.png`

**No offer pages, Polish**: pl-PL, a plan without a detail part (offer pages 'not used'), fields read from the listing: one sample all found, one not checked (extraction_failed), one not checked (cost_limit).

`mockup/sources-board-listing-pl.html`; screenshots `screens/sources-board-listing-pl-desktop.png`, `screens/sources-board-listing-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Crusoe – AI Tokenomics Decoded](https://www.awwwards.com/sites/crusoe-ai-tokenomics-decoded): Small labelled data cells with mono captions over serif content. That shaped the three-cell field strip with mono labels under each serif sample title.
- [Status Is UP — Uptime Enablement](https://www.awwwards.com/sites/status-is-up-uptime-enablement): Status shown as a single word plus a dot or icon rather than a colour block. That shaped the Working / Not used strip and the icon-plus-word marks.

