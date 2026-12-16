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
| `src/JobRadar.Core/Profile/ProfileFile.cs` | Reads the file once per process (text and SHA-256) |
| `src/JobRadar.Core/Profile/ProfileServices.cs` | `IProfileProvider` and the raw-text redaction source |
| `src/JobRadar.Core/Profile/ProfileServiceCollectionExtensions.cs` | `AddJobRadarProfile` and the startup load (`profile.load` span) |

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
| `contract-type` | Reject offers with these contract types |
| `work-mode` | Reject offers with these work modes |
| `location` | Reject offers in these locations |
| `skill` | Reject offers requiring these skills |
| `salary-below` | Reject offers paying below a floor (see below) |

Values are separated by commas, trimmed, kept in order, and none may be empty
(`work-mode: on-site, hybrid`). Applying deal-breakers to offers is the ranking step's job.

`salary-below` takes exactly `<amount> <CCY>/<period>`, e.g. `salary-below: 180.50 PLN/hour`:

- `amount`: an invariant decimal (`.` as separator, no thousands separator), at least 0;
- `CCY`: exactly 3 ASCII letters, stored upper case (`pln` becomes `PLN`). Like the offer
  storage, it is not checked against the ISO 4217 list;
- `period`: `hour`, `day`, `month` or `year` (lower case).

## Where the file is: `Profile:Path`

| `Profile:Path` (env `Profile__Path`) | Environment | Result |
| --- | --- | --- |
| fully qualified path (`/srv/profile.md`, `C:\profile\profile.md`) | any | used as is |
| any other path (relative, or on Windows drive- or root-relative such as `C:profile.md`) | any | resolved against the content root, never the working directory |
| blank | Development | `<content root>/private/profile.md`; if that file is missing, **not configured** |
| blank | anything else | **not configured** |

A setting that is only whitespace counts as blank; any other value is used exactly as written,
leading or trailing spaces included. A path that can't be resolved (for example, one holding a NUL)
fails as `file could not be read`.

Not configured: the worker starts and logs `Profile is not configured` once at Information. Asking
for the profile (`IProfileProvider.GetProfile`) then throws `ProfileLoadException` saying
`Profile:Path is not set`.

Where the file lives on the VPS and how it is backed up is decided before the first deploy
(product plan, open question 5); only the configured path changes.

## Startup failures

When a path is set explicitly, the worker loads the profile at startup and does not start if it
can't. `ProfileLoadException` names `Profile:Path`, the resolved path and a fixed reason:

| Case | Reason |
| --- | --- |
| The file does not exist | `file not found` |
| The path can't be read (for example, it is a directory) | `file could not be read` |
| The file breaks the format | `file is malformed`, with the section label (or `unknown section heading`), the 1-based line number when exactly one line is at fault, and a fixed reason |

The message never quotes the file. The `profile.load` span ends with status Error.

## What is logged and traced

Only the path, whether the file is present, and the lowercase SHA-256 hex of the file bytes:

- log (Information): `Profile loaded from {ProfilePath} sha256={ProfileSha256}`, or
  `Profile is not configured`;
- span `profile.load` (source `JobRadar`) on every start, with tags `profile.path` (when a path
  is resolved), `profile.present` and `profile.sha256` (when the file was read).

The profile's text never appears in a log or span. In addition, the raw file text (even a
malformed one) feeds the telemetry redaction, so profile text that other code puts in a span
or log is exported as a `[REDACTED profile ...]` marker. The file is read once per process; edit
it and restart the worker to pick up changes.
