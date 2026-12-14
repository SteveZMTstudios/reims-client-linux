#!/bin/sh
# Reims macOS Guest Tools daemon (clipboard + WebDAV shared folder + commands)
set -u

APP_DIR="$HOME/Library/Application Support/ReimsGuestTools"
CONFIG="$APP_DIR/config"
TMP_DIR="$APP_DIR/tmp"
LEGACY_SHARE_MOUNT="$HOME/ReimsShareMount"
LEGACY_DESKTOP_LINK="$HOME/Desktop/ReimsShare"
FOLDER_MOUNT_ROOT="$HOME/ReimsSharedFolders"
FOLDER_STATE_DIR="$APP_DIR/folders"
FOLDER_DESKTOP_LINK="$HOME/Desktop/ReimsSharedFolders"
DRIVE_MOUNT_ROOT="$HOME/ReimsHostDrives"
DRIVE_STATE_DIR="$APP_DIR/drives"
DRIVE_DESKTOP_LINK="$HOME/Desktop/ReimsHostDrives"
CLIP_DAV_MOUNT="$HOME/ReimsClipMount"
CLIP_CACHE="$TMP_DIR/clip-cache"
AGENT_VERSION="0.2.3"
last_mount_error=""
mounted_folders_count=0

mkdir -p "$TMP_DIR" "$FOLDER_STATE_DIR" "$DRIVE_STATE_DIR" "$CLIP_DAV_MOUNT" "$CLIP_CACHE"

if [ ! -f "$CONFIG" ]; then
    echo "Missing $CONFIG" >&2
    exit 1
fi
. "$CONFIG"

resolve_host_url() {
    [ -n "${REIMS_HOST_URL:-}" ] || return 1
    if curl -fsS --max-time 2 -H "Authorization: Bearer $REIMS_TOKEN" \
        "${REIMS_HOST_URL%/}/v1/ping" >/dev/null 2>&1; then
        return 0
    fi
    port="${REIMS_HOST_URL##*:}"
    port="${port%%/*}"
    for cand in "http://203.0.113.4:${port}" "http://10.0.2.2:${port}"; do
        [ "$cand" = "${REIMS_HOST_URL%/}" ] && continue
        if curl -fsS --max-time 2 -H "Authorization: Bearer $REIMS_TOKEN" \
            "$cand/v1/ping" >/dev/null 2>&1; then
            REIMS_HOST_URL="$cand"
            return 0
        fi
    done
    return 1
}

resolve_host_url || true

urlencode() {
    pb_js urlencode "$1"
}

is_mounted_reims_dav() {
    mount_point="$1"
    route_match="${2%/}"
    mount 2>/dev/null | grep -F " on $mount_point " | grep -F "$route_match" >/dev/null 2>&1
}

mount_authenticated_webdav() (
    token_length=$(LC_ALL=C printf '%s' "${REIMS_TOKEN:-}" | wc -c | tr -d '[:space:]')
    if [ "$token_length" -eq 0 ] || [ "$token_length" -gt 255 ]; then
        printf 'Invalid WebDAV credential length\n' >&2
        return 1
    fi
    auth_file=$(mktemp "$TMP_DIR/webdav-auth.XXXXXX") || return 1
    trap 'rm -f "$auth_file"' EXIT
    {
        rm -f "$auth_file" || return 1
        printf '\000\000\000\005reims' >&4 || return 1
        printf '\000\000\000%b%s' "\\0$(printf '%03o' "$token_length")" "$REIMS_TOKEN" >&4 || return 1
        printf '\000\000\000\000\000\000\000\000\000\000\000\000' >&4 || return 1
        exec 4>&-
        exec /sbin/mount_webdav -a 3 -S "$@"
    } 3<"$auth_file" 4>"$auth_file"
)

ensure_webdav_mount() {
    mount_point="$1"
    url="$2"
    route="$3"
    if is_mounted_reims_dav "$mount_point" "$route"; then
        return 0
    fi
    mkdir -p "$mount_point"
    mount_authenticated_webdav "$url" "$mount_point" >/dev/null 2>&1 || return 1
}

cleanup_legacy_share_mount() {
    if mount 2>/dev/null | grep -F " on $LEGACY_SHARE_MOUNT " >/dev/null 2>&1; then
        /sbin/umount "$LEGACY_SHARE_MOUNT" >/dev/null 2>&1 || true
    fi
    if [ -L "$LEGACY_DESKTOP_LINK" ] && [ "$(readlink "$LEGACY_DESKTOP_LINK")" = "$LEGACY_SHARE_MOUNT" ]; then
        rm -f "$LEGACY_DESKTOP_LINK" 2>/dev/null || true
    fi
}

is_mounted_at() {
    mount 2>/dev/null | grep -F " on $1 (" >/dev/null 2>&1
}

mount_webdav_at() {
    mp="$1"
    url="$2"
    route="$3"
    mode="$4"
    vol_name="$5"
    if is_mounted_reims_dav "$mp" "$route"; then
        return 0
    fi
    mkdir -p "$mp" || return 1
    if [ "$mode" = "ro" ]; then
        mount_err=$(mount_authenticated_webdav -o rdonly -v "$vol_name" "$url" "$mp" 2>&1) || {
            rc=$?
            mount_err=$(printf '%s' "$mount_err" | tr '\r\n"\\' '    ')
            printf 'ReimsMount [%s] failed (exit %s): %s\n' "$vol_name" "$rc" "$mount_err" >&2
            last_mount_error="$vol_name: ${mount_err:-exit $rc}"
            return 1
        }
    else
        mount_err=$(mount_authenticated_webdav -v "$vol_name" "$url" "$mp" 2>&1) || {
            rc=$?
            mount_err=$(printf '%s' "$mount_err" | tr '\r\n"\\' '    ')
            printf 'ReimsMount [%s] failed (exit %s): %s\n' "$vol_name" "$rc" "$mount_err" >&2
            last_mount_error="$vol_name: ${mount_err:-exit $rc}"
            return 1
        }
    fi
    return 0
}

has_any_mount_under() {
    root="$1"
    route_prefix="$2"
    for d in "$root"/*; do
        [ -d "$d" ] && [ ! -L "$d" ] || continue
        id=${d##*/}
        if is_mounted_reims_dav "$d" "${route_prefix}${id}/"; then
            return 0
        fi
    done
    return 1
}

sync_folder_mounts() {
    [ -n "${REIMS_VM:-}" ] || return 1
    vm_enc=$(urlencode "$REIMS_VM") || return 1
    resp=$(curl -sS --max-time 8 -H "Authorization: Bearer $REIMS_TOKEN" \
        -w '\n%{http_code}' "$REIMS_HOST_URL/v1/folders" 2>/dev/null) || return 1
    nl='
'
    code="${resp##*"$nl"}"
    [ "$code" = "200" ] || return 1
    body="${resp%"$nl"*}"
    desired=""
    host_port="${REIMS_HOST_URL##*:}"
    if [ -n "$body" ]; then
        while IFS='|' read -r fid fmode fgen fname; do
            case "$fid" in
                ""|[!a-z0-9]*|*[!a-z0-9_-]*) continue ;;
            esac
            case "$fmode" in
                ro|rw) ;;
                *) continue ;;
            esac
            desired="$desired $fid"
            mp="$FOLDER_MOUNT_ROOT/$fid"
            st="$FOLDER_STATE_DIR/$fid"
            route="/dav-folders/$vm_enc/$fid/"
            url="${REIMS_HOST_URL%/}${route}"
            prev_st=$(cat "$st" 2>/dev/null || true)
            if is_mounted_at "$mp"; then
                if is_mounted_reims_dav "$mp" "$route" && [ "$prev_st" = "$fmode|$fgen" ]; then
                    continue
                fi
                /sbin/umount "$mp" >/dev/null 2>&1 || continue
            fi
            mkdir -p "$FOLDER_MOUNT_ROOT" "$FOLDER_STATE_DIR" || continue
            if mount_webdav_at "$mp" "$url" "$route" "$fmode" "${fname:-$fid}"; then
                printf '%s|%s\n' "$fmode" "$fgen" > "$st"
            fi
        done <<EOF
$body
EOF
    fi
    if [ -d "$FOLDER_MOUNT_ROOT" ]; then
        for mp in "$FOLDER_MOUNT_ROOT"/*; do
            [ -d "$mp" ] && [ ! -L "$mp" ] || continue
            fid=${mp##*/}
            case " $desired " in
                *" $fid "*) ;;
                *)
                    if is_mounted_at "$mp"; then
                        /sbin/umount "$mp" >/dev/null 2>&1 || true
                    fi
                    if ! is_mounted_at "$mp"; then
                        rmdir "$mp" 2>/dev/null || true
                        rm -f "$FOLDER_STATE_DIR/$fid"
                    fi
                    ;;
            esac
        done
    fi
    if [ -d "$FOLDER_MOUNT_ROOT" ] && has_any_mount_under "$FOLDER_MOUNT_ROOT" "/dav-folders/$vm_enc"; then
        if [ ! -e "$FOLDER_DESKTOP_LINK" ] || [ -L "$FOLDER_DESKTOP_LINK" ]; then
            ln -sfn "$FOLDER_MOUNT_ROOT" "$FOLDER_DESKTOP_LINK" 2>/dev/null || true
        fi
        return 0
    elif [ -L "$FOLDER_DESKTOP_LINK" ] && [ "$(readlink "$FOLDER_DESKTOP_LINK")" = "$FOLDER_MOUNT_ROOT" ]; then
        rm -f "$FOLDER_DESKTOP_LINK" 2>/dev/null || true
    fi
    return 1
}

sync_drive_mounts() {
    [ -n "${REIMS_VM:-}" ] || return 1
    vm_enc=$(urlencode "$REIMS_VM") || return 1
    resp=$(curl -sS --max-time 8 -H "Authorization: Bearer $REIMS_TOKEN" \
        -w '\n%{http_code}' "$REIMS_HOST_URL/v1/drives" 2>/dev/null) || return 1
    nl='
'
    code="${resp##*"$nl"}"
    [ "$code" = "200" ] || return 1
    body="${resp%"$nl"*}"
    desired=""
    host_port="${REIMS_HOST_URL##*:}"
    if [ -n "$body" ]; then
        while IFS='|' read -r did dmode dname; do
            case "$did" in
                ""|[!a-z0-9]*|*[!a-z0-9_-]*) continue ;;
            esac
            desired="$desired $did"
            mp="$DRIVE_MOUNT_ROOT/$did"
            st="$DRIVE_STATE_DIR/$did"
            route="/dav/$vm_enc/drives/$did/"
            url="${REIMS_HOST_URL%/}${route}"
            if is_mounted_reims_dav "$mp" "$route"; then
                continue
            fi
            mkdir -p "$DRIVE_MOUNT_ROOT" "$DRIVE_STATE_DIR" || continue
            if mount_webdav_at "$mp" "$url" "$route" "ro" "Host ${dname:-$did}"; then
                printf 'ro|%s\n' "${dname:-$did}" > "$st"
            fi
        done <<EOF
$body
EOF
    fi
    if [ -d "$DRIVE_MOUNT_ROOT" ]; then
        for mp in "$DRIVE_MOUNT_ROOT"/*; do
            [ -d "$mp" ] && [ ! -L "$mp" ] || continue
            did=${mp##*/}
            case " $desired " in
                *" $did "*) ;;
                *)
                    if is_mounted_at "$mp"; then
                        /sbin/umount "$mp" >/dev/null 2>&1 || true
                    fi
                    if ! is_mounted_at "$mp"; then
                        rmdir "$mp" 2>/dev/null || true
                        rm -f "$DRIVE_STATE_DIR/$did"
                    fi
                    ;;
            esac
        done
    fi
    if [ -d "$DRIVE_MOUNT_ROOT" ] && has_any_mount_under "$DRIVE_MOUNT_ROOT" "/dav/$vm_enc/drives"; then
        if [ ! -e "$DRIVE_DESKTOP_LINK" ] || [ -L "$DRIVE_DESKTOP_LINK" ]; then
            ln -sfn "$DRIVE_MOUNT_ROOT" "$DRIVE_DESKTOP_LINK" 2>/dev/null || true
        fi
        return 0
    elif [ -L "$DRIVE_DESKTOP_LINK" ] && [ "$(readlink "$DRIVE_DESKTOP_LINK")" = "$DRIVE_MOUNT_ROOT" ]; then
        rm -f "$DRIVE_DESKTOP_LINK" 2>/dev/null || true
    fi
    return 1
}

ensure_clip_dav_mounted() {
    [ -n "${REIMS_VM:-}" ] || return 1
    vm_enc=$(urlencode "$REIMS_VM") || return 1
    route="/dav-clip/$vm_enc/"
    url="${REIMS_HOST_URL%/}${route}"
    ensure_webdav_mount "$CLIP_DAV_MOUNT" "$url" "$route"
}

pb_js() {
    osascript -l JavaScript "$APP_DIR/pasteboard.js" "$@" 2>/dev/null
}

read_change_count() {
    cc=$(pb_js change-count) || cc=""
    case "$cc" in ''|*[!0-9]*) cc="" ;; esac
    printf '%s' "$cc"
}

hash_file() {
    shasum -a 256 "$1" 2>/dev/null | awk '{print $1}'
}

read_local_clipboard() {
    out_file="$1"
    rm -f "$out_file"
    cinfo=$(osascript -e 'clipboard info' 2>/dev/null) || { echo "error"; return 0; }
    case "$cinfo" in
        *furl*|*NSFilenamesPboardType*)
            if pb_js read-files > "$out_file" && [ -s "$out_file" ]; then
                echo "files"
                return 0
            fi
            ;;
    esac
    case "$cinfo" in
        *utf8*|*"Unicode text"*|*string*)
            if pbpaste > "$out_file" 2>/dev/null && [ -s "$out_file" ]; then
                echo "text"
                return 0
            fi
            ;;
    esac
    case "$cinfo" in
        *PNGf*)
            if osascript -e "set fp to open for access POSIX file \"$out_file\" with write permission" \
                         -e "set eof fp to 0" \
                         -e "write (the clipboard as «class PNGf») to fp" \
                         -e "close access fp" >/dev/null 2>&1 && [ -s "$out_file" ]; then
                echo "png"
                return 0
            fi
            ;;
        *TIFF*)
            tiff_tmp="$out_file.tiff"
            rm -f "$tiff_tmp"
            if osascript -e "set fp to open for access POSIX file \"$tiff_tmp\" with write permission" \
                         -e "set eof fp to 0" \
                         -e "write (the clipboard as TIFF picture) to fp" \
                         -e "close access fp" >/dev/null 2>&1 && [ -s "$tiff_tmp" ]; then
                if sips -s format png "$tiff_tmp" --out "$out_file" >/dev/null 2>&1 && [ -s "$out_file" ]; then
                    rm -f "$tiff_tmp"
                    echo "png"
                    return 0
                fi
            fi
            rm -f "$tiff_tmp"
            ;;
    esac
    echo "empty"
}

prune_clip_cache() {
    ls -1dt "$CLIP_CACHE"/clip-* 2>/dev/null | sed -n '4,$p' | while IFS= read -r old; do
        rm -rf "$old"
    done
}

stage_clip_tar() {
    manifest="$1"
    max_bytes="$2"
    drop_id=$(pb_js manifest-id "$manifest") || return 1
    case "$drop_id" in clip-[0-9a-f]*) ;; *) return 1 ;; esac
    target="$CLIP_CACHE/$drop_id"
    if [ -d "$target" ]; then
        touch "$target"
        printf '%s\n' "$drop_id"
        return 0
    fi
    stage=$(mktemp -d "$CLIP_CACHE/stage.XXXXXX") || return 1
    mkdir -p "$stage/files"
    code=$(curl -sS -m 30 -o "$stage/archive.tar" -w '%{http_code}' \
        -H "Authorization: Bearer $REIMS_TOKEN" \
        "$REIMS_HOST_URL/v1/clipboard?format=tar&drop_id=$drop_id" 2>/dev/null) || code=000
    if [ "$code" != 200 ] || [ ! -s "$stage/archive.tar" ]; then
        rm -rf "$stage"
        return 1
    fi
    COPYFILE_DISABLE=1 tar -xkf "$stage/archive.tar" --no-same-owner --no-same-permissions -C "$stage/files" 2>/dev/null || {
        rm -rf "$stage"
        return 1
    }
    mv "$stage/files" "$target" && rm -rf "$stage" || {
        rm -rf "$stage"
        return 1
    }
    prune_clip_cache
    printf '%s\n' "$drop_id"
}

upload_local_files() {
    urls_file="$1"
    max_bytes="$2"
    stage=$(mktemp -d "$TMP_DIR/upload.XXXXXX") || return 1
    pb_js local-file-paths "$urls_file" "$FOLDER_MOUNT_ROOT" "$DRIVE_MOUNT_ROOT" "$LEGACY_SHARE_MOUNT" "$CLIP_DAV_MOUNT" "$CLIP_CACHE" > "$stage/paths" || {
        rm -rf "$stage"
        return 1
    }
    if [ ! -s "$stage/paths" ]; then
        rm -rf "$stage"
        return 1
    fi
    total_bytes=0
    has_collision=false
    : > "$stage/seen"
    while IFS= read -r p || [ -n "$p" ]; do
        [ -e "$p" ] || continue
        if [ -d "$p" ]; then
            sz=$(du -sk "$p" 2>/dev/null | awk 'NR==1{print $1 * 1024}')
        else
            sz=$(stat -f%z "$p" 2>/dev/null || wc -c < "$p" 2>/dev/null)
        fi
        case "$sz" in
            ''|*[!0-9]*) sz=0 ;;
        esac
        total_bytes=$((total_bytes + sz))
        if [ "$max_bytes" -gt 0 ] 2>/dev/null && [ "$total_bytes" -gt "$max_bytes" ]; then
            printf 'ReimsClip: selected files exceed limit (%s > %s bytes), skipping upload\n' "$total_bytes" "$max_bytes" >&2
            rm -rf "$stage"
            return 2
        fi
        base=${p##*/}
        base_lc=$(printf '%s' "$base" | tr '[:upper:]' '[:lower:]')
        if grep -Fxq "$base_lc" "$stage/seen" 2>/dev/null; then
            has_collision=true
        else
            printf '%s\n' "$base_lc" >> "$stage/seen"
        fi
    done < "$stage/paths"

    set --
    if [ "$has_collision" = true ]; then
        mkdir -p "$stage/dedup"
        : > "$stage/used_names"
        while IFS= read -r p || [ -n "$p" ]; do
            [ -e "$p" ] || continue
            base=${p##*/}
            alias="$base"
            alias_lc=$(printf '%s' "$alias" | tr '[:upper:]' '[:lower:]')
            if grep -Fxq "$alias_lc" "$stage/used_names" 2>/dev/null; then
                if [ -d "$p" ] || [ "${base#*.}" = "$base" ] || { [ "${base#.}" != "$base" ] && [ "${base#*.}" = "${base#.}" ]; }; then
                    stem="$base"
                    ext=""
                else
                    ext=".${base##*.}"
                    stem="${base%.*}"
                fi
                idx=2
                while :; do
                    alias="$stem ($idx)$ext"
                    alias_lc=$(printf '%s' "$alias" | tr '[:upper:]' '[:lower:]')
                    if ! grep -Fxq "$alias_lc" "$stage/used_names" 2>/dev/null; then
                        break
                    fi
                    idx=$((idx + 1))
                done
            fi
            printf '%s\n' "$alias_lc" >> "$stage/used_names"
            cp -Rp "$p" "$stage/dedup/$alias" 2>/dev/null || continue
            set -- ${1+"$@"} -C "$stage/dedup" "./$alias"
        done < "$stage/paths"
    else
        while IFS= read -r p || [ -n "$p" ]; do
            [ -e "$p" ] || continue
            base=${p##*/}
            parent=${p%/*}
            set -- ${1+"$@"} -C "${parent:-/}" "./$base"
        done < "$stage/paths"
    fi
    if [ "$#" -eq 0 ]; then
        rm -rf "$stage"
        return 1
    fi
    COPYFILE_DISABLE=1 tar -cf "$stage/upload.tar" --one-file-system ${1+"$@"} 2>/dev/null || {
        rm -rf "$stage"
        return 1
    }
    code=$(curl -sS -m 60 -X POST -D "$stage/hdr" -o /dev/null -w '%{http_code}' \
        -H "Authorization: Bearer $REIMS_TOKEN" \
        -H "Content-Type: application/x-tar" \
        --upload-file "$stage/upload.tar" \
        "$REIMS_HOST_URL/v1/clipboard" 2>/dev/null) || code=000
    if [ "$code" = 200 ] || [ "$code" = 204 ]; then
        srv_h=$(awk -F': ' 'tolower($1)=="x-clip-hash"{gsub(/\r/,"",$2); print $2}' "$stage/hdr" 2>/dev/null)
        srv_s=$(awk -F': ' 'tolower($1)=="x-clip-seq"{gsub(/\r/,"",$2); print $2}' "$stage/hdr" 2>/dev/null)
        [ -n "$srv_h" ] && last_server_hash="$srv_h"
        [ -n "$srv_s" ] && last_server_seq="$srv_s"
        rm -rf "$stage"
        return 0
    fi
    rm -rf "$stage"
    return 1
}

run_command_action() {
    cmd_id="$1"
    action="$2"
    ok=true
    out=""
    case "$action" in
        remount-share)
            if [ -d "$FOLDER_MOUNT_ROOT" ]; then
                for mp in "$FOLDER_MOUNT_ROOT"/*; do
                    [ -d "$mp" ] && /sbin/umount "$mp" >/dev/null 2>&1 || true
                done
            fi
            if [ -d "$DRIVE_MOUNT_ROOT" ]; then
                for mp in "$DRIVE_MOUNT_ROOT"/*; do
                    [ -d "$mp" ] && /sbin/umount "$mp" >/dev/null 2>&1 || true
                done
            fi
            rm -f "$FOLDER_STATE_DIR"/* "$DRIVE_STATE_DIR"/* 2>/dev/null || true
            sync_folder_mounts || true
            sync_drive_mounts || true
            out="remounted"
            ;;
        *)
            out="unknown action: $action"
            ok=false
            ;;
    esac
    payload=$(pb_js encode-ack "$cmd_id" "$ok" "$out")
    [ -n "$payload" ] && curl -fsS -m 5 -X POST -H "Authorization: Bearer $REIMS_TOKEN" \
        -H "Content-Type: application/json" --data-binary "$payload" \
        "$REIMS_HOST_URL/v1/commands/ack" >/dev/null 2>&1 || true
}

heartbeat_and_commands_loop() {
    while true; do
        ssh_on=false
        nc -z 127.0.0.1 22 >/dev/null 2>&1 && ssh_on=true
        tz=$(readlink /etc/localtime 2>/dev/null | sed 's|.*/zoneinfo/||')
        cleanup_legacy_share_mount
        mount_mode="none"
        last_mount_error=""
        if sync_folder_mounts; then
            mount_mode="webdav"
        fi
        if sync_drive_mounts; then
            mount_mode="webdav"
        fi
        mounted_folders_count=0
        if [ -d "$FOLDER_MOUNT_ROOT" ]; then
            for _mp in "$FOLDER_MOUNT_ROOT"/*; do
                [ -d "$_mp" ] && is_mounted_at "$_mp" && mounted_folders_count=$((mounted_folders_count + 1))
            done
        fi
        if [ -d "$DRIVE_MOUNT_ROOT" ]; then
            for _mp in "$DRIVE_MOUNT_ROOT"/*; do
                [ -d "$_mp" ] && is_mounted_at "$_mp" && mounted_folders_count=$((mounted_folders_count + 1))
            done
        fi
        hb_json="{\"agent_version\":\"$AGENT_VERSION\",\"mount_mode\":\"$mount_mode\",\"mounted_folders\":$mounted_folders_count,\"mount_error\":\"$last_mount_error\",\"ssh_enabled\":$ssh_on,\"timezone\":\"$tz\"}"
        if ! curl -fsS -m 5 -X POST -H "Authorization: Bearer $REIMS_TOKEN" \
            -H "Content-Type: application/json" --data-binary "$hb_json" \
            "$REIMS_HOST_URL/v1/heartbeat" >/dev/null 2>&1; then
            resolve_host_url || true
        fi

        cmds_raw=$(curl -fsS -m 15 -H "Authorization: Bearer $REIMS_TOKEN" \
            "$REIMS_HOST_URL/v1/commands?wait=5" 2>/dev/null) || cmds_raw=""
        if [ -n "$cmds_raw" ]; then
            cmds_lines=$(pb_js parse-commands "$cmds_raw") || cmds_lines=""
            if [ -n "$cmds_lines" ]; then
                printf '%s\n' "$cmds_lines" | while IFS="$(printf '\t')" read -r cid action; do
                    [ -n "$cid" ] && run_command_action "$cid" "$action"
                done
            fi
        else
            sleep 2
        fi
    done
}

heartbeat_and_commands_loop &
HB_PID=$!
trap 'kill "$HB_PID" 2>/dev/null || true' EXIT INT TERM

# Initial baseline
clip_in="$TMP_DIR/clip_in"
clip_out="$TMP_DIR/clip_out"
hdr_out="$TMP_DIR/clip_hdr"
last_cc=$(read_change_count)
last_local_hash=""
last_server_hash=""
last_server_seq=""
max_file_bytes=134217728

first_kind=$(read_local_clipboard "$clip_in")
if [ "$first_kind" = text ] || [ "$first_kind" = png ] || [ "$first_kind" = files ]; then
    last_local_hash=$(hash_file "$clip_in")
fi

while true; do
    cur_cc=$(read_change_count)
    if [ -n "$cur_cc" ] && [ "$cur_cc" != "$last_cc" ]; then
        kind=$(read_local_clipboard "$clip_in")
        if [ "$kind" = text ] || [ "$kind" = png ] || [ "$kind" = files ]; then
            cur_hash=$(hash_file "$clip_in")
            if [ "$cur_hash" != "$last_local_hash" ]; then
                if [ "$kind" = files ]; then
                    upload_local_files "$clip_in" "$max_file_bytes"
                    rc=$?
                    if [ "$rc" -eq 0 ] || [ "$rc" -eq 2 ]; then
                        last_local_hash="$cur_hash"
                        last_cc="$cur_cc"
                    fi
                else
                    ct="text/plain; charset=utf-8"
                    [ "$kind" = png ] && ct="image/png"
                    code=$(curl -sS -m 10 -X POST -D "$hdr_out" -o /dev/null -w '%{http_code}' \
                        -H "Authorization: Bearer $REIMS_TOKEN" \
                        -H "Content-Type: $ct" \
                        --data-binary "@$clip_in" \
                        "$REIMS_HOST_URL/v1/clipboard" 2>/dev/null) || code=000
                    if [ "$code" = 200 ] || [ "$code" = 204 ]; then
                        last_local_hash="$cur_hash"
                        last_cc="$cur_cc"
                        srv_h=$(awk -F': ' 'tolower($1)=="x-clip-hash"{gsub(/\r/,"",$2); print $2}' "$hdr_out" 2>/dev/null)
                        srv_s=$(awk -F': ' 'tolower($1)=="x-clip-seq"{gsub(/\r/,"",$2); print $2}' "$hdr_out" 2>/dev/null)
                        [ -n "$srv_h" ] && last_server_hash="$srv_h"
                        [ -n "$srv_s" ] && last_server_seq="$srv_s"
                    fi
                fi
            else
                last_cc="$cur_cc"
            fi
        else
            last_cc="$cur_cc"
        fi
    fi

    clip_url="$REIMS_HOST_URL/v1/clipboard?since=$last_server_hash&wait=2&accept=image,files"
    [ -n "$last_server_seq" ] && clip_url="$clip_url&since_seq=$last_server_seq"
    code=$(curl -sS -m 6 -D "$hdr_out" -o "$clip_out" -w '%{http_code}' \
        -H "Authorization: Bearer $REIMS_TOKEN" -H "Accept: image/png" \
        "$clip_url" 2>/dev/null) || code=000

    if [ "$code" = 200 ]; then
        new_kind=$(awk -F': ' 'tolower($1)=="x-clip-kind"{gsub(/\r/,"",$2); print $2}' "$hdr_out" 2>/dev/null)
        new_hash=$(awk -F': ' 'tolower($1)=="x-clip-hash"{gsub(/\r/,"",$2); print $2}' "$hdr_out" 2>/dev/null)
        new_seq=$(awk -F': ' 'tolower($1)=="x-clip-seq"{gsub(/\r/,"",$2); print $2}' "$hdr_out" 2>/dev/null)
        if [ -n "$new_hash" ] && [ "$new_hash" != "$last_server_hash" ]; then
            wrote=false
            cur_cc_before=$(read_change_count)
            case "$new_kind" in
                text)
                    [ "$(pb_js write-text "$clip_out" "$cur_cc_before")" = ok ] && wrote=true
                    ;;
                png)
                    [ "$(pb_js write-png "$clip_out" "$cur_cc_before")" = ok ] && wrote=true
                    ;;
                files)
                    if ensure_clip_dav_mounted && [ "$(pb_js write-files "$clip_out" "$CLIP_DAV_MOUNT" "$cur_cc_before")" = ok ]; then
                        wrote=true
                    elif stage_clip_tar "$clip_out" "$max_file_bytes" >/dev/null && \
                         [ "$(pb_js write-files "$clip_out" "$CLIP_CACHE" "$cur_cc_before")" = ok ]; then
                        wrote=true
                    fi
                    ;;
            esac
            if [ "$wrote" = true ]; then
                last_cc=$(read_change_count)
                last_server_hash="$new_hash"
                [ -n "$new_seq" ] && last_server_seq="$new_seq"
                kind_after=$(read_local_clipboard "$clip_in")
                if [ "$kind_after" = text ] || [ "$kind_after" = png ] || [ "$kind_after" = files ]; then
                    last_local_hash=$(hash_file "$clip_in")
                fi
            fi
        fi
    elif [ "$code" = 204 ]; then
        new_seq=$(awk -F': ' 'tolower($1)=="x-clip-seq"{gsub(/\r/,"",$2); print $2}' "$hdr_out" 2>/dev/null)
        [ -n "$new_seq" ] && last_server_seq="$new_seq"
    else
        sleep 1
    fi
done
