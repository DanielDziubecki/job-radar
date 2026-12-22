# Design brief for #240

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The approved Job Radar look stays as it is: dark paper, Georgia for voice, mono for metadata, one green accent. The tokens are unchanged from design/issue-183 and issue-169. The new idea is **the owner's sentence is prose, the radar's reading is a list**. The Filter is a roomy serif textarea, not a mono setting. 'Check filter' sits right under it. The result appears as a framed panel, 'The radar read *3 criteria*', inside the form and above the switches. So the order on the page is: what you wrote, how it was read, then save.

## Screens
- **sources.html**: the main list after a save with Run now. The notice says 'Saved, and running now'. Board rows show the website tag, the name, the filter sentence as an italic quote with a left rule, and the confirmed criteria as small chips. A long No Fluff Jobs name and sentence show how text wraps. A running row swaps the fetch strip for an accent-bordered **Running…** strip with a CSS radar sweep, which stays still under reduced motion. A legacy RSS row is labelled 'older source, can't be edited' and has **Enable/Disable** and Remove, with no Edit link. The add form shows Website (two segments only), Name, Filter, Check filter, Enabled and Run now. There is no Kind and no Address.
- **sources-checked.html**: the result of ?handler=Check. The values are kept. Criteria form a numbered list, with the description in ink and the aspect (Work mode, Contract, Salary floor) in muted mono. Unusable parts sit in a dashed stop-coloured box as quoted text with advice. 'Check again' and 'Confirm and save' are the actions. The hidden CheckedFilter and Criteria fields are drawn in the markup.
- **sources-check-failed.html**: a missing model or a failed call. A stop notice with the fixed text, the typed values kept, no criteria.
- **sources-edit-refused.html**: an older board row with an opaque filter, saved without a check. The row says 'No confirmed criteria yet'. 'Nothing was saved.' shows at the top, plus a field error under the Filter.

## Tokens
The same as main (ADR-098). Accent for the reading panel's border, the criteria numbers, the chip dots and Running…. Stop for failures and unusable parts only.

## The developer must keep
- The serif textarea for Filter (`.input-filter`).
- The reading panel order: criteria, then unusable, inside the form above the switches.
- Chips on rows, the Running… strip, and Toggle in place of Edit on RSS rows.
- The meta refresh `5;url=/sources` only while a run is requested (it is left out of the mockup so the screenshot doesn't move).
- All CSS goes through tokens. Fold sources.css into site.css.

### Screens

**Sources: list and add form**: Shown after saving with Run now. One row is Running…, one board row failed with long text, and a disabled legacy RSS row has Enable/Remove. Below is the new add form: Website, Name, Filter, Check filter, Enabled and Run now.

`mockup/sources.html`; screenshots `screens/sources-desktop.png`, `screens/sources-mobile.png`

**Sources: filter checked**: Response to Check for the Polish sentence: remote only, B2B and at least 100 PLN/h as numbered criteria, one unusable part named, values kept, and Confirm and save. Nothing is saved yet.

`mockup/sources-checked.html`; screenshots `screens/sources-checked-desktop.png`, `screens/sources-checked-mobile.png`

**Sources: filter could not be checked**: A missing model or failed call: a fixed stop notice, typed values kept, no criteria, nothing saved. The board is empty.

`mockup/sources-check-failed.html`; screenshots `screens/sources-check-failed-desktop.png`, `screens/sources-check-failed-mobile.png`

**Sources: editing an older source, save refused**: An existing justjoin.it row with an old opaque filter and no criteria, saved without a check. It shows 'Nothing was saved.' and a field error asking for a check. An enabled RSS row has Disable/Remove.

`mockup/sources-edit-refused.html`; screenshots `screens/sources-edit-refused-desktop.png`, `screens/sources-edit-refused-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): On a dark product dashboard, one live status gets the only accent glow and motion. I used that for the Running… strip and its small radar sweep, and kept everything else still.
- [Flow AI Video (flow ai studio)](https://www.awwwards.com/sites/flow-ai-video-flow-ai-studio): A prompt-first workspace treats the user's text as the hero input. I took that for the Filter: a large prose textarea with the model's reading shown right below it.

