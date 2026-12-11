# reims-mac-tools

> 交接文档见 [HANDOFF.md](HANDOFF.md)：架构、数据流、已验证项、卡点定位与下一步。

一台 Linux 机器上跑 macOS 虚拟机（reims-vgpu / `reims-ctl`）时，宿主侧和客户机侧
的配套工具。**未完成，状态见下。**

## 环境

- 宿主：Fedora 45，GNOME 51 / Wayland，Ryzen 7 8840U + Radeon 780M
- 虚拟机：reims-ctl 建的 x86-64 macOS 15.8.3（NVMe，8 vCPU，6 GiB）
- 客户机工具：spice-vdagent 0.22.1（universal 二进制）

## 已经可用的部分

| 部件 | 状态 | 说明 |
|---|---|---|
| 桌面快捷方式 + 右键菜单 | 可用 | 启动 / 恢复模式 / 窗口化恢复 / 设置 |
| 虚拟机设置面板 | 可用 | zenity，读写 `vm.toml`，客户机动作走共享文件夹 |
| 共享文件夹（WebDAV） | 可用 | 宿主 `~/Shared` ↔ 客户机 `/Volumes/10.0.2.2`，双向读写实测 |
| 客户机设置介质 | 可用 | 一键脚本：装 vdagent、对齐时区、挂共享文件夹 |
| `reims-clipd`（宿主剪贴板守护） | **单机可用** | X11 + XFixes，读写/变更通知均实测通过 |
| QEMU 的 `linux-clipboard` peer | 部分 | 与 daemon 的 socket 协议可用，与客户机的类型协商未打通 |

## 尚未打通的部分

**剪贴板端到端。** 现状：

```
macOS pasteboard ↔ spice-vdagent ↔ virtio-serial ↔ qemu-vdagent
  ↔ QEMU clipboard core ↔ linux-clipboard peer
  ↔ Unix socket ↔ reims-clipd ↔ X11 选区 ↔ Mutter 桥 ↔ Wayland 应用
```

每一段都单独验证过，但客户机粘贴时会出现**空图像**，说明类型协商错了：
QEMU 侧可能向客户机声明了 image 类型而数据是文本。未定位到确切代码路径。

已知的两个观察：

1. 客户机复制 → 宿主曾成功一次（`peer set text`，51 字节，宿主剪贴板确实变了）
2. 宿主复制 → 客户机这一个方向始终没有粘出文本

## 走过的弯路（避免重复）

| 尝试 | 结果 |
|---|---|
| Wayland `wl_data_device` 自写客户端 | Mutter 不发 `selection` 事件，写成什么样都没用 |
| GTK3 / GTK4 `GdkClipboard` | 在本机这个会话里写不进也读不出合成器 |
| `wl-clipboard` 子进程每 0.5s 调用 | 能用，但每次调用都是一个 Wayland 客户端，抢焦点、建窗口 |
| SDL3 | 只有运行库，无开发头文件 |
| **X11 + XFixes（最终采用）** | 双向读写、变更通知全部实测可用 |

`reims-clipd` 实现里踩到的坑，都已修在代码里：

- XFixes 是扩展事件，类型必须是 `event_base + XFixesSelectionNotify`
- 请求方窗口**不要映射**（映射会在 GNOME dock 里出现未知应用）
- 目标类型要有 `text/plain;charset=utf-8` 回退
- `TARGETS` 只报真实持有的类型，否则文本会被按图片取走

## 文件

```
bin/reims-clipd.c          宿主剪贴板守护（X11 + XFixes + Unix socket）
bin/reims-mac              启动入口：start / recovery / recovery-windowed / settings
bin/reims-mac-settings     zenity 设置面板
bin/build-guest-medium.sh  生成客户机设置介质（vdagent + Setup.command）
guest/                     客户机侧脚本（装 agent、剪贴板诊断）
qemu/linux-clipboard.c     QEMU 的 linux-clipboard peer（socket 客户端）
patches/                   该 peer 对 vendor/qemu 的改动
desktop/                   快捷方式与图标
systemd/reims-webdav.service
```

## 安装

```sh
# 宿主
install -Dm755 bin/reims-clipd.c 源码按需编译（pkg-config --libs x11 xfixes gio-2.0）
install -Dm755 bin/reims-mac bin/reims-mac-settings ~/.local/bin/
install -Dm644 desktop/reims-mac.desktop ~/.local/share/applications/
install -Dm644 desktop/reims-macos.svg ~/.local/share/icons/
install -Dm644 systemd/reims-webdav.service ~/.config/systemd/user/
systemctl --user enable --now reims-webdav

# QEMU：把 qemu/linux-clipboard.c 放进 vendor/qemu/ui/，按 patches/ 注册
# 然后 scripts/install-ctl.sh 重编
```

虚拟机参数（`reims-ctl set mac --extra-args '...'`）：

```
-object linux-clipboard,id=lcb
-device virtio-serial-pci
-chardev qemu-vdagent,id=vdagent,clipboard=on,mouse=off
-device virtserialport,chardev=vdagent,name=com.redhat.spice.0
```

## 已知限制

- 客户机若未装 spice-vdagent，剪贴板不工作
- 客户机 `systemsetup -setremotelogin` 需要「完全磁盘访问权限」；改用
  `launchctl load -w /System/Library/LaunchDaemons/ssh.plist` 可绕过
- WebDAV 共享在客户机里挂载为 `/Volumes/10.0.2.2`
