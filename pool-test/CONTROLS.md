# Pool test: controls for the large-list claim in RESULTS.md

Date: 2026-12-13. RESULTS.md claimed that one large list request fans out unbounded concurrent DB checks. At 100 ms per check,
it takes every pool connection, slows unrelated requests, and with defaults Postgres refuses other clients.
This file tests that claim against controls. Each measured claim is labelled PROVEN or INCONCLUSIVE at the end.

## Setup (same for every control unless stated)

- ASP.NET Core 11.0.1, SDK 11.0.101, Npgsql 11.0.0 (+4d174200), Npgsql EF 11.0.0, **Release** build.
  RESULTS.md does not say which configuration it used.
- Throwaway `postgres:17` (17.12) container `asyncval-repro-pg` with default settings. The app, Postgres (Docker Desktop, WSL2)
  and the load generator all run on one Windows machine.
- `Program.cs` behaviour at the defaults matches the original: `/register` is unchanged, there is no concurrency bound, and the app
  connects as `postgres`. What was added:
  - `/stats` also returns `totalStarted` (checks started), `maxActive` (checks past the optional gate), `checkErrors`
    (exceptions thrown by checks), and `npgsql` (peaks of Npgsql's own pool metrics, read in-process every 10 ms so that measuring
    takes no Postgres slot). `poolOpen` = idle + used physical connections. `pool waiters` = peak of
    `db.client.connection.npgsql.pending_requests`. `pool timeouts` = `db.client.connection.npgsql.timeouts`.
  - `CHECK_CONCURRENCY=N` with `CHECK_CONCURRENCY_SCOPE=request|global` (C4). Unset means unbounded, as before.
  - `/register-capped`, `/register-wrapped` and `/register-filtered` (C3).
  - The connection string comes from `ConnectionStrings__Default` (C2). That was already supported, so no code change was needed.
- Cross-check: in the regression run, `poolOpen` equals the server-side `pg_stat_activity` count from `run-test.sh` (10 / 43 / 64).
  In C2 the server-side monitor showed `appuser` = 20 = `poolOpen`.
- Load: `../pool-test-loadgen` (an HttpClient console app).
  - Each run: reset `/stats`, take 10 baseline `/ping`s, then run the load.
  - During the load, `/ping` runs as a sequential loop (20 ms apart) for the whole load window.
  - An optional probe opens a **fresh non-pooled** connection every 250 ms (`SELECT 1`) as another client.
  - An optional server-side monitor holds one long-lived connection. It was used only in C2, where there is headroom: it takes a slot.
- Every run restarts the app (fresh pool) and applies the same warm-up (one 10-item POST and 5 pings). Every cell was repeated 3
  times. Tables show min-max over the repeats.
- **/ping columns:** `/ping max` is the meaningful number. When a deep pool queue forms, the first ping waits behind it and later
  pings run after it drains, so the p50 stays low.
- **Probe counts:** the probe loop starts about 100 ms before the load, so the first "ok" in each run is a pre-load sample.
  In the saturated C1 rows, successful probes *during* the load were zero. The 100-request bursts last under 250 ms, so they were
  rerun with a probe every 20 ms (`c1probe`).
- **Status cells** are summed over the repeats. For example, "300x200" means 3 runs x 100 requests, all 200.
- Raw data: `controls-results.jsonl`, one JSON line per run. Tables: `python3 summarize-controls.py [prefix]`.

## Exact commands

```bash
# Postgres (throwaway) and roles
docker run --rm -d --name asyncval-repro-pg -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:17
until docker exec asyncval-repro-pg pg_isready -U postgres -h localhost; do sleep 1; done
docker exec asyncval-repro-pg psql -U postgres -tAc "show max_connections" -c "show superuser_reserved_connections" -c "show reserved_connections"
docker exec asyncval-repro-pg psql -U postgres -v ON_ERROR_STOP=1 \
  -c "CREATE ROLE appuser LOGIN PASSWORD 'app'" -c "CREATE ROLE otheruser LOGIN PASSWORD 'other'" \
  -c "CREATE DATABASE asyncval_repro OWNER appuser"

# Builds (EmitCompilerGeneratedFiles to inspect the validation generator output for C3)
cd pool-test          && dotnet build -c Release -p:EmitCompilerGeneratedFiles=true
cd ../pool-test-loadgen && dotnet build -c Release
dotnet bin/Release/net11.0/LoadGen.dll defaults     # C0: defaults from the Npgsql 11.0.0 binary

# Controls (Git Bash, from pool-test/). REPS (default 3), DELAYS, LIMITS, TIMEOUTS, KS, SUFFIX are optional env overrides.
./run-controls.sh init                 # first start as appuser: EnsureCreated makes appuser own the table
DELAYS=100 ./run-controls.sh c1; DELAYS="5 20" ./run-controls.sh c1
./run-controls.sh c1x                  # 2000 single-item requests at concurrency 2000, 100 ms
./run-controls.sh c1probe              # the 100-request bursts again, probe every 20 ms
TIMEOUTS=15 ./run-controls.sh c2; TIMEOUTS=5 ./run-controls.sh c2
./run-controls.sh c2b                  # x3 cells were hit by a host artifact, see C2b. They were rerun one at a time:
for r in 1 2 3; do  # wait for client TIME_WAIT sockets to drain between runs
  until [ "$(netstat -ano | awk '$3 ~ /:5432$/ && $4 == "TIME_WAIT"' | wc -l)" -lt 500 ]; do sleep 5; done
  KS=3 REPS=1 SUFFIX=-rerun$r ./run-controls.sh c2b
done
./run-controls.sh c2bmon               # C2b x1 with a server-side monitor (as postgres, takes one slot)
./run-controls.sh c3; ./run-controls.sh c3ok; ./run-controls.sh c3f
./run-controls.sh c4; ./run-controls.sh c4x
python3 summarize-controls.py          # tables below

# Regression: the original scripts, unmodified, against the default app (superuser, no bound)
QUERY_DELAY_MS=20 dotnet bin/Release/net11.0/AsyncValidationPoolTest.dll > logs/app-regression.log 2>&1 &
SIZES="10 100 2000" ./run-test.sh; K=3 ./run-burst.sh        # then stop the app by the PID listening on :5080
```

Regression result: all 200. `pgConnsNow` 10 / 43 / 64 matches `/stats` `npgsql.peakOpen`. `run-burst.sh` still reproduces
"too many clients already" for psql with three 2000-item lists at 20 ms.

The first `-rerun` was run with `SUFFIX=-rerun` and the later ones with `-rerun2` and `-rerun3`. The summarizer groups all three.

## C0. Defaults, verified

| setting | value | how verified | source |
|---|---|---|---|
| Npgsql `Maximum Pool Size` | **100** | `new NpgsqlConnectionStringBuilder().MaxPoolSize` from the 11.0.0 binary = 100 | [docs](https://www.npgsql.org/doc/connection-string-parameters.html) ("100 since 3.1"), [source](https://github.com/npgsql/npgsql/blob/main/src/Npgsql/NpgsqlConnectionStringBuilder.cs) `[DefaultValue(100)]` |
| Npgsql `Minimum Pool Size` | 0 | binary | same |
| Npgsql `Timeout` | **15 s** | binary: `Timeout` = 15 | docs: "The time to wait (in seconds) while trying to establish a connection before terminating the attempt and generating an error", default 15. Source: `DefaultTimeout = 15` |
| Pool wait uses `Timeout` | **yes** | Measured (C2). With `Timeout=5` the first pool timeouts end the request at 5.7-5.8 s; with `Timeout=15` at 16.2-16.3 s. Error: `The connection pool has been exhausted, either raise 'Max Pool Size' (currently 20) or 'Timeout' (currently 5 seconds)` | Not stated in the docs pages read (connection-string-parameters, performance, basic-usage). [PoolingDataSource.cs](https://github.com/npgsql/npgsql/blob/main/src/Npgsql/PoolingDataSource.cs) `RentAsync`: "We're at max capacity. Block on the idle channel with a timeout." The message string was also found in the 11.0.0 `Npgsql.dll` |
| Npgsql `ConnectionIdleLifetime` | 300 s | binary | XML docs in the 11.0.0 package |
| Postgres `max_connections` | **100** | `SHOW` in the container | [PG 17 docs](https://www.postgresql.org/docs/17/runtime-config-connection.html): "The default is typically 100 connections" |
| Postgres `superuser_reserved_connections` | **3** | `SHOW` | same page: "The default value is three connections." At or above `max_connections - superuser_reserved_connections` active connections, "new connections will be accepted only for superusers" |
| Postgres `reserved_connections` | 0 | `SHOW` | same page: "The default value is zero connections." |

Source links point at `main`. The authority for 11.0.0 is the binary: values printed from it, the message string found in
it, and the measured timeout behaviour.

RESULTS.md's numbers are right: 100, 15 s and 100. But the keyword is wrong for Npgsql 11. **`Max Pool Size=20` is rejected.** The builder
throws `ArgumentException: Couldn't set max pool size`, and the app fails at startup. `Maximum Pool Size` and `MaxPoolSize` work. The
pool-exhausted error message itself still tells you to "raise 'Max Pool Size'".

## C1. Ordinary load vs one large list (app as `postgres` superuser, default pool 100; probe = fresh `postgres` connection)

| delay | load | time ms | status | /ping max ms | checks | max in-flight | pool open peak | pool waiters peak | probe ok/fail |
|---|---|---|---|---|---|---|---|---|---|
| 5 | 100 single-item at once | 98-106 | 300x200 | 3-30 | 100 | 65-70 | 64-69 | - | not sampled |
| 5 | 2000 single-item, concurrency 100 | 356-382 | 6000x200 | 14-67 | 2000 | 100 | **100** | 1 | 3/3 "too many clients already" |
| 5 | one 2000-item list | 691-822 | 3x200 | 4-10 | 2000 | 21-32 | 20-32 | - | 10/0 |
| 20 | 100 single-item at once | 137-147 | 300x200 | 22-67 | 100 | 88-90 | 89-91 | - | not sampled |
| 20 | 2000 single-item, concurrency 100 | 620-632 | 6000x200 | 13-40 | 2000 | 100 | **100** | 1 | 3/6 "too many clients already" |
| 20 | one 2000-item list | 843-936 | 3x200 | 14-19 | 2000 | 71-78 | 71-77 | - | 12/0 |
| 100 | 100 single-item at once | 225-247 | 300x200 | 36-60 | 100 | 100 | **100** | 1 | not sampled (3/0 are pre-load) |
| 100 | 2000 single-item, concurrency 100 | 2346-3561 | 6000x200 | 30-55 | 2000 | 100 | **100** | 1 | 3/31 "too many clients already" |
| 100 | one 2000-item list | 2346-2372 | 3x200 | **1113-1543** | 2000 | 1383-1640 | **100** | **1284-1541** | 3/24 "too many clients already" |
| 100 | 2000 single-item, **concurrency 2000** | 2440-2476 | 6000x200 | **1205-1665** | 2000 | 1386-1560 | **100** | **1287-1461** | 3/25 "too many clients already" |

Burst rerun with a probe every 20 ms (`c1probe`, 3 repeats each):

| delay | 100 single-item at once | pool open peak | probe ok/fail during load |
|---|---|---|---|
| 5 | 96-101 ms | 51-55 | 9/0 |
| 20 | 139-150 ms | 83-90 | 9/0 |
| 100 | 244-255 ms | **100** | 7/11 "sorry, too many clients already" |

No app errors in any C1 run. Reading:
- **Taking every pool connection, and the Postgres refusal, are not special to large lists.**
  - Sustained 100-way single-item load (2000 requests at concurrency 100) reaches `poolOpen` = 100 at every delay. The superuser
    probe is refused ("too many clients already") at 5, 20 and 100 ms.
  - A one-shot burst of 100 does the same only at 100 ms. At 5 and 20 ms it reaches 51-91 connections.
  - At 5 and 20 ms, one 2000-item list does *not* fill the pool (20-78 connections) and the probe always connects. The loop that
    starts the checks is the bottleneck.
  - The refusal follows from the default app pool (100) equalling `max_connections` (100) with a superuser app role. Any load
    that keeps 100 checks in flight causes it.
- **What is specific to the large list is queue depth: one request becomes N concurrent clients.**
  - At 100 ms, the list puts 1284-1541 waiters in Npgsql's pool queue, and an unrelated `/ping` waits 1.1-1.5 s.
  - The same total work from 100 concurrent clients leaves at most 1 waiter, and `/ping` stays under 60 ms.
  - 2000 concurrent single-item requests reproduce the list's numbers: 1287-1461 waiters, `/ping` 1.2-1.7 s.
  - So the mechanism is ordinary pool queueing. The amplification is that one HTTP request supplies 2000-way concurrency.

## C2. Non-superuser app role, `Maximum Pool Size=20` (100 ms; probe = fresh `otheruser` connection; server monitor as `postgres`)

Drain time predicted from items x delay / pool: one list about 10 s, three lists about 30 s.

| Timeout | big lists at once | time ms | status | /ping max ms | /ping non-200 | pool open (server: appuser) | pool waiters peak | pool timeouts | probe ok/fail |
|---|---|---|---|---|---|---|---|---|---|
| 15 s | 1 | 11263-12266 | 3x200 | **8134-10535** | 0/27 | 20 (20; all roles 21) | 1881 | 0 | 135/0 |
| 15 s | 3 | 16229-16340 | **9x500** | 8972-14797 | 0/29 | 20 (20; 21) | 5851-5871 | **3203-3212** | 186/0 |
| 5 s | 1 | 5704-5825 | **3x500** | 3592-5012 | **1/24** | 20 (20; 20-21) | 1881 | **1000-1020** | 68/0 |
| 5 s | 3 | 6315-6336 | **9x500** | 4880-5517 | **2/24** | 20 (20; 21) | 5871-5881 | **5011-5041** | 75/0 |

The check errors are all `NpgsqlException: The connection pool has been exhausted ... (currently 20) or 'Timeout' (currently N seconds)`.

- With the pool well below `max_connections`, the database stays open to everyone else: 464/464 probe connections as another
  role succeeded, and Postgres never held more than 21 client connections.
- Other users **of the same app** are still hurt, and more so than with a pool of 100. The queue is the same length but drains 5x
  slower.
  - `/ping` waited up to 8-15 s.
  - With `Timeout=5`, unrelated `/ping` calls failed with 500 (3 of 48).
- **The pool wait timeout fires, and then the list request itself fails with 500.** It fires whenever the drain time exceeds `Timeout`:
  - one list at `Timeout=5` (10 s needed);
  - three lists at the default 15 s (30 s needed).

### C2b. Non-superuser role with the default pool of 100 (separates the role change from the pool-size change)

| big lists at once | probe as | time ms | status | /ping max ms | /ping non-200 | pool open | check errors | probe ok/fail |
|---|---|---|---|---|---|---|---|---|
| 1 | otheruser | 2803-3091 | **3x500** | 1218-1593 | 0/41 | 100 attempted | 93-352 per run: `53300: remaining connection slots are reserved for roles with the SUPERUSER attribute` | 30/3 (same 53300) |
| 1 | postgres | 2810-2941 | **3x500** | 1512-1869 | 1/42 | 100 attempted | same error | 30/0 |
| 3 (clean reruns) | otheruser | 8165-8287 | **9x500** | 4131-6831 | 0/35 | 100 attempted | 383-418 per run, same 53300 | 75/14 (same 53300) |
| 3 (clean reruns) | postgres | 8283-8556 | **9x500** | 5188-5958 | 1/34 | 100 attempted | 374-460 per run, same 53300 | 90/0 |
| 1, server monitor (`c2bmon`) | otheruser | 2804-2995 | **3x500** | 1195-1763 | 3/44 | server: **appuser 96**, all client backends 96 + monitor | 115-143 per run, same 53300 | 30/3 (same 53300) |

- A default pool (100) is larger than what a non-superuser may hold. Non-superusers are refused once 97 (100 - 3) connections are
  active. The monitor measured `appuser` at 96 while the monitor itself held 1 slot, which fits. The pool tries to open more connections than
  Postgres allows that role.
  - Postgres refuses them, and the large-list request **fails its own validation with 500**, with no pool timeout involved.
  - Other non-superuser clients are sometimes refused. Superuser clients always get in, through the 3 reserved slots.
- **Host artifact, excluded from the table.** The first x3 attempts also produced thousands of
  `Failed to connect to 127.0.0.1:5432 ---> SocketException (10048)`, and a later app start failed with the same error.
  - Cause: Windows client ephemeral port exhaustion. About 21,800 `TIME_WAIT` sockets to :5432; the dynamic range is 13,977 ports.
  - Each refused-connection run leaves about 5,600 `TIME_WAIT` sockets. The clean reruns started with fewer than 500.
  - The ratio of sockets to logged 53300 errors (about 5,600 to 400) is not explained.
  - The raw rows without the `-rerun` suffix are kept in the JSONL but not used.

## C3. List-length cap (2000 items, cap 100)

| delay | variant | status | checks started | max in-flight | pool open peak | pool waiters peak | /ping max ms | time ms |
|---|---|---|---|---|---|---|---|---|
| 5 | `[MaxLength(100)]` on the endpoint parameter | 3x400 | **2000** | 22-25 | 22-24 | - | 8-9 | 765-803 |
| 5 | `[MaxLength(100)]` on a wrapper DTO property | 3x400 | **2000** | 22-24 | 21-23 | - | 6 | 713-845 |
| 5 | user endpoint filter `Count > 100` -> 400 | 3x400 | **2000** | 22-23 | 22-23 | - | 4-8 | 726-746 |
| 20 | parameter | 3x400 | **2000** | 75-81 | 75-80 | - | 15-17 | 816-857 |
| 20 | DTO | 3x400 | **2000** | 75-79 | 75-78 | - | 17-24 | 825-858 |
| 20 | endpoint filter | 3x400 | **2000** | 61-76 | 61-76 | - | 15-25 | 811-944 |
| 100 | parameter | 3x400 | **2000** | 1508-1651 | 100 | 1409-1551 | 1240-1514 | 2363-2394 |
| 100 | DTO | 3x400 | **2000** | 1525-1646 | 100 | 1426-1547 | 1299-1909 | 2401-3575 |
| 100 | endpoint filter | 3x400 | **2000** | 1520-1584 | 100 | 1421-1485 | 1150-1654 | 2386-2427 |
| 20 | each variant with 100 items | 200 | 100 | 43-54 | 43-54 | - | 17-19 | 99-120 |

- The cap rejects the request with 400 (`"The field users must be a string or array type with a maximum length of '100'."`), but
  **only after all 2000 per-item async checks have started and finished**. The pool and `/ping` impact matches the uncapped list in
  C1. The cap does not mitigate this.
- **Generated code agrees.** See `obj/Release/net11.0/generated/Microsoft.Extensions.Validation.ValidationsGenerator/.../ValidatableInfoResolver.g.cs`.
  The 11.0.1 generator emits the validation runtime into the app. The runtime parameter resolver (`RuntimeValidatableParameterInfo`)
  derives from the generated `ValidatableParameterInfo`.
  - `ValidatableParameterInfo.ValidateAsync` and `ValidatablePropertyInfo.ValidateAsync` both run the same three steps:
    1. `ValidateRequiredAttribute`, which returns early only if `[Required]` fails;
    2. `ValidateAttributesAsync`, where `[MaxLength]` fails but nothing returns;
    3. the item loop, which starts `validatableType.ValidateAsync(item, ...)` for every item through `AsyncValidationTracker` and
       awaits them with `tracker.CompleteAsync()`.
  - So collection attributes are evaluated first, but a failure does not stop item validation.
- A user endpoint filter (`AddEndpointFilter`) also runs *after* the validation filter: 2000 checks started before it returned 400.
- **Not tested:** rejecting before validation. Candidates are middleware, a custom `BindAsync` wrapper, a JSON converter with a
  length limit, or a request body size limit.

## C4. Bounded concurrency inside `UserService` (`SemaphoreSlim`, one 2000-item list; probe = `postgres`)

The per-check cost below is derived as time x bound / 2000. Sequential time = 2000 x that cost. Unbounded figures are from C1.

| delay | bound | time ms | per-check ms | /ping max ms | pool open peak | max active | probe ok/fail |
|---|---|---|---|---|---|---|---|
| 5 | unbounded (C1) | 691-822 | - | 4-10 | 20-32 | 21-32 | 10/0 |
| 5 | 16 per request | 878-892 | 7.0-7.1 | 6-12 | 17 | 16 | 12/0 |
| 5 | 8 per request | 1669-1699 | 6.7-6.8 | 8-16 | 9 | 8 | 21/0 |
| 5 | sequential (computed) | about 13,400-14,300 | | | 1 | 1 | |
| 20 | unbounded (C1) | 843-936 | - | 14-19 | 71-77 | 71-78 | 12/0 |
| 20 | 16 per request | 2983-3039 | 23.9-24.3 | 10-19 | 17 | 16 | 36/0 |
| 20 | 8 per request | 5989-6071 | 24.0-24.3 | 16-25 | 9 | 8 | 72/0 |
| 20 | sequential (computed) | about 47,900-48,600 | | | 1 | 1 | |
| 100 | unbounded (C1) | 2346-2372 | - | **1113-1543** | 100 | 1383-1640 | 3/24 refused |
| 100 | 16 per request | 14025-16022 | 112-128 | 12-20 | 17 | 16 | 170/0 |
| 100 | 8 per request | 28294-30245 | 113-121 | 9-24 | 9 | 8 | 331/0 |
| 100 | sequential (computed) | about 224,000-256,000 | | | 1 | 1 | |

Three 2000-item lists at once, 100 ms, bound 16:

| gate | time ms (each request) | max active | pool open peak | /ping max ms |
|---|---|---|---|---|
| per request (`CHECK_CONCURRENCY=16`) | 14176-15267 | 48 | 49 | 32-73 |
| process-wide (`CHECK_CONCURRENCY_SCOPE=global`) | 42360-43608 | 16 | 17 | 22-44 |

- A bound removes the pool queue: no Npgsql waiters, `/ping` max at most 73 ms, and every probe connected. The pool holds exactly
  bound + 1 connections, the extra one being `/ping`.
- **Cost:** wall time is about N x per-check / bound. At 100 ms a 2000-item list takes 14-16 s with bound 16, against 2.4 s
  unbounded (about 6x), and 28-30 s with bound 8. Both are still 8-16x faster than sequential (about 4 minutes). At 5 ms the cost is
  small: 0.88 s against 0.69-0.82 s.
- A per-request bound does not cap total concurrency. K concurrent lists use K x bound connections (3 x 16 = 48). A process-wide
  bound caps it at 16, but all requests then share it: each of three lists took about 43 s.
  - Not measured: the global bound with ordinary single-item traffic mixed in. Those users would queue behind the lists at the
    semaphore instead of at the pool.

## Conclusion

PROVEN, on this single-machine setup:
1. **Npgsql defaults:** `Maximum Pool Size` 100, `Timeout` 15 s, and the pool wait is bounded by `Timeout`.
   **Postgres 17 defaults:** `max_connections` 100, `superuser_reserved_connections` 3, `reserved_connections` 0.
   **Keyword:** Npgsql 11 rejects `Max Pool Size`.
2. **The pool saturation and the Postgres refusal are not special to large lists.** Sustained 100-way ordinary single-item traffic
   fills the default pool and gets a superuser psql-style client refused at 5, 20 and 100 ms. A one-shot burst of 100 does so at
   100 ms. At 5 and 20 ms a single 2000-item list
   fills it *less* (20-78 connections). The refusal comes from pool size = `max_connections` with a superuser app role.
3. **The large-list effect is real per-request amplification of concurrency, beyond ordinary load at the same throughput.** At 100 ms,
   one request creates about 1,300-1,500 pool waiters and delays an unrelated endpoint by 1.1-1.5 s. 100-way ordinary load creates at
   most 1 waiter and under 60 ms of delay. 2000 concurrent single-item requests reproduce the list numbers. The mechanism is ordinary
   pool queueing; one request supplies 2000-way concurrency.
4. **With a non-superuser role and a pool of 20, other database clients are no longer affected.** Other users of the same app still
   are, and worse: `/ping` waited 8-15 s. The pool wait timeout fires once the queue takes longer than `Timeout` to drain: one list
   at `Timeout=5`, or three lists at the default 15 s. The list requests then return 500, and with `Timeout=5` some unrelated
   `/ping` calls did too.
5. **With a non-superuser role and the default pool of 100,** a single 2000-item list at 100 ms makes Postgres refuse the app's own
   connections beyond 97 (measured: `appuser` peaked at 96 while a monitor held 1 slot). The list request fails with 500, and other
   non-superuser clients are sometimes refused (one list: 6 of 66 probes; three lists: 14 of 89).
6. **`[MaxLength(100)]` on the parameter or on a DTO property does not stop the fan-out.** Neither does a user endpoint filter.
   The 400 comes back only after all 2000 checks ran. The generated validation code only short-circuits on `[Required]`.
7. **A `SemaphoreSlim` bound in the service removes the pool queue and the `/ping` impact.** The cost is wall time of about
   N x per-check / bound: 14-16 s instead of 2.4 s at 100 ms with bound 16. A per-request bound multiplies with concurrent requests.

INCONCLUSIVE / not tested:
- **Network and topology:** a remote database with real network latency (`pg_sleep` stands in for it), several app instances
  sharing `max_connections`, and PgBouncer.
- **Latency figures:** `/ping` max values come from 7-16 samples per run on one machine. The order of magnitude is stable across
  repeats, but the exact values are not precise.
- **Queue order:** that Npgsql serves pool waiters FIFO is inferred, because `/ping` waits about queue/pool x delay. It was not read
  from source.
- **Ordinary load between 100 and 2000:** it was tested only at concurrency 100 (equal to the pool) and 2000. There are no
  points in between.
- **Rejecting a large list *before* validation:** middleware, custom binding, JSON limits, or a size check inside the validator.
- **Global bound under mixed traffic:** the effect of a process-wide bound on ordinary traffic running alongside the lists.
- **TIME_WAIT ratio:** why each C2b refusal run leaves about 5,600 client `TIME_WAIT` sockets for about 400 logged refusals.
