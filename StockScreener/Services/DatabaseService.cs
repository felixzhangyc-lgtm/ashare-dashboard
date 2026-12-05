using Npgsql;
using NpgsqlTypes;
using StockScreener.Models;

namespace StockScreener.Services;

public sealed class DatabaseService : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public DatabaseService(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        _dataSource = builder.Build();
    }

    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default)
        => _dataSource.OpenConnectionAsync(ct);

    public async Task EnsureSchemaAsync(string sqlFilePath, CancellationToken ct = default)
    {
        string sql = await File.ReadAllTextAsync(sqlFilePath, ct);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> UpsertStocksAsync(IReadOnlyList<StockInfo> stocks, CancellationToken ct = default)
    {
        if (stocks.Count == 0) return 0;
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var createCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_stocks (
                secucode VARCHAR(12),
                symbol VARCHAR(10),
                exchange VARCHAR(4),
                board VARCHAR(16),
                name VARCHAR(32),
                industry VARCHAR(64),
                list_date DATE,
                is_st BOOLEAN,
                is_active BOOLEAN,
                latest_close NUMERIC(12,4),
                total_cap_yuan NUMERIC(20,2),
                float_cap_yuan NUMERIC(20,2),
                pe_ttm NUMERIC(12,4),
                pb NUMERIC(12,4)
            ) ON COMMIT DROP;
            """, conn, tx))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY tmp_stocks (secucode, symbol, exchange, board, name, industry, list_date, is_st, is_active, latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var s in stocks)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(s.Secucode, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(s.Symbol, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(s.Exchange, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(s.Board, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(s.Name, NpgsqlDbType.Varchar, ct);
                WriteNullable(writer, s.Industry, NpgsqlDbType.Varchar);
                WriteNullable(writer, s.ListDate, NpgsqlDbType.Date);
                await writer.WriteAsync(s.IsSt, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(s.IsActive, NpgsqlDbType.Boolean, ct);
                WriteNullable(writer, s.LatestClose, NpgsqlDbType.Numeric);
                WriteNullable(writer, s.TotalCapYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, s.FloatCapYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, s.PeTtm, NpgsqlDbType.Numeric);
                WriteNullable(writer, s.Pb, NpgsqlDbType.Numeric);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var mergeCmd = new NpgsqlCommand("""
            INSERT INTO stocks (
                secucode, symbol, exchange, board, name, industry, list_date, is_st, is_active,
                latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb, updated_at
            )
            SELECT DISTINCT ON (secucode)
                secucode, symbol, exchange, board, name, industry, list_date, is_st, is_active,
                latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb, NOW()
            FROM tmp_stocks
            ON CONFLICT (secucode) DO UPDATE SET
                symbol = EXCLUDED.symbol,
                exchange = EXCLUDED.exchange,
                board = EXCLUDED.board,
                name = EXCLUDED.name,
                industry = COALESCE(EXCLUDED.industry, stocks.industry),
                list_date = COALESCE(EXCLUDED.list_date, stocks.list_date),
                is_st = EXCLUDED.is_st,
                is_active = EXCLUDED.is_active,
                latest_close = COALESCE(EXCLUDED.latest_close, stocks.latest_close),
                total_cap_yuan = COALESCE(EXCLUDED.total_cap_yuan, stocks.total_cap_yuan),
                float_cap_yuan = COALESCE(EXCLUDED.float_cap_yuan, stocks.float_cap_yuan),
                pe_ttm = COALESCE(EXCLUDED.pe_ttm, stocks.pe_ttm),
                pb = COALESCE(EXCLUDED.pb, stocks.pb),
                updated_at = NOW();

            INSERT INTO sync_stock_cursors (secucode)
            SELECT DISTINCT secucode FROM tmp_stocks
            ON CONFLICT (secucode) DO NOTHING;
            """, conn, tx))
        {
            await mergeCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return stocks.Count;
    }

    public async Task UpdateStockQuotesAsync(
        IReadOnlyList<(string Secucode, decimal Close, decimal? TotalCap, decimal? FloatCap, decimal? PeTtm, decimal? Pb)> quotes,
        CancellationToken ct = default)
    {
        if (quotes.Count == 0) return;
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var createCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_quotes (
                secucode VARCHAR(12),
                latest_close NUMERIC(12,4),
                total_cap_yuan NUMERIC(20,2),
                float_cap_yuan NUMERIC(20,2),
                pe_ttm NUMERIC(12,4),
                pb NUMERIC(12,4)
            ) ON COMMIT DROP;
            """, conn, tx))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY tmp_quotes (secucode, latest_close, total_cap_yuan, float_cap_yuan, pe_ttm, pb) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var q in quotes)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(q.Secucode, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(q.Close, NpgsqlDbType.Numeric, ct);
                WriteNullable(writer, q.TotalCap, NpgsqlDbType.Numeric);
                WriteNullable(writer, q.FloatCap, NpgsqlDbType.Numeric);
                WriteNullable(writer, q.PeTtm, NpgsqlDbType.Numeric);
                WriteNullable(writer, q.Pb, NpgsqlDbType.Numeric);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var updCmd = new NpgsqlCommand("""
            UPDATE stocks s SET
                latest_close = q.latest_close,
                total_cap_yuan = COALESCE(q.total_cap_yuan, s.total_cap_yuan),
                float_cap_yuan = COALESCE(q.float_cap_yuan, s.float_cap_yuan),
                pe_ttm = COALESCE(q.pe_ttm, s.pe_ttm),
                pb = COALESCE(q.pb, s.pb),
                updated_at = NOW()
            FROM tmp_quotes q
            WHERE s.secucode = q.secucode;
            """, conn, tx))
        {
            await updCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<int> UpsertDailyBarsAsync(IReadOnlyList<DailyBar> bars, CancellationToken ct = default)
    {
        if (bars.Count == 0) return 0;
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var createCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_bars (
                secucode VARCHAR(12),
                trade_date DATE,
                open_raw NUMERIC(12,4),
                high_raw NUMERIC(12,4),
                low_raw NUMERIC(12,4),
                close_raw NUMERIC(12,4),
                pre_close_raw NUMERIC(12,4),
                volume_shares BIGINT,
                amount_yuan NUMERIC(20,2),
                turnover_pct NUMERIC(10,4),
                adj_factor DOUBLE PRECISION
            ) ON COMMIT DROP;
            """, conn, tx))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY tmp_bars (secucode, trade_date, open_raw, high_raw, low_raw, close_raw, pre_close_raw, volume_shares, amount_yuan, turnover_pct, adj_factor) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var b in bars)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(b.Secucode, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(b.TradeDate, NpgsqlDbType.Date, ct);
                await writer.WriteAsync(b.OpenRaw, NpgsqlDbType.Numeric, ct);
                await writer.WriteAsync(b.HighRaw, NpgsqlDbType.Numeric, ct);
                await writer.WriteAsync(b.LowRaw, NpgsqlDbType.Numeric, ct);
                await writer.WriteAsync(b.CloseRaw, NpgsqlDbType.Numeric, ct);
                WriteNullable(writer, b.PreCloseRaw, NpgsqlDbType.Numeric);
                await writer.WriteAsync(b.VolumeShares, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(b.AmountYuan, NpgsqlDbType.Numeric, ct);
                WriteNullable(writer, b.TurnoverPct, NpgsqlDbType.Numeric);
                await writer.WriteAsync(b.AdjFactor, NpgsqlDbType.Double, ct);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var mergeCmd = new NpgsqlCommand("""
            INSERT INTO daily_bars (
                secucode, trade_date, open_raw, high_raw, low_raw, close_raw,
                pre_close_raw, volume_shares, amount_yuan, turnover_pct, adj_factor
            )
            SELECT DISTINCT ON (t.secucode, t.trade_date)
                t.secucode, t.trade_date, t.open_raw, t.high_raw, t.low_raw, t.close_raw,
                t.pre_close_raw, t.volume_shares, t.amount_yuan, t.turnover_pct, t.adj_factor
            FROM tmp_bars t
            JOIN stocks s ON s.secucode = t.secucode
            ON CONFLICT (secucode, trade_date) DO UPDATE SET
                open_raw = EXCLUDED.open_raw,
                high_raw = EXCLUDED.high_raw,
                low_raw = EXCLUDED.low_raw,
                close_raw = EXCLUDED.close_raw,
                pre_close_raw = COALESCE(EXCLUDED.pre_close_raw, daily_bars.pre_close_raw),
                volume_shares = EXCLUDED.volume_shares,
                amount_yuan = CASE WHEN EXCLUDED.amount_yuan > 0 THEN EXCLUDED.amount_yuan ELSE daily_bars.amount_yuan END,
                turnover_pct = COALESCE(EXCLUDED.turnover_pct, daily_bars.turnover_pct);
            """, conn, tx) { CommandTimeout = 180 })
        {
            await mergeCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return bars.Count;
    }

    public async Task<Dictionary<DateOnly, int>> GetFinancialCountsByReportDateAsync(CancellationToken ct = default)
    {
        var map = new Dictionary<DateOnly, int>();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT report_date, COUNT(*) FROM financials GROUP BY report_date", conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
            map[rdr.GetFieldValue<DateOnly>(0)] = Convert.ToInt32(rdr.GetInt64(1));
        return map;
    }

    public async Task MarkStockCursorsBatchAsync(
        IReadOnlyList<(string Secucode, DateOnly? LastBarDate, bool Initialized, string? Error)> cursors,
        CancellationToken ct = default)
    {
        if (cursors.Count == 0) return;
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO sync_stock_cursors (secucode, last_bar_date, history_initialized, last_error, updated_at)
            VALUES (@s, @d, @init, @err, NOW())
            ON CONFLICT (secucode) DO UPDATE SET
                last_bar_date = GREATEST(sync_stock_cursors.last_bar_date, EXCLUDED.last_bar_date),
                history_initialized = sync_stock_cursors.history_initialized OR EXCLUDED.history_initialized,
                last_error = EXCLUDED.last_error,
                updated_at = NOW();
            """, conn, tx);
        var pS = cmd.Parameters.Add("s", NpgsqlDbType.Varchar);
        var pD = cmd.Parameters.Add("d", NpgsqlDbType.Date);
        var pI = cmd.Parameters.Add("init", NpgsqlDbType.Boolean);
        var pE = cmd.Parameters.Add("err", NpgsqlDbType.Text);
        foreach (var c in cursors)
        {
            pS.Value = c.Secucode;
            pD.Value = (object?)c.LastBarDate ?? DBNull.Value;
            pI.Value = c.Initialized;
            pE.Value = (object?)c.Error ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task MarkStockCursorAsync(string secucode, DateOnly? lastBarDate, bool initialized, string? error, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO sync_stock_cursors (secucode, last_bar_date, history_initialized, last_error, updated_at)
            VALUES (@s, @d, @init, @err, NOW())
            ON CONFLICT (secucode) DO UPDATE SET
                last_bar_date = GREATEST(sync_stock_cursors.last_bar_date, EXCLUDED.last_bar_date),
                history_initialized = sync_stock_cursors.history_initialized OR EXCLUDED.history_initialized,
                last_error = EXCLUDED.last_error,
                updated_at = NOW();
            """, conn);
        cmd.Parameters.AddWithValue("s", secucode);
        cmd.Parameters.AddWithValue("d", (object?)lastBarDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("init", initialized);
        cmd.Parameters.AddWithValue("err", (object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RefreshCursorsFromBarsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO sync_stock_cursors (secucode, last_bar_date, updated_at)
            SELECT secucode, MAX(trade_date), NOW()
            FROM daily_bars
            GROUP BY secucode
            ON CONFLICT (secucode) DO UPDATE SET
                last_bar_date = EXCLUDED.last_bar_date,
                updated_at = NOW();
            """, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> UpsertDividendsAsync(IReadOnlyList<DividendRecord> items, CancellationToken ct = default)
    {
        if (items.Count == 0) return 0;
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var createCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_dividends (
                secucode VARCHAR(12),
                report_date DATE,
                notice_date DATE,
                plan_notice_date DATE,
                equity_record_date DATE,
                ex_dividend_date DATE,
                assign_progress VARCHAR(32),
                pretax_cash_per10 NUMERIC(12,6),
                bonus_share_per10 NUMERIC(12,6),
                transfer_share_per10 NUMERIC(12,6),
                base_total_shares BIGINT,
                total_cash_yuan NUMERIC(20,2),
                plan_profile TEXT
            ) ON COMMIT DROP;
            """, conn, tx))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY tmp_dividends (secucode, report_date, notice_date, plan_notice_date, equity_record_date, ex_dividend_date, assign_progress, pretax_cash_per10, bonus_share_per10, transfer_share_per10, base_total_shares, total_cash_yuan, plan_profile) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var d in items)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(d.Secucode, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(d.ReportDate, NpgsqlDbType.Date, ct);
                WriteNullable(writer, d.NoticeDate, NpgsqlDbType.Date);
                WriteNullable(writer, d.PlanNoticeDate, NpgsqlDbType.Date);
                WriteNullable(writer, d.EquityRecordDate, NpgsqlDbType.Date);
                WriteNullable(writer, d.ExDividendDate, NpgsqlDbType.Date);
                await writer.WriteAsync(d.AssignProgress, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(d.PretaxCashPer10, NpgsqlDbType.Numeric, ct);
                await writer.WriteAsync(d.BonusSharePer10, NpgsqlDbType.Numeric, ct);
                await writer.WriteAsync(d.TransferSharePer10, NpgsqlDbType.Numeric, ct);
                WriteNullable(writer, d.BaseTotalShares, NpgsqlDbType.Bigint);
                WriteNullable(writer, d.TotalCashYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, d.PlanProfile, NpgsqlDbType.Text);
            }
            await writer.CompleteAsync(ct);
        }

        int affected;
        await using (var mergeCmd = new NpgsqlCommand("""
            INSERT INTO dividends (
                secucode, report_date, notice_date, plan_notice_date, equity_record_date, ex_dividend_date,
                assign_progress, pretax_cash_per10, bonus_share_per10, transfer_share_per10,
                base_total_shares, total_cash_yuan, plan_profile, updated_at
            )
            SELECT DISTINCT ON (t.secucode, t.report_date, COALESCE(t.ex_dividend_date, DATE '1900-01-01'), COALESCE(t.plan_profile, ''))
                t.secucode, t.report_date, t.notice_date, t.plan_notice_date, t.equity_record_date, t.ex_dividend_date,
                t.assign_progress, t.pretax_cash_per10, t.bonus_share_per10, t.transfer_share_per10,
                t.base_total_shares, t.total_cash_yuan, t.plan_profile, NOW()
            FROM tmp_dividends t
            JOIN stocks s ON s.secucode = t.secucode
            ON CONFLICT (secucode, report_date, COALESCE(ex_dividend_date, DATE '1900-01-01'), COALESCE(plan_profile, ''))
            DO UPDATE SET
                notice_date = COALESCE(EXCLUDED.notice_date, dividends.notice_date),
                plan_notice_date = COALESCE(EXCLUDED.plan_notice_date, dividends.plan_notice_date),
                equity_record_date = COALESCE(EXCLUDED.equity_record_date, dividends.equity_record_date),
                assign_progress = EXCLUDED.assign_progress,
                pretax_cash_per10 = EXCLUDED.pretax_cash_per10,
                bonus_share_per10 = EXCLUDED.bonus_share_per10,
                transfer_share_per10 = EXCLUDED.transfer_share_per10,
                base_total_shares = COALESCE(EXCLUDED.base_total_shares, dividends.base_total_shares),
                total_cash_yuan = COALESCE(EXCLUDED.total_cash_yuan, dividends.total_cash_yuan),
                updated_at = NOW();
            """, conn, tx))
        {
            affected = await mergeCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return affected;
    }

    public async Task<int> UpsertFinancialsAsync(IReadOnlyList<FinancialRecord> items, CancellationToken ct = default)
    {
        if (items.Count == 0) return 0;
        await using var conn = await OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var createCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_fin (
                secucode VARCHAR(12),
                report_date DATE,
                notice_date DATE,
                update_date DATE,
                total_revenue_yuan NUMERIC(20,2),
                revenue_yoy_pct NUMERIC(12,4),
                parent_netprofit_yuan NUMERIC(20,2),
                netprofit_yoy_pct NUMERIC(12,4),
                deduct_netprofit_yuan NUMERIC(20,2),
                deduct_netprofit_yoy_pct NUMERIC(12,4),
                basic_eps NUMERIC(12,4),
                deduct_eps NUMERIC(12,4),
                bps NUMERIC(12,4),
                roe_weighted_pct NUMERIC(12,4),
                roe_deduct_pct NUMERIC(12,4),
                gross_margin_pct NUMERIC(12,4),
                net_margin_pct NUMERIC(12,4),
                interest_coverage_ratio NUMERIC(14,4),
                ocf_per_share NUMERIC(12,4),
                netcash_operate_yuan NUMERIC(20,2),
                capex_yuan NUMERIC(20,2),
                free_cash_flow_yuan NUMERIC(20,2),
                netcash_invest_yuan NUMERIC(20,2),
                netcash_finance_yuan NUMERIC(20,2),
                total_assets_yuan NUMERIC(20,2),
                total_liabilities_yuan NUMERIC(20,2),
                total_equity_yuan NUMERIC(20,2),
                debt_to_asset_pct NUMERIC(10,4),
                monetary_funds_yuan NUMERIC(20,2),
                trade_finasset_yuan NUMERIC(20,2),
                short_loan_yuan NUMERIC(20,2),
                noncurrent_liab_1y_yuan NUMERIC(20,2),
                long_loan_yuan NUMERIC(20,2),
                bond_payable_yuan NUMERIC(20,2),
                lease_liab_yuan NUMERIC(20,2),
                interest_bearing_debt_yuan NUMERIC(20,2),
                net_cash_yuan NUMERIC(20,2),
                cash_to_short_debt NUMERIC(12,4),
                goodwill_yuan NUMERIC(20,2),
                accounts_rece_yuan NUMERIC(20,2),
                inventory_yuan NUMERIC(20,2),
                unassigned_profit_yuan NUMERIC(20,2),
                total_shares BIGINT
            ) ON COMMIT DROP;
            """, conn, tx))
        {
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync("""
            COPY tmp_fin (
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
            ) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            foreach (var f in items)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(f.Secucode, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(f.ReportDate, NpgsqlDbType.Date, ct);
                WriteNullable(writer, f.NoticeDate, NpgsqlDbType.Date);
                WriteNullable(writer, f.UpdateDate, NpgsqlDbType.Date);
                WriteNullable(writer, f.TotalRevenueYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.RevenueYoyPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.ParentNetprofitYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NetprofitYoyPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.DeductNetprofitYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.DeductNetprofitYoyPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.BasicEps, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.DeductEps, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.Bps, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.RoeWeightedPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.RoeDeductPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.GrossMarginPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NetMarginPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.InterestCoverageRatio, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.OcfPerShare, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NetcashOperateYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.CapexYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.FreeCashFlowYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NetcashInvestYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NetcashFinanceYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.TotalAssetsYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.TotalLiabilitiesYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.TotalEquityYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.DebtToAssetPct, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.MonetaryFundsYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.TradeFinassetYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.ShortLoanYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NoncurrentLiab1yYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.LongLoanYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.BondPayableYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.LeaseLiabYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.InterestBearingDebtYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.NetCashYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.CashToShortDebt, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.GoodwillYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.AccountsReceYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.InventoryYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.UnassignedProfitYuan, NpgsqlDbType.Numeric);
                WriteNullable(writer, f.TotalShares, NpgsqlDbType.Bigint);
            }
            await writer.CompleteAsync(ct);
        }

        int affected;
        await using (var mergeCmd = new NpgsqlCommand("""
            INSERT INTO financials (
                secucode, report_date, notice_date, update_date,
                total_revenue_yuan, revenue_yoy_pct, parent_netprofit_yuan, netprofit_yoy_pct,
                deduct_netprofit_yuan, deduct_netprofit_yoy_pct, basic_eps, deduct_eps, bps,
                roe_weighted_pct, roe_deduct_pct, gross_margin_pct, net_margin_pct, interest_coverage_ratio,
                ocf_per_share, netcash_operate_yuan, capex_yuan, free_cash_flow_yuan, netcash_invest_yuan, netcash_finance_yuan,
                total_assets_yuan, total_liabilities_yuan, total_equity_yuan, debt_to_asset_pct,
                monetary_funds_yuan, trade_finasset_yuan, short_loan_yuan, noncurrent_liab_1y_yuan,
                long_loan_yuan, bond_payable_yuan, lease_liab_yuan, interest_bearing_debt_yuan,
                net_cash_yuan, cash_to_short_debt, goodwill_yuan, accounts_rece_yuan,
                inventory_yuan, unassigned_profit_yuan, total_shares, updated_at
            )
            SELECT DISTINCT ON (t.secucode, t.report_date)
                t.secucode, t.report_date, t.notice_date, t.update_date,
                t.total_revenue_yuan, t.revenue_yoy_pct, t.parent_netprofit_yuan, t.netprofit_yoy_pct,
                t.deduct_netprofit_yuan, t.deduct_netprofit_yoy_pct, t.basic_eps, t.deduct_eps, t.bps,
                t.roe_weighted_pct, t.roe_deduct_pct, t.gross_margin_pct, t.net_margin_pct, t.interest_coverage_ratio,
                t.ocf_per_share, t.netcash_operate_yuan, t.capex_yuan, t.free_cash_flow_yuan, t.netcash_invest_yuan, t.netcash_finance_yuan,
                t.total_assets_yuan, t.total_liabilities_yuan, t.total_equity_yuan, t.debt_to_asset_pct,
                t.monetary_funds_yuan, t.trade_finasset_yuan, t.short_loan_yuan, t.noncurrent_liab_1y_yuan,
                t.long_loan_yuan, t.bond_payable_yuan, t.lease_liab_yuan, t.interest_bearing_debt_yuan,
                t.net_cash_yuan, t.cash_to_short_debt, t.goodwill_yuan, t.accounts_rece_yuan,
                t.inventory_yuan, t.unassigned_profit_yuan, t.total_shares, NOW()
            FROM tmp_fin t
            JOIN stocks s ON s.secucode = t.secucode
            ON CONFLICT (secucode, report_date) DO UPDATE SET
                notice_date = COALESCE(EXCLUDED.notice_date, financials.notice_date),
                update_date = COALESCE(EXCLUDED.update_date, financials.update_date),
                total_revenue_yuan = COALESCE(EXCLUDED.total_revenue_yuan, financials.total_revenue_yuan),
                revenue_yoy_pct = COALESCE(EXCLUDED.revenue_yoy_pct, financials.revenue_yoy_pct),
                parent_netprofit_yuan = COALESCE(EXCLUDED.parent_netprofit_yuan, financials.parent_netprofit_yuan),
                netprofit_yoy_pct = COALESCE(EXCLUDED.netprofit_yoy_pct, financials.netprofit_yoy_pct),
                deduct_netprofit_yuan = COALESCE(EXCLUDED.deduct_netprofit_yuan, financials.deduct_netprofit_yuan),
                deduct_netprofit_yoy_pct = COALESCE(EXCLUDED.deduct_netprofit_yoy_pct, financials.deduct_netprofit_yoy_pct),
                basic_eps = COALESCE(EXCLUDED.basic_eps, financials.basic_eps),
                deduct_eps = COALESCE(EXCLUDED.deduct_eps, financials.deduct_eps),
                bps = COALESCE(EXCLUDED.bps, financials.bps),
                roe_weighted_pct = COALESCE(EXCLUDED.roe_weighted_pct, financials.roe_weighted_pct),
                roe_deduct_pct = COALESCE(EXCLUDED.roe_deduct_pct, financials.roe_deduct_pct),
                gross_margin_pct = COALESCE(EXCLUDED.gross_margin_pct, financials.gross_margin_pct),
                net_margin_pct = COALESCE(EXCLUDED.net_margin_pct, financials.net_margin_pct),
                interest_coverage_ratio = COALESCE(EXCLUDED.interest_coverage_ratio, financials.interest_coverage_ratio),
                ocf_per_share = COALESCE(EXCLUDED.ocf_per_share, financials.ocf_per_share),
                netcash_operate_yuan = COALESCE(EXCLUDED.netcash_operate_yuan, financials.netcash_operate_yuan),
                capex_yuan = COALESCE(EXCLUDED.capex_yuan, financials.capex_yuan),
                free_cash_flow_yuan = COALESCE(EXCLUDED.free_cash_flow_yuan, financials.free_cash_flow_yuan),
                netcash_invest_yuan = COALESCE(EXCLUDED.netcash_invest_yuan, financials.netcash_invest_yuan),
                netcash_finance_yuan = COALESCE(EXCLUDED.netcash_finance_yuan, financials.netcash_finance_yuan),
                total_assets_yuan = COALESCE(EXCLUDED.total_assets_yuan, financials.total_assets_yuan),
                total_liabilities_yuan = COALESCE(EXCLUDED.total_liabilities_yuan, financials.total_liabilities_yuan),
                total_equity_yuan = COALESCE(EXCLUDED.total_equity_yuan, financials.total_equity_yuan),
                debt_to_asset_pct = COALESCE(EXCLUDED.debt_to_asset_pct, financials.debt_to_asset_pct),
                monetary_funds_yuan = COALESCE(EXCLUDED.monetary_funds_yuan, financials.monetary_funds_yuan),
                trade_finasset_yuan = COALESCE(EXCLUDED.trade_finasset_yuan, financials.trade_finasset_yuan),
                short_loan_yuan = COALESCE(EXCLUDED.short_loan_yuan, financials.short_loan_yuan),
                noncurrent_liab_1y_yuan = COALESCE(EXCLUDED.noncurrent_liab_1y_yuan, financials.noncurrent_liab_1y_yuan),
                long_loan_yuan = COALESCE(EXCLUDED.long_loan_yuan, financials.long_loan_yuan),
                bond_payable_yuan = COALESCE(EXCLUDED.bond_payable_yuan, financials.bond_payable_yuan),
                lease_liab_yuan = COALESCE(EXCLUDED.lease_liab_yuan, financials.lease_liab_yuan),
                interest_bearing_debt_yuan = COALESCE(EXCLUDED.interest_bearing_debt_yuan, financials.interest_bearing_debt_yuan),
                net_cash_yuan = COALESCE(EXCLUDED.net_cash_yuan, financials.net_cash_yuan),
                cash_to_short_debt = COALESCE(EXCLUDED.cash_to_short_debt, financials.cash_to_short_debt),
                goodwill_yuan = COALESCE(EXCLUDED.goodwill_yuan, financials.goodwill_yuan),
                accounts_rece_yuan = COALESCE(EXCLUDED.accounts_rece_yuan, financials.accounts_rece_yuan),
                inventory_yuan = COALESCE(EXCLUDED.inventory_yuan, financials.inventory_yuan),
                unassigned_profit_yuan = COALESCE(EXCLUDED.unassigned_profit_yuan, financials.unassigned_profit_yuan),
                total_shares = COALESCE(EXCLUDED.total_shares, financials.total_shares),
                updated_at = NOW();
            """, conn, tx))
        {
            affected = await mergeCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var yoyCmd = new NpgsqlCommand("""
            UPDATE financials f
            SET deduct_netprofit_yoy_pct = ROUND(
                LEAST(9999.99, GREATEST(-9999.99,
                    (f.deduct_netprofit_yuan - p.deduct_netprofit_yuan) / ABS(p.deduct_netprofit_yuan) * 100.0
                )), 2)
            FROM financials p
            WHERE p.secucode = f.secucode
              AND p.report_date = (f.report_date - INTERVAL '1 year')::date
              AND f.report_date IN (SELECT DISTINCT report_date FROM tmp_fin)
              AND f.deduct_netprofit_yuan IS NOT NULL
              AND p.deduct_netprofit_yuan IS NOT NULL
              AND ABS(p.deduct_netprofit_yuan) >= 100000;
            """, conn, tx))
        {
            await yoyCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return affected;
    }

    public async Task<List<(string Secucode, string Symbol, string Exchange, string Board, bool HistoryInitialized, DateOnly? LastBarDate)>>
        GetStockSyncTargetsAsync(bool onlyUninitialized, CancellationToken ct = default)
    {
        var list = new List<(string, string, string, string, bool, DateOnly?)>();
        await using var conn = await OpenConnectionAsync(ct);
        string sql = """
            SELECT s.secucode, s.symbol, s.exchange, s.board,
                   COALESCE(c.history_initialized, FALSE) AS hist_init,
                   c.last_bar_date
            FROM stocks s
            LEFT JOIN sync_stock_cursors c ON c.secucode = s.secucode
            WHERE s.is_active = TRUE
            """ + (onlyUninitialized ? " AND COALESCE(c.history_initialized, FALSE) = FALSE " : " ") + """
            ORDER BY s.board, s.total_cap_yuan DESC NULLS LAST, s.secucode;
            """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            list.Add((
                rdr.GetString(0),
                rdr.GetString(1),
                rdr.GetString(2),
                rdr.GetString(3),
                rdr.GetBoolean(4),
                rdr.IsDBNull(5) ? null : rdr.GetFieldValue<DateOnly>(5)
            ));
        }
        return list;
    }

    public async Task<HashSet<string>> GetActiveSecucodesAsync(CancellationToken ct = default)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT secucode FROM stocks WHERE is_active = TRUE", conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
            set.Add(rdr.GetString(0));
        return set;
    }

    public async Task UpsertSyncJobAsync(SyncJobSummary job, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO sync_jobs (
                job_id, job_type, status, current_stage, total_items, completed_items, failed_items, message, started_at, finished_at
            ) VALUES (
                @id, @type, @status, @stage, @total, @done, @fail, @msg, @start, @fin
            )
            ON CONFLICT (job_id) DO UPDATE SET
                status = EXCLUDED.status,
                current_stage = EXCLUDED.current_stage,
                total_items = EXCLUDED.total_items,
                completed_items = EXCLUDED.completed_items,
                failed_items = EXCLUDED.failed_items,
                message = EXCLUDED.message,
                finished_at = EXCLUDED.finished_at;
            """, conn);
        cmd.Parameters.AddWithValue("id", job.JobId);
        cmd.Parameters.AddWithValue("type", job.JobType);
        cmd.Parameters.AddWithValue("status", job.Status);
        cmd.Parameters.AddWithValue("stage", (object?)job.CurrentStage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("total", job.TotalItems);
        cmd.Parameters.AddWithValue("done", job.CompletedItems);
        cmd.Parameters.AddWithValue("fail", job.FailedItems);
        cmd.Parameters.AddWithValue("msg", (object?)job.Message ?? DBNull.Value);
        cmd.Parameters.AddWithValue("start", job.StartedAt);
        cmd.Parameters.AddWithValue("fin", (object?)job.FinishedAt ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<DbOverviewStats> GetOverviewStatsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);

        var byBoard = new Dictionary<string, int>();
        int totalStocks = 0;
        await using (var cmd = new NpgsqlCommand("SELECT board, COUNT(*) FROM stocks WHERE is_active = TRUE GROUP BY board", conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                int cnt = Convert.ToInt32(rdr.GetInt64(1));
                byBoard[rdr.GetString(0)] = cnt;
                totalStocks += cnt;
            }
        }

        long totalBars = 0;
        DateOnly? minDate = null, maxDate = null;
        await using (var cmd = new NpgsqlCommand("SELECT COUNT(*), MIN(trade_date), MAX(trade_date) FROM daily_bars", conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            if (await rdr.ReadAsync(ct))
            {
                totalBars = rdr.GetInt64(0);
                if (!rdr.IsDBNull(1)) minDate = rdr.GetFieldValue<DateOnly>(1);
                if (!rdr.IsDBNull(2)) maxDate = rdr.GetFieldValue<DateOnly>(2);
            }
        }

        int initStocks = 0;
        await using (var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM sync_stock_cursors WHERE history_initialized = TRUE", conn))
            initStocks = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));

        int totalDivs = 0;
        await using (var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM dividends", conn))
            totalDivs = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));

        int totalFin = 0;
        DateOnly? latestReportDate = null;
        await using (var cmd = new NpgsqlCommand("SELECT COUNT(*), MAX(report_date) FROM financials", conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            if (await rdr.ReadAsync(ct))
            {
                totalFin = Convert.ToInt32(rdr.GetInt64(0));
                if (!rdr.IsDBNull(1)) latestReportDate = rdr.GetFieldValue<DateOnly>(1);
            }
        }

        var jobs = new List<SyncJobSummary>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT job_id, job_type, status, current_stage, total_items, completed_items, failed_items, message, started_at, finished_at
            FROM sync_jobs
            ORDER BY started_at DESC
            LIMIT 12
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rdr.ReadAsync(ct))
            {
                jobs.Add(new SyncJobSummary(
                    rdr.GetGuid(0),
                    rdr.GetString(1),
                    rdr.GetString(2),
                    rdr.IsDBNull(3) ? null : rdr.GetString(3),
                    rdr.GetInt32(4),
                    rdr.GetInt32(5),
                    rdr.GetInt32(6),
                    rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    rdr.GetFieldValue<DateTimeOffset>(8),
                    rdr.IsDBNull(9) ? null : rdr.GetFieldValue<DateTimeOffset>(9)
                ));
            }
        }

        return new DbOverviewStats(totalStocks, byBoard, totalBars, minDate, maxDate, initStocks, totalDivs, totalFin, latestReportDate, jobs);
    }

    private static void WriteNullable<T>(NpgsqlBinaryImporter writer, T? value, NpgsqlDbType dbType) where T : struct
    {
        if (value.HasValue) writer.Write(value.Value, dbType);
        else writer.WriteNull();
    }

    private static void WriteNullable(NpgsqlBinaryImporter writer, string? value, NpgsqlDbType dbType)
    {
        if (value is not null) writer.Write(value, dbType);
        else writer.WriteNull();
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
