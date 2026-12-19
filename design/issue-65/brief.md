# Design brief for #65

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: the morning scope, read like a ranked briefing
The pages keep the approved dark style from #62 exactly: graphite paper, Georgia headlines, small uppercase mono labels, hairline rules and one radar-green accent. The tokens are unchanged, so this design adds no new style. The digest reads like a ranked editorial briefing: a dated serif headline, then numbered offers separated by hairlines. Each offer has the same rhythm: title, then company and salary, then the link, then a small 'Why / Gaps' definition list.

## Shared layout
- `_Layout.cshtml` gains a small mono nav in the top bar with **Latest** and **Archive**. The current page is ink-coloured with a 1px accent underline (`aria-current="page"`). At 390 px the nav wraps to its own row under the brand.
- The sign-out form with antiforgery stays in the layout on every digest page (AC9).

## Screens
- **latest.html (/digests/latest; /digests/{id} uses the same template):**
  - Eyebrow with a green dot: 'Latest digest · Published 06:41'. The headline is the date in Pipeline:TimeZone (weekday plain, day and month in green italic), followed by a mono meta line (offer count, digest #, zone).
  - Offers form an `<ol>` with mono accent numbers 01, 02… in position order. The title is a serif `lead`, wrapping with `overflow-wrap:anywhere`. Company is ink and medium weight. Salary is mono and uses DigestRenderer's exact strings. 'Company not given' and 'Salary not given' are muted.
  - The URL is an `<a>` only for http(s). Any other scheme (third item) is plain muted mono text.
  - Reason sits in `ink-soft` and gaps in `ink`, with 'Missing: …' wording.
  - A pre-migration item gets a dashed pill **current offer data**, and 'not recorded' in muted mono for Why and Gaps.
  - A sticky side panel on desktop holds the date, the published time, the count and a link to the archive. It is hidden at 390 px.
- **details-locked.html (guard closed):**
  - A note banner at the top says: '**Reasons and gaps are hidden here.** They come from your profile, and private data stays locked in this environment.'
  - Each snapshot item replaces Why/Gaps with a dashed lock line: 'Reason and gaps hidden while private data is locked.' This is the locked-notice wording.
  - Pre-migration items still show 'not recorded'.
  - The second item shows hostile markup and a `javascript:` URL rendered as inert text (AC14).
  - The '← All digests' back link appears on every /digests/{id} page.
- **archive.html (/digests):** a newest-first list where each row is one link to /digests/{id}. It shows only a serif date and a mono offer count ('no offers' muted, '1 offer' singular), with a green 'latest' pill on the first row. The decorative radar sits on the right. No reason, gaps or offer fields appear, whatever the guard state (AC13).
- **latest-none.html (no digest yet; /digests empty uses the same panel):** a grey dot, the headline 'The radar is on. *Nothing published yet.*', and the lead 'No digest has been published yet…' (AC10). A panel explains what a digest holds.
- **details-empty.html (offer_count 0):** the date headline, then a panel with the exact line 'No new offers match your profile today.'

## Tokens
These are #62's tokens, unchanged. `digest.css` uses only `var(--…)` and reuses `space-xxl` for the number column, `space-xxxl` for the Why/Gaps label column and `line-strong` dashed borders for 'not live' states (the legacy pill and the locked notice).

## The developer must keep exactly
The wording 'current offer data', 'not recorded', the locked notice and banner, and the empty-state lines. Keep hrefs only for http(s), DigestRenderer's formatting, numbered hairline items, the date in Pipeline:TimeZone, the nav with aria-current, and the 720 px breakpoint. Append `digest.css` to `Styles/site.css`.

### Screens

**Latest digest (guard open)**: /digests/latest and the /digests/{id} template: four ranked offers with a long wrapping title, a missing company/salary, a non-http URL as text, and a pre-migration item labelled 'current offer data' with 'not recorded'.

`mockup/latest.html`; screenshots `screens/latest-desktop.png`, `screens/latest-mobile.png`

**Digest detail, private data locked**: /digests/{id} with the guard closed: a banner and a per-item locked notice instead of reason and gaps, a hostile title and a javascript: URL shown as inert text, and a pre-migration item.

`mockup/details-locked.html`; screenshots `screens/details-locked-desktop.png`, `screens/details-locked-mobile.png`

**All digests**: /digests: newest-first list of dates and offer counts only (including a zero-offer day), each row linking to /digests/{id}.

`mockup/archive.html`; screenshots `screens/archive-desktop.png`, `screens/archive-mobile.png`

**No digest yet**: Empty state of /digests/latest and /digests when nothing has been published yet.

`mockup/latest-none.html`; screenshots `screens/latest-none-desktop.png`, `screens/latest-none-mobile.png`

**Digest with no offers**: /digests/{id} for a digest with offer_count 0: 'No new offers match your profile today.'

`mockup/details-empty.html`; screenshots `screens/details-empty-desktop.png`, `screens/details-empty-mobile.png`

### References (inspiration only, from Awwwards)

- [Archive for Hans Sleutelaar - Awwwards Honorable Mention](https://www.awwwards.com/sites/archive-for-hans-sleutelaar): An editorial archive where dated entries are quiet typographic rows; I used it for the archive as serif dates on hairlines with a small mono count, and no cards.
- [Archivio Garonzi - Awwwards Honorable Mention](https://www.awwwards.com/sites/archivio-garonzi): Records ordered through time with restrained metadata; I took it for the newest-first ledger rhythm and the 'kept as published' tone of the archive.
- [The F-List 2026 - Awwwards Nominee](https://www.awwwards.com/sites/the-f-list-2026): A dense ranked list kept readable through strong numbering and clear sub-lines; I used it for the numbered offers with title, company/salary and reason levels.

