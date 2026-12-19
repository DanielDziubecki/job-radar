# Sourced by scripts/compose-smoke.sh and scripts/e2e.sh. The local smokes migrate a database, so they must only ever
# touch the Postgres their own Compose project starts on this machine. Errors name no connection detail.

# require_local_docker <label>: fails unless the Docker engine `docker compose` talks to runs on this machine (a unix
# socket). With a remote engine (DOCKER_HOST or a context over tcp:// or ssh://) the published port belongs to the
# remote host, while the worker would connect to this machine's loopback, so nothing may start, migrate or tear down.
require_local_docker() {
  local label=$1 endpoint
  if [[ -n "${DOCKER_HOST:-}" ]]; then
    endpoint=$DOCKER_HOST
  else
    endpoint=$(docker context inspect --format '{{.Endpoints.docker.Host}}' 2> /dev/null || true)
  fi
  if [[ "$endpoint" != unix://* ]]; then
    echo "$label: the Docker engine is not local (not a unix socket); not starting the Compose stack" >&2
    return 1
  fi
}

# require_compose_target <connection string> <label>: fails unless the connection string is exactly
#   Host=127.0.0.1;Port=<port>;Username=<POSTGRES_USER>;Password=<POSTGRES_PASSWORD>;Database=<POSTGRES_DB>
# with the values from .env and the port Compose published for postgres:5432 on 127.0.0.1. Nothing else is accepted
# (no localhost, no quoting, no extra or repeated keys), so what is checked here is exactly what Npgsql connects to.
# The POSTGRES_* values must be plain ([A-Za-z0-9_.-]) for the same reason.
require_compose_target() {
  local connection_string=$1 label=$2 published port user password database plain='^[A-Za-z0-9_.-]+$'

  published=$(docker compose port postgres 5432 2> /dev/null || true)
  user=$(grep '^POSTGRES_USER=' .env | cut -d= -f2- || true)
  password=$(grep '^POSTGRES_PASSWORD=' .env | cut -d= -f2- || true)
  database=$(grep '^POSTGRES_DB=' .env | cut -d= -f2- || true)

  if [[ "$published" =~ ^127\.0\.0\.1:([0-9]+)$ ]]; then
    port=${BASH_REMATCH[1]}
  else
    port=""
  fi

  if [[ -z "$port" ]] || ! [[ "$user" =~ $plain && "$password" =~ $plain && "$database" =~ $plain ]] \
    || [[ "$connection_string" != "Host=127.0.0.1;Port=$port;Username=$user;Password=$password;Database=$database" ]]; then
    echo "$label: ConnectionStrings__JobRadar in .env does not point at the Compose Postgres; not migrating" >&2
    return 1
  fi
}
