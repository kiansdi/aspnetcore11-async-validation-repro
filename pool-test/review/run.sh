#!/usr/bin/env bash
# Reviewer's runner. Uses the existing Release build of ../ (not rebuilt) and the throwaway container asyncval-review-pg.
# Each run: fresh app process (fresh pool) with the given env, identical warm-up, one drive.py run, app stopped by its PID.
# Usage: run.sh <label> "<env assignments separated by |>" <drive.py args...>
set -u
DOTNET=dotnet
HERE=$(cd "$(dirname "$0")" && pwd)
APP_DLL=$HERE/../bin/Release/net11.0/AsyncValidationPoolTest.dll
OUT=${OUT:-$HERE/results.jsonl}
LOGDIR=${LOGDIR:-$TEMP/asyncval-review-logs}; mkdir -p "$LOGDIR"

app_pid() { netstat -ano | awk '$2 ~ /:5080$/ && $4 == "LISTENING" {print $5; exit}'; }
stop_app() { local p; p=$(app_pid); [ -n "$p" ] && taskkill //PID "$p" //F > /dev/null; for _ in $(seq 1 50); do [ -z "$(app_pid)" ] && return; sleep 0.1; done; }

label=$1; envs=$2; shift 2
[ -n "$(app_pid)" ] && { echo "port 5080 busy" >&2; exit 1; }
IFS="|" read -ra E <<< "Logging__LogLevel__Default=Warning|$envs"
(cd "$HERE/.." && env "${E[@]}" nohup "$DOTNET" "$APP_DLL" > "$LOGDIR/app-$label.log" 2>&1 &)
up=
for _ in $(seq 1 80); do
  [ "$(curl -s --max-time 2 -o /dev/null -w '%{http_code}' http://127.0.0.1:5080/ping)" = 200 ] && { up=1; break; }; sleep 0.25
done
[ -z "$up" ] && { echo "app did not start"; tail -5 "$LOGDIR/app-$label.log"; stop_app; exit 1; }
curl -s -o /dev/null -X POST http://127.0.0.1:5080/register -H "Content-Type: application/json" --data '[{"email":"w1@example.com"},{"email":"w2@example.com"}]'
for _ in 1 2 3 4 5; do curl -s -o /dev/null http://127.0.0.1:5080/ping; done
python3 "$HERE/drive.py" --label "$label" --out "$OUT" "$@"
stop_app
