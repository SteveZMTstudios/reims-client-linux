#!/bin/bash
SHARE=""
for d in /Volumes/*/; do
  [ -e "${d}hello-from-linux.txt" ] && SHARE="${d%/}" && break
done
[ -z "$SHARE" ] && SHARE="$HOME/Shared"
{
  echo "== clipboard info =="
  osascript -e 'clipboard info' 2>&1
  echo "== 文本预览 =="
  pbpaste 2>&1 | head -c 300
  echo
} > "$SHARE/report.txt" 2>&1
