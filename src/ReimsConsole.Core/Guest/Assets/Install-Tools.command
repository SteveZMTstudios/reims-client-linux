#!/bin/sh
# Install Reims macOS Guest Tools from REIMSTOOLS volume.
set -e

HERE="$(cd "$(dirname "$0")" && pwd)"
APP_DIR="$HOME/Library/Application Support/ReimsGuestTools"
PLIST="$HOME/Library/LaunchAgents/io.reims.guest-tools.plist"

if [ ! -f "$HERE/config" ] || [ ! -f "$HERE/guest-agent.sh" ]; then
    echo "找不到 REIMSTOOLS 安装文件。" >&2
    exit 1
fi

uid=$(id -u)
launchctl bootout "gui/$uid" "$PLIST" 2>/dev/null || launchctl unload "$PLIST" 2>/dev/null || true

# Stop legacy spice-vdagent user agent if present so clipboards do not fight.
if launchctl print "gui/$uid/com.redhat.spice.vdagent" >/dev/null 2>&1; then
    echo "== 检测到旧版 spice-vdagent 用户代理，正在停用 =="
    launchctl bootout "gui/$uid/com.redhat.spice.vdagent" 2>/dev/null || true
    if [ -f /Library/LaunchAgents/com.redhat.spice.vdagent.plist ]; then
        launchctl unload -w /Library/LaunchAgents/com.redhat.spice.vdagent.plist 2>/dev/null || true
    fi
fi

mkdir -p "$APP_DIR" "$HOME/Library/LaunchAgents"
cp "$HERE/config" "$APP_DIR/config"
cp "$HERE/guest-agent.sh" "$APP_DIR/guest-agent.sh"
cp "$HERE/pasteboard.js" "$APP_DIR/pasteboard.js"
chmod 600 "$APP_DIR/config"
chmod 755 "$APP_DIR/guest-agent.sh"
chmod 644 "$APP_DIR/pasteboard.js"

cf_enc="0x$(printf '%X' "$uid"):0x08000100:0x08000100"
cat > "$PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>io.reims.guest-tools</string>
  <key>EnvironmentVariables</key>
  <dict>
    <key>LANG</key>
    <string>en_US.UTF-8</string>
    <key>LC_ALL</key>
    <string>en_US.UTF-8</string>
    <key>__CF_USER_TEXT_ENCODING</key>
    <string>$cf_enc</string>
  </dict>
  <key>ProgramArguments</key>
  <array>
    <string>/bin/sh</string>
    <string>$APP_DIR/guest-agent.sh</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
  <key>KeepAlive</key>
  <true/>
  <key>StandardOutPath</key>
  <string>$APP_DIR/agent.log</string>
  <key>StandardErrorPath</key>
  <string>$APP_DIR/agent.log</string>
</dict>
</plist>
EOF

launchctl bootstrap "gui/$uid" "$PLIST" 2>/dev/null || launchctl load -w "$PLIST"

. "$APP_DIR/config"
if [ -n "${REIMS_HOST_TZ:-}" ]; then
    echo "== 当前宿主机时区为 ${REIMS_HOST_TZ}（如需修改可在 macOS 系统设置中调整）=="
fi

if curl -fsS -m 5 -H "Authorization: Bearer $REIMS_TOKEN" "$REIMS_HOST_URL/v1/ping" >/dev/null 2>&1; then
    echo "Reims Guest Tools 已安装并连接成功！"
    echo " - 双向剪贴板：纯文本 / PNG & TIFF 图片 / 文件复制粘贴"
    echo " - 自定义共享文件夹：~/Desktop/ReimsSharedFolders"
    echo " - 宿主机只读磁盘：~/Desktop/ReimsHostDrives"
else
    echo "Reims Guest Tools 已安装（等待 Linux 控制台桥接服务：$REIMS_HOST_URL）"
fi
echo
echo "此窗口可以关闭。"
