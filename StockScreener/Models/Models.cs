namespace StockScreener.Models;

public sealed record StockInfo(
    string Secucode,
    string Symbol,
    string Exchange,
    string Board,
    string Name,
    string? Industry,
    DateOnly? ListDate,
    bool IsSt,
    bool IsActive,
    decimal? LatestClose,
    decimal? TotalCapYuan,
    decimal? FloatCapYuan,
    decimal? PeTtm,
    decimal? Pb
);

public sealed record DailyBar(
    string Secucode,
    DateOnly TradeDate,
    decimal OpenRaw,
    decimal HighRaw,
    decimal LowRaw,
    decimal CloseRaw,
    decimal? PreCloseRaw,
    long VolumeShares,
    decimal AmountYuan,
    decimal? TurnoverPct,
    double AdjFactor = 1.0
);

public sealed record DividendRecord(
    string Secucode,
    DateOnly ReportDate,
    DateOnly? NoticeDate,
    DateOnly? PlanNoticeDate,
    DateOnly? EquityRecordDate,
    DateOnly? ExDividendDate,
    string AssignProgress,
    decimal PretaxCashPer10,
    decimal BonusSharePer10,
    decimal TransferSharePer10,
    long? BaseTotalShares,
    decimal? TotalCashYuan,
    string? PlanProfile
);

public sealed record FinancialRecord(
    string Secucode,
    DateOnly ReportDate,
    DateOnly? NoticeDate,
    DateOnly? UpdateDate,
    decimal? TotalRevenueYuan,
    decimal? RevenueYoyPct,
    decimal? ParentNetprofitYuan,
    decimal? NetprofitYoyPct,
    decimal? DeductNetprofitYuan,
    decimal? DeductNetprofitYoyPct,
    decimal? BasicEps,
    decimal? DeductEps,
    decimal? Bps,
    decimal? RoeWeightedPct,
    decimal? RoeDeductPct,
    decimal? GrossMarginPct,
    decimal? NetMarginPct,
    decimal? InterestCoverageRatio,
    decimal? OcfPerShare,
    decimal? NetcashOperateYuan,
    decimal? CapexYuan,
    decimal? FreeCashFlowYuan,
    decimal? NetcashInvestYuan,
    decimal? NetcashFinanceYuan,
    decimal? TotalAssetsYuan,
    decimal? TotalLiabilitiesYuan,
    decimal? TotalEquityYuan,
    decimal? DebtToAssetPct,
    decimal? MonetaryFundsYuan,
    decimal? TradeFinassetYuan,
    decimal? ShortLoanYuan,
    decimal? NoncurrentLiab1yYuan,
    decimal? LongLoanYuan,
    decimal? BondPayableYuan,
    decimal? LeaseLiabYuan,
    decimal? InterestBearingDebtYuan,
    decimal? NetCashYuan,
    decimal? CashToShortDebt,
    decimal? GoodwillYuan,
    decimal? AccountsReceYuan,
    decimal? InventoryYuan,
    decimal? UnassignedProfitYuan,
    long? TotalShares
);

public sealed record SyncStartRequest(
    string JobType,
    bool FullMode = false,
    int? SampleLimit = null
);

public sealed record SyncLogLine(
    string Time,
    string Level,
    string Text
);

public sealed record SyncProgressEvent(
    Guid? JobId,
    string JobType,
    string Status,
    string Stage,
    string StageLabel,
    int TotalItems,
    int CompletedItems,
    int FailedItems,
    double Percent,
    string Message,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    double ElapsedSeconds,
    double? EtaSeconds,
    List<SyncLogLine> RecentLogs
);

public sealed record SyncJobSummary(
    Guid JobId,
    string JobType,
    string Status,
    string? CurrentStage,
    int TotalItems,
    int CompletedItems,
    int FailedItems,
    string? Message,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt
);

public sealed record DbOverviewStats(
    int TotalStocks,
    Dictionary<string, int> StocksByBoard,
    long TotalDailyBars,
    DateOnly? EarliestBarDate,
    DateOnly? LatestBarDate,
    int InitializedStocks,
    int TotalDividends,
    int TotalFinancials,
    DateOnly? LatestReportDate,
    List<SyncJobSummary> RecentJobs
);

public sealed record MacroRegimeBadge(
    bool Available,
    string? Date,
    double? Score,
    double? ScoreMa5,
    string? State,
    string? Signal,
    string? PulseHint,
    string? TurnoverDate,
    double? AshareTurnoverMa20,
    string GateStatus,     // GREEN_ICE / GREEN_OK / AMBER_WATCH / RED_OVERHEAT / UNKNOWN
    string GateLabel,
    string GateDetail
);

public sealed record ScreenerQuery(
    string[]? Boards,
    string BreakoutMode = "ANY_WITHIN_ND", // ANY_WITHIN_ND / TODAY / RECENT_3D / RECENT_5D / ABOVE_MA60 / ALL
    double MinDrawdownPct = 20.0,       // 距近250/500日高点回撤 >= X%
    int HighLookbackDays = 250,         // 250 or 500
    int MinDaysBelowMa60 = 20,          // 突破前连续低于MA60天数
    double? MaxBreakDayRetPct = 5.0,    // 突破当日涨幅上限（防涨停/暴涨追高，如 5%）
    double? MaxMa60SlopePct = null,
    double? MinMa60SlopePct = -4.0,     // MA60 20日斜率下限（防急跌接飞刀，如 -4%）
    double MinVolRatio = 0.0,           // 突破日/当日量比(相对前5日均量)
    double MinTtmYieldPct = 0.0,        // TTM 股息率 >= X%
    bool ExcludeSt = true,
    bool RequirePositiveFcf = false,
    bool RequireCashCoverShortDebt = false, // 现金短债比 >= 1
    bool RequireNetCashPositive = false,    // 货币资金 > 有息负债
    bool RequirePositiveDeductProfit = false,
    double? MaxGoodwillToEquityPct = null,
    string? Search = null,
    string SortBy = "ttmYield",
    bool SortDesc = true,
    int Limit = 200,
    int SignalLookbackDays = 3          // 默认 3 = 3日内触发；可选 1 = 当日触发（上限7天）
);

public sealed record ScreenerRow(
    string Secucode,
    string Symbol,
    string Name,
    string Board,
    string? Industry,
    bool IsSt,
    DateOnly? TradeDate,
    decimal? LatestClose,
    decimal? TotalCapYi,
    decimal? PeTtm,
    decimal? Pb,
    double? Ma60Qfq,
    double? AboveMa60Pct,
    double? Ma60Slope20dPct,
    double? DrawdownFromHighPct,
    double? PricePercentilePct,
    int DaysBelowBeforeBreak,
    int? DaysSinceBreak,
    string BreakoutTag,
    double? BreakDayRetPct,
    double? VolRatio5d,
    double? TtmDividendYieldPct,
    double? TtmDividendTotalYi,
    int TtmDividendCount,
    string? LatestPendingPlan,
    DateOnly? LatestFinancialDate,
    double? RoeDeductPct,
    double? DeductProfitYoyPct,
    double? DebtToAssetPct,
    double? MonetaryFundsYi,
    double? InterestBearingDebtYi,
    double? NetCashYi,
    double? CashToShortDebt,
    double? FreeCashFlowYi,
    double? FcfToTtmDividendRatio,
    double? GoodwillToEquityPct,
    double? UnassignedProfitYi,
    DateOnly? TriggerDate = null,
    double? RetSinceTriggerPct = null,
    string? EntryStatusTag = null,
    double? IndustryMarginDelta20dYi = null,
    int? IndustryMarginRank = null,
    string? IndustryMarginTag = null
);

public sealed record ScreenerResponse(
    DateOnly? AsOfDate,
    int UniverseScanned,
    int MatchedTotal,
    double ElapsedMs,
    List<ScreenerRow> Rows
);

public sealed record StockChartPoint(
    string Date,
    double Open,
    double High,
    double Low,
    double Close,
    long Volume,
    double? Ma60,
    double RawClose
);

public sealed record StockDetailResponse(
    StockInfo Stock,
    ScreenerRow? Metrics,
    List<StockChartPoint> Bars,
    List<DividendRecord> Dividends,
    List<FinancialRecord> Financials
);

public sealed record MacroTableStat(
    string TableName,
    string Label,
    long RowCount,
    DateOnly? EarliestDate,
    DateOnly? LatestDate
);

public sealed record MacroOverviewStats(
    long TotalMacroRows,
    List<MacroTableStat> Tables,
    MacroRegimeBadge LatestRegime
);

public sealed record SchedulerSlotInfo(
    string TimeBeijing,
    string JobType,
    string ScopeLabel,
    string Purpose
);

public sealed record SchedulerStatusResponse(
    bool Enabled,
    string? NextSlotTime,
    string? NextRunBeijing,
    string? CountdownText,
    DateTimeOffset? LastRunAt,
    string? LastTriggeredSlot,
    string? LastRunJobType,
    string? LastRunStatus,
    string? LastRunMessage,
    List<SchedulerSlotInfo> Slots
);

public sealed record SchedulerToggleRequest(bool Enabled);

public sealed record SopPoolResult(
    string Key,
    string Title,
    string Subtitle,
    int Priority,
    bool Recommended,
    int TotalMatched,
    List<ScreenerRow> Rows
);

public sealed record SopReportResponse(
    DateOnly TargetClosedDate,
    DateOnly? MacroLatestDate,
    bool MacroUpToDate,
    DateOnly? StockLatestDate,
    bool StockUpToDate,
    MacroRegimeBadge MacroGate,
    string GateAdvice,
    List<SopPoolResult> Pools,
    double ElapsedMs,
    int LookbackDays = 3
);

public sealed record WatchlistCreateRequest(
    string Secucode,
    string Status = "HOLDING",
    string? ModelTag = null,
    DateOnly? EntryDate = null,
    decimal? EntryPrice = null,
    int? Shares = null,
    string? Notes = null
);

public sealed record WatchlistUpdateRequest(
    string? Status = null,
    DateOnly? EntryDate = null,
    decimal? EntryPrice = null,
    int? Shares = null,
    string? Notes = null,
    DateOnly? ClosedDate = null,
    decimal? ClosedPrice = null
);

public sealed record WatchlistItem(
    long Id,
    string Secucode,
    string Symbol,
    string Name,
    string Board,
    string? Industry,
    string Status,
    string? ModelTag,
    DateOnly EntryDate,
    decimal EntryPrice,
    int? Shares,
    string? Notes,
    DateOnly? ClosedDate,
    decimal? ClosedPrice,
    DateOnly? LatestDate,
    decimal? LatestClose,
    double? PnlPct,
    int TradingDaysHeld,
    double? LatestMa60Qfq,
    double? AboveMa60Pct,
    int ConsecDaysBelowMa60Minus5,
    string AlertLevel,       // DANGER / TAKE_PROFIT / WARNING / OK
    string AlertLabel,
    string AlertDetail
);

public sealed record WatchlistSummaryResponse(
    int HoldingCount,
    int WatchingCount,
    int ClosedCount,
    int AlertCount,
    double? AvgHoldingPnlPct,
    MacroRegimeBadge MacroGate,
    List<WatchlistItem> Items
);
