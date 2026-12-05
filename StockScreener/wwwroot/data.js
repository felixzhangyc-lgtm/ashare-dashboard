let sseSource = null;
let lastSyncStatus = 'IDLE';
let latestProgressEvent = null;
let waitingSopAfterSync = false;
let currentSopReport = null;
let activeSopPoolKey = null;
let sopLookbackDays = 3;

const BOARD_LABELS = {
  SH_MAIN: '沪主板',
  STAR: '科创板',
  SZ_MAIN: '深主板',
  CHINEXT: '创业板',
  BSE: '北交所'
};

const JOB_LABELS = {
  MACRO_UPDATE: '📊 拉取四维牛熊数据（写入 PG 19）',
  DAILY_INCREMENTAL: '📈 拉取个股最新数据（写入 PG 19）',
  SMART_INCREMENTAL: '🧭 日常 SOP 智能增量检查',
  FULL_DAILY_BOTH: '⚡ 定时同步全部（四维 + 个股）',
  FULL_INIT: '🗂️ 初始化/补全近5年个股全量',
  ADJ_FACTOR: '🧮 重算等比复权因子',
  STOCK_LIST: '📋 刷新股票清单',
  DIVIDENDS: '💰 同步分红除权',
  FINANCIALS: '📑 同步财务指标',
  QUICK_DEMO: '⚡ 快速试跑',
  IDLE: '当前无运行任务'
};

const STATUS_MAP = {
  IDLE: ['空闲', 'status-idle'],
  RUNNING: ['拉取中', 'status-running'],
  COMPLETED: ['已完成', 'status-completed'],
  FAILED: ['执行失败', 'status-failed'],
  CANCELLED: ['已暂停', 'status-cancelled']
};

document.addEventListener('DOMContentLoaded', () => {
  connectSyncStream();
  refreshAllPanels();
  setInterval(loadSchedulerStatus, 30000);
});

async function refreshAllPanels() {
  await Promise.all([loadMacroOverview(), loadStockOverview(), loadSchedulerStatus()]);
}

function connectSyncStream() {
  if (sseSource) sseSource.close();
  sseSource = new EventSource('/api/sync/stream');
  sseSource.onmessage = (e) => {
    try {
      const ev = JSON.parse(e.data);
      latestProgressEvent = ev;
      renderProgress(ev);
      if (lastSyncStatus === 'RUNNING' && ev.status !== 'RUNNING') {
        refreshAllPanels();
        if (waitingSopAfterSync) {
          waitingSopAfterSync = false;
          if (ev.status === 'COMPLETED') {
            loadSopReport(true);
          } else {
            showToast('数据增量未完整完成，仍可点击「仅按当前库表生成 SOP 扫池报告」查看结果');
          }
        }
      }
      lastSyncStatus = ev.status;
    } catch (_) {}
  };
  sseSource.onerror = () => {
    setTimeout(() => {
      if (sseSource && sseSource.readyState === EventSource.CLOSED) connectSyncStream();
    }, 3000);
  };
}

async function triggerJob(jobType, fullMode = false) {
  try {
    const res = await fetch('/api/sync/start', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ jobType, fullMode })
    });
    const data = await res.json();
    if (!res.ok) {
      showToast(data.message || '已有任务正在运行');
      return false;
    }
    showToast(`已启动：${JOB_LABELS[jobType] || jobType}`);
    return true;
  } catch (err) {
    showToast('启动任务失败：' + err.message);
    return false;
  }
}

async function runDailySop() {
  waitingSopAfterSync = true;
  const started = await triggerJob('SMART_INCREMENTAL', false);
  if (!started) {
    waitingSopAfterSync = false;
  }
}

async function cancelCurrentJob() {
  try {
    waitingSopAfterSync = false;
    const res = await fetch('/api/sync/cancel', { method: 'POST' });
    const data = await res.json();
    showToast(data.message || '已发送暂停指令');
  } catch (err) {
    showToast('暂停失败：' + err.message);
  }
}

function renderProgress(ev) {
  const running = ev.status === 'RUNNING';
  const [stText, stCls] = STATUS_MAP[ev.status] || [ev.status, 'status-idle'];

  const pill = document.getElementById('rptStatusPill');
  pill.textContent = stText;
  pill.className = `status-pill ${stCls}`;

  document.getElementById('rptJobLabel').textContent = JOB_LABELS[ev.jobType] || ev.jobType || '当前无运行任务';
  document.getElementById('rptStageText').textContent = ev.stageLabel && ev.stage !== 'IDLE' ? `阶段：${ev.stageLabel}` : '点击上方按钮手动拉取，或等待后台自动调度';
  document.getElementById('rptPercent').textContent = `${(ev.percent ?? 0).toFixed(1)}%`;
  document.getElementById('rptCounter').textContent = `${ev.completedItems ?? 0} / ${ev.totalItems ?? 0}`;

  const failEl = document.getElementById('rptFailed');
  failEl.textContent = `失败: ${ev.failedItems ?? 0}`;
  failEl.className = (ev.failedItems ?? 0) > 0 ? 'text-red' : 'text-muted';

  document.getElementById('rptElapsed').textContent = `耗时: ${fmtDuration(ev.elapsedSeconds ?? 0)}`;
  document.getElementById('rptEta').textContent = running && ev.etaSeconds > 1 ? `预计剩余: ${fmtDuration(ev.etaSeconds)}` : '';
  document.getElementById('rptProgressFill').style.width = `${ev.percent ?? 0}%`;
  document.getElementById('rptSummaryLine').textContent = ev.message || '等待触发';
  document.getElementById('btnCancelJob').disabled = !running;

  renderCurrentLogs();
}

function renderCurrentLogs() {
  const box = document.getElementById('rptLogConsole');
  const logs = latestProgressEvent?.recentLogs || [];
  if (!logs.length) {
    box.innerHTML = '<div class="log-line log-INFO">等待任务启动...</div>';
    return;
  }

  const compact = document.getElementById('chkCompactLogs').checked;
  const filtered = compact
    ? logs.filter((l, idx) =>
        l.level !== 'INFO' ||
        idx === 0 ||
        idx >= logs.length - 3 ||
        /任务启动|开始|完成|阶段|已生成|已更新|跳过|新鲜度|断点续传|总耗时/.test(l.text))
    : logs;

  const list = filtered.length ? filtered : logs.slice(-6);
  box.innerHTML = list
    .map(l => `<div class="log-line log-${escapeHtml(l.level)}"><span class="log-time">${escapeHtml(l.time)}</span>[${escapeHtml(l.level)}] ${escapeHtml(l.text)}</div>`)
    .join('');
  box.scrollTop = box.scrollHeight;
}

// ==================== 日常 SOP 报告与 AI Prompt 生成 ====================
function setSopWindow(days) {
  sopLookbackDays = days;
  document.querySelectorAll('#sopWindowGroup .seg-btn').forEach(btn => {
    btn.classList.toggle('active', Number(btn.dataset.days) === days);
  });
  loadSopReport(false);
}

async function loadSopReport(scrollIntoView = false) {
  const sec = document.getElementById('sopSection');
  sec.classList.remove('hidden');
  const days = sopLookbackDays || 3;
  const label = days === 1 ? '当日触发' : `${days}日内触发`;
  document.getElementById('sopSubtitle').textContent = `正在按「${label}」扫描 PostgreSQL 19 选股池...`;

  try {
    const res = await fetch(`/api/sop/report?lookbackDays=${days}`);
    const report = await res.json();
    currentSopReport = report;
    renderSopReport(report);
    if (scrollIntoView) {
      sec.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
    showToast(`SOP 扫池完成（${label}，耗时 ${report.elapsedMs}ms）`);
  } catch (err) {
    document.getElementById('sopSubtitle').textContent = 'SOP 扫池失败：' + err.message;
  }
}

function renderSopReport(r) {
  const winTxt = r.lookbackDays === 1 ? '当日触发（仅最后交易日）' : `${r.lookbackDays}日内触发（近${r.lookbackDays}日任一天满足）`;
  document.getElementById('sopSubtitle').textContent =
    `目标已收盘交易日 ${r.targetClosedDate} · 窗口：${winTxt} · 扫池耗时 ${r.elapsedMs}ms · 实时计算自本地 PostgreSQL 19`;

  const g = r.macroGate;
  const step1Ok = r.macroUpToDate && r.stockUpToDate;
  const step1Detail = `四维 ${r.macroLatestDate || '-'} (${r.macroUpToDate ? '最新' : '落后'}) ｜ 个股 ${r.stockLatestDate || '-'} (${r.stockUpToDate ? '最新' : '落后'})`;

  const recPools = (r.pools || []).filter(p => p.recommended && p.totalMatched > 0);
  const totalUnique = new Set((r.pools || []).flatMap(p => p.rows.map(x => x.secucode))).size;

  document.getElementById('sopStepper').innerHTML = `
    <div class="sop-step ${step1Ok ? 'done' : 'warn'}">
      <div class="sop-step-num">STEP 1 · 智能增量</div>
      <div class="sop-step-title">${step1Ok ? '✅ 数据已是最新' : '⚠️ 部分数据待更新'}</div>
      <div class="sop-step-desc mono">${escapeHtml(step1Detail)}</div>
    </div>
    <div class="sop-step ${g.gateStatus === 'RED_OVERHEAT' ? 'danger' : g.gateStatus === 'AMBER_WATCH' ? 'warn' : 'done'}">
      <div class="sop-step-num">STEP 2 · 闸门红绿灯</div>
      <div class="sop-step-title">${escapeHtml(g.gateLabel)}</div>
      <div class="sop-step-desc">景气分 ${g.score != null ? g.score.toFixed(1) : '-'} · 全A换手MA20 ${g.ashareTurnoverMa20 != null ? g.ashareTurnoverMa20.toFixed(2) + '%' : '-'}</div>
    </div>
    <div class="sop-step done">
      <div class="sop-step-num">STEP 3 · 优先级扫池</div>
      <div class="sop-step-title">命中 ${totalUnique} 只候选</div>
      <div class="sop-step-desc">${recPools.length ? '优先关注：' + recPools.map(p => `${p.key}(${p.totalMatched})`).join(' · ') : '当前推荐池暂未命中'}</div>
    </div>
    <div class="sop-step done">
      <div class="sop-step-num">STEP 4 · AI 算动态股息</div>
      <div class="sop-step-title">Prompt 已就绪</div>
      <div class="sop-step-desc">支持整池批量复制或单股复制，交 AI 查公告与动态派息</div>
    </div>
    <div class="sop-step done">
      <div class="sop-step-num">STEP 5 · 交易纪律</div>
      <div class="sop-step-title">40~60日 · 宽止损</div>
      <div class="sop-step-desc">尾盘/次日开盘买 · -12%或跌破MA60下5%宽止损</div>
    </div>
  `;

  const banner = document.getElementById('sopGateBanner');
  banner.className = `gate-banner ${g.gateStatus === 'RED_OVERHEAT' ? 'gate-red' : g.gateStatus === 'AMBER_WATCH' ? 'gate-amber' : 'gate-green'}`;
  banner.innerHTML = `<strong>${escapeHtml(r.gateAdvice)}</strong><span class="subtext">${escapeHtml(g.gateDetail || '')}</span>`;

  // Default select first recommended pool with matches, else first pool
  if (!activeSopPoolKey || !(r.pools || []).some(p => p.key === activeSopPoolKey)) {
    const firstWithRows = (r.pools || []).find(p => p.recommended && p.totalMatched > 0)
      || (r.pools || []).find(p => p.totalMatched > 0)
      || (r.pools || [])[0];
    activeSopPoolKey = firstWithRows?.key || null;
  }

  renderSopPoolTabsAndTable();
}

function selectSopPool(key) {
  activeSopPoolKey = key;
  renderSopPoolTabsAndTable();
}

function renderSopPoolTabsAndTable() {
  if (!currentSopReport) return;
  const pools = currentSopReport.pools || [];
  document.getElementById('sopPoolTabs').innerHTML = pools.map(p => `
    <button class="sop-tab ${p.key === activeSopPoolKey ? 'active' : ''}" onclick="selectSopPool('${escapeHtml(p.key)}')">
      <span>P${p.priority} · ${escapeHtml(p.title)}</span>
      <span class="sop-count ${p.totalMatched > 0 ? 'has' : ''}">${p.totalMatched}</span>
    </button>
  `).join('');

  const cur = pools.find(p => p.key === activeSopPoolKey) || pools[0];
  if (!cur) return;

  document.getElementById('sopPoolDesc').textContent = `${cur.subtitle}（当前共命中 ${cur.totalMatched} 只）`;
  document.getElementById('btnCopyPoolPrompt').disabled = cur.rows.length === 0;

  const tbody = document.getElementById('sopRowsBody');
  if (!cur.rows.length) {
    tbody.innerHTML = '<tr><td colspan="9" class="empty-cell">该优先级池当前无符合条件的突破标的，可切换其他优先级池查看</td></tr>';
    return;
  }

  tbody.innerHTML = cur.rows.map((s, idx) => `
    <tr>
      <td>
        <div class="cell-main">${escapeHtml(s.name)} <span class="mono subtext">${escapeHtml(s.symbol)}</span></div>
        <div class="cell-sub mono">${escapeHtml(s.secucode)}</div>
      </td>
      <td>
        <span class="badge">${escapeHtml(BOARD_LABELS[s.board] || s.board)}</span> <span class="subtext">${escapeHtml(s.industry || '-')}</span>
        ${s.industryMarginTag ? `<div class="cell-sub mono ${(s.industryMarginDelta20dYi || 0) >= 0 ? 'text-green' : 'text-red'}">${escapeHtml(s.industryMarginTag)}</div>` : ''}
      </td>
      <td class="mono">
        <div class="cell-main">${fmtDec(s.latestClose, 2)}</div>
        <div class="cell-sub">${s.totalCapYi != null ? s.totalCapYi.toFixed(1) + '亿' : '-'}</div>
      </td>
      <td>
        <span class="tag tag-green">${escapeHtml(s.breakoutTag)}</span>
        ${s.entryStatusTag ? `<div class="cell-sub">${escapeHtml(s.entryStatusTag)}${s.daysSinceBreak > 0 && s.retSinceTriggerPct != null ? ` · 至今${fmtSigned(s.retSinceTriggerPct, 1)}%` : ''}</div>` : ''}
        <div class="cell-sub mono">斜率 ${fmtSigned(s.ma60Slope20dPct, 1)}% · 触发涨 ${fmtSigned(s.breakDayRetPct, 1)}%</div>
      </td>
      <td class="mono">
        <div>-${fmtDec(s.drawdownFromHighPct, 1)}%</div>
        <div class="cell-sub">筑底 ${s.daysBelowBeforeBreak}日</div>
      </td>
      <td class="mono">
        <strong class="${(s.ttmDividendYieldPct || 0) >= 2.5 ? 'text-green' : ''}">${s.ttmDividendYieldPct != null ? s.ttmDividendYieldPct.toFixed(2) + '%' : '-'}</strong>
        <div class="cell-sub">${s.ttmDividendCount > 0 ? `近12月${s.ttmDividendCount}次` : '无实施'}</div>
      </td>
      <td class="mono">
        <div class="${(s.netCashYi || 0) > 0 ? 'text-green' : 'text-red'}">${s.netCashYi != null ? (s.netCashYi > 0 ? '+' : '') + s.netCashYi.toFixed(1) + '亿' : '-'}</div>
        <div class="cell-sub">短债比 ${s.cashToShortDebt != null ? (s.cashToShortDebt >= 99 ? '无短债' : s.cashToShortDebt.toFixed(2) + 'x') : '-'}</div>
      </td>
      <td class="mono ${(s.freeCashFlowYi || 0) > 0 ? 'text-green' : 'text-red'}">
        ${s.freeCashFlowYi != null ? (s.freeCashFlowYi > 0 ? '+' : '') + s.freeCashFlowYi.toFixed(2) + '亿' : '-'}
        <div class="cell-sub">${s.deductProfitYoyPct != null ? `扣非${fmtSigned(s.deductProfitYoyPct, 1)}%` : `覆息 ${s.fcfToTtmDividendRatio != null ? s.fcfToTtmDividendRatio.toFixed(2) + 'x' : '-'}`}</div>
      </td>
      <td>
        <div style="display:flex;gap:5px;flex-wrap:wrap">
          <button class="btn btn-primary btn-xs" onclick="copySingleStockPrompt('${escapeHtml(cur.key)}', ${idx})">🤖 Prompt</button>
          <button class="btn btn-ghost btn-xs" onclick="trackFromSop('${escapeHtml(s.secucode)}', '${escapeHtml(s.name)}', '${escapeHtml(cur.key)}', ${s.latestClose || 0})">⭐ 跟踪</button>
          <a href="/?stock=${encodeURIComponent(s.secucode)}" class="btn btn-ghost btn-xs" style="text-decoration:none">📈 K线</a>
        </div>
      </td>
    </tr>
  `).join('');
}

async function copyCurrentPoolPrompt() {
  if (!currentSopReport) return;
  const cur = (currentSopReport.pools || []).find(p => p.key === activeSopPoolKey);
  if (!cur || !cur.rows.length) {
    showToast('当前池没有候选标的');
    return;
  }
  const g = currentSopReport.macroGate;
  const topRows = cur.rows.slice(0, 15);
  const lines = [
    `请帮我对【小笨熊选股系统 v1.0】今日日常 SOP 扫池结果做二次排雷与【未来12个月动态股息率】测算排序。`,
    ``,
    `一、当前宏观闸门状态（PostgreSQL 19 实时数据，截至 ${g.date || g.turnoverDate || '-'}）：`,
    `- 闸门判定：${g.gateLabel}（景气分=${g.score != null ? g.score.toFixed(1) : '-'} / 状态=${g.state || '-'} / 全A换手MA20=${g.ashareTurnoverMa20 != null ? g.ashareTurnoverMa20.toFixed(2) + '%' : '-'}）`,
    `- 当前选股池：P${cur.priority} ${cur.title}（共命中 ${cur.totalMatched} 只，以下列出前 ${topRows.length} 只按客观 TTM 股息率排序）`,
    ``,
    `二、候选标的本地客观数据清单（请勿轻信静态 TTM，需结合最新公告与业绩预告核算动态股息率）：`
  ];

  topRows.forEach((s, i) => {
    lines.push(
      `${i + 1}. ${s.name}（${s.secucode}，${BOARD_LABELS[s.board] || s.board}/${s.industry || '未知行业'}${s.industryMarginTag ? ` · ${s.industryMarginTag}` : ''}）| 现价 ${fmtDec(s.latestClose, 2)} 元，总市值 ${fmtDec(s.totalCapYi, 1)} 亿，PE ${fmtDec(s.peTtm, 1)}，PB ${fmtDec(s.pb, 2)} | ${s.breakoutTag}${s.entryStatusTag ? ` [${s.entryStatusTag}]` : ''}${s.daysSinceBreak > 0 && s.retSinceTriggerPct != null ? `（触发至今${fmtSigned(s.retSinceTriggerPct, 1)}%）` : ''}（触发日涨${fmtSigned(s.breakDayRetPct, 1)}%，MA60斜率${fmtSigned(s.ma60Slope20dPct, 1)}%，回撤-${fmtDec(s.drawdownFromHighPct, 1)}%，筑底${s.daysBelowBeforeBreak}日）| 客观TTM股息率 ${fmtDec(s.ttmDividendYieldPct, 2)}% | 扣非净利同比 ${s.deductProfitYoyPct != null ? fmtSigned(s.deductProfitYoyPct, 1) + '%' : '-'}，净现金 ${fmtSigned(s.netCashYi, 1)} 亿，现金短债比 ${s.cashToShortDebt != null ? (s.cashToShortDebt >= 99 ? '无短债' : s.cashToShortDebt.toFixed(2) + 'x') : '-'}，自由现金流 ${fmtSigned(s.freeCashFlowYi, 2)} 亿，扣非ROE ${fmtDec(s.roeDeductPct, 1)}%，商誉占比 ${fmtDec(s.goodwillToEquityPct, 1)}%${s.latestPendingPlan ? ` | 最新预案：${s.latestPendingPlan}` : ''}`
    );
  });

  lines.push(
    ``,
    `三、请按以下维度联网核验并输出最终精选排序（优先挑出最值得在次日开盘/尾盘介入的 2~3 只）：`,
    `1. 剔除「周期见顶 / 一次性大额分红 / 业绩预告大幅下滑 / 大股东减持或定增摊薄」陷阱；`,
    `2. 结合最新季报利润同比、资本开支周期与分红承诺，分别给出保守/中性两种情景下的【动态预期股息率】；`,
    `3. 对比现金流造血能力与资产负债安全垫，按「确定性从高到低」给出最终 Top 3 推荐理由与核心风险点。`
  );

  await copyText(lines.join('\n'), `已复制【${cur.title}】前 ${topRows.length} 只候选股汇总 Prompt！`);
}

async function copySingleStockPrompt(poolKey, idx) {
  if (!currentSopReport) return;
  const cur = (currentSopReport.pools || []).find(p => p.key === poolKey);
  const s = cur?.rows?.[idx];
  if (!s) return;

  const prompt = [
    `请帮我针对 A 股标的【${s.name}（${s.secucode}，${s.industry || '未知行业'}）】联网检索最新公告、最新财报/业绩预告、资本开支计划与分红承诺，单独测算其【未来 12 个月动态股息率】并评估高股息可持续性与风险。`,
    ``,
    `本地 PostgreSQL 19 客观事实参考（截至 ${s.tradeDate || '最新'}，命中池：${cur.title}）：`,
    `- 最新收盘价：${fmtDec(s.latestClose, 2)} 元，总市值：${fmtDec(s.totalCapYi, 2)} 亿元，PE(TTM)：${fmtDec(s.peTtm, 2)}，PB：${fmtDec(s.pb, 2)}`,
    `- 技术面状态：${s.breakoutTag}，MA60=${fmtDec(s.ma60Qfq, 2)}，MA60斜率=${fmtSigned(s.ma60Slope20dPct, 1)}%，距高点回撤 -${fmtDec(s.drawdownFromHighPct, 1)}%，筑底 ${s.daysBelowBeforeBreak} 日`,
    `- 客观 TTM 股息率：${s.ttmDividendYieldPct != null ? s.ttmDividendYieldPct.toFixed(2) + '%' : '无'}（近12月已实施分红总额 ${fmtDec(s.ttmDividendTotalYi, 2)} 亿）${s.latestPendingPlan ? `；未实施预案：${s.latestPendingPlan}` : ''}`,
    `- 最新财报(${s.latestFinancialDate || '-'})：扣非净利同比 ${s.deductProfitYoyPct != null ? fmtSigned(s.deductProfitYoyPct, 1) + '%' : '-'}，货币资金 ${fmtDec(s.monetaryFundsYi, 2)} 亿，有息负债 ${fmtDec(s.interestBearingDebtYi, 2)} 亿，净现金 ${fmtSigned(s.netCashYi, 2)} 亿，现金短债比 ${s.cashToShortDebt != null ? (s.cashToShortDebt >= 99 ? '无短债' : s.cashToShortDebt.toFixed(2) + 'x') : '-'}，自由现金流 ${fmtSigned(s.freeCashFlowYi, 2)} 亿，扣非ROE ${fmtDec(s.roeDeductPct, 1)}%，商誉占净资产 ${fmtDec(s.goodwillToEquityPct, 2)}%${s.industryMarginTag ? `；所属行业近20日融资：${s.industryMarginTag}` : ''}`,
    ``,
    `请重点分析：1）最新经营与业绩趋势（有无周期拐点或一次性损益）；2）公司分红政策、派息率稳定性与资本开支高峰是否过去；3）保守/中性/乐观三种情景下的动态股息率测算与核心风险点。`
  ].join('\n');

  await copyText(prompt, `已复制【${s.name}】单股 AI 核验 Prompt！`);
}

async function copyText(text, okMsg) {
  try {
    await navigator.clipboard.writeText(text);
    showToast(okMsg);
  } catch {
    showToast('复制失败，请检查浏览器剪贴板权限');
  }
}

async function trackFromSop(secucode, name, modelTag, latestClose) {
  const status = confirm(`将【${name} (${secucode})】加入跟踪：\n点「确定」= 持仓中（启用止盈/宽止损预警）\n点「取消」= 观察中`) ? 'HOLDING' : 'WATCHING';
  try {
    const res = await fetch('/api/watchlist', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ secucode, status, modelTag, entryPrice: latestClose > 0 ? latestClose : null })
    });
    const d = await res.json();
    if (!res.ok) { showToast(d.message || '添加失败'); return; }
    showToast(`已将【${name}】加入「${status === 'HOLDING' ? '持仓跟踪' : '重点观察'}」`);
  } catch (err) {
    showToast('添加失败：' + err.message);
  }
}

async function testDesktopNotify() {
  try {
    const res = await fetch('/api/notify/test', { method: 'POST' });
    const d = await res.json();
    showToast(d.message || '已发送测试通知');
  } catch (err) {
    showToast('测试通知失败：' + err.message);
  }
}

// ==================== 调度 & 库表总览 ====================
async function loadSchedulerStatus() {
  try {
    const res = await fetch('/api/scheduler/status');
    const s = await res.json();
    renderScheduler(s);
  } catch (_) {}
}

function renderScheduler(s) {
  const toggle = document.getElementById('schedToggle');
  toggle.checked = !!s.enabled;
  document.getElementById('schedToggleLabel').textContent = s.enabled ? '自动拉取已开启' : '自动拉取已暂停';

  document.getElementById('schedNextTime').textContent = s.enabled ? (s.nextRunBeijing || '-') : '已暂停';
  document.getElementById('schedCountdown').textContent = s.enabled
    ? (s.countdownText ? `距离 ${s.nextSlotTime} 档位约 ${s.countdownText}` : '')
    : '开启开关后将按原交易日 5 档自动拉取';

  if (s.lastRunAt) {
    document.getElementById('schedLastTime').textContent = `${fmtDateTime(s.lastRunAt)}（${s.lastTriggeredSlot || '-'}档）`;
    document.getElementById('schedLastDetail').textContent = `${JOB_LABELS[s.lastRunJobType] || s.lastRunJobType || ''} · ${s.lastRunMessage || s.lastRunStatus || ''}`;
  } else {
    document.getElementById('schedLastTime').textContent = '暂无自动触发记录';
    document.getElementById('schedLastDetail').textContent = '服务运行期间将在交易日指定时刻自动触发';
  }

  const tbody = document.getElementById('schedSlotsBody');
  tbody.innerHTML = (s.slots || []).map(sl => `
    <tr>
      <td class="mono"><strong>${escapeHtml(sl.timeBeijing)}</strong></td>
      <td><span class="tag ${sl.jobType === 'MACRO_UPDATE' ? 'tag-blue' : 'tag-green'}">${escapeHtml(sl.scopeLabel)}</span></td>
      <td class="mono text-muted">${escapeHtml(sl.jobType)}</td>
      <td style="white-space:normal">${escapeHtml(sl.purpose)}</td>
    </tr>
  `).join('');
}

async function toggleScheduler(enabled) {
  try {
    const res = await fetch('/api/scheduler/toggle', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ enabled })
    });
    const s = await res.json();
    renderScheduler(s);
    showToast(enabled ? '后台自动定时拉取已开启' : '后台自动定时拉取已暂停');
  } catch (err) {
    showToast('切换调度状态失败：' + err.message);
  }
}

async function loadMacroOverview() {
  try {
    const res = await fetch('/api/macro-overview');
    const data = await res.json();
    document.getElementById('macroTotalSub').textContent = `共 7 张宏观表，累计 ${fmtNum(data.totalMacroRows)} 行数据已入库 PG 19`;

    const b = data.latestRegime;
    if (b && b.available) {
      document.getElementById('macroLatestBadge').textContent = `景气分 ${b.score != null ? b.score.toFixed(1) : '-'} · ${b.state || '-'}`;
      const gateEl = document.getElementById('dmGateBadge');
      const gateCls = b.gateStatus === 'RED_OVERHEAT' ? 'macro-bear' : b.gateStatus === 'AMBER_WATCH' ? 'macro-neutral' : 'macro-bull';
      gateEl.className = `macro-pill ${gateCls}`;
      gateEl.title = b.gateDetail || '';
      gateEl.innerHTML = `<strong>${escapeHtml(b.gateLabel)}</strong><span>(${escapeHtml(b.date || b.turnoverDate || '-')})</span>`;
    }

    const tbody = document.getElementById('macroTablesBody');
    tbody.innerHTML = (data.tables || []).map(t => `
      <tr>
        <td><strong>${escapeHtml(t.label)}</strong></td>
        <td class="mono text-muted">${escapeHtml(t.tableName)}</td>
        <td class="mono ${t.rowCount > 0 ? 'text-green' : 'text-red'}">${fmtNum(t.rowCount)}</td>
        <td class="mono text-muted">${t.earliestDate && t.latestDate ? `${t.earliestDate} ~ ${t.latestDate}` : '未入库'}</td>
      </tr>
    `).join('');
  } catch (err) {
    document.getElementById('macroTablesBody').innerHTML = `<tr><td colspan="4" class="empty-cell">读取失败：${escapeHtml(err.message)}</td></tr>`;
  }
}

async function loadStockOverview() {
  try {
    const res = await fetch('/api/overview');
    const ov = await res.json();
    const initPct = ov.totalStocks > 0 ? ((ov.initializedStocks / ov.totalStocks) * 100).toFixed(1) : '0.0';
    document.getElementById('stockTotalSub').textContent = `覆盖沪深京 ${fmtNum(ov.totalStocks)} 只股票（5年日线初始化率 ${initPct}%）`;
    document.getElementById('stockLatestDateBadge').textContent = ov.latestBarDate ? `最新日线 ${ov.latestBarDate}` : '未入库';

    const rows = [
      { label: '全市场股票清单', table: 'stocks', count: ov.totalStocks, range: `沪深京 5 大板块（已初始化 ${fmtNum(ov.initializedStocks)} 只）` },
      { label: '近 5 年日线与复权因子', table: 'daily_bars', count: ov.totalDailyBars, range: ov.earliestBarDate && ov.latestBarDate ? `${ov.earliestBarDate} ~ ${ov.latestBarDate}` : '-' },
      { label: '分红除权明细', table: 'dividends', count: ov.totalDividends, range: '近 5 年实施分配 + 预案' },
      { label: '季报核心财务与排雷指标', table: 'financials', count: ov.totalFinancials, range: ov.latestReportDate ? `最新报告期 ${ov.latestReportDate}` : '-' }
    ];

    document.getElementById('stockTablesBody').innerHTML = rows.map(r => `
      <tr>
        <td><strong>${escapeHtml(r.label)}</strong></td>
        <td class="mono text-muted">${escapeHtml(r.table)}</td>
        <td class="mono ${r.count > 0 ? 'text-green' : 'text-red'}">${fmtNum(r.count)}</td>
        <td class="mono text-muted">${escapeHtml(r.range)}</td>
      </tr>
    `).join('');

    renderHistoryJobs(ov.recentJobs || []);
  } catch (err) {
    document.getElementById('stockTablesBody').innerHTML = `<tr><td colspan="4" class="empty-cell">读取失败：${escapeHtml(err.message)}</td></tr>`;
  }
}

function renderHistoryJobs(jobs) {
  const tbody = document.getElementById('historyJobsBody');
  if (!jobs.length) {
    tbody.innerHTML = '<tr><td colspan="6" class="empty-cell">暂无历史执行报告</td></tr>';
    return;
  }
  tbody.innerHTML = jobs.map(j => {
    const [stText, stCls] = STATUS_MAP[j.status] || [j.status, 'status-idle'];
    const dur = j.finishedAt && j.startedAt
      ? fmtDuration((new Date(j.finishedAt) - new Date(j.startedAt)) / 1000)
      : (j.status === 'RUNNING' ? '进行中' : '-');
    return `
      <tr>
        <td class="mono">${fmtDateTime(j.startedAt)}</td>
        <td><strong>${escapeHtml(JOB_LABELS[j.jobType] || j.jobType)}</strong></td>
        <td><span class="status-pill ${stCls}">${stText}</span></td>
        <td class="mono">${j.completedItems ?? 0} / ${j.totalItems ?? 0} <span class="${(j.failedItems ?? 0) > 0 ? 'text-red' : 'text-muted'}">(败 ${j.failedItems ?? 0})</span></td>
        <td class="mono">${dur}</td>
        <td style="white-space:normal;max-width:360px">${escapeHtml(j.message || '-')}</td>
      </tr>
    `;
  }).join('');
}

function fmtNum(n) { return n == null ? '-' : Number(n).toLocaleString('zh-CN'); }
function fmtDec(v, d = 2) { return v == null || Number.isNaN(Number(v)) ? '-' : Number(v).toFixed(d); }
function fmtSigned(v, d = 1) {
  if (v == null || Number.isNaN(Number(v))) return '-';
  const n = Number(v);
  return `${n >= 0 ? '+' : ''}${n.toFixed(d)}`;
}
function fmtDuration(sec) {
  sec = Math.max(0, Math.round(sec));
  if (sec < 60) return `${sec}秒`;
  const m = Math.floor(sec / 60), s = sec % 60;
  return m < 60 ? `${m}分${s}秒` : `${Math.floor(m / 60)}时${m % 60}分`;
}
function fmtDateTime(iso) {
  if (!iso) return '-';
  const d = new Date(iso);
  if (isNaN(d)) return iso;
  const p = v => String(v).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
}
function escapeHtml(s) {
  return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
let toastTimer = null;
function showToast(msg) {
  const t = document.getElementById('toast');
  t.textContent = msg;
  t.classList.remove('hidden');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.classList.add('hidden'), 3200);
}
