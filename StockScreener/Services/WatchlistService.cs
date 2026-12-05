using Npgsql;
using StockScreener.Models;

namespace StockScreener.Services;

/// <summary>
/// 自选观察与持仓跟踪服务（落盘 PostgreSQL 19 watchlist_positions）
/// 自动基于最新前复权 MA60 与宏观闸门监测 SOP 交易纪律：
/// - 硬止损：盈亏 <= -12%
/// - 宽保护止损：连续 5 日收盘低于 MA60 下方 5%（3~4 日提前预警）
/// - 止盈窗口：盈利 >= +20% 或宏观闸门进入红灯过热区
/// - 持有周期：40~60 个交易日收获窗提醒
/// </summary>
public sealed class WatchlistService
{
    private readonly DatabaseService _db;
    private readonly MacroDataService _macro;

    public WatchlistService(DatabaseService db, MacroDataService macro)
    {
        _db = db;
        _macro = macro;
    }

    public async Task<WatchlistSummaryResponse> GetAllAsync(CancellationToken ct = default)
    {
        var gate = await _macro.GetMacroRegimeBadgeFromDbAsync(ct);
        var rawRows = new List<(long Id, string Secu, string Sym, string Name, string Board, string? Ind,
            string Status, string? ModelTag, DateOnly EntryDate, decimal EntryPrice, int? Shares, string? Notes,
            DateOnly? ClosedDate, decimal? ClosedPrice, decimal? StockClose)>();

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using (var cmd = new NpgsqlCommand("""
            SELECT w.id, w.secucode, s.symbol, s.name, s.board, s.industry,
                   w.status, w.model_tag, w.entry_date, w.entry_price, w.shares, w.notes,
                   w.closed_date, w.closed_price, s.latest_close
            FROM watchlist_positions w
            JOIN stocks s ON s.secucode = w.secucode
            ORDER BY
                CASE w.status WHEN 'HOLDING' THEN 1 WHEN 'WATCHING' THEN 2 ELSE 3 END,
                w.entry_date DESC, w.id DESC
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                rawRows.Add((
                    rdr.GetInt64(0),
                    rdr.GetString(1),
                    rdr.GetString(2),
                    rdr.GetString(3),
                    rdr.GetString(4),
                    rdr.IsDBNull(5) ? null : rdr.GetString(5),
                    rdr.GetString(6),
                    rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    rdr.GetFieldValue<DateOnly>(8),
                    rdr.GetDecimal(9),
                    rdr.IsDBNull(10) ? null : rdr.GetInt32(10),
                    rdr.IsDBNull(11) ? null : rdr.GetString(11),
                    rdr.IsDBNull(12) ? null : rdr.GetFieldValue<DateOnly>(12),
                    rdr.IsDBNull(13) ? null : rdr.GetDecimal(13),
                    rdr.IsDBNull(14) ? null : rdr.GetDecimal(14)
                ));
            }
        }

        // Load recent 160 trading days of bars for all tracked secucodes in 1 single query
        var secus = rawRows.Select(r => r.Secu).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var barsBySecu = new Dictionary<string, List<(DateOnly Date, double CloseRaw, double Adj)>>(StringComparer.OrdinalIgnoreCase);

        if (secus.Length > 0)
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT secucode, trade_date, close_raw, adj_factor
                FROM daily_bars
                WHERE secucode = ANY(@secus)
                  AND trade_date >= CURRENT_DATE - INTERVAL '420 days'
                ORDER BY secucode, trade_date ASC
                """, conn);
            cmd.Parameters.AddWithValue("secus", secus);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                string sc = rdr.GetString(0);
                if (!barsBySecu.TryGetValue(sc, out var list))
                {
                    list = new List<(DateOnly, double, double)>(260);
                    barsBySecu[sc] = list;
                }
                list.Add((rdr.GetFieldValue<DateOnly>(1), (double)rdr.GetDecimal(2), rdr.GetDouble(3)));
            }
        }

        var items = new List<WatchlistItem>(rawRows.Count);
        foreach (var r in rawRows)
        {
            var bars = barsBySecu.GetValueOrDefault(r.Secu);
            DateOnly? latestDate = bars is { Count: > 0 } ? bars[^1].Date : null;
            decimal? latestClose = bars is { Count: > 0 } ? (decimal)bars[^1].CloseRaw : r.StockClose;

            double? latestMa60Qfq = null;
            double? aboveMa60Pct = null;
            int consecBelowMinus5 = 0;
            int tradingDaysHeld = 0;

            if (bars is { Count: > 0 })
            {
                int n = bars.Count;
                double latestAdj = bars[n - 1].Adj;
                double[] adjCloses = new double[n];
                double?[] ma60 = new double?[n];
                double sum = 0;
                for (int i = 0; i < n; i++)
                {
                    adjCloses[i] = bars[i].CloseRaw * bars[i].Adj;
                    sum += adjCloses[i];
                    if (i >= 60) sum -= adjCloses[i - 60];
                    if (i >= 59) ma60[i] = sum / 60.0;
                }

                if (ma60[n - 1] is > 0 && latestAdj > 0)
                {
                    latestMa60Qfq = Math.Round(ma60[n - 1]!.Value / latestAdj, 2);
                    aboveMa60Pct = Math.Round((adjCloses[n - 1] - ma60[n - 1]!.Value) / ma60[n - 1]!.Value * 100.0, 2);
                }

                // Count consecutive recent days closing below MA60 * 0.95 (wide stop discipline)
                for (int i = n - 1; i >= 59; i--)
                {
                    if (ma60[i] is > 0 && adjCloses[i] < ma60[i]!.Value * 0.95)
                        consecBelowMinus5++;
                    else
                        break;
                }

                DateOnly endDate = r.Status == "CLOSED" && r.ClosedDate.HasValue ? r.ClosedDate.Value : bars[^1].Date;
                tradingDaysHeld = bars.Count(b => b.Date > r.EntryDate && b.Date <= endDate);
            }

            decimal? evalPrice = r.Status == "CLOSED" && r.ClosedPrice.HasValue ? r.ClosedPrice : latestClose;
            double? pnlPct = evalPrice.HasValue && r.EntryPrice > 0
                ? Math.Round((double)((evalPrice.Value - r.EntryPrice) / r.EntryPrice * 100m), 2)
                : null;

            var (alertLevel, alertLabel, alertDetail) = EvaluateDiscipline(
                r.Status, pnlPct, tradingDaysHeld, consecBelowMinus5, aboveMa60Pct, gate);

            items.Add(new WatchlistItem(
                r.Id, r.Secu, r.Sym, r.Name, r.Board, r.Ind,
                r.Status, r.ModelTag, r.EntryDate, r.EntryPrice, r.Shares, r.Notes,
                r.ClosedDate, r.ClosedPrice, latestDate, latestClose, pnlPct,
                tradingDaysHeld, latestMa60Qfq, aboveMa60Pct, consecBelowMinus5,
                alertLevel, alertLabel, alertDetail));
        }

        var holdings = items.Where(x => x.Status == "HOLDING").ToList();
        var watchings = items.Where(x => x.Status == "WATCHING").ToList();
        var closed = items.Where(x => x.Status == "CLOSED").ToList();
        int alertCount = items.Count(x => x.Status != "CLOSED" && x.AlertLevel is "DANGER" or "TAKE_PROFIT" or "WARNING");
        var validPnl = holdings.Where(x => x.PnlPct.HasValue).Select(x => x.PnlPct!.Value).ToList();
        double? avgPnl = validPnl.Count > 0 ? Math.Round(validPnl.Average(), 2) : null;

        return new WatchlistSummaryResponse(holdings.Count, watchings.Count, closed.Count, alertCount, avgPnl, gate, items);
    }

    public async Task<long> CreateAsync(WatchlistCreateRequest req, CancellationToken ct = default)
    {
        string secu = req.Secucode.Trim().ToUpperInvariant();
        string status = NormalizeStatus(req.Status);

        await using var conn = await _db.OpenConnectionAsync(ct);

        // Resolve canonical secucode + fallback latest date & price
        string? resolvedSecu = null;
        decimal? stockClose = null;
        await using (var cmd = new NpgsqlCommand("SELECT secucode, latest_close FROM stocks WHERE secucode = @s OR symbol = @s LIMIT 1", conn))
        {
            cmd.Parameters.AddWithValue("s", secu);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                resolvedSecu = rdr.GetString(0);
                stockClose = rdr.IsDBNull(1) ? null : rdr.GetDecimal(1);
            }
        }
        if (resolvedSecu is null)
            throw new ArgumentException($"未在 stocks 表找到股票：{req.Secucode}");

        DateOnly entryDate = req.EntryDate ?? DateOnly.FromDateTime(DateTime.Today);
        decimal entryPrice = req.EntryPrice ?? stockClose ?? 0m;
        if (req.EntryDate is null || entryPrice <= 0)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT trade_date, close_raw FROM daily_bars WHERE secucode = @s ORDER BY trade_date DESC LIMIT 1", conn);
            cmd.Parameters.AddWithValue("s", resolvedSecu);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                if (req.EntryDate is null) entryDate = rdr.GetFieldValue<DateOnly>(0);
                if (entryPrice <= 0) entryPrice = rdr.GetDecimal(1);
            }
        }
        if (entryPrice <= 0)
            throw new ArgumentException("请填写有效的买入/观察参考价");

        await using var ins = new NpgsqlCommand("""
            INSERT INTO watchlist_positions (secucode, status, model_tag, entry_date, entry_price, shares, notes)
            VALUES (@s, @st, @tag, @dt, @px, @sh, @notes)
            RETURNING id;
            """, conn);
        ins.Parameters.AddWithValue("s", resolvedSecu);
        ins.Parameters.AddWithValue("st", status);
        ins.Parameters.AddWithValue("tag", (object?)req.ModelTag ?? DBNull.Value);
        ins.Parameters.AddWithValue("dt", entryDate);
        ins.Parameters.AddWithValue("px", entryPrice);
        ins.Parameters.AddWithValue("sh", (object?)req.Shares ?? DBNull.Value);
        ins.Parameters.AddWithValue("notes", (object?)req.Notes ?? DBNull.Value);
        return (long)(await ins.ExecuteScalarAsync(ct))!;
    }

    public async Task<bool> UpdateAsync(long id, WatchlistUpdateRequest req, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE watchlist_positions SET
                status = COALESCE(@st, status),
                entry_date = COALESCE(@ed, entry_date),
                entry_price = COALESCE(@ep, entry_price),
                shares = COALESCE(@sh, shares),
                notes = COALESCE(@notes, notes),
                closed_date = CASE WHEN COALESCE(@st, status) = 'CLOSED' THEN COALESCE(@cd, closed_date, CURRENT_DATE) ELSE NULL END,
                closed_price = CASE WHEN COALESCE(@st, status) = 'CLOSED' THEN COALESCE(@cp, closed_price) ELSE NULL END,
                updated_at = NOW()
            WHERE id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("st", req.Status is null ? DBNull.Value : NormalizeStatus(req.Status));
        cmd.Parameters.AddWithValue("ed", (object?)req.EntryDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("ep", (object?)req.EntryPrice ?? DBNull.Value);
        cmd.Parameters.AddWithValue("sh", (object?)req.Shares ?? DBNull.Value);
        cmd.Parameters.AddWithValue("notes", (object?)req.Notes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("cd", (object?)req.ClosedDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("cp", (object?)req.ClosedPrice ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM watchlist_positions WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static string NormalizeStatus(string? status) => status?.Trim().ToUpperInvariant() switch
    {
        "WATCHING" => "WATCHING",
        "CLOSED" => "CLOSED",
        _ => "HOLDING"
    };

    private static (string Level, string Label, string Detail) EvaluateDiscipline(
        string status, double? pnlPct, int daysHeld, int consecBelowMinus5, double? aboveMa60Pct, MacroRegimeBadge gate)
    {
        if (status == "CLOSED")
            return ("OK", "已平仓", pnlPct.HasValue ? $"平仓收益率 {pnlPct:+0.0;-0.0;0.0}%" : "已归档");

        if (status == "WATCHING")
        {
            if (aboveMa60Pct is < -3.0)
                return ("WARNING", "🟡 已回落MA60下方", $"当前偏离 MA60 {aboveMa60Pct:F1}%，暂观望等待重新站稳");
            if (pnlPct is > 3.5)
                return ("WARNING", "🔴 已拉离观察价", $"自加入观察以来已涨 +{pnlPct:F1}%，谨防追高");
            return ("OK", "👀 观察中·买点区", $"距观察价 {pnlPct ?? 0:+0.0;-0.0;0.0}%，MA60 偏离 {aboveMa60Pct ?? 0:+0.0;-0.0;0.0}%");
        }

        // HOLDING discipline checks (highest priority first)
        if (pnlPct is <= -12.0)
            return ("DANGER", "🔴 触及 -12% 硬止损", $"当前浮亏 {pnlPct:F1}%（≤ -12% 实证硬止损线），请按纪律止损！");

        if (consecBelowMinus5 >= 5)
            return ("DANGER", "🔴 MA60 宽止损触发", $"已连续 {consecBelowMinus5} 日收盘低于 MA60 下方 5%，触发宽保护止损纪律！");

        if (pnlPct is >= 20.0)
            return ("TAKE_PROFIT", "🟢 达 +20% 止盈区", $"当前浮盈 +{pnlPct:F1}%（已持有 {daysHeld} 交易日），建议按 SOP 分批止盈！");

        if (gate.GateStatus == "RED_OVERHEAT")
            return ("TAKE_PROFIT", "🟠 大盘过热·分批止盈", $"宏观闸门亮红灯（{gate.GateLabel}），建议借大盘过热兑现利润或严控仓位。");

        if (consecBelowMinus5 >= 3)
            return ("WARNING", $"🟡 破位预警({consecBelowMinus5}/5日)", $"已连续 {consecBelowMinus5} 日收盘低于 MA60 下方 5%，再持续 {5 - consecBelowMinus5} 日将触发宽止损。");

        if (daysHeld >= 60)
            return ("WARNING", $"⏰ 满 {daysHeld} 日收获窗", "已超过实证 40~60 交易日持有周期，建议评估基本面决定兑现或滚动换仓。");

        if (daysHeld >= 40)
            return ("OK", $"📈 进入 40~60 日收获窗({daysHeld}日)", $"浮盈亏 {pnlPct ?? 0:+0.0;-0.0;0.0}%，位于实证高胜率收获周期内。");

        return ("OK", $"✅ 持有正常({daysHeld}/60日)", $"浮盈亏 {pnlPct ?? 0:+0.0;-0.0;0.0}%，MA60 偏离 {aboveMa60Pct ?? 0:+0.0;-0.0;0.0}%，继续按宽止损纪律持有。");
    }
}
