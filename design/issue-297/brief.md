# Design brief for #297

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The page keeps the approved dark radar style (tokens from #245/#141, unchanged) and adds **one new state** to `/offers/{id}/application`: `ApplicationPageState.AllowanceUnavailable`, shown after a refused POST (AC8, AC9). It should read as a calm stop, not an error. The offer header stays, so the owner still knows which offer this was. Then comes one closed panel where the prepare form would be.

## The allowance-unavailable state
- **Eyebrow:** `dot-stop` (red dot with a soft halo) and `Application · Allowance closed`. This is the only place the state colour shows at page level.
- **Offer header:** unchanged from #141 (`h1.offer-title`, company, salary, URL). The long title wraps with `overflow-wrap: anywhere`.
- **Panel `.panel.allowance`:** a 4px `--color-stop` rule along its top edge, then a gauge mark (outer ring in `line-strong`, a thick inner ring and a square stop glyph in `--color-stop`), the label `Monthly allowance` in stop colour and the serif `h2` with the spec's sentence: *The monthly allowance is used up or not approved.* One paragraph says nothing was prepared and no model was called. Two short reasons follow (Used up / Not approved), because the page doesn't say which one applies. Last come a dashed receipt line `No model call · Not counted · Material not sent` and one quiet `Back to the digest` button.
- **No prepare form and no 'Prepare again' button** in this state: a resubmit would be refused again. GET still shows the normal form, as the spec says.
- **No count and no remaining balance** anywhere (that is a non-goal).
- **Right column `.usage`:** 'How the allowance works', three facts: the allowance comes from the newest cost approval of this environment (`cost-project`), every submit counts even a failed one, the window is 31 days, and how to reopen it.
- **Mobile (390px):** one column, the title at `lead` size, the button full width with a 48px tap target, the usage facts stacked below.
- **Polish:** `application-allowance-pl.html` is the same state with the pl resx text. The developer puts every string of this state into `Resources/Pages/Application/Index.resx` and `Index.pl.resx`.

## Tokens
Identical to the approved set on main. Use `--color-stop` only for the eyebrow dot, the panel's top rule, the gauge and the panel label. Body text stays `ink-soft`, and the headline is `ink` on `surface` (AA).

## Keep exactly
The class names `.allowance`, `.allowance-mark`, `.reasons` and `.receipt` (new rules at the end of `application.css`, which go into `Styles/site.css`), `role="status"` on the panel, the headline text, and leaving the form out in this state.

## References
The Awwwards searches returned little that fits. The one idea taken, from a dark product dashboard: a single ring gauge as a status glyph, instead of a banner or an alert box.

### Screens

**Application – allowance used up or not approved (en)**: The page after a refused POST (AC8/AC9): the offer header with a long wrapping title, a closed allowance panel with no form, the receipt line saying no model call and no count, and the usage facts. English.

`mockup/application-allowance.html`; screenshots `screens/application-allowance-desktop.png`, `screens/application-allowance-mobile.png`

**Application – allowance used up or not approved (pl)**: The same refused-POST state in Polish, with the language switch on PL, to show the pl resx text and how it wraps.

`mockup/application-allowance-pl.html`; screenshots `screens/application-allowance-pl-desktop.png`, `screens/application-allowance-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): A single ring as a quiet status glyph on a dark surface; here a full gauge ring with a stop square marks the closed allowance instead of an alert banner.

