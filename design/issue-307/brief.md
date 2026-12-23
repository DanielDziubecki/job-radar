# Design brief for #307

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This keeps the approved dark /sources style from #234/#245, and **the tokens are exactly the same**. Nothing about the page's look changes. All the new work happens inside one place, the **check region**: a `div.check-region#check-region` with `aria-live="polite"`. It sits in the editor form between the Check row and the switches, which is where the `section.reading` is today. When it has no content it takes no space (`:empty { display:none }`). The rest of the page stays still.

## States
- **Checking** (`sources-checking.html`): the button keeps its label and gets `disabled` + `aria-busy="true"`. Its magnifier icon is swapped for the radar sweep already used by the Running… strip, on an accent-soft background, so the button itself shows that work is going on. The region shows a `.check-status.check-checking` strip with the italic serif line *Checking your filter…*, a short detail line and a thin scanning line. That scanning line is the page's only moving part, and it stops under `prefers-reduced-motion`.
- **Checked** (`sources-checked.html`): the approved reading box, unchanged (criteria, aspect labels, Couldn't use). The hidden `CheckedFilter`/`Criteria` inputs now live inside the region. A long criterion wraps in its column. `role="status"` moves off the section because the region is now the live region.
- **Failed** (`sources-check-failed.html`): the same strip shape in stop colours, with a solid border and a ! icon. It uses the `NoticeFailed` wording split into a title and a detail, and the text stays in the fields.
- **Timed out** (`sources-timeout-pl.html`, in Polish, so the longer strings are seen): stop colours with a **dashed** border and a clock icon, so a time-out reads as different from a failure.
- **Text changed** (`sources-text-changed.html`): a neutral dashed strip with a pencil icon and *The text changed since the check.* There are no criteria and no hidden fields. This is how the user sees why confirming isn't offered.
- **Field error** (`sources-field-error.html`): the `_SourceFieldError` markup inside a stop-soft box in the region, with the message in ink so it reads at full contrast.

The status strips are the same height as the reading box's top, so swapping one for another barely moves the form.

## Tokens
The new rules use only existing tokens: `accent`/`accent-soft`/`accent-strong` for checking, `stop`/`stop-soft` for failed and timed out, `line-strong`/`muted` for stale. The title is `font-serif` at `font-size-lead`, the detail is `font-size-small` in `ink-soft`, the padding is `space-md`/`space-lg`, and the corners are `radius-md`.

## Developer must keep
The region id and `aria-live`, the classes `check-status check-checking|check-failed|check-timeout|check-stale` and `check-errors`, and `aria-busy` on the button (that is what the CSS hooks onto). The script builds the checking, failed, timed-out and changed strips from the form's `data-msg-*` attributes. Each detail line needs its own localized string, or it is dropped (the title alone is enough). Fold the rules marked `#307` in `mockup/sources.css` into `Styles/site.css`.

### Screens

**Check filter: checking**: Right after the click: the button is disabled and aria-busy with the radar sweep, and the region shows 'Checking your filter…' with a scanning line. The fields keep their values.

`mockup/sources-checking.html`; screenshots `screens/sources-checking-desktop.png`, `screens/sources-checking-mobile.png`

**Check filter: criteria swapped in**: A successful scripted check: the region holds the hidden CheckedFilter/Criteria fields and the approved reading box (3 criteria, one long and wrapping, plus one unusable part).

`mockup/sources-checked.html`; screenshots `screens/sources-checked-desktop.png`, `screens/sources-checked-mobile.png`

**Check filter: failed**: A 500 or network failure: a stop-coloured strip with 'The filter could not be checked.' A long filter stays in the field and the button is enabled again.

`mockup/sources-check-failed.html`; screenshots `screens/sources-check-failed-desktop.png`, `screens/sources-check-failed-mobile.png`

**Check filter: timed out (Polish)**: The time-out state in Polish, with no sources yet: a dashed stop strip with a clock icon, 'Sprawdzanie trwało za długo.', and the longer Polish strings.

`mockup/sources-timeout-pl.html`; screenshots `screens/sources-timeout-pl-desktop.png`, `screens/sources-timeout-pl-mobile.png`

**Check filter: text changed**: The filter was edited after a check: the criteria and hidden fields are gone, and a neutral dashed strip says the text changed and to check again.

`mockup/sources-text-changed.html`; screenshots `screens/sources-text-changed-desktop.png`, `screens/sources-text-changed-mobile.png`

**Check filter: field error**: A scripted check with a blank name: the _SourceFieldError 'Write a name.' is shown inside the region. No criteria and no call to the model.

`mockup/sources-field-error.html`; screenshots `screens/sources-field-error-desktop.png`, `screens/sources-field-error-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): On a dark dashboard, only the one live process gets the accent glow and motion. Here that is the checking strip and the button's sweep; everything else stays still.

