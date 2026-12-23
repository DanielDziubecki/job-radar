# Design brief for #267

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
A quiet, specific alarm inside the approved dark /sources list (#240, tokens of #245 unchanged). A board that can't be read any more is a lasting problem with the board, not a one-off failed fetch, so its status strip is one step louder than `Last fetch failed`. It has a solid `--color-stop` border instead of the soft one, and a thin stop-coloured bar runs down the left edge of the row. Both follow the existing `.source-editing` marker. The rest of the page stays calm, which shows the main point: one board broke, and the run and the digest went on.

## Screen: sources-unreadable.html
Four rows from one run:
1. **Board whose structure changed** (it read offers before). Long name that wraps, filter quote, chips. The strip shows the broken-sweep icon, **Can't be read any more** in uppercase mono stop colour, the run time in UTC and `Reason board_unreadable` in the existing `code.fetch-code`. It shows no `N offers read` and no `Last fetch failed` (AC8). On the right of the strip is a pill link, **Work it out again**, with a circular-arrow icon in the accent colour.
2. **Board that returned HTTP 403 on its first read**: the same state, with no filter (AC2). The status code is not shown, because the reason stays the fixed code.
3. **Working justjoin.it source**: `Last fetch · 37 offers read`, as today.
4. **New board with zero offers that never had any**: `Last fetch · 0 offers read`, unchanged (AC4/AC9).

On 390 px the strip wraps and the link becomes a full-width pill under the reason; the left bar moves in to `--space-sm`.

## Before M1-T7 is merged
Leave the `a.fetch-redo` element out. The strip then ends after the reason. Nothing else changes. The link's href and aria-label (`Work it out again: <name>`) follow M1-T7's setup route; `/sources?setup=<id>#setup` is a placeholder.

## For the developer
- Copy `.source-unreadable::before`, `.fetch-unreadable` and `.fetch-redo` from `sources.css` (the section 'New in #267') into `Styles/site.css`. Every other rule there is the existing #240 style.
- In `_SourcesBoard.cshtml`, branch before the failed or OK strip: when `FailureReason == board_unreadable` (the new shared constant), add the `source-unreadable` class to the `li` and render the new strip. Never render an offers count in that strip.
- New strings go in `_SourcesBoard.resx` and `.pl.resx`: 'Can't be read any more' and 'Work it out again'.
- The kind label 'Job board' and its globe icon are only a placeholder, used if `_SourceKind` has no Board case yet. M1-T4 or M1-T7 own it.
- The text in the aside is context for the mockup only. Keep the real page's aside as it is.
- Tokens only: no raw colours or sizes.

### Screens

**Sources with an unreadable board**: /sources after a run: a changed board and a 403 board both show 'Can't be read any more' with board_unreadable and a 'Work it out again' link. A working justjoin.it row and a new board with 0 offers render as today.

`mockup/sources-unreadable.html`; screenshots `screens/sources-unreadable-desktop.png`, `screens/sources-unreadable-mobile.png`

