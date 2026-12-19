# Profile: format, location and what is logged

The worker reads one `profile.md`: a CV summary, must-haves, deal-breakers and preferences. The
real file is private and never enters this repository. `profile.example.md` at the repository
root is a made-up example in the format below; copy it to `private/profile.md` (git-ignored) to
start.

## Code

| Where | What |
| --- | --- |
| `src/JobRadar.Core/Profile/ProfileParser.cs` | Parses the text into `Profile` / `DealBreaker` |
| `src/JobRadar.Core/Profile/ProfileOptions.cs` | Resolves `Profile:Path` |
| `src/JobRadar.Core/PrivateData/PrivateDataGuard.cs` | The fail-closed private-data guard every private read and write checks |
| `src/JobRadar.Core/Profile/ProfileFile.cs` | Reads the file lazily, at most once per process, through an open guard (text and SHA-256), and fills the redaction |
| `src/JobRadar.Core/Profile/ProfileServices.cs` | `IProfileProvider`: the first load (`profile.load` span and log) |
| `src/JobRadar.Core/Profile/ProfileServiceCollectionExtensions.cs` | `AddJobRadarProfile` |

## Format

The file has four level-2 headings (`## `), each exactly once, in any order. Headings are matched
case-insensitively:

| Heading | Content |
| --- | --- |
| `## CV summary` | Free text. Trimmed; must not be blank. |
| `## Must-haves` | Bullets only. May be empty. |
| `## Deal-breakers` | Bullets in the deal-breaker syntax below. May be empty. |
| `## Preferences` | Bullets only. May be empty. |

- Lines before the first `## ` heading (a title, notes) are ignored.
- Any other level-2 heading, including an empty `##`, is an error (`unknown section heading`).
- A bullet is a line starting with `- ` or `* `; both markers work in every section. Blank lines
  are allowed. Any other line in a bullet section is an error. Bullet text is trimmed.
- LF and CRLF line endings both work.

### Deal-breakers

Each bullet is `<key>: <value>[, <value>...]`. The key is lower case and one of:

| Key | Meaning |
| --- | --- |
| `company` | Reject offers from these companies |
| `seniority` | Reject offers at these seniority levels |
| `contract-type` | Reject offers whose every known contract type is excluded |
| `work-mode` | Reject offers with these work modes |
| `location` | Reject offers whose every known location is excluded |
| `skill` | Reject offers requiring these skills |
| `salary-below` | Reject offers paying below a floor (see below) |

Values are separated by commas, trimmed, kept in order, and none may be empty
(`work-mode: on-site, hybrid`). See "Applying deal-breakers" below for how they are matched.

`salary-below` takes exactly `<amount> <CCY>/<period>`, e.g. `salary-below: 180.50 PLN/hour`:

- `amount`: an invariant decimal (`.` as separator, no thousands separator), at least 0;
- `CCY`: exactly 3 ASCII letters, stored upper case (`pln` becomes `PLN`). Like the offer
  storage, it is not checked against the ISO 4217 list;
- `period`: `hour`, `day`, `month` or `year` (lower case).

### Applying deal-breakers

`HardFilter.Evaluate` (`src/JobRadar.Core/Ranking/HardFilter.cs`) checks one normalized offer
against `Profile.DealBreakers` before any LLM scoring. It returns `Passed` and every rule that
rejected the offer as its kind and 0-based index in the deal-breaker list, in profile order. It
is a pure function: no I/O, logging or spans, and the result holds no profile text.

- **Matching:** values match by equality after normalization (case, diacritics and extra
  whitespace are ignored: `Kraków` = `krakow`). There is no substring matching: `Java` does not
  match `JavaScript`.
- **`company`, `seniority`, `work-mode`:** reject when the offer's value is one of the listed
  values. For `work-mode`, `on-site` and `onsite` also match the extracted value `office`.
- **`skill`:** rejects when any required skill is listed. Nice-to-have skills never reject.
- **`contract-type` and `location`:** all bullets of the same key form one excluded set. The offer
  is rejected only when **every** one of its values of that kind is excluded; then every bullet
  that matched one of them is recorded. An offer with one acceptable option (`UoP` and `B2B`
  against `contract-type: UoP`) passes.
- **Contract types** of an offer are its contract types plus the contract type of each salary
  range.
- Several bullets of another key each reject on their own match and are each recorded.
- **Missing data passes:** a missing company, seniority or work mode, no contract types, no
  locations or no required skills never reject.

**Missing salary rule (`salary-below`):** only salary ranges in the floor's currency
(case-insensitive) and period are compared; there is no currency or period conversion. A range's
upper amount is its max, or its min when the max is unknown. The offer is rejected only when at
least one comparable range exists and every comparable upper amount is below the floor (an amount
equal to the floor passes). An offer with no salary ranges, or only ranges in another currency or
period, passes. The floor applies to ranges of every contract type.

## Where the file is: `Profile:Path`

| `Profile:Path` (env `Profile__Path`) | Environment | Result |
| --- | --- | --- |
| fully qualified path (`/srv/profile.md`, `C:\profile\profile.md`) | any | used as is |
| any other path (relative, or on Windows drive-relative on the content root's drive such as `C:profile.md`) | any | resolved against the content root, never the working directory |
| on Windows, drive-relative on another drive (`Q:profile.md`), root-relative (`\profile.md`, `/profile.md`), or a same-drive prefix followed by another drive (`C:Q:profile.md`) | any | fails as `file could not be read`, reported (message and `profile.path`) exactly as configured; no file is read |
| blank | Development | `<content root>/private/profile.md`; if that file is missing, **not configured** |
| blank | anything else | **not configured** |

A setting that is only whitespace counts as blank; any other value is used exactly as written,
leading or trailing spaces included. A path that can't be resolved (for example, one holding a NUL)
fails as `file could not be read`.

Not configured: the first open use of the profile (`IProfileProvider.GetProfile`) logs `Profile is not
configured` once at Information and throws `ProfileLoadException` saying `Profile:Path is not set`;
the open run's Ranking stage fails with it.

Where the file lives on the VPS and how it is backed up is decided before the first deploy
(product plan, open question 5); only the configured path changes.

## The private-data guard

The profile, the score reasons and gaps built from it, digests and 👍/👎 ratings are private data.
`PrivateDataGuard` decides, every time it is asked, whether they may be read or written. It opens only
on positive evidence:

| Mode | When |
| --- | --- |
| Staging | The process variable `RAILWAY_ENVIRONMENT_NAME` is `staging` (case-insensitive), `PrivateData:Enabled` (env `PrivateData__Enabled`) is `true` (case-insensitive; `1`, `yes`, blank or anything else is not), and the host environment is not Development. |
| LocalDevelopment | The host environment is Development, there is no `RAILWAY_*` variable in the process or in configuration, and every host of `ConnectionStrings:JobRadar` is `localhost`, `127.0.0.1`, `::1` or `postgres` (the docker-compose service). |

Everything else keeps it closed, with a fixed reason code: `MissingMarkers` (no Railway variable
outside Development), `ConflictingSignals` (Development with a Railway variable or a database host that
is not local, missing or unparsable; or a `RAILWAY_*` key in configuration that the process environment
doesn't hold with the same value: markers come only from the process), `StagingNotEnabled`,
`Production` (Railway production never opens it, whatever the flag says) and
`UnknownRailwayEnvironment` (another, blank or missing environment name). Process variables whose
names differ only in case (a case-sensitive environment allows them) and whose values differ are also
`ConflictingSignals`, whichever one is read first. Evaluating it never throws.
On Railway, only staging sets the flag (docs/RAILWAY.md, "Private data").

The guard caches nothing: a change to configuration or the environment takes effect on the next
run, call or request. Who checks it:

- the daily pipeline, after deduplication: while it is closed, Ranking, Digest and Delivery are
  `Skipped` and the run is not a failure (docs/INGESTION.md);
- `RankingJob`, `DigestComposer` and `FileDigestSender`, before any profile, database or file access:
  called directly while it is closed, they throw `PrivateDataLockedException`, which carries only the
  reason code;
- every database context that ranking, composition and the feedback recorder resolve, before its first
  command: in LocalDevelopment the connection string that context actually holds must also point at a
  local host, so a configuration reload between the guard's check and the write can't send private rows
  to another database (`PrivateDataLockedException` with `ConflictingSignals`; the API answers 503);
- `IProfileProvider.GetProfile` and `ProfileFile` on every access, even once the file was read: while
  the guard is closed they throw `PrivateDataLockedException`. `GetProfile` checks again just before it
  returns, so a caller that waited for another caller's first load, or whose own load ran while the
  guard closed, gets the lock and not the profile;
- the ranking job before every model request that carries the profile, retries included: once the
  guard closes mid-run no further request is sent and the run ends with `PrivateDataLockedException`;
- the API's `/digest/feedback` on every request (docs/DATABASE.md).

## Loading: lazy, inside an open run

Nothing reads `profile.md` at startup: a worker with a closed guard never reads it, and a missing or
malformed file never stops the worker from starting. The first open run that needs the profile (its
Ranking stage) reads it once; the text and hash stay cached for the process, so after an edit restart
the worker. The read runs inside the `profile.load` span. That first read fills the telemetry redaction with the file's raw text (a malformed file's
too) before anything is parsed, logged or traced, so every later span and log is redacted. Once
filled, the redaction stays on for the life of the process, even if the guard closes later.

## Run-time failures

When the profile can't be loaded, the open run's Ranking stage fails with `ProfileLoadException`
(Digest and Delivery don't run) and later uses get the same cached error. The worker keeps running.
`ProfileLoadException` names `Profile:Path`, the resolved path and a fixed reason:

| Case | Reason |
| --- | --- |
| The file does not exist | `file not found` |
| The path can't be read (for example, it is a directory) | `file could not be read` |
| The file is larger than 256 KiB (`ProfileFile.MaxBytes`, 262144 bytes counting any BOM; a file of exactly that size loads) | `file could not be read` |
| The file breaks the format | `file is malformed`, with the section label (or `unknown section heading`), the 1-based line number when exactly one line is at fault, and a fixed reason |

The message never quotes the file. The `profile.load` span ends with status Error and the fixed
reason as its description.

## What is logged and traced

Only the path, whether the file is present, and the lowercase SHA-256 hex of the file bytes, once,
at the first load in an open run (never at startup, never while the guard is closed):

- log (Information): `Profile loaded from {ProfilePath} sha256={ProfileSha256}`, or
  `Profile is not configured`;
- span `profile.load` (source `JobRadar`), with tags `profile.path` (when a path is resolved),
  `profile.present` and `profile.sha256` (when the file was read).

The profile's text never appears in a log or span. In addition, the raw file text (even a
malformed one) feeds the telemetry redaction from the moment it is read, so profile text that other
code puts in a span or log is exported as a `[REDACTED profile ...]` marker.

## Profile version and ranking

The SHA-256 of the file bytes (the `profile.sha256` above) is the **profile version** of every
score in `offer_scores` (docs/DATABASE.md). Any edit to the file, even whitespace, gives a new
version: after a restart, the next open run scores every passing canonical offer again with the ranking model, at
LLM cost. Rows of the old version stay in the table.

The ranking call sends the CV summary, must-haves and preferences (not the deal-breakers, which
`HardFilter` applies before the call) to the model with the profile-data marker, so OpenRouter
gets `provider.zdr = true` and `data_collection = "deny"`. The `ranking.offer` span and the
ranking logs carry only the offer id, the profile version, status, attempts, the score and a
failure reason code.
