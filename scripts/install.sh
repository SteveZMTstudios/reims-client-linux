#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$(readlink -f "$0")")/.." && pwd)"
PUBLISH_DIR="${REPO_ROOT}/publish"
SHARE_DIR="${HOME}/.local/share/reims-console"
BIN_DIR="${HOME}/.local/bin"
APPS_DIR="${HOME}/.local/share/applications"
ICONS_DIR="${HOME}/.local/share/icons"

echo "==> 检查 Linux 桌面运行时动态库..."
missing_libs=()
if command -v ldconfig >/dev/null 2>&1; then
    ld_cache="$(ldconfig -p 2>/dev/null || true)"
    for lib in libgtk-4.so.1 libadwaita-1.so.0 libX11.so.6 libXfixes.so.3; do
        if [[ "$ld_cache" != *"$lib"* ]]; then
            missing_libs+=("$lib")
        fi
    done
fi
if [ "${#missing_libs[@]}" -gt 0 ]; then
    echo "警告: 未检测到以下系统运行时库: ${missing_libs[*]}" >&2
    echo "请先安装 gtk4、libadwaita、libX11、libXfixes 运行时包（无需 -devel）。" >&2
fi

if ! command -v dotnet >/dev/null 2>&1; then
    echo "错误: 未找到 dotnet SDK，请先安装 .NET 10 SDK (dotnet-sdk-10.0)。" >&2
    exit 1
fi

case "$(uname -m)" in
    x86_64|amd64) DEFAULT_RID="linux-x64" ;;
    aarch64|arm64) DEFAULT_RID="linux-arm64" ;;
    *) DEFAULT_RID="linux-x64" ;;
esac
RID="${REIMS_CONSOLE_RID:-${DEFAULT_RID}}"

echo "==> 执行自包含发布 (${RID}, Release, TreatWarningsAsErrors=true)..."
rm -rf "${PUBLISH_DIR}"
dotnet publish "${REPO_ROOT}/src/ReimsConsole.App/ReimsConsole.App.csproj" \
    -c Release \
    -r "${RID}" \
    --self-contained true \
    -o "${PUBLISH_DIR}" \
    -p:TreatWarningsAsErrors=true

echo "==> 安装自包含运行时产物到 ${SHARE_DIR}..."
mkdir -p "${SHARE_DIR}" "${BIN_DIR}" "${APPS_DIR}" "${ICONS_DIR}"
# Keep a GUI-installed upstream checkout under bootstrap/; it is not app-owned.
find "${SHARE_DIR}" -mindepth 1 -maxdepth 1 ! -name bootstrap -exec rm -rf {} +
cp -a "${PUBLISH_DIR}/." "${SHARE_DIR}/"

ln -sfn "${SHARE_DIR}/reims-console" "${BIN_DIR}/reims-console"

echo "==> 安装桌面快捷方式与图标..."
install -Dm644 "${REPO_ROOT}/desktop/reims-macos.svg" "${ICONS_DIR}/reims-macos.svg"

sed \
    -e "s|^Exec=.*|Exec=${BIN_DIR}/reims-console|" \
    -e "s|^Icon=.*|Icon=${ICONS_DIR}/reims-macos.svg|" \
    "${REPO_ROOT}/desktop/reims-mac.desktop" > "${APPS_DIR}/io.reims.Console.desktop"
chmod 0644 "${APPS_DIR}/io.reims.Console.desktop"

# 清理历史遗留的旧版桌面入口与脚本
rm -f "${APPS_DIR}/reims-console.desktop" "${APPS_DIR}/reims-mac.desktop" "${BIN_DIR}/reims-mac" "${BIN_DIR}/reims-mac-settings"

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "${APPS_DIR}" >/dev/null 2>&1 || true
fi

echo
echo "安装完成："
echo "  可执行文件: ${BIN_DIR}/reims-console (自包含，目标环境无需安装 .NET Runtime)"
echo "  桌面入口:   ${APPS_DIR}/io.reims.Console.desktop"
echo "提示: 确保 ${BIN_DIR} 在 PATH 中，即可直接运行 reims-console 或从应用菜单打开。"
