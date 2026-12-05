#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
URL="http://127.0.0.1:5088"
HEALTH_URL="${URL}/api/sync/status"
LOG_FILE="/tmp/stock_screener.log"
PID_FILE="/tmp/stock_screener.pid"
DLL_PATH="${ROOT}/StockScreener/bin/Debug/net11.0/StockScreener.dll"

DOTNET="/usr/local/share/dotnet/dotnet"
[ -x "$DOTNET" ] || DOTNET="$(command -v dotnet || true)"
BREW="/opt/homebrew/bin/brew"
[ -x "$BREW" ] || BREW="$(command -v brew || true)"
PG_ISREADY="/opt/homebrew/opt/postgresql@19/bin/pg_isready"
[ -x "$PG_ISREADY" ] || PG_ISREADY="$(command -v pg_isready || true)"

is_server_up() {
  curl -fsS --max-time 2 "$HEALTH_URL" >/dev/null 2>&1
}

# 1. 如果后台工作台已在运行，直接打开默认浏览器
if is_server_up; then
  echo "✅ 小笨熊选股系统 v1.0 已在后台运行：${URL}"
  open "$URL"
  exit 0
fi

# 2. 检查并按需拉起 PostgreSQL 19
if [ -n "$PG_ISREADY" ] && ! "$PG_ISREADY" -h 127.0.0.1 -p 5432 >/dev/null 2>&1; then
  echo "⏳ 检测到 PostgreSQL 19 未启动，正在自动启动..."
  if [ -n "$BREW" ]; then
    "$BREW" services start postgresql@19 >/dev/null
    for _ in $(seq 1 20); do
      if "$PG_ISREADY" -h 127.0.0.1 -p 5432 >/dev/null 2>&1; then
        break
      fi
      sleep 0.5
    done
  fi
fi

# 3. 如尚未编译产物，则先离线编译
if [ -z "$DOTNET" ]; then
  echo "❌ 未找到 dotnet 运行时，请先确认 .NET 11 已安装。"
  exit 1
fi

cd "$ROOT"
if [ ! -f "$DLL_PATH" ]; then
  echo "🔨 首次启动，正在编译 StockScreener..."
  "$DOTNET" build StockScreener/StockScreener.csproj --nologo -v minimal
fi

# 4. 后台独立启动工作台（关闭终端窗口也不会退出）
echo "🚀 正在后台启动小笨熊选股系统 v1.0（日志：${LOG_FILE}）..."
nohup "$DOTNET" "$DLL_PATH" --urls "$URL" --contentRoot "${ROOT}/StockScreener" \
  >"$LOG_FILE" 2>&1 </dev/null &
SERVER_PID=$!
echo "$SERVER_PID" >"$PID_FILE"

# 5. 等待端口就绪后调用默认浏览器打开主页
for _ in $(seq 1 30); do
  if is_server_up; then
    echo "✅ 小笨熊选股系统 v1.0 已就绪（PID: ${SERVER_PID}）：${URL}"
    open "$URL"
    exit 0
  fi
  if ! kill -0 "$SERVER_PID" 2>/dev/null; then
    echo "❌ 启动失败，请查看日志：${LOG_FILE}"
    tail -n 20 "$LOG_FILE" || true
    exit 1
  fi
  sleep 0.5
done

echo "⚠️ 等待服务启动超时，请查看日志：${LOG_FILE}"
tail -n 20 "$LOG_FILE" || true
exit 1
