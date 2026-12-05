using System.Globalization;
using System.Text.Json;
using StockScreener.Models;
using StockScreener.Services;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

string repoRoot = FindRepoRoot();
string connStr = Environment.GetEnvironmentVariable("PG_CONN")
    ?? builder.Configuration.GetConnectionString("Postgres")
    ?? $"Host=127.0.0.1;Port=5432;Database=ashare_screener;Username={Environment.UserName};Pooling=true;Maximum Pool Size=32";

builder.Services.AddSingleton(new DatabaseService(connStr));
builder.Services.AddSingleton<MarketFetchClient>();
builder.Services.AddSingleton<AdjFactorCalculator>();
builder.Services.AddSingleton<SyncCoordinator>();
builder.Services.AddSingleton<ScreenerService>();

var app = builder.Build();

// Ensure PostgreSQL schema exists idempotently
string initSqlPath = Path.Combine(repoRoot, "StockScreener", "Sql", "001_init.sql");
if (File.Exists(initSqlPath))
{
    var db = app.Services.GetRequiredService<DatabaseService>();
    await db.EnsureSchemaAsync(initSqlPath);
}

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    }
});

var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);

// Serve local echarts.min.js from existing outputs/assets without external CDN
app.MapGet("/assets/{file}", (string file) =>
{
    if (file.Contains("..") || file.Contains('/') || file.Contains('\\'))
        return Results.BadRequest();
    string path = Path.Combine(repoRoot, "outputs", "assets", file);
    if (!File.Exists(path)) return Results.NotFound();
    string contentType = file.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? "application/javascript" : "application/octet-stream";
    return Results.File(path, contentType);
});

// Serve existing Macro Regime Dashboard read-only
app.MapGet("/macro-dashboard", () =>
{
    string dashPath = Path.Combine(repoRoot, "outputs", "dashboard.html");
    return File.Exists(dashPath) ? Results.File(dashPath, "text/html; charset=utf-8") : Results.NotFound("未找到 outputs/dashboard.html");
});

app.MapGet("/api/overview", async (DatabaseService db, CancellationToken ct) =>
    Results.Ok(await db.GetOverviewStatsAsync(ct)));

app.MapGet("/api/macro-regime", () =>
    Results.Ok(ScreenerService.ReadMacroRegimeBadge(repoRoot)));

app.MapGet("/api/sync/status", (SyncCoordinator sync) =>
    Results.Ok(sync.GetSnapshot()));

app.MapPost("/api/sync/start", (SyncStartRequest req, SyncCoordinator sync) =>
{
    var (started, msg, jobId) = sync.TryStart(req);
    return started
        ? Results.Ok(new { ok = true, message = msg, jobId })
        : Results.Conflict(new { ok = false, message = msg, jobId });
});

app.MapPost("/api/sync/cancel", (SyncCoordinator sync) =>
{
    var (ok, msg) = sync.CancelCurrent();
    return Results.Ok(new { ok, message = msg });
});

// Server-Sent Events (SSE) for real-time sync progress & live logs
app.MapGet("/api/sync/stream", async (HttpContext ctx, SyncCoordinator sync, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    var (subId, reader) = sync.Subscribe();
    try
    {
        while (!ct.IsCancellationRequested)
        {
            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pingCts.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (await reader.WaitToReadAsync(pingCts.Token))
                {
                    while (reader.TryRead(out var ev))
                    {
                        string json = JsonSerializer.Serialize(ev, jsonOpts);
                        await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(": ping\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
    }
    finally
    {
        sync.Unsubscribe(subId);
    }
});

app.MapPost("/api/screener/query", async (ScreenerQuery query, ScreenerService screener, CancellationToken ct) =>
    Results.Ok(await screener.ScreenAsync(query, ct)));

app.MapGet("/api/stocks/{secucode}", async (string secucode, ScreenerService screener, CancellationToken ct) =>
{
    var detail = await screener.GetStockDetailAsync(secucode, ct);
    return detail is null ? Results.NotFound(new { message = $"未找到股票 {secucode}" }) : Results.Ok(detail);
});

Console.WriteLine($"[小笨熊选股系统 v1.0] 数据库已连接，服务启动于 {string.Join(", ", app.Urls.Count > 0 ? app.Urls : ["http://127.0.0.1:5088"])}");
app.Run();

static string FindRepoRoot()
{
    foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "StockScreener")))
                return dir.FullName;
        }
    }
    return Directory.GetCurrentDirectory();
}
