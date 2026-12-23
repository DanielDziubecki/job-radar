# Design brief for #300

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
/ask keeps the dark radar style that is already approved. The tokens are identical to the newest set on main (#309/#297), so nothing new needs approval. The ticket adds one state, `AskPageState.AllowanceUnavailable`, in two variants: **not approved** (no_approval) and **monthly limit reached** (allowance_used_up). It should read as a calm stop, not an error. It reuses the closed allowance panel the application helper got in #297, so both paid actions say no the same way.

## The allowance-closed state (POST refused before any model call)
- **Eyebrow:** `dot-stop` and `Ask · Allowance closed`. The headline and lead stay as they are.
- **Panel `section.panel.allowance.ask-allowance`** sits between the lead and the form with `role="status"`, so it is read first. It has a 4px `--color-stop` rule on top and the gauge mark. The two variants differ in **mark and copy only**:
  - *Not approved:* the inner ring is **dashed** (`.gauge-none`): nothing was ever granted. Headline: *Market questions are not approved.*
  - *Limit reached:* the **full** stop-coloured gauge ring: the grant is all used. Headline: *The monthly question limit is reached.* The text says "the questions of the last 31 days", following the spec critic. It gives no calendar month and no reset date.
  - Both variants have the label `Monthly question allowance`, one paragraph, and the dashed receipt `No model call · Not counted · Question not sent`.
- **The form stays below**, holding the posted question (AC: "keeps the form with the question"). Its textarea's `aria-describedby` starts with `allowance-title`. The form panel drops its shadow and its label goes to `ink-soft`, so the notice leads.
- **There is no count and no remaining balance** (non-goal). There is no failure-type block either.
- **Right column:** `How the allowance works` with Approved / Counted (counts once the first call is sent, even when it fails, over 31 days) / To reopen / Privacy.
- **Mobile (390px):** one column. The h2 drops to `lead` size, the receipt wraps centred, and the usage facts stack below.
- **Polish:** `-pl` pages with the pl text. Every string goes into `Ask.resx` and `Ask.pl.resx` (new keys, for example AllowanceEyebrow, AllowancePanelLabel, AllowanceNotApprovedHeadline/Text, AllowanceUsedUpHeadline/Text, AllowanceReceipt*, AllowanceAside, AllowanceFact*).

## Tokens
Unchanged from main. `--color-stop` appears only on the eyebrow dot, the panel's top rule, the gauge and the panel label. Body text uses `ink-soft` on `surface` (AA).

## Keep exactly
Reuse the existing #297 rules in `Styles/site.css` (`.allowance`, `.allowance-mark`, `.receipt`). Add only the rules marked `#300` in `ask.css`: `.ask-allowance`, `.gauge-none` and the form de-emphasis. Keep the two distinct marks, the headlines, `role="status"`, and the panel above the form.

### Screens

**Ask – question allowance not approved (en)**: A POST refused with no_approval (AC1): the closed allowance panel with the dashed ring above the form, which keeps the posted question. English.

`mockup/ask-not-approved.html`; screenshots `screens/ask-not-approved-desktop.png`, `screens/ask-not-approved-mobile.png`

**Ask – question allowance not approved (pl)**: The same no_approval state in Polish (AC2), with the language switch on PL, to show the pl resx text and how it wraps.

`mockup/ask-not-approved-pl.html`; screenshots `screens/ask-not-approved-pl-desktop.png`, `screens/ask-not-approved-pl-mobile.png`

**Ask – monthly question limit reached (en)**: A POST refused with allowance_used_up (AC3, AC6 second post): the full stop gauge, the 'limit reached' headline with a 31-day wording, and the form keeping the question. English.

`mockup/ask-limit-reached.html`; screenshots `screens/ask-limit-reached-desktop.png`, `screens/ask-limit-reached-mobile.png`

**Ask – monthly question limit reached (pl)**: The allowance_used_up state in Polish (AC3).

`mockup/ask-limit-reached-pl.html`; screenshots `screens/ask-limit-reached-pl-desktop.png`, `screens/ask-limit-reached-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): A single ring as a quiet status glyph on a dark surface. Here a dashed ring means not approved and a full ring means used up, instead of an alert banner.

