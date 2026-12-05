using System.Diagnostics;
using System.Globalization;
using Npgsql;
using StockScreener.Models;

namespace StockScreener.Services;

public sealed class ScreenerService
{
    private readonly DatabaseService _db;

    public ScreenerService(DatabaseService db) => _db = db;

    public async Task<ScreenerResponse> ScreenAsync(ScreenerQuery q, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await using var conn = await _db.OpenConnectionAsync(ct);

        // 1. Load stocks metadata
        var stocks = new Dictionary<string, StockInfo>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, symbol, exchange, board, name, industry, list_date, is_st, is_active,
                   latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb
            FROM stocks
            WHERE is_active = TRUE
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                var s = ReadStock(rdr);
                stocks[s.Secucode] = s;
            }
        }

        if (stocks.Count == 0)
            return new ScreenerResponse(null, 0, 0, sw.Elapsed.TotalMilliseconds, []);

        // 2. Find latest 7 distinct market trade_dates in daily_bars (descending: [0] = latest trading day)
        var recentMarketDates = new List<DateOnly>(7);
        await using (var cmd = new NpgsqlCommand("SELECT DISTINCT trade_date FROM daily_bars ORDER BY trade_date DESC LIMIT 7", conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
                recentMarketDates.Add(rdr.GetFieldValue<DateOnly>(0));
        }

        DateOnly? asOfDate = recentMarketDates.Count > 0 ? recentMarketDates[0] : null;
        if (asOfDate is null)
            return new ScreenerResponse(null, stocks.Count, 0, sw.Elapsed.TotalMilliseconds, []);

        // 3. Load TTM dividends (implemented in (asOfDate - 365d, asOfDate], deduplicated by report period type)
        //    plus latest pending dividend plan (unimplemented)
        var ttmDivMap = await LoadTtmDividendsAsync(conn, asOfDate.Value, ct);
        var pendingPlanMap = await LoadLatestPendingPlansAsync(conn, asOfDate.Value, ct);

        // 4. Load latest financial report per stock + 20-day SW L1 industry margin inflow rankings from PG 19
        var latestFinMap = await LoadLatestFinancialsAsync(conn, ct);
        var industryMarginMap = await LoadIndustryMargin20dMapAsync(conn, ct);

        // 5. Stream recent daily_bars (enough for 500-day high + MA60 + 20-day slope => ~2.3 years)
        int lookbackCalendarDays = q.HighLookbackDays > 300 ? 900 : 520;
        var cutoffDate = asOfDate.Value.AddDays(-lookbackCalendarDays);

        var boardFilter = q.Boards is { Length: > 0 } ? new HashSet<string>(q.Boards, StringComparer.OrdinalIgnoreCase) : null;
        string? search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim();

        var barGroups = new Dictionary<string, List<(DateOnly Date, double CloseRaw, double AdjFactor, long Vol)>>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, trade_date, close_raw, adj_factor, volume_shares
            FROM daily_bars
            WHERE trade_date >= @cutoff
            ORDER BY secucode, trade_date ASC
            """, conn) { CommandTimeout = 120 })
        {
            cmd.Parameters.AddWithValue("cutoff", cutoffDate);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                string secu = rdr.GetString(0);
                if (!stocks.TryGetValue(secu, out var st)) continue;
                if (boardFilter is not null && !boardFilter.Contains(st.Board)) continue;
                if (q.ExcludeSt && st.IsSt) continue;
                if (search is not null
                    && !st.Symbol.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !st.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !(st.Industry?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;

                if (!barGroups.TryGetValue(secu, out var list))
                {
                    list = new List<(DateOnly, double, double, long)>(300);
                    barGroups[secu] = list;
                }
                list.Add((rdr.GetFieldValue<DateOnly>(1), (double)rdr.GetDecimal(2), rdr.GetDouble(3), rdr.GetInt64(4)));
            }
        }

        // 6. Compute MA60 bottom breakout + TTM dividend yield + financial safety filters
        int? signalWindowDays = q.BreakoutMode switch
        {
            "ANY_WITHIN_ND" => Math.Clamp(q.SignalLookbackDays, 1, 7),
            "TODAY" => 1,
            "RECENT_3D" => 3,
            "RECENT_5D" => 5,
            _ => null
        };

        var matched = new List<ScreenerRow>();
        foreach (var (secu, bars) in barGroups)
        {
            var stock = stocks[secu];
            var ttmDiv = ttmDivMap.GetValueOrDefault(secu);
            var pending = pendingPlanMap.GetValueOrDefault(secu);
            var fin = latestFinMap.GetValueOrDefault(secu);

            if (signalWindowDays.HasValue)
            {
                var row = BuildScreenerRowForSignalWindow(stock, bars, q, signalWindowDays.Value, recentMarketDates, ttmDiv, pending, fin);
                if (row is not null) matched.Add(AttachIndustryMargin(row, industryMarginMap));
            }
            else
            {
                var row = BuildScreenerRow(stock, bars, q.HighLookbackDays, ttmDiv, pending, fin);
                if (row is not null && PassesFilters(row, q))
                    matched.Add(AttachIndustryMargin(row, industryMarginMap));
            }
        }

        // 7. Sort & slice
        IOrderedEnumerable<ScreenerRow> ordered = q.SortBy switch
        {
            "triggerDate" => matched.OrderBy(r => r.DaysSinceBreak ?? 999).ThenByDescending(r => r.TtmDividendYieldPct ?? -1),
            "drawdown" => q.SortDesc ? matched.OrderByDescending(r => r.DrawdownFromHighPct ?? -999) : matched.OrderBy(r => r.DrawdownFromHighPct ?? 999),
            "aboveMa60" => q.SortDesc ? matched.OrderByDescending(r => r.AboveMa60Pct ?? -999) : matched.OrderBy(r => r.AboveMa60Pct ?? 999),
            "daysBelow" => q.SortDesc ? matched.OrderByDescending(r => r.DaysBelowBeforeBreak) : matched.OrderBy(r => r.DaysBelowBeforeBreak),
            "volRatio" => q.SortDesc ? matched.OrderByDescending(r => r.VolRatio5d ?? -999) : matched.OrderBy(r => r.VolRatio5d ?? 999),
            "cap" => q.SortDesc ? matched.OrderByDescending(r => r.TotalCapYi ?? -1) : matched.OrderBy(r => r.TotalCapYi ?? 999999),
            "cashShort" => q.SortDesc ? matched.OrderByDescending(r => r.CashToShortDebt ?? -1) : matched.OrderBy(r => r.CashToShortDebt ?? 999999),
            "fcf" => q.SortDesc ? matched.OrderByDescending(r => r.FreeCashFlowYi ?? -999999) : matched.OrderBy(r => r.FreeCashFlowYi ?? 999999),
            "roe" => q.SortDesc ? matched.OrderByDescending(r => r.RoeDeductPct ?? -999) : matched.OrderBy(r => r.RoeDeductPct ?? 999),
            _ => q.SortDesc ? matched.OrderByDescending(r => r.TtmDividendYieldPct ?? -1) : matched.OrderBy(r => r.TtmDividendYieldPct ?? 999)
        };

        int limit = Math.Clamp(q.Limit, 10, 1000);
        return new ScreenerResponse(asOfDate, barGroups.Count, matched.Count, Math.Round(sw.Elapsed.TotalMilliseconds, 1), ordered.Take(limit).ToList());
    }

    /// <summary>
    /// 极速单趟 SOP 扫池：仅从 PG 19 读取一次日线与财报，内存单循环同时产出 C2 / C3 / C5 / C1 / C2∩C3 五个优先级池（耗时从 ~5.2s 压缩至 ~1s）。
    /// </summary>
    public async Task<(List<SopPoolResult> Pools, double ElapsedMs)> ScanSopPoolsAsync(
        int lookbackDays,
        CancellationToken ct = default,
        MacroRegimeBadge? macroGate = null)
    {
        int winDays = Math.Clamp(lookbackDays, 1, 7);
        var sw = Stopwatch.StartNew();
        await using var conn = await _db.OpenConnectionAsync(ct);

        var stocks = new Dictionary<string, StockInfo>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, symbol, exchange, board, name, industry, list_date, is_st, is_active,
                   latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb
            FROM stocks
            WHERE is_active = TRUE AND is_st = FALSE
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                var s = ReadStock(rdr);
                stocks[s.Secucode] = s;
            }
        }

        var recentMarketDates = new List<DateOnly>(7);
        await using (var cmd = new NpgsqlCommand("SELECT DISTINCT trade_date FROM daily_bars ORDER BY trade_date DESC LIMIT 7", conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
                recentMarketDates.Add(rdr.GetFieldValue<DateOnly>(0));
        }

        if (stocks.Count == 0 || recentMarketDates.Count == 0)
            return ([], Math.Round(sw.Elapsed.TotalMilliseconds, 1));

        var asOfDate = recentMarketDates[0];
        var ttmDivMap = await LoadTtmDividendsAsync(conn, asOfDate, ct);
        var pendingPlanMap = await LoadLatestPendingPlansAsync(conn, asOfDate, ct);
        var latestFinMap = await LoadLatestFinancialsAsync(conn, ct);
        var industryMarginMap = await LoadIndustryMargin20dMapAsync(conn, ct);

        var cutoffDate = asOfDate.AddDays(-520);
        var barGroups = new Dictionary<string, List<(DateOnly Date, double CloseRaw, double AdjFactor, long Vol)>>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, trade_date, close_raw, adj_factor, volume_shares
            FROM daily_bars
            WHERE trade_date >= @cutoff
            ORDER BY secucode, trade_date ASC
            """, conn) { CommandTimeout = 120 })
        {
            cmd.Parameters.AddWithValue("cutoff", cutoffDate);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                string secu = rdr.GetString(0);
                if (!stocks.ContainsKey(secu)) continue;
                if (!barGroups.TryGetValue(secu, out var list))
                {
                    list = new List<(DateOnly, double, double, long)>(300);
                    barGroups[secu] = list;
                }
                list.Add((rdr.GetFieldValue<DateOnly>(1), (double)rdr.GetDecimal(2), rdr.GetDouble(3), rdr.GetInt64(4)));
            }
        }

        string[] nonStar = ["SH_MAIN", "SZ_MAIN", "CHINEXT", "BSE"];
        string[] allBoards = ["SH_MAIN", "STAR", "SZ_MAIN", "CHINEXT", "BSE"];

        var qC2 = new ScreenerQuery(nonStar, "ANY_WITHIN_ND", 20, 250, 20, 5, null, -4, 0, 2.5, true, true, false, false, true, null, null, "triggerDate", true, 50, winDays);
        var qC3 = new ScreenerQuery(nonStar, "ANY_WITHIN_ND", 20, 250, 20, 5, null, null, 0, 2.0, true, false, false, true, true, null, null, "triggerDate", true, 50, winDays);
        var qC5 = new ScreenerQuery(nonStar, "ANY_WITHIN_ND", 0, 250, 20, 5, null, null, 0, 2.0, true, true, false, false, true, null, null, "triggerDate", true, 50, winDays);
        var qC1 = new ScreenerQuery(allBoards, "ANY_WITHIN_ND", 0, 250, 20, 5, null, -3, 0, 0, true, false, false, false, false, null, null, "triggerDate", true, 40, winDays);

        var c2List = new List<ScreenerRow>();
        var c3List = new List<ScreenerRow>();
        var c5List = new List<ScreenerRow>();
        var c1List = new List<ScreenerRow>();

        foreach (var (secu, bars) in barGroups)
        {
            var st = stocks[secu];
            var ttm = ttmDivMap.GetValueOrDefault(secu);
            var pend = pendingPlanMap.GetValueOrDefault(secu);
            var fin = latestFinMap.GetValueOrDefault(secu);

            var r1 = BuildScreenerRowForSignalWindow(st, bars, qC1, winDays, recentMarketDates, ttm, pend, fin);
            if (r1 is not null) c1List.Add(AttachIndustryMargin(r1, industryMarginMap));

            if (st.Board == "STAR") continue;

            var r2 = BuildScreenerRowForSignalWindow(st, bars, qC2, winDays, recentMarketDates, ttm, pend, fin);
            if (r2 is not null) c2List.Add(AttachIndustryMargin(r2, industryMarginMap));

            var r3 = BuildScreenerRowForSignalWindow(st, bars, qC3, winDays, recentMarketDates, ttm, pend, fin);
            if (r3 is not null) c3List.Add(AttachIndustryMargin(r3, industryMarginMap));

            var r5 = BuildScreenerRowForSignalWindow(st, bars, qC5, winDays, recentMarketDates, ttm, pend, fin);
            if (r5 is not null) c5List.Add(AttachIndustryMargin(r5, industryMarginMap));
        }

        static List<ScreenerRow> SortPool(List<ScreenerRow> src, int take) =>
            src.OrderBy(r => r.DaysSinceBreak ?? 999)
               .ThenByDescending(r => r.TtmDividendYieldPct ?? -1)
               .Take(take).ToList();

        var c2Sorted = SortPool(c2List, 50);
        var c3Sorted = SortPool(c3List, 50);
        var c5Sorted = SortPool(c5List, 50);
        var c1Sorted = SortPool(c1List, 40);

        var c3Set = new HashSet<string>(c3List.Select(r => r.Secucode), StringComparer.OrdinalIgnoreCase);
        var bothRows = SortPool(c2List.Where(r => c3Set.Contains(r.Secucode)).ToList(), 50);

        bool isIce = macroGate?.GateStatus == "GREEN_ICE";
        bool isRed = macroGate?.GateStatus == "RED_OVERHEAT";
        bool isAmber = macroGate?.GateStatus == "AMBER_WATCH";

        var pools = new List<SopPoolResult>();
        if (isIce)
        {
            pools.Add(new("C5", "🎯 C5 地量高息狙击（地量冰点首选）", "全A换手MA20≤1.4% 冰点重击炮 · 实证60日胜率69.2% / 盈亏比5.55", 1, true, c5List.Count, c5Sorted));
            pools.Add(new("C2_C3", "⭐ C2 ∩ C3 双料交集（最高质量核心池）", "同时满足自由现金流>0 + 净现金>0 + TTM≥2.5% + MA60走平", 2, true, bothRows.Count, bothRows));
            pools.Add(new("C2", "🏆 C2 高息排雷主力", "实证60日胜率68.4% / 盈亏比4.89 · 侧重当期造血现金奶牛", 3, true, c2List.Count, c2Sorted));
            pools.Add(new("C3", "🛡️ C3 净现金盾牌", "实证60日胜率64.8% / 盈亏比4.13 · 捞回高净现金消费/制造龙头", 4, true, c3List.Count, c3Sorted));
            pools.Add(new("C1", "📈 C1 宽池形态守门（含科创板）", "纯技术+宏观 · 专门捕捉低分红科创/成长股底部反转", 5, true, c1List.Count, c1Sorted));
        }
        else
        {
            pools.Add(new("C2_C3", "⭐ C2 ∩ C3 双料交集（最高优先级）", "同时满足自由现金流>0 + 净现金>0 + TTM≥2.5% + MA60走平", 1, !isRed, bothRows.Count, bothRows));
            pools.Add(new("C2", "🏆 C2 高息排雷主力", "实证60日胜率68.4% / 盈亏比4.89 · 水电/能源/重资产现金奶牛", 2, !isRed, c2List.Count, c2Sorted));
            pools.Add(new("C3", "🛡️ C3 净现金盾牌", "实证60日胜率64.8% / 盈亏比4.13 · 高净现金消费/制造龙头（信号多3x）", 3, !isRed && !isAmber, c3List.Count, c3Sorted));
            pools.Add(new("C1", "📈 C1 宽池形态守门（含科创板）", "实证60日胜率60.6% · 捕捉低分红科创/成长股右侧反转", 4, !isRed && !isAmber, c1List.Count, c1Sorted));
            pools.Add(new("C5", "🎯 C5 地量高息狙击（冰点备用）", "仅当大盘进入全A换手MA20≤1.4%地量冰点时重仓启用", 5, false, c5List.Count, c5Sorted));
        }

        sw.Stop();
        return (pools, Math.Round(sw.Elapsed.TotalMilliseconds, 1));
    }

    private sealed record IndustryMarginSignal(double Delta20dYi, int Rank, string Tag);

    private static readonly Dictionary<string, string[]> StockToSwL1Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["互联网"] = ["传媒"],
        ["文化传媒"] = ["传媒"],
        ["交运设备"] = ["汽车"],
        ["摩托车及其他"] = ["汽车"],
        ["交通运输"] = ["交通运输"],
        ["休闲、生活及专业服务"] = ["社会服务"],
        ["信息技术"] = ["计算机"],
        ["公用事业"] = ["公用事业"],
        ["农林牧渔"] = ["农林牧渔"],
        ["化石能源"] = ["石油石化", "煤炭"],
        ["医药生物"] = ["医药生物"],
        ["商贸零售"] = ["商贸零售"],
        ["国防与装备"] = ["国防军工"],
        ["基础化工"] = ["基础化工"],
        ["家电"] = ["家用电器"],
        ["建材"] = ["建筑材料"],
        ["建筑"] = ["建筑装饰"],
        ["房地产"] = ["房地产"],
        ["有色金属"] = ["有色金属"],
        ["机械设备"] = ["机械设备"],
        ["电子设备"] = ["电子"],
        ["电气设备"] = ["电力设备"],
        ["纺织服装"] = ["纺织服饰"],
        ["综合"] = ["综合"],
        ["轻工制造"] = ["轻工制造"],
        ["金融"] = ["银行", "非银金融"],
        ["钢铁"] = ["钢铁"],
        ["食品饮料"] = ["食品饮料"]
    };

    private static async Task<Dictionary<string, IndustryMarginSignal>> LoadIndustryMargin20dMapAsync(
        NpgsqlConnection conn, CancellationToken ct)
    {
        var result = new Dictionary<string, IndustryMarginSignal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dates = new List<DateOnly>(25);
            await using (var cmd = new NpgsqlCommand(
                "SELECT DISTINCT trade_date FROM macro_industry_margin_l1 ORDER BY trade_date DESC LIMIT 21", conn))
            await using (var rdr = await cmd.ExecuteReaderAsync(ct))
            {
                while (await rdr.ReadAsync(ct))
                    dates.Add(rdr.GetFieldValue<DateOnly>(0));
            }
            if (dates.Count < 2) return result;

            var latestDate = dates[0];
            var baseDate = dates[^1];

            var latestVals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var baseVals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = new NpgsqlCommand("""
                SELECT trade_date, industry_l1, cumulative_netbuy_yi
                FROM macro_industry_margin_l1
                WHERE trade_date IN (@d1, @d2) AND industry_l1 <> 'ETF及非个股'
                """, conn))
            {
                cmd.Parameters.AddWithValue("d1", latestDate);
                cmd.Parameters.AddWithValue("d2", baseDate);
                await using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                {
                    if (rdr.IsDBNull(2)) continue;
                    var dt = rdr.GetFieldValue<DateOnly>(0);
                    string ind = rdr.GetString(1);
                    double v = (double)rdr.GetDecimal(2);
                    if (dt == latestDate) latestVals[ind] = v;
                    else baseVals[ind] = v;
                }
            }

            var deltas = latestVals
                .Select(kv => (Industry: kv.Key, Delta: Math.Round(kv.Value - baseVals.GetValueOrDefault(kv.Key, kv.Value), 2)))
                .OrderByDescending(x => x.Delta)
                .ToList();

            int total = deltas.Count;
            for (int i = 0; i < total; i++)
            {
                int rank = i + 1;
                var (ind, d) = deltas[i];
                string tag = rank <= 5 && d > 0 ? $"🔥 融资流入#{rank} (+{d:F1}亿)"
                    : rank > total - 5 && d < 0 ? $"❄️ 融资流出#{rank} ({d:F1}亿)"
                    : d >= 0 ? $"📈 融资+{d:F1}亿 (#{rank})"
                    : $"📉 融资{d:F1}亿 (#{rank})";
                result[ind] = new IndustryMarginSignal(d, rank, tag);
            }
        }
        catch
        {
            // Ignore if macro_industry_margin_l1 not yet populated
        }
        return result;
    }

    private static ScreenerRow AttachIndustryMargin(ScreenerRow row, Dictionary<string, IndustryMarginSignal> map)
    {
        if (string.IsNullOrWhiteSpace(row.Industry) || map.Count == 0)
            return row;

        if (map.TryGetValue(row.Industry, out var direct))
            return row with { IndustryMarginDelta20dYi = direct.Delta20dYi, IndustryMarginRank = direct.Rank, IndustryMarginTag = direct.Tag };

        if (StockToSwL1Map.TryGetValue(row.Industry, out var mapped) && mapped.Length > 0)
        {
            var hits = mapped.Where(map.ContainsKey).Select(k => map[k]).ToList();
            if (hits.Count == 1)
                return row with { IndustryMarginDelta20dYi = hits[0].Delta20dYi, IndustryMarginRank = hits[0].Rank, IndustryMarginTag = hits[0].Tag };
            if (hits.Count > 1)
            {
                double sumDelta = Math.Round(hits.Sum(h => h.Delta20dYi), 2);
                int bestRank = hits.Min(h => h.Rank);
                string tag = sumDelta >= 0 ? $"📈 行业融资+{sumDelta:F1}亿" : $"📉 行业融资{sumDelta:F1}亿";
                return row with { IndustryMarginDelta20dYi = sumDelta, IndustryMarginRank = bestRank, IndustryMarginTag = tag };
            }
        }

        return row;
    }

    public async Task<StockDetailResponse?> GetStockDetailAsync(string secucode, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);

        StockInfo? stock = null;
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, symbol, exchange, board, name, industry, list_date, is_st, is_active,
                   latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb
            FROM stocks
            WHERE secucode = @s OR symbol = @s
            LIMIT 1
            """, conn))
        {
            cmd.Parameters.AddWithValue("s", secucode.Trim().ToUpperInvariant());
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
                stock = ReadStock(rdr);
        }

        if (stock is null) return null;

        // Daily bars (full 5Y)
        var rawBars = new List<(DateOnly Date, double O, double H, double L, double C, double Adj, long Vol)>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT trade_date, open_raw, high_raw, low_raw, close_raw, adj_factor, volume_shares
            FROM daily_bars
            WHERE secucode = @s
            ORDER BY trade_date ASC
            """, conn))
        {
            cmd.Parameters.AddWithValue("s", stock.Secucode);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                rawBars.Add((
                    rdr.GetFieldValue<DateOnly>(0),
                    (double)rdr.GetDecimal(1),
                    (double)rdr.GetDecimal(2),
                    (double)rdr.GetDecimal(3),
                    (double)rdr.GetDecimal(4),
                    rdr.GetDouble(5),
                    rdr.GetInt64(6)
                ));
            }
        }

        // Convert to QFQ (forward-adjusted to latest adj_factor) for natural chart reading + MA60
        double latestAdj = rawBars.Count > 0 ? rawBars[^1].Adj : 1.0;
        var chartPoints = new List<StockChartPoint>(rawBars.Count);
        double rollingSum = 0;
        var qfqCloses = new double[rawBars.Count];
        for (int i = 0; i < rawBars.Count; i++)
        {
            var b = rawBars[i];
            double scale = latestAdj > 0 ? b.Adj / latestAdj : 1.0;
            double cQfq = Math.Round(b.C * scale, 2);
            qfqCloses[i] = cQfq;
            rollingSum += cQfq;
            if (i >= 60) rollingSum -= qfqCloses[i - 60];
            double? ma60 = i >= 59 ? Math.Round(rollingSum / 60.0, 2) : null;
            chartPoints.Add(new StockChartPoint(
                b.Date.ToString("yyyy-MM-dd"),
                Math.Round(b.O * scale, 2),
                Math.Round(b.H * scale, 2),
                Math.Round(b.L * scale, 2),
                cQfq,
                b.Vol,
                ma60,
                b.C));
        }

        // Dividends (all)
        var divs = new List<DividendRecord>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, report_date, notice_date, plan_notice_date, equity_record_date, ex_dividend_date,
                   assign_progress, pretax_cash_per10, bonus_share_per10, transfer_share_per10,
                   base_total_shares, total_cash_yuan, plan_profile
            FROM dividends
            WHERE secucode = @s
            ORDER BY COALESCE(ex_dividend_date, report_date) DESC
            LIMIT 30
            """, conn))
        {
            cmd.Parameters.AddWithValue("s", stock.Secucode);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                divs.Add(new DividendRecord(
                    rdr.GetString(0),
                    rdr.GetFieldValue<DateOnly>(1),
                    rdr.IsDBNull(2) ? null : rdr.GetFieldValue<DateOnly>(2),
                    rdr.IsDBNull(3) ? null : rdr.GetFieldValue<DateOnly>(3),
                    rdr.IsDBNull(4) ? null : rdr.GetFieldValue<DateOnly>(4),
                    rdr.IsDBNull(5) ? null : rdr.GetFieldValue<DateOnly>(5),
                    rdr.GetString(6),
                    rdr.IsDBNull(7) ? 0m : rdr.GetDecimal(7),
                    rdr.IsDBNull(8) ? 0m : rdr.GetDecimal(8),
                    rdr.IsDBNull(9) ? 0m : rdr.GetDecimal(9),
                    rdr.IsDBNull(10) ? null : rdr.GetInt64(10),
                    rdr.IsDBNull(11) ? null : rdr.GetDecimal(11),
                    rdr.IsDBNull(12) ? null : rdr.GetString(12)
                ));
            }
        }

        // Financials (latest 12 quarters)
        var fins = new List<FinancialRecord>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, report_date, notice_date, update_date,
                   total_revenue_yuan, revenue_yoy_pct, parent_netprofit_yuan, netprofit_yoy_pct,
                   deduct_netprofit_yuan, deduct_netprofit_yoy_pct, basic_eps, deduct_eps, bps,
                   roe_weighted_pct, roe_deduct_pct, gross_margin_pct, net_margin_pct, interest_coverage_ratio,
                   ocf_per_share, netcash_operate_yuan, capex_yuan, free_cash_flow_yuan, netcash_invest_yuan, netcash_finance_yuan,
                   total_assets_yuan, total_liabilities_yuan, total_equity_yuan, debt_to_asset_pct,
                   monetary_funds_yuan, trade_finasset_yuan, short_loan_yuan, noncurrent_liab_1y_yuan,
                   long_loan_yuan, bond_payable_yuan, lease_liab_yuan, interest_bearing_debt_yuan,
                   net_cash_yuan, cash_to_short_debt, goodwill_yuan, accounts_rece_yuan,
                   inventory_yuan, unassigned_profit_yuan, total_shares
            FROM financials
            WHERE secucode = @s
            ORDER BY report_date DESC
            LIMIT 12
            """, conn))
        {
            cmd.Parameters.AddWithValue("s", stock.Secucode);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
                fins.Add(ReadFinancial(rdr));
        }

        ScreenerRow? metrics = null;
        if (rawBars.Count > 0)
        {
            var asOf = rawBars[^1].Date;
            var ttmMap = await LoadTtmDividendsAsync(conn, asOf, ct, stock.Secucode);
            var pendMap = await LoadLatestPendingPlansAsync(conn, asOf, ct, stock.Secucode);
            var barTuples = rawBars.Select(b => (b.Date, b.C, b.Adj, b.Vol)).ToList();
            metrics = BuildScreenerRow(stock, barTuples, 250, ttmMap.GetValueOrDefault(stock.Secucode),
                pendMap.GetValueOrDefault(stock.Secucode), fins.FirstOrDefault());
        }

        return new StockDetailResponse(stock, metrics, chartPoints, divs, fins);
    }

    public static MacroRegimeBadge ReadMacroRegimeBadge(string repoRoot)
    {
        try
        {
            string? regDate = null, state = null, signal = null, pulse = null;
            double? score = null, scoreMa5 = null;
            bool hasRegime = false;

            string csvPath = Path.Combine(repoRoot, "outputs", "regime-score", "chinext_regime_score.csv");
            if (File.Exists(csvPath))
            {
                var (hdr, last) = ReadCsvHeaderAndLast(csvPath);
                if (hdr is not null && last is not null)
                {
                    regDate = GetCsvCol(hdr, last, "日期");
                    score = ParseDouble(GetCsvCol(hdr, last, "综合景气分"));
                    scoreMa5 = ParseDouble(GetCsvCol(hdr, last, "景气分5日均"));
                    state = GetCsvCol(hdr, last, "牛熊状态");
                    signal = GetCsvCol(hdr, last, "转换信号");
                    pulse = GetCsvCol(hdr, last, "脉冲提示");
                    hasRegime = score.HasValue;
                }
            }

            string? turnDate = null;
            double? turnMa20 = null;
            string turnPath = Path.Combine(repoRoot, "outputs", "market-turnover-cycle", "ashare_turnover_cycle.csv");
            if (File.Exists(turnPath))
            {
                var (hdr, last) = ReadCsvHeaderAndLast(turnPath);
                if (hdr is not null && last is not null)
                {
                    turnDate = GetCsvCol(hdr, last, "日期");
                    turnMa20 = ParseDouble(GetCsvCol(hdr, last, "换手率MA20_百分比"));
                }
            }

            if (!hasRegime && !turnMa20.HasValue)
                return new MacroRegimeBadge(false, null, null, null, null, null, null, null, null, "UNKNOWN", "无宏观数据", "未检测到原牛熊看板 CSV");

            return BuildMacroGateBadge(regDate, score, scoreMa5, state, signal, pulse, turnDate, turnMa20);
        }
        catch
        {
            return new MacroRegimeBadge(false, null, null, null, null, null, null, null, null, "UNKNOWN", "读取失败", "");
        }
    }

    public static MacroRegimeBadge BuildMacroGateBadge(
        string? regDate, double? score, double? scoreMa5, string? state, string? signal, string? pulse,
        string? turnDate, double? turnMa20)
    {
        // Compute empirically verified Anti-Overheat Gate (from 6,038-event backtest)
        string gateStatus, gateLabel, gateDetail;
        if ((turnMa20 is > 2.2) || (score is >= 60))
        {
            gateStatus = "RED_OVERHEAT";
            gateLabel = "🔴 过热禁买区";
            gateDetail = $"全A换手MA20={turnMa20?.ToString("F2") ?? "-"}%（阈值≤2.2%），景气分={score?.ToString("F1") ?? "-"}（阈值<55~60）。历史实证过热期MA60滞涨突破60日胜率仅25%~35%，建议暂停新开仓。";
        }
        else if (score is >= 55)
        {
            gateStatus = "AMBER_WATCH";
            gateLabel = "🟡 景气偏高·谨慎";
            gateDetail = $"景气分={score:F1}（处于55~60过渡区），全A换手MA20={turnMa20?.ToString("F2") ?? "-"}%。仅建议精选C2极高息低估标的并严控仓位。";
        }
        else if ((turnMa20 is <= 1.4) && (score is null or < 50))
        {
            gateStatus = "GREEN_ICE";
            gateLabel = "🟢 地量冰点·重击区";
            gateDetail = $"全A换手MA20={turnMa20:F2}%（≤1.4%地量区）且景气分={score?.ToString("F1") ?? "-"}（<50）。历史实证适用 C5/C2/C3 狙击模型，60日胜率65%~72%。";
        }
        else
        {
            gateStatus = "GREEN_OK";
            gateLabel = "🟢 闸门绿灯·允许开仓";
            gateDetail = $"全A换手MA20={turnMa20?.ToString("F2") ?? "-"}%（≤2.2%）且景气分={score?.ToString("F1") ?? "-"}（<55），非过热区间。适用 C2 高息排雷主力 / C3 净现金盾牌 / C1 宽池守门。";
        }

        return new MacroRegimeBadge(true, regDate, score, scoreMa5, state, signal, pulse, turnDate, turnMa20, gateStatus, gateLabel, gateDetail);
    }

    private static (string[]? Header, string[]? Last) ReadCsvHeaderAndLast(string path)
    {
        string? header = null, last = null;
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            header ??= line.TrimStart('\uFEFF');
            last = line;
        }
        if (header is null || last is null || last == header) return (null, null);
        return (header.Split(','), last.Split(','));
    }

    private static string? GetCsvCol(string[] cols, string[] vals, string name)
    {
        int idx = Array.IndexOf(cols, name);
        return idx >= 0 && idx < vals.Length && !string.IsNullOrWhiteSpace(vals[idx]) ? vals[idx].Trim() : null;
    }

    private static double? ParseDouble(string? s) =>
        double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;

    private sealed record TtmDivAgg(double TotalCashYuan, double CashPerShare, int Count);

    private static async Task<Dictionary<string, TtmDivAgg>> LoadTtmDividendsAsync(
        NpgsqlConnection conn, DateOnly asOfDate, CancellationToken ct, string? singleSecu = null)
    {
        var windowStart = asOfDate.AddDays(-365);
        var perPeriod = new Dictionary<(string Secu, string PeriodBucket), (DateOnly ExDate, double TotalCash, double CashPerShare)>();

        string sql = """
            SELECT secucode, report_date, ex_dividend_date, pretax_cash_per10, total_cash_yuan
            FROM dividends
            WHERE assign_progress = '实施分配'
              AND ex_dividend_date IS NOT NULL
              AND ex_dividend_date > @start AND ex_dividend_date <= @end
              AND COALESCE(pretax_cash_per10, 0) > 0
            """ + (singleSecu is not null ? " AND secucode = @secu" : "") + " ORDER BY ex_dividend_date ASC";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("start", windowStart);
        cmd.Parameters.AddWithValue("end", asOfDate);
        if (singleSecu is not null) cmd.Parameters.AddWithValue("secu", singleSecu);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            string secu = rdr.GetString(0);
            var rptDate = rdr.GetFieldValue<DateOnly>(1);
            var exDate = rdr.GetFieldValue<DateOnly>(2);
            double cashPerShare = (double)rdr.GetDecimal(3) / 10.0;
            double totalCash = rdr.IsDBNull(4) ? 0.0 : (double)rdr.GetDecimal(4);

            // Deduplicate by report period type (annual/semi/q3/q1) so two annual dividends within 365 days never double-count!
            string bucket = rptDate.Month switch
            {
                12 => "ANNUAL",
                6 => "SEMI",
                9 => "Q3",
                3 => "Q1",
                _ => $"M{rptDate.Month}"
            };
            // Keep latest ex_dividend_date within each bucket
            perPeriod[(secu, bucket)] = (exDate, totalCash, cashPerShare);
        }

        var agg = new Dictionary<string, TtmDivAgg>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in perPeriod.GroupBy(kv => kv.Key.Secu))
        {
            agg[g.Key] = new TtmDivAgg(
                g.Sum(x => x.Value.TotalCash),
                g.Sum(x => x.Value.CashPerShare),
                g.Count());
        }
        return agg;
    }

    private static async Task<Dictionary<string, string>> LoadLatestPendingPlansAsync(
        NpgsqlConnection conn, DateOnly asOfDate, CancellationToken ct, string? singleSecu = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string sql = """
            SELECT DISTINCT ON (secucode) secucode, assign_progress, plan_profile, report_date
            FROM dividends
            WHERE assign_progress IN ('董事会预案', '股东大会预案')
              AND COALESCE(plan_notice_date, notice_date, report_date) >= @since
              AND COALESCE(pretax_cash_per10, 0) > 0
            """ + (singleSecu is not null ? " AND secucode = @secu " : " ") + """
            ORDER BY secucode, report_date DESC, notice_date DESC NULLS LAST
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("since", asOfDate.AddDays(-240));
        if (singleSecu is not null) cmd.Parameters.AddWithValue("secu", singleSecu);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            string secu = rdr.GetString(0);
            string prog = rdr.GetString(1);
            string prof = rdr.IsDBNull(2) ? "" : rdr.GetString(2);
            map[secu] = $"{prog}: {prof}";
        }
        return map;
    }

    private static async Task<Dictionary<string, FinancialRecord>> LoadLatestFinancialsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<string, FinancialRecord>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT ON (secucode)
                   secucode, report_date, notice_date, update_date,
                   total_revenue_yuan, revenue_yoy_pct, parent_netprofit_yuan, netprofit_yoy_pct,
                   deduct_netprofit_yuan, deduct_netprofit_yoy_pct, basic_eps, deduct_eps, bps,
                   roe_weighted_pct, roe_deduct_pct, gross_margin_pct, net_margin_pct, interest_coverage_ratio,
                   ocf_per_share, netcash_operate_yuan, capex_yuan, free_cash_flow_yuan, netcash_invest_yuan, netcash_finance_yuan,
                   total_assets_yuan, total_liabilities_yuan, total_equity_yuan, debt_to_asset_pct,
                   monetary_funds_yuan, trade_finasset_yuan, short_loan_yuan, noncurrent_liab_1y_yuan,
                   long_loan_yuan, bond_payable_yuan, lease_liab_yuan, interest_bearing_debt_yuan,
                   net_cash_yuan, cash_to_short_debt, goodwill_yuan, accounts_rece_yuan,
                   inventory_yuan, unassigned_profit_yuan, total_shares
            FROM financials
            ORDER BY secucode, report_date DESC
            """, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var f = ReadFinancial(rdr);
            map[f.Secucode] = f;
        }
        return map;
    }

    /// <summary>
    /// 在最近 N 个市场交易日（1..7天）内逐日严格回溯评估：只要任意一天 t 满足当日突破 MA60 及全部模型条件即命中！
    /// 并同步返回触发日期、触发至今涨跌幅以及当前站稳/回踩/偏离状态标签，彻底避免漏掉前几天触发后微幅回踩的标的。
    /// </summary>
    private static ScreenerRow? BuildScreenerRowForSignalWindow(
        StockInfo stock,
        List<(DateOnly Date, double CloseRaw, double AdjFactor, long Vol)> bars,
        ScreenerQuery q,
        int windowDays,
        List<DateOnly> recentMarketDates,
        TtmDivAgg? ttmDiv,
        string? pendingPlan,
        FinancialRecord? fin)
    {
        if (bars.Count < 65 || recentMarketDates.Count == 0) return null;

        // 1. Fast-fail on dividend & financial filters first
        decimal? latestClose = stock.LatestClose ?? (decimal)bars[^1].CloseRaw;
        double? ttmYield = null;
        double? ttmTotalYi = null;
        int ttmCount = ttmDiv?.Count ?? 0;
        if (ttmDiv is not null)
        {
            if (ttmDiv.TotalCashYuan > 0 && stock.TotalCapYuan is > 0)
            {
                ttmYield = Math.Round(ttmDiv.TotalCashYuan / (double)stock.TotalCapYuan.Value * 100.0, 2);
                ttmTotalYi = Math.Round(ttmDiv.TotalCashYuan / 1e8, 2);
            }
            else if (ttmDiv.CashPerShare > 0 && latestClose is > 0)
            {
                ttmYield = Math.Round(ttmDiv.CashPerShare / (double)latestClose.Value * 100.0, 2);
            }
        }

        double? ToYi(decimal? v) => v.HasValue ? Math.Round((double)v.Value / 1e8, 2) : null;
        double? fcfYi = ToYi(fin?.FreeCashFlowYuan);
        double? netCashYi = ToYi(fin?.NetCashYuan);
        double? cashToShort = fin?.CashToShortDebt is not null ? (double)fin.CashToShortDebt.Value : null;
        double? roeDeduct = fin?.RoeDeductPct is not null ? (double)fin.RoeDeductPct.Value : null;
        double? goodwillPct = fin?.GoodwillYuan is not null && fin.TotalEquityYuan is > 0
            ? Math.Round((double)(fin.GoodwillYuan.Value / fin.TotalEquityYuan.Value) * 100.0, 2)
            : null;

        if (q.MinTtmYieldPct > 0 && (ttmYield ?? 0) < q.MinTtmYieldPct) return null;
        if (q.RequirePositiveFcf && (fcfYi ?? -1) <= 0) return null;
        if (q.RequireCashCoverShortDebt && (cashToShort ?? 0) < 1.0) return null;
        if (q.RequireNetCashPositive && (netCashYi ?? -1) <= 0) return null;
        if (q.RequirePositiveDeductProfit && (roeDeduct ?? -1) <= 0) return null;
        if (q.MaxGoodwillToEquityPct.HasValue && (goodwillPct ?? 0) > q.MaxGoodwillToEquityPct.Value) return null;

        // 2. Determine market window cutoff date (excludes suspended / stale stocks)
        int maxIdx = Math.Min(windowDays, recentMarketDates.Count) - 1;
        var windowMinDate = recentMarketDates[maxIdx];
        if (bars[^1].Date < windowMinDate) return null;

        // 3. Precompute adjusted closes & MA60 once
        int n = bars.Count;
        double latestAdj = bars[n - 1].AdjFactor;
        double[] adjCloses = new double[n];
        for (int i = 0; i < n; i++)
            adjCloses[i] = bars[i].CloseRaw * bars[i].AdjFactor;

        double?[] ma60 = new double?[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += adjCloses[i];
            if (i >= 60) sum -= adjCloses[i - 60];
            if (i >= 59) ma60[i] = sum / 60.0;
        }

        // 4. Scan backwards over every bar t in the last N market trading days; pick the most recent qualifying trigger day
        int matchedIdx = -1;
        int matchedDaysBelow = 0;
        double? matchedBreakRet = null;
        double? matchedMa60Slope = null;
        double? matchedDrawdown = null;
        double? matchedPercentile = null;
        double? matchedVolRatio = null;

        for (int t = n - 1; t >= 60; t--)
        {
            if (bars[t].Date < windowMinDate) break;
            if (!ma60[t].HasValue || !ma60[t - 1].HasValue) continue;

            // Fresh MA60 breakout strictly on day t
            if (!(adjCloses[t] >= ma60[t]!.Value && adjCloses[t - 1] < ma60[t - 1]!.Value))
                continue;

            // Consecutive days below MA60 immediately before day t
            int daysBelow = 0;
            for (int i = t - 1; i >= 59; i--)
            {
                if (ma60[i].HasValue && adjCloses[i] < ma60[i]!.Value) daysBelow++;
                else break;
            }
            if (q.MinDaysBelowMa60 > 0 && daysBelow < q.MinDaysBelowMa60) continue;

            // Breakout-day return %
            double? breakRet = adjCloses[t - 1] > 0
                ? Math.Round((adjCloses[t] - adjCloses[t - 1]) / adjCloses[t - 1] * 100.0, 2)
                : null;
            if (q.MaxBreakDayRetPct is > 0 && (breakRet is null || breakRet <= 0 || breakRet > q.MaxBreakDayRetPct.Value))
                continue;

            // MA60 20-day slope as of day t
            double? slope20d = null;
            if (t >= 79 && ma60[t] is > 0 && ma60[t - 20] is > 0)
                slope20d = Math.Round((ma60[t]!.Value - ma60[t - 20]!.Value) / ma60[t - 20]!.Value * 100.0, 2);
            if (q.MinMa60SlopePct.HasValue && (slope20d ?? -999) < q.MinMa60SlopePct.Value) continue;
            if (q.MaxMa60SlopePct.HasValue && (slope20d ?? 999) > q.MaxMa60SlopePct.Value) continue;

            // Drawdown from N-day high strictly as of day t
            int winStart = Math.Max(0, t - q.HighLookbackDays + 1);
            double winHigh = double.MinValue, winLow = double.MaxValue;
            for (int i = winStart; i <= t; i++)
            {
                if (adjCloses[i] > winHigh) winHigh = adjCloses[i];
                if (adjCloses[i] < winLow) winLow = adjCloses[i];
            }
            double? dd = winHigh > 0 ? Math.Round((winHigh - adjCloses[t]) / winHigh * 100.0, 2) : null;
            if (q.MinDrawdownPct > 0 && (dd ?? 0) < q.MinDrawdownPct) continue;

            // 5-day volume ratio on breakout day t
            double? volRatio = null;
            if (t >= 5)
            {
                double avg5 = 0;
                for (int i = t - 5; i < t; i++) avg5 += bars[i].Vol;
                avg5 /= 5.0;
                if (avg5 > 0) volRatio = Math.Round(bars[t].Vol / avg5, 2);
            }
            if (q.MinVolRatio > 0 && (volRatio ?? 0) < q.MinVolRatio) continue;

            matchedIdx = t;
            matchedDaysBelow = daysBelow;
            matchedBreakRet = breakRet;
            matchedMa60Slope = slope20d;
            matchedDrawdown = dd;
            matchedPercentile = winHigh > winLow ? Math.Round((adjCloses[t] - winLow) / (winHigh - winLow) * 100.0, 1) : null;
            matchedVolRatio = volRatio;
            break; // Most recent qualifying trigger day within window
        }

        if (matchedIdx < 0) return null;

        var triggerDate = bars[matchedIdx].Date;
        int marketDaysAgo = recentMarketDates.IndexOf(triggerDate);
        if (marketDaysAgo < 0) marketDaysAgo = (n - 1) - matchedIdx;

        double lastAdjClose = adjCloses[n - 1];
        double? lastMa60 = ma60[n - 1];
        double? lastMa60Qfq = lastMa60.HasValue && latestAdj > 0 ? Math.Round(lastMa60.Value / latestAdj, 2) : null;
        double? aboveMa60Pct = lastMa60 is > 0 ? Math.Round((lastAdjClose - lastMa60.Value) / lastMa60.Value * 100.0, 2) : null;
        double? retSinceTrigger = adjCloses[matchedIdx] > 0
            ? Math.Round((lastAdjClose - adjCloses[matchedIdx]) / adjCloses[matchedIdx] * 100.0, 2)
            : null;

        string breakoutTag = marketDaysAgo == 0
            ? $"最新日触发({triggerDate:MM-dd})"
            : $"{triggerDate:MM-dd} 触发({marketDaysAgo}日前)";

        string entryStatusTag = marketDaysAgo == 0
            ? "🆕 最新日刚触发"
            : aboveMa60Pct is >= 0
                ? (retSinceTrigger is <= 3.5 ? "🟢 站稳买点区" : "🔴 已拉离勿追")
                : (aboveMa60Pct is >= -3.0 ? "🟡 轻度回踩MA60" : "⚠️ 已破位慎入");

        double? fcfToDiv = fin?.FreeCashFlowYuan is not null && ttmDiv?.TotalCashYuan is > 0
            ? Math.Round((double)fin.FreeCashFlowYuan.Value / ttmDiv.TotalCashYuan, 2)
            : null;

        return new ScreenerRow(
            stock.Secucode,
            stock.Symbol,
            stock.Name,
            stock.Board,
            stock.Industry,
            stock.IsSt,
            bars[n - 1].Date,
            latestClose,
            stock.TotalCapYuan.HasValue ? Math.Round(stock.TotalCapYuan.Value / 100_000_000m, 2) : null,
            stock.PeTtm,
            stock.Pb,
            lastMa60Qfq,
            aboveMa60Pct,
            matchedMa60Slope,
            matchedDrawdown,
            matchedPercentile,
            matchedDaysBelow,
            marketDaysAgo,
            breakoutTag,
            matchedBreakRet,
            matchedVolRatio,
            ttmYield,
            ttmTotalYi,
            ttmCount,
            pendingPlan,
            fin?.ReportDate,
            roeDeduct,
            fin?.DeductNetprofitYoyPct is not null ? (double)fin.DeductNetprofitYoyPct.Value : null,
            fin?.DebtToAssetPct is not null ? (double)fin.DebtToAssetPct.Value : null,
            ToYi(fin?.MonetaryFundsYuan),
            ToYi(fin?.InterestBearingDebtYuan),
            netCashYi,
            cashToShort,
            fcfYi,
            fcfToDiv,
            goodwillPct,
            ToYi(fin?.UnassignedProfitYuan),
            triggerDate,
            retSinceTrigger,
            entryStatusTag
        );
    }

    private static ScreenerRow? BuildScreenerRow(
        StockInfo stock,
        List<(DateOnly Date, double CloseRaw, double AdjFactor, long Vol)> bars,
        int highLookbackDays,
        TtmDivAgg? ttmDiv,
        string? pendingPlan,
        FinancialRecord? fin)
    {
        if (bars.Count < 20) return null;

        int n = bars.Count;
        double latestAdj = bars[n - 1].AdjFactor;
        double[] adjCloses = new double[n];
        for (int i = 0; i < n; i++)
            adjCloses[i] = bars[i].CloseRaw * bars[i].AdjFactor;

        double?[] ma60 = new double?[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += adjCloses[i];
            if (i >= 60) sum -= adjCloses[i - 60];
            if (i >= 59) ma60[i] = sum / 60.0;
        }

        double lastAdjClose = adjCloses[n - 1];
        double? lastMa60 = ma60[n - 1];
        double? lastMa60Qfq = lastMa60.HasValue && latestAdj > 0 ? Math.Round(lastMa60.Value / latestAdj, 2) : null;
        double? aboveMa60Pct = lastMa60 is > 0 ? Math.Round((lastAdjClose - lastMa60.Value) / lastMa60.Value * 100.0, 2) : null;

        double? ma60Slope20d = null;
        if (n >= 80 && ma60[n - 1] is > 0 && ma60[n - 21] is > 0)
            ma60Slope20d = Math.Round((ma60[n - 1]!.Value - ma60[n - 21]!.Value) / ma60[n - 21]!.Value * 100.0, 2);

        // Drawdown from high & price percentile over lookback window
        int winStart = Math.Max(0, n - highLookbackDays);
        double winHigh = double.MinValue, winLow = double.MaxValue;
        for (int i = winStart; i < n; i++)
        {
            if (adjCloses[i] > winHigh) winHigh = adjCloses[i];
            if (adjCloses[i] < winLow) winLow = adjCloses[i];
        }
        double? drawdownPct = winHigh > 0 ? Math.Round((winHigh - lastAdjClose) / winHigh * 100.0, 2) : null;
        double? percentilePct = winHigh > winLow ? Math.Round((lastAdjClose - winLow) / (winHigh - winLow) * 100.0, 1) : null;

        // Detect MA60 breakout & consecutive days below MA60 prior to breakout
        int? daysSinceBreak = null;
        int daysBelowBefore = 0;
        string breakoutTag = "数据不足";

        if (lastMa60.HasValue)
        {
            if (lastAdjClose >= lastMa60.Value)
            {
                // Walk backwards to find the last day where close < ma60
                int lastBelowIdx = -1;
                for (int i = n - 2; i >= Math.Max(59, n - 30); i--)
                {
                    if (ma60[i].HasValue && adjCloses[i] < ma60[i]!.Value)
                    {
                        lastBelowIdx = i;
                        break;
                    }
                }

                if (lastBelowIdx >= 0)
                {
                    int breakIdx = lastBelowIdx + 1;
                    daysSinceBreak = (n - 1) - breakIdx;
                    // Count consecutive days below MA60 ending at lastBelowIdx
                    for (int i = lastBelowIdx; i >= 59; i--)
                    {
                        if (ma60[i].HasValue && adjCloses[i] < ma60[i]!.Value)
                            daysBelowBefore++;
                        else
                            break;
                    }

                    breakoutTag = daysSinceBreak switch
                    {
                        0 => "今日突破MA60",
                        <= 2 => $"近3日突破(第{daysSinceBreak + 1}日)",
                        <= 4 => $"近5日突破(第{daysSinceBreak + 1}日)",
                        _ => "站上MA60"
                    };
                }
                else
                {
                    breakoutTag = "站上MA60";
                }
            }
            else
            {
                breakoutTag = "MA60下方";
                for (int i = n - 1; i >= 59; i--)
                {
                    if (ma60[i].HasValue && adjCloses[i] < ma60[i]!.Value)
                        daysBelowBefore++;
                    else
                        break;
                }
            }
        }

        // Volume ratio & breakout-day return % (on breakout day if recent, else latest day)
        int targetIdx = daysSinceBreak is >= 0 and <= 4 ? (n - 1) - daysSinceBreak.Value : n - 1;
        double? breakDayRetPct = targetIdx >= 1 && adjCloses[targetIdx - 1] > 0
            ? Math.Round((adjCloses[targetIdx] - adjCloses[targetIdx - 1]) / adjCloses[targetIdx - 1] * 100.0, 2)
            : null;
        double? volRatio = null;
        if (targetIdx >= 5)
        {
            double avg5 = 0;
            for (int i = targetIdx - 5; i < targetIdx; i++) avg5 += bars[i].Vol;
            avg5 /= 5.0;
            if (avg5 > 0) volRatio = Math.Round(bars[targetIdx].Vol / avg5, 2);
        }

        // TTM Dividend Yield
        double? ttmYield = null;
        double? ttmTotalYi = null;
        int ttmCount = ttmDiv?.Count ?? 0;
        decimal? latestClose = stock.LatestClose ?? (decimal)bars[n - 1].CloseRaw;
        if (ttmDiv is not null)
        {
            if (ttmDiv.TotalCashYuan > 0 && stock.TotalCapYuan is > 0)
            {
                ttmYield = Math.Round(ttmDiv.TotalCashYuan / (double)stock.TotalCapYuan.Value * 100.0, 2);
                ttmTotalYi = Math.Round(ttmDiv.TotalCashYuan / 1e8, 2);
            }
            else if (ttmDiv.CashPerShare > 0 && latestClose is > 0)
            {
                ttmYield = Math.Round(ttmDiv.CashPerShare / (double)latestClose.Value * 100.0, 2);
            }
        }

        double? ToYi(decimal? v) => v.HasValue ? Math.Round((double)v.Value / 1e8, 2) : null;
        double? fcfYi = ToYi(fin?.FreeCashFlowYuan);
        double? fcfToDiv = fin?.FreeCashFlowYuan is not null && ttmDiv?.TotalCashYuan is > 0
            ? Math.Round((double)fin.FreeCashFlowYuan.Value / ttmDiv.TotalCashYuan, 2)
            : null;
        double? goodwillPct = fin?.GoodwillYuan is not null && fin.TotalEquityYuan is > 0
            ? Math.Round((double)(fin.GoodwillYuan.Value / fin.TotalEquityYuan.Value) * 100.0, 2)
            : null;

        return new ScreenerRow(
            stock.Secucode,
            stock.Symbol,
            stock.Name,
            stock.Board,
            stock.Industry,
            stock.IsSt,
            bars[n - 1].Date,
            latestClose,
            stock.TotalCapYuan.HasValue ? Math.Round(stock.TotalCapYuan.Value / 100_000_000m, 2) : null,
            stock.PeTtm,
            stock.Pb,
            lastMa60Qfq,
            aboveMa60Pct,
            ma60Slope20d,
            drawdownPct,
            percentilePct,
            daysBelowBefore,
            daysSinceBreak,
            breakoutTag,
            breakDayRetPct,
            volRatio,
            ttmYield,
            ttmTotalYi,
            ttmCount,
            pendingPlan,
            fin?.ReportDate,
            fin?.RoeDeductPct is not null ? (double)fin.RoeDeductPct.Value : null,
            fin?.DeductNetprofitYoyPct is not null ? (double)fin.DeductNetprofitYoyPct.Value : null,
            fin?.DebtToAssetPct is not null ? (double)fin.DebtToAssetPct.Value : null,
            ToYi(fin?.MonetaryFundsYuan),
            ToYi(fin?.InterestBearingDebtYuan),
            ToYi(fin?.NetCashYuan),
            fin?.CashToShortDebt is not null ? (double)fin.CashToShortDebt.Value : null,
            fcfYi,
            fcfToDiv,
            goodwillPct,
            ToYi(fin?.UnassignedProfitYuan)
        );
    }

    private static bool PassesFilters(ScreenerRow r, ScreenerQuery q)
    {
        bool breakoutOk = q.BreakoutMode switch
        {
            "TODAY" => r.DaysSinceBreak == 0,
            "RECENT_3D" => r.DaysSinceBreak is >= 0 and <= 2,
            "RECENT_5D" => r.DaysSinceBreak is >= 0 and <= 4,
            "ABOVE_MA60" => r.AboveMa60Pct is >= 0,
            _ => true // ALL
        };
        if (!breakoutOk) return false;

        if (q.BreakoutMode != "ALL")
        {
            if (q.MinDrawdownPct > 0 && (r.DrawdownFromHighPct ?? 0) < q.MinDrawdownPct) return false;
            if (q.MinDaysBelowMa60 > 0 && q.BreakoutMode is "TODAY" or "RECENT_3D" or "RECENT_5D" && r.DaysBelowBeforeBreak < q.MinDaysBelowMa60)
                return false;
            if (q.MaxBreakDayRetPct is > 0 && q.BreakoutMode is "TODAY" or "RECENT_3D" or "RECENT_5D")
            {
                if (r.BreakDayRetPct is null || r.BreakDayRetPct <= 0 || r.BreakDayRetPct > q.MaxBreakDayRetPct.Value)
                    return false;
            }
            if (q.MinMa60SlopePct.HasValue && (r.Ma60Slope20dPct ?? -999) < q.MinMa60SlopePct.Value) return false;
            if (q.MaxMa60SlopePct.HasValue && (r.Ma60Slope20dPct ?? 999) > q.MaxMa60SlopePct.Value) return false;
            if (q.MinVolRatio > 0 && (r.VolRatio5d ?? 0) < q.MinVolRatio) return false;
        }

        if (q.MinTtmYieldPct > 0 && (r.TtmDividendYieldPct ?? 0) < q.MinTtmYieldPct) return false;
        if (q.RequirePositiveFcf && (r.FreeCashFlowYi ?? -1) <= 0) return false;
        if (q.RequireCashCoverShortDebt && (r.CashToShortDebt ?? 0) < 1.0) return false;
        if (q.RequireNetCashPositive && (r.NetCashYi ?? -1) <= 0) return false;
        if (q.RequirePositiveDeductProfit && (r.RoeDeductPct ?? -1) <= 0) return false;
        if (q.MaxGoodwillToEquityPct.HasValue && (r.GoodwillToEquityPct ?? 0) > q.MaxGoodwillToEquityPct.Value) return false;

        return true;
    }

    private static StockInfo ReadStock(NpgsqlDataReader rdr) => new(
        rdr.GetString(0),
        rdr.GetString(1),
        rdr.GetString(2),
        rdr.GetString(3),
        rdr.GetString(4),
        rdr.IsDBNull(5) ? null : rdr.GetString(5),
        rdr.IsDBNull(6) ? null : rdr.GetFieldValue<DateOnly>(6),
        rdr.GetBoolean(7),
        rdr.GetBoolean(8),
        rdr.IsDBNull(9) ? null : rdr.GetDecimal(9),
        rdr.IsDBNull(10) ? null : rdr.GetDecimal(10),
        rdr.IsDBNull(11) ? null : rdr.GetDecimal(11),
        rdr.IsDBNull(12) ? null : rdr.GetDecimal(12),
        rdr.IsDBNull(13) ? null : rdr.GetDecimal(13)
    );

    private static FinancialRecord ReadFinancial(NpgsqlDataReader rdr) => new(
        rdr.GetString(0),
        rdr.GetFieldValue<DateOnly>(1),
        rdr.IsDBNull(2) ? null : rdr.GetFieldValue<DateOnly>(2),
        rdr.IsDBNull(3) ? null : rdr.GetFieldValue<DateOnly>(3),
        Dec(rdr, 4), Dec(rdr, 5), Dec(rdr, 6), Dec(rdr, 7), Dec(rdr, 8), Dec(rdr, 9),
        Dec(rdr, 10), Dec(rdr, 11), Dec(rdr, 12), Dec(rdr, 13), Dec(rdr, 14), Dec(rdr, 15), Dec(rdr, 16), Dec(rdr, 17),
        Dec(rdr, 18), Dec(rdr, 19), Dec(rdr, 20), Dec(rdr, 21), Dec(rdr, 22), Dec(rdr, 23),
        Dec(rdr, 24), Dec(rdr, 25), Dec(rdr, 26), Dec(rdr, 27), Dec(rdr, 28), Dec(rdr, 29),
        Dec(rdr, 30), Dec(rdr, 31), Dec(rdr, 32), Dec(rdr, 33), Dec(rdr, 34), Dec(rdr, 35),
        Dec(rdr, 36), Dec(rdr, 37), Dec(rdr, 38), Dec(rdr, 39), Dec(rdr, 40), Dec(rdr, 41),
        rdr.IsDBNull(42) ? null : rdr.GetInt64(42)
    );

    private static decimal? Dec(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);
}
