# Design brief for #411

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
This is a copy change, not a new look. The approved /sources style from design/issue-424 is used exactly: dark paper, serif headings, mono labels, the red dashed refusal well (#352) and the departures-board batch rows (#362). The tokens are the same, so per ADR-098 this design can go on without approval. Only the sentence inside the refusal changes. It now says what the radar tried, in one plain paragraph that ends with the counts in brackets, written as `label: number` (EN `pages opened: 7`, `reading attempts: 3`; PL `otwarte strony: 7`, `próby odczytu: 3`), then `Nothing was saved.` / `Nic nie zostało zapisane.`

## Screens
- **sources-refused-listing**: single form, `no_listing_found`, 7 pages. The sentence no longer asks the owner to point at the list of offers.
- **sources-refused-plan-pl**: single form in Polish, `plan_no_offers`, 6 pages and 3 attempts.
- **sources-refused-blocked**: `blocked` after a 403. The sentence says only that the board refused the radar. There is no retry, other address or other network hint.
- **sources-batch-refused**: a finished batch of 8 rows: one added, then one failed row for each of the 7 named codes, each with its own counts. Row 05 has a long host that wraps.
- **sources-batch-refused-pl**: the AC6 batch in Polish (no_listing_found 5, plan_no_offers 4/2, blocked 1).

## Sentences (EN; PL in the mockups)
- no_listing_found: The radar opened pages of this board looking for its job list and found none (pages opened: {0}).
- plan_no_offers: The radar found what looked like this board's job list, but none of its reading attempts read any offers (pages opened: {0}, reading attempts: {1}).
- no_offers: The radar found this board's job list, but the test read showed no offers on it (pages opened: {0}).
- blocked: The board refused the radar's requests (pages opened: {0}).
- sign_in_required, setup_cost_limit, setup_failed: the old sentence with the counts added. test_read_failed and not_configured follow the same pattern.

## Keep exactly
- Show pages first, then attempts.
- Show attempts only for codes where plans were tried (plan_no_offers, setup_cost_limit). Leave a 0 out.
- Numbers use the current culture.
- No URL path, selector or page text in any sentence.
- The `Reason: <code>` line stays.
- The address hint and aside copy are unchanged.
- Developer CSS: only the small `New in #411` block in mockup/sources.css (tabular numbers and a measure cap on the refusal text and the failed batch note).

### Screens

**Single form: no job list found (EN)**: Board setup refused with no_listing_found after 7 pages opened. The reworked sentence has the count and no 'point at the list of offers' advice.

`mockup/sources-refused-listing.html`; screenshots `screens/sources-refused-listing-desktop.png`, `screens/sources-refused-listing-mobile.png`

**Single form: plan read no offers (PL)**: Polish refusal for plan_no_offers with both counts (6 pages opened, 3 reading attempts), worded differently from the no_listing_found and no_offers sentences.

`mockup/sources-refused-plan-pl.html`; screenshots `screens/sources-refused-plan-pl-desktop.png`, `screens/sources-refused-plan-pl-mobile.png`

**Single form: board refused the radar (EN)**: A 403 maps to blocked. The sentence says the board refused the radar's requests, with the page count and no workaround.

`mockup/sources-refused-blocked.html`; screenshots `screens/sources-refused-blocked-desktop.png`, `screens/sources-refused-blocked-mobile.png`

**Batch panel: one row per refusal code (EN)**: Finished batch of 8: one added and 7 failed rows (no_listing_found, plan_no_offers, no_offers, blocked, sign_in_required, setup_cost_limit, setup_failed), each with its own counts. One long host wraps.

`mockup/sources-batch-refused.html`; screenshots `screens/sources-batch-refused-desktop.png`, `screens/sources-batch-refused-mobile.png`

**Batch panel: three codes with their own counts (PL)**: The AC6 batch in Polish: no_listing_found (5 pages), plan_no_offers (4 pages, 2 attempts) and blocked (1 page). Nothing added.

`mockup/sources-batch-refused-pl.html`; screenshots `screens/sources-batch-refused-pl-desktop.png`, `screens/sources-batch-refused-pl-mobile.png`

