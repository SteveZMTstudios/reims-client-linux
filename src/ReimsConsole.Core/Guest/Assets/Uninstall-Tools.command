#!/bin/sh
# Uninstall Reims macOS Guest Tools.
set -u

APP_DIR="$HOME/Library/Application Support/ReimsGuestTools"
PLIST="$HOME/Library/LaunchAgents/io.reims.guest-tools.plist"
uid=$(id -u)

launchctl bootout "gui/$uid" "$PLIST" 2>/dev/null || launchctl unload "$PLIST" 2>/dev/null || true
rm -f "$PLIST"
/sbin/umount "$HOME/ReimsShareMount" >/dev/null 2>&1 || true
/sbin/umount "$HOME/ReimsClipMount" >/dev/null 2>&1 || true
if [ -d "$HOME/ReimsSharedFolders" ]; then
    for mp in "$HOME/ReimsSharedFolders"/*; do
        [ -d "$mp" ] && /sbin/umount "$mp" >/dev/null 2>&1 || true
    done
fi
if [ -d "$HOME/ReimsHostDrives" ]; then
    for mp in "$HOME/ReimsHostDrives"/*; do
        [ -d "$mp" ] && /sbin/umount "$mp" >/dev/null 2>&1 || true
    done
fi
[ -L "$HOME/Desktop/ReimsShare" ] && rm -f "$HOME/Desktop/ReimsShare"
[ -L "$HOME/Desktop/ReimsSharedFolders" ] && rm -f "$HOME/Desktop/ReimsSharedFolders"
[ -L "$HOME/Desktop/ReimsHostDrives" ] && rm -f "$HOME/Desktop/ReimsHostDrives"
rm -rf "$APP_DIR"

echo "Reims Guest Tools 已卸载。"
