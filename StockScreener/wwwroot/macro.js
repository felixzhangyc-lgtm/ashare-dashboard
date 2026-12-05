let macroData = null;
let rangeDays = 250;
const charts = {};

document.addEventListener('DOMContentLoaded', async () => {
  try {
    const res = await fetch('/api/macro/dashboard-data');
    macroData = await res.json();
    renderHeader(macroData);
    renderAllCharts();
    window.addEventListener('resize', () => Object.values(charts).forEach(c => c.resize()));
  } catch (err) {
    document.getElementById('mcSummaryText').textContent = '加载 PostgreSQL 19 宏观数据失败：' + err.message;
  }
});

function setMacroRange(days) {
  rangeDays = days;
  document.querySelectorAll('#mcRangeGroup .seg-btn').forEach(b => b.classList.toggle('active', Number(b.dataset.days) === days));
  renderAllCharts();
}

function getChart(id) {
  if (!charts[id]) charts[id] = echarts.init(document.getElementById(id));
  return charts[id];
}

function calcStartPct(len) {
  if (!rangeDays || len <= rangeDays) return 0;
  return Math.max(0, Math.round((1 - rangeDays / len) * 100));
}

function renderHeader(d) {
  const b = d.badge;
  if (b && b.available) {
    const el = document.getElementById('mcGateBadge');
    const cls = b.gateStatus === 'RED_OVERHEAT' ? 'macro-bear' : b.gateStatus === 'AMBER_WATCH' ? 'macro-neutral' : 'macro-bull';
    el.className = `macro-pill ${cls}`;
    el.innerHTML = `<strong>${esc(b.gateLabel)}</strong><span>(${esc(b.date || '-')})</span>`;
    document.getElementById('mcSummaryText').innerHTML =
      `数据全部实时读取自本地 <strong>PostgreSQL 19</strong> ｜ 最新宏观日期 <strong>${esc(b.date || '-')}</strong> ｜ 综合景气分 <strong>${b.score != null ? b.score.toFixed(1) : '-'}</strong> (${esc(b.state || '-')}) ｜ 全A换手MA20 <strong>${b.ashareTurnoverMa20 != null ? b.ashareTurnoverMa20.toFixed(2) + '%' : '-'}</strong>`;
  }
}

function renderAllCharts() {
  if (!macroData) return;
  renderRegime(macroData.regime || []);
  renderAshareTurn(macroData.ashareTurnover || []);
  renderChinextTurn(macroData.chinextTurnover || []);
  renderMarginDd(macroData.marginDrawdown || []);
  renderTechDiv(macroData.techVsDividend || []);
  renderIndustry(macroData.industry || {});
}

function renderRegime(rows) {
  if (!rows.length) return;
  const last = rows[rows.length - 1];
  document.getElementById('c1Badge').textContent = `${last.date} · ${last.score?.toFixed(1) ?? '-'} (${last.state || '-'})`;
  document.getElementById('c1Sub').textContent =
    `四维拆解：趋势 ${last.trendScore ?? '-'} ｜ 两融水位 ${last.marginLevelScore ?? '-'} ｜ 两融增速 ${last.marginGrowthScore ?? '-'} ｜ 换手热度 ${last.turnoverHeatScore ?? '-'}${last.pulse ? ' ｜ ' + last.pulse : ''}`;

  const dates = rows.map(r => r.date);
  getChart('chartRegime').setOption({
    tooltip: { trigger: 'axis' },
    legend: { top: 0, textStyle: { fontSize: 11.5 } },
    grid: { left: 48, right: 56, top: 32, bottom: 52 },
    dataZoom: [
      { type: 'inside', start: calcStartPct(dates.length), end: 100 },
      { type: 'slider', start: calcStartPct(dates.length), end: 100, height: 18, bottom: 8 }
    ],
    xAxis: { type: 'category', data: dates, axisLabel: { fontSize: 11 } },
    yAxis: [
      { type: 'value', name: '景气分', min: 0, max: 100, splitLine: { lineStyle: { color: '#eef1f4' } } },
      { type: 'value', name: '创业板指', scale: true, splitLine: { show: false } }
    ],
    series: [
      {
        name: '综合景气分', type: 'line', data: rows.map(r => r.score), showSymbol: false,
        lineStyle: { width: 2, color: '#1f77b4' },
        areaStyle: { color: 'rgba(31,119,180,0.08)' },
        markLine: {
          silent: true, symbol: 'none', label: { fontSize: 10 },
          data: [
            { yAxis: 60, lineStyle: { color: '#c43c3c', type: 'dashed' }, name: '过热60' },
            { yAxis: 55, lineStyle: { color: '#d97706', type: 'dotted' }, name: '牛市55' },
            { yAxis: 35, lineStyle: { color: '#1a8a63', type: 'dotted' }, name: '熊市35' }
          ]
        }
      },
      { name: '景气5日均', type: 'line', data: rows.map(r => r.scoreMa5), showSymbol: false, lineStyle: { width: 1.5, color: '#d97706', type: 'dashed' } },
      { name: '创业板指', type: 'line', yAxisIndex: 1, data: rows.map(r => r.chinextClose), showSymbol: false, lineStyle: { width: 1.6, color: '#7c3aed' } }
    ]
  }, true);
}

function renderAshareTurn(rows) {
  if (!rows.length) return;
  const last = rows[rows.length - 1];
  document.getElementById('c2Badge').textContent = `${last.date} · MA20 ${last.ma20?.toFixed(2) ?? '-'}%`;
  const dates = rows.map(r => r.date);
  getChart('chartAshareTurn').setOption({
    tooltip: { trigger: 'axis' },
    legend: { top: 0, textStyle: { fontSize: 11 } },
    grid: { left: 46, right: 54, top: 30, bottom: 48 },
    dataZoom: [
      { type: 'inside', start: calcStartPct(dates.length), end: 100 },
      { type: 'slider', start: calcStartPct(dates.length), end: 100, height: 16, bottom: 6 }
    ],
    xAxis: { type: 'category', data: dates, axisLabel: { fontSize: 10.5 } },
    yAxis: [
      { type: 'value', name: '换手%', splitLine: { lineStyle: { color: '#eef1f4' } } },
      { type: 'value', name: '上证', scale: true, splitLine: { show: false } }
    ],
    series: [
      {
        name: '换手MA20%', type: 'line', data: rows.map(r => r.ma20), showSymbol: false,
        lineStyle: { width: 2, color: '#1f77b4' },
        markLine: {
          silent: true, symbol: 'none', label: { fontSize: 10 },
          data: [
            { yAxis: 2.2, lineStyle: { color: '#c43c3c', type: 'dashed' } },
            { yAxis: 1.4, lineStyle: { color: '#1a8a63', type: 'dashed' } }
          ]
        }
      },
      { name: '换手MA5%', type: 'line', data: rows.map(r => r.ma5), showSymbol: false, lineStyle: { width: 1.2, color: '#94a3b8' } },
      { name: '上证指数', type: 'line', yAxisIndex: 1, data: rows.map(r => r.shClose), showSymbol: false, lineStyle: { width: 1.5, color: '#d97706' } }
    ]
  }, true);
}

function renderChinextTurn(rows) {
  if (!rows.length) return;
  const last = rows[rows.length - 1];
  document.getElementById('c3Badge').textContent = `${last.date} · MA20 ${last.ma20?.toFixed(2) ?? '-'}%`;
  const dates = rows.map(r => r.date);
  getChart('chartChinextTurn').setOption({
    tooltip: { trigger: 'axis' },
    legend: { top: 0, textStyle: { fontSize: 11 } },
    grid: { left: 46, right: 54, top: 30, bottom: 48 },
    dataZoom: [
      { type: 'inside', start: calcStartPct(dates.length), end: 100 },
      { type: 'slider', start: calcStartPct(dates.length), end: 100, height: 16, bottom: 6 }
    ],
    xAxis: { type: 'category', data: dates, axisLabel: { fontSize: 10.5 } },
    yAxis: [
      { type: 'value', name: '换手%', splitLine: { lineStyle: { color: '#eef1f4' } } },
      { type: 'value', name: '创指', scale: true, splitLine: { show: false } }
    ],
    series: [
      { name: '创板换手MA20%', type: 'line', data: rows.map(r => r.ma20), showSymbol: false, lineStyle: { width: 2, color: '#1a8a63' } },
      { name: '创板换手MA5%', type: 'line', data: rows.map(r => r.ma5), showSymbol: false, lineStyle: { width: 1.2, color: '#94a3b8' } },
      { name: '创业板指', type: 'line', yAxisIndex: 1, data: rows.map(r => r.close), showSymbol: false, lineStyle: { width: 1.5, color: '#7c3aed' } }
    ]
  }, true);
}

function renderMarginDd(rows) {
  if (!rows.length) return;
  const last = rows[rows.length - 1];
  document.getElementById('c4Badge').textContent = `${last.date} · 融资 ${last.finBalanceYi?.toFixed(0) ?? '-'}亿 (回撤 ${last.drawdownPct?.toFixed(1) ?? '-'}%)`;
  const dates = rows.map(r => r.date);
  getChart('chartMarginDd').setOption({
    tooltip: { trigger: 'axis' },
    legend: { top: 0, textStyle: { fontSize: 11 } },
    grid: { left: 54, right: 48, top: 30, bottom: 48 },
    dataZoom: [
      { type: 'inside', start: calcStartPct(dates.length), end: 100 },
      { type: 'slider', start: calcStartPct(dates.length), end: 100, height: 16, bottom: 6 }
    ],
    xAxis: { type: 'category', data: dates, axisLabel: { fontSize: 10.5 } },
    yAxis: [
      { type: 'value', name: '融资(亿)', scale: true, splitLine: { lineStyle: { color: '#eef1f4' } } },
      { type: 'value', name: '回撤%', max: 0, splitLine: { show: false } }
    ],
    series: [
      { name: '融资余额(亿)', type: 'line', data: rows.map(r => r.finBalanceYi), showSymbol: false, lineStyle: { width: 2, color: '#1f77b4' } },
      { name: '1年高点回撤%', type: 'line', yAxisIndex: 1, data: rows.map(r => r.drawdownPct), showSymbol: false, lineStyle: { width: 1.6, color: '#c43c3c' }, areaStyle: { color: 'rgba(196,60,60,0.08)' } }
    ]
  }, true);
}

function renderTechDiv(rows) {
  if (!rows.length) return;
  const last = rows[rows.length - 1];
  document.getElementById('c5Badge').textContent = `${last.date} · 剪刀差 ${last.spread != null ? (last.spread >= 0 ? '+' : '') + last.spread.toFixed(1) + 'pp' : '-'}`;
  const dates = rows.map(r => r.date);
  getChart('chartTechDiv').setOption({
    tooltip: { trigger: 'axis' },
    legend: { top: 0, textStyle: { fontSize: 11 } },
    grid: { left: 48, right: 20, top: 30, bottom: 48 },
    dataZoom: [
      { type: 'inside', start: 0, end: 100 },
      { type: 'slider', start: 0, end: 100, height: 16, bottom: 6 }
    ],
    xAxis: { type: 'category', data: dates, axisLabel: { fontSize: 10.5 } },
    yAxis: { type: 'value', name: '累计收益%', splitLine: { lineStyle: { color: '#eef1f4' } } },
    series: [
      { name: '成长组合(科创+创指)', type: 'line', data: rows.map(r => r.growthRet), showSymbol: false, lineStyle: { width: 2, color: '#7c3aed' } },
      { name: '红利低波ETF', type: 'line', data: rows.map(r => r.divRet), showSymbol: false, lineStyle: { width: 2, color: '#d97706' } },
      { name: '成长-红利差(pp)', type: 'bar', data: rows.map(r => r.spread), itemStyle: { color: p => (p.value >= 0 ? 'rgba(26,138,99,0.35)' : 'rgba(196,60,60,0.35)') } }
    ]
  }, true);
}

function renderIndustry(ind) {
  const rankings = ind.rankings || [];
  if (rankings.length) {
    const shown = rankings.slice(0, 10).concat(rankings.slice(-6)).reverse();
    getChart('chartIndBar').setOption({
      tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' } },
      grid: { left: 74, right: 32, top: 10, bottom: 26 },
      xAxis: { type: 'value', name: '亿', splitLine: { lineStyle: { color: '#eef1f4' } } },
      yAxis: { type: 'category', data: shown.map(x => x.industry), axisLabel: { fontSize: 11.5 } },
      series: [{
        name: '近20日融资净买入(亿)',
        type: 'bar',
        data: shown.map(x => ({
          value: x.delta20dYi,
          itemStyle: { color: x.delta20dYi >= 0 ? '#1a8a63' : '#c43c3c', borderRadius: 3 }
        })),
        label: { show: true, position: 'right', fontSize: 10.5, formatter: p => (p.value >= 0 ? '+' : '') + p.value }
      }]
    }, true);
  }

  const dates = ind.dates || [];
  const seriesObj = ind.series || {};
  const seriesArr = Object.entries(seriesObj).map(([name, data]) => ({
    name, type: 'line', data, showSymbol: false, lineStyle: { width: 1.6 }
  }));
  if (dates.length && seriesArr.length) {
    getChart('chartIndTrend').setOption({
      tooltip: { trigger: 'axis' },
      legend: { type: 'scroll', top: 0, textStyle: { fontSize: 11 } },
      grid: { left: 52, right: 20, top: 34, bottom: 48 },
      dataZoom: [
        { type: 'inside', start: calcStartPct(dates.length), end: 100 },
        { type: 'slider', start: calcStartPct(dates.length), end: 100, height: 16, bottom: 6 }
      ],
      xAxis: { type: 'category', data: dates, axisLabel: { fontSize: 10.5 } },
      yAxis: { type: 'value', name: '累计净买(亿)', splitLine: { lineStyle: { color: '#eef1f4' } } },
      series: seriesArr
    }, true);
  }
}

function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
