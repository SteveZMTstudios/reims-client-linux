#!/usr/bin/env bash
#
# Build an AppImage from a self-contained publish directory.
#
#   scripts/package-appimage.sh <publish-dir> <output.AppImage>
#
# Runs on the host architecture (x86_64 or aarch64). Cross-building an AppImage
# for another CPU is not attempted.
set -euo pipefail

repo_root="$(cd "$(dirname "$(readlink -f "$0")")/.." && pwd)"

publish="${1:?publish directory}"
out="${2:?output AppImage}"

appimagetool_version="1.9.1"

case "$(uname -m)" in
    x86_64|amd64)
        appimage_arch="x86_64"
        tool_asset="appimagetool-x86_64.AppImage"
        tool_sha256="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0"
        ;;
    aarch64|arm64)
        appimage_arch="aarch64"
        tool_asset="appimagetool-aarch64.AppImage"
        tool_sha256="f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158"
        ;;
    *)
        echo "不支持的 AppImage 架构: $(uname -m)" >&2
        exit 1
        ;;
esac

tmp="$(mktemp -d)"
trap 'rm -rf "${tmp}"' EXIT

tool="${APPIMAGETOOL:-}"
if [ -z "${tool}" ]; then
    tool="${tmp}/${tool_asset}"
    url="https://github.com/AppImage/appimagetool/releases/download/${appimagetool_version}/${tool_asset}"
    echo "==> 下载 ${tool_asset} (appimagetool ${appimagetool_version})"
    if command -v curl >/dev/null 2>&1; then
        curl -fL --retry 3 -o "${tool}" "${url}"
    else
        wget -O "${tool}" "${url}"
    fi
    echo "${tool_sha256}  ${tool}" | sha256sum -c -
    chmod +x "${tool}"
elif [ ! -x "${tool}" ]; then
    chmod +x "${tool}" 2>/dev/null || true
    if [ ! -x "${tool}" ]; then
        echo "APPIMAGETOOL=${tool} 不可执行" >&2
        exit 1
    fi
fi

appdir="${tmp}/AppDir"
mkdir -p "${appdir}/usr/bin" "${appdir}/usr/lib/reims-console"
cp -a "${publish}/." "${appdir}/usr/lib/reims-console/"

cat > "${appdir}/AppRun" <<'EOF'
#!/bin/sh
here="$(dirname "$(readlink -f "$0")")"
exec "${here}/usr/lib/reims-console/reims-console" "$@"
EOF
chmod 0755 "${appdir}/AppRun"

cat > "${appdir}/reims-console.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Version=1.0
Name=Reims macOS Console
Name[zh_CN]=Reims macOS 虚拟机控制台
GenericName=Virtual Machine Console
Comment=Manage macOS VMs, Host Bridge clipboard, and Guest Tools (reims-vgpu)
Exec=reims-console
Icon=reims-macos
StartupWMClass=io.reims.Console
Terminal=false
StartupNotify=false
Categories=System;Emulator;
Keywords=macos;reims;vm;virtual;console;
EOF
cp "${repo_root}/desktop/reims-macos.svg" "${appdir}/reims-macos.svg"
mkdir -p "${appdir}/usr/share/doc/reims-console"
cp "${repo_root}/LICENSE" "${appdir}/usr/share/doc/reims-console/copyright"
cp "${repo_root}/THIRD-PARTY-NOTICES" "${appdir}/usr/share/doc/reims-console/THIRD-PARTY-NOTICES"
cp "${repo_root}/THIRD-PARTY-NOTICES-DOTNET.txt" "${appdir}/usr/share/doc/reims-console/THIRD-PARTY-NOTICES-DOTNET.txt"
chmod -R a+rX "${appdir}"

mkdir -p "$(dirname "${out}")"
APPIMAGE_EXTRACT_AND_RUN=1 ARCH="${appimage_arch}" \
    "${tool}" --no-appstream "${appdir}" "${out}"
echo "wrote ${out}"
