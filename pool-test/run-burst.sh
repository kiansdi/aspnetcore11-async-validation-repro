#!/usr/bin/env bash
# K parallel big requests + pings during them
K=${K:-3}; N=${N:-2000}
curl -s -o /dev/null http://localhost:5080/stats
for k in $(seq 1 $K); do
  curl -s -o big-$k.txt -w "big$k: %{http_code} %{time_total}s\n" -X POST http://localhost:5080/register -H "Content-Type: application/json" --data-binary @body-$N.json > bigcode-$k.txt &
done
sleep 0.3
for i in 1 2 3 4 5; do curl -s -o /dev/null -w "ping$i: %{http_code} %{time_total}s\n" --max-time 30 http://localhost:5080/ping; done
wait
cat bigcode-*.txt; for k in $(seq 1 $K); do head -c 120 big-$k.txt; echo; done
echo "maxInFlight=$(curl -s http://localhost:5080/stats) pgConns=$(docker exec asyncval-repro-pg psql -U postgres -tAc "select count(*) from pg_stat_activity where datname='asyncval_repro'")"
