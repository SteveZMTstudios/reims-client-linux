#!/usr/bin/env bash
#
# One-line install/upgrade from the GitHub Releases.
#
#   curl -fsSL https://raw.githubusercontent.com/SteveZMTstudios/reims-client-linux/master/scripts/get.sh | bash
#
# Downloads the self-contained bundle for this architecture, installs it under
# ~/.local/share/reims-console, and lets the app write its own desktop entry.
# No terminal interaction after this single command.
set -euo pipefail

REPO="${REIMS_CONSOLE_REPO:-SteveZMTstudios/reims-client-linux}"

if [ "$(uname -s)" != "Linux" ]; then
    echo "此安装器只支持 Linux（当前内核: $(uname -s)）" >&2
    exit 1
fi

case "$(uname -m)" in
    x86_64|amd64) ARCH="linux-x64" ;;
    aarch64|arm64) ARCH="linux-arm64" ;;
    *)
        echo "不支持的架构: $(uname -m)（仅提供 linux-x64 与 linux-arm64）" >&2
        exit 1
        ;;
esac

ASSET="reims-console-${ARCH}.tar.gz"
URL="https://github.com/${REPO}/releases/latest/download/${ASSET}"
SHARE_DIR="${HOME}/.local/share/reims-console"

tmp="$(mktemp -d)"
trap 'rm -rf "${tmp}"' EXIT

echo "==> 下载 ${ASSET}"
if command -v curl >/dev/null 2>&1; then
    curl -fL --retry 3 -o "${tmp}/${ASSET}" "${URL}"
    curl -fL --retry 3 -o "${tmp}/${ASSET}.sha256" "${URL}.sha256"
elif command -v wget >/dev/null 2>&1; then
    wget -O "${tmp}/${ASSET}" "${URL}"
    wget -O "${tmp}/${ASSET}.sha256" "${URL}.sha256"
else
    echo "需要 curl 或 wget" >&2
    exit 1
fi

if ! command -v sha256sum >/dev/null 2>&1; then
    echo "需要 sha256sum 校验发布包" >&2
    exit 1
fi
if [ ! -s "${tmp}/${ASSET}.sha256" ]; then
    echo "发布包缺少 .sha256 校验文件，已中止安装" >&2
    exit 1
fi
(cd "${tmp}" && sha256sum -c --ignore-missing "${ASSET}.sha256")

echo "==> 安装到 ${SHARE_DIR}"
mkdir -p "${SHARE_DIR}"
find "${SHARE_DIR}" -mindepth 1 -maxdepth 1 ! -name bootstrap -exec rm -rf {} +
tar -xzf "${tmp}/${ASSET}" -C "${SHARE_DIR}"

echo "==> 写入应用菜单"
"${SHARE_DIR}/reims-console" --install

echo "安装完成。可从应用菜单启动 reims-console。"
