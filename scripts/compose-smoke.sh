#!/usr/bin/env bash
# Compose smoke test (AC9): Postgres from docker-compose.yml, the worker's migrate, then the built API against it,
# GET /health == 200. /health stays 503 until every migration is applied, so a failed migrate stops here.
# Needs a built solution (make build) and a .env (cp .env.example .env). Always tears the stack down.
set -euo pipefail

source "$(dirname "${BASH_SOURCE[0]}")/compose-target.sh"

# The API refuses to start without Auth settings. Synthetic values: the smoke never signs in (it never requests
# /signin), so no real Google client is needed.
local_auth=(env Auth__OwnerEmail=owner@example.test Auth__Google__ClientId=local-smoke Auth__Google__ClientSecret=local-smoke)

worker_dll=src/JobRadar.Worker/bin/Debug/net10.0/JobRadar.Worker.dll
[[ -f "$worker_dll" ]] || { echo "compose-smoke: no $worker_dll; run make build first" >&2; exit 1; }

require_local_docker compose-smoke || exit 1

cleanup() {
  if [[ -n "${api_pid:-}" ]]; then kill "$api_pid" 2>/dev/null || true; fi
  docker compose down -v
}
trap cleanup EXIT

docker compose up -d --wait

connection_string=$(grep '^ConnectionStrings__JobRadar=' .env | cut -d= -f2-)
require_compose_target "$connection_string" compose-smoke || exit 1
ConnectionStrings__JobRadar="$connection_string" dotnet "$worker_dll" migrate \
  || { echo "compose-smoke: the worker's migrate failed" >&2; exit 1; }
ConnectionStrings__JobRadar="$connection_string" ASPNETCORE_URLS="http://127.0.0.1:5080" "${local_auth[@]}" \
  dotnet src/JobRadar.Api/bin/Debug/net10.0/JobRadar.Api.dll &
api_pid=$!

for _ in $(seq 1 60); do
  status=$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5080/health || true)
  if [[ "$status" == "200" ]]; then
    echo "GET /health returned 200"
    exit 0
  fi
  sleep 1
done

echo "GET /health did not return 200 within 60 s (last status: ${status:-none})" >&2
exit 1
