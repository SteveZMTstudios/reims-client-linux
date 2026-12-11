#!/bin/bash
# 一次性安装：把 reims 客户机 agent 装成 LaunchAgent，并给三个需要 root 的
# 动作开一条受限的 sudoers 规则（只这三个命令，不是全权 sudo）。
set -u
SRC="$(cd "$(dirname "$0")" && pwd)"

echo "== 1/3 复制 agent =="
mkdir -p "$HOME/Library/Application Support/reims" "$HOME/Library/LaunchAgents"
cp "$SRC/reims-guest-agent.sh" "$HOME/Library/Application Support/reims/agent.sh"
chmod +x "$HOME/Library/Application Support/reims/agent.sh"

echo "== 2/3 安装 LaunchAgent =="
cat > "$HOME/Library/LaunchAgents/com.reims.agent.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.reims.agent</string>
  <key>ProgramArguments</key>
  <array><string>$HOME/Library/Application Support/reims/agent.sh</string></array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
</dict>
</plist>
PLIST
launchctl unload "$HOME/Library/LaunchAgents/com.reims.agent.plist" 2>/dev/null
launchctl load "$HOME/Library/LaunchAgents/com.reims.agent.plist"

echo "== 3/3 受限 sudoers 规则 =="
RULE="$USER ALL=(root) NOPASSWD: /usr/sbin/systemsetup -setremotelogin *, /usr/sbin/systemsetup -settimezone *, /bin/launchctl kickstart -k system/com.redhat.spice.vdagentd, /bin/launchctl load -w /System/Library/LaunchDaemons/ssh.plist, /bin/launchctl unload -w /System/Library/LaunchDaemons/ssh.plist"
echo "$RULE" | sudo tee /etc/sudoers.d/reims-agent >/dev/null
sudo chmod 440 /etc/sudoers.d/reims-agent

mkdir -p "$HOME/Shared" 2>/dev/null
echo
echo "完成。宿主现在可以在这个共享文件夹里下指令："
echo "  control/ssh-on.cmd      打开远程登录"
echo "  control/vdagent-restart.cmd  重启剪贴板守护进程"
echo "结果写在 control/result-*.txt"
