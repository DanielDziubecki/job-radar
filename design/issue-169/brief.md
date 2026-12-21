# Design brief for #169

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
/sources uses the product's approved dark style unchanged: the same tokens as #136 and #177, with the Georgia serif for headings, mono labels and the single mint accent. The page should read like a quiet control desk. Each source is one row of an instrument board, and every row answers the same question: *did it run, and did it work?*

Layout matches /material: a 640px main column and the radar side panel on the right. On mobile the panel stacks under the column.

## Screens
- **sources.html** shows the list with a Saved notice and 4 sources. Each row has the following parts, top to bottom:
  - a kind tag (justjoin.it, No Fluff Jobs or RSS / Atom, each with its own small SVG icon);
  - an Enabled/Disabled state with a dot;
  - the name in serif. A long name wraps and a long URL breaks anywhere.
  - a mono `Address` and `Filter` list. A missing filter shows a muted "None".
  - a **fetch strip**:
    - success: the time as `d MMM yyyy, HH:mm UTC` and **N** offers read;
    - failure: a stop-tinted strip with the stored safe code in a `code` chip, rendered as plain encoded text;
    - never fetched: a dashed strip that reads "Never fetched".
  - Edit and Remove link buttons, top right.

  A disabled row recedes: the name turns ink-soft and the kind tag gets a dashed border. The list comes **above** the form because the fetch status is what the owner checks most often.
- **sources-empty.html**: the dashed radar empty state (AC1), then the add form.
- **sources-edit.html** (`?edit=id`): the row being edited gets the accent bar and `aria-current`, and its Edit link is hidden. The form shows "Edit source", the hidden Id, Cancel and Save changes. The Enabled switch is off here (AC3).
- **sources-rejected.html**: the stop notice, then the form moves **above** the list. The refused Address field is empty, with aria-invalid, the fixed message and "31 of 2,000 characters sent". The submitted text is never echoed (AC6).

## Form
Name (serif, 100 max) → Kind as a 3-way segmented radio → Address (mono, `type=url`) → Filter (optional) → **Enabled**. Enabled is a real `<input type=checkbox name=Enabled value=true>` drawn as a switch with CSS only. The edit hint says that changing the kind, address or filter resets the fetch history, because `OfferSource.Replace` does that.

## Developer must keep
- Fold `site.css` (copied unchanged from main) and the `sources.css` rules into `Styles/site.css`. Use tokens only.
- Add the nav link after Material with `aria-current="page"`.
- Use the fetch-strip classes `fetch-ok`, `fetch-failed` and `fetch-never`. Leave the failure code as a stored code; never show an exception message.
- Put the source name in every Edit/Remove `aria-label`, and keep the visible focus rings.
- Kind values are `Rss`, `JustJoinIt` and `NoFluffJobs`.

### Screens

**Sources · list with fetch status**: Four sources after a save: two enabled sources that fetched (one OK, one failed with a safe code), one never fetched, and one disabled. The add form with the Enabled switch sits below the list.

`mockup/sources.html`; screenshots `screens/sources-desktop.png`, `screens/sources-mobile.png`

**Sources · empty**: No stored source: the empty-state line, the add form with all three kinds, and the Sources nav link marked current (AC1).

`mockup/sources-empty.html`; screenshots `screens/sources-empty-desktop.png`, `screens/sources-empty-mobile.png`

**Sources · editing a source**: The ?edit=id state: the edited row is marked, and the prefilled form has the Enabled switch off, Cancel and Save changes (AC3).

`mockup/sources-edit.html`; screenshots `screens/sources-edit-desktop.png`, `screens/sources-edit-mobile.png`

**Sources · save refused**: Invalid address: a stop notice, the field marked with the fixed message and the sent length only, with no echo of the input. The stored list is unchanged (AC6).

`mockup/sources-rejected.html`; screenshots `screens/sources-rejected-desktop.png`, `screens/sources-rejected-mobile.png`

### References (inspiration only, from Awwwards)

- [Status Is UP — Uptime Enablement](https://www.awwwards.com/sites/status-is-up-uptime-enablement): Uptime status as a calm, glanceable signal: each row gets one strip whose colour alone says ok, failed or not yet run. That became our fetch strip.
- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Dark dashboard restraint: small mono labels over quiet surfaces, with the accent kept for live/on states only. That became our Enabled dot and switch.

