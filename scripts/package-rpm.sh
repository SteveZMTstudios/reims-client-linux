#!/usr/bin/env bash
#
# Build a .rpm from a self-contained publish directory.
#
#   scripts/package-rpm.sh <publish-dir> <version> <rpm-arch> <output.rpm>
#
# rpm-arch is e.g. x86_64 or aarch64. Requires rpmbuild.
set -euo pipefail

repo_root="$(cd "$(dirname "$(readlink -f "$0")")/.." && pwd)"

publish="${1:?publish directory}"
version="${2:?version}"
rpm_arch="${3:?rpm architecture}"
out="${4:?output rpm}"

if [ ! -x "$(command -v rpmbuild 2>/dev/null || true)" ]; then
    echo "需要 rpmbuild" >&2
    exit 1
fi

# RPM Version cannot contain '-'; map prerelease separators to '~'.
version="${version//-/\~}"

tmp="$(mktemp -d)"
trap 'rm -rf "${tmp}"' EXIT

top="${tmp}/rpmbuild"
mkdir -p "${top}/BUILD" "${top}/RPMS" "${top}/SOURCES" "${top}/SPECS" "${top}/SRPMS"

root="${tmp}/root"
mkdir -p "${root}/usr/bin" "${root}/usr/lib/reims-console" \
         "${root}/usr/share/applications" "${root}/usr/share/icons/hicolor/scalable/apps"
cp -a "${publish}/." "${root}/usr/lib/reims-console/"

cat > "${root}/usr/bin/reims-console" <<'EOF'
#!/bin/sh
exec /usr/lib/reims-console/reims-console "$@"
EOF
chmod 0755 "${root}/usr/bin/reims-console"

cat > "${root}/usr/share/applications/io.reims.Console.desktop" <<'EOF'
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
cp "${repo_root}/desktop/reims-macos.svg" "${root}/usr/share/icons/hicolor/scalable/apps/reims-macos.svg"
mkdir -p "${root}/usr/share/licenses/reims-console"
cp "${repo_root}/LICENSE" "${root}/usr/share/licenses/reims-console/LICENSE"
cp "${repo_root}/THIRD-PARTY-NOTICES" "${root}/usr/share/licenses/reims-console/THIRD-PARTY-NOTICES"
cp "${repo_root}/THIRD-PARTY-NOTICES-DOTNET.txt" "${root}/usr/share/licenses/reims-console/THIRD-PARTY-NOTICES-DOTNET.txt"

cat > "${top}/SPECS/reims-console.spec" <<EOF
%global debug_package %{nil}
%global source_date_epoch_from_changelog 0
Name: reims-console
Version: ${version}
Release: 1%{?dist}
Summary: macOS VM console for reims-vgpu
License: GPL-3.0-or-later
BuildArch: ${rpm_arch}
AutoReqProv: no
Requires: (gtk4 or libgtk-4-1)
Requires: (libadwaita or libadwaita-1-0)
Requires: (libX11 or libX11-6)
Requires: (libXfixes or libXfixes3)
%description
GTK4/libadwaita console that manages reims-ctl VMs, the Host Bridge
clipboard/WebDAV, and Guest Tools.
%prep
%install
rm -rf %{buildroot}
mkdir -p %{buildroot}
cp -a %{_sourcedir}/root/. %{buildroot}/
%files
/usr/bin/reims-console
/usr/lib/reims-console
/usr/share/applications/io.reims.Console.desktop
/usr/share/icons/hicolor/scalable/apps/reims-macos.svg
/usr/share/licenses/reims-console/LICENSE
/usr/share/licenses/reims-console/THIRD-PARTY-NOTICES
/usr/share/licenses/reims-console/THIRD-PARTY-NOTICES-DOTNET.txt
%changelog
* $(LC_ALL=C date '+%a %b %d %Y') reims-client-linux <reims-client-linux@users.noreply.github.com> - ${version}-1
- Automated package build
EOF

rpmbuild -bb \
    --define "_topdir ${top}" \
    --define "_sourcedir ${tmp}" \
    --define "_rpmdir ${top}/RPMS" \
    "${top}/SPECS/reims-console.spec"

built="$(find "${top}/RPMS" -name '*.rpm' -print -quit)"
mkdir -p "$(dirname "${out}")"
cp "${built}" "${out}"
echo "wrote ${out}"
