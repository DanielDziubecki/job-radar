# Database: offer storage and migrations

JobRadar stores offers in Postgres in four tables, created by two EF Core migrations in
`src/JobRadar.Core/Storage/Migrations`: `InitialOfferStorage` creates the first three, and
`AddOfferExtractions` adds `offer_extractions`:

| Table | Holds |
| --- | --- |
| `raw_offers` | Each offer as fetched: source, external id, `fetched_at` (UTC), payload (verbatim text), content hash. Unique on `(source, external_id)`. |
| `offers` | The normalized extraction record, a nullable `dedup_group_id` and `raw_offer_id`, a required, unique link to its raw offer. |
| `offer_salary_ranges` | The salary ranges of an offer, in order: contract type, min, optional max, ISO 4217 currency, period (`Hour`, `Day`, `Month`, `Year`). |
| `offer_extractions` | The extraction state, one row per extracted raw offer (`raw_offer_id` is the key): the content hash it was extracted from, status (`Succeeded` or `Failed`), attempts, a failure reason code, the reported cost in USD (`cost_usd`, null when none was reported) and `extracted_at`. A raw offer with no row here, or with a row for another content hash, is extracted (at LLM cost) on the next extraction run. |

EF Core records applied migrations in `__EFMigrationsHistory`.

## Deduplication groups: `offers.dedup_group_id`

Deduplication pass 1 (`IDeduplicationJob`, `src/JobRadar.Core/Deduplication`) fills
`dedup_group_id` from exact keys, computed in memory and never stored:

- the normalized URL (scheme and host lowercased, http = https, no `www.`, default port,
  fragment, `utm_*` parameters or trailing `/`; an IPv6 host keeps its brackets and user info
  such as `tenant-a@` is kept, so different user info never matches);
- a SHA-256 over the normalized company, title and set of locations (Unicode full case folding
  from a pinned `CaseFolding.txt` table, so `Σ`/`ς`/`σ`, `ß`/`ss` and `ﬃ`/`ffi` match, without
  diacritics, whitespace collapsed). An offer without a company has no such key.

Each run links every two offers that share either key; linked offers form one group, however
old the earlier offer is. Groups follow the current keys: they merge when a new offer bridges
them and split when a re-extraction (which resets `dedup_group_id` to null) removes the only
link. A group id that existed at the start of the run stays with the group holding its
lowest-`id` holder at that moment; a merged group keeps the id of the side with the lowest such
holder, and a group without one gets a new id. All writes of a run happen in one transaction,
and only changed rows are updated. After a run every offer has a group, alone if it matches
nothing.

The canonical offer of a group is not stored: it is the member with the lowest `offers.id`
(`DedupGroupQueries.CanonicalOffers`).

## Applying migrations: the `migrate` command

Migrations are applied only by the worker's explicit `migrate` command. It applies every pending
migration and exits:

- exit code `0`: the database is at the latest migration (running it again changes nothing);
- non-zero exit code: it failed, and an Error-level log entry names the exception type. The
  log never includes the connection string or the password.

It is forward-only: it has no revert mode.

The connection string comes from the same setting the API and worker use,
`ConnectionStrings:JobRadar`, usually set as the environment variable
`ConnectionStrings__JobRadar`. Keep the password in a secret or a git-ignored `.env`, never in
the repository.

```bash
# From a checkout (locally: cp .env.example .env && docker compose up -d --wait first)
export ConnectionStrings__JobRadar='Host=127.0.0.1;Port=5432;Username=jobradar;Password=<secret>;Database=jobradar'
dotnet run --project src/JobRadar.Worker -- migrate
echo $?   # 0 on success

# From a published worker
ConnectionStrings__JobRadar='…' ./JobRadar.Worker migrate
```

The role in the connection string needs `CONNECT` on the database and `CREATE` on the `public`
schema. Without them `migrate` exits non-zero and applies nothing.

## Startup never migrates

Neither the API nor the worker applies migrations when it starts. Run `migrate` before you start
a new version that needs a new migration. Until then the app fails on the missing tables.

## Reverting all offer migrations

Reverting to before `InitialOfferStorage` runs the `Down` of `AddOfferExtractions` and then of
`InitialOfferStorage`, and **drops `offer_extractions`, `raw_offers`, `offers` and
`offer_salary_ranges` with all their data**. `migrate` cannot revert. Reverting is a manual
operator step with the EF Core tools, for example:

```bash
dotnet ef database update 0 --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL, which is what the two migrations' `Down` do. `offer_extractions`
references `raw_offers`, so it is dropped first, and both history entries go in the same
transaction:

```sql
BEGIN;
DROP TABLE offer_extractions;
DROP TABLE offer_salary_ranges;
DROP TABLE offers;
DROP TABLE raw_offers;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferExtractions';
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_InitialOfferStorage';
COMMIT;
```

Revert only in one of these two cases:

1. **The four offer tables are empty.** Check first:
   ```sql
   SELECT (SELECT count(*) FROM raw_offers)          AS raw_offers,
          (SELECT count(*) FROM offers)              AS offers,
          (SELECT count(*) FROM offer_salary_ranges) AS offer_salary_ranges,
          (SELECT count(*) FROM offer_extractions)   AS offer_extractions;
   ```
   If all four are `0`, reverting loses nothing.
2. **Otherwise, follow this procedure exactly**, so no committed offer is lost:
   1. **Stop every offer writer**: the worker and the API, every instance. Confirm none are
      running (for example `docker compose ps` shows them stopped, and
      `SELECT pid, usename, application_name, client_addr FROM pg_stat_activity WHERE datname = 'jobradar';`
      shows no app connections apart from your own session).
   2. **Take a dump** of the database:
      ```bash
      pg_dump --format=custom --no-owner --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" --file=jobradar-before-revert.dump
      ```
   3. **Prove the dump restores** into a scratch database, and compare row counts with the source:
      ```bash
      createdb --host=127.0.0.1 --username=jobradar jobradar_restore_check
      pg_restore --no-owner --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar_restore_check" jobradar-before-revert.dump
      for db in jobradar jobradar_restore_check; do
        psql "postgresql://jobradar@127.0.0.1:5432/$db" --tuples-only --command \
          "SELECT '$db', (SELECT count(*) FROM raw_offers), (SELECT count(*) FROM offers), (SELECT count(*) FROM offer_salary_ranges), (SELECT count(*) FROM offer_extractions);"
      done
      ```
      The four counts must be equal for both databases. If not, stop: do not revert.
   4. **Only then revert** the migration (the command above).
   5. **Keep every writer stopped** until the data is restored into the target database (below)
      and its row counts are verified.

## Restoring the data

To restore the offers into the target database after a revert (for example once the fixed
migration is applied again), with writers still stopped. A dump taken at the
`AddOfferExtractions` schema is restored with all four tables, `offer_extractions` included:
without it every raw offer would be extracted again, at LLM cost, on the next run.

```bash
# Recreate the schema at the migration the dump was taken from
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate

# Load only the data, into the existing tables, in one transaction
pg_restore --data-only --single-transaction --disable-triggers --exit-on-error \
  --table=raw_offers --table=offers --table=offer_salary_ranges --table=offer_extractions \
  --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" jobradar-before-revert.dump

# Move the identity sequences past the restored ids
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" <<'SQL'
SELECT setval(pg_get_serial_sequence('raw_offers', 'id'), coalesce(max(id), 0) + 1, false) FROM raw_offers;
SELECT setval(pg_get_serial_sequence('offers', 'id'), coalesce(max(id), 0) + 1, false) FROM offers;
SELECT setval(pg_get_serial_sequence('offer_salary_ranges', 'id'), coalesce(max(id), 0) + 1, false) FROM offer_salary_ranges;
SQL
```

`offer_extractions` has no identity sequence: its key is the raw offer's id.

`--disable-triggers` needs a superuser. Then compare the row counts of `raw_offers`,
`offers`, `offer_salary_ranges` and `offer_extractions` with the counts from step 3. Start the
worker and the API again only when they match.

To restore the whole database instead (schema, history and data, for example onto a new server):

```bash
createdb --host=127.0.0.1 --username=jobradar jobradar
pg_restore --no-owner --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" jobradar-before-revert.dump
```

Pass passwords through `PGPASSWORD` or a `~/.pgpass` file, never on the command line.

## Reverting only `AddOfferExtractions` (deliberate rollback)

Reverting only the latest migration is a separate, deliberate rollback, not part of a restore.
Its `Down` **drops `offer_extractions` and with it the whole extraction state**. `raw_offers`,
`offers` and `offer_salary_ranges` and their rows are kept.

Know the cost before you do it: once `AddOfferExtractions` is applied again, `offer_extractions`
is empty, so **every raw offer is due again and is re-extracted by the LLM, and paid for, on the
next extraction run**. That includes offers recorded as `Failed`, which are otherwise never
retried. A re-extraction replaces the offer's fields and salary ranges in place and resets
its `dedup_group_id`.

Stop the worker first, so no extraction run writes while you revert. Then, with the EF Core tools:

```bash
dotnet ef database update InitialOfferStorage --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL:

```sql
BEGIN;
DROP TABLE offer_extractions;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_AddOfferExtractions';
COMMIT;
```

To keep the extraction state instead, take a dump first (step 2 above) before reverting. After
`migrate` has applied `AddOfferExtractions` again, restore **only** `offer_extractions`, with the
worker still stopped. Do not use the full data-only restore above here: `raw_offers`, `offers` and
`offer_salary_ranges` still hold their rows, so reloading them fails on duplicate keys.

```bash
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate

pg_restore --data-only --single-transaction --exit-on-error \
  --table=offer_extractions \
  --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" jobradar-before-revert.dump
```

`--disable-triggers` is not needed: the foreign key's target, `raw_offers`, still holds every row.
`offer_extractions` has no identity sequence to move. Verify only this table: the count of
`offer_extractions` must equal the one from step 3, and the other three counts must be unchanged:

```bash
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" --tuples-only --command \
  "SELECT (SELECT count(*) FROM raw_offers), (SELECT count(*) FROM offers), (SELECT count(*) FROM offer_salary_ranges), (SELECT count(*) FROM offer_extractions);"
```
