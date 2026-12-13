# Formats LoadGen JSON lines (stdin or files) as one readable line per run. Used by run-controls.sh.
import json, sys, fileinput
for l in fileinput.input():
    try: d = json.loads(l)
    except Exception: print(l, end=""); continue
    a = d["app"]; n = a["npgsql"]
    pend = n.get("counterPeaks", {}).get("db.client.connection.npgsql.pending_requests")
    tmo = n["counters"].get("db.client.connection.npgsql.timeouts", 0)
    print(f'{d["label"]:<40} {d["loadMs"]:>6}ms status={d["status"]} req p50/max={d["reqP50"]}/{d["reqMax"]}'
          f' | ping base={d["pingBaselineP50"]} n={d["pingN"]} p50={d["pingP50"]} p95={d["pingP95"]} max={d["pingMax"]} non200={d["pingNon200"]}'
          f' | started={a["totalStarted"]} inflight={a["maxInFlight"]} active={a["maxActive"]} poolOpen={n["peakOpen"]} pendingPeak={pend} poolTimeouts={tmo}'
          f' | probe={d["probe"]} pg={d["pgPeak"]}')
    if d["firstNon200Body"]: print("   first non-200:", d["firstNon200Body"][:200])
    for k, v in a["checkErrors"].items(): print("   checkError", v, "x", k[:150])
