// Load generator for pool-test/CONTROLS.md. Usage:
//   LoadGen defaults
//   LoadGen run label=X kind=big body=../pool-test/body-2000.json parallel=1 [path=/register]
//   LoadGen run label=X kind=single total=2000 conc=100
//   optional: probe=<connstr> (fresh non-pooled connect + SELECT 1 every probeEveryMs, as another client)
//             pgmon=<connstr> (one long-lived connection polling pg_stat_activity every 25 ms; takes one slot!)
//             out=<file.jsonl> (append one JSON line per run)
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Npgsql;

if (args.Length > 0 && args[0] == "defaults")
{
    var b = new NpgsqlConnectionStringBuilder();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        npgsqlAssembly = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
        npgsqlInformational = typeof(NpgsqlConnection).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion,
        b.MaxPoolSize, b.MinPoolSize, TimeoutSeconds = b.Timeout, b.CommandTimeout, b.ConnectionIdleLifetime, b.Pooling,
    }));
    // Which spellings of the pool-size keyword does this Npgsql accept?
    foreach (var kw in new[] { "Maximum Pool Size", "Max Pool Size", "MaxPoolSize", "Max_Pool_Size" })
    {
        try { var t = new NpgsqlConnectionStringBuilder($"{kw}=20"); Console.WriteLine($"'{kw}=20' accepted -> MaxPoolSize={t.MaxPoolSize}"); }
        catch (Exception ex) { Console.WriteLine($"'{kw}=20' rejected: {ex.GetType().Name}: {ex.Message}"); }
    }
    return 0;
}

var o = args.Skip(1).Select(a => a.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
string Opt(string k, string d) => o.TryGetValue(k, out var v) ? v : d;
var baseUrl = Opt("base", "http://localhost:5080");
var kind = Opt("kind", "big");
var label = Opt("label", kind);
var path = "/" + Opt("path", "register").TrimStart('/'); // pass without leading slash: Git Bash rewrites "/x" args into Windows paths
var pingGap = int.Parse(Opt("pingGapMs", "20"));

using var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(120) };
using var pingHttp = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(120) };

await pingHttp.GetStringAsync("/stats"); // reset counters

// Baseline /ping before the load.
var baseline = new List<double>();
for (var i = 0; i < 10; i++) { var sw = Stopwatch.StartNew(); (await pingHttp.GetAsync("/ping")).Dispose(); baseline.Add(sw.Elapsed.TotalMilliseconds); }

using var stop = new CancellationTokenSource();

// Optional server-side monitor (one long-lived connection).
var pgPeak = new ConcurrentDictionary<string, long>();
Task monTask = Task.CompletedTask;
if (o.TryGetValue("pgmon", out var pgmon))
{
    var mon = new NpgsqlConnection(pgmon + ";Pooling=false");
    await mon.OpenAsync();
    monTask = Task.Run(async () =>
    {
        await using var _ = mon;
        while (!stop.IsCancellationRequested)
        {
            await using (var cmd = new NpgsqlCommand("select coalesce(usename,'?'), count(*) from pg_stat_activity where backend_type='client backend' and pid <> pg_backend_pid() group by 1", mon))
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                long total = 0;
                while (await r.ReadAsync()) { var n = r.GetInt64(1); total += n; pgPeak.AddOrUpdate(r.GetString(0), n, (_, m) => Math.Max(m, n)); }
                pgPeak.AddOrUpdate("ALL(excl. monitor)", total, (_, m) => Math.Max(m, total));
            }
            await Task.Delay(25);
        }
    });
}

// Optional probe: can another client open a fresh connection during the load?
int probeOk = 0, probeFail = 0; string? probeErr = null; var probeLat = new ConcurrentBag<double>();
Task probeTask = Task.CompletedTask;
if (o.TryGetValue("probe", out var probe))
{
    var every = int.Parse(Opt("probeEveryMs", "250"));
    probeTask = Task.Run(async () =>
    {
        while (!stop.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await using var c = new NpgsqlConnection(probe + ";Pooling=false;Timeout=5");
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand("select 1", c);
                await cmd.ExecuteScalarAsync();
                Interlocked.Increment(ref probeOk); probeLat.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) { Interlocked.Increment(ref probeFail); probeErr ??= ex.Message; }
            await Task.Delay(every);
        }
    });
}

// /ping loop for the whole load window: sequential, pingGap ms apart.
var pings = new ConcurrentBag<(double ms, int code, double atMs)>();
var loadClock = Stopwatch.StartNew();
var pingTask = Task.Run(async () =>
{
    while (!stop.IsCancellationRequested)
    {
        var at = loadClock.Elapsed.TotalMilliseconds; var sw = Stopwatch.StartNew(); int code;
        try { using var r = await pingHttp.GetAsync("/ping"); code = (int)r.StatusCode; } catch { code = -1; }
        pings.Add((sw.Elapsed.TotalMilliseconds, code, at));
        await Task.Delay(pingGap);
    }
});

var results = new ConcurrentBag<(int code, double ms)>();
string? firstNon200Body = null;
async Task Send(HttpContent content)
{
    var sw = Stopwatch.StartNew(); int code;
    try
    {
        using var r = await http.PostAsync(path, content);
        code = (int)r.StatusCode;
        if (code != 200 && firstNon200Body is null) { var t = await r.Content.ReadAsStringAsync(); firstNon200Body = t.Length > 300 ? t[..300] : t; }
    }
    catch (Exception ex) { code = -1; firstNon200Body ??= ex.GetType().Name + ": " + ex.Message; }
    results.Add((code, sw.Elapsed.TotalMilliseconds));
}

await Task.Delay(100); // let the ping loop and monitors start
loadClock.Restart();
if (kind == "big")
{
    var body = await File.ReadAllBytesAsync(Opt("body", "../pool-test/body-2000.json"));
    var k = int.Parse(Opt("parallel", "1"));
    await Task.WhenAll(Enumerable.Range(0, k).Select(_ => Send(new ByteArrayContent(body) { Headers = { ContentType = new("application/json") } })));
}
else
{
    var total = int.Parse(Opt("total", "2000")); var conc = int.Parse(Opt("conc", "100"));
    var tag = Guid.NewGuid().ToString("N")[..6]; var next = -1;
    await Task.WhenAll(Enumerable.Range(0, conc).Select(_ => Task.Run(async () =>
    {
        int i;
        while ((i = Interlocked.Increment(ref next)) < total)
            await Send(new StringContent($"[{{\"email\": \"s{tag}-{i}@example.com\"}}]", Encoding.UTF8, "application/json"));
    })));
}
var loadMs = loadClock.Elapsed.TotalMilliseconds;
stop.Cancel();
await Task.WhenAll(pingTask, probeTask, monTask);
var stats = await pingHttp.GetStringAsync("/stats");

static double Pct(IEnumerable<double> xs, double p) { var a = xs.OrderBy(x => x).ToArray(); return a.Length == 0 ? double.NaN : a[Math.Min(a.Length - 1, (int)Math.Ceiling(p * a.Length) - 1)]; }
var pingsDuring = pings.Where(p => p.atMs < loadMs).ToList();
var summary = new
{
    label, kind, path, loadMs = Math.Round(loadMs),
    status = results.GroupBy(r => r.code).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
    reqP50 = Math.Round(Pct(results.Select(r => r.ms), .5)), reqMax = Math.Round(results.Max(r => r.ms)),
    pingBaselineP50 = Math.Round(Pct(baseline, .5), 1),
    pingN = pingsDuring.Count, pingP50 = Math.Round(Pct(pingsDuring.Select(p => p.ms), .5), 1),
    pingP95 = Math.Round(Pct(pingsDuring.Select(p => p.ms), .95), 1), pingMax = Math.Round(pingsDuring.Select(p => p.ms).DefaultIfEmpty(double.NaN).Max(), 1),
    pingNon200 = pingsDuring.Where(p => p.code != 200).GroupBy(p => p.code).ToDictionary(g => g.Key.ToString(), g => g.Count()),
    probe = probe is null ? null : new { ok = probeOk, fail = probeFail, firstError = probeErr, p50 = Math.Round(Pct(probeLat, .5), 1) },
    pgPeak = pgmon is null ? null : pgPeak.ToDictionary(),
    firstNon200Body,
    app = JsonDocument.Parse(stats).RootElement,
};
var line = JsonSerializer.Serialize(summary);
Console.WriteLine(line);
if (o.TryGetValue("out", out var outFile)) await File.AppendAllTextAsync(outFile, line + Environment.NewLine);
return 0;
