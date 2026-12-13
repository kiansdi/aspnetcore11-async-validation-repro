# ASP.NET Core 11 async validation: concurrent validators vs. scoped services

Minimal API validation in ASP.NET Core 11 (`Microsoft.Extensions.Validation`, `AddValidation()`) runs asynchronous
validators concurrently: `AsyncValidationAttribute`s on different properties, several on one property, and
collection items (including `IAsyncValidatableObject` on sibling items) are started together and awaited with
`Task.WhenAll`. This repository contains two small experiments about what that means for validators that use
the database.

| Folder | Question | Result |
|---|---|---|
| [`public-repro/`](public-repro/) | Does the docs' `UniqueEmailAttribute` sample work when its `IUserService` is an ordinary scoped EF Core service? | No: posting a list of two items returns HTTP 500, "A second operation was started on this context instance". One item works. `IDbContextFactory<T>` fixes it. |
| [`pool-test/`](pool-test/) (+ [`pool-test-loadgen/`](pool-test-loadgen/)) | With the `IDbContextFactory<T>` workaround, what does a large collection do to the connection pool? | One DB check per item starts at once, unbounded. Harmless with fast queries (0-10 ms); from ~50 ms per check one 2000-item list fills the pool and other requests wait or time out. `[MaxLength]` doesn't stop it; a semaphore in the service does, at a wall-time cost. See [`RESULTS.md`](pool-test/RESULTS.md), [`CONTROLS.md`](pool-test/CONTROLS.md) and the independent re-check in [`review/`](pool-test/review/). |

## Versions

.NET SDK 11.0.101, ASP.NET Core 11.0.1, EF Core 11, Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0, PostgreSQL 17 (Docker).
Measured on one Windows 11 machine with Postgres in Docker; the pool test uses `pg_sleep` to stand in for slower
queries or a distant database. Nothing is OS-specific, but absolute timings are machine-specific.

## Notes

- `UniqueEmailAttribute` and `RegistrationModel` are copied verbatim from the ASP.NET Core docs
  ([dotnet/AspNetCore.Docs](https://github.com/dotnet/AspNetCore.Docs/blob/794256e640105223e1c3bf2667117b825627763a/aspnetcore/fundamentals/validation.md#asynchronous-validation-support)).
- The experiments were built and run with AI assistance (Claude Code) and checked by an independent re-run.
