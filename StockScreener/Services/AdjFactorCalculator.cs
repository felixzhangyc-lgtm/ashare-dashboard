using Npgsql;
using NpgsqlTypes;

namespace StockScreener.Services;

/// <summary>
/// 纯本地等比后复权因子计算器：
/// 基于 daily_bars (不复权原始价) + dividends (已实施分红送转) 递推每只股票每日 adj_factor。
/// 历史已算出的因子永不随后续除权变动，与前复权对 MA60 突破、涨跌幅、回撤比例完全等价。
/// </summary>
public sealed class AdjFactorCalculator
{
    private readonly DatabaseService _db;

    public AdjFactorCalculator(DatabaseService db) => _db = db;

    public async Task<int> RecalculateAllAsync(
        IReadOnlyCollection<string>? onlySecucodes = null,
        Action<int, int>? onProgress = null,
        CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);

        // 1. Load implemented dividends indexed by (secucode, ex_dividend_date)
        var divMap = new Dictionary<(string Secu, DateOnly ExDate), (decimal CashPer10, decimal BonusPer10, decimal TransferPer10)>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT secucode, ex_dividend_date,
                   SUM(COALESCE(pretax_cash_per10, 0)),
                   SUM(COALESCE(bonus_share_per10, 0)),
                   SUM(COALESCE(transfer_share_per10, 0))
            FROM dividends
            WHERE assign_progress = '实施分配' AND ex_dividend_date IS NOT NULL
            GROUP BY secucode, ex_dividend_date
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                divMap[(rdr.GetString(0), rdr.GetFieldValue<DateOnly>(1))] =
                    (rdr.GetDecimal(2), rdr.GetDecimal(3), rdr.GetDecimal(4));
            }
        }

        // 2. Get list of secucodes that have bars
        var targets = new List<string>();
        await using (var cmd = new NpgsqlCommand(
            onlySecucodes is { Count: > 0 }
                ? "SELECT DISTINCT secucode FROM daily_bars WHERE secucode = ANY(@arr) ORDER BY secucode"
                : "SELECT DISTINCT secucode FROM daily_bars ORDER BY secucode", conn))
        {
            if (onlySecucodes is { Count: > 0 })
                cmd.Parameters.AddWithValue("arr", onlySecucodes.ToArray());
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
                targets.Add(rdr.GetString(0));
        }

        if (targets.Count == 0) return 0;

        int updatedRows = 0;
        const int batchSize = 200;
        for (int i = 0; i < targets.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            string[] batch = targets.Skip(i).Take(batchSize).ToArray();
            var updates = new List<(string Secucode, DateOnly TradeDate, double Factor)>();

            await using (var cmd = new NpgsqlCommand("""
                SELECT secucode, trade_date, close_raw, pre_close_raw, adj_factor
                FROM daily_bars
                WHERE secucode = ANY(@arr)
                ORDER BY secucode, trade_date ASC
                """, conn))
            {
                cmd.Parameters.AddWithValue("arr", batch);
                await using var rdr = await cmd.ExecuteReaderAsync(ct);

                string? curSecu = null;
                double factor = 1.0;
                decimal prevClose = 0m;
                DateOnly prevDate = default;

                while (await rdr.ReadAsync(ct))
                {
                    string secu = rdr.GetString(0);
                    var date = rdr.GetFieldValue<DateOnly>(1);
                    decimal close = rdr.GetDecimal(2);
                    decimal? preCloseRaw = rdr.IsDBNull(3) ? null : rdr.GetDecimal(3);
                    double oldFactor = rdr.GetDouble(4);

                    if (secu != curSecu)
                    {
                        curSecu = secu;
                        factor = 1.0;
                        prevClose = 0m;
                        prevDate = default;
                    }

                    if (prevClose > 0m)
                    {
                        double mult = 1.0;
                        if (divMap.TryGetValue((secu, date), out var div))
                        {
                            decimal cashPerShare = div.CashPer10 / 10m;
                            decimal splitFactor = 1m + (div.BonusPer10 + div.TransferPer10) / 10m;
                            decimal theoExPrice = (prevClose - cashPerShare) / splitFactor;
                            if (theoExPrice > 0m)
                            {
                                // Prefer exchange official pre_close_raw if closely aligned with theoretical ex-price
                                decimal refEx = theoExPrice;
                                if (preCloseRaw is > 0m && Math.Abs(preCloseRaw.Value - theoExPrice) / theoExPrice < 0.015m)
                                    refEx = preCloseRaw.Value;
                                mult = (double)(prevClose / refEx);
                            }
                        }
                        else if (preCloseRaw is > 0m && (date.DayNumber - prevDate.DayNumber) <= 15)
                        {
                            // Fallback for unrecorded corporate actions (rights issue / special split)
                            decimal diffRatio = Math.Abs(preCloseRaw.Value - prevClose) / prevClose;
                            if (diffRatio > 0.008m && preCloseRaw.Value < prevClose)
                                mult = (double)(prevClose / preCloseRaw.Value);
                        }

                        if (mult is > 0.2 and < 20.0 && Math.Abs(mult - 1.0) > 1e-6)
                            factor *= mult;
                    }

                    if (Math.Abs(factor - oldFactor) > 1e-6)
                        updates.Add((secu, date, factor));

                    prevClose = close;
                    prevDate = date;
                }
            }

            if (updates.Count > 0)
            {
                await ApplyFactorUpdatesAsync(conn, updates, ct);
                updatedRows += updates.Count;
            }

            onProgress?.Invoke(Math.Min(i + batch.Length, targets.Count), targets.Count);
        }

        return updatedRows;
    }

    private static async Task ApplyFactorUpdatesAsync(
        NpgsqlConnection conn,
        List<(string Secucode, DateOnly TradeDate, double Factor)> updates,
        CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var createCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_adj (
                secucode VARCHAR(12),
                trade_date DATE,
                adj_factor DOUBLE PRECISION
            ) ON COMMIT DROP;
            """, conn, tx))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY tmp_adj (secucode, trade_date, adj_factor) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var u in updates)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(u.Secucode, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(u.TradeDate, NpgsqlDbType.Date, ct);
                await writer.WriteAsync(u.Factor, NpgsqlDbType.Double, ct);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var updCmd = new NpgsqlCommand("""
            UPDATE daily_bars b
            SET adj_factor = t.adj_factor
            FROM tmp_adj t
            WHERE b.secucode = t.secucode AND b.trade_date = t.trade_date;
            """, conn, tx) { CommandTimeout = 180 })
        {
            await updCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }
}
