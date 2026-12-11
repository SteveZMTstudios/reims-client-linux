#!/usr/bin/env bash
# Build the guest-settings medium for the macOS VM: the vdagent installer, and
# a single Setup.command that installs it, matches this host's time zone, and
# mounts the WebDAV share at login.
set -euo pipefail

TZ_ID=$(timedatectl show -p Timezone --value)
SHARE_URL="http://10.0.2.2:8080/"
OUT=${1:-/tmp/reimsetup}
PKG=${2:-/tmp/vdagent/pkg.pkg}
SIZE=64

rm -rf "$OUT" && mkdir -p "$OUT" && cd "$OUT"

cat > Setup.command <<EOF
#!/bin/bash
# Guest setup for the reims macOS VM: vdagent, this host's time zone, and the
# shared folder. Run once, after logging in.
set -u
HERE="\$(cd "\$(dirname "\$0")" && pwd)"

echo "== 1/3 安装 spice-vdagent（剪贴板）=="
sudo installer -pkg "\$HERE/vdagent.pkg" -target / || exit 1

echo "== 2/3 设置时区为 ${TZ_ID} =="
sudo systemsetup -settimezone "${TZ_ID}" >/dev/null 2>&1 || true
sudo systemsetup -setusingnetworktime on >/dev/null 2>&1 || true

echo "== 3/3 配置共享文件夹（登录时自动挂载）=="
mkdir -p "\$HOME/Library/LaunchAgents" "\$HOME/Shared"
cat > "\$HOME/Library/LaunchAgents/com.reims.sharedfolder.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.reims.sharedfolder</string>
  <key>ProgramArguments</key>
  <array>
    <string>/usr/bin/osascript</string>
    <string>-e</string>
    <string>try</string>
    <string>-e</string>
    <string>mount volume "${SHARE_URL}"</string>
    <string>-e</string>
    <string>end try</string>
  </array>
  <key>RunAtLoad</key><true/>
</dict>
</plist>
PLIST
launchctl unload "\$HOME/Library/LaunchAgents/com.reims.sharedfolder.plist" 2>/dev/null
launchctl load "\$HOME/Library/LaunchAgents/com.reims.sharedfolder.plist" 2>/dev/null
/usr/bin/osascript -e 'try' -e 'mount volume "${SHARE_URL}"' -e 'end try' >/dev/null 2>&1 || true

echo
echo "完成。剪贴板随登录自动启动；共享文件夹在 /Volumes 里，登录时自动挂载。"
echo "这个窗口可以关掉了。"
EOF

cat > README.txt <<EOF
reims macOS 虚拟机 · 客户机设置

双击 “Setup.command”，一次完成三件事：
  1. 安装 spice-vdagent（文本与图像剪贴板）
  2. 把时区设为宿主所在的 ${TZ_ID}
  3. 配置共享文件夹 ${SHARE_URL}，登录时自动挂载

安装器会要求管理员密码，这是 macOS 自己的授权对话，密码只在本机输入。

如果双击提示没有执行权限，打开“终端”运行：
  sh /Volumes/REIMSETUP/Setup.command
EOF

cp "$PKG" vdagent.pkg
truncate -s ${SIZE}M setup.img
printf 'label: dos\nstart=2048, type=0b\n' | sfdisk -q setup.img
mkfs.vfat -F 32 -n REIMSETUP --offset 2048 setup.img >/dev/null
for f in vdagent.pkg Setup.command README.txt; do
  mcopy -i setup.img@@1048576 "$f" "::/$f"
done
mdir -w -i setup.img@@1048576 ::/ | tail -5
ls -lh setup.img
