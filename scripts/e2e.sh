#!/usr/bin/env bash
# The Playwright smoke suite in e2e/ (make e2e). With E2E_BASE_URL set it runs against that API (the
# factory's deploy step sets it to staging); without it, against the local stack: Postgres from
# docker-compose.yml, migrated by the worker's migrate, and the built API, torn down afterwards, like
# scripts/compose-smoke.sh. A failed migrate stops the run before the API starts.
# Needs Node 20+; locally also Docker, a .env (cp .env.example .env) and a built solution (make build).
# Against staging no browser is installed: the smoke tests use Playwright's request fixture only. Against the local
# stack Chromium is installed too (after npm ci, so it matches the pinned @playwright/test) for the browser test of
# the /sources list and Check scripts (e2e/tests/sources-board.spec.ts, sources-check.spec.ts), which skip
# themselves against staging.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
source scripts/compose-target.sh

# The API refuses to start without Auth settings. Synthetic values: the local suite never signs in (it never
# requests /signin), so no real Google client is needed.
local_auth=(env Auth__OwnerEmail=owner@example.test Auth__Google__ClientId=local-smoke Auth__Google__ClientSecret=local-smoke)

# run_suite [--with-browser]
run_suite() {
  (
    cd e2e
    npm ci --no-audit --no-fund --loglevel=error
    if [[ "${1:-}" == "--with-browser" ]]; then
      npx --no-install playwright install --with-deps chromium
    fi
    npx --no-install playwright test
  )
}

if [[ -n "${E2E_BASE_URL:-}" ]]; then
  echo "e2e: against $E2E_BASE_URL"
  run_suite
  exit 0
fi

api_dll=src/JobRadar.Api/bin/Debug/net10.0/JobRadar.Api.dll
worker_dll=src/JobRadar.Worker/bin/Debug/net10.0/JobRadar.Worker.dll
[[ -f "$api_dll" ]] || { echo "e2e: no $api_dll; run make build first" >&2; exit 1; }
[[ -f "$worker_dll" ]] || { echo "e2e: no $worker_dll; run make build first" >&2; exit 1; }
[[ -f .env ]] || { echo "e2e: no .env; cp .env.example .env" >&2; exit 1; }

require_local_docker e2e || exit 1

cleanup() {
  if [[ -n "${api_pid:-}" ]]; then kill "$api_pid" 2>/dev/null || true; fi
  docker compose down -v
}
trap cleanup EXIT

docker compose up -d --wait
connection_string=$(grep '^ConnectionStrings__JobRadar=' .env | cut -d= -f2-)
require_compose_target "$connection_string" e2e || exit 1
ConnectionStrings__JobRadar="$connection_string" dotnet "$worker_dll" migrate \
  || { echo "e2e: the worker's migrate failed" >&2; exit 1; }
ConnectionStrings__JobRadar="$connection_string" ASPNETCORE_URLS="http://127.0.0.1:5080" "${local_auth[@]}" dotnet "$api_dll" &
api_pid=$!

for _ in $(seq 1 60); do
  if curl -s -o /dev/null http://127.0.0.1:5080/health; then break; fi
  sleep 1
done

export E2E_BASE_URL=http://127.0.0.1:5080
echo "e2e: against the local stack ($E2E_BASE_URL)"
run_suite --with-browser
