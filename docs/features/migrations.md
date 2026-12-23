---
area: migrations
code: [src/JobRadar.Core/Storage/OfferDbContext.cs, src/JobRadar.Core/Storage/Migrations, src/JobRadar.Worker/MigrateCommand.cs]
tests: [tests/JobRadar.Api.Tests/Storage/MigrationReversibilityTests.cs, tests/JobRadar.Api.Tests/Storage/DatabaseRollbackFixture.cs]
docs: [docs/DATABASE.md, docs/runbooks/database-rollback.md]
tickets: [13, 15, 18, 19, 20, 64, 65, 66, 69, 115, 126, 136, 163, 181, 263, 271, 290, 298, 368]
verified: 2026-12-23
---
# Migrations

## Role
EF Core migrations define the Postgres schema. Only the worker's `migrate` command applies them; on Railway it runs
before the new code. The API answers 503 on `/health` until every migration in its build is applied.

## How to get there
- Tables, columns and checks: `OfferDbContext.cs`. One entity per file in `src/JobRadar.Core/Storage`.
- A migration is two files, `<id>_<Name>.cs` (Up and Down) and `<id>_<Name>.Model.cs` (the target model; older ones
  are named `.Designer.cs`), plus `OfferDbContextModelSnapshot.cs`.

## How to verify
A new table or column needs these edits, all in `tests/JobRadar.Api.Tests/Storage`:
- `MigrationReversibilityTests`: add the table to `LatestTables`, and add a test that reverts and reapplies your
  migration.
- In the same class, the test of the previously newest migration compares with `LatestTables` and
  `CompiledMigrationCount`. Give it its own table list and a fixed count, or it fails.
- `DatabaseRollbackFixture.cs`: seed a row that fills every column, or `TheSeedFillsEveryColumn` in
  `DatabaseRollbackScriptTests` fails.
- A table your migration fills on Up (a starting row or a backfill) goes into `SEEDED_TABLES` in
  `scripts/db-rollback.sh`, or `DatabaseRollbackScriptTests` fails with "already has N rows".

`MigrateCommandTests` and `HealthEndpointTests` read the build's own migrations and need no edit. All of these need
Docker. Add a row to the table list in [DATABASE.md](../DATABASE.md).

## Keep in mind
- Expand only: never drop, rename or narrow what the running version uses. The old API serves on the new schema.
- Migration ids run ahead of the calendar. Give yours a later id than the newest file, not today's date.
- Never write a rollback procedure per migration: `scripts/db-rollback.sh` covers every one.
- One migration per PR. It is `risk:high`.
