-- 小笨熊选股系统 v1.0：四维牛熊宏观看板数据表 + 后台定时调度配置表

-- 1. 四维牛熊景气度评分表（对应 chinext_regime_score.csv）
CREATE TABLE IF NOT EXISTS macro_regime_score (
    trade_date              DATE PRIMARY KEY,
    chinext_close           NUMERIC(12, 4),
    chinext_ma60            NUMERIC(12, 4),
    chinext_ma120           NUMERIC(12, 4),
    chinext_dd_1y_pct       NUMERIC(10, 4),
    margin_balance_yi       NUMERIC(14, 4),
    margin_dd_pct           NUMERIC(10, 4),
    margin_5d_growth_pct    NUMERIC(10, 4),
    margin_20d_growth_pct   NUMERIC(10, 4),
    margin_60d_growth_pct   NUMERIC(10, 4),
    margin_netbuy_yi        NUMERIC(14, 4),
    chinext_turn_ma5_pct    NUMERIC(10, 4),
    chinext_turn_ma20_pct   NUMERIC(10, 4),
    days_since_peak_vol     INT,
    days_since_low_vol      INT,
    trend_score             NUMERIC(8, 2),
    margin_level_score      NUMERIC(8, 2),
    margin_growth_score     NUMERIC(8, 2),
    turnover_heat_score     NUMERIC(8, 2),
    composite_score         NUMERIC(8, 2),
    composite_ma5           NUMERIC(8, 2),
    composite_ma10          NUMERIC(8, 2),
    regime_state            VARCHAR(16),
    transition_signal       VARCHAR(64),
    pulse_hint              VARCHAR(64),
    data_basis              VARCHAR(32),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 2. 全A换手率顶底周期表（对应 ashare_turnover_cycle.csv）
CREATE TABLE IF NOT EXISTS macro_ashare_turnover (
    trade_date              DATE PRIMARY KEY,
    sh_index_close          NUMERIC(12, 4),
    sh_amount_yi            NUMERIC(14, 4),
    sz_amount_yi            NUMERIC(14, 4),
    total_amount_yi         NUMERIC(14, 4),
    float_cap_yi            NUMERIC(16, 4),
    turnover_pct            NUMERIC(10, 4),
    turnover_ma5_pct        NUMERIC(10, 4),
    turnover_ma20_pct       NUMERIC(10, 4),
    percentile_5y_pct       NUMERIC(10, 4),
    vol_ratio_ma20          NUMERIC(10, 4),
    temp_state              VARCHAR(32),
    sh_ma60                 NUMERIC(12, 4),
    days_since_peak_vol     INT,
    days_since_low_vol      INT,
    cycle_signal            VARCHAR(64),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 3. 创业板换手率顶底周期表（对应 chinext_turnover_cycle.csv）
CREATE TABLE IF NOT EXISTS macro_chinext_turnover (
    trade_date              DATE PRIMARY KEY,
    chinext_index_close     NUMERIC(12, 4),
    chinext_comp_close      NUMERIC(12, 4),
    amount_yi               NUMERIC(14, 4),
    float_cap_yi            NUMERIC(16, 4),
    turnover_pct            NUMERIC(10, 4),
    turnover_ma5_pct        NUMERIC(10, 4),
    turnover_ma20_pct       NUMERIC(10, 4),
    percentile_5y_pct       NUMERIC(10, 4),
    vol_ratio_ma20          NUMERIC(10, 4),
    temp_state              VARCHAR(32),
    chinext_ma60            NUMERIC(12, 4),
    days_since_peak_vol     INT,
    days_since_low_vol      INT,
    cycle_signal            VARCHAR(64),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 4. 两融余额回撤速度表（对应 margin_drawdown_speed.csv）
CREATE TABLE IF NOT EXISTS macro_margin_drawdown (
    trade_date              DATE PRIMARY KEY,
    fin_balance_yi          NUMERIC(14, 4),
    max_balance_1y_yi       NUMERIC(14, 4),
    drawdown_1y_pct         NUMERIC(12, 6),
    drawdown_chg_20d_pp     NUMERIC(12, 6),
    chinext_close           NUMERIC(12, 4),
    sec_balance_yi          NUMERIC(14, 4),
    total_margin_yi         NUMERIC(14, 4),
    fin_netbuy_yi           NUMERIC(14, 4),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 5. 成长 vs 红利对比表（对应 tech_vs_dividend_2026.csv）
CREATE TABLE IF NOT EXISTS macro_tech_vs_dividend (
    trade_date              DATE PRIMARY KEY,
    star50_etf_close        NUMERIC(12, 4),
    chinext_etf_close       NUMERIC(12, 4),
    dividend_lowvol_close   NUMERIC(12, 4),
    growth_combo_ret_pct    NUMERIC(12, 4),
    dividend_ret_pct        NUMERIC(12, 4),
    spread_pp               NUMERIC(12, 4),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 6. 申万二级行业两融原始明细（对应 eastmoney_margin_l2_raw_since_2025.csv）
CREATE TABLE IF NOT EXISTS macro_industry_margin_l2 (
    trade_date              DATE        NOT NULL,
    board_code              VARCHAR(16) NOT NULL,
    board_name              VARCHAR(64),
    fin_netbuy_amt          NUMERIC(20, 2),
    fin_balance             NUMERIC(20, 2),
    l1_industry             VARCHAR(64),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (trade_date, board_code)
);
CREATE INDEX IF NOT EXISTS idx_macro_margin_l2_l1 ON macro_industry_margin_l2 (l1_industry, trade_date DESC);

-- 7. 申万一级行业累计融资净买入（规范化长表，对应 sw_l1_margin_netbuy_cumulative_since_2025.csv）
CREATE TABLE IF NOT EXISTS macro_industry_margin_l1 (
    trade_date              DATE        NOT NULL,
    industry_l1             VARCHAR(64) NOT NULL,
    cumulative_netbuy_yi    NUMERIC(14, 6),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (trade_date, industry_l1)
);
CREATE INDEX IF NOT EXISTS idx_macro_margin_l1_ind ON macro_industry_margin_l1 (industry_l1, trade_date DESC);

-- 8. 后台定时调度配置与状态表（沿用原 Cloudflare Cron + GitHub Actions 5 个交易日档位）
CREATE TABLE IF NOT EXISTS scheduler_config (
    id                      INT PRIMARY KEY DEFAULT 1,
    enabled                 BOOLEAN     NOT NULL DEFAULT TRUE,
    last_triggered_date     DATE,
    last_triggered_slot     VARCHAR(16),
    last_run_at             TIMESTAMPTZ,
    last_run_job_type       VARCHAR(32),
    last_run_status         VARCHAR(32),
    last_run_message        TEXT,
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
INSERT INTO scheduler_config (id, enabled) VALUES (1, TRUE) ON CONFLICT (id) DO NOTHING;
