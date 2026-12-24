# Design brief for #364

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
No new look. #364 is an MVP ticket and makes no style request, so it keeps the approved /sources style (the tokens of design/issue-307 and #309) unchanged: dark radar ground, serif headings and the sentence, mono meta lines, one green accent. Under ADR-098 it can go ahead without a new approval. The work removes things and makes the hierarchy clearer. The only way to add a source is a board's address.

## Editor (sources.html, sources-empty-pl.html)
- The Website pill switcher (justjoin.it / No Fluff Jobs / Board) is gone. The form posts a hidden `Website=Board`.
- The order is: form head, then Name, then **Board address**, then the sentence, then **Set up and test-read**. The Address row always shows: the `:has(input[name=Website][value=Board]:checked)` rules, `.kind*`, `.count-site`, `.count-board` and `.btn-add` go.
- The address is now the field that names the board, so it reads as an address. It is set in mono at `font-size-small`, with the Board globe glyph in accent inside its left edge (`.address-field`, `.input-address`).
- The footer line is always `FootBoardNew`, and the foot has only Cancel. A board is saved from its preview, as before.
- The usage line and the empty-state text use the spec's new EN/PL copy, which names no board.

## Legacy rows (sources.html, sources-removed-pl.html)
justjoin.it and No Fluff Jobs rows render exactly like today's RSS legacy rows: the kind label from `_SourceKind`, the muted legacy tag, a mono Address line with the stored URL (a long URL wraps with `overflow-wrap:anywhere`), the fetch strip, and **Remove** only. They have no Edit link and no Enable/Disable. A disabled legacy row keeps the dashed kind tag and the soft name. Only RSS rows keep Disable/Enable. Board rows keep Edit. After Remove, the green notice is the existing NoticeRemoved.

## Refused post (sources-refused.html)
A posted JustJoinIt/NoFluffJobs website no longer has a field to show its error under. The editor comes first, as for any refusal. The `unknown_website` text ('Add a job board by its address.') sits in a new `.form-error` stop strip under the form head, with `id="website-error"`. The `legacy_source` refusal uses the same strip. The page notice is the existing NoticeRejected.

## Keep exactly
Tokens unchanged. Reuse `.settings`, `.legacy-tag`, `.notice`, `.notice-stop` and the existing row markup. The only new CSS is `.address-field`, `.input-address` and `.form-error`, marked #364 in mockup/sources.css. Fold them into src/JobRadar.Api/Styles/sources.css.

### Screens

**Sources (EN): Board-only editor and legacy rows**: Four rows: a Board row with Edit; an enabled justjoin.it and a disabled No Fluff Jobs legacy row with the legacy tag, stored URL and Remove only; an RSS row with Disable and Remove. Below them the Board-only editor, with no website switcher.

`mockup/sources.html`; screenshots `screens/sources-desktop.png`, `screens/sources-mobile.png`

**Źródła (PL): empty list, editor filled in**: Empty state with the new PL EmptyText, and the Board editor with a name, a board address and a sentence typed in, before Set up. The usage line shows the new PL UsageWebsite.

`mockup/sources-empty-pl.html`; screenshots `screens/sources-empty-pl-desktop.png`, `screens/sources-empty-pl-mobile.png`

**Sources (EN): posted Website=JustJoinIt refused**: The unknown_website refusal: the NoticeRejected notice, then the editor first with the new 'Add a job board by its address.' strip under the form head (the legacy_source refusal uses the same strip), then the unchanged list.

`mockup/sources-refused.html`; screenshots `screens/sources-refused-desktop.png`, `screens/sources-refused-mobile.png`

**Źródła (PL): after removing a legacy row**: The removed notice after Remove of a justjoin.it row. The remaining list has a Board row with no filter and a disabled No Fluff Jobs legacy row with a long wrapping name and URL.

`mockup/sources-removed-pl.html`; screenshots `screens/sources-removed-pl-desktop.png`, `screens/sources-removed-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Folio N°4.26](https://www.awwwards.com/sites/folio-ndeg4-26): Restraint on a near-black ground: take away rather than add, so the one remaining input (the address) carries the screen. It confirmed keeping the product's existing dark style instead of adding new devices.

