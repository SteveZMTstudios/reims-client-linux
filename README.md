# reims-console（reims-client-linux）

[![CI](https://github.com/SteveZMTstudios/reims-client-linux/actions/workflows/ci.yml/badge.svg)](https://github.com/SteveZMTstudios/reims-client-linux/actions/workflows/ci.yml)
[![Release](https://github.com/SteveZMTstudios/reims-client-linux/actions/workflows/release.yml/badge.svg)](https://github.com/SteveZMTstudios/reims-client-linux/actions/workflows/release.yml)
[![License: GPL-3.0-or-later](https://img.shields.io/badge/License-GPL--3.0--or--later-blue.svg)](LICENSE)

reims-console 是 Linux 桌面上的 macOS 虚拟机管理程序，配合原版 `reims-vgpu` 和 `reims-ctl` 使用。你可以在图形界面中创建和管理虚拟机、安装 macOS、查看日志、同步剪贴板以及共享文件夹，不需要手动输入命令。

支持两种主机架构：

- `linux-x64`：默认创建 x86-64 macOS 虚拟机，使用安装器镜像。也可以模拟运行 arm64 macOS，但速度较慢。
- `linux-arm64`：使用 IPSW 恢复镜像创建 arm64 macOS 虚拟机，通过 KVM 原生运行。

## 功能

- **环境体检**：检查 `reims-ctl`、`reims-util`、`/dev/kvm`、`/dev/udmabuf` 和剪贴板状态。
- **安装依赖**：缺少 `reims-vgpu` 时，可以从界面下载并安装，安装过程显示在弹窗中。
- **创建虚拟机**：支持离线完整安装器、在线恢复镜像、本地安装器、已有磁盘导入，以及 arm64 IPSW 恢复镜像。你可以指定虚拟机存放目录；导入旧磁盘时，程序可以自动关联同目录的 OpenCore 镜像。
- **日常管理**：启动、关机、强制断电、恢复模式、日志查看、CPU 和内存调整、分辨率调整、NAT/仅主机/桥接网络、安装盘挂载、USB 设备管理和虚拟机删除。删除虚拟机时可以选择保留磁盘文件。
- **剪贴板和共享文件夹**：宿主机和 macOS 之间可以同步文本、图片和文件。你可以把 Linux 文件夹共享给 macOS，也可以只读挂载本机磁盘。
- **Guest Tools**：程序会生成一个只读工具盘。在 macOS 中打开工具盘并运行安装脚本后，剪贴板和共享文件夹功能即可使用。

## 安装

### 从 Releases 下载

1. 打开 [Releases](https://github.com/SteveZMTstudios/reims-client-linux/releases) 页面。
2. 根据你的系统架构下载安装包：

   - 通用压缩包：`reims-console-linux-x64.tar.gz` 或 `reims-console-linux-arm64.tar.gz`。解压后运行其中的 `reims-console`。
   - Debian 或 Ubuntu：`reims-console_amd64.deb` 或 `reims-console_arm64.deb`。
   - Fedora、RHEL 或 openSUSE：`reims-console-x86_64.rpm` 或 `reims-console-aarch64.rpm`。
   - AppImage：`reims-console-x86_64.AppImage` 或 `reims-console-aarch64.AppImage`。为文件添加执行权限后直接运行。

3. 每个安装包都附带 `.sha256` 文件。Release 还提供 cosign `.sig` 签名和 GitHub provenance。

### 使用安装脚本

运行以下命令：

```sh
curl -fsSL https://raw.githubusercontent.com/SteveZMTstudios/reims-client-linux/master/scripts/get.sh | bash
```

脚本会执行以下操作：

1. 识别主机架构。
2. 下载对应的压缩包和 `.sha256` 文件。
3. 校验下载文件。
4. 解压到 `~/.local/share/reims-console`。
5. 运行 `reims-console --install`，写入应用菜单。

如果下载失败、缺少校验文件或校验失败，脚本会退出，不安装文件。

### 从源码构建

```sh
./scripts/install.sh
```

该脚本会构建自包含版本并安装到当前用户目录。卸载时运行：

```sh
./scripts/uninstall.sh
```

## 首次运行

1. 启动 `reims-console`。你可以从应用菜单启动，也可以直接运行解压目录中的程序。
2. 打开右上角菜单，点击 **环境体检**。
3. 如果未安装 `reims-vgpu`，点击 **一键安装**，等待安装完成。
4. 点击 **安装桌面集成**。程序会执行以下操作：
   - 将自身复制到 `~/.local/share/reims-console`。
   - 创建 `~/.local/bin/reims-console`。
   - 写入应用菜单入口。
5. 点击 **重新检测**，确认检查项通过。
6. 如果需要卸载，点击 **移除桌面集成**。如果当前程序正在从安装目录运行，程序会提示你切换运行位置。

## 创建 macOS 虚拟机

1. 点击左上角的 **+**。
2. 选择安装来源：离线安装器、在线恢复镜像、本地安装器、已有磁盘或 arm64 IPSW。
3. 填写虚拟机名称、CPU 数量、内存和磁盘大小。如果需要，修改存放目录。
4. 点击 **创建虚拟机**。程序会自动完成下载、创建和启动。

创建完成后，详情页会显示安装步骤。进入 macOS 恢复界面后，按页面提示操作。使用离线安装器时，可以点击 **一键键入命令**。

安装完成并进入 macOS 桌面后，点击 **完成安装并配置互通**。控制台会挂载 Guest Tools 并恢复网络。

使用 IPSW 创建虚拟机时（arm64 主机原生运行，x86-64 主机使用 TCG 模拟），首次启动完成并关闭虚拟机后，点击详情页的 **完成 arm64 安装** 按钮。程序会运行 `reims-restore finish-eacs`。

## 剪贴板和共享文件夹

- 在宿主机复制文本、图片或文件后，可以直接粘贴到 macOS；反向操作同样有效。
- 在详情页添加共享文件夹后，macOS 中会显示在 `~/ReimsSharedFolders/`。
- 只读挂载的本机磁盘会显示在 `~/ReimsHostDrives/`。
- 这些功能依赖 Guest Tools。如果尚未安装，详情页会显示工具盘挂载按钮。

## 常见问题

### 缺少 `reims-ctl` 或 `reims-util`

打开 **环境体检**，点击 **一键安装 reims-vgpu**。安装完成后，点击 **重新检测**。

如果仍然失败，请检查网络连接，以及系统中的 `git` 和 `cargo` 是否可用。安装日志会显示在安装弹窗中。

### arm64 主机支持

支持。下载 `linux-arm64` 安装包，然后在创建虚拟机时选择 **arm64 macOS 恢复镜像 IPSW**。

Linux 主机需要 7.2 或更高版本的内核，这是 `reims-vgpu` 的要求；arm64 主机还需要支持 KVM。

### x86-64 主机运行 arm64 macOS

x86-64 主机可以通过 QEMU 的 TCG 模式运行 arm64 macOS，但性能较低。日常使用时，建议在 x86-64 主机上运行 x86-64 macOS。

### 删除虚拟机后磁盘是否保留

删除虚拟机时可以选择保留磁盘文件。选择保留后，虚拟机目录和磁盘文件会保留，只移除 `reims-ctl` 中的注册信息。

### 更新程序是否影响配置

不会。更新只替换程序文件。配置文件位于 `~/.config/reims-console`，虚拟机目录不会被修改，`~/.local/share/reims-console/bootstrap` 中的上游检出也会保留。

## 开发与发布

- CI 配置位于 `.github/workflows/ci.yml`。每次 push 和 pull request 都会执行构建（警告视为错误）和测试。
- 发布配置位于 `.github/workflows/release.yml`。推送 `v*` 标签后，工作流会先运行测试，然后在 `ubuntu-latest` 和 `ubuntu-24.04-arm` 上构建 `tar.gz`、`.deb`、`.rpm` 和 AppImage。所有产物都会生成 `.sha256`、cosign 签名和 GitHub provenance，最后发布到 GitHub Release。
- 本地构建和测试命令：

```sh
dotnet build ReimsConsole.sln -c Release -p:TreatWarningsAsErrors=true
DISPLAY=:0 dotnet test ReimsConsole.sln -c Release --no-build
```

## 许可证

本项目采用 **GPL-3.0-or-later**。完整许可证文本见 [LICENSE](LICENSE)，安装包内也包含 `LICENSE` 文件。对应版本的源码可从本仓库的 Release tag 获取。

项目依赖的 `reims-vgpu` 采用 `GPL-2.0-or-later OR LGPL-3.0-or-later`。本项目选择 GPL-3.0-or-later，与上游的两种授权方式均兼容。使用和分发本项目时，请遵守 GPL 的相应义务。
