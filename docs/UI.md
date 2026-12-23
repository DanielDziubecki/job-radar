# UI: how pages respond to the owner

Job Radar's pages are server-rendered Razor Pages. Every form still works without JavaScript; a small
framework-free script (inlined by the page, as in `Pages/Cv.cshtml` or `Scripts/sources-check.js`) may make an
action faster to use, never different in what it does.

## The rule

**A user action updates its own component and shows progress at once; a full reload is for navigation.**

- When the owner does something on a page (checks, rates, previews), only the part of the page that shows the result
  changes. The other fields keep their values, and the scroll position and the focus stay where they were.
- Progress shows on the first frame after the click: the control is disabled (and `aria-busy`), and the place where the
  result will appear says that work is running, in a region announced to screen readers (`aria-live`). A second click
  sends no second call.
- A failure or a time-out is shown in that same place, in the owner's language, and nothing the owner typed is lost.
- Going somewhere else (a link, a saved form that lands on a new state, signing in or out) is a normal page load.
- The server stays the judge: the scripted request is the same handler, antiforgery and owner policy as the plain form
  post, and any check the server makes on save stays in place.

## Example: Check filter on /sources

'Check filter' posts the editor form to `/sources?handler=Check`. `Scripts/sources-check.js` sends the same post with
the header `JobRadar-Fragment: check`, and `SourcesModel.OnPostCheckAsync` answers with the check region alone
(`Pages/_SourceCheck.cshtml`): the criteria, the parts it could not use, a field error or the failed message, and the
hidden `CheckedFilter`/`Criteria` fields. While the call runs, the button is disabled and the region shows 'Checking
your filter…'. Editing the filter afterwards removes the old criteria, so they can't be confirmed for new text; the
save still compares the filter with `CheckedFilter`. Without the script the same post returns the full page.

## Styles

CSS lives in `src/JobRadar.Api/Styles/`. Every `Styles/*.css` file is an embedded resource, and
`Pages/Shared/_Layout.cshtml` inlines all of it through `Stylesheets.All` (`Styles/Stylesheets.cs`). The load order is
fixed: `tokens.css` first, then `base.css`, then every feature file in ordinal name order. A new file in Styles/ is
picked up with no code change.

| File | Holds |
| --- | --- |
| `tokens.css` | the design tokens (colours, type, spacing, radii) as custom properties |
| `base.css` | the layout and the rules several pages share: reset, top bar, language switch, buttons, main, form fields, panels, notices, radar, footer, and the board head, filter quote and criteria chips that /sources and /filters both use |
| `application.css` | /offers/{id}/application |
| `ask.css` | /ask |
| `cv.css` | /cv |
| `digest.css` | the digest pages (latest, archive, details, feedback) |
| `filters.css` | /filters |
| `material.css` | /material |
| `profile.css` | the hard filters on /profile |
| `sources.css` | /sources: the board, the editor, the check region and the board setup |

Where a UI ticket puts its CSS:

- It edits the file of its page or feature, or creates a new one in Styles/ named after it (for example
  `sources.css` for /sources). It never appends to the end of `base.css` or to another feature's file.
- `base.css` takes only rules that several pages share. A rule moves there when a second page starts to use it; a
  rule only one page uses stays in that page's file.
- Values use tokens only: a colour, size, spacing, radius or font is a `var(--…)` from `tokens.css`, never a literal.
- A design brief that says to "fold", "merge", "append" or "add" rules "into Styles/site.css" (or that a mockup's
  CSS "goes into Styles/site.css") was written before the split: that file is gone. It means the feature file of the
  page the brief is about (a /sources brief means `sources.css`, a digest brief `digest.css`), not `base.css` and not
  a new file named site.css.
