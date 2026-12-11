/*
 * reims-clipd — 虚拟机剪贴板的宿主侧。
 *
 * 用 X11（XWayland）的选区，而不是 Wayland 的 wl_data_device：在这个会话里
 * Wayland 客户端收不到 selection 事件，而 X11 的桥两个方向都通，且 X11 客户
 * 端不建窗口、不抢焦点。变化用 XFixes 的选区通知，不轮询。
 *
 * 和 QEMU 的 linux-clipboard peer 用 Unix 套接字通信，一行一个 JSON：
 *   peer -> daemon  {"t":"hello"} / {"t":"get","id":N,"type":"text"|"png"}
 *                   {"t":"set","type":"text"|"png","b64":"..."}
 *   daemon -> peer  {"t":"offer","types":["text","png"]}
 *                   {"t":"data","id":N,"b64":"..."} / {"t":"none","id":N}
 */
#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <X11/extensions/Xfixes.h>
#include <errno.h>
#include <gio/gio.h>
#include <glib.h>
#include <poll.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

#define MAX_DATA (48u * 1024 * 1024)

static Display *dpy;
static Window win;              /* 不可见；只用来收发选区 */
static Window owner;            /* 当前选区拥有者 */
static Atom A_CLIPBOARD, A_TARGETS, A_UTF8, A_TEXT, A_PLAIN, A_PNG,
    A_INCR, A_ATOM_PAIR, A_XSEL;
static gboolean we_own;
static guchar *served;          /* 我们向桌面提供的数据 */
static gsize served_len;
static const char *served_type;
static GList *clients;
static GIOChannel *srv_ch;
static int incr_fd = -1;
static guchar *incr_buf;        /* 正在接收的增量数据 */
static gsize incr_len, incr_cap;
static int xfixes_base;
static XSelectionEvent g_sel;
static bool g_sel_set;

static void logmsg(const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    vfprintf(stderr, fmt, ap);
    va_end(ap);
    fputc('\n', stderr);
    fflush(stderr);
}

static void send_line(GIOChannel *ch, const char *line)
{
    gsize w = 0;
    g_io_channel_write_chars(ch, line, -1, &w, NULL);
    g_io_channel_flush(ch, NULL);
}

static void broadcast(const char *line)
{
    for (GList *l = clients; l; l = l->next) {
        send_line(l->data, line);
    }
}

/* ---------- 读取桌面剪贴板 ---------- */

static gboolean have_type(Atom t)
{
    if (t == A_TARGETS) return false;
    return t == A_UTF8 || t == A_TEXT || t == A_PLAIN || t == A_PNG;
}

static void pump_x11(void);

static guchar *read_one(Atom type, gsize *out_len);

static guchar *read_selection(Atom type, gsize *out_len)
{
    guchar *d;

    d = read_one(type, out_len);
    if (!d && type == A_UTF8) {
        d = read_one(A_PLAIN, out_len);
    }
    if (!d && type == A_PLAIN) {
        d = read_one(A_UTF8, out_len);
    }
    return d;
}

static guchar *read_one(Atom type, gsize *out_len)
{
    XSelectionEvent se;
    Atom prop = XInternAtom(dpy, "REIMS_CLIP_DATA", False);
    Atom rtype;
    int fmt;
    unsigned long n, rest;
    unsigned char *data = NULL;
    guchar *result = NULL;

    g_sel_set = false;
    XConvertSelection(dpy, A_CLIPBOARD, type, prop, win, CurrentTime);
    XFlush(dpy);
    for (int i = 0; i < 150; i++) {
        pump_x11();
        if (g_sel_set) break;
        struct pollfd p = { .fd = ConnectionNumber(dpy), .events = POLLIN };
        poll(&p, 1, 10);
    }
    fprintf(stderr, "reims-clipd: convert %s -> %s (prop %ld)\n",
            type == A_PNG ? "png" : "text",
            g_sel_set ? "SelectionNotify" : "TIMEOUT", se.property);
    if (!g_sel_set) return NULL;
    se = g_sel;
    g_sel_set = false;
    if (se.property == None) {
        return NULL;
    }
    if (XGetWindowProperty(dpy, win, prop, 0, (long)(MAX_DATA / 4), False,
                           AnyPropertyType, &rtype, &fmt, &n, &rest,
                           &data) != Success) {
        return NULL;
    }
    if (!data) {
        return NULL;
    }
    if (rtype == A_INCR) {
        /* 增量传输：直接拒绝，超出我们的使用范围 */
        XFree(data);
        XDeleteProperty(dpy, win, prop);
        return NULL;
    }
    result = g_memdup2(data, n);
    *out_len = n;
    XFree(data);
    XDeleteProperty(dpy, win, prop);
    return result;
}

/* 桌面上有什么类型 */
static void host_types(char *out, size_t cap)
{
    XSelectionEvent se;
    Atom prop = XInternAtom(dpy, "REIMS_CLIP_TARGETS", False);
    Atom rtype;
    int fmt;
    unsigned long n, rest;
    unsigned char *data = NULL;
    bool text = false, png = false;

    out[0] = 0;
    g_sel_set = false;
    XConvertSelection(dpy, A_CLIPBOARD, A_TARGETS, prop, win, CurrentTime);
    XFlush(dpy);
    for (int i = 0; i < 100; i++) {
        pump_x11();
        if (g_sel_set) break;
        struct pollfd p = { .fd = ConnectionNumber(dpy), .events = POLLIN };
        poll(&p, 1, 10);
    }
    if (!g_sel_set) return;
    se = g_sel;
    g_sel_set = false;
    if (XGetWindowProperty(dpy, win, prop, 0, 4096, False, AnyPropertyType,
                           &rtype, &fmt, &n, &rest, &data) != Success ||
        !data) {
        return;
    }
    for (unsigned long i = 0; i < n; i++) {
        Atom t = ((Atom *)data)[i];
        if (t == A_UTF8 || t == A_TEXT || t == A_PLAIN) text = true;
        if (t == A_PNG || t == XInternAtom(dpy, "image/tiff", False)) png = true;
    }
    XFree(data);
    XDeleteProperty(dpy, win, prop);
    if (text) strncat(out, "text", cap - 1);
    if (png) strncat(out, out[0] ? ",png" : "png", cap - 1);
}

/* ---------- QEMU 侧 ---------- */

static void offer_to_peer(void)
{
    char types[64];
    char *v[2];
    int n = 0;
    GString *s;

    host_types(types, sizeof(types));
    {
        /* 注意：copy 必须活到字符串拼完，之前踩着释放后的内存了 */
        char *copy = g_strdup(types);
        if (types[0]) {
            for (char *t = strtok(copy, ","); t && n < 2; t = strtok(NULL, ","))
                v[n++] = t;
            fprintf(stderr, "reims-clipd: broadcast offer types=[%s]\n", types);
    s = g_string_new("{\"t\":\"offer\",\"types\":[");
            for (int i = 0; i < n; i++)
                g_string_append_printf(s, "%s\"%s\"", i ? "," : "", v[i]);
            g_string_append(s, "]}\n");
            broadcast(s->str);
            g_string_free(s, TRUE);
        } else {
            broadcast("{\"t\":\"offer\",\"types\":[]}\n");
        }
        g_free(copy);
    }
}

static void serve_selection(XSelectionRequestEvent *req)
{
    XSelectionEvent ev = { .type = SelectionNotify, .requestor = req->requestor,
                           .selection = req->selection, .target = req->target,
                           .property = req->property, .time = req->time };
    if (ev.property == None) {
        ev.property = req->target;
    }
    if (req->target == A_TARGETS) {
        /* 只报我们真正持有的那种，否则应用会按图片来取文本 */
        Atom list[3];
        int n = 0;
        list[n++] = A_TARGETS;
        if (served_type && !strcmp(served_type, "text")) {
            list[n++] = A_UTF8;
            list[n++] = A_PLAIN;
        } else if (served_type) {
            list[n++] = A_PNG;
        }
        XChangeProperty(dpy, req->requestor, ev.property, XA_ATOM, 32,
                        PropModeReplace, (unsigned char *)list, n);
        XSendEvent(dpy, req->requestor, False, 0, (XEvent *)&ev);
    } else if (have_type(req->target) && served &&
               ((!strcmp(served_type, "text") &&
                 (req->target == A_UTF8 || req->target == A_PLAIN)) ||
                (!strcmp(served_type, "png") && req->target == A_PNG))) {
        XChangeProperty(dpy, req->requestor, ev.property, req->target, 8,
                        PropModeReplace, served, served_len);
        XSendEvent(dpy, req->requestor, False, 0, (XEvent *)&ev);
    } else {
        ev.property = None;
        XSendEvent(dpy, req->requestor, False, 0, (XEvent *)&ev);
    }
    XFlush(dpy);
}

static void apply_set(const char *type, const char *b64)
{
    guchar *data = g_base64_decode(b64, &served_len);
    g_free(served);
    served = data;
    served_type = type;
    if (!served) {
        return;
    }
    we_own = true;
    XSetSelectionOwner(dpy, A_CLIPBOARD, win, CurrentTime);
    XFlush(dpy);
    fprintf(stderr, "reims-clipd: took the clipboard, %s, %zu bytes\n",
            type, (size_t)served_len);
}

/* 数字字段（QEMU 侧的 id 是数字，不是字符串） */
static gchar *json_num(const char *line, const char *key)
{
    char pat[64];
    const char *p;
    snprintf(pat, sizeof(pat), "\"%s\"", key);
    p = strstr(line, pat);
    if (!p) return NULL;
    p = strchr(p + strlen(pat), ':');
    if (!p) return NULL;
    p++;
    while (*p == ' ') p++;
    if (*p < '0' || *p > '9') return NULL;
    return g_strndup(p, strspn(p, "0123456789"));
}

static gchar *json_str(const char *line, const char *key)
{
    char pat[64];
    const char *p, *end;
    snprintf(pat, sizeof(pat), "\"%s\"", key);
    p = strstr(line, pat);
    if (!p) return NULL;
    p = strchr(p + strlen(pat), ':');
    if (!p) return NULL;
    while (*p == ':' || *p == ' ') p++;
    if (*p != '"') return NULL;
    p++;
    end = strchr(p, '"');   /* 值的下一个引号，不是整行最后一个 */
    if (!end) return NULL;
    return g_strndup(p, end - p);
}

static gboolean on_client(GIOChannel *ch, GIOCondition cond, gpointer d)
{
    static GString *buf;
    char tmp[65536];
    gsize got;
    if (!buf) buf = g_string_new(NULL);
    if (cond & (G_IO_HUP | G_IO_ERR)) {
        clients = g_list_remove(clients, ch);
        g_io_channel_unref(ch);
        return G_SOURCE_REMOVE;
    }
    if (g_io_channel_read_chars(ch, tmp, sizeof(tmp), &got, NULL) !=
        G_IO_STATUS_NORMAL) return G_SOURCE_CONTINUE;
    g_string_append_len(buf, tmp, got);
    for (;;) {
        char *nl = strchr(buf->str, '\n');
        if (!nl) break;
        gchar *line = g_strndup(buf->str, nl - buf->str);
        g_string_erase(buf, 0, nl - buf->str + 1);
        gchar *t = json_str(line, "t");
        if (t && !strcmp(t, "hello")) {
            fprintf(stderr, "reims-clipd: QEMU peer connected\n");
            if (!g_list_find(clients, ch)) {
                clients = g_list_append(clients, ch);
                g_io_channel_ref(ch);
            }
            offer_to_peer();
        } else if (t && !strcmp(t, "get")) {
            gchar *id = json_num(line, "id");
            gchar *type = json_str(line, "type");
            fprintf(stderr, "reims-clipd: peer get %s\n", type ? type : "?");
            if (id && type) {
                gsize len = 0;
                guchar *data = read_selection(
                    !strcmp(type, "text") ? A_UTF8 : A_PNG, &len);
                GString *out = g_string_new(NULL);
                if (data) {
                    gchar *b = g_base64_encode(data, len);
                    g_string_append_printf(out,
                        "{\"t\":\"data\",\"id\":%s,\"b64\":\"%s\"}\n", id, b);
                    g_free(b);
                    g_free(data);
                } else {
                    g_string_append_printf(out, "{\"t\":\"none\",\"id\":%s}\n", id);
                }
                send_line(ch, out->str);
                g_string_free(out, TRUE);
            }
            g_free(id);
            g_free(type);
        } else if (t && !strcmp(t, "set")) {
            gchar *type = json_str(line, "type");
            gchar *b64 = json_str(line, "b64");
            fprintf(stderr, "reims-clipd: peer set %s\n", type ? type : "?");
            if (type && b64) apply_set(type, b64);
            g_free(type);
            g_free(b64);
        }
        g_free(t);
        g_free(line);
    }
    return G_SOURCE_CONTINUE;
}

static gboolean on_accept(GIOChannel *ch, GIOCondition cond, gpointer d)
{
    int fd = accept(g_io_channel_unix_get_fd(ch), NULL, NULL);
    if (fd < 0) return G_SOURCE_CONTINUE;
    GIOChannel *c = g_io_channel_unix_new(fd);
    g_io_channel_set_encoding(c, NULL, NULL);
    g_io_channel_set_buffered(c, FALSE);
    clients = g_list_prepend(clients, c);
    g_io_add_watch(c, G_IO_IN | G_IO_HUP | G_IO_ERR, on_client, NULL);
    return G_SOURCE_CONTINUE;
}

/* X11 事件（含 XFixes 的选区变化） */
static void pump_x11(void)
{
    while (XPending(dpy)) {
        XEvent ev;
        XNextEvent(dpy, &ev);
        if (ev.type == SelectionRequest) {
            serve_selection(&ev.xselectionrequest);
        } else if (ev.type == SelectionClear) {
            we_own = false;
            g_free(served);
            served = NULL;
        } else if (ev.type == xfixes_base + XFixesSelectionNotify) {
            XFixesSelectionNotifyEvent *fe = (XFixesSelectionNotifyEvent *)&ev;
            if (fe->selection != A_CLIPBOARD) continue;
            owner = fe->owner;
            fprintf(stderr, "reims-clipd: owner changed (we_own=%d, ours=%d)\n",
                    we_own, owner == win);
            if (!we_own && owner != win) {
                offer_to_peer();
            }
        } else if (ev.type == SelectionNotify) {
            g_sel = ev.xselection;
            g_sel_set = true;
        }
    }
}

static gboolean pump_tick(gpointer unused)
{
    pump_x11();
    return G_SOURCE_CONTINUE;
}

static pid_t g_follow_pid;

static gboolean watch_follow(gpointer unused)
{
    char path[64];

    snprintf(path, sizeof(path), "/proc/%d", (int)g_follow_pid);
    if (access(path, F_OK) != 0) {
        logmsg("reims-clipd: the VM is gone, exiting");
        exit(0);
    }
    return G_SOURCE_CONTINUE;
}

int main(int argc, char **argv)
{
    const char *follow = NULL;
    if (argc > 2 && !strcmp(argv[1], "--follow")) {
        follow = argv[2];
    }
    dpy = XOpenDisplay(NULL);
    if (!dpy) {
        logmsg("reims-clipd: cannot open display");
        return 1;
    }
    A_CLIPBOARD = XInternAtom(dpy, "CLIPBOARD", False);
    A_TARGETS = XInternAtom(dpy, "TARGETS", False);
    A_UTF8 = XInternAtom(dpy, "UTF8_STRING", False);
    A_TEXT = XInternAtom(dpy, "TEXT", False);
    A_PLAIN = XInternAtom(dpy, "text/plain;charset=utf-8", False);
    A_PNG = XInternAtom(dpy, "image/png", False);
    A_INCR = XInternAtom(dpy, "INCR", False);
    A_ATOM_PAIR = XInternAtom(dpy, "ATOM_PAIR", False);
    A_XSEL = XInternAtom(dpy, "XSEL_DATA", False);

    win = XCreateSimpleWindow(dpy, DefaultRootWindow(dpy), -10, -10, 1, 1, 0,
                              0, 0);
    XSelectInput(dpy, win, PropertyChangeMask | StructureNotifyMask);
    /* 不映射：映射出来的窗口会出现在 GNOME 的 dock 里，还可能露出一个像素 */
    XSelectInput(dpy, win, PropertyChangeMask | StructureNotifyMask);
    owner = XGetSelectionOwner(dpy, A_CLIPBOARD);

    int ev_base, err_base;
    if (XFixesQueryExtension(dpy, &ev_base, &err_base)) {
        xfixes_base = ev_base;
        XFixesSelectSelectionInput(dpy, win, A_CLIPBOARD,
                                   XFixesSetSelectionOwnerNotifyMask |
                                   XFixesSelectionWindowDestroyNotifyMask |
                                   XFixesSelectionClientCloseNotifyMask);
    } else {
        logmsg("reims-clipd: no XFixes");
    }

    /* 套接字 */
    struct sockaddr_un addr = { .sun_family = AF_UNIX };
    const char *dir = getenv("XDG_RUNTIME_DIR");
    snprintf(addr.sun_path, sizeof(addr.sun_path), "%s/reims-clip.sock",
             dir && *dir ? dir : "/tmp");
    unlink(addr.sun_path);
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0 || bind(fd, (struct sockaddr *)&addr, sizeof(addr)) < 0 ||
        listen(fd, 8) < 0) {
        logmsg("reims-clipd: cannot listen: %m");
        return 1;
    }
    chmod(addr.sun_path, 0600);
    srv_ch = g_io_channel_unix_new(fd);
    g_io_channel_set_encoding(srv_ch, NULL, NULL);
    g_io_add_watch(srv_ch, G_IO_IN, on_accept, NULL);

    g_timeout_add(20, pump_tick, NULL);

    logmsg("reims-clipd: X11 clipboard, listening on %s", addr.sun_path);

    /* 跟随 QEMU：pid 消失就退出 */
    if (follow) {
        g_follow_pid = (pid_t)atoi(follow);
        g_timeout_add_seconds(2, watch_follow, NULL);
    }

    GMainLoop *loop = g_main_loop_new(NULL, FALSE);
    g_main_loop_run(loop);
    return 0;
}
