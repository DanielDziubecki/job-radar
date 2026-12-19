# Sourced by scripts/compose-smoke.sh and scripts/e2e.sh after `docker compose up -d --wait`.
# require_compose_target <connection string> <label>: fails unless the connection string points at the Postgres this
# Compose project just started: host 127.0.0.1 or localhost, the port Compose published for postgres:5432, and the
# POSTGRES_DB and POSTGRES_USER from .env. Only then may the worker's migrate run against it, so a stale shared or
# deployed database in .env is never migrated by a local smoke run. The error names no connection detail.
require_compose_target() {
  local connection_string=$1 label=$2
  local host="" port="5432" database="" username="" pair key value published compose_port expected_db expected_user

  IFS=';' read -r -a pairs <<< "$connection_string"
  for pair in "${pairs[@]}"; do
    [[ "$pair" == *=* ]] || continue
    key=$(printf '%s' "${pair%%=*}" | tr '[:upper:]' '[:lower:]' | tr -d ' ')
    value=${pair#*=}
    case "$key" in
      host | server) host=$value ;;
      port) port=$value ;;
      database | db) database=$value ;;
      username | userid | user) username=$value ;;
    esac
  done

  published=$(docker compose port postgres 5432 2> /dev/null || true)
  compose_port=${published##*:}
  expected_db=$(grep '^POSTGRES_DB=' .env | cut -d= -f2- || true)
  expected_user=$(grep '^POSTGRES_USER=' .env | cut -d= -f2- || true)

  if [[ "$host" != "127.0.0.1" && "$host" != "localhost" ]] \
    || [[ -z "$compose_port" || "$port" != "$compose_port" ]] \
    || [[ -z "$expected_db" || "$database" != "$expected_db" ]] \
    || [[ -z "$expected_user" || "$username" != "$expected_user" ]]; then
    echo "$label: ConnectionStrings__JobRadar in .env does not point at the Compose Postgres; not migrating" >&2
    return 1
  fi
}
