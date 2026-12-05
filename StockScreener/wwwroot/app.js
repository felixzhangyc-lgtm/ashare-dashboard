const BOARD_LABELS = {
  SH_MAIN: { text: '沪主板', cls: 'badge-sh' },
  STAR: { text: '科创板', cls: 'badge-star' },
  SZ_MAIN: { text: '深主板', cls: 'badge-sz' },
  CHINEXT: { text: '创业板', cls: 'badge-chinext' },
  BSE: { text: '北交所', cls: 'badge-bse' }
};

let lastScreenerRows = [];
let currentDetail = null;
let klineChart = null;
let sseSource = null;
let lastSyncStatus = 'IDLE';

document.addEventListener('DOMContentLoaded', () => {
  document.querySelectorAll('.tab-btn[data-tab]').forEach(btn => {
    btn.addEventListener('click', () => switchTab(btn.dataset.tab));
  });
  document.getElementById('fSearch').addEventListener('keydown', e => {
    if (e.key === 'Enter') runScreener();
  });

  loadMacroBadge();
  loadWatchlistBadge();
  loadOverview();
  connectSse();
  runScreener();

  const qStock = new URLSearchParams(window.location.search).get('stock');
  if (qStock) openStockDetail(qStock);
});

async function loadWatchlistBadge() {
  try {
    const res = await fetch('/api/watchlist');
    const d = await res.json();
    const el = document.getElementById('wlAlertBadge');
    if (el && (d.alertCount || 0) > 0) {
      el.textContent = d.alertCount;
      el.classList.remove('hidden');
    }
  } catch (_) {}
}

function switchTab(tabName) {
  document.querySelectorAll('.tab-btn').forEach(b => b.classList.toggle('active', b.dataset.tab === tabName));
  document.querySelectorAll('.tab-panel').forEach(p => p.classList.toggle('active', p.id === `tab-${tabName}`));
  if (tabName === 'sync') loadOverview();
}

function showToast(msg) {
  const el = document.getElementById('toast');
  el.textContent = msg;
  el.classList.remove('hidden');
  clearTimeout(el._timer);
  el._timer = setTimeout(() => el.classList.add('hidden'), 3200);
}

async function loadMacroBadge() {
  try {
    const res = await fetch('/api/macro-regime');
    const data = await res.json();
    if (!data.available) return;

    const el = document.getElementById('macroBadge');
    const cls = data.state === 'BULL' ? 'macro-bull' : data.state === 'BEAR' ? 'macro-bear' : 'macro-neutral';
    const turnTxt = data.ashareTurnoverMa20 != null ? ` · 全A换手MA20 ${fmtNum(data.ashareTurnoverMa20, 2)}%` : '';
    el.className = `macro-pill ${cls}`;
    el.innerHTML = `<span>景气度</span><strong>${fmtNum(data.score, 1)}</strong><span>(${data.state}${turnTxt} · ${data.date || data.turnoverDate || ''})</span>`;

    const gateEl = document.getElementById('macroGateBadge');
    const gateCls = data.gateStatus === 'RED_OVERHEAT' ? 'macro-bear'
      : data.gateStatus === 'AMBER_WATCH' ? 'macro-neutral' : 'macro-bull';
    gateEl.className = `macro-pill ${gateCls}`;
    gateEl.title = data.gateDetail || '';
    gateEl.innerHTML = `<strong>${esc(data.gateLabel)}</strong>`;

    const banner = document.getElementById('macroGateBanner');
    const bannerCls = data.gateStatus === 'RED_OVERHEAT' ? 'gate-red'
      : data.gateStatus === 'AMBER_WATCH' ? 'gate-amber' : 'gate-green';
    banner.className = `gate-banner ${bannerCls}`;
    banner.innerHTML = `<div><strong>${esc(data.gateLabel)}</strong> — ${esc(data.gateDetail)}</div><div class="mono" style="font-size:11.5px;opacity:0.88">实证买点：T日尾盘 / 次日开盘竞价 · 持有40~60日 · 宽保护止损 -12%</div>`;
  } catch { /* ignore */ }
}

async function loadOverview() {
  try {
    const res = await fetch('/api/overview');
    const d = await res.json();
    document.getElementById('stTotalStocks').textContent = d.totalStocks.toLocaleString();
    const boardSummary = Object.entries(d.stocksByBoard || {})
      .map(([k, v]) => `${(BOARD_LABELS[k]?.text || k)}:${v}`)
      .join(' · ');
    document.getElementById('stBoards').textContent = boardSummary || '尚未拉取股票清单';

    document.getElementById('stTotalBars').textContent = d.totalDailyBars.toLocaleString();
    document.getElementById('stBarRange').textContent = d.latestBarDate
      ? `${d.earliestBarDate} 至 ${d.latestBarDate}`
      : '暂无日线数据';

    const initPct = d.totalStocks > 0 ? ((d.initializedStocks / d.totalStocks) * 100).toFixed(1) : '0.0';
    document.getElementById('stInitProgress').textContent = `${d.initializedStocks} / ${d.totalStocks} (${initPct}%)`;
    document.getElementById('stDividends').textContent = d.totalDividends.toLocaleString();
    document.getElementById('stFinancials').textContent = d.totalFinancials.toLocaleString();
    document.getElementById('stLatestReport').textContent = d.latestReportDate
      ? `最新报告期：${d.latestReportDate}`
      : '暂无财务数据';

    renderJobsTable(d.recentJobs || []);
  } catch (e) {
    console.error(e);
  }
}

function renderJobsTable(jobs) {
  const tbody = document.getElementById('jobsTbody');
  if (!jobs.length) {
    tbody.innerHTML = '<tr><td colspan="7" class="empty-cell">暂无同步记录</td></tr>';
    return;
  }
  tbody.innerHTML = jobs.map(j => {
    const stCls = `status-${(j.status || 'idle').toLowerCase()}`;
    const start = new Date(j.startedAt);
    const fin = j.finishedAt ? new Date(j.finishedAt) : null;
    const dur = fin ? `${((fin - start) / 1000).toFixed(1)}s` : '运行中';
    return `<tr>
      <td class="mono">${esc(j.jobType)}</td>
      <td><span class="status-pill ${stCls}">${esc(j.status)}</span></td>
      <td>${esc(j.currentStage || '-')}</td>
      <td class="num mono">${j.completedItems}/${j.totalItems}${j.failedItems > 0 ? ` <span class="text-red">(失${j.failedItems})</span>` : ''}</td>
      <td>${esc(j.message || '-')}</td>
      <td class="mono">${start.toLocaleString()}</td>
      <td class="mono">${dur}</td>
    </tr>`;
  }).join('');
}

// ==================== SSE 实时进度 ====================
function connectSse() {
  if (sseSource) sseSource.close();
  sseSource = new EventSource('/api/sync/stream');
  sseSource.onmessage = evt => {
    try {
      const ev = JSON.parse(evt.data);
      renderSyncProgress(ev);
    } catch { /* ignore */ }
  };
  sseSource.onerror = () => {
    setTimeout(() => {
      if (sseSource && sseSource.readyState === EventSource.CLOSED) connectSse();
    }, 3000);
  };
}

function renderSyncProgress(ev) {
  const isRunning = ev.status === 'RUNNING';
  document.getElementById('syncRunningDot').classList.toggle('hidden', !isRunning);
  document.getElementById('btnCancelSync').classList.toggle('hidden', !isRunning);
  document.getElementById('globalProgressBar').classList.toggle('hidden', !isRunning);

  if (isRunning) {
    document.getElementById('gpStage').textContent = ev.stageLabel || ev.stage;
    document.getElementById('gpMsg').textContent = ev.message;
    document.getElementById('gpFill').style.width = `${ev.percent}%`;
    document.getElementById('gpPct').textContent = `${ev.percent.toFixed(1)}%`;
  }

  const badge = document.getElementById('syncStatusBadge');
  badge.textContent = ev.status;
  badge.className = `status-pill status-${(ev.status || 'idle').toLowerCase()}`;
  document.getElementById('syncStageLabel').textContent = ev.stageLabel || ev.stage;
  document.getElementById('syncMessage').textContent = ev.message;
  document.getElementById('syncCounter').textContent = `${ev.completedItems} / ${ev.totalItems} (${ev.percent.toFixed(1)}%)`;

  const failEl = document.getElementById('syncFailed');
  failEl.classList.toggle('hidden', ev.failedItems <= 0);
  failEl.textContent = `失败: ${ev.failedItems}`;

  document.getElementById('syncElapsed').textContent = `耗时: ${fmtDuration(ev.elapsedSeconds)}`;
  const etaEl = document.getElementById('syncEta');
  if (isRunning && ev.etaSeconds != null && ev.etaSeconds > 0) {
    etaEl.classList.remove('hidden');
    etaEl.textContent = `预计剩余: ${fmtDuration(ev.etaSeconds)}`;
  } else {
    etaEl.classList.add('hidden');
  }

  document.getElementById('syncProgressFill').style.width = `${ev.percent}%`;

  if (ev.recentLogs && ev.recentLogs.length > 0) {
    const consoleEl = document.getElementById('syncLogConsole');
    consoleEl.innerHTML = ev.recentLogs.map(l =>
      `<div class="log-line log-${l.level}"><span class="log-time">${esc(l.time)}</span><span>${esc(l.text)}</span></div>`
    ).join('');
    consoleEl.scrollTop = consoleEl.scrollHeight;
  }

  if (lastSyncStatus === 'RUNNING' && !isRunning) {
    loadOverview();
    if (ev.status === 'COMPLETED') {
      showToast('数据同步完成，已刷新数据库统计！');
      runScreener();
    }
  }
  lastSyncStatus = ev.status;
}

async function startSync(jobType, fullMode, sampleLimit = null) {
  try {
    const res = await fetch('/api/sync/start', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ jobType, fullMode, sampleLimit })
    });
    const data = await res.json();
    if (!res.ok) {
      showToast(data.message || '启动失败');
      return;
    }
    showToast(`已启动任务：${jobType}`);
  } catch (e) {
    showToast('请求失败：' + e.message);
  }
}

async function cancelSync() {
  try {
    const res = await fetch('/api/sync/cancel', { method: 'POST' });
    const data = await res.json();
    showToast(data.message || '已请求暂停');
  } catch (e) {
    showToast('取消失败：' + e.message);
  }
}

// ==================== 选股筛选 ====================
const PRESET_HINTS = {
  c2: '🏆 C2 高息排雷主力（2022-2026实证：40日胜率69.6%/均益+10.1%，60日胜率68.4%/盈亏比4.89）：剔除科创板，要求温和突破(≤5%)、MA60走平(≥-4%)、TTM≥2.5%、扣非>0且自由现金流>0。需配合顶部宏观闸门非过热。',
  c3: '🛡️ C3 高息净现金盾牌（2022-2026实证：60日胜率64.8%/均益+10.6%/盈亏比4.13，信号量为C2的3倍）：沪深主板/北交所/创业板，温和突破(≤5%) + TTM≥2% + 扣非>0 + 货币资金>有息负债。',
  c5: '🎯 C5 地量高息狙击炮（全A换手MA20≤1.4%且景气分<50时重仓启用；实证60日胜率69.2%/均益+12.2%/盈亏比5.55，2023熊市亦正收益）：温和突破(≤5%) + TTM≥2% + 扣非>0 + FCF>0。',
  c1: '📈 C1 宽池形态守门（覆盖含科创板在内的全市场；实证60日胜率60.6%/盈亏比2.66）：不限股息率，通过「温和突破≤5% + MA60走平≥-3% + 宏观禁过热」大幅过滤假突破与接飞刀。',
  browseAll: '📋 浏览全部已入库且有日线数据的股票（按 TTM 股息率排序），可自由组合右侧排雷开关。'
};

function setBoards(allowed) {
  const set = new Set(allowed);
  document.querySelectorAll('#boardChecks input').forEach(cb => cb.checked = set.has(cb.value));
}

function syncSignalWindowButtons() {
  const days = parseInt(document.getElementById('fSignalLookbackDays').value, 10) || 3;
  document.querySelectorAll('#signalWindowGroup .seg-btn').forEach(btn => {
    btn.classList.toggle('active', Number(btn.dataset.days) === days);
  });
}

function setSignalWindow(days, triggerQuery = true) {
  document.getElementById('fBreakoutMode').value = 'ANY_WITHIN_ND';
  document.getElementById('fSignalLookbackDays').value = String(days);
  syncSignalWindowButtons();
  if (triggerQuery) runScreener();
}

function applyPreset(name) {
  document.getElementById('fSearch').value = '';
  document.getElementById('fExcludeSt').checked = true;
  document.getElementById('fPosFcf').checked = false;
  document.getElementById('fCashCover').checked = false;
  document.getElementById('fNetCash').checked = false;
  document.getElementById('fPosDeduct').checked = false;
  document.getElementById('fLowGoodwill').checked = false;

  if (name === 'c2') {
    setBoards(['SH_MAIN', 'SZ_MAIN', 'CHINEXT', 'BSE']);
    document.getElementById('fBreakoutMode').value = 'ANY_WITHIN_ND';
    syncSignalWindowButtons();
    document.getElementById('fMinDrawdown').value = 20;
    document.getElementById('fMinDaysBelow').value = 20;
    document.getElementById('fMaxBreakRet').value = 5;
    document.getElementById('fMinMa60Slope').value = -4;
    document.getElementById('fMinTtmYield').value = 2.5;
    document.getElementById('fMinVolRatio').value = 0;
    document.getElementById('fPosFcf').checked = true;
    document.getElementById('fPosDeduct').checked = true;
    document.getElementById('fSortBy').value = 'triggerDate';
  } else if (name === 'c3') {
    setBoards(['SH_MAIN', 'SZ_MAIN', 'CHINEXT', 'BSE']);
    document.getElementById('fBreakoutMode').value = 'ANY_WITHIN_ND';
    syncSignalWindowButtons();
    document.getElementById('fMinDrawdown').value = 20;
    document.getElementById('fMinDaysBelow').value = 20;
    document.getElementById('fMaxBreakRet').value = 5;
    document.getElementById('fMinMa60Slope').value = '';
    document.getElementById('fMinTtmYield').value = 2.0;
    document.getElementById('fMinVolRatio').value = 0;
    document.getElementById('fNetCash').checked = true;
    document.getElementById('fPosDeduct').checked = true;
    document.getElementById('fSortBy').value = 'triggerDate';
  } else if (name === 'c5') {
    setBoards(['SH_MAIN', 'SZ_MAIN', 'CHINEXT', 'BSE']);
    document.getElementById('fBreakoutMode').value = 'ANY_WITHIN_ND';
    syncSignalWindowButtons();
    document.getElementById('fMinDrawdown').value = 0;
    document.getElementById('fMinDaysBelow').value = 20;
    document.getElementById('fMaxBreakRet').value = 5;
    document.getElementById('fMinMa60Slope').value = '';
    document.getElementById('fMinTtmYield').value = 2.0;
    document.getElementById('fMinVolRatio').value = 0;
    document.getElementById('fPosFcf').checked = true;
    document.getElementById('fPosDeduct').checked = true;
    document.getElementById('fSortBy').value = 'triggerDate';
  } else if (name === 'c1') {
    setBoards(['SH_MAIN', 'STAR', 'SZ_MAIN', 'CHINEXT', 'BSE']);
    document.getElementById('fBreakoutMode').value = 'ANY_WITHIN_ND';
    syncSignalWindowButtons();
    document.getElementById('fMinDrawdown').value = 0;
    document.getElementById('fMinDaysBelow').value = 20;
    document.getElementById('fMaxBreakRet').value = 5;
    document.getElementById('fMinMa60Slope').value = -3;
    document.getElementById('fMinTtmYield').value = 0;
    document.getElementById('fMinVolRatio').value = 0;
    document.getElementById('fSortBy').value = 'triggerDate';
  } else if (name === 'browseAll') {
    setBoards(['SH_MAIN', 'STAR', 'SZ_MAIN', 'CHINEXT', 'BSE']);
    document.getElementById('fBreakoutMode').value = 'ALL';
    document.querySelectorAll('#signalWindowGroup .seg-btn').forEach(btn => btn.classList.remove('active'));
    document.getElementById('fMinDrawdown').value = 0;
    document.getElementById('fMinDaysBelow').value = 0;
    document.getElementById('fMaxBreakRet').value = '';
    document.getElementById('fMinMa60Slope').value = '';
    document.getElementById('fMinTtmYield').value = 0;
    document.getElementById('fMinVolRatio').value = 0;
    document.getElementById('fSortBy').value = 'ttmYield';
  }

  const hintBar = document.getElementById('presetHintBar');
  if (PRESET_HINTS[name]) {
    hintBar.textContent = PRESET_HINTS[name];
    hintBar.classList.remove('hidden');
  } else {
    hintBar.classList.add('hidden');
  }
  runScreener();
}

function parseNullableNum(id) {
  const raw = document.getElementById(id).value.trim();
  if (raw === '') return null;
  const v = parseFloat(raw);
  return Number.isNaN(v) ? null : v;
}

async function runScreener() {
  const boards = Array.from(document.querySelectorAll('#boardChecks input:checked')).map(cb => cb.value);
  const query = {
    boards,
    breakoutMode: document.getElementById('fBreakoutMode').value,
    signalLookbackDays: parseInt(document.getElementById('fSignalLookbackDays').value, 10) || 3,
    minDrawdownPct: parseFloat(document.getElementById('fMinDrawdown').value) || 0,
    highLookbackDays: parseInt(document.getElementById('fHighLookback').value, 10) || 250,
    minDaysBelowMa60: parseInt(document.getElementById('fMinDaysBelow').value, 10) || 0,
    maxBreakDayRetPct: parseNullableNum('fMaxBreakRet'),
    minMa60SlopePct: parseNullableNum('fMinMa60Slope'),
    minVolRatio: parseFloat(document.getElementById('fMinVolRatio').value) || 0,
    minTtmYieldPct: parseFloat(document.getElementById('fMinTtmYield').value) || 0,
    excludeSt: document.getElementById('fExcludeSt').checked,
    requirePositiveFcf: document.getElementById('fPosFcf').checked,
    requireCashCoverShortDebt: document.getElementById('fCashCover').checked,
    requireNetCashPositive: document.getElementById('fNetCash').checked,
    requirePositiveDeductProfit: document.getElementById('fPosDeduct').checked,
    maxGoodwillToEquityPct: document.getElementById('fLowGoodwill').checked ? 20.0 : null,
    search: document.getElementById('fSearch').value.trim() || null,
    sortBy: document.getElementById('fSortBy').value,
    sortDesc: true,
    limit: 250
  };

  const metaEl = document.getElementById('screenerMeta');
  metaEl.textContent = '正在扫描 PostgreSQL 日线与财报...';
  try {
    const res = await fetch('/api/screener/query', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(query)
    });
    const data = await res.json();
    lastScreenerRows = data.rows || [];

    if (!data.asOfDate) {
      metaEl.textContent = '数据库暂无日线数据，请先前往「数据同步中心」拉取';
      document.getElementById('screenerTbody').innerHTML =
        '<tr><td colspan="10" class="empty-cell">数据库尚未同步日线数据。建议先切换到「🔄 数据同步与进度中心」点击「🧪 快速试跑（60 只代表股）」或「🚀 初始化近 5 年全市场数据」。</td></tr>';
      return;
    }

    metaEl.textContent = `最新交易日 ${data.asOfDate} · 扫描 ${data.universeScanned} 只 · 命中 ${data.matchedTotal} 只（展示前 ${lastScreenerRows.length} 只，耗时 ${data.elapsedMs}ms）`;
    renderScreenerTable(lastScreenerRows);
  } catch (e) {
    metaEl.textContent = '筛选请求出错：' + e.message;
  }
}

function renderScreenerTable(rows) {
  const tbody = document.getElementById('screenerTbody');
  if (!rows.length) {
    tbody.innerHTML = '<tr><td colspan="10" class="empty-cell">当前筛选条件下无命中标的，可放宽回撤/股息率阈值或点击「浏览全部已入库股票」。</td></tr>';
    return;
  }

  tbody.innerHTML = rows.map(r => {
    const bd = BOARD_LABELS[r.board] || { text: r.board, cls: '' };
    const breakCls = r.daysSinceBreak != null && r.daysSinceBreak <= 2
      ? 'tag-break-hot'
      : r.aboveMa60Pct != null && r.aboveMa60Pct >= 0 ? 'tag-break-warm' : 'tag-break-cold';
    const ttmCls = (r.ttmDividendYieldPct || 0) >= 4 ? 'text-green' : (r.ttmDividendYieldPct || 0) >= 2.5 ? 'text-amber' : '';
    const cashCls = r.cashToShortDebt == null ? '' : r.cashToShortDebt >= 1.5 ? 'text-green' : r.cashToShortDebt < 1 ? 'text-red' : 'text-amber';
    const fcfCls = r.freeCashFlowYi == null ? '' : r.freeCashFlowYi > 0 ? 'text-green' : 'text-red';

    return `<tr class="clickable" onclick="openStockDetail('${esc(r.secucode)}')">
      <td>
        <div class="cell-main">${esc(r.name)} <span class="mono" style="color:var(--muted);font-weight:400">${esc(r.symbol)}</span></div>
        <div class="cell-sub mono">${esc(r.secucode)} <button type="button" class="mini-star" onclick="event.stopPropagation(); quickTrackStock('${esc(r.secucode)}', '${esc(r.name)}', ${r.latestClose || 0})" title="加入持仓/观察跟踪">⭐跟踪</button></div>
      </td>
      <td>
        <span class="badge ${bd.cls}">${bd.text}</span> <span class="subtext">${esc(r.industry || '-')}</span>
        ${r.industryMarginTag ? `<div class="cell-sub mono ${(r.industryMarginDelta20dYi || 0) >= 0 ? 'text-green' : 'text-red'}">${esc(r.industryMarginTag)}</div>` : ''}
      </td>
      <td class="num mono">
        <div class="cell-main">${fmtNum(r.latestClose, 2)}</div>
        <div class="cell-sub">${r.totalCapYi != null ? `${fmtNum(r.totalCapYi, 1)}亿` : '-'}</div>
      </td>
      <td>
        <span class="tag-break ${breakCls}">${esc(r.breakoutTag)}</span>
        ${r.breakDayRetPct != null ? `<span class="mono ${r.breakDayRetPct > 7 ? 'text-red' : r.breakDayRetPct > 0 ? 'text-green' : ''}" style="font-size:11px;margin-left:4px">当日${fmtSigned(r.breakDayRetPct, 1)}%</span>` : ''}
        <div class="cell-sub mono">
          ${r.entryStatusTag ? `<span style="margin-right:5px">${esc(r.entryStatusTag)}</span>` : ''}
          ${r.daysSinceBreak > 0 && r.retSinceTriggerPct != null ? `<span class="${r.retSinceTriggerPct > 3.5 ? 'text-red' : r.retSinceTriggerPct < 0 ? 'text-amber' : 'text-green'}">至今${fmtSigned(r.retSinceTriggerPct, 1)}%</span> · ` : ''}
          MA60 ${fmtNum(r.ma60Qfq, 2)} (${fmtSigned(r.aboveMa60Pct, 1)}%)
        </div>
      </td>
      <td class="num mono">
        <div class="cell-main">-${fmtNum(r.drawdownFromHighPct, 1)}%</div>
        <div class="cell-sub">筑底 ${r.daysBelowBeforeBreak} 日 · 分位 ${fmtNum(r.pricePercentilePct, 0)}%</div>
      </td>
      <td class="num mono">
        <div class="cell-main">${fmtNum(r.volRatio5d, 2)}x</div>
        <div class="cell-sub">斜率 ${fmtSigned(r.ma60Slope20dPct, 1)}%</div>
      </td>
      <td class="num mono">
        <div class="cell-main ${ttmCls}">${r.ttmDividendYieldPct != null ? `${fmtNum(r.ttmDividendYieldPct, 2)}%` : '-'}</div>
        <div class="cell-sub">${r.latestPendingPlan ? '有新预案' : (r.ttmDividendCount > 0 ? `近12月${r.ttmDividendCount}次` : '无近12月分红')}</div>
      </td>
      <td class="num mono">
        <div class="cell-main ${cashCls}">${r.cashToShortDebt != null ? (r.cashToShortDebt >= 99 ? '无短债' : `${fmtNum(r.cashToShortDebt, 2)}x`) : '-'}</div>
        <div class="cell-sub">净现金 ${fmtSigned(r.netCashYi, 1)}亿</div>
      </td>
      <td class="num mono">
        <div class="cell-main ${fcfCls}">${r.freeCashFlowYi != null ? `${fmtNum(r.freeCashFlowYi, 2)}亿` : '-'}</div>
        <div class="cell-sub">覆息 ${r.fcfToTtmDividendRatio != null ? `${fmtNum(r.fcfToTtmDividendRatio, 2)}x` : '-'}</div>
      </td>
      <td class="num mono">
        <div class="cell-main ${r.deductProfitYoyPct == null ? '' : r.deductProfitYoyPct >= 0 ? 'text-green' : 'text-red'}">${r.deductProfitYoyPct != null ? `扣非${fmtSigned(r.deductProfitYoyPct, 1)}%` : '-'}</div>
        <div class="cell-sub">ROE ${r.roeDeductPct != null ? `${fmtNum(r.roeDeductPct, 1)}%` : '-'} · 债 ${r.debtToAssetPct != null ? `${fmtNum(r.debtToAssetPct, 0)}%` : '-'}</div>
      </td>
    </tr>`;
  }).join('');
}

function exportCsv() {
  if (!lastScreenerRows.length) {
    showToast('当前列表为空，无法导出');
    return;
  }
  const headers = ['代码', '名称', '板块', '行业', '最新日', '现价', '总市值_亿', 'MA60', '偏离MA60_%', '突破状态', '距高点回撤_%', '筑底天数', '量比', 'TTM股息率_%', '现金短债比', '净现金_亿', '自由现金流_亿', '扣非ROE_%', '资产负债率_%'];
  const lines = [headers.join(',')];
  for (const r of lastScreenerRows) {
    lines.push([
      r.secucode, r.name, r.board, r.industry || '', r.tradeDate || '',
      r.latestClose ?? '', r.totalCapYi ?? '', r.ma60Qfq ?? '', r.aboveMa60Pct ?? '',
      r.breakoutTag, r.drawdownFromHighPct ?? '', r.daysBelowBeforeBreak, r.volRatio5d ?? '',
      r.ttmDividendYieldPct ?? '', r.cashToShortDebt ?? '', r.netCashYi ?? '',
      r.freeCashFlowYi ?? '', r.roeDeductPct ?? '', r.debtToAssetPct ?? ''
    ].map(v => `"${String(v).replaceAll('"', '""')}"`).join(','));
  }
  const blob = new Blob(['\uFEFF' + lines.join('\n')], { type: 'text/csv;charset=utf-8;' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `ashare_screener_${new Date().toISOString().slice(0, 10)}.csv`;
  a.click();
}

// ==================== 个股详情抽屉 ====================
async function openStockDetail(secucode) {
  document.getElementById('drawerBackdrop').classList.remove('hidden');
  document.getElementById('stockDrawer').classList.remove('hidden');
  document.getElementById('drTitle').textContent = `加载 ${secucode}...`;

  try {
    const res = await fetch(`/api/stocks/${encodeURIComponent(secucode)}`);
    if (!res.ok) throw new Error('未找到该股票数据');
    const detail = await res.json();
    currentDetail = detail;
    renderStockDetail(detail);
  } catch (e) {
    showToast(e.message);
    closeDrawer();
  }
}

function closeDrawer() {
  document.getElementById('drawerBackdrop').classList.add('hidden');
  document.getElementById('stockDrawer').classList.add('hidden');
}

function renderStockDetail(d) {
  const s = d.stock;
  const m = d.metrics;
  const bd = BOARD_LABELS[s.board] || { text: s.board, cls: '' };

  document.getElementById('drTitle').textContent = `${s.name} (${s.secucode})`;
  const bdEl = document.getElementById('drBoardBadge');
  bdEl.textContent = bd.text;
  bdEl.className = `badge ${bd.cls}`;
  document.getElementById('drIndustry').textContent = s.industry || '行业未知';

  const capYi = s.totalCapYuan ? (s.totalCapYuan / 1e8).toFixed(2) : '-';
  document.getElementById('drPriceLine').textContent =
    `最新价 ${fmtNum(s.latestClose, 2)} · 总市值 ${capYi} 亿 · PE(TTM) ${fmtNum(s.peTtm, 1)} · PB ${fmtNum(s.pb, 2)} · TTM股息率 ${m?.ttmDividendYieldPct != null ? m.ttmDividendYieldPct.toFixed(2) + '%' : '-'}`;

  renderKlineChart(d.bars || [], d.dividends || []);
  renderSafetyCards(m, d.financials?.[0] || null);
  renderDivTable(d.dividends || []);
  renderFinTable(d.financials || []);
}

function renderKlineChart(bars, dividends) {
  const dom = document.getElementById('klineChart');
  if (!klineChart) klineChart = echarts.init(dom);

  const dates = bars.map(b => b.date);
  const ohlc = bars.map(b => [b.open, b.close, b.low, b.high]);
  const ma60 = bars.map(b => b.ma60);
  const vols = bars.map(b => ({
    value: b.volume,
    itemStyle: { color: b.close >= b.open ? 'rgba(239,68,68,0.55)' : 'rgba(16,185,129,0.55)' }
  }));

  const barMap = new Map(bars.map(b => [b.date, b]));
  const divMarks = dividends
    .filter(d => d.assignProgress === '实施分配' && d.exDividendDate && barMap.has(d.exDividendDate))
    .map(d => ({
      name: '除权',
      coord: [d.exDividendDate, barMap.get(d.exDividendDate).high],
      value: `10派${d.pretaxCashPer10}`,
      itemStyle: { color: '#f59e0b' }
    }));

  const startPct = bars.length > 250 ? Math.max(0, Math.round((1 - 250 / bars.length) * 100)) : 0;

  klineChart.setOption({
    backgroundColor: '#ffffff',
    animation: false,
    tooltip: { trigger: 'axis', axisPointer: { type: 'cross' } },
    axisPointer: { link: [{ xAxisIndex: 'all' }] },
    grid: [
      { left: 56, right: 20, top: 24, height: '60%' },
      { left: 56, right: 20, top: '72%', height: '16%' }
    ],
    xAxis: [
      { type: 'category', data: dates, boundaryGap: false, axisLine: { lineStyle: { color: '#d5dde5' } }, axisLabel: { color: '#637381' } },
      { type: 'category', gridIndex: 1, data: dates, boundaryGap: false, axisLabel: { show: false }, axisLine: { lineStyle: { color: '#d5dde5' } } }
    ],
    yAxis: [
      { scale: true, splitLine: { lineStyle: { color: '#eef1f4' } }, axisLabel: { color: '#637381' } },
      { gridIndex: 1, splitNumber: 2, axisLabel: { show: false }, splitLine: { show: false } }
    ],
    dataZoom: [
      { type: 'inside', xAxisIndex: [0, 1], start: startPct, end: 100 },
      { type: 'slider', xAxisIndex: [0, 1], start: startPct, end: 100, bottom: 4, height: 18, borderColor: '#d5dde5', textStyle: { color: '#637381' } }
    ],
    series: [
      {
        name: '日K(前复权)',
        type: 'candlestick',
        data: ohlc,
        itemStyle: { color: '#c43c3c', color0: '#1a8a63', borderColor: '#c43c3c', borderColor0: '#1a8a63' },
        markPoint: { symbol: 'pin', symbolSize: 34, label: { fontSize: 10, color: '#ffffff' }, data: divMarks }
      },
      {
        name: 'MA60',
        type: 'line',
        data: ma60,
        smooth: false,
        showSymbol: false,
        lineStyle: { width: 2.2, color: '#1f77b4' }
      },
      {
        name: '成交量',
        type: 'bar',
        xAxisIndex: 1,
        yAxisIndex: 1,
        data: vols
      }
    ]
  }, true);
}

function zoomChart(days) {
  if (!klineChart || !currentDetail?.bars?.length) return;
  const n = currentDetail.bars.length;
  const start = days >= n ? 0 : Math.max(0, Math.round((1 - days / n) * 100));
  klineChart.dispatchAction({ type: 'dataZoom', start, end: 100 });
}

function renderSafetyCards(m, fin) {
  const el = document.getElementById('drSafetyGrid');
  const cards = [
    {
      label: 'TTM 股息率（客观近12月）',
      val: m?.ttmDividendYieldPct != null ? `${m.ttmDividendYieldPct.toFixed(2)}%` : '-',
      sub: m?.latestPendingPlan || (m?.ttmDividendTotalYi != null ? `近12月分红 ${m.ttmDividendTotalYi} 亿` : '无近12月已实施分红'),
      cls: (m?.ttmDividendYieldPct || 0) >= 3.5 ? 'text-green' : ''
    },
    {
      label: '货币资金 vs 有息负债',
      val: m?.monetaryFundsYi != null ? `${m.monetaryFundsYi}亿 / ${m.interestBearingDebtYi ?? 0}亿` : '-',
      sub: m?.netCashYi != null ? `净现金：${fmtSigned(m.netCashYi, 2)} 亿` : '金融业/暂无明细',
      cls: (m?.netCashYi || 0) > 0 ? 'text-green' : (m?.netCashYi || 0) < 0 ? 'text-amber' : ''
    },
    {
      label: '现金短债比',
      val: m?.cashToShortDebt != null ? (m.cashToShortDebt >= 99 ? '无短期有息债' : `${m.cashToShortDebt.toFixed(2)}x`) : '-',
      sub: '建议 ≥ 1.0x 防流动性风险',
      cls: m?.cashToShortDebt == null ? '' : m.cashToShortDebt >= 1.5 ? 'text-green' : m.cashToShortDebt < 1 ? 'text-red' : 'text-amber'
    },
    {
      label: '自由现金流 (FCF)',
      val: m?.freeCashFlowYi != null ? `${m.freeCashFlowYi.toFixed(2)} 亿` : '-',
      sub: m?.fcfToTtmDividendRatio != null ? `对 TTM 分红覆盖率 ${m.fcfToTtmDividendRatio.toFixed(2)}x` : `最新财报：${fin?.reportDate || '-'}`,
      cls: (m?.freeCashFlowYi || 0) > 0 ? 'text-green' : 'text-red'
    },
    {
      label: '商誉占净资产比',
      val: m?.goodwillToEquityPct != null ? `${m.goodwillToEquityPct.toFixed(2)}%` : '0.00%',
      sub: fin?.goodwillYuan ? `商誉 ${(fin.goodwillYuan / 1e8).toFixed(2)} 亿` : '无商誉暴雷风险',
      cls: (m?.goodwillToEquityPct || 0) > 25 ? 'text-red' : 'text-green'
    },
    {
      label: '未分配利润（分红余粮）',
      val: m?.unassignedProfitYi != null ? `${m.unassignedProfitYi.toFixed(2)} 亿` : '-',
      sub: `扣非ROE ${fmtNum(m?.roeDeductPct, 1)}% · 负债率 ${fmtNum(m?.debtToAssetPct, 1)}%`,
      cls: (m?.unassignedProfitYi || 0) > 0 ? 'text-green' : 'text-red'
    }
  ];
  el.innerHTML = cards.map(c => `
    <div class="safety-item">
      <div class="s-label">${c.label}</div>
      <div class="s-val mono ${c.cls}">${esc(c.val)}</div>
      <div class="s-sub">${esc(c.sub)}</div>
    </div>`).join('');
}

function renderDivTable(divs) {
  const tbody = document.getElementById('drDivTbody');
  if (!divs.length) {
    tbody.innerHTML = '<tr><td colspan="7" class="empty-cell">暂无近 5 年分红记录</td></tr>';
    return;
  }
  tbody.innerHTML = divs.map(d => `<tr>
    <td class="mono">${esc(d.reportDate)}</td>
    <td><span class="badge">${esc(d.assignProgress)}</span></td>
    <td class="mono">${esc(d.exDividendDate || '-')}</td>
    <td class="num mono">${fmtNum(d.pretaxCashPer10, 3)}</td>
    <td class="num mono">${fmtNum((d.bonusSharePer10 || 0) + (d.transferSharePer10 || 0), 2)}</td>
    <td class="num mono">${d.totalCashYuan ? (d.totalCashYuan / 1e8).toFixed(2) : '-'}</td>
    <td>${esc(d.planProfile || '-')}</td>
  </tr>`).join('');
}

function renderFinTable(fins) {
  const tbody = document.getElementById('drFinTbody');
  if (!fins.length) {
    tbody.innerHTML = '<tr><td colspan="10" class="empty-cell">暂无财务记录</td></tr>';
    return;
  }
  tbody.innerHTML = fins.map(f => `<tr>
    <td class="mono">${esc(f.reportDate)}</td>
    <td class="num mono">${toYiStr(f.totalRevenueYuan)} <span class="subtext">(${fmtSigned(f.revenueYoyPct, 1)}%)</span></td>
    <td class="num mono">${toYiStr(f.deductNetprofitYuan)} <span class="subtext">(${fmtSigned(f.deductNetprofitYoyPct, 1)}%)</span></td>
    <td class="num mono">${fmtNum(f.roeDeductPct, 2)}%</td>
    <td class="num mono">${toYiStr(f.netcashOperateYuan)}</td>
    <td class="num mono ${(f.freeCashFlowYuan || 0) > 0 ? 'text-green' : 'text-red'}">${toYiStr(f.freeCashFlowYuan)}</td>
    <td class="num mono">${toYiStr(f.monetaryFundsYuan)}</td>
    <td class="num mono">${toYiStr(f.interestBearingDebtYuan)}</td>
    <td class="num mono">${f.cashToShortDebt != null ? (f.cashToShortDebt >= 99 ? '无短债' : `${f.cashToShortDebt.toFixed(2)}x`) : '-'}</td>
    <td class="num mono">${toYiStr(f.unassignedProfitYuan)}</td>
  </tr>`).join('');
}

async function copyAiPrompt() {
  if (!currentDetail) return;
  const s = currentDetail.stock;
  const m = currentDetail.metrics;
  const fin = currentDetail.financials?.[0];
  const prompt = [
    `请帮我针对 A 股标的【${s.name}（${s.secucode}，${s.industry || '未知行业'}）】联网检索最新公告、最新财报/业绩预告、资本开支计划与分红承诺，单独测算其【未来 12 个月动态股息率】并评估高股息可持续性与风险。`,
    ``,
    `本地数据库已有事实参考（截至 ${m?.tradeDate || '最新'}）：`,
    `- 最新收盘价：${fmtNum(s.latestClose, 2)} 元，总市值：${s.totalCapYuan ? (s.totalCapYuan / 1e8).toFixed(2) : '-'} 亿元，PE(TTM)：${fmtNum(s.peTtm, 2)}，PB：${fmtNum(s.pb, 2)}`,
    `- 技术面状态：${m?.breakoutTag || '-'}，MA60=${fmtNum(m?.ma60Qfq, 2)}，距高点回撤 ${fmtNum(m?.drawdownFromHighPct, 1)}%`,
    `- 客观 TTM 股息率：${m?.ttmDividendYieldPct != null ? m.ttmDividendYieldPct.toFixed(2) + '%' : '无'}（近12月已实施分红总额 ${m?.ttmDividendTotalYi ?? '-'} 亿）${m?.latestPendingPlan ? `；未实施预案：${m.latestPendingPlan}` : ''}`,
    `- 最新财报(${fin?.reportDate || '-'})：扣非净利同比 ${m?.deductProfitYoyPct != null ? fmtSigned(m.deductProfitYoyPct, 1) + '%' : '-'}，货币资金 ${m?.monetaryFundsYi ?? '-'} 亿，有息负债 ${m?.interestBearingDebtYi ?? '-'} 亿，净现金 ${m?.netCashYi ?? '-'} 亿，现金短债比 ${m?.cashToShortDebt ?? '-'}，自由现金流 ${m?.freeCashFlowYi ?? '-'} 亿，扣非ROE ${fmtNum(m?.roeDeductPct, 1)}%，商誉占净资产 ${fmtNum(m?.goodwillToEquityPct, 2)}%`,
    ``,
    `请重点分析：1）最新经营与业绩趋势（有无周期拐点或一次性损益）；2）公司分红政策、派息率稳定性与资本开支高峰是否过去；3）保守/中性/乐观三种情景下的动态股息率测算与核心风险点。`
  ].join('\n');

  try {
    await navigator.clipboard.writeText(prompt);
    showToast('已复制个股分析 Prompt！直接粘贴给 AI 即可测算动态股息率');
  } catch {
    showToast('复制失败，请检查浏览器剪贴板权限');
  }
}

async function quickTrackStock(secucode, name, latestClose) {
  const mode = confirm(`将【${name} (${secucode})】加入跟踪：\n点「确定」= 加入「持仓中」（启用-12%/MA60宽止损预警）\n点「取消」= 加入「观察中」`)
    ? 'HOLDING' : 'WATCHING';
  await saveWatchlistQuick(secucode, name, mode, latestClose > 0 ? latestClose : null);
}

async function quickAddFromDrawer(status) {
  if (!currentDetail) return;
  const s = currentDetail.stock;
  await saveWatchlistQuick(s.secucode, s.name, status, s.latestClose);
}

async function saveWatchlistQuick(secucode, name, status, defaultPrice) {
  try {
    const res = await fetch('/api/watchlist', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ secucode, status, entryPrice: defaultPrice || null, modelTag: 'SCREENER' })
    });
    const data = await res.json();
    if (!res.ok) { showToast(data.message || '添加失败'); return; }
    showToast(`已将【${name}】加入「${status === 'HOLDING' ? '持仓跟踪' : '重点观察'}」`);
    loadWatchlistBadge();
  } catch (err) {
    showToast('添加失败：' + err.message);
  }
}

function fmtNum(v, digits = 2) { return v == null || Number.isNaN(Number(v)) ? '-' : Number(v).toFixed(digits); }
function fmtSigned(v, digits = 1) {
  if (v == null || Number.isNaN(Number(v))) return '-';
  const n = Number(v);
  return `${n >= 0 ? '+' : ''}${n.toFixed(digits)}`;
}
function toYiStr(v) { return v == null ? '-' : (Number(v) / 1e8).toFixed(2); }
function fmtDuration(sec) {
  if (sec < 60) return `${sec.toFixed(1)}s`;
  const m = Math.floor(sec / 60);
  const s = Math.round(sec % 60);
  return `${m}分${s}秒`;
}
function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
