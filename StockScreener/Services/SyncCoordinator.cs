using System.Collections.Concurrent;
using System.Threading.Channels;
using StockScreener.Models;

namespace StockScreener.Services;

public sealed class SyncCoordinator
{
    private readonly DatabaseService _db;
    private readonly MarketFetchClient _client;
    private readonly AdjFactorCalculator _adjCalc;
    private readonly MacroDataService _macro;
    private readonly ScreenerService _screener;
    private readonly WatchlistService _watchlist;
    private readonly MacNotifier _notifier;

    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<Guid, Channel<SyncProgressEvent>> _subscribers = new();
    private readonly Queue<SyncLogLine> _logs = new();
    private CancellationTokenSource? _cts;
    private Task? _runningTask;

    private SyncProgressEvent _current = new(
        null, "IDLE", "IDLE", "IDLE", "空闲",
        0, 0, 0, 0, "等待手动触发同步任务",
        null, null, 0, null, []);

    public SyncCoordinator(
        DatabaseService db,
        MarketFetchClient client,
        AdjFactorCalculator adjCalc,
        MacroDataService macro,
        ScreenerService screener,
        WatchlistService watchlist,
        MacNotifier notifier)
    {
        _db = db;
        _client = client;
        _adjCalc = adjCalc;
        _macro = macro;
        _screener = screener;
        _watchlist = watchlist;
        _notifier = notifier;
    }

    public SyncProgressEvent GetSnapshot()
    {
        lock (_stateLock)
            return _current with { RecentLogs = [.. _logs] };
    }

    public (Guid Id, ChannelReader<SyncProgressEvent> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var ch = Channel.CreateBounded<SyncProgressEvent>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _subscribers[id] = ch;
        ch.Writer.TryWrite(GetSnapshot());
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
            ch.Writer.TryComplete();
    }

    public (bool Started, string Message, Guid? JobId) TryStart(SyncStartRequest req)
    {
        lock (_stateLock)
        {
            if (_runningTask is not null && !_runningTask.IsCompleted)
                return (false, "当前已有同步任务正在运行，请先等待完成或点击暂停/取消。", _current.JobId);

            var jobId = Guid.NewGuid();
            _cts = new CancellationTokenSource();
            _logs.Clear();
            var startedAt = DateTimeOffset.UtcNow;
            string jobType = req.JobType.Trim().ToUpperInvariant();
            _current = new SyncProgressEvent(
                jobId, jobType, "RUNNING", "INIT", "准备中",
                0, 0, 0, 0, "正在初始化同步任务...",
                startedAt, null, 0, null, []);

            var token = _cts.Token;
            _runningTask = Task.Run(() => ExecuteJobAsync(jobId, jobType, req.FullMode, req.SampleLimit, startedAt, token));
            PublishUnlocked();
            return (true, "同步任务已启动", jobId);
        }
    }

    public (bool Ok, string Message) CancelCurrent()
    {
        lock (_stateLock)
        {
            if (_runningTask is null || _runningTask.IsCompleted || _cts is null)
                return (false, "当前没有运行中的任务。");
            _cts.Cancel();
            AppendLogUnlocked("WARN", "收到用户暂停/取消指令，正在安全收尾当前批次（已入库进度已保存，可随时续传）...");
            PublishUnlocked();
            return (true, "已发送暂停信号");
        }
    }

    private async Task ExecuteJobAsync(Guid jobId, string jobType, bool fullMode, int? sampleLimit, DateTimeOffset startedAt, CancellationToken ct)
    {
        try
        {
            await PersistJobAsync(jobId, jobType, "RUNNING", "INIT", 0, 0, 0, "任务启动", startedAt, null);
            var maxClosedDate = MarketFetchClient.GetMaxClosedTradeDate();
            var startDate5Y = maxClosedDate.AddYears(-5);
            Log("INFO", $"任务启动：{jobType}（收盘截止日：{maxClosedDate:yyyy-MM-dd}，5年起始日：{startDate5Y:yyyy-MM-dd}）");

            switch (jobType)
            {
                case "STOCK_LIST":
                    await RunStockListAsync(ct);
                    break;

                case "DIVIDENDS":
                    await EnsureStockListIfEmptyAsync(ct);
                    await RunDividendsAsync(fullMode, startDate5Y, ct);
                    break;

                case "FINANCIALS":
                    await EnsureStockListIfEmptyAsync(ct);
                    await RunFinancialsAsync(fullMode, startDate5Y, maxClosedDate, ct);
                    break;

                case "ADJ_FACTOR":
                    await RunAdjFactorAsync(null, ct);
                    break;

                case "QUICK_DEMO":
                    await RunStockListAsync(ct);
                    await RunDividendsAsync(fullMode: true, startDate5Y, ct);
                    await RunFinancialsAsync(fullMode: false, startDate5Y, maxClosedDate, ct);
                    var demoSecus = await RunHistoryBarsAsync(startDate5Y, maxClosedDate, sampleLimit ?? 60, ct);
                    await RunAdjFactorAsync(demoSecus, ct);
                    break;

                case "FULL_INIT":
                    var ov = await _db.GetOverviewStatsAsync(ct);
                    if (ov.TotalStocks < 4500)
                        await RunStockListAsync(ct);
                    else
                        Log("INFO", $"断点续传：股票主表已有 {ov.TotalStocks} 只，跳过重复拉取。");

                    if (ov.TotalDividends < 15000)
                        await RunDividendsAsync(fullMode: true, startDate5Y, ct);
                    else
                        Log("INFO", $"断点续传：分红表已有 {ov.TotalDividends} 条，跳过全量重拉。");

                    if (ov.TotalFinancials < 90000)
                        await RunFinancialsAsync(fullMode: true, startDate5Y, maxClosedDate, ct);
                    else
                        Log("INFO", $"断点续传：财务表已有 {ov.TotalFinancials:N0} 条（覆盖近5年20期），跳过全量重拉。");

                    await RunHistoryBarsAsync(startDate5Y, maxClosedDate, sampleLimit, ct);
                    await RunAdjFactorAsync(null, ct);
                    break;

                case "DAILY_INCREMENTAL":
                    await RunStockListAsync(ct);
                    await RunDailyIncrementalBarsAsync(startDate5Y, maxClosedDate, ct);
                    await RunDividendsAsync(fullMode: false, startDate5Y, ct);
                    await RunFinancialsAsync(fullMode: false, startDate5Y, maxClosedDate, ct);
                    await RunAdjFactorAsync(null, ct);
                    break;

                case "MACRO_IMPORT_PG":
                    UpdateState("RUNNING", "MACRO_IMPORT", "导入四维牛熊历史到 PG 19", 7, 0, 0, "正在将本地 outputs/ 四维牛熊全部 CSV 转换导入 PostgreSQL 19...", null);
                    Log("INFO", "开始将本地四维牛熊 7 组数据转换导入 PostgreSQL 19...");
                    await _macro.ImportAllMacroCsvsToPgAsync(Log, (done, total, msg) =>
                        UpdateState("RUNNING", "MACRO_IMPORT", "导入四维牛熊历史到 PG 19", total, done, 0, msg, null), ct);
                    break;

                case "MACRO_UPDATE":
                    UpdateState("RUNNING", "MACRO_UPDATE", "拉取四维牛熊最新数据", 8, 0, 0, "正在联网更新四维牛熊全部 6 张图数据并写入 PostgreSQL 19...", null);
                    await _macro.RunMarketChartsAndSyncToPgAsync(Log, (done, total, msg) =>
                        UpdateState("RUNNING", "MACRO_UPDATE", "拉取四维牛熊最新数据", total, done, 0, msg, null), ct);
                    break;

                case "FULL_DAILY_BOTH":
                    UpdateState("RUNNING", "MACRO_UPDATE", "① 拉取四维牛熊数据", 8, 0, 0, "阶段 1/2：正在更新四维牛熊全部数据并同步至 PostgreSQL 19...", null);
                    await _macro.RunMarketChartsAndSyncToPgAsync(Log, (done, total, msg) =>
                        UpdateState("RUNNING", "MACRO_UPDATE", "① 拉取四维牛熊数据", total, done, 0, msg, null), ct);
                    Log("INFO", "阶段 2/2：四维牛熊已同步完毕，开始拉取个股当日增量行情、分红与财报...");
                    await RunStockListAsync(ct);
                    await RunDailyIncrementalBarsAsync(startDate5Y, maxClosedDate, ct);
                    await RunDividendsAsync(fullMode: false, startDate5Y, ct);
                    await RunFinancialsAsync(fullMode: false, startDate5Y, maxClosedDate, ct);
                    await RunAdjFactorAsync(null, ct);
                    break;

                case "SMART_INCREMENTAL":
                    await RunSmartIncrementalAsync(startDate5Y, maxClosedDate, ct);
                    break;

                default:
                    throw new ArgumentException($"不支持的任务类型：{jobType}");
            }

            var fin = DateTimeOffset.UtcNow;
            Log("OK", $"任务 {jobType} 全部完成！总耗时 {(fin - startedAt).TotalSeconds:F1} 秒。");

            if (jobType is "FULL_DAILY_BOTH" or "DAILY_INCREMENTAL" or "SMART_INCREMENTAL")
            {
                try
                {
                    var (sent, noteMsg) = await _notifier.NotifyPostSyncAsync(_screener, _watchlist, _macro, CancellationToken.None);
                    Log(sent ? "OK" : "INFO", $"[桌面提醒] {noteMsg}");
                }
                catch { }
            }

            UpdateState("COMPLETED", "DONE", "已完成", _current.TotalItems, _current.TotalItems, _current.FailedItems, "同步任务已完成", fin);
            await PersistJobAsync(jobId, jobType, "COMPLETED", "DONE", _current.TotalItems, _current.TotalItems, _current.FailedItems, "同步完成", startedAt, fin);
        }
        catch (OperationCanceledException)
        {
            var fin = DateTimeOffset.UtcNow;
            Log("WARN", "任务已安全暂停/取消。已写入的数据与断点已保留，下次可继续增量或续传。");
            UpdateState("CANCELLED", _current.Stage, "已暂停", _current.TotalItems, _current.CompletedItems, _current.FailedItems, "任务已暂停（支持断点续传）", fin);
            await PersistJobAsync(jobId, jobType, "CANCELLED", _current.Stage, _current.TotalItems, _current.CompletedItems, _current.FailedItems, "用户手动暂停", startedAt, fin);
        }
        catch (Exception ex)
        {
            var fin = DateTimeOffset.UtcNow;
            Log("ERROR", $"任务失败：{ex.Message}");
            UpdateState("FAILED", _current.Stage, "执行失败", _current.TotalItems, _current.CompletedItems, _current.FailedItems, $"失败：{ex.Message}", fin);
            await PersistJobAsync(jobId, jobType, "FAILED", _current.Stage, _current.TotalItems, _current.CompletedItems, _current.FailedItems, ex.Message, startedAt, fin);
        }
    }

    private async Task EnsureStockListIfEmptyAsync(CancellationToken ct)
    {
        var active = await _db.GetActiveSecucodesAsync(ct);
        if (active.Count == 0)
            await RunStockListAsync(ct);
    }

    private async Task RunSmartIncrementalAsync(DateOnly startDate5Y, DateOnly maxClosedDate, CancellationToken ct)
    {
        UpdateState("RUNNING", "SOP_CHECK", "SOP ① 检查数据新鲜度", 2, 0, 0, "正在比对 PostgreSQL 19 与最新已收盘交易日...", null);
        var targetDate = await _client.GetLatestClosedTradeDateAsync(ct);
        var macroOv = await _macro.GetMacroOverviewAsync(ct);
        var stockOv = await _db.GetOverviewStatsAsync(ct);

        var regimeLatest = macroOv.Tables.FirstOrDefault(t => t.TableName == "macro_regime_score")?.LatestDate;
        var turnLatest = macroOv.Tables.FirstOrDefault(t => t.TableName == "macro_ashare_turnover")?.LatestDate;
        DateOnly? macroLatest = (regimeLatest, turnLatest) switch
        {
            (DateOnly r, DateOnly t) => r < t ? r : t,
            (DateOnly r, null) => r,
            (null, DateOnly t) => t,
            _ => null
        };
        DateOnly? stockLatest = stockOv.LatestBarDate;

        bool macroFresh = macroLatest.HasValue && macroLatest.Value >= targetDate;
        bool stockFresh = stockLatest.HasValue && stockLatest.Value >= targetDate;

        Log("INFO", $"SOP 数据新鲜度检查：最新已收盘交易日 {targetDate:yyyy-MM-dd} ｜ 四维牛熊 PG 日期：{macroLatest?.ToString("yyyy-MM-dd") ?? "空"} ｜ 个股日线 PG 日期：{stockLatest?.ToString("yyyy-MM-dd") ?? "空"}");

        if (macroFresh)
        {
            Log("OK", $"✅ 四维牛熊数据已是最新（{macroLatest:yyyy-MM-dd}），自动跳过联网更新。");
            UpdateState("RUNNING", "SOP_CHECK", "SOP ① 四维牛熊已是最新", 2, 1, 0, $"四维牛熊已是最新（{macroLatest:yyyy-MM-dd}），已跳过", null);
        }
        else
        {
            Log("INFO", $"检测到四维牛熊落后于 {targetDate:yyyy-MM-dd}，正在拉取最新宏观数据并写入 PostgreSQL 19...");
            await _macro.RunMarketChartsAndSyncToPgAsync(Log, (done, total, msg) =>
                UpdateState("RUNNING", "MACRO_UPDATE", "SOP ① 补齐四维牛熊数据", total, done, 0, msg, null), ct);
        }

        if (stockFresh)
        {
            Log("OK", $"✅ 个股日线数据已是最新（{stockLatest:yyyy-MM-dd}），自动跳过联网更新。");
            UpdateState("RUNNING", "SOP_CHECK", "SOP ① 个股数据已是最新", 2, 2, 0, $"个股日线已是最新（{stockLatest:yyyy-MM-dd}），已跳过", null);
        }
        else
        {
            Log("INFO", $"检测到个股日线落后于 {targetDate:yyyy-MM-dd}，正在拉取最新个股增量并写入 PostgreSQL 19...");
            await RunStockListAsync(ct);
            await RunDailyIncrementalBarsAsync(startDate5Y, maxClosedDate, ct);
            await RunDividendsAsync(fullMode: false, startDate5Y, ct);
            await RunFinancialsAsync(fullMode: false, startDate5Y, maxClosedDate, ct);
            await RunAdjFactorAsync(null, ct);
        }

        if (macroFresh && stockFresh)
            Log("OK", $"⚡ 四维牛熊与个股数据均已是最新（{targetDate:yyyy-MM-dd}），已跳过冗余拉取，直接进入扫池环节！");
    }

    private async Task RunStockListAsync(CancellationToken ct)
    {
        UpdateState("RUNNING", "STOCK_LIST", "拉取股票清单", 1, 0, 0, "正在拉取沪深京全市场 A 股清单...", null);
        Log("INFO", "开始拉取沪深主板/科创板/创业板/北交所股票清单...");
        var stocks = await _client.FetchAllStocksAsync((done, total, msg) =>
        {
            UpdateState("RUNNING", "STOCK_LIST", "拉取股票清单", Math.Max(total, 1), done, 0, msg, null);
        }, ct);

        int count = await _db.UpsertStocksAsync(stocks, ct);
        var byBoard = stocks.GroupBy(s => s.Board).Select(g => $"{g.Key}:{g.Count()}");
        Log("OK", $"股票清单入库完成：共 {count} 只（{string.Join(", ", byBoard)}）");

        // Supplement latest market caps & prices via Tencent batch quotes if missing (e.g. DataCenter fallback)
        int missingCap = stocks.Count(s => s.TotalCapYuan is null);
        if (missingCap > 500)
        {
            Log("INFO", $"检测到 {missingCap} 只股票缺少最新总市值，调用腾讯批量行情补齐...");
            var maxClosed = MarketFetchClient.GetMaxClosedTradeDate();
            var targets = stocks.Select(s => (s.Secucode, s.Symbol, s.Exchange, s.Board)).ToList();
            var (_, quotes) = await _client.FetchTencentBatchQuotesAsync(targets, maxClosed,
                (done, total) => UpdateState("RUNNING", "STOCK_LIST", "补齐市值快照", total, done, 0, $"腾讯批量行情补齐估值/市值 {done}/{total}", null), ct);
            await _db.UpdateStockQuotesAsync(quotes, ct);
            Log("OK", $"已补齐 {quotes.Count} 只股票最新收盘价与总市值。");
        }
    }

    private async Task RunDividendsAsync(bool fullMode, DateOnly startDate5Y, CancellationToken ct)
    {
        var valid = await _db.GetActiveSecucodesAsync(ct);
        DateOnly? minNotice = fullMode ? null : MarketFetchClient.GetMaxClosedTradeDate().AddDays(-60);
        string modeText = fullMode ? $"全量({startDate5Y:yyyy-MM-dd}至今)" : $"增量(近60日公告)";
        UpdateState("RUNNING", "DIVIDENDS", $"同步分红除权({modeText})", 1, 0, 0, $"正在拉取分红除权数据({modeText})...", null);
        Log("INFO", $"开始拉取分红除权数据：{modeText}...");

        var rows = await _client.FetchDividendsAsync(startDate5Y, minNotice, valid, (done, total) =>
        {
            UpdateState("RUNNING", "DIVIDENDS", $"同步分红除权({modeText})", total, done, 0, $"分红除权分页 {done}/{total}", null);
        }, ct);

        int affected = await _db.UpsertDividendsAsync(rows, ct);
        Log("OK", $"分红除权同步完成：拉取 {rows.Count} 条，写入/更新 {affected} 条。");
    }

    private async Task RunFinancialsAsync(bool fullMode, DateOnly startDate5Y, DateOnly maxClosedDate, CancellationToken ct)
    {
        var valid = await _db.GetActiveSecucodesAsync(ct);
        var allDates = MarketFetchClient.BuildQuarterReportDates(startDate5Y, maxClosedDate);
        var targetDates = fullMode ? allDates : allDates.Take(4).ToList();
        var existingCounts = fullMode ? await _db.GetFinancialCountsByReportDateAsync(ct) : [];
        var recentCutoff = maxClosedDate.AddDays(-400);
        if (fullMode && existingCounts.Count > 0)
        {
            var filtered = targetDates.Where(d => d >= recentCutoff || existingCounts.GetValueOrDefault(d) < 4500).ToList();
            int skipped = targetDates.Count - filtered.Count;
            if (skipped > 0)
                Log("INFO", $"历史财报断点续传：跳过已完整入库的 {skipped} 个历史报告期，本次同步 {filtered.Count} 期。");
            targetDates = filtered;
        }
        string modeText = fullMode ? $"近5年全量({targetDates.Count}期)" : $"近{targetDates.Count}期增量";

        UpdateState("RUNNING", "FINANCIALS", $"同步财务指标({modeText})", targetDates.Count, 0, 0, $"准备拉取 {targetDates.Count} 个报告期财务指标...", null);
        Log("INFO", $"开始同步财务指标（主指标+资产负债排雷+自由现金流）：{modeText}...");

        int done = 0, failed = 0, totalWritten = 0;
        foreach (var rptDate in targetDates)
        {
            ct.ThrowIfCancellationRequested();
            UpdateState("RUNNING", "FINANCIALS", $"同步财务指标({modeText})", targetDates.Count, done, failed,
                $"正在拉取报告期 {rptDate:yyyy-MM-dd}（主指标 + 货币资金/有息负债 + 自由现金流）...", null);
            try
            {
                var batch = await _client.FetchFinancialsForReportDateAsync(rptDate, valid, ct);
                if (batch.Count > 0)
                {
                    int written = await _db.UpsertFinancialsAsync(batch, ct);
                    totalWritten += written;
                    Log("INFO", $"报告期 {rptDate:yyyy-MM-dd} 完成：{batch.Count} 家公司入库。");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                Log("WARN", $"报告期 {rptDate:yyyy-MM-dd} 跳过：{ex.Message}");
            }
            done++;
            UpdateState("RUNNING", "FINANCIALS", $"同步财务指标({modeText})", targetDates.Count, done, failed,
                $"已完成 {done}/{targetDates.Count} 个报告期（累计入库 {totalWritten} 条）", null);
        }

        Log("OK", $"财务指标同步完成：共写入/更新 {totalWritten} 条（失败期数：{failed}）。");
    }

    private async Task<List<string>> RunHistoryBarsAsync(DateOnly startDate5Y, DateOnly maxClosedDate, int? sampleLimit, CancellationToken ct)
    {
        var allTargets = await _db.GetStockSyncTargetsAsync(onlyUninitialized: true, ct);
        List<(string Secucode, string Symbol, string Exchange, string Board, bool HistoryInitialized, DateOnly? LastBarDate)> targets;

        if (sampleLimit is > 0 && allTargets.Count > sampleLimit.Value)
        {
            // Balanced sample across all 5 boards (SH_MAIN, SZ_MAIN, CHINEXT, STAR, BSE)
            int perBoard = Math.Max(1, sampleLimit.Value / 5);
            targets = allTargets
                .GroupBy(t => t.Board)
                .SelectMany(g => g.Take(perBoard))
                .Take(sampleLimit.Value)
                .ToList();
            Log("INFO", $"快速试跑模式：从五大板块均衡抽取 {targets.Count} 只代表股拉取近 5 年日线...");
        }
        else
        {
            targets = allTargets;
            Log("INFO", $"开始初始化近 5 年历史日线：待初始化 {targets.Count} 只（已初始化个股自动跳过，支持断点续传）...");
        }

        if (targets.Count == 0)
        {
            Log("OK", "所有股票近 5 年日线均已初始化完毕，无需重复拉取。");
            return [];
        }

        int total = targets.Count;
        int completed = 0;
        int failed = 0;
        long totalBarsInserted = 0;
        var syncedSecus = new ConcurrentBag<string>();
        var stageStart = DateTimeOffset.UtcNow;

        UpdateState("RUNNING", "DAILY_BARS", "拉取5年历史日线", total, 0, 0, $"准备拉取 {total} 只股票近 5 年日线...", null);

        // Split non-BSE (fast Tencent raw, 6 workers) and BSE (paced Eastmoney/Baidu, 1 worker) — run in parallel!
        var nonBse = targets.Where(t => t.Exchange != "BJ").ToList();
        var bse = targets.Where(t => t.Exchange == "BJ").ToList();

        var buffer = new List<DailyBar>(40_000);
        var pendingCursors = new List<(string Secucode, DateOnly? LastBarDate, bool Initialized, string? Error)>(64);
        var bufferLock = new SemaphoreSlim(1, 1);

        async Task FlushBufferAsync(bool force, CancellationToken flushCt)
        {
            List<DailyBar>? toWrite = null;
            List<(string Secucode, DateOnly? LastBarDate, bool Initialized, string? Error)>? cursorsToWrite = null;
            await bufferLock.WaitAsync(flushCt);
            try
            {
                if (buffer.Count >= 30_000 || (force && (buffer.Count > 0 || pendingCursors.Count > 0)))
                {
                    toWrite = buffer.Count > 0 ? [.. buffer] : null;
                    cursorsToWrite = pendingCursors.Count > 0 ? [.. pendingCursors] : null;
                    buffer.Clear();
                    pendingCursors.Clear();
                }
            }
            finally { bufferLock.Release(); }

            if (toWrite is { Count: > 0 })
            {
                await _db.UpsertDailyBarsAsync(toWrite, flushCt);
                Interlocked.Add(ref totalBarsInserted, toWrite.Count);
            }
            if (cursorsToWrite is { Count: > 0 })
            {
                await _db.MarkStockCursorsBatchAsync(cursorsToWrite, flushCt);
            }
        }

        async Task ProcessStockAsync((string Secucode, string Symbol, string Exchange, string Board, bool HistoryInitialized, DateOnly? LastBarDate) t, int delayMs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var bars = await _client.FetchStockHistoryRawAsync(t.Secucode, t.Symbol, t.Exchange, t.Board, startDate5Y, maxClosedDate, ct);
                if (bars.Count > 0)
                {
                    await bufferLock.WaitAsync(ct);
                    try
                    {
                        buffer.AddRange(bars);
                        pendingCursors.Add((t.Secucode, bars.Max(b => b.TradeDate), true, null));
                    }
                    finally { bufferLock.Release(); }

                    await FlushBufferAsync(force: false, ct);
                    syncedSecus.Add(t.Secucode);
                }
                else
                {
                    await bufferLock.WaitAsync(ct);
                    try { pendingCursors.Add((t.Secucode, null, true, "无历史交易日线")); }
                    finally { bufferLock.Release(); }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failed);
                await _db.MarkStockCursorAsync(t.Secucode, null, initialized: false, error: ex.Message, CancellationToken.None);
                if (failed <= 15 || failed % 50 == 0)
                    Log("WARN", $"{t.Secucode} 拉取失败：{ex.Message}");
            }
            finally
            {
                int doneNow = Interlocked.Increment(ref completed);
                if (doneNow % 25 == 0 || doneNow == total)
                {
                    double elapsed = Math.Max(0.5, (DateTimeOffset.UtcNow - stageStart).TotalSeconds);
                    double rate = doneNow / elapsed;
                    double eta = rate > 0 ? (total - doneNow) / rate : 0;
                    UpdateState("RUNNING", "DAILY_BARS", "拉取5年历史日线", total, doneNow, failed,
                        $"日线进度 {doneNow}/{total}（速率 {rate:F1} 股/秒，累计入库 {Interlocked.Read(ref totalBarsInserted):N0} 根）", null, eta);
                }
            }
            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
        }

        try
        {
            // Polite 2-worker pool: Sina primary (all 5 boards incl. STAR & BSE) + Sohu/Tencent/Baidu automatic circuit-breaker fallback
            Log("INFO", $"已启动温和双并发多源拉取（新浪为主、搜狐/腾讯/百度自动熔断兜底），共 {targets.Count} 只待补全...");
            using var sem = new SemaphoreSlim(2, 2);
            var tasks = targets.Select(async t =>
            {
                await sem.WaitAsync(ct);
                try { await ProcessStockAsync(t, delayMs: 140); }
                finally { sem.Release(); }
            }).ToList();
            await Task.WhenAll(tasks);
        }
        finally
        {
            // Always flush any buffered bars & cursors cleanly, even on pause/cancel!
            await FlushBufferAsync(force: true, CancellationToken.None);
        }

        Log("OK", $"近 5 年日线拉取完成：成功 {completed - failed}/{total} 只，累计写入 {totalBarsInserted:N0} 根日线，失败 {failed} 只。");
        return syncedSecus.ToList();
    }

    private async Task RunDailyIncrementalBarsAsync(DateOnly startDate5Y, DateOnly maxClosedDate, CancellationToken ct)
    {
        var targets = await _db.GetStockSyncTargetsAsync(onlyUninitialized: false, ct);
        if (targets.Count == 0) return;

        // 1. Fast Tencent batch snapshot for latest trading day + latest total_cap/float_cap/PE/PB across all 5 boards
        UpdateState("RUNNING", "DAILY_BARS", "全市场当日增量快照", 1, 0, 0, "正在通过腾讯批量接口拉取全市场最新收盘行情与总市值...", null);
        Log("INFO", $"开始全市场增量更新：共 {targets.Count} 只股票（目标截止日 {maxClosedDate:yyyy-MM-dd}）...");

        var stockRefs = targets.Select(t => (t.Secucode, t.Symbol, t.Exchange, t.Board)).ToList();
        var (snapshotBars, quotes) = await _client.FetchTencentBatchQuotesAsync(stockRefs, maxClosedDate,
            (done, total) => UpdateState("RUNNING", "DAILY_BARS", "全市场当日增量快照", total, done, 0, $"批量行情分片 {done}/{total}", null), ct);

        await _db.UpdateStockQuotesAsync(quotes, ct);
        if (snapshotBars.Count > 0)
            await _db.UpsertDailyBarsAsync(snapshotBars, ct);
        Log("OK", $"全市场快照入库完成：更新估值/总市值 {quotes.Count} 只，写入最新日线 {snapshotBars.Count} 根。");

        // 2. Check if already-initialized stocks have multi-day gaps (e.g. user didn't update for several trading days)
        DateOnly? latestSnapshotDate = snapshotBars.Count > 0 ? snapshotBars.Max(b => b.TradeDate) : maxClosedDate;
        var gapStocks = targets.Where(t =>
            t.HistoryInitialized && t.LastBarDate.HasValue && latestSnapshotDate.HasValue
            && (latestSnapshotDate.Value.DayNumber - t.LastBarDate.Value.DayNumber) > 4).ToList();

        if (gapStocks.Count > 0)
        {
            Log("INFO", $"检测到 {gapStocks.Count} 只已初始化股票存在跨多日缺口，自动补拉缺失区间日线...");
            int done = 0, failed = 0;
            var gapBuffer = new List<DailyBar>(10_000);
            var lockObj = new SemaphoreSlim(1, 1);

            using var sem = new SemaphoreSlim(4, 4);
            var tasks = gapStocks.Select(async t =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var from = t.LastBarDate!.Value.AddDays(1);
                    var bars = await _client.FetchStockHistoryRawAsync(t.Secucode, t.Symbol, t.Exchange, t.Board, from, maxClosedDate, ct);
                    if (bars.Count > 0)
                    {
                        await lockObj.WaitAsync(ct);
                        try { gapBuffer.AddRange(bars); }
                        finally { lockObj.Release(); }
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failed);
                }
                finally
                {
                    sem.Release();
                    int d = Interlocked.Increment(ref done);
                    if (d % 20 == 0 || d == gapStocks.Count)
                        UpdateState("RUNNING", "DAILY_BARS", "补齐多日行情缺口", gapStocks.Count, d, failed, $"缺口补拉 {d}/{gapStocks.Count}", null);
                }
            }).ToList();
            await Task.WhenAll(tasks);

            if (gapBuffer.Count > 0)
                await _db.UpsertDailyBarsAsync(gapBuffer, ct);
            Log("OK", $"多日缺口补拉完成：补写 {gapBuffer.Count:N0} 根日线。");
        }

        await _db.RefreshCursorsFromBarsAsync(ct);
    }

    private async Task RunAdjFactorAsync(IReadOnlyCollection<string>? onlySecus, CancellationToken ct)
    {
        UpdateState("RUNNING", "ADJ_FACTOR", "计算等比复权因子", 1, 0, 0, "正在基于原始日线与已实施分红递推等比后复权因子...", null);
        Log("INFO", "开始本地计算等比后复权因子（adj_factor）...");
        int updated = await _adjCalc.RecalculateAllAsync(onlySecus, (done, total) =>
        {
            UpdateState("RUNNING", "ADJ_FACTOR", "计算等比复权因子", total, done, 0, $"复权因子校验进度 {done}/{total} 只", null);
        }, ct);
        Log("OK", $"等比后复权因子更新完成：共刷新 {updated:N0} 条日线因子。");
    }

    private void Log(string level, string text)
    {
        lock (_stateLock)
        {
            AppendLogUnlocked(level, text);
            PublishUnlocked();
        }
    }

    private void AppendLogUnlocked(string level, string text)
    {
        _logs.Enqueue(new SyncLogLine(DateTime.Now.ToString("HH:mm:ss"), level, text));
        while (_logs.Count > 80)
            _logs.Dequeue();
    }

    private void UpdateState(
        string status, string stage, string stageLabel,
        int total, int done, int failed, string message,
        DateTimeOffset? finishedAt, double? etaSeconds = null)
    {
        lock (_stateLock)
        {
            double pct = total > 0 ? Math.Min(100.0, Math.Round(done * 100.0 / total, 1)) : 0.0;
            double elapsed = _current.StartedAt.HasValue
                ? Math.Round(((finishedAt ?? DateTimeOffset.UtcNow) - _current.StartedAt.Value).TotalSeconds, 1)
                : 0.0;
            _current = _current with
            {
                Status = status,
                Stage = stage,
                StageLabel = stageLabel,
                TotalItems = total,
                CompletedItems = done,
                FailedItems = failed,
                Percent = pct,
                Message = message,
                FinishedAt = finishedAt,
                ElapsedSeconds = elapsed,
                EtaSeconds = etaSeconds
            };
            PublishUnlocked();
        }
    }

    private void PublishUnlocked()
    {
        var snap = _current with { RecentLogs = [.. _logs] };
        foreach (var ch in _subscribers.Values)
            ch.Writer.TryWrite(snap);
    }

    private async Task PersistJobAsync(
        Guid jobId, string jobType, string status, string? stage,
        int total, int done, int failed, string? msg,
        DateTimeOffset startedAt, DateTimeOffset? finishedAt)
    {
        try
        {
            await _db.UpsertSyncJobAsync(new SyncJobSummary(jobId, jobType, status, stage, total, done, failed, msg, startedAt, finishedAt));
        }
        catch
        {
            // Do not crash sync loop on log persistence error
        }
    }
}
