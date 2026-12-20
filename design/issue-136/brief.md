# Design brief for #136

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: a quiet shelf of your own work
/material uses the approved dark Job Radar style (#62, #64, #69, #125): graphite background, Georgia headlines, small mono uppercase labels, thin rules and one radar-green accent. **The tokens are exactly those in `design/issue-125/tokens.json`, with nothing added**, so this design needs no new token approval. The page keeps the /profile and /cv layout: a 640 px main column, the `usage` aside on the right and the 720 px breakpoint. The top bar gets **Material** after CV, with `aria-current="page"`.

The page has two jobs, in this order:
1. **Write** an item: a panel form at the top.
2. **Look over** what is stored: the shelf below it.

## Form panel
- A serif title: "Add material" when adding, "Edit project" or "Edit note" when editing.
- **Kind** is a pill-shaped segmented switch made of two real radio inputs (Project, Note). The checked one gets the soft-green fill.
- Mono field labels **Title** and **Description**. The title input is set in Georgia so it reads like a heading.
- A mono count under each field, for example "Up to 200 characters" or "30 of 200 characters". These counts are static and come from the server.
- An `editor-foot` with the privacy line and the primary pill button: **Add item**, or **Save changes** with a quiet **Cancel** link back to /material.
- When editing, a hidden Id field carries the item's id.

## Shelf
- A mono heading "Your material · N", followed by a hairline rule.
- One row per item, newest first. Each row has:
  - a small kind glyph: a green folder for projects, a grey sheet for notes;
  - the mono kind label, green for Project and muted for Note;
  - the title in serif `lead` size, wrapping freely (`overflow-wrap:anywhere`) so a 200-character title stays readable;
  - a mono line with the update time (UTC) and the length.
- The body is never shown in the list.
- **Edit** is a link to `?edit={id}#editor`. **Delete** is a small form posting to `?handler=Delete` with the Id and its own antiforgery token, and it turns red on hover.
- Both buttons have an `aria-label` that names the item.

## States
- **material-empty:** grey dot, the headline "Tell the radar what you've built.", and a dashed box with an empty-radar glyph saying "No projects or notes yet."
- **material:** green dot, the "Saved." status notice, and four items, one with a long wrapping title.
- **material-edit:** the form is filled in. The row being edited gets a green bar on its left, the kind label "Project · editing above" and no Edit button.
- **material-rejected:** red dot and a red `role=alert` saying "Nothing was saved." The invalid field has `aria-invalid`, an inline `field-error` and a red count. An overlong value is cleared, never echoed back. The aside lists the fixed messages.
- **material-locked:** the same layout as the /cv locked page, with the lock mark, "Not shown here." and the dashed "Material hidden · saves and deletes refused" box. There is no form and no list.

## For the developer
- Fold `material.css` into `Styles/site.css`, using tokens only. `mockup/site.css` is just a copy of the existing shared classes.
- No JavaScript.
- **Keep exactly:**
  - the order: form first, then the shelf;
  - no body text in the list;
  - delete as a POST form with its own antiforgery token;
  - an `aria-label` naming the item on Edit and Delete;
  - no echo of an overlong value;
  - a locked page with no form and no stored text, and a public `LockedHeadline` const ("Your material is not available in this environment.");
  - the Material nav link after CV.

## References
Ideas only, nothing copied. From Tirus: a calm list where the kind of each entry shows at a glance. From The F-List: a dense index that stays readable through type contrast, a serif name and mono metadata.

### Screens

**Material: nothing stored yet**: First GET with no items: the add form with Project selected, and a dashed empty shelf saying 'No projects or notes yet.'

`mockup/material-empty.html`; screenshots `screens/material-empty-desktop.png`, `screens/material-empty-mobile.png`

**Material: list after a save**: After adding a note: the 'Saved.' notice, an empty add form, and four items newest first (two projects and two notes, one with a long wrapping title), each with Edit and Delete.

`mockup/material.html`; screenshots `screens/material-desktop.png`, `screens/material-mobile.png`

**Material: editing a project**: GET ?edit={id}: the form filled with the stored title and body, Save changes and Cancel, and the edited row marked with a green bar in the list.

`mockup/material-edit.html`; screenshots `screens/material-edit-desktop.png`, `screens/material-edit-mobile.png`

**Material: save refused**: An overlong title: red alert 'Nothing was saved.', the invalid title cleared with its inline error and red count, the body kept, the list unchanged, and the aside listing the fixed messages.

`mockup/material-rejected.html`; screenshots `screens/material-rejected-desktop.png`, `screens/material-rejected-mobile.png`

**Material: locked in this environment**: Guard closed (503/403): the locked headline, the lock panel and 'Material hidden · saves and deletes refused'. No form, no list and no stored text.

`mockup/material-locked.html`; screenshots `screens/material-locked-desktop.png`, `screens/material-locked-mobile.png`

### References (inspiration only, from Awwwards)

- [Tirus: Voice Notes & Tasks - Awwwards Nominee](https://www.awwwards.com/sites/tirus-voice-notes-tasks): A personal notes tool that stays calm: each entry shows its kind at a glance, and the list stays quiet. Here that becomes the kind glyph and mono kind label on each shelf row.
- [The F-List 2026 - Awwwards Nominee](https://www.awwwards.com/sites/the-f-list-2026): A dense index that stays readable through type contrast alone: a large name and small mono metadata between hairline rules. It shaped the shelf rows.

