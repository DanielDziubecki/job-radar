# Design brief for #64

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: the same radar scope, now with a writing desk
This keeps the dark system Daniel approved in #62: graphite paper, Georgia headlines, mono uppercase labels, hairline rules and one radar-green accent. /profile is a calm, roomy writing surface. A single serif-labelled box sits in a lifted panel, and a quiet right column explains where the text goes. The note Daniel must not miss ("goes to the ranking model, filters out no offer") sits directly under the label with a green info glyph and is linked to the textarea through `aria-describedby`.

## Layout (shared with #62)
- The top bar, skip link, footer, eyebrow-dot pattern, pill buttons and the 720 px breakpoint are unchanged.
- At 1440 px the left column is the measure (640 px) and the right column is an `aside` titled "Where this text goes". It holds a small radar glyph and a facts list: Ranking, Filters ("None"), Versions (a run keeps the version it started with) and Privacy.
- At 390 px the aside stacks under the form, the headline drops to `title`, and the Save button goes full width.

## Screens
- **profile-empty.html** (GET, no row): a grey dot with "Profile · Not set yet", the headline "Tell the radar *what you're after.*", an empty textarea with a neutral placeholder and "Up to 8,000 characters".
- **profile.html** (after a successful POST, or GET with a row): a green dot with "Saved", a green `role=status` notice, the saved multi-paragraph text, an "n of 8,000" counter and a mono "Last saved" stamp.
- **profile-rejected.html** (200 re-render, too long): a red dot with "Not saved", a red `role=alert` notice saying the earlier preferences still apply, the field with a red border and `aria-invalid`, an inline error "Too long: 8,214 characters. Keep it to 8,000 or fewer." and a red counter. The blank case uses the same pattern with the message "Write at least a few words; blank text can't be saved."
- **profile-locked.html** (guard closed; GET 200, POST 403 renders the same page): a grey dot, the headline "Your profile is locked in this environment." and a panel with a lock mark, "Not shown here." and a dashed "Preferences hidden · saving refused" box. There is no textarea and no stored text, as AC5 requires.
- **home.html**: the #62 home with the setup list changed. "What I'm looking for" is a solid row with an "Edit preferences →" link to /profile. Digest, hard filters and CV stay "soon".

## Tokens
These are the #62 tokens plus one colour: `field` (#0b0d10), a recessed well for the textarea one step darker than `surface`. Notices use `accent-soft` or `stop-soft` fills. All text passes WCAG AA, including `stop` on `surface` (about 6:1). Focus is the accent outline plus `--shadow-focus`, and the field's border also turns accent on focus.

## The developer must keep exactly
- the label text "What I'm looking for" and the ranking-model / filters-nothing note
- the locked page showing no stored text
- the notices that say nothing was saved and the earlier text still applies
- inline errors tied to the field via aria
- the `maxlength=8000` hint (the server check is the real limit)
- the antiforgery hidden field
- the 720 px breakpoint

CSS uses tokens only; merge the new `/profile` block into `Styles/site.css`. The character counter is static server-rendered text; there is no JavaScript.

### Screens

**Profile, nothing saved yet**: GET /profile with the guard open and no owner_profile row: an empty 'What I'm looking for' box, the ranking-model / filters-nothing note, the 8,000 limit and the 'Where this text goes' facts.

`mockup/profile-empty.html`; screenshots `screens/profile-empty-desktop.png`, `screens/profile-empty-mobile.png`

**Profile, saved**: After a successful POST (or GET with a row): saved notice, the stored multi-paragraph text, a character count, a last-saved stamp.

`mockup/profile.html`; screenshots `screens/profile-desktop.png`, `screens/profile-mobile.png`

**Profile, save rejected (too long)**: POST over 8,000 characters re-rendered with 200: alert that nothing was saved and the earlier text still applies, invalid field, inline length error, red counter. The blank case uses the same pattern.

`mockup/profile-rejected.html`; screenshots `screens/profile-rejected-desktop.png`, `screens/profile-rejected-mobile.png`

**Profile, locked (guard closed)**: GET (200) and refused POST (403) with the guard closed: locked message, no textarea and no stored text, and where private data is enabled.

`mockup/profile-locked.html`; screenshots `screens/profile-locked-desktop.png`, `screens/profile-locked-mobile.png`

**Home with link to /profile**: The #62 home with the setup list updated: 'What I'm looking for' links to /profile, while digest, hard filters and CV stay 'soon'.

`mockup/home.html`; screenshots `screens/home-desktop.png`, `screens/home-mobile.png`

### References (inspiration only, from Awwwards)

- [Henc - Awwwards Nominee](https://www.awwwards.com/sites/henc): From the approved #62 direction: a calm serif voice with lots of air carries authority. Here it shapes the serif field label and the generous padding of the single-box editor.
- [The BrAIn - Awwwards Nominee](https://www.awwwards.com/sites/the-brain): One luminous colour on dark means 'live'. Here green marks only the saved state, focus and the info glyph of the ranking-model note, and red marks only rejection.
- [Tirus: Voice Notes & Tasks - Awwwards Nominee](https://www.awwwards.com/sites/tirus-voice-notes-tasks): A notes product that tells you plainly where your words go. That became the 'Where this text goes' facts column beside the editor.

