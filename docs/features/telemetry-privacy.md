---
area: telemetry-privacy
code: [src/JobRadar.Core/Telemetry, src/JobRadar.Core/Redaction, src/JobRadar.Core/PrivateData/PrivateDataGuard.cs]
tests: [tests/JobRadar.Api.Tests/Support/TelemetryCanary.cs, tests/JobRadar.Api.Tests/Support/OtlpTestReceiver.cs, tests/JobRadar.Worker.Tests/ContentFreeTelemetryTests.cs]
docs: [docs/PROFILE.md, docs/PRODUCT_PLAN.md]
tickets: [64, 68, 69, 136]
verified: 2026-12-22
---
# Telemetry and privacy

## Role
Spans, exported logs and stdout carry no content: exception types, ids, counts and fixed reason codes only. Never a
message, a stack trace, a query parameter, a body, or text from the profile, the CV or notes.

## How to get there
- `ContentFreeLogging` and `ContentFreeTelemetry` strip exceptions, and the text values of framework log categories.
- They do **not** clean JobRadar's own log values: a `{Name}` in our own template is exported as it is.
- `Redaction/` is a second layer for the profile, CV and retrieved material text (`ApplicationHelper` adds each chunk), not a permission to log it.
- `PrivateDataGuard` decides whether private data may be read at all. It caches nothing; check it before the query.

## How to verify
Use `TelemetryCanary`, in this order:
1. Plant the canary in the private value and run the real path through the real host.
2. Prove the path ran: wait with `WaitUntilAsync` for the expected span or log, and assert that it arrived.
3. Only then call `AssertAbsentFrom` on the receivers and on `CapturedConsole`.

`ACanaryInTheSavedPreferencesEchoedIntoReasonGapsAndAnInvalidAnswerNeverReachesTelemetryOrStdout` in
`ContentFreeTelemetryTests` (worker) is a good one to copy.

## Keep in mind
- `AssertAbsentFrom` passes when nothing was exported at all. Without step 2 the test proves nothing.
- Create `CapturedConsole` before the host is built and dispose it after the host. It is process-wide, so the test
  class belongs to `HostTestsGroup`.
- Log an exception's type name, never the exception's message.
- Both hosts' `appsettings.json` cap `Microsoft.EntityFrameworkCore` and `Npgsql` at Warning (docs/runbooks/railway.md).
  A test that needs their command lines sets `Logging:LogLevel:<category>=Trace`; `Default=Trace` is not enough.
