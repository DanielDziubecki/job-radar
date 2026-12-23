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
