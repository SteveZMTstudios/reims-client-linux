/*
 * Linux host clipboard peer for QEMU's clipboard core.
 *
 * The counterpart of win32-clipboard.c. The desktop side is a process of its
 * own, reims-clipd, which owns the GTK clipboard: it is the one that knows
 * what a Wayland compositor requires of a clipboard client. This peer only
 * keeps QEMU's side (the guest's spice-vdagent over qemu-vdagent and
 * virtio-serial) and speaks to reims-clipd over a Unix socket, one JSON object
 * per line:
 *
 *   daemon -> peer   {"t":"offer","types":["text","png"]}
 *                    {"t":"data","id":N,"b64":"..."}
 *                    {"t":"none","id":N}
 *   peer -> daemon   {"t":"hello"}
 *                    {"t":"get","id":N,"type":"text"}     or "png"
 *                    {"t":"set","type":"text","b64":"..."}
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#include "qemu/osdep.h"
#include "qapi/error.h"
#include "qemu/main-loop.h"
#include "qemu/module.h"
#include "qom/object.h"
#include "qom/object_interfaces.h"
#include "ui/clipboard.h"

#define TYPE_LINUX_CLIPBOARD "linux-clipboard"
OBJECT_DECLARE_SIMPLE_TYPE(LinuxClipboard, LINUX_CLIPBOARD)

#define LP_MAX_DATA (48 * 1024 * 1024)

typedef struct Pending {
    uint32_t id;
    QemuClipboardInfo *info;
    QemuClipboardType type;
} Pending;

struct LinuxClipboard {
    Object parent_obj;

    QemuClipboardPeer peer;
    bool running;

    int fd;
    GIOChannel *ch;
    guint watch_id;
    GString *inbuf;
    uint32_t next_id;
    GArray *pending;

    /* The guest clipboard info last written to the host. */
    QemuClipboardInfo *pushed;

    guint retry_id;
};

static const char *lp_socket_path(void)
{
    const char *dir = getenv("XDG_RUNTIME_DIR");
    static char path[256];

    snprintf(path, sizeof(path), "%s/reims-clip.sock",
             dir && *dir ? dir : "/tmp");
    return path;
}

static gboolean lp_retry(gpointer opaque);

static void lp_send(LinuxClipboard *lp, const char *line)
{
    size_t len = strlen(line);

    if (lp->fd < 0) {
        return;
    }
    if (write(lp->fd, line, len) != (ssize_t)len) {
        /* The daemon went away; the retry timer reconnects. */
    }
}

/* ------------------------------------------------------------------ */
/* from the daemon                                                    */

static void lp_handle_offer(LinuxClipboard *lp, const char *types)
{
    QemuClipboardInfo *info;

    info = qemu_clipboard_info_new(&lp->peer,
                                   QEMU_CLIPBOARD_SELECTION_CLIPBOARD);
    info->types[QEMU_CLIPBOARD_TYPE_TEXT].available =
        strstr(types, "\"text\"") != NULL;
    info->types[QEMU_CLIPBOARD_TYPE_PNG].available =
        strstr(types, "\"png\"") != NULL;
    if (!info->types[QEMU_CLIPBOARD_TYPE_TEXT].available &&
        !info->types[QEMU_CLIPBOARD_TYPE_PNG].available) {
        qemu_clipboard_peer_release(&lp->peer,
                                    QEMU_CLIPBOARD_SELECTION_CLIPBOARD);
    } else {
        qemu_clipboard_update(info);
    }
    qemu_clipboard_info_unref(info);
}

static void lp_set_data(LinuxClipboard *lp, uint32_t id, const char *b64,
                        bool present)
{
    guint i;

    for (i = 0; i < lp->pending->len; i++) {
        Pending *p = &g_array_index(lp->pending, Pending, i);
        guchar *data;
        gsize size;

        if (p->id != id) {
            continue;
        }
        if (present) {
            data = g_base64_decode(b64, &size);
            if (size > LP_MAX_DATA) {
                g_free(data);
            } else if (size == 0 &&
                       p->type == QEMU_CLIPBOARD_TYPE_TEXT) {
                qemu_clipboard_set_data(&lp->peer, p->info, p->type, 1, "",
                                        true);
            } else {
                qemu_clipboard_set_data(&lp->peer, p->info, p->type, size,
                                        data, true);
            }
            g_free(data);
        }
        qemu_clipboard_info_unref(p->info);
        g_array_remove_index(lp->pending, i);
        return;
    }
}

static gboolean lp_readable(GIOChannel *ch, GIOCondition cond, gpointer opaque)
{
    LinuxClipboard *lp = opaque;
    gchar buf[65536];
    gsize got = 0;
    GIOStatus st;

    if (cond & (G_IO_HUP | G_IO_ERR)) {
        goto gone;
    }
    st = g_io_channel_read_chars(ch, buf, sizeof(buf), &got, NULL);
    if (st == G_IO_STATUS_EOF || st == G_IO_STATUS_ERROR) {
        goto gone;
    }
    if (got) {
        g_string_append_len(lp->inbuf, buf, got);
        for (;;) {
            char *nl = strchr(lp->inbuf->str, '\n');
            char *line;

            if (!nl) {
                break;
            }
            line = g_strndup(lp->inbuf->str, nl - lp->inbuf->str);
            g_string_erase(lp->inbuf, 0, nl - lp->inbuf->str + 1);
            if (strstr(line, "\"t\":\"offer\"") ||
                strstr(line, "\"t\": \"offer\"")) {
                lp_handle_offer(lp, line);
            } else if (strstr(line, "data")) {
                char *id = strstr(line, "\"id\"");
                char *b64 = strstr(line, "\"b64\"");

                if (id) {
                    uint32_t n = strtoul(strchr(id, ':') + 1, NULL, 10);
                    char *v = b64 ? strchr(b64, ':') + 1 : NULL;

                    if (v) {
                        while (*v == ' ') {
                            v++;
                        }
                        if (*v == '"') {
                            char *end = strrchr(v + 1, '"');

                            if (end) {
                                *end = 0;
                                lp_set_data(lp, n, v + 1, true);
                            }
                        }
                    } else {
                        lp_set_data(lp, n, NULL, false);
                    }
                }
            }
            g_free(line);
        }
    }
    return G_SOURCE_CONTINUE;

gone:
    /* 守护进程重启或者退出了：稍后重连，否则这条链路就永远断着。 */
    lp->watch_id = 0;
    if (lp->ch) {
        g_io_channel_unref(lp->ch);
        lp->ch = NULL;
    }
    lp->fd = -1;
    if (!lp->retry_id) {
        lp->retry_id = g_timeout_add(2000, lp_retry, lp);
    }
    return G_SOURCE_REMOVE;
}

/* ------------------------------------------------------------------ */
/* from QEMU                                                          */

static void lp_request(QemuClipboardInfo *info, QemuClipboardType type)
{
    LinuxClipboard *lp = container_of(info->owner, LinuxClipboard, peer);
    Pending p;
    char line[128];

    if (type != QEMU_CLIPBOARD_TYPE_TEXT && type != QEMU_CLIPBOARD_TYPE_PNG) {
        return;
    }
    p.id = lp->next_id++;
    p.info = qemu_clipboard_info_ref(info);
    p.type = type;
    g_array_append_val(lp->pending, p);
    snprintf(line, sizeof(line), "{\"t\":\"get\",\"id\":%u,\"type\":\"%s\"}\n",
             p.id, type == QEMU_CLIPBOARD_TYPE_PNG ? "png" : "text");
    lp_send(lp, line);
}

static void lp_update_info(LinuxClipboard *lp, QemuClipboardInfo *info)
{
    QemuClipboardType type;
    gchar *b64;
    char *line;
    size_t size;

    if (info->selection != QEMU_CLIPBOARD_SELECTION_CLIPBOARD ||
        !info->owner || info->owner == &lp->peer) {
        return;
    }
    if (lp->pushed == info) {
        return;
    }
    if (info->types[QEMU_CLIPBOARD_TYPE_TEXT].available) {
        type = QEMU_CLIPBOARD_TYPE_TEXT;
    } else if (info->types[QEMU_CLIPBOARD_TYPE_PNG].available) {
        type = QEMU_CLIPBOARD_TYPE_PNG;
    } else {
        return;
    }
    if (!info->types[type].data) {
        qemu_clipboard_request(info, type);
        return;
    }
    size = info->types[type].size;
    if (size > LP_MAX_DATA) {
        return;
    }
    b64 = g_base64_encode(info->types[type].data, size);
    line = g_strdup_printf("{\"t\":\"set\",\"type\":\"%s\",\"b64\":\"%s\"}\n",
                           type == QEMU_CLIPBOARD_TYPE_PNG ? "png" : "text",
                           b64);
    lp_send(lp, line);
    g_free(line);
    g_free(b64);

    qemu_clipboard_info_unref(lp->pushed);
    lp->pushed = qemu_clipboard_info_ref(info);
}

static void lp_notify(Notifier *notifier, void *data)
{
    LinuxClipboard *lp = container_of(notifier, LinuxClipboard,
                                      peer.notifier);
    QemuClipboardNotify *notify = data;

    switch (notify->type) {
    case QEMU_CLIPBOARD_UPDATE_INFO:
        lp_update_info(lp, notify->info);
        break;
    case QEMU_CLIPBOARD_PEER_UPDATE:
        break;
    case QEMU_CLIPBOARD_RESET_SERIAL:
        break;
    }
}

/* ------------------------------------------------------------------ */
/* the connection                                                     */

static bool lp_try_connect(LinuxClipboard *lp)
{
    struct sockaddr_un addr;
    int fd;

    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    g_strlcpy(addr.sun_path, lp_socket_path(), sizeof(addr.sun_path));
    fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) {
        return false;
    }
    if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
        close(fd);
        return false;
    }
    lp->fd = fd;
    lp->ch = g_io_channel_unix_new(fd);
    g_io_channel_set_encoding(lp->ch, NULL, NULL);
    g_io_channel_set_buffered(lp->ch, FALSE);
    lp->watch_id = g_io_add_watch(lp->ch, G_IO_IN | G_IO_HUP | G_IO_ERR,
                                  lp_readable, lp);
    lp_send(lp, "{\"t\":\"hello\"}\n");
    return true;
}

static gboolean lp_retry(gpointer opaque)
{
    LinuxClipboard *lp = opaque;

    lp->retry_id = 0;
    if (lp_try_connect(lp)) {
        return G_SOURCE_REMOVE;
    }
    lp->retry_id = g_timeout_add(2000, lp_retry, lp);
    return G_SOURCE_REMOVE;
}

/* ------------------------------------------------------------------ */
/* the object                                                         */

static void lp_complete(UserCreatable *uc, Error **errp)
{
    LinuxClipboard *lp = LINUX_CLIPBOARD(uc);

    lp->fd = -1;
    lp->inbuf = g_string_new(NULL);
    lp->pending = g_array_new(FALSE, FALSE, sizeof(Pending));
    lp->peer.name = "linux";
    lp->peer.notifier.notify = lp_notify;
    lp->peer.request = lp_request;
    lp->running = true;
    qemu_clipboard_peer_register(&lp->peer);
    if (!lp_try_connect(lp)) {
        lp->retry_id = g_timeout_add(2000, lp_retry, lp);
    }
}

static void lp_finalize(Object *obj)
{
    LinuxClipboard *lp = LINUX_CLIPBOARD(obj);
    guint i;

    if (lp->retry_id) {
        g_source_remove(lp->retry_id);
    }
    if (lp->watch_id) {
        g_source_remove(lp->watch_id);
    }
    if (lp->ch) {
        g_io_channel_unref(lp->ch);
    } else if (lp->fd >= 0) {
        close(lp->fd);
    }
    if (lp->running) {
        lp->running = false;
        qemu_clipboard_peer_unregister(&lp->peer);
    }
    for (i = 0; i < lp->pending->len; i++) {
        Pending *p = &g_array_index(lp->pending, Pending, i);

        qemu_clipboard_info_unref(p->info);
    }
    g_array_unref(lp->pending);
    g_string_free(lp->inbuf, TRUE);
    qemu_clipboard_info_unref(lp->pushed);
}

static void lp_class_init(ObjectClass *oc, const void *data)
{
    UserCreatableClass *ucc = USER_CREATABLE_CLASS(oc);

    ucc->complete = lp_complete;
}

static const TypeInfo lp_info = {
    .name = TYPE_LINUX_CLIPBOARD,
    .parent = TYPE_OBJECT,
    .instance_size = sizeof(LinuxClipboard),
    .instance_finalize = lp_finalize,
    .class_init = lp_class_init,
    .interfaces = (const InterfaceInfo[]) {
        { TYPE_USER_CREATABLE },
        { }
    },
};

static void lp_register_types(void)
{
    type_register_static(&lp_info);
}

type_init(lp_register_types);
