using System.Diagnostics;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using StockScreener.Models;

namespace StockScreener.Services;

/// <summary>
/// 四维牛熊宏观看板 PostgreSQL 19 转换与同步服务：
/// 1. 将 outputs/ 下全部 6 组宏观 CSV 规范化转入 PG 19（7 张 macro_* 表，COPY 批量幂等合并）
/// 2. 调用 MarketCharts 拉取最新宏观数据并自动入库 PG 19
/// 3. 直接从 PG 19 提供实时宏观景气度与反过热闸门状态
/// </summary>
public sealed class MacroDataService
{
    private readonly DatabaseService _db;
    private readonly string _repoRoot;

    public MacroDataService(DatabaseService db, string repoRoot)
    {
        _db = db;
        _repoRoot = repoRoot;
    }

    public async Task<long> RunMarketChartsAndSyncToPgAsync(
        Action<string, string>? onLog,
        Action<int, int, string>? onProgress,
        CancellationToken ct = default)
    {
        string dotnet = File.Exists("/usr/local/share/dotnet/dotnet") ? "/usr/local/share/dotnet/dotnet" : "dotnet";
        string projPath = Path.Combine(_repoRoot, "MarketCharts", "MarketCharts.csproj");
        string dllPath = Path.Combine(_repoRoot, "MarketCharts", "bin", "Debug", "net11.0", "MarketCharts.dll");

        if (!File.Exists(projPath))
            throw new FileNotFoundException($"找不到原四维牛熊工程：{projPath}");

        // Build MarketCharts only if binary doesn't exist
        if (!File.Exists(dllPath))
        {
            onLog?.Invoke("INFO", "首次运行四维牛熊拉取，正在编译 MarketCharts...");
            onProgress?.Invoke(0, 8, "正在编译 MarketCharts...");
            await RunProcessAsync(dotnet, $"build \"{projPath}\" --nologo -v minimal", onLog, ct);
        }

        onLog?.Invoke("INFO", "开始联网拉取四维牛熊全部 6 组市场数据（两融/行业/成长红利/全A与创业板换手/四维景气度）...");
        onProgress?.Invoke(1, 8, "正在拉取四维牛熊最新公网数据...");

        int stepCounter = 1;
        await RunProcessAsync(dotnet, $"\"{dllPath}\" everything --output-dir \"{Path.Combine(_repoRoot, "outputs")}\"",
            (lvl, line) =>
            {
                onLog?.Invoke(lvl, $"[MarketCharts] {line}");
                if (line.Contains("已更新") || line.Contains("已生成") || line.Contains("完成"))
                {
                    stepCounter = Math.Min(6, stepCounter + 1);
                    onProgress?.Invoke(stepCounter, 8, $"四维牛熊更新中：{line}");
                }
            }, ct);

        onProgress?.Invoke(7, 8, "正在将四维牛熊最新数据写入 PostgreSQL 19...");
        long imported = await ImportAllMacroCsvsToPgAsync(onLog, null, ct);
        onProgress?.Invoke(8, 8, $"四维牛熊更新并入库完成（共 {imported:N0} 行）");
        return imported;
    }

    public async Task<long> ImportAllMacroCsvsToPgAsync(
        Action<string, string>? onLog = null,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        long total = 0;
        var steps = new (string Label, Func<CancellationToken, Task<int>> Fn)[]
        {
            ("四维牛熊景气度 (macro_regime_score)", ImportRegimeScoreAsync),
            ("全A换手率周期 (macro_ashare_turnover)", ImportAshareTurnoverAsync),
            ("创业板换手率周期 (macro_chinext_turnover)", ImportChinextTurnoverAsync),
            ("两融回撤速度 (macro_margin_drawdown)", ImportMarginDrawdownAsync),
            ("成长vs红利对比 (macro_tech_vs_dividend)", ImportTechVsDividendAsync),
            ("二级行业两融明细 (macro_industry_margin_l2)", ImportIndustryMarginL2Async),
            ("申万一级行业累计融资 (macro_industry_margin_l1)", ImportIndustryMarginL1Async),
        };

        for (int i = 0; i < steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (label, fn) = steps[i];
            onProgress?.Invoke(i, steps.Length, $"正在导入 {label}...");
            int n = await fn(ct);
            total += n;
            onLog?.Invoke("OK", $"{label} 入库完成：{n:N0} 行");
            onProgress?.Invoke(i + 1, steps.Length, $"已导入 {i + 1}/{steps.Length} 张宏观表（累计 {total:N0} 行）");
        }
        return total;
    }

    public async Task<MacroOverviewStats> GetMacroOverviewAsync(CancellationToken ct = default)
    {
        var defs = new (string Table, string Label)[]
        {
            ("macro_regime_score", "四维牛熊景气度评分"),
            ("macro_ashare_turnover", "全A换手率顶底周期"),
            ("macro_chinext_turnover", "创业板换手率顶底周期"),
            ("macro_margin_drawdown", "全市场两融余额回撤"),
            ("macro_tech_vs_dividend", "成长(科创+创指) vs 红利低波"),
            ("macro_industry_margin_l1", "申万一级行业累计融资"),
            ("macro_industry_margin_l2", "东财二级行业两融明细"),
        };

        var list = new List<MacroTableStat>(defs.Length);
        long total = 0;
        await using var conn = await _db.OpenConnectionAsync(ct);
        foreach (var (tbl, label) in defs)
        {
            await using var cmd = new NpgsqlCommand($"SELECT COUNT(*), MIN(trade_date), MAX(trade_date) FROM {tbl}", conn);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                long cnt = rdr.GetInt64(0);
                total += cnt;
                list.Add(new MacroTableStat(
                    tbl, label, cnt,
                    rdr.IsDBNull(1) ? null : rdr.GetFieldValue<DateOnly>(1),
                    rdr.IsDBNull(2) ? null : rdr.GetFieldValue<DateOnly>(2)));
            }
        }

        var badge = await GetMacroRegimeBadgeFromDbAsync(ct);
        return new MacroOverviewStats(total, list, badge);
    }

    /// <summary>
    /// 直接从 PostgreSQL 19 的 7 张 macro_* 表读取全量时序数据，驱动动态四维牛熊看板（/macro.html），彻底摆脱静态 CSV 依赖。
    /// </summary>
    public async Task<object> GetDashboardDataAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var badge = await GetMacroRegimeBadgeFromDbAsync(ct);

        // 1. 四维牛熊景气度 (macro_regime_score)
        var regime = new List<object>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT trade_date, chinext_close, chinext_ma60, composite_score, composite_ma5,
                   trend_score, margin_level_score, margin_growth_score, turnover_heat_score,
                   regime_state, transition_signal, pulse_hint
            FROM macro_regime_score
            ORDER BY trade_date ASC
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                regime.Add(new
                {
                    date = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd"),
                    chinextClose = rdr.IsDBNull(1) ? (double?)null : (double)rdr.GetDecimal(1),
                    chinextMa60 = rdr.IsDBNull(2) ? (double?)null : (double)rdr.GetDecimal(2),
                    score = rdr.IsDBNull(3) ? (double?)null : (double)rdr.GetDecimal(3),
                    scoreMa5 = rdr.IsDBNull(4) ? (double?)null : (double)rdr.GetDecimal(4),
                    trendScore = rdr.IsDBNull(5) ? (double?)null : (double)rdr.GetDecimal(5),
                    marginLevelScore = rdr.IsDBNull(6) ? (double?)null : (double)rdr.GetDecimal(6),
                    marginGrowthScore = rdr.IsDBNull(7) ? (double?)null : (double)rdr.GetDecimal(7),
                    turnoverHeatScore = rdr.IsDBNull(8) ? (double?)null : (double)rdr.GetDecimal(8),
                    state = rdr.IsDBNull(9) ? null : rdr.GetString(9),
                    signal = rdr.IsDBNull(10) ? null : rdr.GetString(10),
                    pulse = rdr.IsDBNull(11) ? null : rdr.GetString(11)
                });
            }
        }

        // 2. 全A换手率顶底周期 (macro_ashare_turnover)
        var ashareTurn = new List<object>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT trade_date, sh_index_close, total_amount_yi, turnover_pct, turnover_ma5_pct,
                   turnover_ma20_pct, percentile_5y_pct, temp_state, cycle_signal
            FROM macro_ashare_turnover
            ORDER BY trade_date ASC
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                ashareTurn.Add(new
                {
                    date = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd"),
                    shClose = rdr.IsDBNull(1) ? (double?)null : (double)rdr.GetDecimal(1),
                    amountYi = rdr.IsDBNull(2) ? (double?)null : (double)rdr.GetDecimal(2),
                    turnover = rdr.IsDBNull(3) ? (double?)null : (double)rdr.GetDecimal(3),
                    ma5 = rdr.IsDBNull(4) ? (double?)null : (double)rdr.GetDecimal(4),
                    ma20 = rdr.IsDBNull(5) ? (double?)null : (double)rdr.GetDecimal(5),
                    pct5y = rdr.IsDBNull(6) ? (double?)null : (double)rdr.GetDecimal(6),
                    tempState = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    signal = rdr.IsDBNull(8) ? null : rdr.GetString(8)
                });
            }
        }

        // 3. 创业板换手率顶底周期 (macro_chinext_turnover)
        var chinextTurn = new List<object>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT trade_date, chinext_index_close, amount_yi, turnover_pct, turnover_ma5_pct,
                   turnover_ma20_pct, percentile_5y_pct, temp_state
            FROM macro_chinext_turnover
            ORDER BY trade_date ASC
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                chinextTurn.Add(new
                {
                    date = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd"),
                    close = rdr.IsDBNull(1) ? (double?)null : (double)rdr.GetDecimal(1),
                    amountYi = rdr.IsDBNull(2) ? (double?)null : (double)rdr.GetDecimal(2),
                    turnover = rdr.IsDBNull(3) ? (double?)null : (double)rdr.GetDecimal(3),
                    ma5 = rdr.IsDBNull(4) ? (double?)null : (double)rdr.GetDecimal(4),
                    ma20 = rdr.IsDBNull(5) ? (double?)null : (double)rdr.GetDecimal(5),
                    pct5y = rdr.IsDBNull(6) ? (double?)null : (double)rdr.GetDecimal(6),
                    tempState = rdr.IsDBNull(7) ? null : rdr.GetString(7)
                });
            }
        }

        // 4. 全市场两融余额回撤速度 (macro_margin_drawdown)
        var marginDd = new List<object>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT trade_date, fin_balance_yi, drawdown_1y_pct, drawdown_chg_20d_pp, chinext_close, fin_netbuy_yi
            FROM macro_margin_drawdown
            ORDER BY trade_date ASC
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                marginDd.Add(new
                {
                    date = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd"),
                    finBalanceYi = rdr.IsDBNull(1) ? (double?)null : (double)rdr.GetDecimal(1),
                    drawdownPct = rdr.IsDBNull(2) ? (double?)null : (double)rdr.GetDecimal(2),
                    chg20dPp = rdr.IsDBNull(3) ? (double?)null : (double)rdr.GetDecimal(3),
                    chinextClose = rdr.IsDBNull(4) ? (double?)null : (double)rdr.GetDecimal(4),
                    netbuyYi = rdr.IsDBNull(5) ? (double?)null : (double)rdr.GetDecimal(5)
                });
            }
        }

        // 5. 成长 vs 红利低波 (macro_tech_vs_dividend)
        var techDiv = new List<object>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT trade_date, growth_combo_ret_pct, dividend_ret_pct, spread_pp
            FROM macro_tech_vs_dividend
            ORDER BY trade_date ASC
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                techDiv.Add(new
                {
                    date = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd"),
                    growthRet = rdr.IsDBNull(1) ? (double?)null : (double)rdr.GetDecimal(1),
                    divRet = rdr.IsDBNull(2) ? (double?)null : (double)rdr.GetDecimal(2),
                    spread = rdr.IsDBNull(3) ? (double?)null : (double)rdr.GetDecimal(3)
                });
            }
        }

        // 6. 申万一级行业融资：最新累计排名 + 近20日净流入排名 + Top6/Bottom4 时序曲线
        var indDates = new List<DateOnly>();
        await using (var cmd = new NpgsqlCommand("SELECT DISTINCT trade_date FROM macro_industry_margin_l1 ORDER BY trade_date ASC", conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
                indDates.Add(rdr.GetFieldValue<DateOnly>(0));
        }

        var industryRankings = new List<object>();
        var industrySeries = new Dictionary<string, List<double?>>();
        var indDateStrs = indDates.Select(d => d.ToString("yyyy-MM-dd")).ToList();

        if (indDates.Count >= 2)
        {
            var latestDt = indDates[^1];
            var dt20Ago = indDates[Math.Max(0, indDates.Count - 21)];
            var latestMap = new Dictionary<string, double>();
            var agoMap = new Dictionary<string, double>();

            await using (var cmd = new NpgsqlCommand("""
                SELECT trade_date, industry_l1, cumulative_netbuy_yi
                FROM macro_industry_margin_l1
                WHERE trade_date IN (@d1, @d2) AND industry_l1 <> 'ETF及非个股'
                """, conn))
            {
                cmd.Parameters.AddWithValue("d1", latestDt);
                cmd.Parameters.AddWithValue("d2", dt20Ago);
                await using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                {
                    if (rdr.IsDBNull(2)) continue;
                    var dt = rdr.GetFieldValue<DateOnly>(0);
                    string ind = rdr.GetString(1);
                    double v = (double)rdr.GetDecimal(2);
                    if (dt == latestDt) latestMap[ind] = v;
                    else agoMap[ind] = v;
                }
            }

            var ranked = latestMap
                .Select(kv => new
                {
                    industry = kv.Key,
                    cumYi = Math.Round(kv.Value, 2),
                    delta20dYi = Math.Round(kv.Value - agoMap.GetValueOrDefault(kv.Key, kv.Value), 2)
                })
                .OrderByDescending(x => x.delta20dYi)
                .ToList();

            industryRankings.AddRange(ranked);

            // Pick Top 6 + Bottom 4 by cumulative for multi-line trend chart
            var byCum = ranked.OrderByDescending(x => x.cumYi).ToList();
            var featuredInds = byCum.Take(6).Concat(byCum.TakeLast(4)).Select(x => x.industry).Distinct().ToArray();

            if (featuredInds.Length > 0)
            {
                var dateIdx = indDates.Select((d, idx) => (d, idx)).ToDictionary(x => x.d, x => x.idx);
                foreach (var ind in featuredInds)
                    industrySeries[ind] = Enumerable.Repeat<double?>(null, indDates.Count).ToList();

                await using var cmd = new NpgsqlCommand("""
                    SELECT trade_date, industry_l1, cumulative_netbuy_yi
                    FROM macro_industry_margin_l1
                    WHERE industry_l1 = ANY(@inds)
                    ORDER BY trade_date ASC
                    """, conn);
                cmd.Parameters.AddWithValue("inds", featuredInds);
                await using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                {
                    if (rdr.IsDBNull(2)) continue;
                    var dt = rdr.GetFieldValue<DateOnly>(0);
                    string ind = rdr.GetString(1);
                    if (dateIdx.TryGetValue(dt, out int idx))
                        industrySeries[ind][idx] = Math.Round((double)rdr.GetDecimal(2), 2);
                }
            }
        }

        return new
        {
            badge,
            regime,
            ashareTurnover = ashareTurn,
            chinextTurnover = chinextTurn,
            marginDrawdown = marginDd,
            techVsDividend = techDiv,
            industry = new
            {
                dates = indDateStrs,
                rankings = industryRankings,
                series = industrySeries
            }
        };
    }

    public async Task<MacroRegimeBadge> GetMacroRegimeBadgeFromDbAsync(CancellationToken ct = default)
    {
        try
        {
            await using var conn = await _db.OpenConnectionAsync(ct);

            string? regDate = null, state = null, signal = null, pulse = null;
            double? score = null, scoreMa5 = null;
            await using (var cmd = new NpgsqlCommand("""
                SELECT trade_date, composite_score, composite_ma5, regime_state, transition_signal, pulse_hint
                FROM macro_regime_score
                ORDER BY trade_date DESC
                LIMIT 1
                """, conn))
            await using (var rdr = await cmd.ExecuteReaderAsync(ct))
            {
                if (await rdr.ReadAsync(ct))
                {
                    regDate = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd");
                    score = rdr.IsDBNull(1) ? null : (double)rdr.GetDecimal(1);
                    scoreMa5 = rdr.IsDBNull(2) ? null : (double)rdr.GetDecimal(2);
                    state = rdr.IsDBNull(3) ? null : rdr.GetString(3);
                    signal = rdr.IsDBNull(4) ? null : rdr.GetString(4);
                    pulse = rdr.IsDBNull(5) ? null : rdr.GetString(5);
                }
            }

            string? turnDate = null;
            double? turnMa20 = null;
            await using (var cmd = new NpgsqlCommand("""
                SELECT trade_date, turnover_ma20_pct
                FROM macro_ashare_turnover
                ORDER BY trade_date DESC
                LIMIT 1
                """, conn))
            await using (var rdr = await cmd.ExecuteReaderAsync(ct))
            {
                if (await rdr.ReadAsync(ct))
                {
                    turnDate = rdr.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd");
                    turnMa20 = rdr.IsDBNull(1) ? null : (double)rdr.GetDecimal(1);
                }
            }

            if (!score.HasValue && !turnMa20.HasValue)
                return ScreenerService.ReadMacroRegimeBadge(_repoRoot); // fallback if DB empty

            return ScreenerService.BuildMacroGateBadge(regDate, score, scoreMa5, state, signal, pulse, turnDate, turnMa20);
        }
        catch
        {
            return ScreenerService.ReadMacroRegimeBadge(_repoRoot);
        }
    }

    private async Task<int> ImportRegimeScoreAsync(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "regime-score", "chinext_regime_score.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_regime_score INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync("""
            COPY tmp_m (
                trade_date, chinext_close, chinext_ma60, chinext_ma120, chinext_dd_1y_pct,
                margin_balance_yi, margin_dd_pct, margin_5d_growth_pct, margin_20d_growth_pct, margin_60d_growth_pct,
                margin_netbuy_yi, chinext_turn_ma5_pct, chinext_turn_ma20_pct, days_since_peak_vol, days_since_low_vol,
                trend_score, margin_level_score, margin_growth_score, turnover_heat_score,
                composite_score, composite_ma5, composite_ma10, regime_state, transition_signal, pulse_hint, data_basis
            ) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 25 || !TryDate(p[0], out var dt)) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                for (int c = 1; c <= 12; c++) WriteDec(w, p[c]);
                WriteInt(w, p[13]);
                WriteInt(w, p[14]);
                for (int c = 15; c <= 21; c++) WriteDec(w, p[c]);
                WriteStr(w, p[22]);
                WriteStr(w, p[23]);
                WriteStr(w, p[24]);
                WriteStr(w, p.Length > 25 ? p[25] : null);
                count++;
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_regime_score (
                trade_date, chinext_close, chinext_ma60, chinext_ma120, chinext_dd_1y_pct,
                margin_balance_yi, margin_dd_pct, margin_5d_growth_pct, margin_20d_growth_pct, margin_60d_growth_pct,
                margin_netbuy_yi, chinext_turn_ma5_pct, chinext_turn_ma20_pct, days_since_peak_vol, days_since_low_vol,
                trend_score, margin_level_score, margin_growth_score, turnover_heat_score,
                composite_score, composite_ma5, composite_ma10, regime_state, transition_signal, pulse_hint, data_basis, updated_at
            )
            SELECT DISTINCT ON (trade_date)
                trade_date, chinext_close, chinext_ma60, chinext_ma120, chinext_dd_1y_pct,
                margin_balance_yi, margin_dd_pct, margin_5d_growth_pct, margin_20d_growth_pct, margin_60d_growth_pct,
                margin_netbuy_yi, chinext_turn_ma5_pct, chinext_turn_ma20_pct, days_since_peak_vol, days_since_low_vol,
                trend_score, margin_level_score, margin_growth_score, turnover_heat_score,
                composite_score, composite_ma5, composite_ma10, regime_state, transition_signal, pulse_hint, data_basis, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date) DO UPDATE SET
                chinext_close = EXCLUDED.chinext_close,
                chinext_ma60 = EXCLUDED.chinext_ma60,
                chinext_ma120 = EXCLUDED.chinext_ma120,
                chinext_dd_1y_pct = EXCLUDED.chinext_dd_1y_pct,
                margin_balance_yi = EXCLUDED.margin_balance_yi,
                margin_dd_pct = EXCLUDED.margin_dd_pct,
                margin_5d_growth_pct = EXCLUDED.margin_5d_growth_pct,
                margin_20d_growth_pct = EXCLUDED.margin_20d_growth_pct,
                margin_60d_growth_pct = EXCLUDED.margin_60d_growth_pct,
                margin_netbuy_yi = EXCLUDED.margin_netbuy_yi,
                chinext_turn_ma5_pct = EXCLUDED.chinext_turn_ma5_pct,
                chinext_turn_ma20_pct = EXCLUDED.chinext_turn_ma20_pct,
                days_since_peak_vol = EXCLUDED.days_since_peak_vol,
                days_since_low_vol = EXCLUDED.days_since_low_vol,
                trend_score = EXCLUDED.trend_score,
                margin_level_score = EXCLUDED.margin_level_score,
                margin_growth_score = EXCLUDED.margin_growth_score,
                turnover_heat_score = EXCLUDED.turnover_heat_score,
                composite_score = EXCLUDED.composite_score,
                composite_ma5 = EXCLUDED.composite_ma5,
                composite_ma10 = EXCLUDED.composite_ma10,
                regime_state = EXCLUDED.regime_state,
                transition_signal = EXCLUDED.transition_signal,
                pulse_hint = EXCLUDED.pulse_hint,
                data_basis = EXCLUDED.data_basis,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> ImportAshareTurnoverAsync(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "market-turnover-cycle", "ashare_turnover_cycle.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_ashare_turnover INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync("""
            COPY tmp_m (
                trade_date, sh_index_close, sh_amount_yi, sz_amount_yi, total_amount_yi, float_cap_yi,
                turnover_pct, turnover_ma5_pct, turnover_ma20_pct, percentile_5y_pct, vol_ratio_ma20,
                temp_state, sh_ma60, days_since_peak_vol, days_since_low_vol, cycle_signal
            ) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 15 || !TryDate(p[0], out var dt)) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                for (int c = 1; c <= 10; c++) WriteDec(w, p[c]);
                WriteStr(w, p[11]);
                WriteDec(w, p[12]);
                WriteInt(w, p[13]);
                WriteInt(w, p[14]);
                WriteStr(w, p.Length > 15 ? p[15] : null);
                count++;
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_ashare_turnover (
                trade_date, sh_index_close, sh_amount_yi, sz_amount_yi, total_amount_yi, float_cap_yi,
                turnover_pct, turnover_ma5_pct, turnover_ma20_pct, percentile_5y_pct, vol_ratio_ma20,
                temp_state, sh_ma60, days_since_peak_vol, days_since_low_vol, cycle_signal, updated_at
            )
            SELECT DISTINCT ON (trade_date)
                trade_date, sh_index_close, sh_amount_yi, sz_amount_yi, total_amount_yi, float_cap_yi,
                turnover_pct, turnover_ma5_pct, turnover_ma20_pct, percentile_5y_pct, vol_ratio_ma20,
                temp_state, sh_ma60, days_since_peak_vol, days_since_low_vol, cycle_signal, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date) DO UPDATE SET
                sh_index_close = EXCLUDED.sh_index_close,
                sh_amount_yi = EXCLUDED.sh_amount_yi,
                sz_amount_yi = EXCLUDED.sz_amount_yi,
                total_amount_yi = EXCLUDED.total_amount_yi,
                float_cap_yi = EXCLUDED.float_cap_yi,
                turnover_pct = EXCLUDED.turnover_pct,
                turnover_ma5_pct = EXCLUDED.turnover_ma5_pct,
                turnover_ma20_pct = EXCLUDED.turnover_ma20_pct,
                percentile_5y_pct = EXCLUDED.percentile_5y_pct,
                vol_ratio_ma20 = EXCLUDED.vol_ratio_ma20,
                temp_state = EXCLUDED.temp_state,
                sh_ma60 = EXCLUDED.sh_ma60,
                days_since_peak_vol = EXCLUDED.days_since_peak_vol,
                days_since_low_vol = EXCLUDED.days_since_low_vol,
                cycle_signal = EXCLUDED.cycle_signal,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> ImportChinextTurnoverAsync(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "chinext-turnover-cycle", "chinext_turnover_cycle.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_chinext_turnover INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync("""
            COPY tmp_m (
                trade_date, chinext_index_close, chinext_comp_close, amount_yi, float_cap_yi,
                turnover_pct, turnover_ma5_pct, turnover_ma20_pct, percentile_5y_pct, vol_ratio_ma20,
                temp_state, chinext_ma60, days_since_peak_vol, days_since_low_vol, cycle_signal
            ) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 14 || !TryDate(p[0], out var dt)) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                for (int c = 1; c <= 9; c++) WriteDec(w, p[c]);
                WriteStr(w, p[10]);
                WriteDec(w, p[11]);
                WriteInt(w, p[12]);
                WriteInt(w, p[13]);
                WriteStr(w, p.Length > 14 ? p[14] : null);
                count++;
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_chinext_turnover (
                trade_date, chinext_index_close, chinext_comp_close, amount_yi, float_cap_yi,
                turnover_pct, turnover_ma5_pct, turnover_ma20_pct, percentile_5y_pct, vol_ratio_ma20,
                temp_state, chinext_ma60, days_since_peak_vol, days_since_low_vol, cycle_signal, updated_at
            )
            SELECT DISTINCT ON (trade_date)
                trade_date, chinext_index_close, chinext_comp_close, amount_yi, float_cap_yi,
                turnover_pct, turnover_ma5_pct, turnover_ma20_pct, percentile_5y_pct, vol_ratio_ma20,
                temp_state, chinext_ma60, days_since_peak_vol, days_since_low_vol, cycle_signal, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date) DO UPDATE SET
                chinext_index_close = EXCLUDED.chinext_index_close,
                chinext_comp_close = EXCLUDED.chinext_comp_close,
                amount_yi = EXCLUDED.amount_yi,
                float_cap_yi = EXCLUDED.float_cap_yi,
                turnover_pct = EXCLUDED.turnover_pct,
                turnover_ma5_pct = EXCLUDED.turnover_ma5_pct,
                turnover_ma20_pct = EXCLUDED.turnover_ma20_pct,
                percentile_5y_pct = EXCLUDED.percentile_5y_pct,
                vol_ratio_ma20 = EXCLUDED.vol_ratio_ma20,
                temp_state = EXCLUDED.temp_state,
                chinext_ma60 = EXCLUDED.chinext_ma60,
                days_since_peak_vol = EXCLUDED.days_since_peak_vol,
                days_since_low_vol = EXCLUDED.days_since_low_vol,
                cycle_signal = EXCLUDED.cycle_signal,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> ImportMarginDrawdownAsync(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "margin-drawdown-speed", "margin_drawdown_speed.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_margin_drawdown INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync("""
            COPY tmp_m (
                trade_date, fin_balance_yi, max_balance_1y_yi, drawdown_1y_pct, drawdown_chg_20d_pp,
                chinext_close, sec_balance_yi, total_margin_yi, fin_netbuy_yi
            ) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 9 || !TryDate(p[0], out var dt)) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                for (int c = 1; c <= 8; c++) WriteDec(w, p[c]);
                count++;
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_margin_drawdown (
                trade_date, fin_balance_yi, max_balance_1y_yi, drawdown_1y_pct, drawdown_chg_20d_pp,
                chinext_close, sec_balance_yi, total_margin_yi, fin_netbuy_yi, updated_at
            )
            SELECT DISTINCT ON (trade_date)
                trade_date, fin_balance_yi, max_balance_1y_yi, drawdown_1y_pct, drawdown_chg_20d_pp,
                chinext_close, sec_balance_yi, total_margin_yi, fin_netbuy_yi, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date) DO UPDATE SET
                fin_balance_yi = EXCLUDED.fin_balance_yi,
                max_balance_1y_yi = EXCLUDED.max_balance_1y_yi,
                drawdown_1y_pct = EXCLUDED.drawdown_1y_pct,
                drawdown_chg_20d_pp = EXCLUDED.drawdown_chg_20d_pp,
                chinext_close = EXCLUDED.chinext_close,
                sec_balance_yi = EXCLUDED.sec_balance_yi,
                total_margin_yi = EXCLUDED.total_margin_yi,
                fin_netbuy_yi = EXCLUDED.fin_netbuy_yi,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> ImportTechVsDividendAsync(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "tech-vs-dividend-2026", "tech_vs_dividend_2026.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_tech_vs_dividend INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync("""
            COPY tmp_m (
                trade_date, star50_etf_close, chinext_etf_close, dividend_lowvol_close,
                growth_combo_ret_pct, dividend_ret_pct, spread_pp
            ) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 7 || !TryDate(p[0], out var dt)) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                for (int c = 1; c <= 6; c++) WriteDec(w, p[c]);
                count++;
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_tech_vs_dividend (
                trade_date, star50_etf_close, chinext_etf_close, dividend_lowvol_close,
                growth_combo_ret_pct, dividend_ret_pct, spread_pp, updated_at
            )
            SELECT DISTINCT ON (trade_date)
                trade_date, star50_etf_close, chinext_etf_close, dividend_lowvol_close,
                growth_combo_ret_pct, dividend_ret_pct, spread_pp, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date) DO UPDATE SET
                star50_etf_close = EXCLUDED.star50_etf_close,
                chinext_etf_close = EXCLUDED.chinext_etf_close,
                dividend_lowvol_close = EXCLUDED.dividend_lowvol_close,
                growth_combo_ret_pct = EXCLUDED.growth_combo_ret_pct,
                dividend_ret_pct = EXCLUDED.dividend_ret_pct,
                spread_pp = EXCLUDED.spread_pp,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> ImportIndustryMarginL2Async(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "margin-industry-report-project", "eastmoney_margin_l2_raw_since_2025.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_industry_margin_l2 INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync("""
            COPY tmp_m (trade_date, board_code, board_name, fin_netbuy_amt, fin_balance, l1_industry) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 6 || !TryDate(p[0], out var dt) || string.IsNullOrWhiteSpace(p[1])) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                await w.WriteAsync(p[1].Trim(), NpgsqlDbType.Varchar, ct);
                WriteStr(w, p[2]);
                WriteDec(w, p[3]);
                WriteDec(w, p[4]);
                WriteStr(w, p[5]);
                count++;
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_industry_margin_l2 (trade_date, board_code, board_name, fin_netbuy_amt, fin_balance, l1_industry, updated_at)
            SELECT DISTINCT ON (trade_date, board_code)
                trade_date, board_code, board_name, fin_netbuy_amt, fin_balance, l1_industry, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date, board_code) DO UPDATE SET
                board_name = EXCLUDED.board_name,
                fin_netbuy_amt = EXCLUDED.fin_netbuy_amt,
                fin_balance = EXCLUDED.fin_balance,
                l1_industry = EXCLUDED.l1_industry,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> ImportIndustryMarginL1Async(CancellationToken ct)
    {
        string path = Path.Combine(_repoRoot, "outputs", "margin-industry-report-project", "sw_l1_margin_netbuy_cumulative_since_2025.csv");
        if (!File.Exists(path)) return 0;

        var lines = ReadCsvLines(path);
        if (lines.Count <= 1) return 0;

        string[] headers = lines[0].Split(',');
        if (headers.Length < 2) return 0;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, "CREATE TEMP TABLE tmp_m (LIKE macro_industry_margin_l1 INCLUDING DEFAULTS) ON COMMIT DROP;", ct);

        int count = 0;
        await using (var w = await conn.BeginBinaryImportAsync(
            "COPY tmp_m (trade_date, industry_l1, cumulative_netbuy_yi) FROM STDIN (FORMAT BINARY)", ct))
        {
            for (int i = 1; i < lines.Count; i++)
            {
                var p = lines[i].Split(',');
                if (p.Length < 2 || !TryDate(p[0], out var dt)) continue;
                int maxCol = Math.Min(headers.Length, p.Length);
                for (int c = 1; c < maxCol; c++)
                {
                    string ind = headers[c].Trim();
                    if (string.IsNullOrEmpty(ind)) continue;
                    await w.StartRowAsync(ct);
                    await w.WriteAsync(dt, NpgsqlDbType.Date, ct);
                    await w.WriteAsync(ind, NpgsqlDbType.Varchar, ct);
                    WriteDec(w, p[c]);
                    count++;
                }
            }
            await w.CompleteAsync(ct);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO macro_industry_margin_l1 (trade_date, industry_l1, cumulative_netbuy_yi, updated_at)
            SELECT DISTINCT ON (trade_date, industry_l1)
                trade_date, industry_l1, cumulative_netbuy_yi, NOW()
            FROM tmp_m
            ON CONFLICT (trade_date, industry_l1) DO UPDATE SET
                cumulative_netbuy_yi = EXCLUDED.cumulative_netbuy_yi,
                updated_at = NOW();
            """, ct);

        await tx.CommitAsync(ct);
        return count;
    }

    private async Task RunProcessAsync(string fileName, string arguments, Action<string, string>? onLog, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = _repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var outTask = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
                if (!string.IsNullOrWhiteSpace(line))
                    onLog?.Invoke("INFO", line.Trim());
        }, ct);

        var errLines = new List<string>();
        var errTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync(ct) is { } line)
                if (!string.IsNullOrWhiteSpace(line))
                {
                    errLines.Add(line.Trim());
                    onLog?.Invoke("WARN", line.Trim());
                }
        }, ct);

        await proc.WaitForExitAsync(ct);
        await Task.WhenAll(outTask, errTask);

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"MarketCharts 执行失败 (ExitCode={proc.ExitCode}): {string.Join(" | ", errLines.TakeLast(3))}");
    }

    private static List<string> ReadCsvLines(string path)
    {
        var list = new List<string>();
        bool first = true;
        foreach (string raw in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            list.Add(first ? raw.TrimStart('\uFEFF') : raw);
            first = false;
        }
        return list;
    }

    private static async Task ExecAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static bool TryDate(string s, out DateOnly d) =>
        DateOnly.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

    private static void WriteDec(NpgsqlBinaryImporter w, string? s)
    {
        if (!string.IsNullOrWhiteSpace(s) && decimal.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
            w.Write(v, NpgsqlDbType.Numeric);
        else
            w.WriteNull();
    }

    private static void WriteInt(NpgsqlBinaryImporter w, string? s)
    {
        if (!string.IsNullOrWhiteSpace(s) && int.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
            w.Write(v, NpgsqlDbType.Integer);
        else
            w.WriteNull();
    }

    private static void WriteStr(NpgsqlBinaryImporter w, string? s)
    {
        if (!string.IsNullOrWhiteSpace(s))
            w.Write(s.Trim(), NpgsqlDbType.Varchar);
        else
            w.WriteNull();
    }
}
