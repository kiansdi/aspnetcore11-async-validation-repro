#!/usr/bin/env bash
# Pool test driver. Needs: throwaway container asyncval-repro-pg on 5432, app on 5080.
conns() { docker exec asyncval-repro-pg psql -U postgres -tAc "select count(*) from pg_stat_activity where datname='asyncval_repro'"; }
curl -s -o /dev/null http://localhost:5080/stats
for n in ${SIZES:-10 100 500 2000}; do
  r=$(curl -s -w " | %{http_code} %{time_total}s" -X POST http://localhost:5080/register -H "Content-Type: application/json" --data-binary @body-$n.json | head -c 220)
  echo "items=$n -> $r | maxInFlight=$(curl -s http://localhost:5080/stats) | pgConnsNow=$(conns)"
done
echo "--- /ping while a ${BIG:-2000}-item request validates"
curl -s -o big.txt -w "big: %{http_code} %{time_total}s\n" -X POST http://localhost:5080/register -H "Content-Type: application/json" --data-binary @body-${BIG:-2000}.json > bigcode.txt &
bp=$!
for i in 1 2 3 4 5; do curl -s -o /dev/null -w "ping$i: %{http_code} %{time_total}s\n" http://localhost:5080/ping; done
wait $bp; cat bigcode.txt; head -c 200 big.txt; echo
