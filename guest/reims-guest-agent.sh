#!/bin/bash
# reims 客户机 agent：监听共享文件夹里的控制文件，执行后在同目录写结果。
# 由 install-agent.command 安装为一个 LaunchAgent，登录后常驻。
set -u

SHARE=""
for d in /Volumes/*/; do [ -e "${d}hello-from-linux.txt" ] && SHARE="${d%/}" && break; done
CTL="$SHARE/control"

while true; do
  if [ -d "$CTL" ]; then
    for f in "$CTL"/*.cmd; do
      [ -e "$f" ] || continue
      name=$(basename "$f" .cmd)
      out="$CTL/result-$name.txt"
      {
        echo "action: $name"
        echo "time: $(date)"
        case "$name" in
          ssh-on)
            # systemsetup 需要“完全磁盘访问权限”，脚本拿不到；直接加载 sshd
            # 的 launchd 服务没有这个限制，作为主路径。
            sudo -n /bin/launchctl load -w /System/Library/LaunchDaemons/ssh.plist 2>/dev/null \
              || sudo -n /usr/sbin/systemsetup -setremotelogin on
            nc -z 127.0.0.1 22 && echo "sshd: listening" || echo "sshd: NOT listening" ;;
          ssh-off)
            sudo -n /bin/launchctl unload -w /System/Library/LaunchDaemons/ssh.plist 2>/dev/null \
              || sudo -n /usr/sbin/systemsetup -setremotelogin off
            nc -z 127.0.0.1 22 && echo "sshd: still listening" || echo "sshd: stopped" ;;
          timezone-*)
            sudo -n /usr/sbin/systemsetup -settimezone "${name#timezone-}" ;;
          vdagent-restart)
            sudo -n /bin/launchctl kickstart -k system/com.redhat.spice.vdagentd
            launchctl kickstart -k "gui/$(id -u)/com.redhat.spice.vdagent" 2>/dev/null ;;
          clip-reset)
            sudo -n /bin/launchctl kickstart -k system/com.redhat.spice.vdagentd ;;
          *)
            echo "unknown action" ;;
        esac
        echo "exit: $?"
      } > "$out" 2>&1
      rm -f "$f"
    done
  fi
  sleep 2
done
