#!/usr/bin/env bash
# FE・BFF・BE をローカルで起動する（ファイルストアを共有）。Ctrl+C で両方止まる。
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p /tmp/zdd-logs /tmp/zdd-state
source "${ZDD_ENV_FILE:-/tmp/zdd-logs/env.sh}"
trap 'kill 0' EXIT
dotnet run --no-build --project src/Zdd.Be --urls http://localhost:5100 > /tmp/zdd-logs/be.log 2>&1 &
dotnet run --no-build --project src/Zdd.Bff --urls http://localhost:5101 > /tmp/zdd-logs/bff.log 2>&1 &
BFF_BASE_URL=http://localhost:5101 dotnet run --no-build --project src/Zdd.Fe --urls http://localhost:5102 > /tmp/zdd-logs/fe.log 2>&1 &
wait
