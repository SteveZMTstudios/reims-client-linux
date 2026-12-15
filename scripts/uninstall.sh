#!/usr/bin/env bash
set -euo pipefail

SHARE_DIR="${HOME}/.local/share/reims-console"
BIN_DIR="${HOME}/.local/bin"
APPS_DIR="${HOME}/.local/share/applications"
ICONS_DIR="${HOME}/.local/share/icons"

echo "==> 移除 reims-console 安装产物..."
rm -f "${BIN_DIR}/reims-console"
# Keep bootstrap/ (a GUI-installed upstream reims-vgpu checkout).
if [ -d "${SHARE_DIR}" ]; then
    find "${SHARE_DIR}" -mindepth 1 -maxdepth 1 ! -name bootstrap -exec rm -rf {} +
    rmdir "${SHARE_DIR}" 2>/dev/null || true
fi
rm -f "${APPS_DIR}/io.reims.Console.desktop" "${APPS_DIR}/reims-console.desktop" "${APPS_DIR}/reims-mac.desktop"
rm -f "${ICONS_DIR}/reims-macos.svg"

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "${APPS_DIR}" >/dev/null 2>&1 || true
fi

echo "卸载完成。"
echo "注意: 已保留您的配置文件 (~/.config/reims-console) 与虚拟机目录。"
echo "如需彻底清除缓存与配置，请手动执行: rm -rf ~/.config/reims-console ~/.cache/reims-console"
