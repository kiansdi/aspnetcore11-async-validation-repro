# Groups controls-results.jsonl by cell (label without the -rN repeat suffix) and prints a markdown table with
# ranges (min-max over repeats). Usage: python3 summarize-controls.py [prefix ...]
import json, re, sys
from collections import OrderedDict
prefixes = sys.argv[1:]
cells = OrderedDict()
for line in open(__file__.replace("summarize-controls.py", "controls-results.jsonl")):
    d = json.loads(line)
    if prefixes and not any(d["label"].startswith(p) for p in prefixes): continue
    cell = re.sub(r"-rerun\d*$", "-rerun", re.sub(r"-r\d+(?=$|-)", "", d["label"]))
    cells.setdefault(cell, []).append(d)
def rng(xs, fmt="{:.0f}"):
    xs = [x for x in xs if x is not None]
    if not xs: return "-"
    lo, hi = min(xs), max(xs)
    return fmt.format(lo) if lo == hi else f"{fmt.format(lo)}-{fmt.format(hi)}"
print("| cell | n | time ms | status | /ping p50 ms | /ping max ms | /ping non-200 | checks started | max in-flight | max active | pool open peak | pool waiters peak | pool timeouts | check errors | probe ok/fail (first error) |")
print("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|")
for cell, rs in cells.items():
    st = {}
    for r in rs:
        for k, v in r["status"].items(): st[k] = st.get(k, 0) + v
    pn = sum(sum(r["pingNon200"].values()) for r in rs); pt = sum(r["pingN"] for r in rs)
    errs = {}
    for r in rs:
        for k, v in r["app"]["checkErrors"].items():
            k2 = k.split(":")[0] + ": " + (k.split(": ", 2)[-1][:60]); errs[k2] = errs.get(k2, 0) + v
    pr = [r["probe"] for r in rs if r["probe"]]
    probe = "-" if not pr else f'{sum(p["ok"] for p in pr)}/{sum(p["fail"] for p in pr)}' + (f' ({next(p["firstError"] for p in pr if p["firstError"])})' if any(p["firstError"] for p in pr) else "")
    print(f'| {cell} | {len(rs)} | {rng([r["loadMs"] for r in rs])} | {st} | {rng([r["pingP50"] for r in rs], "{:.1f}")} | {rng([r["pingMax"] for r in rs])} | {pn}/{pt} '
          f'| {rng([r["app"]["totalStarted"] for r in rs])} | {rng([r["app"]["maxInFlight"] for r in rs])} | {rng([r["app"]["maxActive"] for r in rs])} '
          f'| {rng([r["app"]["npgsql"]["peakOpen"] for r in rs])} | {rng([r["app"]["npgsql"].get("counterPeaks", {}).get("db.client.connection.npgsql.pending_requests") for r in rs])} '
          f'| {rng([r["app"]["npgsql"]["counters"].get("db.client.connection.npgsql.timeouts", 0) for r in rs])} | {"; ".join(f"{v} x {k}" for k, v in errs.items()) or 0} | {probe} |')
