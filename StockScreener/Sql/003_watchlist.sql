-- 自选观察与持仓跟踪表（含 SOP 买点/持有周期/宽止损自动纪律预警）
CREATE TABLE IF NOT EXISTS watchlist_positions (
    id BIGSERIAL PRIMARY KEY,
    secucode VARCHAR(16) NOT NULL REFERENCES stocks(secucode) ON DELETE CASCADE,
    status VARCHAR(16) NOT NULL DEFAULT 'HOLDING', -- HOLDING / WATCHING / CLOSED
    model_tag VARCHAR(24),                         -- C2_C3 / C2 / C3 / C5 / C1 / MANUAL
    entry_date DATE NOT NULL,
    entry_price NUMERIC(14,4) NOT NULL,
    shares INT,
    notes TEXT,
    closed_date DATE,
    closed_price NUMERIC(14,4),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_watchlist_status ON watchlist_positions (status, entry_date DESC);
CREATE INDEX IF NOT EXISTS idx_watchlist_secucode ON watchlist_positions (secucode);
