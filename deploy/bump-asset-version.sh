#!/usr/bin/env bash
# Кэш-бастинг фронтенда: инкремент ?v=N в src/Payflow.Api/wwwroot/index.html.
# Запускать при деплое, который меняет styles.css / app.js / app-friends.js,
# иначе браузер отдаст старую копию из кэша (типичный симптом: «правки не видны»).
set -euo pipefail
f="$(cd "$(dirname "$0")/.." && pwd)/src/Payflow.Api/wwwroot/index.html"
cur=$(grep -oE '\?v=[0-9]+' "$f" | head -1 | tr -dc '0-9' || true)
next=$(( ${cur:-0} + 1 ))
sed -i -E "s/\?v=[0-9]+/\?v=$next/g" "$f"
echo "asset version: ${cur:-0} -> $next"
