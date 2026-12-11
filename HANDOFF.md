# HANDOFF — reims macOS 虚拟机工具

写给接手的人。目标、架构、已完成、卡点、下一步，全部按实测事实写，不含推测当结论。

---

## 1. 目标

在一台 Linux 笔记本上运行 macOS 虚拟机（reims-vgpu / `reims-ctl`），并让它的桌面体验
接近原生：

1. 桌面快捷方式与右键菜单：启动 / 恢复模式 / 窗口化恢复 / 设置
2. 虚拟机设置面板（CPU、内存、显示、网络、SSH、共享文件夹）
3. 共享文件夹（宿主 `~/Shared` ↔ 客户机）
4. **双向剪贴板**：文本、图像、文件、富文本
5. 客户机一键配置：装 guest 工具、对齐时区、挂共享文件夹

第 1–3、5 项已完成；**第 4 项未完成**，本文第 6 节给出精确卡点。

---

## 2. 环境

```
宿主   Fedora 45 · GNOME 51.1 · Wayland (Mutter) · Ryzen 7 8840U + Radeon 780M
虚拟机 reims-ctl 创建 · x86-64 macOS 15.8.3 · 8 vCPU · 6 GiB · 系统盘 NVMe
QEMU   vendor/qemu (steelbrain/qemu-reims-vgpu) · 11.1.90
客户机 spice-vdagent 0.22.1-2（universal 二进制，来自 utmapp/vd_agent 发布）
```

宿主限制（会影响所有方案选择）：

- 本会话的 shell 带 `NoNewPrivs=1`，`pkexec` 的 setuid 位被忽略，**无法提权**；
  需要 root 的操作只能由用户在真实终端执行
- 每条 shell 命令都会被容器运行时包一层，产生 `crun/podman` 的 SELinux AVC 告警，
  与本文功能无关
- GTK3/GTK4 在此会话中**剪贴板不可用**（详见第 7 节），不要再用

---

## 3. 架构

### 3.1 组件与职责

```
┌──────────────────────────── 宿主 (Linux) ─────────────────────────────┐
│                                                                      │
│  reims-mac (bash)          启动入口：调 reims-ctl，拉起/收尾 daemon      │
│  reims-mac-settings (bash) zenity 面板：写 vm.toml，下发客户机动作        │
│  reims-clipd (C, 25KB)     持有 X11 选区，是桌面剪贴板的唯一权威         │
│  rclone serve webdav       共享文件夹（127.0.0.1:8080 → ~/Shared）       │
│                                                                      │
│           ┌──────────── QEMU 进程 ────────────┐                        │
│           │ reims-graphics-pci (显卡/窗口)     │                        │
│           │ qemu-vdagent chardev  ← guest 侧  │                        │
│           │ linux-clipboard peer  ← host 侧   │                        │
│           └───────────────┬──────────────────┘                        │
└───────────────────────────┼──────────────────────────────────────────┘
                            │ virtio-serial (com.redhat.spice.0)
┌───────────────────────────┼──────────── 客户机 (macOS) ───────────────┐
│  spice-vdagentd (root) ───┘                                          │
│  spice-vdagent (用户)  ←→ NSPasteboard                                │
│  WebDAV 挂载点 /Volumes/10.0.2.2   （共享文件夹）                       │
└──────────────────────────────────────────────────────────────────────┘
```

### 3.2 为什么这样分层

- **客户机侧只能走 spice-vdagent**。QEMU 的 `qemu-vdagent` chardev + virtio-serial 是
  唯一现成、且客户机有实现的通道；macOS 客户端是 `utmapp/vd_agent` 的构建产物，
  有 universal 二进制，装一次即可。
- **QEMU 侧需要一个 "host peer"**。`ui/vdagent.c` 注册的是 guest peer；QEMU 的剪贴板核心
  还要求一个 host peer 才能与桌面交换。上游只有 `win32-clipboard.c`，Linux 没有对应实现。
  我们补了 `ui/linux-clipboard.c`。
- **桌面侧单独进程，而不是塞进 QEMU**。理由是 Wayland 客户端在 Mutter 上拿不到
  selection（第 7 节实测），而 X11（XWayland）双向桥完全可用；把这段放在独立进程里，
  QEMU 只承担协议转发，失败面小、可独立重启。
- **进程随虚拟机启停**。由 `reims-mac start` 拉起，`--follow <QEMU pid>` 监视 pid，
  虚拟机退出即自行结束；不注册 systemd 服务、不开机自启。

### 3.3 剪贴板数据流

命名：`P` = QEMU 的 `linux-clipboard` peer，`D` = `reims-clipd`。

**宿主 → 客户机**

```
用户在桌面复制
  → X11 选区 owner 变化 → XFixes 事件 → D
  → D: 读 TARGETS，广播 {"t":"offer","types":["text"]}
  → P: qemu_clipboard_update(info{text.available})
  → QEMU vdagent: 发 VD_AGENT_CLIPBOARD_GRAB 给客户机
  → 客户机粘贴时: spice-vdagent 发 REQUEST
  → P: lp_request() → {"t":"get","id":N,"type":"text"} → D
  → D: XConvertSelection 读桌面 → {"t":"data","id":N,"b64":...}
  → P: qemu_clipboard_set_data(TEXT)
  → QEMU 把数据发回客户机 → 写入 NSPasteboard → 应用粘贴
```

**客户机 → 宿主**

```
客户机复制
  → spice-vdagent 发 GRAB → QEMU vdagent peer
  → P: lp_update_info()，向客户机 REQUEST 数据
  → 数据到达 → P: {"t":"set","type":"text","b64":...} → D
  → D: XSetSelectionOwner，持有选区并按 TARGETS 提供数据
  → 桌面应用粘贴
```

### 3.4 socket 协议（P ↔ D）

Unix 流套接字 `$XDG_RUNTIME_DIR/reims-clip.sock`，一行一个 JSON：

```
D → P  {"t":"offer","types":["text","png"]}
       {"t":"data","id":N,"b64":"..."}
       {"t":"none","id":N}
P → D  {"t":"hello"}
       {"t":"get","id":N,"type":"text"|"png"}
       {"t":"set","type":"text"|"png","b64":"..."}
```

`id` 是数字，不是字符串（客户端解析时踩过这个坑）。

---

## 4. 已完成且已验证

| 项 | 验证方式 | 结果 |
|---|---|---|
| 快捷方式 + 右键菜单 | 实际点击 | 启动/恢复模式/窗口化/设置均可用 |
| 设置面板 | 实际运行 | 读写 `vm.toml`，客户机动作经共享文件夹下发 |
| 共享文件夹 | 双向传文件 | `hello-from-linux.txt` / `hello-from-macos.txt` 均通 |
| 客户机一键脚本 | 客户机实跑 | vdagent 安装、时区、共享挂载三步完成 |
| `reims-clipd` 读桌面 | socket `get` | 返回 `HIT…` 内容，base64 正确 |
| `reims-clipd` 写桌面 | socket `set` 后 `wl-paste` | 桌面剪贴板内容被替换 |
| `reims-clipd` 变更通知 | XFixes | 日志 `owner changed` + `broadcast offer` |
| QEMU peer ↔ D 连接 | 日志 | `QEMU peer connected`，断线后 2 秒重连 |
| QEMU ↔ 客户机通道 | QMP `query-chardev` | `vdagent` `frontend-open: true` |
| 客户机 agent | 客户机 `pgrep` | `spice-vdagentd` + `spice-vdagent` 均在运行 |
| 客户机 → 宿主（一次） | D 日志 + 桌面内容 | `peer set text`，`took the clipboard, text, 51 bytes` |

---

## 5. 复现：从零到当前状态

```sh
# 1. 宿主依赖
sudo dnf install -y wl-clipboard zenity libX11-devel libXfixes-devel glib2-devel

# 2. 编 reims-clipd
gcc -O2 -o ~/.local/bin/reims-clipd bin/reims-clipd.c \
    $(pkg-config --cflags --libs x11 xfixes gio-2.0 glib-2.0)

# 3. 共享文件夹
install -Dm644 systemd/reims-webdav.service ~/.config/systemd/user/
mkdir -p ~/Shared
systemctl --user enable --now reims-webdav

# 4. QEMU：把 qemu/linux-clipboard.c 放进 vendor/qemu/ui/，
#    在 ui/meson.build 的 host_os == 'linux' 分支加入，qapi/qom.json 的
#    ObjectType 枚举加入 { 'name': 'linux-clipboard', 'if': 'CONFIG_LINUX' }
#    然后 cd reims-vgpu && scripts/install-ctl.sh

# 5. 虚拟机参数
reims-ctl set mac --extra-args '-object linux-clipboard,id=lcb \
  -device virtio-serial-pci \
  -chardev qemu-vdagent,id=vdagent,clipboard=on,mouse=off \
  -device virtserialport,chardev=vdagent,name=com.redhat.spice.0'

# 6. 客户机：用 bin/build-guest-medium.sh 生成介质，挂进虚拟机，
#    在客户机里跑 Setup.command（装 vdagent + 时区 + 共享挂载）
```

---

## 6. 到底卡在哪里（重点）

### 6.1 现象

- **客户机复制 → 宿主**：曾成功一次（D 日志 `peer set text` / `took the clipboard,
  text, 51 bytes`，宿主剪贴板确实被替换）。后续复测不稳定。
- **宿主复制 → 客户机**：QEMU 侧链路看起来完整（D 日志 `peer get text`、
  `convert text -> SelectionNotify`，D 返回了正确 base64），但**客户机粘贴得到空图像**，
  而不是文本。

### 6.2 已排除

| 假设 | 排除依据 |
|---|---|
| 通道没通 | `query-chardev` → `frontend-open: true` |
| 客户机 agent 没跑 | `pgrep` 两个进程都在 |
| 宿主侧读取失败 | 直接 socket `get` 能拿到正确内容 |
| 桌面侧写入失败 | `set` 后 `wl-paste` 立即读到新内容 |
| QEMU 没连上 daemon | D 日志有 `QEMU peer connected` |
| XFixes 不触发 | 修 `event_base` 后有 `owner changed` |
| 请求方窗口被拒 | 改为不映射窗口 + `text/plain` 回退后读取成功 |

### 6.3 未排除的两个方向

**A. QEMU 向客户机声明的类型不对。**
`ui/vdagent.c` 的 `vdagent_clipboard_notify()` 会把 `QemuClipboardInfo` 里
`available` 的类型组成 `VD_AGENT_CLIPBOARD_GRAB`。如果它把 PNG 也带上，客户机在粘贴时会
优先取图片，而数据其实只有文本，结果就是空图像。

验证方法：在 `vdagent.c` 的 GRAB 组包处加一条 `fprintf`，打印发出的类型位；
或在客户机粘贴前后抓 `clipboard info`。

**B. 客户机原有粘贴板残留。**
macOS 的粘贴板可能同时持有旧图像与我们的文本；应用粘贴时按自身偏好取图像。
若如此，`clipboard info` 会显示 `«class PNGf»` 与 `public.utf8-plain-text` 并存，
而 PNG 数据长度为 0。

验证方法：客户机执行 `osascript -e 'clipboard info'`。

### 6.4 为什么卡住

唯一能区分 A/B 的信息在客户机里，而获取它的两条路都被外部条件挡住了：

1. 共享文件夹在客户机里断连后需要重新挂载（需要用户操作），当时脚本已放好但无法送达
2. QMP 注入按键可以拿到，但用户明确禁止向客户机注入输入

所以停在"需要客户机粘贴板状态"这一步，而不是代码写不下去。

### 6.5 建议的下一步

按优先级：

1. **先拿 `clipboard info`。** 有它，A/B 二选一，5 分钟内能定位。
2. 若是 A：改 `ui/vdagent.c`，GRAB 只带 `QemuClipboardInfo` 中
   `available && data` 的类型；或让 `linux-clipboard.c` 在 offer 里只声明实际持有的单一类型
   （当前已如此，需确认 QEMU 侧没有补齐其他类型）。
3. 若是 B：在客户机侧 agent 收到 GRAB 后先 `clearContents` 再写入；
   这需要客户机侧代码（spice-vdagent 是第三方二进制），替代方案是自己实现
   VD_AGENT 客户端，见第 8 节。
4. **兜底方案（不依赖 QEMU 协议）**：让 `reims-clipd` 直接对
   `/dev/tty.com.redhat.spice.0` 讲 VD_AGENT，绕过 `qemu-vdagent` 和 host peer。
   这样类型协商完全由我们控制，代价是实现 VD_AGENT 分帧（约 400 行）。

---

## 7. 环境坑（重要，避免重走）

| 尝试 | 结果 |
|---|---|
| 自己实现 Wayland `wl_data_device` 客户端 | Mutter 不向它发 `selection`，无论怎么建 surface/widget |
| GTK3 `GtkClipboard` | 写不进也读不出合成器（自己写自己读都失败） |
| GTK4 `GdkClipboard` | 同上；且缺 gtk4 开发头文件 |
| `wl-clipboard` 每 0.5s 子进程 | 能用，但每次是一个新 Wayland 客户端，抢焦点、建窗口，不可接受 |
| SDL3 | 只有运行库，无头文件 |
| `wl-paste --watch` | GNOME/Mutter 不支持 data-control 协议 |
| **X11 + XFixes（采用）** | 双向读写、变更通知全部可用 |

`reims-clipd` 里踩过并已修的坑：

1. XFixes 事件类型必须 `event_base + XFixesSelectionNotify`
2. 请求方窗口**不要映射**（映射会让 GNOME dock 出现未知应用、屏幕上露出像素）
3. `XConvertSelection` 需要 `text/plain;charset=utf-8` 回退
4. `TARGETS` 只报真实持有的类型，否则文本会被应用按图片取走
5. peer 断线必须重连，否则 daemon 重启后链路永久断
6. JSON 字符串值要用**下一个**引号做结尾，不能用 `strrchr`

---

## 8. 替代路线（若第 6 节方向走不通）

**让 daemon 直接讲 VD_AGENT。** QEMU 侧把 `-chardev qemu-vdagent` 换成普通 socket：

```
-chardev socket,id=vdagent,path=/run/user/1000/reims-vdagent.sock,server=on,wait=off
-device virtserialport,chardev=vdagent,name=com.redhat.spice.0
```

`reims-clipd` 自己实现 VD_AGENT 的 GRAB/REQUEST/DATA/RELEASE 与分帧，完全掌握类型协商，
同时可以顺带支持 `VD_AGENT_CLIPBOARD_FILE_LIST`（文件剪贴板）。代价是约 400 行 C，
以及要处理块传输的分片。

`ui/linux-clipboard.c` 的 socket 协议可以保留，只是把对端从 QEMU 换成 daemon 直连客户机。

---

## 9. 仓库结构

```
bin/reims-clipd.c          宿主剪贴板守护（X11 + XFixes + Unix socket）
bin/reims-mac              启动入口（start / recovery / recovery-windowed / settings）
bin/reims-mac-settings     zenity 设置面板
bin/build-guest-medium.sh  生成客户机设置介质
guest/                     客户机脚本：装 agent、剪贴板诊断
qemu/linux-clipboard.c     QEMU 的 host peer（socket 客户端）
patches/                   该 peer 对 vendor/qemu 的改动（meson、qom.json）
desktop/                   快捷方式与图标
systemd/reims-webdav.service
```
