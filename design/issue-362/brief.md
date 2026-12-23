# Design brief for #362

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The batch form is a sibling of the single-board editor, not a new page style. The tokens are exactly those of #371, the newest approved style, and nothing on /sources that exists today changes. The new form uses the same `.panel`, mono labels, filter-choice cards and Enabled switch, so the owner sees one familiar language. Two things are new and get the care:

- **The address list.** A mono textarea with a ruled hairline gutter (`.batch-list`), so it reads like a list you paste into a terminal. A small `At most 20` gauge sits under it. When there are too many addresses it turns red (`21 / 20`).
- **The summary panel.** It works like a departures board. A serif title ('Setting up 6 boards' / 'Gotowe: 3 portale') sits next to a mono state ('3 of 6 done' with the sweep, or 'Finished'). Below it, a **strip** with one cell per address gives the whole batch at a glance: green added, grey duplicate, red invalid or failed, an accent outline while being set up, a hollow cell while waiting. Then come totals with large serif numbers, then one row per address: index, **host only** in mono, and a status pill on the right. A failed row carries its plain `Refusal_<code>` sentence under the host, edged in red.

## Screens
- **sources-batch.html**: the form after the list, with 3 addresses pasted, one saved filter picked (its preview shown), 'No filter' on its own row (no 'New filter' choice), Enabled on, and the primary button 'Set up these boards'.
- **sources-batch-running.html**: `/sources?batch=demo` mid-run. All six statuses appear, including a long host that wraps. The panel sits under the lead, above the list, with `data-batch-url` and `data-batch-finished="false"` and a no-JS 'Refresh status' link. The added row already appears in the list with a green left tick (`.source-new`).
- **sources-batch-done-pl.html**: AC2 in Polish, finished: 1 dodano, 1 pominięto jako duplikat, 1 nieprawidłowe. There is no polling marker and no refresh link.
- **sources-batch-refused.html**: a refused POST (200). The batch form moves first and shows its own errors: the textarea error (21 lines) and the unknown-filter error on its fieldset. The mockup shows both at once only for review; the handler may stop at the first. The single-board editor shows neither (keep the batch errors in their own properties).
- **sources-batch-gone.html**: an unknown or expired batch. A dashed, quiet panel says 'This batch is no longer available.', with no strip and no refresh. The list and both forms stay.

## Keep exactly
- Copy only the 'New in #362' block of `mockup/sources.css` into `Styles/sources.css`. Everything above it is the live style, copied only so the mockup renders on its own.
- Status classes: `status-waiting`, `status-working`, `status-added`, `status-duplicate`, `status-invalid` and `status-failed`, mapped once to strip classes `is-*`. Each has one resource key.
- The panel is `<section id="batch-status" data-batch-finished>`. While running it carries `data-batch-url`; the script swaps only this element. It is the root element that `?handler=BatchStatus` returns.
- Show the host (`Uri.Host`), or the trimmed line cut to 60 characters in italic (`.batch-host-raw`), never the full address.
- The row names in the list come from M1-T1; the mockup shows the host as a stand-in.

### Screens

**Sources: Add several boards form (EN)**: The batch form after the list: a mono address textarea with 3 lines, saved filters plus 'No filter' (no new-filter option), Enabled on, and a primary 'Set up these boards' button.

`mockup/sources-batch.html`; screenshots `screens/sources-batch-desktop.png`, `screens/sources-batch-mobile.png`

**Sources: batch running (EN)**: /sources?batch=demo while running: all six statuses (added, duplicate, failed with its refusal sentence, being set up, waiting), the polling marker and the no-JS refresh link; the added row is already in the list.

`mockup/sources-batch-running.html`; screenshots `screens/sources-batch-running-desktop.png`, `screens/sources-batch-running-mobile.png`

**Źródła: partia zakończona (PL)**: AC2 finished, in Polish: 1 dodano, 1 duplikat, 1 nieprawidłowe, with hosts only and no polling marker; the new row is listed with the saved filter and its own actions.

`mockup/sources-batch-done-pl.html`; screenshots `screens/sources-batch-done-pl-desktop.png`, `screens/sources-batch-done-pl-mobile.png`

**Sources: batch refused (EN)**: A refused Batch POST (200): the batch form comes first with the 21-address error on the textarea and the unknown-filter error on its fieldset; nothing started.

`mockup/sources-batch-refused.html`; screenshots `screens/sources-batch-refused-desktop.png`, `screens/sources-batch-refused-mobile.png`

**Sources: batch no longer available (EN)**: Unknown or expired batch id: a quiet dashed 'This batch is no longer available.' panel with no polling and no refresh link; the source list stays.

`mockup/sources-batch-gone.html`; screenshots `screens/sources-batch-gone-desktop.png`, `screens/sources-batch-gone-mobile.png`

