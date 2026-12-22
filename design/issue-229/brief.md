# Design brief for #229

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The approved dark style stays exactly as it is. Every token matches `design/issue-183/tokens.json`, the newest approved one. This ticket adds a single new component, the **language switch**, and gives the top bar a little more room, because the Polish labels are longer.

## The switch
- One `<form class="lang" method="post" action="/language">` holds two submit buttons, `name="language"` with values `pl` and `en`. It also carries the hidden antiforgery token and `returnUrl`, which is the current path plus query.
- It looks like a small recessed pill track: `--color-field` background, a hairline `--color-line-strong` border, `--radius-pill`. The labels are mono caps at `--font-size-meta` with 0.12em tracking, the same voice as the nav, so it reads as part of the bar and doesn't compete with it.
- The current language has `aria-pressed="true"`. It is drawn with a `--color-accent-soft` fill, a 1px inset `--color-accent` ring, `--color-accent-strong` text and a small accent dot in front. Colour is never the only signal. The other button is `--color-muted` and turns `--color-ink` on hover. Focus uses the shared `:focus-visible` ring with a pill radius.
- Each button shows `PL` or `EN`, has `lang` set to its own language, a `title` and visually hidden full names (Polski, English), so a screen reader says the language in that language. The form's `aria-label` is localized (Język / Language).

## Top bar layout
- Row 1 has the brand on the left and `.tools` on the right: the switch, then the session (email and Wyloguj/Sign out).
- Row 2 is the nav, full width, above a dashed hairline. Seven Polish labels (Najnowsze … Zapytaj), the switch and the email didn't fit on one line at 70rem. Splitting the rows gives the bar a calm, deliberate two-tier rhythm at both widths.
- At 390px, brand, switch and a slimmer sign-out share row 1, the email hides (as today) and the nav wraps below.
- On /denied (and for any anonymous visitor) the nav and session are hidden and only the switch is shown, right-aligned.

## Screens
- **latest-pl**: the default. Owner signed in, no stored choice: `lang="pl"`, the Polish skip link, nav, Wyloguj and footer. The digest body below is still English (until #230), on purpose.
- **profile-en**: after switching to English from /profile, the 303 lands back on the same page in English.
- **denied-pl / denied-en**: the anonymous 403 in both languages, with the switch. The note now reads "No session was started" / "Nie rozpoczęto sesji" (spec critique: the old "No cookie was set" is no longer true).

## The developer must keep
The `.lang` and `.tools` rules and the two-row `.topbar`/`.topnav` rules in `mockup/site.css` (marked #229). Move them into `src/JobRadar.Api/Styles/site.css`, replacing the old one-row `.topnav` rule and its 720px override. Keep `aria-pressed`, `lang` on each button and the visually hidden names. Keep the existing tokens: no new values.

Awwwards searches for a language switcher found nothing relevant. The references below only confirm the restraint: small mono utility labels and one accent on dark.

### Screens

**Latest digest, Polish default**: Owner signed in with no stored choice: lang=pl, the Polish skip link, nav, sign-out and footer, the PL switch pressed. The digest body is still English until #230.

`mockup/latest-pl.html`; screenshots `screens/latest-pl-desktop.png`, `screens/latest-pl-mobile.png`

**Profile after switching to English**: The page the 303 from POST /language returns to: /profile with the English layout ('Profile' current, 'Sign out') and EN pressed.

`mockup/profile-en.html`; screenshots `screens/profile-en-desktop.png`, `screens/profile-en-mobile.png`

**/denied, Polish (anonymous)**: The 403 sign-in failure page in Polish for an anonymous browser with no cookie: no nav or session, only the language switch, plus the translated causes and the 'Nie rozpoczęto sesji' note.

`mockup/denied-pl.html`; screenshots `screens/denied-pl-desktop.png`, `screens/denied-pl-mobile.png`

**/denied, English (cookie set)**: The same 403 after the anonymous visitor switched to English (cookie only): EN pressed, the English texts, and the note reworded to 'No session was started'.

`mockup/denied-en.html`; screenshots `screens/denied-en-desktop.png`, `screens/denied-en-mobile.png`

### References (inspiration only, from Awwwards)

- [MONOLOG](https://www.awwwards.com/sites/monolog): Utility controls set as small tracked caps that sit quietly beside the brand, so a toggle reads as part of the bar's typography and not as a widget.
- [RUNOUT](https://www.awwwards.com/sites/runout): Dark minimal chrome where a single bright accent marks the active state; we use our green only on the chosen language.

