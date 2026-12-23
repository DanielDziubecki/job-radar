# Design brief for #370

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction
The board keeps its approved style: the tokens are exactly those of #371, the newest approved set. Only the status cell changes. While a run is active, the green **Running…** strip becomes a small readout, like an instrument panel, that answers "is it moving?" at a glance. On the left is the stage name with the radar sweep and three short ticks (listing, offer pages, processing). The ticks fill in `--color-accent` as the run moves forward. Next come the counters as mono figures in `--font-size-small`, so the numbers stand out from their `--font-size-meta` labels. Under a hairline (`--color-accent-soft`) comes the clock line: 'Running for 12 min' and 'Last update <time>'.

## States (sources-progress.html, EN, fake clock 09:52 UTC)
- **Active, total known**: 'Listing pages', 'pages: 3 / 10' with a thin `<progress>` bar (`--space-xxl` wide, `--space-xs` high, `aria-hidden`; the text carries the meaning), 'offers: 42', 12 min, last update.
- **Stalled** (`fetch-stalled`): the same strip in `--color-stop` on `--color-stop-soft`. The sweep is replaced by the still alert triangle, and the ticks and bar turn red. The clock line reads 'No progress since <time>', with 1 h 26 min showing the hour format. It never moves, so it can't be mistaken for a live run.
- **Requested, not started**: the existing 'Running… · Requested <time>' line, unchanged.
- **Finished / failed**: after LastRunAt, the line reads 'pages scanned: 8 › 27 offers read › offers saved: 4', a small funnel separated by a muted ›. The failed row adds 'Reason <code>http-status-429</code>'.

## sources-progress-pl.html (PL)
It shows 'Strony ofert' with an unknown total: 'strony: 5' with no ' / ' and no bar, 'oferty: 7', 'Trwa od 4 min', 'Ostatnia aktualizacja'. A finished row shows the Polish breakdown, and an older row without the breakdown looks exactly as it does today (no zeros).

## What the developer must keep
- Markup: `p.fetch.fetch-running.fetch-live[role=status]` (stalled: `fetch-stalled fetch-live` instead of `fetch-running`). Inside it: `.fetch-label`, then `.fetch-count` ×2, then `.fetch-clock` holding two spans. The ticks are `.stage-ticks.stage-listing|stage-offer-pages|stage-processing`. Render the `<progress>` only when the total is known. An unknown stage code goes in `<code class="fetch-code">` with no ticks.
- Each breakdown item is a `span.fetch-step`, rendered only when its value is not null.
- Copy the rules under "New in #370" in mockup/sources.css into src/JobRadar.Api/Styles/sources.css. Everything above that marker is the live style, copied only so the mockup can render on its own.
- Every label is a resx key. The English phrasing is 'Running for N min'.

## References
The Awwwards searches (status, dashboard, uptime) found nothing that fits a status line on a dark board. The only near match, Status Is UP, gave just the idea of strong contrast between a healthy and a stopped state, which is the green/red mirror the board already uses.

### Screens

**Sources: live progress, stalled and last-run breakdown (EN)**: Five rows: an active listing run with pages 3 / 10, offers 42 and 12 min; a stalled offer-pages run with a long wrapping name and 'No progress since'; a request not yet started; a finished row with the breakdown; a failed row with http-status-429.

`mockup/sources-progress.html`; screenshots `screens/sources-progress-desktop.png`, `screens/sources-progress-mobile.png`

**Źródła: postęp i rozbicie ostatniego uruchomienia (PL)**: Polish: an active offer_pages run with an unknown total ('strony: 5', no bar), 'oferty: 7', 'Trwa od', 'Ostatnia aktualizacja'; a finished row with the Polish breakdown; an older row without the breakdown, unchanged and without zeros.

`mockup/sources-progress-pl.html`; screenshots `screens/sources-progress-pl-desktop.png`, `screens/sources-progress-pl-mobile.png`

### References (inspiration only, from Awwwards)

- [Status Is UP — Uptime Enablement](https://www.awwwards.com/sites/status-is-up-uptime-enablement): Up and stopped are told apart by colour and motion together: the live state moves in green, and the stalled state is still and red.

