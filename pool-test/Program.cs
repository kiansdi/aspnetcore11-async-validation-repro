// Pool test: the same docs sample, but with the documented workaround applied
// (IUserService uses IDbContextFactory, one short-lived context per validator call).
// Question: does a large collection open one DB connection per item at once and exhaust the pool?
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? "Host=localhost;Port=5432;Database=asyncval_repro;Username=postgres;Password=postgres";

builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(connectionString)); // workaround: factory (also registers scoped AppDbContext)
builder.Services.AddScoped<IUserService, UserService>();                         // normal scoped service
builder.Services.AddValidation();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
}

app.MapPost("/register", (List<RegistrationModel> users) => Results.Ok(new { registered = users.Count }));

// CONTROLS.md C3: the same list with a length cap, once on the endpoint parameter, once on a wrapper DTO property.
// Separate routes so /register keeps its original shape.
app.MapPost("/register-capped", ([MaxLength(100)] List<RegistrationModel> users) => Results.Ok(new { registered = users.Count }));
app.MapPost("/register-wrapped", (RegistrationBatch batch) => Results.Ok(new { registered = batch.Users.Count }));
// C3 follow-up: the cap as a user endpoint filter instead of an attribute. Does it run before the validation filter?
app.MapPost("/register-filtered", (List<RegistrationModel> users) => Results.Ok(new { registered = users.Count }))
    .AddEndpointFilter(async (ctx, next) =>
        ctx.GetArgument<List<RegistrationModel>>(0) is { Count: > 100 }
            ? Results.ValidationProblem(new Dictionary<string, string[]> { ["users"] = ["At most 100 items."] })
            : await next(ctx));

// maxInFlight keeps its original meaning (validator calls started and not finished, including those waiting).
// Added for CONTROLS.md: totalStarted (calls started), maxActive (calls past the optional CHECK_CONCURRENCY gate),
// checkErrors (exceptions thrown by checks), npgsql (peaks of Npgsql's own pool metrics, sampled in-process every 10 ms).
app.MapGet("/stats", () =>
{
    var r = new
    {
        maxInFlight = UserService.MaxInFlight,
        totalStarted = UserService.TotalStarted,
        maxActive = UserService.MaxActive,
        checkLimit = UserService.Limit,
        checkLimitScope = UserService.GlobalScope ? "global" : "request",
        checkErrors = UserService.Errors.ToDictionary(e => e.Key, e => e.Value),
        npgsql = PoolMetrics.Snapshot(),
    };
    UserService.MaxInFlight = 0; UserService.TotalStarted = 0; UserService.MaxActive = 0; UserService.Errors.Clear();
    PoolMetrics.Reset();
    return r;
});

// An unrelated endpoint that needs one DB connection, to see whether other traffic is affected.
app.MapGet("/ping", async (AppDbContext db, CancellationToken ct) => Results.Ok(new { users = await db.Users.CountAsync(ct) }));

PoolMetrics.Start();
app.Run("http://localhost:5080");

// ---------------------------------------------------------------------------------------------
// The part the docs leave hypothetical: IUserService, implemented with the request-scoped DbContext.
// ---------------------------------------------------------------------------------------------

public interface IUserService
{
    Task<bool> IsEmailExistsAsync(string email, CancellationToken cancellationToken);
}

public sealed class UserService(IDbContextFactory<AppDbContext> factory) : IUserService
{
    // QUERY_DELAY_MS simulates a database that is a network hop away (or a slower query):
    // the connection is held for that long, like a real round trip would hold it.
    static readonly double DelaySeconds = double.Parse(Environment.GetEnvironmentVariable("QUERY_DELAY_MS") ?? "0") / 1000.0;

    // CONTROLS.md C4: CHECK_CONCURRENCY=N bounds concurrent checks (unset or 0 = unbounded, the original behaviour).
    // CHECK_CONCURRENCY_SCOPE=request (default): one gate per UserService instance, i.e. per HTTP request (the service is scoped).
    // CHECK_CONCURRENCY_SCOPE=global: one gate for the whole process.
    public static readonly int Limit = int.Parse(Environment.GetEnvironmentVariable("CHECK_CONCURRENCY") ?? "0");
    public static readonly bool GlobalScope = Environment.GetEnvironmentVariable("CHECK_CONCURRENCY_SCOPE") == "global";
    static readonly SemaphoreSlim? GlobalGate = Limit > 0 && GlobalScope ? new SemaphoreSlim(Limit, Limit) : null;
    readonly SemaphoreSlim? _gate = Limit > 0 ? (GlobalGate ?? new SemaphoreSlim(Limit, Limit)) : null;

    public static int InFlight, MaxInFlight, TotalStarted, Active, MaxActive;
    public static readonly ConcurrentDictionary<string, int> Errors = new();

    static void Peak(ref int max, int now)
    {
        int seen;
        while (now > (seen = Volatile.Read(ref max)) && Interlocked.CompareExchange(ref max, now, seen) != seen) { }
    }

    public async Task<bool> IsEmailExistsAsync(string email, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref TotalStarted);
        Peak(ref MaxInFlight, Interlocked.Increment(ref InFlight));
        try
        {
            if (_gate is not null) await _gate.WaitAsync(cancellationToken);
            Peak(ref MaxActive, Interlocked.Increment(ref Active));
            try
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                if (DelaySeconds <= 0)
                    return await db.Users.AnyAsync(u => u.Email == email, cancellationToken);
                return await db.Database
                    .SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Email\" = {email}) AS \"Value\" FROM pg_sleep({DelaySeconds})")
                    .SingleAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                var msg = ex.Message.Length > 160 ? ex.Message[..160] : ex.Message;
                Errors.AddOrUpdate($"{ex.GetType().Name}: {msg}", 1, (_, n) => n + 1);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref Active);
                _gate?.Release();
            }
        }
        finally { Interlocked.Decrement(ref InFlight); }
    }
}

// Peaks of Npgsql's built-in pool metrics (meter "Npgsql"), read in-process so that measuring
// does not take a Postgres connection slot. Observable instruments are polled every 10 ms.
public static class PoolMetrics
{
    static readonly object Gate = new();
    static readonly Dictionary<string, long> Cycle = new(), Peaks = new();
    static readonly ConcurrentDictionary<string, long> Counters = new(), CounterPeaks = new();
    static long _peakOpen;
    static MeterListener? _listener;

    public static void Start()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (inst, l) => { if (inst.Meter.Name == "Npgsql") l.EnableMeasurementEvents(inst); },
        };
        _listener.SetMeasurementEventCallback<int>((i, v, t, _) => On(i, v, t));
        _listener.SetMeasurementEventCallback<long>((i, v, t, _) => On(i, v, t));
        _listener.SetMeasurementEventCallback<double>((i, v, t, _) => { if (i.Name.EndsWith("timeouts")) On(i, (long)v, t); });
        _listener.Start();
        var thread = new Thread(() =>
        {
            while (true)
            {
                lock (Gate)
                {
                    Cycle.Clear();
                    _listener.RecordObservableInstruments();
                    foreach (var (k, v) in Cycle) Peaks[k] = Math.Max(Peaks.GetValueOrDefault(k), v);
                    _peakOpen = Math.Max(_peakOpen,
                        Cycle.GetValueOrDefault("db.client.connection.count[idle]") + Cycle.GetValueOrDefault("db.client.connection.count[used]"));
                }
                Thread.Sleep(10);
            }
        }) { IsBackground = true, Name = "pool-metrics" };
        thread.Start();
    }

    static void On(Instrument inst, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var state = "";
        foreach (var t in tags) if (t.Key == "db.client.connection.state") state = $"[{t.Value}]";
        var key = inst.Name + state;
        if (inst.GetType().Name.StartsWith("Observable"))
            Cycle[key] = Cycle.GetValueOrDefault(key) + value; // called under Gate from RecordObservableInstruments; summed over pools
        else
        {
            // Counters (e.g. timeouts) and UpDownCounters (e.g. pending_requests, executing): keep the running sum and its peak.
            var now = Counters.AddOrUpdate(key, value, (_, n) => n + value);
            CounterPeaks.AddOrUpdate(key, now, (_, m) => Math.Max(m, now));
        }
    }

    public static object Snapshot()
    {
        lock (Gate)
            return new
            {
                peakOpen = _peakOpen,
                peaks = new Dictionary<string, long>(Peaks),
                counters = Counters.ToDictionary(c => c.Key, c => c.Value),
                counterPeaks = CounterPeaks.ToDictionary(c => c.Key, c => c.Value),
            };
    }

    public static void Reset()
    {
        lock (Gate) { Peaks.Clear(); _peakOpen = 0; }
        CounterPeaks.Clear(); // running sums in Counters are kept: UpDownCounters only make sense as a running total
    }
}

public sealed class User
{
    public int Id { get; set; }
    public string Email { get; set; } = string.Empty;
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<User>().HasData(new User { Id = 1, Email = "taken@example.com" });
}

// ---------------------------------------------------------------------------------------------
// VERBATIM from https://github.com/dotnet/AspNetCore.Docs/blob/794256e640105223e1c3bf2667117b825627763a/aspnetcore/fundamentals/validation.md
// ("Asynchronous validation support", first C# example). Its two using directives are at the top of this file.
// ---------------------------------------------------------------------------------------------

public sealed class UniqueEmailAttribute : AsyncValidationAttribute
{
    public UniqueEmailAttribute()
    {
        ErrorMessage = "Email is already registered.";
    }

    protected override async Task<ValidationResult?> IsValidAsync(
        object? value,
        ValidationContext validationContext,
        CancellationToken cancellationToken)
    {
        if (value is not string email || string.IsNullOrWhiteSpace(email))
        {
            return ValidationResult.Success;
        }

        var userService =
            validationContext.GetRequiredService<IUserService>();

        return await userService.IsEmailExistsAsync(
            email, cancellationToken)
                ? new ValidationResult(
                    FormatErrorMessage(validationContext.DisplayName),
                    [validationContext.MemberName!])
                : ValidationResult.Success;
    }

    protected override ValidationResult? IsValid(
        object? value, ValidationContext validationContext)
    {
        throw new InvalidOperationException(
            "Synchronous validation isn't supported.");
    }
}

public class RegistrationModel
{
    [Required, EmailAddress, UniqueEmail]
    public string Email { get; set; } = string.Empty;
}

// CONTROLS.md C3: wrapper DTO with the length cap on the collection property.
public class RegistrationBatch
{
    [MaxLength(100)]
    public List<RegistrationModel> Users { get; set; } = [];
}
