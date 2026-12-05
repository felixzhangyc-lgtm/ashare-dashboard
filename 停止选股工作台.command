#!/usr/bin/env bash
set -euo pipefail

PID_FILE="/tmp/stock_screener.pid"
PORT=5088
STOPPED=0

stop_pid() {
  local pid="$1"
  if [ -z "$pid" ] || ! kill -0 "$pid" 2>/dev/null; then
    return 0
  fi
  echo "⏳ 正在停止选股工作台进程 (PID: ${pid})..."
  kill "$pid" 2>/dev/null || true
  for _ in $(seq 1 10); do
    if ! kill -0 "$pid" 2>/dev/null; then
      STOPPED=1
      return 0
    fi
    sleep 0.5
  done
  echo "⚠️ 进程未及时退出，执行强制终止 (PID: ${pid})..."
  kill -9 "$pid" 2>/dev/null || true
  STOPPED=1
}

# 1. 优先按 PID 文件停止
if [ -f "$PID_FILE" ]; then
  FILE_PID="$(cat "$PID_FILE" 2>/dev/null || true)"
  stop_pid "$FILE_PID"
  rm -f "$PID_FILE"
fi

# 2. 兜底检查 5088 端口监听进程（兼容手动终端启动的情况）
PORT_PIDS="$(lsof -ti "tcp:${PORT}" -sTCP:LISTEN 2>/dev/null || true)"
if [ -n "$PORT_PIDS" ]; then
  for p in $PORT_PIDS; do
    stop_pid "$p"
  done
fi

if [ "$STOPPED" -eq 1 ]; then
  echo "✅ 小笨熊选股系统 v1.0 已停止（端口 ${PORT} 已释放）。"
else
  echo "ℹ️ 小笨熊选股系统 v1.0 当前未在运行（端口 ${PORT} 空闲）。"
fi

echo "💡 提示：本地 PostgreSQL 19 数据库保持运行；如需一并停止数据库，可执行：/opt/homebrew/bin/brew services stop postgresql@19"
