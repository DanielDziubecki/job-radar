# Database: offer storage and migrations

JobRadar stores offers in Postgres in three tables, created by one EF Core migration
(`InitialOfferStorage`, in `src/JobRadar.Core/Storage/Migrations`):

| Table | Holds |
| --- | --- |
| `raw_offers` | Each offer as fetched: source, external id, `fetched_at` (UTC), payload (verbatim text), content hash. Unique on `(source, external_id)`. |
| `offers` | The normalized extraction record, a nullable `dedup_group_id` and `raw_offer_id`, a required, unique link to its raw offer. |
| `offer_salary_ranges` | The salary ranges of an offer, in order: contract type, min, optional max, ISO 4217 currency, period (`Hour`, `Day`, `Month`, `Year`). |

EF Core records applied migrations in `__EFMigrationsHistory`.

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

## Reverting the initial migration

Reverting `InitialOfferStorage` (its `Down`) **drops `raw_offers`, `offers` and
`offer_salary_ranges` with all their data**. `migrate` cannot revert. Reverting is a manual
operator step with the EF Core tools, for example:

```bash
dotnet ef database update 0 --project src/JobRadar.Core --startup-project <a startup project referencing Microsoft.EntityFrameworkCore.Design> --connection "$ConnectionStrings__JobRadar"
```

or the same in plain SQL, which is what the migration's `Down` does:

```sql
BEGIN;
DROP TABLE offer_salary_ranges;
DROP TABLE offers;
DROP TABLE raw_offers;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%_InitialOfferStorage';
COMMIT;
```

Revert only in one of these two cases:

1. **The three offer tables are empty.** Check first:
   ```sql
   SELECT (SELECT count(*) FROM raw_offers)          AS raw_offers,
          (SELECT count(*) FROM offers)              AS offers,
          (SELECT count(*) FROM offer_salary_ranges) AS offer_salary_ranges;
   ```
   If all three are `0`, reverting loses nothing.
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
          "SELECT '$db', (SELECT count(*) FROM raw_offers), (SELECT count(*) FROM offers), (SELECT count(*) FROM offer_salary_ranges);"
      done
      ```
      The three counts must be equal for both databases. If not, stop: do not revert.
   4. **Only then revert** the migration (the command above).
   5. **Keep every writer stopped** until the data is restored into the target database (below)
      and its row counts are verified.

## Restoring the data

To restore the offers into the target database after a revert (for example once the fixed
migration is applied again), with writers still stopped:

```bash
# Recreate the schema at the migration the dump was taken from
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate

# Load only the data, into the existing tables, in one transaction
pg_restore --data-only --single-transaction --disable-triggers --exit-on-error \
  --table=raw_offers --table=offers --table=offer_salary_ranges \
  --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" jobradar-before-revert.dump

# Move the identity sequences past the restored ids
psql "postgresql://jobradar@127.0.0.1:5432/jobradar" <<'SQL'
SELECT setval(pg_get_serial_sequence('raw_offers', 'id'), coalesce(max(id), 0) + 1, false) FROM raw_offers;
SELECT setval(pg_get_serial_sequence('offers', 'id'), coalesce(max(id), 0) + 1, false) FROM offers;
SELECT setval(pg_get_serial_sequence('offer_salary_ranges', 'id'), coalesce(max(id), 0) + 1, false) FROM offer_salary_ranges;
SQL
```

`--disable-triggers` needs a superuser. Then compare the row counts of `raw_offers`,
`offers` and `offer_salary_ranges` with the counts from step 3. Start the worker and the API
again only when they match.

To restore the whole database instead (schema, history and data, for example onto a new server):

```bash
createdb --host=127.0.0.1 --username=jobradar jobradar
pg_restore --no-owner --exit-on-error --dbname="postgresql://jobradar@127.0.0.1:5432/jobradar" jobradar-before-revert.dump
```

Pass passwords through `PGPASSWORD` or a `~/.pgpass` file, never on the command line.
