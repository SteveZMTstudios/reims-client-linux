# reims-client-linux (`reims-console`)

面向主流 Linux 桌面（GNOME / KDE / wlroots Wayland + X11）的 macOS 虚拟机控制台与 Guest Tools 互通套件（基于 **C# / .NET 10 + GTK4 / `libadwaita`**），搭配 **原版 `reims-vgpu` / `reims-ctl`** 使用（零上游补丁）。



## 核心特性

- **全生命周期桌面管理**：
  - **宿主机环境体检与一键安装（`DoctorDialog` + `BootstrapDialog`）**：集成 `reims-ctl doctor` 与控制台环境检查（`reims-ctl`、`reims-util`、剪贴板后端）；缺依赖时可从界面直接克隆并安装上游 `reims-vgpu`，也可一键把当前程序写入应用菜单，无需打开终端。
  - **macOS 安装器管理（`InstallerManagerDialog`）**：直接查看/删除 reims-ctl 数据目录下的 `installers/` 镜像（默认 `~/.local/share/reims-ctl/installers/`，遵循 `REIMS_CTL_DATA_DIR` 与绝对 `XDG_DATA_HOME`），并调用 `reims-util --json` 后台下载离线完整安装器或在线恢复镜像（支持实时进度条与断点续传）。
  - **向导式创建与全程安装引导（`CreateVmWizard` + `VmDetailView`）**：支持离线完整安装器（默认推荐，创建阶段自动断网并填入 `--prev-lang`）、在线恢复镜像、本地镜像与已有磁盘导入；可指定虚拟机存储父目录（自动追加名称），导入磁盘时可自动关联同目录 `opencore.qcow2` + OVMF 以保留原 Mac 身份；进入 macOS Recovery 后提供步骤指引、QMP 一键键入安装命令（`sh /Volumes/Installer/install-macos.sh`）以及「完成安装并配置互通」一键收尾。
  - **硬件、网络与电源控制**：启停、恢复模式（一次性 OpenCore 启动菜单 + 退出横幅 + 按需挂载安装盘）、强制断电、实时日志查看、CPU/内存/分辨率/无边框编辑、NAT / 仅主机 / 桥接网络切换以及带 `--keep-files` 选项的删除虚拟机。
- **内嵌 Kestrel Host Bridge（`127.0.0.1:19847`，Token 鉴权）**：
  - **双向剪贴板**：通过 P/Invoke `libX11` + `libXfixes`（含 `INCR` 分片与 `GdkPixbuf` 位图转 PNG）同步 UTF-8 文本、PNG/TIFF 图片与文件/文件夹；精确 `seq` 同步与超限/重名去重。
  - **多共享文件夹与只读本机磁盘**：内置轻量 WebDAV 服务，自动挂载到 macOS 的 `~/ReimsSharedFolders/<id>` 与 `~/ReimsHostDrives/<id>`。
  - **客体控制通道**：ACK 确认出队的指令队列、心跳状态展示、SSH 快捷命令与 QMP 键击输入。
- **纯 C# GPT + HFS+ `REIMSTOOLS` 镜像生成器**：零外部依赖生成 Apple TN1150 布局镜像并挂载至 `bus=xhci.0`，双击 `Install-Tools.command` 即可完成 Guest Tools（v0.2.3）安装。

## 架构总览

```text
reims-console (.NET 10 自包含 + GirCore.Adw-1 GTK4/libadwaita)
  ├── UI 对话框与主窗口：MainWindow / VmDetailView / CreateVmWizard / DoctorDialog / InstallerManagerDialog / LogViewerWindow / SettingsDialog
  └── ReimsConsole.Core
        ├── VM 生命周期：ReimsCtlClient + ReimsUtilClient + QmpClient
        ├── X11/XWayland 剪贴板桥：X11ClipboardBackend (UTF-8 / PNG / INCR / 文件 URI)
        ├── 内嵌 Kestrel Host Bridge (127.0.0.1:19847, Bearer/Basic 鉴权)
        │     ├── /v1/clipboard（长轮询 + tar 安全打包解包）
        │     ├── /dav-folders/<vm>/ 与 /dav/<vm>/drives/ 与 /dav-clip/<vm>/
        │     └── /v1/heartbeat、/v1/commands、/v1/commands/ack
        └── 纯 C# GPT + HFS+ 镜像生成器（REIMSTOOLS 只读盘，bus=xhci.0）
              ↕  独立管理网卡 reimsgt0 (http://203.0.113.4:19847)
macOS Guest Tools (LaunchAgent: guest-agent.sh v0.2.3 + pasteboard.js)
```

## 安装与首次运行（无需终端）

**方式 A：从 Releases 下载（推荐，零终端）**

在 GitHub Releases 下载对应架构的安装包：

- 通用：`reims-console-linux-x64.tar.gz` / `reims-console-linux-arm64.tar.gz`（解压后双击 `reims-console`）
- Debian/Ubuntu：`reims-console_amd64.deb` / `reims-console_arm64.deb`
- Fedora/RHEL/openSUSE：`reims-console-x86_64.rpm` / `reims-console-aarch64.rpm`
- AppImage：`reims-console-x86_64.AppImage` / `reims-console-aarch64.AppImage`（`chmod +x` 后直接运行）

发布包由 CI 在打 `v*` 标签时构建，附带 `.sha256` 与 cosign `.sig` / provenance。安装后按下面的第 2 步在界面里安装桌面集成（`.deb`/`.rpm` 已自带系统级桌面入口）。

**方式 B：一行命令安装/升级**

```sh
curl -fsSL https://raw.githubusercontent.com/SteveZMTstudios/reims-client-linux/master/scripts/get.sh | bash
```

脚本会下载 Releases 中最新的自包含包、校验 `.sha256`、解压到 `~/.local/share/reims-console` 并调用 `reims-console --install` 写入应用菜单。之后从应用菜单启动即可。

**首次运行的界面步骤（两种方式相同）**：

1. 取得并运行 `reims-console`（解压后的目录或已安装位置均可）。
2. 首次打开后点菜单 → **「环境体检」**：
   - 缺少 `reims-ctl` / `reims-util` 时，点 **「一键安装」**，界面会克隆上游 `reims-vgpu` 并运行其安装脚本；
   - 点 **「安装桌面集成」**，程序会复制自身到 `~/.local/share/reims-console/`、创建 `~/.local/bin/reims-console` 软链并写入应用菜单；
   - 完成后点 **「重新检测」**，即可在同一界面看到全部检查项通过。
3. 之后从应用菜单启动即可。卸载：在同一个「环境体检」窗口点 **「移除桌面集成」**，无需删除命令或打开终端。

开发者（可选）：`./scripts/install.sh` 等价于上述「安装桌面集成」，并额外执行自包含发布；两条脚本都会保留 GUI 安装的 `bootstrap/` 上游检出。

发布：打 `v*` 标签触发 `.github/workflows/release.yml`，先跑测试，再在 `ubuntu-latest` 与 `ubuntu-24.04-arm` 上分别构建 `linux-x64`/`linux-arm64` 自包含 `tar.gz`、`amd64`/`arm64` `.deb`、`x86_64`/`aarch64` `.rpm` 与同架构 AppImage，全部附带 `.sha256`，并由 cosign 签名 + 生成 provenance；普通 push/PR 由 `.github/workflows/ci.yml` 跑构建与 Xvfb 下的测试。
