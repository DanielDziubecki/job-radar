#!/usr/bin/env bash
# Sets up Job Radar's Railway project from .railway/railway.ts (docs/runbooks/railway.md), once, by Daniel.
# Safe to run again: each step looks first and skips what already exists.
#
#   railway login                       # your own account, in the browser; nothing is printed here
#   bash scripts/railway-bootstrap.sh
#
# What it does, for production and then staging (a duplicate of production):
#   1. creates the project `job-radar` and links this checkout to it (first run only);
#   2. `railway config plan`, then `railway config apply` (it asks you before applying);
#   3. the secrets: asks for the OpenRouter key in a hidden prompt, generates the digest link-signing
#      key, and stores both in Railway only (never on disk, never printed);
#   4. the api's public domain on port 8080, renamed to job-radar(-staging).up.railway.app if free;
#   5. checks that the api has Auth__OwnerEmail, Auth__Google__ClientId, Auth__Google__ClientSecret and
#      ForwardedHeaders__KnownNetworks (set by you, docs/RAILWAY.md "Google sign-in"); if any is missing it
#      stops without deploying that environment (or any after it) and names the missing variables;
#   6. one deploy of origin/main, worker first (its pre-deploy command runs the migrations).
# A stop in staging leaves production deployed; running the script again deploys production once more.
# Left to you (Railway has no API for them): turning off automatic deploys, and the two project
# tokens for the ai-factory. The script ends by saying where to click.
#
# Needs: Railway CLI 5.42.1+ (npm i -g @railway/cli), Node 22+, npm, git, openssl.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

project=job-radar
say() { printf '\n== %s\n' "$*"; }
die() { printf 'railway-bootstrap: %s\n' "$*" >&2; exit 1; }

for tool in railway node npm git openssl; do
  command -v "$tool" >/dev/null || die "needs $tool on PATH"
done
railway whoami >/dev/null 2>&1 || die "not logged in to Railway; run: railway login"

# Reads JSON on stdin and prints only what is asked for; variable values never reach the terminal.
json() { node -e "$1"; }
has_key() { # has_key <service> <environment> <KEY>
  railway variable list --service "$1" --environment "$2" --json 2>/dev/null \
    | json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{try{process.exit(Object.hasOwn(JSON.parse(s),'$3')?0:1)}catch{process.exit(1)}})"
}
railway_domains() { # railway_domains <environment>: the api's *.up.railway.app domains, one per line
  railway domain list --service api --environment "$1" --json 2>/dev/null \
    | json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{const out=new Set();const walk=v=>{if(typeof v==='string'){const m=v.replace(/^https?:\/\//,'');if(/^[a-z0-9-]+\.up\.railway\.app$/.test(m))out.add(m)}else if(v&&typeof v==='object')Object.values(v).forEach(walk)};try{walk(JSON.parse(s))}catch{};console.log([...out].join('\n'))})"
}

say "the IaC SDK (.railway, pinned by its lockfile)"
npm ci --prefix .railway --ignore-scripts --no-audit --no-fund --loglevel=error

say "project $project"
if railway status --json >/dev/null 2>&1; then
  linked="$(railway status --json | json "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{const j=JSON.parse(s);console.log(j.name ?? j.project?.name ?? '')})")"
  [[ "$linked" == "$project" ]] || die "this checkout is linked to '$linked', not '$project'; run railway unlink first"
  echo "linked to $project"
else
  railway init --name "$project"
fi

openrouter_key=""
sha="$(git rev-parse origin/main)"

for env in production staging; do
  say "environment $env"
  if ! railway environment list --json | grep -q "\"$env\""; then
    [[ "$env" == staging ]] || die "no production environment in $project"
    # piped: with a terminal on stdout the CLI opens a wizard for per-service overrides; staging needs none
    railway environment new staging --duplicate production --json | cat >/dev/null
  fi

  say "$env: plan, then apply (.railway/railway.ts)"
  railway config plan --environment "$env"
  railway config apply --environment "$env"

  say "$env: secrets (stored in Railway only)"
  if has_key worker "$env" Llm__ApiKey; then
    echo "worker Llm__ApiKey: already set"
  else
    if [[ -z "$openrouter_key" ]]; then
      read -rsp "OpenRouter API key for Job Radar (hidden; the same key goes to both environments): " openrouter_key
      echo
      [[ -n "$openrouter_key" ]] || die "no key typed"
    fi
    printf '%s' "$openrouter_key" | railway variable set Llm__ApiKey --stdin --skip-deploys --service worker --environment "$env" >/dev/null
    echo "worker Llm__ApiKey: set"
  fi
  if has_key worker "$env" Digest__LinkSigningKey && has_key api "$env" Digest__LinkSigningKey; then
    echo "Digest__LinkSigningKey: already set on worker and api"
  else
    # one key per environment, the same on both services (the worker signs, the api checks)
    signing_key="$(openssl rand -base64 48 | tr -d '\n')"
    for svc in worker api; do
      printf '%s' "$signing_key" | railway variable set Digest__LinkSigningKey --stdin --skip-deploys --service "$svc" --environment "$env" >/dev/null
    done
    unset signing_key
    echo "Digest__LinkSigningKey: generated and set on worker and api"
  fi

  say "$env: the api's public domain"
  label="$project"; [[ "$env" == staging ]] && label="$project-staging"
  want="$label.up.railway.app"
  domains="$(railway_domains "$env")"
  if [[ -z "$domains" ]]; then
    railway domain --service api --environment "$env" --port 8080 >/dev/null
    domains="$(railway_domains "$env")"
  fi
  if ! grep -qx "$want" <<<"$domains"; then
    current="$(head -n1 <<<"$domains")"
    [[ -n "$current" ]] || die "Railway gave the api no domain in $env"
    railway domain update "$current" --domain "$label" --service api --environment "$env" >/dev/null \
      || echo "could not rename $current to $want (taken?); keeping $current"
    domains="$(railway_domains "$env")"
  fi
  echo "api in $env: https://$(grep -x "$want" <<<"$domains" || head -n1 <<<"$domains")"

  say "$env: the api's Google sign-in settings"
  # A plain string, not an array: Bash 3.2 (macOS) with set -u treats an empty array as unbound.
  missing=""
  for key in Auth__OwnerEmail Auth__Google__ClientId Auth__Google__ClientSecret ForwardedHeaders__KnownNetworks; do
    has_key api "$env" "$key" || missing="${missing:+$missing }$key"
  done
  if [[ -n "$missing" ]]; then
    die "api in $env is missing $missing; nothing deployed in $env. Set them as docs/RAILWAY.md \"Google sign-in\" says, then run this again"
  fi
  echo "api in $env: all four set"

  say "$env: deploy origin/main ($sha), worker then api"
  railway redeploy --service worker --environment "$env" --commit "$sha" --yes
  railway redeploy --service api --environment "$env" --commit "$sha" --yes
done
unset openrouter_key

cat <<'EOF'

== Done in code. Left for you in Railway (no API for these):

1. Automatic deploys off: in each environment (production, staging), open the worker and the api,
   Settings → Source → automatic deploys → Disable. Only the ai-factory deploys, at the commit it
   names; with them on, every merge would reach production before staging and the smoke tests.
2. Project tokens for the ai-factory: Project → Settings → Tokens, one for `staging`
   (factory-staging) and one for `production` (factory-production). Type them into the hidden
   prompt on the VPS:
     ssh -t ai-factory-dev
     cd ~/src/ai-factory && git pull && bash scripts/setup-railway.sh job-radar
3. If a domain above is not job-radar(-staging).up.railway.app, tell the factory: its deploy.yml
   and the sandbox allowlist name those two hosts.
EOF
