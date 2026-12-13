# Pool test: docs sample with the IDbContextFactory workaround, large collections

> Follow-up controls (2026-12-13) re-test this reading: see [CONTROLS.md](CONTROLS.md). In short, pool saturation and the
> Postgres refusal also happen under ordinary 100-way load; the list-specific effect is queue depth (one request = N-way concurrency).

Date: 2026-12-13. Same stack as public-repro (ASP.NET Core 11.0.1, Npgsql EF 11.0.0, postgres:17 defaults:
max_connections=100; Npgsql defaults: Max Pool Size=100, pool wait Timeout=15s). App and Postgres on one machine.
`QUERY_DELAY_MS` adds `pg_sleep` to each check to stand in for network round trip / slower queries.
`maxInFlight` = validator calls started but not finished (includes calls waiting for a pool connection).

## Single request, one list body
| delay | items | status | time | maxInFlight | PG connections opened |
|---|---|---|---|---|---|
| 0 ms | 10 / 100 / 500 / 2000 | 200 | 0.11 / 0.05 / 0.21 / 0.84 s | 5 / 3 / 4 / 4 | 5 |
| 5 ms | 10 / 100 / 500 / 2000 | 200 | 0.11 / 0.08 / 0.24 / 0.90 s | 8 / 33 / 19 / 18 | 32 |
| 20 ms | 10 / 100 / 500 / 2000 | 200 | 0.13 / 0.16 / 0.25 / 0.86 s | 10 / 64 / 55 / 63 | 64 |
| 100 ms | 2000 (69 KB body) | 200 | 2.5 s | 1618 | all 100 -> Postgres refused a separate psql client: "FATAL: sorry, too many clients already" |

Unrelated `/ping` (one small query) during the request: ~2 ms at 0-20 ms delay; at 100 ms delay 0.73 s and 1.33 s.

## Three 2000-item requests at once
| delay | big requests | /ping during | maxInFlight | Postgres |
|---|---|---|---|---|
| 20 ms | 200 x3, ~1.7 s | 0.13 / 0.20 / 0.33 / 0.62 s | 2824 | "too many clients already" for psql |
| 100 ms | 200 x3, ~6.9 s | 1.78 / 4.68 s | 5540 | "too many clients already" for psql |

No application errors in any run (requests queue in Npgsql's pool; its 15 s wait timeout was not reached).

## Reading
- The workaround removes the crash, but fan-out is unbounded: one request starts a DB check per item at once,
  limited only by how fast the loop starts them. Once checks take more than a few ms, a single list request
  takes every connection in the app's pool, other requests queue behind it, and with default settings the
  database itself refuses new clients from anything else.
- Same amplification (N queries per request) exists if validation were sequential, but sequential holds one
  connection at a time. The concern is unbounded concurrency, not the query count.
- Not tested: remote DB, pool sizes below max_connections, several app instances, the 15 s pool timeout being hit.
