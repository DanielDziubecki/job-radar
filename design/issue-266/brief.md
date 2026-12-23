# Design brief for #266

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The approved dark style for /sources stays as it is (tokens copied exactly from #267 and #309). Only the new Board kind's states are designed here. The test read is the key moment: the owner should *see* the board before trusting it. So the preview looks like a small radar return: numbered sample offers like blips, the filter split into two parts, and the owner's own check of the board's terms always shown above Confirm.

## Screens
- **sources-board-new**: the Website switch gets a third option, **Job board (by address)**, with the same globe icon #267 uses for board rows. While Board is checked, a **Board address** row shows under Name, in mono because it is a setting, not prose. CSS `:has()` shows it, so no JavaScript is needed (the server may also render it only for Board). The check button reads **Set up and test-read**. There is no direct save for Board: the foot says a board is saved only after its test read.
- **sources-board-preview** (AC2, AC3, AC4): the accent-edged `.preview` well is titled 'The test read found *3 offers*' and marked Not saved yet. Below it come the sample offers (serif title, mono URL, numbered 01–03), then a two-column `.split`. On the left, **Applied by the board** uses solid accent chips. On the right, **Judged after reading** uses dashed chips. A `.terms` reminder sits on an accent rule. The form carries only `PendingSetup`, never a plan or criteria JSON. Confirm and save is the primary button; Cancel is a plain link to /sources.
- **sources-board-robots** (AC6): a red `.robots` note sits above the samples. It is a warning, not a refusal, and Confirm stays. The same page covers the long cases: a long wrapping address, a long sample title, a sample with no title ('No title on the listing', italic and muted), and an empty filter, where both lists say 'None'.
- **sources-board-refused-pl** (AC5, AC12, Polish): a dashed red `.refusal` block with one plain sentence per code and the code small (`sign_in_required`). It has no preview, no Confirm and no pending id. Only Cancel remains.
- **sources-board-edit** (AC8): the edited row has the accent side bar. A `.saved-setup` strip ('Read plan saved') holds **Work it out again**, which posts the Board check with the Id. The hint says the saved plan stays until confirm (AC9).
- **sources-board-invalid** (AC7, AC11): the address field error through the existing `.field-error`, plus the `setup_expired` message as the existing `.notice-stop`.

## For the developer
Fold the 'New in #266' part of `sources.css` into `Styles/site.css`. Everything above it is the #240 and #267 style, unchanged. Use tokens only. Keep these exactly: solid chips for applied and dashed chips for judged; the terms reminder on every preview; the robots note never hiding Confirm; samples capped at what BoardTestRead returns (up to 5). Every text goes through the .resx and .pl.resx pairs.

### Screens

**Add a job board by address**: The editor with the third Website option checked: Name, Board address and Filter, and the Set up and test-read button. A board has no direct save before its test read.

`mockup/sources-board-new.html`; screenshots `screens/sources-board-new-desktop.png`, `screens/sources-board-new-mobile.png`

**Test-read preview**: After the check: 3 sample offers, 1 criterion applied by the board, 2 judged after reading, the terms and robots.txt reminder, a pending-setup id only, then Confirm and save or Cancel.

`mockup/sources-board-preview.html`; screenshots `screens/sources-board-preview-desktop.png`, `screens/sources-board-preview-mobile.png`

**Preview with robots.txt warning**: The robots.txt warning above the samples with Confirm still available. Also shows long cases: a long address, a long title, an untitled sample, 5 samples, and an empty filter with both lists empty.

`mockup/sources-board-robots.html`; screenshots `screens/sources-board-robots-desktop.png`, `screens/sources-board-robots-mobile.png`

**Board refused (Polish)**: A refusal (sign_in_required) in pl-PL: a plain localized message with the code shown small, and no preview, Confirm or pending id.

`mockup/sources-board-refused-pl.html`; screenshots `screens/sources-board-refused-pl-desktop.png`, `screens/sources-board-refused-pl-mobile.png`

**Edit a board: Work it out again**: GET ?edit for a saved Board source: name, address and filter filled in, the edited row highlighted, and the Work it out again button that posts the check with the Id. The saved plan stays until confirm.

`mockup/sources-board-edit.html`; screenshots `screens/sources-board-edit-desktop.png`, `screens/sources-board-edit-mobile.png`

**Invalid address and expired setup**: The Address field error for a non-http(s) address (AC11) and the setup_expired notice after a Confirm with an unknown or expired pending id (AC7).

`mockup/sources-board-invalid.html`; screenshots `screens/sources-board-invalid-desktop.png`, `screens/sources-board-invalid-mobile.png`

### References (inspiration only, from Awwwards)

- [Crusoe – AI Tokenomics Decoded](https://www.awwwards.com/sites/crusoe-ai-tokenomics-decoded): Data shown as small labelled groups with mono captions over serif content, so a technical result reads calmly. This shaped the numbered sample list and the two labelled criteria panels.

