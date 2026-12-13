# Repro: the async-validation docs sample returns HTTP 500 with a scoped EF Core service

The [Asynchronous validation support](https://github.com/dotnet/AspNetCore.Docs/blob/794256e640105223e1c3bf2667117b825627763a/aspnetcore/fundamentals/validation.md#asynchronous-validation-support) docs show `UniqueEmailAttribute`, which resolves a "hypothetical `IUserService`". This repro uses that attribute and `RegistrationModel` verbatim. The only addition is the obvious implementation of `IUserService`: a scoped service that uses the app's scoped `DbContext`.

```csharp
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString)); // normal scoped DbContext
builder.Services.AddScoped<IUserService, UserService>();                         // normal scoped service
builder.Services.AddValidation();

public sealed class UserService(AppDbContext db) : IUserService
{
    public Task<bool> IsEmailExistsAsync(string email, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(u => u.Email == email, cancellationToken);
}

app.MapPost("/register", (List<RegistrationModel> users) => Results.Ok(new { registered = users.Count }));
```

When the body holds two items, the framework runs both `[UniqueEmail]` validators concurrently. Both use the same request-scoped `DbContext`, so EF Core throws and the request fails with HTTP 500 before the handler runs.

## Versions

- .NET SDK 11.0.101, runtime and ASP.NET Core 11.0.1 (`Microsoft.Extensions.Validation` from the shared framework)
- Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0, which resolves Microsoft.EntityFrameworkCore 11.0.0 and Npgsql 11.0.0
- PostgreSQL 17 (Docker image `postgres:17`)
- Tested on Windows 11. Nothing in the repro is OS-specific.

Docs sample source: `dotnet/AspNetCore.Docs` at `794256e640105223e1c3bf2667117b825627763a`. `validation.md` was last changed in `7e6be970565b61d251d839555bec7cf0a1a20a53`.

## Run

```bash
docker run --rm -d --name asyncval-repro-pg -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:17

dotnet run
```

The app creates the `asyncval_repro` database and a `Users` table on startup, then listens on `http://localhost:5080`. To use another Postgres, set `ConnectionStrings__Default`, for example `Host=localhost;Port=5432;Database=asyncval_repro;Username=postgres;Password=postgres`.

```bash
curl -i -X POST http://localhost:5080/register -H "Content-Type: application/json" -d '[{"email":"a@example.com"},{"email":"b@example.com"}]'
```

Send it two or three times. The first request after startup is a race and sometimes succeeds (see below). Every later request failed in local runs.

## Expected

Both emails are valid and not registered, so validation passes and the handler runs:

```
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8

{"registered":2}
```

## Actual

```
HTTP/1.1 500 Internal Server Error
Content-Length: 0
Server: Kestrel
```

The console log shows (stack abridged; generated-code file paths removed):

```
fail: Microsoft.AspNetCore.Server.Kestrel[13]
      Connection id "0HNQOMFH3H9EH", Request id "0HNQOMFH3H9EH:00000001": An unhandled exception was thrown by the application.
      System.InvalidOperationException: A second operation was started on this context instance before a previous operation completed. This is usually caused by different threads concurrently using the same instance of DbContext. For more information on how to avoid threading issues with DbContext, see https://go.microsoft.com/fwlink/?linkid=2097913.
         at Microsoft.EntityFrameworkCore.Infrastructure.Internal.ConcurrencyDetector.EnterCriticalSection()
         at Microsoft.EntityFrameworkCore.Query.Internal.SingleQueryingEnumerable`1.AsyncEnumerator.MoveNextAsync()
         at Microsoft.EntityFrameworkCore.Query.ShapedQueryCompilingExpressionVisitor.SingleAsync[TSource](IAsyncEnumerable`1 asyncEnumerable, CancellationToken cancellationToken)
         at UniqueEmailAttribute.IsValidAsync(Object value, ValidationContext validationContext, CancellationToken cancellationToken) in Program.cs
         at System.ComponentModel.DataAnnotations.AsyncValidationAttribute.GetValidationResultAsync(Object value, ValidationContext validationContext, CancellationToken cancellationToken)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatableInfo.GetValidationResultTaskCoreAsync(...)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatableInfo.AsyncValidationTracker.AwaitAndMergeAsync(List`1 pendingTasks, List`1 clonedContexts, ValidateContext originalContext)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatableInfo.ValidateAsynchronousOnlyAsync(...)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatableInfo.ValidateAttributesAsync(...)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatablePropertyInfo.ValidateAsync(...)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatableTypeInfo.ValidateAsync(...)
         at Microsoft.Extensions.Validation.Generated.<ValidatableInfoResolver_g>...__ValidatableParameterInfo.ValidateAsync(...)
         at Microsoft.AspNetCore.Http.Validation.ValidationEndpointFilterFactory.<>c__DisplayClass1_0.<Create>b__0(EndpointFilterInvocationContext context)
         ...
```

Observed locally against Postgres on the same machine, with no `pg_sleep` or other delay:

- **Every request after the first:** 500 with the EF Core message above, in 22 of 22 (two runs of the app).
- **The first request after startup:** in 7 cold starts it returned 500 five times and 200 twice. Of those five 500s, three escaped at the Npgsql level instead of EF: `Npgsql.NpgsqlOperationInProgressException (0x80004005): A command is already in progress: SELECT EXISTS (SELECT 1 FROM "Users" AS u WHERE u."Email" = @email)`. Both 200s ran the two queries one after the other (10 ms, then 1 ms); the first query was slow on a cold process.

The overlap is a timing race. In an instrumented version of this app, the second call started about 0.6 ms after the first, well inside a normal database round trip. That version returned 500 in 200 of 200 warm requests.

## Controls

- One item: `-d '[{"email":"a@example.com"}]'` returns `200 {"registered":1}`.
- One item with a registered email: `-d '[{"email":"taken@example.com"}]'` returns 400 with `"users[0].Email":["Email is already registered."]`.

The instrumented version also returned 500 in 10 of 10 requests, with the same exception, in three other shapes: a wrapper DTO holding the list, two properties of one object that each carry an async attribute, and the docs' `IAsyncValidatableObject` example (`ValidateUser`) on two list items.

## Workaround

Give each validator call its own context, for example with `IDbContextFactory<AppDbContext>`. Replace the `AddDbContext` line with `AddDbContextFactory`, which also keeps a scoped `AppDbContext` for the rest of the app:

```csharp
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(connectionString));

public sealed class UserService(IDbContextFactory<AppDbContext> factory) : IUserService
{
    public async Task<bool> IsEmailExistsAsync(string email, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Users.AnyAsync(u => u.Email == email, cancellationToken);
    }
}
```

With that change the same request returned `200 {"registered":2}` in 10 of 10 requests. A body with one registered email returned the expected 400.
