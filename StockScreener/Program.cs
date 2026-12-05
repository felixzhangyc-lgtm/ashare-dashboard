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
builder.Services.AddSingleton(sp => new MacroDataService(sp.GetRequiredService<DatabaseService>(), repoRoot));
builder.Services.AddSingleton<MarketFetchClient>();
builder.Services.AddSingleton<AdjFactorCalculator>();
builder.Services.AddSingleton<ScreenerService>();
builder.Services.AddSingleton<WatchlistService>();
builder.Services.AddSingleton<MacNotifier>();
builder.Services.AddSingleton<SyncCoordinator>();
builder.Services.AddSingleton<ScheduledSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ScheduledSyncService>());

var app = builder.Build();

// Ensure PostgreSQL schema exists idempotently (001 stock + 002 macro & scheduler + 003 watchlist)
{
    var db = app.Services.GetRequiredService<DatabaseService>();
    foreach (string sqlFile in new[] { "001_init.sql", "002_macro_tables.sql", "003_watchlist.sql" })
    {
        string sqlPath = Path.Combine(repoRoot, "StockScreener", "Sql", sqlFile);
        if (File.Exists(sqlPath))
            await db.EnsureSchemaAsync(sqlPath);
    }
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

app.MapGet("/api/macro-overview", async (MacroDataService macro, CancellationToken ct) =>
    Results.Ok(await macro.GetMacroOverviewAsync(ct)));

app.MapGet("/api/macro/dashboard-data", async (MacroDataService macro, CancellationToken ct) =>
    Results.Ok(await macro.GetDashboardDataAsync(ct)));

app.MapGet("/api/macro-regime", async (MacroDataService macro, CancellationToken ct) =>
    Results.Ok(await macro.GetMacroRegimeBadgeFromDbAsync(ct)));

app.MapGet("/api/watchlist", async (WatchlistService wl, CancellationToken ct) =>
    Results.Ok(await wl.GetAllAsync(ct)));

app.MapPost("/api/watchlist", async (WatchlistCreateRequest req, WatchlistService wl, CancellationToken ct) =>
{
    try
    {
        long id = await wl.CreateAsync(req, ct);
        return Results.Ok(new { ok = true, id });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { ok = false, message = ex.Message });
    }
});

app.MapPut("/api/watchlist/{id:long}", async (long id, WatchlistUpdateRequest req, WatchlistService wl, CancellationToken ct) =>
{
    bool ok = await wl.UpdateAsync(id, req, ct);
    return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { ok = false, message = "记录不存在" });
});

app.MapDelete("/api/watchlist/{id:long}", async (long id, WatchlistService wl, CancellationToken ct) =>
{
    bool ok = await wl.DeleteAsync(id, ct);
    return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { ok = false, message = "记录不存在" });
});

app.MapPost("/api/notify/test", async (MacNotifier notifier, ScreenerService screener, WatchlistService wl, MacroDataService macro, CancellationToken ct) =>
{
    var (sent, summary) = await notifier.NotifyPostSyncAsync(screener, wl, macro, ct);
    if (!sent)
    {
        var (ok, msg) = await notifier.SendAsync("🐻 小笨熊选股系统", "桌面通知通道测试成功", "后台 15:10 / 17:30 同步后，出现 C2/C3 新信号或持仓预警将自动弹窗提醒。", ct);
        return Results.Ok(new { ok, message = ok ? "测试通知已弹出（当前无紧急预警）" : msg });
    }
    return Results.Ok(new { ok = true, message = summary });
});

app.MapGet("/api/scheduler/status", async (ScheduledSyncService sched, CancellationToken ct) =>
    Results.Ok(await sched.GetStatusAsync(ct)));

app.MapPost("/api/scheduler/toggle", async (SchedulerToggleRequest req, ScheduledSyncService sched, CancellationToken ct) =>
{
    await sched.SetEnabledAsync(req.Enabled, ct);
    return Results.Ok(await sched.GetStatusAsync(ct));
});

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

app.MapGet("/api/sop/report", async (
    int? lookbackDays,
    DatabaseService db,
    MacroDataService macro,
    MarketFetchClient client,
    ScreenerService screener,
    CancellationToken ct) =>
{
    int winDays = Math.Clamp(lookbackDays ?? 3, 1, 7);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var targetDate = await client.GetLatestClosedTradeDateAsync(ct);
    var macroOv = await macro.GetMacroOverviewAsync(ct);
    var stockOv = await db.GetOverviewStatsAsync(ct);

    var regDate = macroOv.Tables.FirstOrDefault(t => t.TableName == "macro_regime_score")?.LatestDate;
    var turnDate = macroOv.Tables.FirstOrDefault(t => t.TableName == "macro_ashare_turnover")?.LatestDate;
    DateOnly? macroLatest = (regDate, turnDate) switch
    {
        (DateOnly r, DateOnly t) => r < t ? r : t,
        (DateOnly r, null) => r,
        (null, DateOnly t) => t,
        _ => null
    };
    DateOnly? stockLatest = stockOv.LatestBarDate;
    bool macroUpToDate = macroLatest.HasValue && macroLatest.Value >= targetDate;
    bool stockUpToDate = stockLatest.HasValue && stockLatest.Value >= targetDate;

    var gate = macroOv.LatestRegime;
    var (pools, _) = await screener.ScanSopPoolsAsync(winDays, ct, gate);

    string advice = gate.GateStatus switch
    {
        "RED_OVERHEAT" => "🔴 当前处于过热禁买区：严格管住手暂停新开仓，下方扫池结果仅供观察备选，严禁追涨。",
        "AMBER_WATCH" => "🟡 当前景气偏高过渡区：仅优先精选「C2 ∩ C3 交集」及「C2 极高息低估标的」，严格控制单票与总仓位。",
        "GREEN_ICE" => "🟢 当前处于地量冰点重击区：按 C5 → C2∩C3 → C2 → C3 优先级积极扫池，经 AI 核验动态股息率后分批布局。",
        _ => "🟢 当前宏观闸门绿灯：按「C2∩C3 交集 → C2 高息主力 → C3 净现金盾牌 → C1 科技副线」优先级扫池，挑中后复制 Prompt 交 AI 精算动态股息率。"
    };

    sw.Stop();
    return Results.Ok(new SopReportResponse(
        targetDate, macroLatest, macroUpToDate, stockLatest, stockUpToDate,
        gate, advice, pools, Math.Round(sw.Elapsed.TotalMilliseconds, 1), winDays));
});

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
