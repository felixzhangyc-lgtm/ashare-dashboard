let wlData = null;
let currentFilter = 'ACTIVE';

document.addEventListener('DOMContentLoaded', () => {
  loadWatchlist();
});

async function loadWatchlist() {
  try {
    const res = await fetch('/api/watchlist');
    wlData = await res.json();
    renderSummary(wlData);
    renderTable();
  } catch (err) {
    document.getElementById('wlTbody').innerHTML = `<tr><td colspan="9" class="empty-cell">加载失败：${esc(err.message)}</td></tr>`;
  }
}

function renderSummary(d) {
  document.getElementById('kpiHoldings').textContent = d.holdingCount ?? 0;
  const pnl = d.avgHoldingPnlPct;
  const pnlEl = document.getElementById('kpiAvgPnl');
  pnlEl.innerHTML = pnl != null
    ? `平均浮盈亏：<strong class="${pnl >= 0 ? 'text-green' : 'text-red'}">${pnl >= 0 ? '+' : ''}${pnl.toFixed(2)}%</strong>`
    : '平均浮盈亏：-';

  document.getElementById('kpiWatching').textContent = d.watchingCount ?? 0;
  const alEl = document.getElementById('kpiAlerts');
  alEl.textContent = d.alertCount ?? 0;
  alEl.className = `stat-value mono ${(d.alertCount || 0) > 0 ? 'text-red' : 'text-green'}`;
  document.getElementById('kpiClosed').textContent = d.closedCount ?? 0;

  const g = d.macroGate;
  if (g && g.available) {
    const el = document.getElementById('wlGateBadge');
    const cls = g.gateStatus === 'RED_OVERHEAT' ? 'macro-bear' : g.gateStatus === 'AMBER_WATCH' ? 'macro-neutral' : 'macro-bull';
    el.className = `macro-pill ${cls}`;
    el.title = g.gateDetail || '';
    el.innerHTML = `<strong>${esc(g.gateLabel)}</strong><span>(景气 ${g.score != null ? g.score.toFixed(1) : '-'})</span>`;
  }
}

function setWlFilter(f) {
  currentFilter = f;
  document.querySelectorAll('#wlFilterGroup .seg-btn').forEach(b => b.classList.toggle('active', b.dataset.filter === f));
  renderTable();
}

function renderTable() {
  const tbody = document.getElementById('wlTbody');
  const all = wlData?.items || [];
  const rows = all.filter(x => {
    if (currentFilter === 'ACTIVE') return x.status !== 'CLOSED';
    return x.status === currentFilter;
  });

  if (!rows.length) {
    tbody.innerHTML = '<tr><td colspan="9" class="empty-cell">暂无记录。可在上方手动添加，或在选股工作台 / 日常 SOP 中点击「⭐ 跟踪」一键加入。</td></tr>';
    return;
  }

  tbody.innerHTML = rows.map(x => {
    const pnlCls = x.pnlPct == null ? '' : x.pnlPct >= 0 ? 'text-green' : 'text-red';
    const stTag = x.status === 'HOLDING'
      ? '<span class="tag tag-blue">持仓中</span>'
      : x.status === 'WATCHING'
        ? '<span class="tag tag-green">观察中</span>'
        : '<span class="badge">已平仓</span>';

    const alertCls = x.alertLevel === 'DANGER' ? 'status-failed'
      : x.alertLevel === 'TAKE_PROFIT' ? 'status-completed'
      : x.alertLevel === 'WARNING' ? 'status-cancelled'
      : 'status-idle';

    const actions = [];
    if (x.status === 'WATCHING') {
      actions.push(`<button class="btn btn-primary btn-xs" onclick="convertToHolding(${x.id}, ${x.latestClose || x.entryPrice})">转持仓</button>`);
    }
    if (x.status === 'HOLDING') {
      actions.push(`<button class="btn btn-ghost btn-xs" onclick="closePosition(${x.id}, ${x.latestClose || x.entryPrice})">平仓归档</button>`);
    }
    actions.push(`<a href="/?stock=${encodeURIComponent(x.secucode)}" class="btn btn-ghost btn-xs" style="text-decoration:none">📈 K线</a>`);
    actions.push(`<button class="btn btn-danger btn-xs" onclick="deleteItem(${x.id}, '${esc(x.name)}')">删</button>`);

    return `
      <tr>
        <td>
          <div class="cell-main">${esc(x.name)} <span class="mono subtext">${esc(x.symbol)}</span></div>
          <div class="cell-sub">${esc(x.industry || '-')} · ${esc(x.secucode)}</div>
        </td>
        <td>
          ${stTag}
          <div class="cell-sub mono">${esc(x.modelTag || '-')}</div>
        </td>
        <td class="mono">
          <div class="cell-main">${Number(x.entryPrice).toFixed(2)}</div>
          <div class="cell-sub">${esc(x.entryDate)}</div>
        </td>
        <td class="mono">
          <div class="cell-main">${x.status === 'CLOSED' && x.closedPrice != null ? Number(x.closedPrice).toFixed(2) : (x.latestClose != null ? Number(x.latestClose).toFixed(2) : '-')}</div>
          <div class="cell-sub ${pnlCls}"><strong>${x.pnlPct != null ? (x.pnlPct >= 0 ? '+' : '') + x.pnlPct.toFixed(2) + '%' : '-'}</strong></div>
        </td>
        <td class="mono">
          <div class="cell-main">${x.tradingDaysHeld} 交易日</div>
          <div class="cell-sub">目标 40~60 日</div>
        </td>
        <td class="mono">
          <div>MA60: ${x.latestMa60Qfq != null ? x.latestMa60Qfq.toFixed(2) : '-'} (${x.aboveMa60Pct != null ? (x.aboveMa60Pct >= 0 ? '+' : '') + x.aboveMa60Pct.toFixed(1) + '%' : '-'})</div>
          <div class="cell-sub ${x.consecDaysBelowMa60Minus5 >= 3 ? 'text-red' : ''}">破MA60下5%：${x.consecDaysBelowMa60Minus5}/5日</div>
        </td>
        <td style="white-space:normal;max-width:250px">
          <span class="status-pill ${alertCls}">${esc(x.alertLabel)}</span>
          <div class="cell-sub" style="margin-top:3px">${esc(x.alertDetail)}</div>
        </td>
        <td style="white-space:normal;max-width:190px;font-size:12px;color:var(--muted)">${esc(x.notes || '-')}</td>
        <td><div style="display:flex;gap:4px;flex-wrap:wrap">${actions.join('')}</div></td>
      </tr>
    `;
  }).join('');
}

async function addWatchlistItem() {
  const secucode = document.getElementById('wlCode').value.trim();
  if (!secucode) { showToast('请输入股票代码'); return; }

  const priceRaw = document.getElementById('wlPrice').value.trim();
  const dateRaw = document.getElementById('wlDate').value.trim();
  const payload = {
    secucode,
    status: document.getElementById('wlStatus').value,
    modelTag: document.getElementById('wlModel').value,
    entryPrice: priceRaw ? parseFloat(priceRaw) : null,
    entryDate: dateRaw || null,
    notes: document.getElementById('wlNotes').value.trim() || null
  };

  try {
    const res = await fetch('/api/watchlist', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    const data = await res.json();
    if (!res.ok) { showToast(data.message || '添加失败'); return; }
    document.getElementById('wlCode').value = '';
    document.getElementById('wlPrice').value = '';
    document.getElementById('wlNotes').value = '';
    showToast('已加入跟踪并写入 PostgreSQL 19');
    await loadWatchlist();
  } catch (err) {
    showToast('添加失败：' + err.message);
  }
}

async function convertToHolding(id, defaultPx) {
  const pxStr = prompt('请输入实际买入成交价（元）：', Number(defaultPx).toFixed(2));
  if (pxStr === null) return;
  const px = parseFloat(pxStr);
  if (Number.isNaN(px) || px <= 0) { showToast('请输入有效价格'); return; }

  const today = new Date().toISOString().slice(0, 10);
  await fetch(`/api/watchlist/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ status: 'HOLDING', entryPrice: px, entryDate: today })
  });
  showToast('已转为持仓，开始自动监控 -12% 硬止损与 MA60 宽止损');
  await loadWatchlist();
}

async function closePosition(id, defaultPx) {
  const pxStr = prompt('请输入平仓成交价（元）：', Number(defaultPx).toFixed(2));
  if (pxStr === null) return;
  const px = parseFloat(pxStr);
  if (Number.isNaN(px) || px <= 0) { showToast('请输入有效价格'); return; }

  const today = new Date().toISOString().slice(0, 10);
  await fetch(`/api/watchlist/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ status: 'CLOSED', closedPrice: px, closedDate: today })
  });
  showToast('已平仓归档');
  await loadWatchlist();
}

async function deleteItem(id, name) {
  if (!confirm(`确定删除【${name}】的跟踪记录吗？`)) return;
  await fetch(`/api/watchlist/${id}`, { method: 'DELETE' });
  showToast('已删除');
  await loadWatchlist();
}

function esc(s) {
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
