# Runbook: backing up, reverting and restoring the database

For the operator, on a deliberate rollback. How the storage behaves is in [../DATABASE.md](../DATABASE.md).

**A failed deploy doesn't need this.** Migrations only add, so the previous app version runs on the newer schema: roll
back the app and leave the database. Revert a migration only when the schema itself has to go.

One procedure covers every migration, new ones included: `scripts/db-rollback.sh` reads from the database what a revert
dropped, so nothing here is written per migration. `DatabaseRollbackScriptTests` reverts to each migration on a real
Postgres and checks that every row and sequence comes back.

## Before you start

- Stop the worker and the API. The script refuses to run while any other session uses the database.
- Use the PostgreSQL client tools, same major version as the server (17), in bash. The role must own the database, may
  create databases, and may create the `vector` extension.
- Set the connection in the environment. The password goes in `PGPASSWORD` or `~/.pgpass`, never on a command line:

```bash
export PGHOST=127.0.0.1 PGPORT=5432 PGUSER=jobradar PGDATABASE=jobradar
```

On Railway the database is reachable only through a tunnel: `railway connect postgres --environment <env> --ssh
--tunnel-only`, then `PGPORT` is the port it prints.

## Revert

Name the newest migration to **keep**; every newer one is reverted (`0` keeps none). Read `down.sql` before you run it.

```bash
dotnet run --project src/JobRadar.Worker -- revert-script <migration to keep> > down.sql
scripts/db-rollback.sh revert down.sql
```

The script:

1. dumps the whole database to a new private directory in `~/jobradar-backups` (`BACKUP_DIR` changes the place);
2. restores the dump into a scratch database and compares every row, sequence and applied migration. Any difference
   stops it before anything is reverted;
3. asks you to type the database name, then reverts in one transaction;
4. checks that every table and column the revert kept is unchanged, and prints the `restore` command.

Keep that directory: it is the only copy of what was dropped. The profile, the CV, its adapted versions and the
owner's material exist nowhere else. It holds private data, so it never goes into a repository.

The API's `/health` answers 503 while the schema is behind the build.

## Bring the data back

With every writer still stopped, apply the migrations again, then restore:

```bash
ConnectionStrings__JobRadar='…' dotnet run --project src/JobRadar.Worker -- migrate
scripts/db-rollback.sh restore <backup directory>
```

It loads the dropped tables and columns, the scheduler's pause included, and puts the sequences back where they were:
a 👍/👎 link carries an item's id, so an id once handed out must not be used again. Everything is one transaction, and
it writes nothing unless each restored table equals the backup.

- It refuses when a dropped table already has rows (except the scheduler and `cv_tailoring_attempts`, which `migrate`
  fills itself and the restore replaces with the backup's rows), or when `migrate` hasn't applied every migration the backup had.
- A row that changed after the revert keeps its new state: a CV uploaded in the meantime doesn't get the old CV's upload
  id. The script prints how many rows that concerns.
- Restored cost approvals count only while the settings are the same and they haven't expired. Otherwise run
  `cost-project` again.

Start the worker and the API, check the app, then delete the backup directory.

## Restoring the whole database

Onto a new server, or when the volume is lost. The server must provide pgvector 0.8 or later.

```bash
(cd <backup directory> && sha256sum -c database.dump.sha256)
createdb "$PGDATABASE"
pg_restore --no-owner --no-privileges --exit-on-error --dbname="$PGDATABASE" <backup directory>/database.dump
```

The dump holds the schema, the migration history, every row and the sequence positions, so nothing else has to be set.
Never restore it over a database with newer data without a recovery plan agreed with Daniel.

## Removing pgvector

Reverting `AddOfferSearchIndexes` leaves the `vector` extension installed. Before switching to an image without
pgvector, revert to a migration older than it, then run `DROP EXTENSION vector;`, which fails if something still uses it.
