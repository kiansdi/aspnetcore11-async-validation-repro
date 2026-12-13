#!/usr/bin/env bash
# Driver for CONTROLS.md. Needs: throwaway container asyncval-repro-pg on 5432 (roles appuser/otheruser, db asyncval_repro
# owned by appuser, see CONTROLS.md), Release builds of this app and ../pool-test-loadgen.
# Each run restarts the app (fresh pool), warms it up identically, runs LoadGen once, stops the app by its PID.
# Usage: one_run <label> "<app env assignments, separated by |>" <loadgen args...>
set -u
DOTNET=${DOTNET:-dotnet}
HERE=$(cd "$(dirname "$0")" && pwd)
APP_DLL=$HERE/bin/Release/net11.0/AsyncValidationPoolTest.dll
LG_DLL=$HERE/../pool-test-loadgen/bin/Release/net11.0/LoadGen.dll
OUT=${OUT:-$HERE/controls-results.jsonl}
mkdir -p "$HERE/logs"
SU="Host=localhost;Port=5432;Database=asyncval_repro;Username=postgres;Password=postgres"
APPU="Host=localhost;Port=5432;Database=asyncval_repro;Username=appuser;Password=app"
OTHER="Host=localhost;Port=5432;Database=postgres;Username=otheruser;Password=other"

app_pid() { netstat -ano | awk '$2 ~ /:5080$/ && $4 == "LISTENING" {print $5; exit}'; }

start_app() { # $1 label, $2 env assignments
  [ -n "$(app_pid)" ] && { echo "port 5080 busy (pid $(app_pid)), refusing to start" >&2; return 1; }
  local -a E; IFS="|" read -ra E <<< "$2"
  (cd "$HERE" && env "${E[@]}" nohup "$DOTNET" "$APP_DLL" > "logs/app-$1.log" 2>&1 &)
  local up=
  for _ in $(seq 1 60); do
    [ "$(curl -s --max-time 2 -o /dev/null -w '%{http_code}' http://127.0.0.1:5080/ping)" = 200 ] && { up=1; break; }
    grep -q 'Unhandled exception' "$HERE/logs/app-$1.log" 2>/dev/null && break; sleep 0.5
  done
  [ -z "$up" ] && { echo "app did not come up, see logs/app-$1.log" >&2; tail -5 "$HERE/logs/app-$1.log" >&2; stop_app; return 1; }
  # identical warm-up for every run
  curl -s -o /dev/null -X POST http://localhost:5080/register -H "Content-Type: application/json" --data-binary @"$HERE/body-10.json"
  for _ in 1 2 3 4 5; do curl -s -o /dev/null http://localhost:5080/ping; done
}

stop_app() { local p; p=$(app_pid); [ -n "$p" ] && taskkill //PID "$p" //F > /dev/null; for _ in $(seq 1 50); do [ -z "$(app_pid)" ] && return; sleep 0.1; done; }

one_run() { # label env loadgen-args...
  local label=$1${SUFFIX:-} envs=$2; shift 2
  local tw; tw=$(netstat -ano | awk '$3 ~ /:5432$/ && $4 == "TIME_WAIT"' | wc -l)
  echo "   [$label] TIME_WAIT sockets to :5432 before run: $tw" >&2
  start_app "$label" "$envs" || exit 1
  "$DOTNET" "$LG_DLL" run label="$label" out="$OUT" "$@" | python3 "$HERE/fmt-controls.py"
  echo "   app log: fail=$(grep -c '^fail:' "$HERE/logs/app-$label.log") exceptions=$(grep -oE '(Npgsql|Postgres|Timeout|InvalidOperation)[A-Za-z]*Exception' "$HERE/logs/app-$label.log" | sort | uniq -c | tr '\n' ' ')"
  stop_app
}

reps=${REPS:-3}
case "${1:-}" in
  init) # first start as appuser so EnsureCreated creates the tables owned by appuser
    start_app init "ConnectionStrings__Default=$APPU" && curl -s http://127.0.0.1:5080/stats && echo; stop_app ;;
  smoke) one_run smoke "QUERY_DELAY_MS=20" kind=big body="$HERE/body-500.json" probe="$OTHER" ;;
  c1) # ordinary load vs one big list; original superuser app, default pool; probe as postgres (like the original psql)
    for d in ${DELAYS:-5 20 100}; do for r in $(seq 1 $reps); do
      one_run "c1-d$d-burst100-r$r"    "QUERY_DELAY_MS=$d" kind=single total=100 conc=100 probe="${SU/asyncval_repro/postgres}"
      one_run "c1-d$d-single2000c100-r$r" "QUERY_DELAY_MS=$d" kind=single total=2000 conc=100 probe="${SU/asyncval_repro/postgres}"
      one_run "c1-d$d-big2000-r$r"     "QUERY_DELAY_MS=$d" kind=big body="$HERE/body-2000.json" probe="${SU/asyncval_repro/postgres}"
    done; done ;;
  c1x) # 2000 single-item requests all at once (concurrency 2000) at 100 ms: same concurrency as one 2000-item list
    for r in $(seq 1 $reps); do one_run "c1-d100-single2000c2000-r$r" "QUERY_DELAY_MS=100" kind=single total=2000 conc=2000 probe="${SU/asyncval_repro/postgres}"; done ;;
  c2) # non-superuser app role; Max Pool Size 20; Timeout 15 (default) and 5; probes as otheruser; pg monitor as postgres
    for t in ${TIMEOUTS:-15 5}; do for k in 1 3; do for r in $(seq 1 $reps); do
      one_run "c2-d100-pool20-t$t-big2000x$k-r$r" "QUERY_DELAY_MS=100|ConnectionStrings__Default=$APPU;Maximum Pool Size=20;Timeout=$t" \
        kind=big body="$HERE/body-2000.json" parallel=$k probe="$OTHER" pgmon="${SU/asyncval_repro/postgres}"
    done; done; done ;;
  c2b) # separate the two changes: non-superuser with the DEFAULT pool (100); probes as otheruser and as postgres
    for k in ${KS:-1 3}; do for r in $(seq 1 $reps); do
      one_run "c2b-d100-appuser-pool100-big2000x$k-other-r$r" "QUERY_DELAY_MS=100|ConnectionStrings__Default=$APPU" kind=big body="$HERE/body-2000.json" parallel=$k probe="$OTHER"
      one_run "c2b-d100-appuser-pool100-big2000x$k-su-r$r" "QUERY_DELAY_MS=100|ConnectionStrings__Default=$APPU" kind=big body="$HERE/body-2000.json" parallel=$k probe="${SU/asyncval_repro/postgres}"
    done; done ;;
  c2bmon) # C2b x1 with a server-side monitor (as postgres, takes one slot) to count appuser connections at the ceiling
    for r in $(seq 1 $reps); do
      one_run "c2bmon-d100-appuser-pool100-big2000x1-r$r" "QUERY_DELAY_MS=100|ConnectionStrings__Default=$APPU" kind=big body="$HERE/body-2000.json" probe="$OTHER" pgmon="${SU/asyncval_repro/postgres}"
    done ;;
  c1probe) # C1 bursts again with a dense probe (every 20 ms) so the probe samples inside the short load window
    for d in ${DELAYS:-5 20 100}; do for r in $(seq 1 $reps); do
      one_run "c1probe-d$d-burst100-r$r" "QUERY_DELAY_MS=$d" kind=single total=100 conc=100 probe="${SU/asyncval_repro/postgres}" probeEveryMs=20
    done; done ;;
  c3) # list cap: parameter attribute and wrapper DTO
    for d in ${DELAYS:-5 20 100}; do for r in $(seq 1 $reps); do
      one_run "c3-d$d-capped-param-2000-r$r" "QUERY_DELAY_MS=$d" kind=big path=register-capped body="$HERE/body-2000.json"
      one_run "c3-d$d-capped-dto-2000-r$r"   "QUERY_DELAY_MS=$d" kind=big path=register-wrapped body="$HERE/wrapped-2000.json"
    done; done ;;
  c3f) # cap as a user endpoint filter
    for d in ${DELAYS:-5 20 100}; do for r in $(seq 1 $reps); do
      one_run "c3-d$d-filter-2000-r$r" "QUERY_DELAY_MS=$d" kind=big path=register-filtered body="$HERE/body-2000.json"
    done; done
    one_run "c3-d20-filter-100" "QUERY_DELAY_MS=20" kind=big path=register-filtered body="$HERE/body-100.json" ;;
  c3ok) # cap not exceeded (100 items) on both routes, to show they work when within the limit
    one_run "c3-d20-capped-param-100" "QUERY_DELAY_MS=20" kind=big path=register-capped body="$HERE/body-100.json"
    one_run "c3-d20-capped-dto-100"   "QUERY_DELAY_MS=20" kind=big path=register-wrapped body="$HERE/wrapped-100.json" ;;
  c4) # per-request bound in UserService
    for lim in ${LIMITS:-8 16}; do for d in ${DELAYS:-5 20 100}; do for r in $(seq 1 $reps); do
      one_run "c4-d$d-limit$lim-big2000-r$r" "QUERY_DELAY_MS=$d|CHECK_CONCURRENCY=$lim" kind=big body="$HERE/body-2000.json" probe="${SU/asyncval_repro/postgres}"
    done; done; done ;;
  c4x) # bound under three concurrent big requests at 100 ms: per-request vs global gate
    for r in $(seq 1 $reps); do
      one_run "c4-d100-limit16-req-big2000x3-r$r" "QUERY_DELAY_MS=100|CHECK_CONCURRENCY=16" kind=big body="$HERE/body-2000.json" parallel=3
      one_run "c4-d100-limit16-global-big2000x3-r$r" "QUERY_DELAY_MS=100|CHECK_CONCURRENCY=16|CHECK_CONCURRENCY_SCOPE=global" kind=big body="$HERE/body-2000.json" parallel=3
    done ;;
  *) echo "usage: $0 init|smoke|c1|c1x|c1probe|c2bmon|c2|c2b|c3|c3f|c3ok|c4|c4x  (env: REPS, DELAYS, LIMITS, OUT)"; exit 1 ;;
esac
