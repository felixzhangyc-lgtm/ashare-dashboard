-- A股本地 PostgreSQL 19 选股系统初始化建表脚本
-- 覆盖：沪市主板、科创板(688)、深市主板、创业板(300/301)、北交所(920/8/43)

-- 1. A股股票主表
CREATE TABLE IF NOT EXISTS stocks (
    secucode        VARCHAR(12) PRIMARY KEY,      -- 标准代码，如 600519.SH / 688981.SH / 000001.SZ / 920185.BJ
    symbol          VARCHAR(10) NOT NULL UNIQUE,  -- 6位纯数字代码，如 600519 / 920185
    exchange        VARCHAR(4)  NOT NULL,         -- SH / SZ / BJ
    board           VARCHAR(16) NOT NULL,         -- SH_MAIN / STAR / SZ_MAIN / CHINEXT / BSE
    name            VARCHAR(32) NOT NULL,         -- 股票简称（含 ST/*ST 标识）
    industry        VARCHAR(64),                  -- 所属行业
    list_date       DATE,                         -- 上市日期
    is_st           BOOLEAN     NOT NULL DEFAULT FALSE,
    is_active       BOOLEAN     NOT NULL DEFAULT TRUE,
    latest_close    NUMERIC(12, 4),               -- 最新收盘价
    total_cap_yuan  NUMERIC(20, 2),               -- 最新总市值（元，TTM 股息率分母）
    float_cap_yuan  NUMERIC(20, 2),               -- 最新流通市值（元）
    pe_ttm          NUMERIC(12, 4),
    pb              NUMERIC(12, 4),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_stocks_board_active ON stocks (board, is_active);

-- 2. 日线行情表（原始不复权 OHLCV + 等比后复权因子）
CREATE TABLE IF NOT EXISTS daily_bars (
    secucode        VARCHAR(12) NOT NULL REFERENCES stocks(secucode),
    trade_date      DATE        NOT NULL,
    open_raw        NUMERIC(12, 4) NOT NULL,      -- 不复权开盘价
    high_raw        NUMERIC(12, 4) NOT NULL,      -- 不复权最高价
    low_raw         NUMERIC(12, 4) NOT NULL,      -- 不复权最低价
    close_raw       NUMERIC(12, 4) NOT NULL,      -- 不复权收盘价
    pre_close_raw   NUMERIC(12, 4),               -- 交易所官方前收价（除权日自动为除权参考价）
    volume_shares   BIGINT      NOT NULL,         -- 成交量（统一归一化为「股」）
    amount_yuan     NUMERIC(20, 2) NOT NULL,      -- 成交额（元）
    turnover_pct    NUMERIC(10, 4),               -- 换手率（%）
    adj_factor      DOUBLE PRECISION NOT NULL DEFAULT 1.0, -- 等比后复权累计因子（历史值永不变）
    PRIMARY KEY (secucode, trade_date)
);
CREATE INDEX IF NOT EXISTS idx_daily_bars_trade_date ON daily_bars (trade_date DESC);

-- 3. 分红送转除权表（直接支撑 TTM 股息率 + 复权因子校验）
CREATE TABLE IF NOT EXISTS dividends (
    id                   BIGSERIAL PRIMARY KEY,
    secucode             VARCHAR(12) NOT NULL REFERENCES stocks(secucode),
    report_date          DATE        NOT NULL,     -- 报告期，如 2025-12-31 / 2026-06-30 / 2026-09-30
    notice_date          DATE,                     -- 实施/最新公告日
    plan_notice_date     DATE,                     -- 预案公告日
    equity_record_date   DATE,                     -- 股权登记日
    ex_dividend_date     DATE,                     -- 除权除息日
    assign_progress      VARCHAR(32) NOT NULL,     -- 实施分配 / 股东大会预案 / 董事会预案 / 方案不通过
    pretax_cash_per10    NUMERIC(12, 6) DEFAULT 0, -- 每10股税前派现（元）
    bonus_share_per10    NUMERIC(12, 6) DEFAULT 0, -- 每10股送股
    transfer_share_per10 NUMERIC(12, 6) DEFAULT 0, -- 每10股转增
    base_total_shares    BIGINT,                   -- 基准总股本（股）
    total_cash_yuan      NUMERIC(20, 2),           -- 分红总额 = base_total_shares * pretax_cash_per10 / 10
    plan_profile         TEXT,                     -- 方案摘要，如 "10派3.00元(含税,扣税后2.70元)"
    updated_at           TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dividends_key
    ON dividends (secucode, report_date, COALESCE(ex_dividend_date, DATE '1900-01-01'), COALESCE(plan_profile, ''));
CREATE INDEX IF NOT EXISTS idx_dividends_secu_exdate ON dividends (secucode, ex_dividend_date DESC);
CREATE INDEX IF NOT EXISTS idx_dividends_exdate ON dividends (ex_dividend_date DESC);

-- 4. 核心财务指标表（含高股息排雷专项指标：货币资金、有息负债、自由现金流、商誉、未分配利润等）
CREATE TABLE IF NOT EXISTS financials (
    secucode                    VARCHAR(12) NOT NULL REFERENCES stocks(secucode),
    report_date                 DATE        NOT NULL, -- 2025-03-31 / 06-30 / 09-30 / 12-31
    notice_date                 DATE,                 -- 财报披露日
    update_date                 DATE,                 -- 东财更新日（用于增量拉取）

    -- 盈利与成长（来源：RPT_F10_FINANCE_MAINFINADATA）
    total_revenue_yuan          NUMERIC(20, 2),       -- 营业总收入
    revenue_yoy_pct             NUMERIC(12, 4),       -- 营收同比（%）
    parent_netprofit_yuan       NUMERIC(20, 2),       -- 归母净利润
    netprofit_yoy_pct           NUMERIC(12, 4),       -- 归母净利润同比（%）
    deduct_netprofit_yuan       NUMERIC(20, 2),       -- 扣非归母净利润（KCFJCXSYJLR）
    deduct_netprofit_yoy_pct    NUMERIC(12, 4),       -- 扣非归母净利润同比（%）
    basic_eps                   NUMERIC(12, 4),       -- 基本每股收益
    deduct_eps                  NUMERIC(12, 4),       -- 扣非每股收益
    bps                         NUMERIC(12, 4),       -- 每股净资产
    roe_weighted_pct            NUMERIC(12, 4),       -- 加权 ROE（%）
    roe_deduct_pct              NUMERIC(12, 4),       -- 扣非加权 ROE（%）
    gross_margin_pct            NUMERIC(12, 4),       -- 销售毛利率（%）
    net_margin_pct              NUMERIC(12, 4),       -- 销售净利率（%）
    interest_coverage_ratio     NUMERIC(14, 4),       -- 利息保障倍数（INTSTCOVRATE）

    -- 现金流与自由现金流（来源：MAINFINADATA + RPT_F10_FINANCE_GCASHFLOW）
    ocf_per_share               NUMERIC(12, 4),       -- 每股经营现金流
    netcash_operate_yuan        NUMERIC(20, 2),       -- 经营活动现金流净额（NETCASH_OPERATE）
    capex_yuan                  NUMERIC(20, 2),       -- 资本开支：购建固定/无形/长期资产支付现金（CONSTRUCT_LONG_ASSET）
    free_cash_flow_yuan         NUMERIC(20, 2),       -- 自由现金流 = 经营现金流净额 - 资本开支
    netcash_invest_yuan         NUMERIC(20, 2),       -- 投资活动现金流净额
    netcash_finance_yuan        NUMERIC(20, 2),       -- 筹资活动现金流净额

    -- 资产负债与高股息排雷专项（来源：MAINFINADATA + RPT_F10_FINANCE_GBALANCE）
    total_assets_yuan           NUMERIC(20, 2),       -- 总资产
    total_liabilities_yuan      NUMERIC(20, 2),       -- 总负债
    total_equity_yuan           NUMERIC(20, 2),       -- 股东权益合计
    debt_to_asset_pct           NUMERIC(10, 4),       -- 资产负债率（%）
    monetary_funds_yuan         NUMERIC(20, 2),       -- 货币资金（MONETARYFUNDS）
    trade_finasset_yuan         NUMERIC(20, 2),       -- 交易性金融资产/理财（TRADE_FINASSET）
    short_loan_yuan             NUMERIC(20, 2),       -- 短期借款（SHORT_LOAN）
    noncurrent_liab_1y_yuan     NUMERIC(20, 2),       -- 一年内到期非流动负债（NONCURRENT_LIAB_1YEAR）
    long_loan_yuan              NUMERIC(20, 2),       -- 长期借款（LONG_LOAN）
    bond_payable_yuan           NUMERIC(20, 2),       -- 应付债券（BOND_PAYABLE）
    lease_liab_yuan             NUMERIC(20, 2),       -- 租赁负债（LEASE_LIAB）
    interest_bearing_debt_yuan  NUMERIC(20, 2),       -- 有息负债合计 = 短期借款 + 一年内到期非流动负债 + 长期借款 + 应付债券 + 租赁负债
    net_cash_yuan               NUMERIC(20, 2),       -- 净现金 = 货币资金 - 有息负债合计（正数代表现金覆盖全部有息负债）
    cash_to_short_debt          NUMERIC(12, 4),       -- 现金短债比 = 货币资金 / (短期借款 + 一年内到期非流动负债)
    goodwill_yuan               NUMERIC(20, 2),       -- 商誉（GOODWILL，防商誉暴雷）
    accounts_rece_yuan          NUMERIC(20, 2),       -- 应收账款（ACCOUNTS_RECE）
    inventory_yuan              NUMERIC(20, 2),       -- 存货（INVENTORY）
    unassigned_profit_yuan      NUMERIC(20, 2),       -- 未分配利润（UNASSIGN_RPOFIT，检验分红余粮）
    total_shares                BIGINT,               -- 报告期总股本

    updated_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (secucode, report_date)
);
CREATE INDEX IF NOT EXISTS idx_financials_report_date ON financials (report_date DESC);

-- 5. 同步任务日志表（驱动网页端任务历史与 SSE 实时进度恢复）
CREATE TABLE IF NOT EXISTS sync_jobs (
    job_id          UUID PRIMARY KEY,
    job_type        VARCHAR(32) NOT NULL,         -- FULL_INIT / DAILY_INCREMENTAL / DIVIDENDS / FINANCIALS
    status          VARCHAR(16) NOT NULL,         -- RUNNING / PAUSED / COMPLETED / FAILED / CANCELLED
    current_stage   VARCHAR(64),                  -- STOCK_LIST / DAILY_BARS / ADJ_FACTOR / DIVIDENDS / FINANCIALS
    total_items     INT         NOT NULL DEFAULT 0,
    completed_items INT         NOT NULL DEFAULT 0,
    failed_items    INT         NOT NULL DEFAULT 0,
    message         TEXT,
    started_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    finished_at     TIMESTAMPTZ
);

-- 6. 单股日线同步水位线表（支持 5,400+ 只股票中断后精确断点续传）
CREATE TABLE IF NOT EXISTS sync_stock_cursors (
    secucode            VARCHAR(12) PRIMARY KEY REFERENCES stocks(secucode),
    last_bar_date       DATE,                     -- 已入库最新日线日期
    history_initialized BOOLEAN NOT NULL DEFAULT FALSE, -- 近5年历史是否初始化完成
    last_error          TEXT,
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
