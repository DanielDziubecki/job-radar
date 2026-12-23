#!/usr/bin/env bash
# Reverts database migrations and brings the data back, for any migration (docs/runbooks/database-rollback.md).
#
#   db-rollback.sh revert <down.sql>       back up, prove the backup, then revert
#   db-rollback.sh restore <backup dir>    after `migrate`: load back what the revert dropped
#
# <down.sql> is the output of the worker's `revert-script <migration to keep>`. The connection comes from libpq's
# own settings (PGHOST, PGPORT, PGUSER, PGPASSWORD or ~/.pgpass) and PGDATABASE, never from an argument.
#
# The script names no table except the seeded ones below: what a revert dropped is read from the database, by
# comparing it with the restored backup. Every write is one transaction, so a failed step changes nothing.
set -euo pipefail

# Tables a migration fills when it is applied (a starting row, or a backfill from other tables). Only their rows are
# replaced on restore; any other dropped table must still be empty, or new data would be mixed with the old.
SEEDED_TABLES=" pipeline_scheduler cv_tailoring_attempts "

# One sort order, encoding and time zone everywhere: files are compared and rows hashed as text.
export LC_ALL=C PGCLIENTENCODING=UTF8 PGTZ=UTC
SCRATCH=""
REVERTED=""

say() { printf '%s\n' "$*"; }
die() { printf 'STOP: %s\n' "$*" >&2; exit 1; }
sql() { psql -X -q -At -v ON_ERROR_STOP=1 -d "$1" -c "$2"; }
# Runs on $1 each statement that the query $2 returns from the catalog of $3.
sql_from() { sql "$3" "$2" | psql -X -q -At -v ON_ERROR_STOP=1 -d "$1" -f -; }

cleanup() {
  local status=$?
  if [ "$status" -ne 0 ] && [ -n "$REVERTED" ]; then
    say "The revert was applied before this failure. Keep every writer stopped; the proven backup is in $REVERTED" >&2
  fi
  # Set only once createdb succeeded, so this drops only the scratch database this run created.
  if [ -n "$SCRATCH" ]; then dropdb --if-exists "$SCRATCH" || say "drop the scratch database $SCRATCH by hand" >&2; fi
}
trap cleanup EXIT

# The app's tables: ordinary ones in public, without EF's history table.
TABLES="SELECT c.oid, c.relname FROM pg_class c
  WHERE c.relnamespace = 'public'::regnamespace AND c.relkind = 'r' AND c.relname <> '__EFMigrationsHistory'
    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')"

# One statement per table: "table <name> <rows> <hash of every column of every row>".
FINGERPRINTS="WITH t AS ($TABLES)
  SELECT format('SELECT ''table %s '' || count(*) || '' '' || coalesce(md5(string_agg(h, '''' ORDER BY h COLLATE \"C\")), ''-'')
    FROM (SELECT md5(ROW(%s)::text) AS h FROM %I) AS r;',
    t.relname, string_agg(quote_ident(a.attname), ', ' ORDER BY a.attname COLLATE \"C\"), t.relname)
  FROM t JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
  GROUP BY t.relname ORDER BY t.relname COLLATE \"C\""

# One statement per identity or serial sequence: "sequence <name> <last value> <is called>".
SEQUENCES="WITH t AS ($TABLES)
  SELECT format('SELECT ''sequence %s '' || last_value || '' '' || is_called FROM %I;', s.relname, s.relname)
  FROM t JOIN pg_depend d ON d.refobjid = t.oid AND d.classid = 'pg_class'::regclass AND d.deptype IN ('a', 'i')
  JOIN pg_class s ON s.oid = d.objid AND s.relkind = 'S' ORDER BY s.relname COLLATE \"C\""

HISTORY='SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C"'
COLUMNS="WITH t AS ($TABLES)
  SELECT t.relname || '.' || a.attname FROM t JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0
    AND NOT a.attisdropped AND a.attgenerated = '' ORDER BY (t.relname || '.' || a.attname) COLLATE \"C\""

# The content of database $1, with the tables and columns that $2 has.
content() { sql_from "$1" "$FINGERPRINTS" "$2"; }

require_no_writers() {
  local others
  others="$(sql "$PGDATABASE" "SELECT coalesce(nullif(application_name, ''), 'unnamed') || ' (' || usename || ')' FROM pg_stat_activity
    WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend'")"
  [ -z "$others" ] || die "other sessions use $PGDATABASE; stop the worker, the API and every SQL session first: $others"
}

confirm() {
  local answer
  printf '%s\nType the database name (%s) to go on: ' "$1" "$PGDATABASE"
  read -r answer || answer=""
  [ "$answer" = "$PGDATABASE" ] || die "not confirmed; nothing changed"
}

restore_scratch() {
  local name
  name="rollback_check_$(date +%Y%m%d%H%M%S)_$$"
  createdb "$name"
  SCRATCH="$name"
  pg_restore --no-owner --no-privileges --exit-on-error --dbname="$SCRATCH" "$1"
}

revert() {
  local down="$1" root dir
  [ -r "$down" ] || die "can't read $down"
  head -n 1 "$down" | grep -q '^-- job-radar revert script' \
    || die "$down isn't the output of the worker's revert-script command"
  require_no_writers

  root="${BACKUP_DIR:-$HOME/jobradar-backups}"
  mkdir -p "$root"
  chmod 700 "$root"
  # This repository is public and the backup holds private data.
  if command -v git >/dev/null && git -C "$root" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    die "$root is inside a git checkout; set BACKUP_DIR to a private directory outside it"
  fi
  dir="$(mktemp -d "$root/$PGDATABASE-$(date +%Y%m%d%H%M%S)-XXXXXX")"

  say "1/4 Backing up $PGDATABASE to $dir"
  pg_dump --format=custom --no-owner --no-privileges --dbname="$PGDATABASE" --file="$dir/database.dump"
  (cd "$dir" && sha256sum database.dump > database.dump.sha256)

  say "2/4 Proving the backup: restoring it into a scratch database and comparing every row"
  restore_scratch "$dir/database.dump"
  content "$SCRATCH" "$SCRATCH" > "$dir/content"
  sql_from "$SCRATCH" "$SEQUENCES" "$SCRATCH" > "$dir/sequences"
  sql "$SCRATCH" "$HISTORY" > "$dir/history"
  sql "$SCRATCH" "$COLUMNS" > "$dir/columns"
  [ -s "$dir/content" ] && [ -s "$dir/history" ] || die "the backup holds no app tables; nothing changed"
  cmp -s "$dir/content" <(content "$PGDATABASE" "$PGDATABASE") \
    && cmp -s "$dir/sequences" <(sql_from "$PGDATABASE" "$SEQUENCES" "$PGDATABASE") \
    && cmp -s "$dir/history" <(sql "$PGDATABASE" "$HISTORY") \
    || die "the restored backup differs from $PGDATABASE; nothing changed"

  confirm "3/4 About to revert $PGDATABASE on ${PGHOST:-the local server}: $(head -n 1 "$down" | sed 's/^-- job-radar revert script: //')"
  require_no_writers
  psql -X -q -v ON_ERROR_STOP=1 --single-transaction -d "$PGDATABASE" -f "$down" > /dev/null \
    || die "the revert failed and was rolled back; nothing changed"
  REVERTED="$dir"

  say "4/4 Checking what is left"
  sql "$PGDATABASE" "$COLUMNS" > "$dir/columns.after"
  comm -23 <(sort "$dir/columns") <(sort "$dir/columns.after") > "$dir/dropped"
  content "$SCRATCH" "$PGDATABASE" > "$dir/kept.before"
  content "$PGDATABASE" "$PGDATABASE" > "$dir/kept.after"
  cmp -s "$dir/kept.before" "$dir/kept.after" \
    || die "a table the revert should have kept has changed"
  if cmp -s "$dir/history" <(sql "$PGDATABASE" "$HISTORY"); then
    say "Nothing to revert: no newer migration was applied. You can delete $dir"
    return
  fi

  say "Reverted. Newest migration now: $(sql "$PGDATABASE" "$HISTORY" | tail -n 1)"
  say "Dropped columns with data in the backup: $(wc -l < "$dir/dropped" | tr -d ' ')"
  say "To bring the data back later: stop every writer, run the worker's migrate, then: $0 restore $dir"
}

# The tables of $1 (names on stdin) in an order that loads a parent before its children.
parents_first() {
  local names
  names="$(cat)"
  [ -n "$names" ] || return 0
  sql "$1" "WITH RECURSIVE t AS ($TABLES), deep(oid, level) AS (
      SELECT oid, 0 FROM t
      UNION ALL
      SELECT c.conrelid, d.level + 1 FROM deep d JOIN pg_constraint c ON c.confrelid = d.oid AND c.contype = 'f' AND c.conrelid <> c.confrelid)
    SELECT t.relname FROM t JOIN deep USING (oid) GROUP BY t.relname ORDER BY max(level), t.relname COLLATE \"C\"" \
    | grep -Fx -f <(printf '%s\n' "$names")
}

# The columns of table $2 in the backup, quoted and joined: all, or only those (not) in the list file $3.
columns_of() {
  local table="$1" keep="$2" dropped="$3" prefix="${4:-}" name out=""
  while IFS= read -r name; do
    if grep -Fxq "$table.$name" "$dropped"; then [ "$keep" != kept ] || continue; else [ "$keep" != dropped ] || continue; fi
    out="$out${out:+, }$prefix\"$name\""
  done < <(sed -n "s/^$table\\.//p" "$BACKUP/columns")
  printf '%s' "$out"
}

# "COPY <target> FROM stdin" with the rows of table $2 from the scratch database.
copy_rows() {
  printf 'COPY %s (%s) FROM stdin;\n' "$1" "$3"
  sql "$SCRATCH" "COPY \"$2\" ($3) TO STDOUT"
  printf '\\.\n'
}

restore() {
  local load missing table kept dropped key set_list column rows expected
  BACKUP="$1"
  for load in database.dump database.dump.sha256 content sequences history columns dropped; do
    [ -r "$BACKUP/$load" ] || die "$BACKUP has no $load: it isn't a backup directory of a finished revert"
  done
  (cd "$BACKUP" && sha256sum --quiet -c database.dump.sha256) || die "the backup file has changed since it was proven"
  require_no_writers
  missing="$(comm -23 <(sort "$BACKUP/history") <(sql "$PGDATABASE" "$HISTORY" | sort))"
  [ -z "$missing" ] || die "run the worker's migrate first; not applied yet: $missing"

  # A table is dropped when all its columns are; the others lost only some.
  sed 's/\..*//' "$BACKUP/dropped" | sort -u > "$BACKUP/touched"
  : > "$BACKUP/tables"; : > "$BACKUP/partial"
  while IFS= read -r table; do
    if [ -z "$(columns_of "$table" kept "$BACKUP/dropped")" ]; then echo "$table" >> "$BACKUP/tables"; else echo "$table" >> "$BACKUP/partial"; fi
  done < "$BACKUP/touched"

  while IFS= read -r table; do
    case "$SEEDED_TABLES" in *" $table "*) continue ;; esac
    rows="$(sql "$PGDATABASE" "SELECT count(*) FROM \"$table\"")"
    [ "$rows" = 0 ] || die "$table already has $rows rows, written since migrate or by an earlier restore; nothing changed"
  done < "$BACKUP/tables"

  say "1/3 Restoring the backup into a scratch database"
  restore_scratch "$BACKUP/database.dump"
  cmp -s "$BACKUP/content" <(content "$SCRATCH" "$SCRATCH") || die "the backup no longer restores to what was proven; nothing changed"

  say "2/3 Loading what the revert dropped"
  load="$BACKUP/load.sql"
  : > "$load"
  while IFS= read -r table; do
    case "$SEEDED_TABLES" in *" $table "*) printf 'DELETE FROM "%s";\n' "$table" >> "$load" ;; esac
    copy_rows "\"$table\"" "$table" "$(columns_of "$table" all "$BACKUP/dropped")" >> "$load"
  done < <(parents_first "$SCRATCH" < "$BACKUP/tables")

  # A kept row gets its dropped columns back only if nothing else in it has changed since the backup: a CV
  # uploaded in the meantime, say, must not get the old CV's upload id.
  while IFS= read -r table; do
    kept="$(columns_of "$table" kept "$BACKUP/dropped")"
    dropped="$(columns_of "$table" dropped "$BACKUP/dropped")"
    key="$(sql "$SCRATCH" "SELECT string_agg(format('t.%I = b.%I', a.attname, a.attname), ' AND ') FROM pg_index i
      JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey) WHERE i.indisprimary AND i.indrelid = '\"$table\"'::regclass")"
    [ -n "$key" ] || die "$table has no primary key; nothing changed"
    set_list=""
    while IFS= read -r column; do set_list="$set_list${set_list:+, }\"$column\" = b.\"$column\""; done < <(sed -n "s/^$table\\.//p" "$BACKUP/dropped")
    {
      printf 'CREATE TEMP TABLE rollback_rows ON COMMIT DROP AS SELECT %s, %s FROM "%s" WITH NO DATA;\n' "$kept" "$dropped" "$table"
      copy_rows rollback_rows "$table" "$kept, $dropped"
      printf 'UPDATE "%s" t SET %s FROM rollback_rows b WHERE %s AND ROW(%s) IS NOT DISTINCT FROM ROW(%s);\n' "$table" "$set_list" "$key" \
        "$(columns_of "$table" kept "$BACKUP/dropped" t.)" "$(columns_of "$table" kept "$BACKUP/dropped" b.)"
      printf "SELECT '%s: ' || count(*) || ' row(s) changed or deleted since the backup keep their new state' FROM rollback_rows b\n" "$table"
      printf '  WHERE NOT EXISTS (SELECT 1 FROM "%s" t WHERE %s AND ROW(%s) IS NOT DISTINCT FROM ROW(%s)) HAVING count(*) > 0;\n' "$table" "$key" \
        "$(columns_of "$table" kept "$BACKUP/dropped" t.)" "$(columns_of "$table" kept "$BACKUP/dropped" b.)"
      printf 'DROP TABLE rollback_rows;\n'
    } >> "$load"
  done < "$BACKUP/partial"

  # A sequence goes back to its exact position, not to max(id): ids of deleted rows were handed out already, and a
  # digest link carries one.
  while IFS= read -r table; do
    sql_from "$SCRATCH" "SELECT format('SELECT format(''SELECT setval(%%L, %%s, %%L);'', %L, last_value, is_called) FROM %I;', quote_ident(s.relname), s.relname)
      FROM pg_depend d JOIN pg_class s ON s.oid = d.objid AND s.relkind = 'S'
      WHERE d.refobjid = '\"$table\"'::regclass AND d.classid = 'pg_class'::regclass AND d.deptype IN ('a', 'i')" "$SCRATCH" \
      | sed "s/^SELECT setval/SELECT FROM setval/" >> "$load"
    # Still inside the transaction: every restored table must equal the backup, or nothing is written.
    expected="$(grep "^table $table " "$BACKUP/content")"
    printf "DO \$check\$ BEGIN IF (%s) IS DISTINCT FROM '%s' THEN RAISE EXCEPTION 'restored table %s differs from the backup'; END IF; END \$check\$;\n" \
      "$(sql "$SCRATCH" "$FINGERPRINTS" | tr '\n' ' ' | sed 's/; */;\n/g' | grep -F "'table $table '" | sed 's/;$//')" "$expected" "$table" >> "$load"
  done < "$BACKUP/tables"

  require_no_writers
  psql -X -q -At -v ON_ERROR_STOP=1 --single-transaction -d "$PGDATABASE" -f "$load" \
    || die "the restore failed and was rolled back; keep every writer stopped"
  rm -f "$load"

  say "3/3 Checking"
  while IFS= read -r table; do
    grep -Fxq "$(grep "^table $table " "$BACKUP/content")" <(content "$PGDATABASE" "$SCRATCH") \
      || die "$table differs from the backup; keep every writer stopped"
  done < "$BACKUP/tables"
  say "Restored. Start the worker and the API, check the app, then delete $BACKUP: it holds private data."
}

[ $# -eq 2 ] || { sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
for tool in psql pg_dump pg_restore createdb dropdb sha256sum; do
  command -v "$tool" >/dev/null || die "$tool is missing (install the PostgreSQL client, same major version as the server)"
done
[[ "${PGDATABASE:-}" =~ ^[A-Za-z0-9_]+$ ]] || die "set PGDATABASE to the database to work on"
umask 077
case "$1" in
  revert) revert "$2" ;;
  restore) restore "$2" ;;
  *) die "unknown command $1" ;;
esac
