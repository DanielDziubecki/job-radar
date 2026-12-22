#!/usr/bin/env bash
# The final staging check helper (docs/runbooks/railway.md, "Final staging check (M1)"), run by Daniel on one staging build
# with the scheduler paused. `start` verifies the target and the deployments, backs up the owner's owner_profile and
# owner_cv rows inside the staging database, pauses the scheduler and confirms the pause. `finish` restores the rows
# in one transaction, resumes the scheduler, confirms it is running and prints one PASS/FAIL evidence line.
#
#   bash scripts/staging-check.sh start
#   bash scripts/staging-check.sh finish --digest <id> --result pass
#
# The database is reached only through a tunnel this script opens and controls itself:
# `railway connect postgres --environment staging --ssh --tunnel-only`, authenticated by your Railway login against
# the linked job-radar project's staging postgres service (the private URL is not reachable from a checkout). The
# script reads the local port from the tunnel's own output, never from an operator-supplied or ambient port, and
# closes the tunnel on exit. The credentials come from the staging postgres service via the Railway CLI; every
# inherited PG* variable is cleared before they are exported, and psql runs with --no-psqlrc, so no ambient libpq
# routing or startup file can send a write elsewhere. A read-only probe proves connectivity, and current_database()
# and current_user must equal the staging service's PGDATABASE and PGUSER, before any write or pause: a reachable but
# unrelated database is refused. Nothing private is printed or written: ids, commits, dates, row counts and PASS/FAIL
# only; raw database diagnostics (which can carry a failing row) never leave this script. Unexpected metadata values
# never reach output or state: the wrong-project refusal is a fixed message, deployment ids must be Railway UUIDs and
# the last scheduled run start a UTC timestamp (or none), or the evidence is refused as unusable.
#
# Needs: Railway CLI 5.91.2+ (logged in, this checkout linked to job-radar), node, psql, bash.

# Tracing off before anything runs: bash -x for troubleshooting, or an exported SHELLOPTS inherited at startup,
# would otherwise print the Railway variable response, the credential exports and captured database diagnostics
# (which can carry a failing row) to stderr. Verbose mode goes too, so no shell input echo survives either.
set +x +v
set -euo pipefail

root="$(cd -P "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
project=job-radar
env_name=staging
state_dir="${XDG_STATE_HOME:-$HOME/.local/state}/job-radar/staging-check"
state_file="$state_dir/state.env"
finish_file="$state_dir/finish.env"
tunnel_pid=""
tunnel_fifo=""

say() { printf '%s\n' "$*"; }
problem() { printf 'staging-check: %s\n' "$*" >&2; }
die() { problem "$*"; exit 1; }

# The state directory must live outside the checkout, physically: resolve symlinks (even a dangling one) and parent
# segments before comparing, so an alias that lands inside the repository is refused too. Node is already required.
state_root="${XDG_STATE_HOME:-$HOME/.local/state}"
state_root="$(node -e '
  const fs = require("fs"), path = require("path");
  const physical = (p, depth) => {
    if (depth > 40) { throw new Error("too many symlinks"); }
    let cur = path.sep;
    for (const part of path.resolve(p).split(path.sep).filter(Boolean)) {
      const next = path.join(cur, part);
      let st = null;
      try { st = fs.lstatSync(next); } catch {}
      cur = st && st.isSymbolicLink() ? physical(path.resolve(cur, fs.readlinkSync(next)), depth + 1) : next;
    }
    return cur;
  };
  console.log(physical(process.argv[1], 0));
' "$state_root" 2>/dev/null)" || state_root=""
[[ -n "$state_root" ]] || die "cannot resolve the state directory path"
case "$state_root/" in
  "$root/"*) die "the state directory must be outside the repository checkout: XDG_STATE_HOME points inside it" ;;
esac

# Reads JSON on stdin and prints only what is asked for; variable values never reach the terminal. Node's own
# diagnostics (a parse error can carry a response excerpt) are discarded; the parsers answer empty or active=invalid.
json() { node -e "$1" 2>/dev/null; }
fact() { grep "^$1=" <<<"$2" | head -n1 | cut -d= -f2- || true; }

manual_resume='manual recovery: railway ssh --service worker --environment staging, then: cd /app && dotnet JobRadar.Worker.dll scheduler resume (repeat until scheduler=resumed)'

# Close the tunnel this script opened and remove its pipe on every exit, including a failure.
cleanup() {
  if [[ -n "$tunnel_pid" ]]; then
    kill "$tunnel_pid" 2>/dev/null || true
    wait "$tunnel_pid" 2>/dev/null || true
  fi
  exec 3>&- 2>/dev/null || true
  [[ -n "$tunnel_fifo" ]] && rm -f "$tunnel_fifo"
}
trap cleanup EXIT

# The linked project must be job-radar (check_project) and staging must have postgres, api and worker
# (check_services). Each returns 1 with the cause. The CLI's raw stderr can carry request diagnostics: it is
# discarded, and a malformed response gets a fixed message.
check_project() {
  railway whoami >/dev/null 2>&1 || { problem "not logged in to Railway; run: railway login"; return 1; }
  local linked
  linked="$(railway status --json 2>/dev/null | json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{try{const j=JSON.parse(s);console.log((j&&j.name)||(j&&j.project&&j.project.name)||'')}catch{console.log('')}})")" \
    || { problem "cannot read the linked Railway project"; return 1; }
  [[ -n "$linked" ]] || { problem "cannot read the linked Railway project (malformed response; diagnostics withheld)"; return 1; }
  [[ "$linked" == "$project" ]] || { problem "wrong project: this checkout is not linked to $project"; return 1; }
}

check_services() {
  local services
  services="$(railway service list --environment "$env_name" --json 2>/dev/null | json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{try{const j=JSON.parse(s);console.log(Array.isArray(j)?j.map(v=>(v&&v.name)||v).join('\n'):'')}catch{console.log('')}})")" \
    || { problem "cannot list the services in $env_name"; return 1; }
  [[ -n "$services" ]] || { problem "cannot list the services in $env_name (malformed response; diagnostics withheld)"; return 1; }
  local svc
  for svc in postgres api worker; do
    grep -qx "$svc" <<<"$services" || { problem "missing service: $svc is not in $env_name"; return 1; }
  done
}

# The active (newest SUCCESS) deployment of a service: active_id=, active_commit=, newest_created_ms=. Records use
# the Railway CLI deployment-list shape: the Git SHA lives in meta.commitHash. Every history record must carry a
# Railway UUID id and a parseable createdAt; only the selected active record must also carry a full 40-hex
# meta.commitHash (an older non-Git deployment without commit metadata is normal history). Anything absent or
# malformed where it is required makes the list unusable (active=invalid), so two missing SHAs can never compare
# equal and an unexpected id value is never printed or persisted. active=none: no SUCCESS.
deployment_facts() { # <service>
  railway deployment list --service "$1" --environment "$env_name" --json 2>/dev/null | json '
    let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{
      let j; try{ j=JSON.parse(s); }catch{ console.log("active=invalid"); return; }
      if(!Array.isArray(j)){ console.log("active=invalid"); return; }
      for(const d of j){
        if(!d || typeof d!=="object"){ console.log("active=invalid"); return; }
        if(typeof d.id!=="string" || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(d.id)){ console.log("active=invalid"); return; }
        if(!Number.isFinite(Date.parse(d.createdAt))){ console.log("active=invalid"); return; }
      }
      const active=j.find(d=>d.status==="SUCCESS");
      if(!active){ console.log("active=none"); return; }
      const commit=active.meta && typeof active.meta.commitHash==="string" ? active.meta.commitHash : "";
      if(!/^[0-9a-f]{40}$/.test(commit)){ console.log("active=invalid"); return; }
      console.log("active_id="+active.id);
      console.log("active_commit="+commit);
      console.log("newest_created_ms="+Math.max(0,...j.map(d=>Date.parse(d.createdAt))));
    })'
}

# Sets api_id/api_commit/worker_id/worker_commit/newest_created_ms; returns 1 when a service has no usable active
# deployment (none active, or a missing/malformed id, commit SHA or createdAt).
read_deployments() {
  local api_facts worker_facts
  api_facts="$(deployment_facts api)" || { problem "cannot list the api deployments in $env_name"; return 1; }
  api_id="$(fact active_id "$api_facts")"; api_commit="$(fact active_commit "$api_facts")"
  if [[ -z "$api_id" ]]; then
    if grep -q '^active=invalid$' <<<"$api_facts"; then
      problem "deployment missing: api has no usable active deployment record in $env_name (missing or malformed id, commit or createdAt)"
    else
      problem "deployment missing: api has no active deployment in $env_name"
    fi
    return 1
  fi
  worker_facts="$(deployment_facts worker)" || { problem "cannot list the worker deployments in $env_name"; return 1; }
  worker_id="$(fact active_id "$worker_facts")"; worker_commit="$(fact active_commit "$worker_facts")"
  if [[ -z "$worker_id" ]]; then
    if grep -q '^active=invalid$' <<<"$worker_facts"; then
      problem "deployment missing: worker has no usable active deployment record in $env_name (missing or malformed id, commit or createdAt)"
    else
      problem "deployment missing: worker has no active deployment in $env_name"
    fi
    return 1
  fi
  local api_newest worker_newest
  api_newest="$(fact newest_created_ms "$api_facts")"
  worker_newest="$(fact newest_created_ms "$worker_facts")"
  newest_created_ms=$(( api_newest > worker_newest ? api_newest : worker_newest ))
}

# Runs a scheduler command in the deployed staging worker container and prints its stdout. The CLI's and the
# container's raw stderr can carry diagnostics: it is discarded; the worker's stdout report is content-free.
worker_command() { # pause|resume|status
  railway ssh --service worker --environment "$env_name" -- dotnet JobRadar.Worker.dll scheduler "$1" 2>/dev/null
}

# Sets status_state/status_run/status_last from `scheduler status` (the worker evidence contract this checklist
# ships, part of #101); returns 1 when unavailable.
read_status() {
  local out
  out="$(worker_command status)" || return 1
  status_state="$(fact scheduler "$out")"
  status_run="$(fact run_in_progress "$out")"
  status_last="$(fact last_scheduled_run_start "$out")"
  [[ "$status_state" == paused || "$status_state" == running ]] || return 1
  [[ "$status_run" == true || "$status_run" == false ]] || return 1
  # The worker prints a UTC timestamp or none; anything else is unexpected text that must never be printed or kept.
  [[ "$status_last" =~ ^(none|[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z)$ ]] || return 1
}

# Runs psql on the verified connection, capturing stdout and stderr together. On failure the raw diagnostics (which
# can carry the failing row) are discarded and only the exit code returns; on success the merged output is printed
# for the caller to capture. Nothing private reaches the terminal here.
psql_run() { # <psql arguments>
  local merged rc=0
  merged="$(psql --no-psqlrc --no-align --tuples-only --set=ON_ERROR_STOP=1 "$@" 2>&1)" || rc=$?
  if (( rc != 0 )); then return "$rc"; fi
  printf '%s\n' "$merged"
}

# Only key=<number> lines (row counts) are ever printed from a backup or restore.
counts_only() { grep -E '^[a-z_]+=[0-9]+$' || true; }

# The verified staging connection: credentials from the staging postgres service into non-PG locals, every inherited
# PG* variable cleared, then a tunnel this script opens itself to the staging postgres service, then only the
# verified values exported. Returns 1 with the cause.
setup_database() {
  local vars
  # The CLI's raw stderr can carry credentials or request diagnostics: it is discarded, never forwarded.
  vars="$(railway variable list --service postgres --environment "$env_name" --json 2>/dev/null)" \
    || { problem "cannot read the staging postgres variables (diagnostics withheld)"; return 1; }
  # A malformed response must not echo an excerpt through Node's parse error: catch it and answer empty.
  db_user="$(json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{let j;try{j=JSON.parse(s)}catch{console.log('');return}console.log((j&&j.PGUSER)||'')})" <<<"$vars")"
  db_password="$(json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{let j;try{j=JSON.parse(s)}catch{console.log('');return}console.log((j&&j.PGPASSWORD)||'')})" <<<"$vars")"
  db_name="$(json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{let j;try{j=JSON.parse(s)}catch{console.log('');return}console.log((j&&j.PGDATABASE)||'')})" <<<"$vars")"
  if [[ -z "$db_user" || -z "$db_password" || -z "$db_name" ]]; then
    problem "cannot read the staging postgres variables: missing or malformed PGUSER, PGPASSWORD or PGDATABASE (diagnostics withheld)"
    return 1
  fi
  # Clear first (an inherited exported PGPASSWORD would otherwise survive the assignment below), then export.
  local name
  while IFS= read -r name; do unset "$name"; done < <(compgen -e | grep '^PG' || true)

  # Open the authenticated tunnel ourselves and read its local port from its own output: never an operator-supplied
  # or ambient port, so a stale or unrelated listener cannot receive a write. The pipe holds no persistent content.
  install -d -m 700 "$state_dir" || { problem "cannot create the state directory $state_dir"; return 1; }
  tunnel_fifo="$state_dir/tunnel.$$.fifo"
  rm -f "$tunnel_fifo"
  mkfifo -m 600 "$tunnel_fifo" || { problem "cannot create the tunnel pipe"; return 1; }
  railway connect postgres --environment "$env_name" --ssh --tunnel-only >"$tunnel_fifo" 2>/dev/null &
  tunnel_pid=$!
  exec 3<>"$tunnel_fifo"
  local line port="" deadline=$(( $(date +%s) + 30 ))
  while (( $(date +%s) < deadline )); do
    if IFS= read -r -t 1 line <&3; then
      port="$(printf '%s\n' "$line" | sed -nE 's/.*(127\.0\.0\.1|localhost):([0-9]+).*/\2/p' | head -n1)"
      if [[ -n "$port" ]] && (( port >= 1 && port <= 65535 )); then break; fi
      port=""
    fi
    kill -0 "$tunnel_pid" 2>/dev/null || break
  done
  if [[ -z "$port" ]]; then
    problem "the staging tunnel did not start: run 'railway connect postgres --environment staging --ssh --tunnel-only' by hand to see why; nothing was written"
    return 1
  fi
  export PGHOST=127.0.0.1 PGPORT="$port" PGUSER="$db_user" PGPASSWORD="$db_password" PGDATABASE="$db_name" PGSSLMODE=disable
}

# A read-only probe before any write or pause: connectivity, then database identity. The tunnel must reach the
# staging postgres service itself: current_database() and current_user must equal the verified PGDATABASE/PGUSER.
# Returns 1 with the cause; a reachable but unrelated database is refused here, before any write or pause.
probe_database() {
  local out
  out="$(psql_run --command "SELECT 'probe=1'")" || { problem "staging database not reachable through the tunnel; nothing was written"; return 1; }
  [[ "$out" == "probe=1" ]] || { problem "staging database probe gave an unexpected answer; nothing was written"; return 1; }
  local identity
  identity="$(psql_run --command "SELECT 'db=' || current_database(); SELECT 'dbuser=' || current_user;")" \
    || { problem "cannot verify the staging database identity; nothing was written"; return 1; }
  if [[ "$identity" != "db=$db_name
dbuser=$db_user" ]]; then
    problem "database identity mismatch: the tunnel does not reach the staging postgres service; nothing was written"
    return 1
  fi
}

# After a failed start: resume, verify, and exit non-zero. The backup tables stay for finish --result fail.
recover_start() { # <why>
  local why="$1" rc=0
  worker_command resume >/dev/null 2>&1 || rc=1
  if (( rc == 0 )) && read_status && [[ "$status_state" == running ]]; then
    die "check did not start: $why; scheduler resumed, backup tables kept: run finish --result fail"
  fi
  problem "check did not start: $why"
  problem "scheduler not resumed"
  problem "$manual_resume"
  problem "then restore the owner rows: bash scripts/staging-check.sh finish --result fail"
  exit 1
}

cmd_start() {
  check_project || exit 1
  check_services || exit 1
  # The deployment-history cutoff is recorded BEFORE the first deployment snapshot: a deployment created during
  # startup (the worker SSH, the tunnel, the probe) is newer than the cutoff, so finish still fails the check even
  # when the active id never changes.
  local start_iso start_ms
  start_iso="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  start_ms=$(( $(date +%s) * 1000 ))
  read_deployments || exit 1
  [[ "$api_commit" == "$worker_commit" ]] || die "commits differ: api=$api_commit worker=$worker_commit"
  say "api deployment=$api_id commit=$api_commit"
  say "worker deployment=$worker_id commit=$worker_commit"
  read_status || die "scheduler status unavailable: the staging build must include the worker evidence contracts (part of #101); nothing was paused or written"
  setup_database || exit 1
  probe_database || exit 1
  # Refuse an unfinished check BEFORE writing the state file, so a second start can never replace the original
  # comparison baseline (ids, commits, start time, last scheduled run start) that finish judges the interval by.
  local tables
  tables="$(psql_run --command "SELECT 'backup_tables=' || count(*) FROM pg_tables WHERE tablename IN ('staging_check_owner_profile','staging_check_owner_cv')")" \
    || die "cannot check for an unfinished backup; nothing was written"
  [[ "$tables" == "backup_tables=0" ]] || die "unfinished check: run finish --result fail"
  (umask 077; cat > "$state_file" <<EOF
start_iso=$start_iso
start_ms=$start_ms
api_deployment=$api_id
api_commit=$api_commit
worker_deployment=$worker_id
worker_commit=$worker_commit
last_scheduled_run_start=$status_last
EOF
  ) || die "cannot write the state file $state_file"
  local backup
  backup="$(psql_run --file "$root/scripts/staging-check/backup.sql")" || die "backup failed (database diagnostics withheld); nothing was paused"
  say "$(printf '%s\n' "$backup" | counts_only)"
  local pause_out pause_rc=0
  pause_out="$(worker_command pause)" || pause_rc=$?
  if (( pause_rc != 0 )) || [[ "$pause_out" != *"scheduler=paused"* ]]; then
    recover_start "the pause command failed"
  fi
  if ! read_status || [[ "$status_state" != paused || "$status_run" != false ]]; then
    recover_start "status does not report paused with no run in progress"
  fi
  say "scheduler paused; check started"
}

# Records the current deployments and scheduler status into the f_* facts and judges the interval against the
# start baseline; sets reason only while it is still ok. finish calls it before the restore and again after it,
# immediately before the resume, so a deployment that lands during the restore cannot escape the verdict.
judge_build() {
  if read_deployments; then
    f_api_id="$api_id"; f_api_commit="$api_commit"; f_worker_id="$worker_id"; f_worker_commit="$worker_commit"
    if [[ "$reason" == ok && "$have_state" == 1 ]]; then
      if [[ "$f_api_id" != "$s_api_id" || "$f_worker_id" != "$s_worker_id" ]]; then
        reason=deployment_changed
      elif [[ "$f_api_commit" != "$s_api_commit" || "$f_worker_commit" != "$s_worker_commit" ]]; then
        reason=commit_changed
      elif (( newest_created_ms > start_ms )); then
        reason=new_deployment
      fi
    fi
  elif [[ "$reason" == ok ]]; then
    reason=deployments_unreadable
  fi
  if read_status; then
    if [[ "$reason" == ok ]]; then
      if [[ "$status_state" != paused ]]; then
        reason=not_paused
      elif [[ "$status_run" != false ]]; then
        reason=run_in_progress
      elif [[ "$have_state" == 1 && "$status_last" != "$s_last" ]]; then
        reason=scheduled_run_changed
      fi
    fi
  elif [[ "$reason" == ok ]]; then
    reason=status_unavailable
  fi
}

cmd_finish() {
  local result="" digest=""
  while [[ $# -gt 0 ]]; do
    case "$1" in
      --result|--digest)
        [[ $# -ge 2 ]] || die "bad arguments: $1 needs a value"
        if [[ "$1" == --result ]]; then result="$2"; else digest="$2"; fi
        shift 2 ;;
      *) die "bad arguments (usage: finish --result pass|fail [--digest <id>])" ;;
    esac
  done
  [[ "$result" == pass || "$result" == fail ]] || die "bad arguments: --result must be pass or fail"
  [[ -z "$digest" || "$digest" =~ ^[0-9]+$ ]] || die "bad arguments: --digest must be a number"

  # A wrong or unverified project stops finish before any database write or scheduler call.
  if ! check_project; then
    say "staging-check date=$(date -u +%Y-%m-%dT%H:%M:%SZ) result=FAIL reason=target_check_failed"
    exit 1
  fi

  # On the verified project, a failed or incomplete service listing fails the check but must not strand the owner
  # rows or the paused scheduler: restore (through the verified database path only) and resume still run, and
  # service_check_failed stays the final reason unless the resume cannot be confirmed.
  local reason=ok service_failed=0
  if ! check_services; then
    service_failed=1
    reason=service_check_failed
  fi
  local start_iso=unknown start_ms=0 s_api_id=unknown s_api_commit=unknown s_worker_id=unknown s_worker_commit=unknown s_last=unknown
  local have_state=0
  if [[ -f "$state_file" ]]; then
    have_state=1
    start_iso="$(fact start_iso "$(cat "$state_file")")"
    start_ms="$(fact start_ms "$(cat "$state_file")")"
    s_api_id="$(fact api_deployment "$(cat "$state_file")")"
    s_api_commit="$(fact api_commit "$(cat "$state_file")")"
    s_worker_id="$(fact worker_deployment "$(cat "$state_file")")"
    s_worker_commit="$(fact worker_commit "$(cat "$state_file")")"
    s_last="$(fact last_scheduled_run_start "$(cat "$state_file")")"
  else
    if [[ "$reason" == ok ]]; then reason=state_missing; fi
    problem "no local state file ($state_file): the deployments cannot be compared; restoring and resuming anyway"
  fi

  # Record the deployments and the scheduler status before resuming.
  local f_api_id=unknown f_api_commit=unknown f_worker_id=unknown f_worker_commit=unknown
  judge_build
  if [[ "$result" == fail && "$reason" == ok ]]; then
    reason=result_fail
  fi
  # PASS needs the published digest id; a missing id still restores and resumes, but the evidence reads FAIL.
  if [[ "$reason" == ok && "$result" == pass && -z "$digest" ]]; then
    reason=missing_digest
  fi

  # Restore on the same verified staging connection start used; a failure rolls back and keeps the backup tables.
  local restore_ok=0
  if setup_database && probe_database; then
    local restored
    if restored="$(psql_run --file "$root/scripts/staging-check/restore.sql")"; then
      restore_ok=1
      say "$(printf '%s\n' "$restored" | counts_only)"
    else
      reason=restore_failed
      local retry="bash scripts/staging-check.sh finish --result fail"
      if [[ -n "$digest" ]]; then retry="$retry --digest $digest"; fi
      problem "restore failed (database diagnostics withheld); owner rows and backup tables kept; retry: $retry"
    fi
  else
    reason=connection_failed
  fi

  # Refresh the evidence after the restore, immediately before the resume: a deployment or a scheduled run that
  # appeared while the restore ran must still fail the check.
  judge_build

  # Resume in every case, and confirm it; PASS is never printed without a confirmed running scheduler.
  local resume_rc=0
  worker_command resume >/dev/null 2>&1 || resume_rc=$?
  if (( resume_rc != 0 )) || ! read_status || [[ "$status_state" != running ]]; then
    reason=scheduler_not_resumed
    problem "scheduler not resumed"
    problem "$manual_resume"
  elif (( service_failed == 1 )); then
    reason=service_check_failed
  fi

  local verdict=FAIL
  if [[ "$reason" == ok ]]; then verdict=PASS; fi

  # Record the finish locally only once the verdict is final (after the resume verification), so the record can
  # never claim the requested pass while the evidence reads FAIL. The restore may already have committed.
  if (( restore_ok == 1 )); then
    if ! (umask 077; cat > "$finish_file" <<EOF
finish_iso=$(date -u +%Y-%m-%dT%H:%M:%SZ)
api_deployment=$f_api_id
api_commit=$f_api_commit
worker_deployment=$f_worker_id
worker_commit=$f_worker_commit
digest=${digest:-none}
result=$verdict
reason=$reason
EOF
    ); then
      if [[ "$reason" == ok ]]; then
        reason=state_update_failed
        verdict=FAIL
        problem "the local finish record could not be written; the restore already committed and the backup tables are dropped: verify the owner rows on /profile and /cv; do not re-run finish"
      fi
    fi
  fi

  say "staging-check date=$(date -u +%Y-%m-%dT%H:%M:%SZ) start=$start_iso api_start=$s_api_id api_finish=$f_api_id worker_start=$s_worker_id worker_finish=$f_worker_id api_commit_start=$s_api_commit api_commit_finish=$f_api_commit worker_commit_start=$s_worker_commit worker_commit_finish=$f_worker_commit digest=${digest:-none} result=$verdict reason=$reason"
  [[ "$verdict" == PASS ]] || exit 1
}

case "${1:-}" in
  start) cmd_start ;;
  finish) shift; cmd_finish "$@" ;;
  *) die "usage: staging-check.sh start | finish --result pass|fail [--digest <id>] (docs/runbooks/railway.md, \"Final staging check (M1)\")" ;;
esac
