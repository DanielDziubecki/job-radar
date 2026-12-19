# Design brief for #68

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: the same radar scope, plus a second instrument below the writing desk
This keeps the dark style approved in #62 and #64 with **exactly the same tokens**, unchanged: graphite paper, Georgia headlines, mono uppercase labels, hairline rules and one radar-green accent. /profile now has two clearly separate jobs. The free-text box stays on top and is unchanged. Below a strong `line-strong` rule and `xxxl` of air comes a new **Hard filters** section with its own serif `h2`, its own form and its own Save button. Directly under the heading, in `lead` size with a green funnel icon, it says: **"Matching offers are dropped before ranking."** The model never sees them and they never reach the digest. A mono tally ("5 of 7 rules set") sits next to the heading.

## The filter form
One lifted panel holds seven rule rows, separated by hairlines. Each row is a mono uppercase label in a 160 px column (`--space-label`), with a status dot (green when the rule is set, grey when blank) and the input on the right. The input uses the same recessed `field` well as the textarea, in mono, because the values are literal tokens. Under each input is a short `muted` hint: comma syntax, the allowed work modes, and the 'every contract/location must match' rule from HardFilter. Blank fields show the placeholder "No rule". The salary floor is one row with three labelled inputs side by side: Amount (wide), Currency (3 letters, shown upper case) and Per (a select with —, hour, day, month, year). That gives nine inputs in all, as AC1 requires. The right-hand aside becomes **"How the radar uses this"**: preferences drop nothing, hard filters are applied first, the run report lists only a count and ids, versions, privacy.

## Screens and states
- **profile-filters.html**: saved, with a green status notice inside the section, five rules set, a long company list in one input, and the floor 180.50 PLN per hour.
- **profile-filters-empty.html**: no filters, all fields "No rule", tally 0 of 7, foot text "No rules: every offer is ranked". The preferences say "avoid on-site", and the aside says explicitly that this drops nothing (AC6).
- **profile-filters-rejected.html**: a red alert says nothing was saved, the earlier filters still apply and the version is unchanged. The work mode, skill and salary floor rows have red dots, `aria-invalid` and a fixed inline message. **A failed field comes back empty**: the page never shows the submitted value again (AC3, AC8). The floor's message spans all three inputs. The stamp shows "· unchanged".
- **profile-locked.html**: the #64 locked page. It now says preferences **and** hard filters are hidden and saving is refused. No input and no stored value appear (AC7, served with 503).

## Tokens
Identical to design/issue-64/tokens.json. Green is used only for set-rule dots, the tally number, the funnel and info icons, focus and the saved notice. Red (`stop`) is used only for refusal. Text contrast passes AA, `muted` on `surface` included.

## The developer must keep exactly
- the separate section with its own form, `h2` "Hard filters" and the drop-before-ranking sentence
- the nine inputs and their labels
- fixed field errors tied to their input through `aria-describedby`, and refused fields re-rendered empty
- the locked page with no values
- the antiforgery field
- `filters.css` merged into Styles/site.css, tokens only, with the 720 px breakpoint (the rows stack and the amount takes the full width)

The directions are taken from the references approved in #64 and made the product's own. No layout or asset was copied.

### Screens

**Profile with hard filters saved**: GET or a successful POST with the guard open. The preferences box sits above a separate 'Hard filters' section with the drop-before-ranking note, a saved notice, the nine inputs with stored values (long company list, on-site, 180.50 PLN per hour) and a last-saved stamp.

`mockup/profile-filters.html`; screenshots `screens/profile-filters-desktop.png`, `screens/profile-filters-mobile.png`

**Profile, no hard filters**: No hard filters stored: every rule shows 'No rule', tally 0 of 7, 'every offer is ranked'. The free text says avoid on-site, and the aside states that preferences drop nothing.

`mockup/profile-filters-empty.html`; screenshots `screens/profile-filters-empty-desktop.png`, `screens/profile-filters-empty-mobile.png`

**Hard filters save refused**: Refused POST: alert that nothing was saved and the version is unchanged. Unknown work mode, empty comma value and bad salary amount each show a fixed inline message; failing fields come back empty, never echoing input.

`mockup/profile-filters-rejected.html`; screenshots `screens/profile-filters-rejected-desktop.png`, `screens/profile-filters-rejected-mobile.png`

**Profile locked (guard closed)**: Guard closed, GET/POST 503: the locked notice now covers preferences and hard filters; no inputs and no stored values are shown, and saving is refused.

`mockup/profile-locked.html`; screenshots `screens/profile-locked-desktop.png`, `screens/profile-locked-mobile.png`

### References (inspiration only, from Awwwards)

- [Henc - Awwwards Nominee](https://www.awwwards.com/sites/henc): From the approved direction: a calm serif voice with generous air. Here it gives the new 'Hard filters' heading and its large spacing above, which mark it clearly as a second, separate instrument.
- [Tirus: Voice Notes & Tasks - Awwwards Nominee](https://www.awwwards.com/sites/tirus-voice-notes-tasks): Tell the user plainly where their input goes. This became the 'How the radar uses this' aside, which contrasts preferences (drop nothing) with hard filters (applied first).
- [The BrAIn - Awwwards Nominee](https://www.awwwards.com/sites/the-brain): One luminous colour on dark means 'live'. Here the green dot marks a rule that is set, and grey marks a blank one, so the active rules can be read at a glance.

