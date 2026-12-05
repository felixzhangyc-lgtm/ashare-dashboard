#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DOTNET="/usr/local/share/dotnet/dotnet"
[ -x "$DOTNET" ] || DOTNET="$(command -v dotnet)"

cd "$ROOT"
"$DOTNET" build StockScreener/StockScreener.csproj --nologo -v minimal
echo "启动本地选股与数据台：http://127.0.0.1:5088"
exec "$DOTNET" run --no-build --project StockScreener/StockScreener.csproj --urls "http://127.0.0.1:5088"
