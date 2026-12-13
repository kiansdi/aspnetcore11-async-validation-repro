"""Independent load driver for the pool-test app (reviewer's own; does not reuse ../pool-test-loadgen).

One run = one load phase against an already running app, plus two probes that run during it:
  * an HTTP victim: GET /ping (needs one pooled DB connection) every --ping-every-ms, one at a time;
  * a DB victim: a separate non-pooled client (psycopg2, its own role) that connects + SELECT 1 every 100 ms,
    i.e. "another app or an admin on the same Postgres".
Load modes:
  big    : --k parallel POSTs, each carrying an --n item list, to --path
  single : --total one-item POSTs to --path with at most --conc in flight
Writes one JSON line per run to --out.
"""
import argparse, asyncio, json, threading, time, statistics

import aiohttp

BASE = "http://127.0.0.1:5080"


def items(n, offset=0):
    return [{"email": f"rv{offset + i}@example.com"} for i in range(n)]


def pct(xs, p):
    if not xs:
        return None
    xs = sorted(xs)
    return round(xs[min(len(xs) - 1, int(round(p / 100 * (len(xs) - 1))))], 4)


def db_probe(stop, out, dsn):
    import psycopg2
    while not stop.is_set():
        t0 = time.perf_counter()
        try:
            c = psycopg2.connect(dsn, connect_timeout=5)
            cur = c.cursor(); cur.execute("select 1"); cur.fetchone(); c.close()
            out.append((t0, time.perf_counter() - t0, "ok"))
        except Exception as e:  # noqa: BLE001
            out.append((t0, time.perf_counter() - t0, str(e).strip().splitlines()[0][:120]))
        time.sleep(0.1)


async def ping_loop(stop, out, every):
    async with aiohttp.ClientSession(connector=aiohttp.TCPConnector(limit=0, force_close=False)) as s:
        while not stop.is_set():
            t0 = time.perf_counter()
            try:
                async with s.get(BASE + "/ping", timeout=aiohttp.ClientTimeout(total=60)) as r:
                    await r.read(); st = r.status
            except Exception as e:  # noqa: BLE001
                st = type(e).__name__
            out.append((t0, time.perf_counter() - t0, st))
            await asyncio.sleep(every)


async def post(s, path, body):
    t0 = time.perf_counter()
    try:
        async with s.post(BASE + "/" + path, data=body, headers={"Content-Type": "application/json"},
                          timeout=aiohttp.ClientTimeout(total=300)) as r:
            txt = await r.text(); st = r.status
    except Exception as e:  # noqa: BLE001
        txt, st = "", type(e).__name__
    return st, time.perf_counter() - t0, txt[:160]


async def main(a):
    async with aiohttp.ClientSession() as s0:
        async with s0.get(BASE + "/stats") as r:  # resets the app's peaks
            await r.read()

    stop_t = threading.Event(); stop_a = asyncio.Event()
    pings, dbp = [], []
    th = None
    if a.dbprobe:
        th = threading.Thread(target=db_probe, args=(stop_t, dbp, a.dbprobe), daemon=True); th.start()
    pt = asyncio.create_task(ping_loop(stop_a, pings, a.ping_every_ms / 1000)) if a.ping_every_ms > 0 else None
    await asyncio.sleep(0.3)  # probes establish a baseline first

    t_start = time.perf_counter()
    async with aiohttp.ClientSession(connector=aiohttp.TCPConnector(limit=0)) as s:
        if a.mode == "big":
            def body(k):
                lst = items(a.n, k * a.n)
                return json.dumps({"users": lst} if a.wrapped else lst)
            res = await asyncio.gather(*[post(s, a.path, body(k)) for k in range(a.k)])
        else:
            sem = asyncio.Semaphore(a.conc)
            async def one(i):
                async with sem:
                    return await post(s, a.path, json.dumps(items(1, i)))
            res = await asyncio.gather(*[one(i) for i in range(a.total)])
    t_end = time.perf_counter()
    await asyncio.sleep(0.3)
    stop_a.set(); stop_t.set()
    if pt: await pt
    if th: th.join(10)

    async with aiohttp.ClientSession() as s0:
        async with s0.get(BASE + "/stats") as r:
            stats = await r.json()

    in_win = lambda t0: t_start <= t0 <= t_end
    pw = [p for p in pings if in_win(p[0])]
    pb = [p for p in pings if p[0] < t_start]
    ping_ok = [p[1] for p in pw if p[2] == 200]
    dw = [d for d in dbp if in_win(d[0])]
    statuses = {}
    for r_ in res:
        statuses[str(r_[0])] = statuses.get(str(r_[0]), 0) + 1
    dur = [r_[1] for r_ in res]
    rec = {
        "label": a.label, "mode": a.mode, "path": a.path, "n": a.n, "k": a.k, "total": a.total, "conc": a.conc,
        "wall_s": round(t_end - t_start, 3),
        "statuses": statuses,
        "req_p50_s": pct(dur, 50), "req_max_s": round(max(dur), 3),
        "sample_resp": res[0][2],
        "ping_baseline_p50_ms": round(1000 * statistics.median([p[1] for p in pb]), 1) if pb else None,
        "ping_n": len(pw), "ping_fail": sum(1 for p in pw if p[2] != 200),
        "ping_p50_ms": round(1000 * pct(ping_ok, 50), 1) if ping_ok else None,
        "ping_max_ms": round(1000 * max(ping_ok), 1) if ping_ok else None,
        "ping_fail_kinds": sorted({str(p[2]) for p in pw if p[2] != 200}),
        "db_n": len(dw), "db_fail": sum(1 for d in dw if d[2] != "ok"),
        # server-side refusals only (FATAL from Postgres); anything else (e.g. client port exhaustion) is a harness error
        "db_refused": sum(1 for d in dw if "too many clients" in d[2] or "reserved for roles" in d[2]),
        "db_client_err": sum(1 for d in dw if d[2] != "ok" and "FATAL" not in d[2]),
        "db_fail_kinds": sorted({d[2] for d in dw if d[2] != "ok"}),
        "db_max_ms": round(1000 * max(d[1] for d in dw), 1) if dw else None,
        "stats": stats,
    }
    with open(a.out, "a", encoding="utf-8") as f:
        f.write(json.dumps(rec) + "\n")
    st = stats
    print(f"{a.label}: wall={rec['wall_s']}s statuses={statuses} reqmax={rec['req_max_s']}s | "
          f"ping n={rec['ping_n']} fail={rec['ping_fail']} p50={rec['ping_p50_ms']} max={rec['ping_max_ms']}ms "
          f"(base {rec['ping_baseline_p50_ms']}) | db n={rec['db_n']} refused={rec['db_refused']} clientErr={rec['db_client_err']} | "
          f"inflight={st['maxInFlight']} started={st['totalStarted']} peakOpen={st['npgsql']['peakOpen']} "
          f"pendPeak={st['npgsql']['counterPeaks'].get('db.client.connection.pending_requests')} "
          f"errs={sum(st['checkErrors'].values())} {list(st['checkErrors'])[:1]}")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--label", required=True); p.add_argument("--out", required=True)
    p.add_argument("--mode", choices=["big", "single"], default="big")
    p.add_argument("--path", default="register"); p.add_argument("--wrapped", action="store_true")
    p.add_argument("--n", type=int, default=2000); p.add_argument("--k", type=int, default=1)
    p.add_argument("--total", type=int, default=2000); p.add_argument("--conc", type=int, default=100)
    p.add_argument("--ping-every-ms", type=int, default=25)
    p.add_argument("--dbprobe", default="host=127.0.0.1 port=5432 dbname=postgres user=otheruser password=other")
    asyncio.run(main(p.parse_args()))
