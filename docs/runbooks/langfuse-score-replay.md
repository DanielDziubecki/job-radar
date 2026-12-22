# Runbook: Langfuse score contract replay

A controlled synthetic replay that confirms the two Cloud behaviours above: a score is accepted before
its trace is ingested, and re-posting the same score `id` upserts to one score with the latest value and
`traceId`. Run it **after the deploy, against the staging Langfuse project**, in your own shell (needs
`curl`, `jq` and `openssl`). It uses a synthetic score (name `contract-replay`, id
`staging-contract-replay-{random}`), never a real digest item id or the `user-feedback` name, so it adds
no rating data and does not pollute the eval signal.

**Privacy.** Take the keys from the Railway staging variables into your own shell — already injected by
Railway, or entered at hidden prompts (`read -rs`), never typed into a command that shell history keeps;
they never enter the repo. Only the final **yes / no / inconclusive** outcome is recorded, outside the
public repository. Never commit the keys, the score bodies, or the raw readback output.

**0. Setup — generate the ids before anything is posted.** `B` must be known independently of the
readback, because it is generated here, before the run.

```bash
# In your own shell; the keys come from the Railway staging variables, never from the repo.
export LANGFUSE_HOST="https://cloud.langfuse.com"   # the staging project's EU host
# Use keys already injected into this shell by Railway; otherwise enter them at the hidden prompts.
# `read -rs` does not echo and does not save the value in shell history. Never type a key into an
# `export` command: with normal Bash history enabled, that saves the literal secret in history.
[ -n "${LANGFUSE_PUBLIC_KEY:-}" ] || { read -rs -p 'Langfuse public key: ' LANGFUSE_PUBLIC_KEY; echo; }
[ -n "${LANGFUSE_SECRET_KEY:-}" ] || { read -rs -p 'Langfuse secret key: ' LANGFUSE_SECRET_KEY; echo; }
export LANGFUSE_PUBLIC_KEY LANGFUSE_SECRET_KEY
AUTH="$(printf '%s:%s' "$LANGFUSE_PUBLIC_KEY" "$LANGFUSE_SECRET_KEY" | base64 -w0)"

A="$(openssl rand -hex 16)"; B="$(openssl rand -hex 16)"     # two 32-hex trace ids
SCORE_ID="staging-contract-replay-$(openssl rand -hex 4)"    # synthetic score id
SPAN_A="$(openssl rand -hex 8)"; SPAN_B="$(openssl rand -hex 8)"
echo "A=$A B=$B score=$SCORE_ID"                              # keep B known independently
```

**1. Post both scores before either trace exists.** Both writes must answer 2xx before any trace is
sent; a non-2xx write makes the run **inconclusive** (stop here).

```bash
post_score() {  # $1=value $2=traceId
  curl -sS -o /dev/null -w '%{http_code}' -X POST "$LANGFUSE_HOST/api/public/scores" \
    -H "Authorization: Basic $AUTH" -H 'Content-Type: application/json' \
    -d "{\"id\":\"$SCORE_ID\",\"traceId\":\"$2\",\"name\":\"contract-replay\",\"value\":$1,\"dataType\":\"NUMERIC\"}"
}
S1="$(post_score 1 "$A")"; S2="$(post_score 0 "$B")"
echo "score writes: $S1 $S2"   # both must be 2xx before step 2
```

**2. Only now create traces A and B** (OTLP/HTTP JSON). If JSON OTLP is refused, use the ingestion
fallback below with the same ids.

```bash
NOW_NS="$(date +%s%N)"
trace_body() {  # $1=traceId $2=spanId
  printf '{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"contract-replay"}}]},"scopeSpans":[{"scope":{"name":"contract-replay"},"spans":[{"traceId":"%s","spanId":"%s","name":"contract-replay","kind":1,"startTimeUnixNano":"%s","endTimeUnixNano":"%s"}]}]}]}' "$1" "$2" "$NOW_NS" "$NOW_NS"
}
T1="$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$LANGFUSE_HOST/api/public/otel/v1/traces" \
  -H "Authorization: Basic $AUTH" -H 'Content-Type: application/json' -d "$(trace_body "$A" "$SPAN_A")")"
T2="$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$LANGFUSE_HOST/api/public/otel/v1/traces" \
  -H "Authorization: Basic $AUTH" -H 'Content-Type: application/json' -d "$(trace_body "$B" "$SPAN_B")")"
echo "trace writes: $T1 $T2"
```

Fallback if OTLP JSON is refused — `POST /api/public/ingestion` with one `trace-create` event per trace,
batched in one `{"batch":[…]}`. The two ids are different: each event's envelope `id` is a fresh unique
event id (another `openssl rand -hex 16`, **not** the trace id), while the 32-hex trace id (A or B)
belongs in `body.id`; `timestamp` is an ISO-8601 instant. See Langfuse's
[ingestion API schema](https://langfuse.com/docs/api).

**3. Confirm both traces are visible before reading the score back.** A trace that never becomes
visible makes the run **inconclusive**, not a contract result.

```bash
for T in "$A" "$B"; do
  code=000
  for i in $(seq 1 60); do
    code="$(curl -sS -o /dev/null -w '%{http_code}' "$LANGFUSE_HOST/api/public/traces/$T" -H "Authorization: Basic $AUTH")"
    [ "$code" = 200 ] && break; sleep 3
  done
  echo "trace $T visible: $code"   # must be 200 for both
done
```

**4. Poll both score reads in the same bounded window** (up to ~3 minutes): `GET /api/public/scores/{id}`
and the list filtered by name `contract-replay`, every round. Pass only when the by-id read **and** the
single matching list entry both show value `0` and `traceId` `B`. A failed HTTP or JSON read is not
evidence the score is missing — keep polling; only a `404` on the by-id read answers "no such score".

```bash
RESULT=inconclusive; LAST_GOOD=""
for i in $(seq 1 60); do   # ~3 minutes; both reads in every round
  ID_CODE="$(curl -sS -o by-id.json -w '%{http_code}' "$LANGFUSE_HOST/api/public/scores/$SCORE_ID" -H "Authorization: Basic $AUTH")"
  LIST_CODE="$(curl -sS -o list.json -w '%{http_code}' "$LANGFUSE_HOST/api/public/scores?name=contract-replay" -H "Authorization: Basic $AUTH")"
  # Valid round: the list answers 200 with parseable JSON, and the by-id read answers 200
  # (parseable) or 404. Anything else is a failed read: retry, never conclude "missing".
  if [ "$LIST_CODE" = 200 ] && jq -e . list.json >/dev/null 2>&1 \
     && { [ "$ID_CODE" = 404 ] || { [ "$ID_CODE" = 200 ] && jq -e . by-id.json >/dev/null 2>&1; }; }; then
    if [ "$ID_CODE" = 200 ]; then
      VAL="$(jq -r '.value // empty' by-id.json)"; TID="$(jq -r '.traceId // empty' by-id.json)"
    else
      VAL=""; TID=""   # 404: the by-id read answers "no such score"
    fi
    N="$(jq --arg id "$SCORE_ID" '[.data[] | select(.id==$id)] | length' list.json)"
    LVAL="$(jq --arg id "$SCORE_ID" -r '[.data[] | select(.id==$id)][0].value // empty' list.json)"
    LTID="$(jq --arg id "$SCORE_ID" -r '[.data[] | select(.id==$id)][0].traceId // empty' list.json)"
    LAST_GOOD="by-id value=$VAL traceId=$TID; list matches=$N value=$LVAL traceId=$LTID"
    # Pass only when both reads agree: exactly one score, value 0, traceId B.
    if [ "$N" = 1 ] && [ "$VAL" = 0 ] && [ "$TID" = "$B" ] && [ "$LVAL" = 0 ] && [ "$LTID" = "$B" ]; then
      RESULT=yes; break
    fi
  fi
  sleep 3
done
# Window ended with successful reads showing another state -> no; reads never succeeded -> inconclusive.
[ "$RESULT" = inconclusive ] && [ -n "$LAST_GOOD" ] && RESULT=no
echo "readback: $RESULT — $LAST_GOOD (expected: one score, value=0, traceId=$B)"
```

**5. Clean up** — delete the synthetic score and the local raw readback files, then record only the
outcome outside the repo.

```bash
curl -sS -o /dev/null -w 'delete: %{http_code}\n' -X DELETE "$LANGFUSE_HOST/api/public/scores/$SCORE_ID" \
  -H "Authorization: Basic $AUTH"
rm -f by-id.json list.json   # raw output stays local and is never committed
```

**Result (yes / no / inconclusive).**
- **Yes** — both score writes 2xx, both traces visible, and both reads agree: exactly one score with
  that id, value `0`, `traceId` `B`, in the by-id read and in the single matching list entry. The
  contract holds.
- **No** — setup succeeded (both writes 2xx and both traces visible) but the window ends with
  successful reads showing a dropped score (404 / no list match), two scores for the one id, or a
  value/`traceId` other than `0`/`B` in either read. The contract is disproved; the ordering fix is a
  follow-up ticket.
- **Inconclusive** — any score write non-2xx, a trace never visible, or reads that never succeed
  (HTTP errors or unparseable JSON throughout the window). Failed setup and failed reads are not a
  contract result; fix the setup and run again.
