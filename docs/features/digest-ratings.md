---
area: digest-ratings
code: [src/JobRadar.Core/Digest, src/JobRadar.Api/Pages/Digests, src/JobRadar.Api/Digests/RatingEndpoint.cs]
tests: [tests/JobRadar.Api.Tests/Digest/DigestRatingEndpointTests.cs, tests/JobRadar.Api.Tests/Digest/DigestPagesTests.cs, tests/JobRadar.Api.Tests/Digest/DigestComposerStorageTests.cs]
docs: [docs/DATABASE.md, docs/PROFILE.md]
tickets: [62, 65, 67, 118, 176, 230]
verified: 2026-12-22
---
# Digest and ratings

## Role
The digest lists the best offers not shown before. The owner reads it on `/digests/latest` and rates each offer 👍 or 👎.

## How to get there
- Choosing offers and saving the digest: `DigestComposer.cs`. Reading it back: `DigestReader.cs`.
- Every vote goes through `RatingEndpoint.cs` to `DigestFeedbackRecorder.cs`. There is no second way to write one.

| | Guard open | Guard closed (production) |
| --- | --- | --- |
| Title, company, URL, salary | shown | shown |
| Criteria marks (`uncertain: <criterion>`, `not checked`) | shown | shown |
| Reason, gaps, tailored CV versions | shown | hidden |
| 'Prepare application' link to `/offers/{offerId}/application` | shown | shown (that page shows its own locked state) |
| Rating an offer | stored | **stored** |
| 👍 queues a tailored CV, when a CV is stored | yes | no |
| Langfuse score for the vote, when keys are set | sent | not sent |
| Composing a new digest | yes | skipped, not a failure |

## How to verify
- `DigestRatingEndpointTests` covers the vote in both guard states; `DigestPagesTests` covers what each state shows.
- The closed state must not even select `reason` and `gaps`. Test the query, not only the page.

## Keep in mind
- Digest items are immutable snapshots. Rescoring an offer never changes an old digest. Items older than the snapshot
  columns show "not recorded".
- The 👍/👎 link in a digest file only opens a confirmation page. A GET never stores a vote, because mail scanners
  open links.
- A Langfuse failure never fails the vote. The database is the source of truth.
- Page texts come from `Resources/Pages/Digests/DigestPageModel(.pl).resx` (one file for all digest pages, via
  `DigestPageModel.Text`); counts use `DigestCountFormat` plurals. Polish is the default, so English page tests store 'en'
  first. The digest file (`DigestRenderer.Html/Text`) and stored snapshot values stay as written.
