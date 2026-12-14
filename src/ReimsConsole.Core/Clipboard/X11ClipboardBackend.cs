using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace ReimsConsole.Core.Clipboard;

/// <summary>
/// Event-driven X11 / XWayland XFixes clipboard backend (zero focus steal, zero polling).
/// </summary>
public sealed class X11ClipboardBackend : IClipboardBackend
{
    private const int CopyFromParent = 0;
    private const uint InputOnly = 2;
    private const int PropModeReplace = 0;
    private const nuint AnyPropertyType = 0;
    private const nuint CurrentTime = 0;

    private const int PropertyNotify = 28;
    private const int SelectionClear = 29;
    private const int SelectionRequest = 30;
    private const int SelectionNotify = 31;

    private const int PropertyNewValue = 0;
    private const int PropertyDelete = 1;
    private const nint PropertyChangeMask = 1 << 22;

    private const int XFixesSelectionNotify = 0;
    private const nuint XFixesSetSelectionOwnerNotifyMask = 1 << 0;

    private const int IncrThreshold = 256 * 1024;
    private const int MaxReadBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private static readonly string[] ImageMimeCandidates =
    [
        "image/png",
        "image/jpeg",
        "image/bmp",
        "image/webp",
        "image/tiff",
        "image/gif",
    ];

    private static readonly string[] TextMimeCandidates =
    [
        "UTF8_STRING",
        "text/plain;charset=utf-8",
        "text/plain; charset=utf-8",
        "text/plain",
        "STRING",
        "TEXT",
    ];

    #region Native P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct XPropertyEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public nuint atom;
        public nuint time;
        public int state;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XSelectionClearEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public nuint selection;
        public nuint time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XSelectionRequestEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint owner;
        public nuint requestor;
        public nuint selection;
        public nuint target;
        public nuint property;
        public nuint time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XSelectionEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint requestor;
        public nuint selection;
        public nuint target;
        public nuint property;
        public nuint time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XFixesSelectionNotifyEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public int subtype;
        public nuint owner;
        public nuint selection;
        public nuint timestamp;
        public nuint selection_timestamp;
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct XEvent
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(0)] public XPropertyEvent xproperty;
        [FieldOffset(0)] public XSelectionClearEvent xselectionclear;
        [FieldOffset(0)] public XSelectionRequestEvent xselectionrequest;
        [FieldOffset(0)] public XSelectionEvent xselection;
        [FieldOffset(0)] public XFixesSelectionNotifyEvent xfixes_selection;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    private const short POLLIN = 0x0001;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(IntPtr dpy, IntPtr err);

    private static readonly XErrorHandler IgnoreErrorDelegate = (_, _) => 0;

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(string? displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr dpy);

    [DllImport("libX11.so.6")]
    private static extern int XConnectionNumber(IntPtr dpy);

    [DllImport("libX11.so.6")]
    private static extern nuint XDefaultRootWindow(IntPtr dpy);

    [DllImport("libX11.so.6")]
    private static extern nuint XCreateWindow(
        IntPtr dpy, nuint parent, int x, int y, uint width, uint height,
        uint borderWidth, int depth, uint cls, IntPtr visual, nuint valueMask, IntPtr attrs);

    [DllImport("libX11.so.6")]
    private static extern int XDestroyWindow(IntPtr dpy, nuint win);

    [DllImport("libX11.so.6")]
    private static extern nuint XInternAtom(IntPtr dpy, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XGetAtomName(IntPtr dpy, nuint atom);

    [DllImport("libX11.so.6")]
    private static extern int XFree(IntPtr data);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr dpy);

    [DllImport("libX11.so.6")]
    private static extern int XPending(IntPtr dpy);

    [DllImport("libX11.so.6")]
    private static extern int XNextEvent(IntPtr dpy, ref XEvent ev);

    [DllImport("libX11.so.6")]
    private static extern int XSetSelectionOwner(IntPtr dpy, nuint selection, nuint owner, nuint time);

    [DllImport("libX11.so.6")]
    private static extern nuint XGetSelectionOwner(IntPtr dpy, nuint selection);

    [DllImport("libX11.so.6")]
    private static extern int XConvertSelection(IntPtr dpy, nuint selection, nuint target, nuint property, nuint requestor, nuint time);

    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr dpy, nuint w, nuint property, nuint type, int format, int mode, IntPtr data, int nelements);

    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(
        IntPtr dpy, nuint w, nuint property, nint longOffset, nint longLength, int delete,
        nuint reqType, out nuint actualTypeReturn, out int actualFormatReturn,
        out nuint nitemsReturn, out nuint bytesAfterReturn, out IntPtr propReturn);

    [DllImport("libX11.so.6")]
    private static extern int XDeleteProperty(IntPtr dpy, nuint w, nuint property);

    [DllImport("libX11.so.6")]
    private static extern int XSendEvent(IntPtr dpy, nuint w, int propagate, nint eventMask, ref XEvent ev);

    [DllImport("libX11.so.6")]
    private static extern int XSelectInput(IntPtr dpy, nuint w, nint eventMask);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XSetErrorHandler(XErrorHandler handler);

    [DllImport("libXfixes.so.3")]
    private static extern int XFixesQueryExtension(IntPtr dpy, out int eventBase, out int errorBase);

    [DllImport("libXfixes.so.3")]
    private static extern void XFixesSelectSelectionInput(IntPtr dpy, nuint win, nuint selection, nuint eventMask);

    [DllImport("libc", SetLastError = true)]
    private static extern int pipe2(int[] fds, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll(PollFd[] fds, nuint nfds, int timeoutMs);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, byte[] buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, byte[] buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    private const int O_NONBLOCK = 0x800;

    #endregion

    private sealed class IncrSend(nuint requestor, nuint prop, nuint target, byte[] data)
    {
        public nuint Requestor { get; } = requestor;
        public nuint Prop { get; } = prop;
        public nuint Target { get; } = target;
        public byte[] Data { get; } = data;
        public int Offset { get; set; }
    }

    private sealed record ClipboardJob(string Op, object? Arg, TaskCompletionSource<object?> Tcs);

    private readonly string? _displayName;
    private readonly Func<byte[], string, byte[]?>? _imageToPng;
    private readonly object _lock = new();
    private readonly List<string> _ignoredRoots = [];
    private readonly ConcurrentQueue<ClipboardJob> _jobs = new();

    private int _seq = 1;
    private ClipPayload? _ownedPayload;
    private nuint _ownedTime;
    private int _wakeR = -1;
    private int _wakeW = -1;
    private volatile bool _stopRequested;
    private Thread? _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private Exception? _initError;

    // X11-thread-only state
    private IntPtr _dpy;
    private nuint _win;
    private int _xfixesEventBase;
    private readonly Dictionary<string, nuint> _atoms = new(StringComparer.Ordinal);
    private readonly Dictionary<(nuint Requestor, nuint Prop), IncrSend> _incrSends = new();

    public event Action<int>? Changed;

    public X11ClipboardBackend(
        string? displayName = null,
        Func<byte[], string, byte[]?>? imageToPngConverter = null)
    {
        _displayName = displayName;
        _imageToPng = imageToPngConverter;
    }

    public void AddIgnoredRoot(string path)
    {
        var real = Path.GetFullPath(path);
        lock (_lock)
        {
            if (!_ignoredRoots.Contains(real, StringComparer.Ordinal))
                _ignoredRoots.Add(real);
        }
    }

    private bool IsIgnoredPath(string path)
    {
        string real;
        try { real = Path.GetFullPath(path); }
        catch { return false; }

        lock (_lock)
        {
            foreach (var root in _ignoredRoots)
            {
                if (real == root || real.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public bool IsHealthy => _thread is { IsAlive: true } && _initError is null;
    public string? LastError => _initError?.Message;

    public int SequenceNumber()
    {
        lock (_lock) return _seq;
    }

    private void BumpSeqAndNotify()
    {
        int seq;
        lock (_lock)
        {
            _seq++;
            seq = _seq;
        }
        Changed?.Invoke(seq);
    }

    public void Start()
    {
        if (_thread is { IsAlive: true })
            return;
        _thread = null;

        var fds = new int[2];
        if (pipe2(fds, O_NONBLOCK) != 0)
        {
            _initError = new InvalidOperationException("Failed to create wake pipe for X11 clipboard thread");
            throw _initError;
        }
        _wakeR = fds[0];
        _wakeW = fds[1];

        _stopRequested = false;
        _initError = null;
        _ready.Reset();
        _thread = new Thread(RunEventLoop)
        {
            Name = "x11-clipboard",
            IsBackground = true,
        };
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(5)) && _initError is null)
            _initError = new TimeoutException("X11 clipboard thread initialization timed out");
        if (_initError is not null)
            throw new InvalidOperationException(_initError.Message, _initError);
    }

    public void Stop()
    {
        _stopRequested = true;
        Wake();
        if (_thread is not null)
        {
            _thread.Join(TimeSpan.FromSeconds(3));
            _thread = null;
        }
        if (_wakeR >= 0) { close(_wakeR); _wakeR = -1; }
        if (_wakeW >= 0) { close(_wakeW); _wakeW = -1; }
    }

    public void Dispose() => Stop();

    private void Wake()
    {
        if (_wakeW >= 0)
            write(_wakeW, [1], 1);
    }

    private void DrainWake()
    {
        if (_wakeR < 0) return;
        var buf = new byte[64];
        while (read(_wakeR, buf, (nuint)buf.Length) > 0) { }
    }

    private object? Submit(string op, object? arg, TimeSpan timeout)
    {
        if (_thread is null || !_thread.IsAlive)
            return null;
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Enqueue(new ClipboardJob(op, arg, tcs));
        Wake();
        if (!tcs.Task.Wait(timeout))
            throw new TimeoutException($"X11 clipboard op '{op}' timed out");
        return tcs.Task.GetAwaiter().GetResult();
    }

    public ClipPayload Read(bool wantText = true, bool wantImage = true, bool wantFiles = true)
    {
        try
        {
            return Submit("read", (wantText, wantImage, wantFiles), TimeSpan.FromSeconds(7)) as ClipPayload
                   ?? ClipPayload.MakeEmpty(SequenceNumber());
        }
        catch
        {
            return ClipPayload.MakeEmpty(SequenceNumber());
        }
    }

    public void Write(ClipPayload payload)
    {
        if (_thread is null || !_thread.IsAlive)
            return;
        Submit("write", payload, TimeSpan.FromSeconds(4));
    }

    public int WriteAndGetSeq(ClipPayload payload)
    {
        if (_thread is null || !_thread.IsAlive)
            return SequenceNumber();
        var res = Submit("write", payload, TimeSpan.FromSeconds(4));
        return res is int s ? s : SequenceNumber();
    }

    // ---------------- Static URI & MIME Helpers ----------------

    public static List<string> ParseFileUris(byte[] raw, bool gnomeFormat = false)
    {
        var text = Encoding.UTF8.GetString(raw).Replace("\r\n", "\n");
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        if (gnomeFormat && lines.Count > 0 && (lines[0] == "copy" || lines[0] == "cut"))
            lines.RemoveAt(0);

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ln in lines)
        {
            if (string.IsNullOrEmpty(ln) || ln.StartsWith('#'))
                continue;

            string cand;
            if (ln.StartsWith('/'))
            {
                cand = ln;
            }
            else if (Uri.TryCreate(ln, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                if (!string.IsNullOrEmpty(uri.Host) && uri.Host != "localhost")
                    continue;
                cand = Uri.UnescapeDataString(uri.AbsolutePath);
            }
            else
            {
                continue;
            }

            if (string.IsNullOrEmpty(cand) || cand.Contains('\0'))
                continue;
            var norm = cand.Length > 1 ? cand.TrimEnd('/') : cand;
            if (!Path.IsPathRooted(norm) || !seen.Add(norm))
                continue;

            try
            {
                var info = new FileInfo(norm);
                var dinfo = new DirectoryInfo(norm);
                if (info.LinkTarget is not null || dinfo.LinkTarget is not null)
                    continue;
                if (File.Exists(norm) || Directory.Exists(norm))
                    paths.Add(norm);
            }
            catch
            {
                // Ignore unreadable paths
            }
        }
        return paths;
    }

    public static byte[] EncodeUriList(IReadOnlyList<string> paths)
    {
        var uris = paths.Select(p => new Uri(p).AbsoluteUri);
        return Encoding.UTF8.GetBytes(string.Join("\r\n", uris) + "\r\n");
    }

    public static byte[] EncodeGnomeCopiedFiles(IReadOnlyList<string> paths)
    {
        var uris = paths.Select(p => new Uri(p).AbsoluteUri);
        return Encoding.UTF8.GetBytes("copy\n" + string.Join("\n", uris));
    }

    // ---------------- X11 Event Loop Thread ----------------

    private nuint Atom(string name)
    {
        if (_atoms.TryGetValue(name, out var cached))
            return cached;
        var a = XInternAtom(_dpy, name, 0);
        _atoms[name] = a;
        return a;
    }

    private string AtomName(nuint atom)
    {
        if (atom == 0) return string.Empty;
        var ptr = XGetAtomName(_dpy, atom);
        if (ptr == IntPtr.Zero) return string.Empty;
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
        }
        finally
        {
            XFree(ptr);
        }
    }

    private void RunEventLoop()
    {
        try
        {
            XSetErrorHandler(IgnoreErrorDelegate);
            var disp = _displayName ?? (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? ":0" : null);
            _dpy = XOpenDisplay(disp);
            if (_dpy == IntPtr.Zero)
                throw new InvalidOperationException("Cannot open X11 display (is XWayland/DISPLAY available?)");

            if (XFixesQueryExtension(_dpy, out _xfixesEventBase, out _) == 0)
                throw new InvalidOperationException("XFixes extension is not available");

            var root = XDefaultRootWindow(_dpy);
            _win = XCreateWindow(_dpy, root, 0, 0, 1, 1, 0, CopyFromParent, InputOnly, IntPtr.Zero, 0, IntPtr.Zero);
            XSelectInput(_dpy, _win, PropertyChangeMask);

            var clipboardAtom = Atom("CLIPBOARD");
            foreach (var name in new[]
            {
                "TARGETS", "TIMESTAMP", "INCR", "ATOM", "INTEGER",
                "UTF8_STRING", "STRING", "TEXT", "text/plain;charset=utf-8", "text/plain",
                "image/png", "image/jpeg", "image/bmp", "image/webp", "image/tiff", "image/gif",
                "text/uri-list", "x-special/gnome-copied-files", "REIMS_CLIP_PROP",
            })
            {
                Atom(name);
            }

            XFixesSelectSelectionInput(_dpy, root, clipboardAtom, XFixesSetSelectionOwnerNotifyMask);
            XFlush(_dpy);
        }
        catch (Exception ex)
        {
            _initError = ex;
            _ready.Set();
            return;
        }

        _ready.Set();
        int x11Fd = XConnectionNumber(_dpy);
        var pollFds = new PollFd[2];

        try
        {
            while (!_stopRequested)
            {
                ProcessPendingEvents();
                ProcessJobs();
                if (_stopRequested) break;
                ProcessPendingEvents();

                pollFds[0] = new PollFd { fd = x11Fd, events = POLLIN, revents = 0 };
                pollFds[1] = new PollFd { fd = _wakeR, events = POLLIN, revents = 0 };
                poll(pollFds, 2, 500);
                if ((pollFds[1].revents & POLLIN) != 0)
                    DrainWake();
            }
        }
        finally
        {
            if (_win != 0 && _dpy != IntPtr.Zero)
                XDestroyWindow(_dpy, _win);
            if (_dpy != IntPtr.Zero)
                XCloseDisplay(_dpy);
            _win = 0;
            _dpy = IntPtr.Zero;
        }
    }

    private void ProcessPendingEvents()
    {
        var ev = default(XEvent);
        while (XPending(_dpy) > 0)
        {
            XNextEvent(_dpy, ref ev);
            HandleEvent(ref ev);
        }
    }

    private void HandleEvent(ref XEvent ev)
    {
        if (ev.type == _xfixesEventBase + XFixesSelectionNotify)
        {
            if (ev.xfixes_selection.selection == Atom("CLIPBOARD") &&
                ev.xfixes_selection.owner != _win)
            {
                lock (_lock) _ownedPayload = null;
                BumpSeqAndNotify();
            }
        }
        else if (ev.type == SelectionClear)
        {
            if (ev.xselectionclear.selection == Atom("CLIPBOARD"))
            {
                lock (_lock) _ownedPayload = null;
                _incrSends.Clear();
            }
        }
        else if (ev.type == SelectionRequest)
        {
            HandleSelectionRequest(ev.xselectionrequest);
        }
        else if (ev.type == PropertyNotify)
        {
            HandlePropertyNotify(ev.xproperty);
        }
    }

    private void ProcessJobs()
    {
        while (_jobs.TryDequeue(out var job))
        {
            try
            {
                if (job.Op == "read")
                {
                    var (wt, wi, wf) = ((bool, bool, bool))job.Arg!;
                    job.Tcs.SetResult(ReadOnX11(wt, wi, wf));
                }
                else if (job.Op == "write")
                {
                    int seq = WriteOnX11((ClipPayload)job.Arg!);
                    job.Tcs.SetResult(seq);
                }
                else
                {
                    job.Tcs.SetException(new InvalidOperationException($"Unknown job {job.Op}"));
                }
            }
            catch (Exception ex)
            {
                job.Tcs.SetException(ex);
            }
        }
    }

    // ---------------- Writing / Serving Clipboard ----------------

    private int WriteOnX11(ClipPayload payload)
    {
        var clipboardAtom = Atom("CLIPBOARD");
        _incrSends.Clear();
        int seq;
        lock (_lock)
        {
            _seq++;
            seq = _seq;
            if (payload.Kind == ClipKind.Empty)
            {
                _ownedPayload = null;
            }
            else
            {
                _ownedPayload = new ClipPayload
                {
                    Kind = payload.Kind,
                    Data = payload.Data,
                    Files = payload.Files,
                    Seq = seq,
                    Sha256 = payload.Sha256,
                };
            }
            _ownedTime = (nuint)(Environment.TickCount64 & 0xFFFFFFFF);
        }

        XSetSelectionOwner(_dpy, clipboardAtom, payload.Kind == ClipKind.Empty ? 0 : _win, CurrentTime);
        XFlush(_dpy);
        return seq;
    }

    private nuint[] TargetsForPayload(ClipPayload payload)
    {
        var list = new List<nuint> { Atom("TARGETS"), Atom("TIMESTAMP") };
        switch (payload.Kind)
        {
            case ClipKind.Text:
                list.AddRange([Atom("UTF8_STRING"), Atom("text/plain;charset=utf-8"), Atom("text/plain"), Atom("STRING")]);
                break;
            case ClipKind.Png:
                list.Add(Atom("image/png"));
                break;
            case ClipKind.Files:
                list.AddRange([Atom("x-special/gnome-copied-files"), Atom("text/uri-list"), Atom("UTF8_STRING"), Atom("text/plain;charset=utf-8")]);
                break;
        }
        return [.. list];
    }

    private (nuint Type, byte[] Data)? DataForTarget(ClipPayload payload, nuint target)
    {
        if (payload.Kind == ClipKind.Text)
        {
            if (target == Atom("UTF8_STRING") || target == Atom("text/plain;charset=utf-8") ||
                target == Atom("text/plain") || target == Atom("TEXT"))
                return (target, payload.Data);
            if (target == Atom("STRING"))
                return (target, Encoding.Latin1.GetBytes(Encoding.UTF8.GetString(payload.Data)));
        }
        else if (payload.Kind == ClipKind.Png)
        {
            if (target == Atom("image/png"))
                return (target, payload.Data);
        }
        else if (payload.Kind == ClipKind.Files)
        {
            if (target == Atom("x-special/gnome-copied-files"))
                return (target, EncodeGnomeCopiedFiles(payload.Files));
            if (target == Atom("text/uri-list"))
                return (target, EncodeUriList(payload.Files));
            if (target == Atom("UTF8_STRING") || target == Atom("text/plain;charset=utf-8"))
                return (target, Encoding.UTF8.GetBytes(string.Join("\n", payload.Files)));
        }
        return null;
    }

    private void SendSelectionNotify(in XSelectionRequestEvent req, nuint prop)
    {
        var reply = new XEvent
        {
            xselection = new XSelectionEvent
            {
                type = SelectionNotify,
                serial = 0,
                send_event = 1,
                display = _dpy,
                requestor = req.requestor,
                selection = req.selection,
                target = req.target,
                property = prop,
                time = req.time,
            },
        };
        XSendEvent(_dpy, req.requestor, 0, 0, ref reply);
        XFlush(_dpy);
    }

    private unsafe void HandleSelectionRequest(in XSelectionRequestEvent req)
    {
        ClipPayload? payload;
        nuint ts;
        lock (_lock)
        {
            payload = _ownedPayload;
            ts = _ownedTime;
        }

        nuint prop = req.property != 0 ? req.property : req.target;
        if (payload is null || req.selection != Atom("CLIPBOARD"))
        {
            SendSelectionNotify(req, 0);
            return;
        }

        if (req.target == Atom("TARGETS"))
        {
            var atoms = TargetsForPayload(payload);
            fixed (nuint* p = atoms)
            {
                XChangeProperty(_dpy, req.requestor, prop, Atom("ATOM"), 32, PropModeReplace, (IntPtr)p, atoms.Length);
            }
            SendSelectionNotify(req, prop);
            return;
        }

        if (req.target == Atom("TIMESTAMP"))
        {
            var arr = new[] { ts };
            fixed (nuint* p = arr)
            {
                XChangeProperty(_dpy, req.requestor, prop, Atom("INTEGER"), 32, PropModeReplace, (IntPtr)p, 1);
            }
            SendSelectionNotify(req, prop);
            return;
        }

        var resolved = DataForTarget(payload, req.target);
        if (resolved is null)
        {
            SendSelectionNotify(req, 0);
            return;
        }

        var (ptype, data) = resolved.Value;
        if (data.Length <= IncrThreshold)
        {
            fixed (byte* p = data)
            {
                XChangeProperty(_dpy, req.requestor, prop, ptype, 8, PropModeReplace, data.Length > 0 ? (IntPtr)p : IntPtr.Zero, data.Length);
            }
            SendSelectionNotify(req, prop);
            return;
        }

        // Large payload via ICCCM INCR protocol
        XSelectInput(_dpy, req.requestor, PropertyChangeMask);
        var sizeArr = new[] { (nuint)data.Length };
        fixed (nuint* p = sizeArr)
        {
            XChangeProperty(_dpy, req.requestor, prop, Atom("INCR"), 32, PropModeReplace, (IntPtr)p, 1);
        }
        _incrSends[(req.requestor, prop)] = new IncrSend(req.requestor, prop, ptype, data);
        SendSelectionNotify(req, prop);
    }

    private unsafe void HandlePropertyNotify(in XPropertyEvent ev)
    {
        if (ev.state != PropertyDelete)
            return;
        var key = (ev.window, ev.atom);
        if (!_incrSends.TryGetValue(key, out var xfer))
            return;

        int remain = xfer.Data.Length - xfer.Offset;
        int len = Math.Min(IncrThreshold, Math.Max(0, remain));
        if (len > 0)
        {
            fixed (byte* p = &xfer.Data[xfer.Offset])
            {
                XChangeProperty(_dpy, xfer.Requestor, xfer.Prop, xfer.Target, 8, PropModeReplace, (IntPtr)p, len);
            }
            xfer.Offset += len;
        }
        else
        {
            XChangeProperty(_dpy, xfer.Requestor, xfer.Prop, xfer.Target, 8, PropModeReplace, IntPtr.Zero, 0);
            _incrSends.Remove(key);
        }
        XFlush(_dpy);
    }

    // ---------------- Reading Host Clipboard ----------------

    private ClipPayload ReadOnX11(bool wantText, bool wantImage, bool wantFiles)
    {
        int seq;
        ClipPayload? owned;
        lock (_lock)
        {
            seq = _seq;
            owned = _ownedPayload;
        }

        var clipboardAtom = Atom("CLIPBOARD");
        var owner = XGetSelectionOwner(_dpy, clipboardAtom);
        if (owner == 0)
            return ClipPayload.MakeEmpty(seq);
        if (owner == _win && owned is not null)
        {
            return owned.Kind switch
            {
                ClipKind.Files when !wantFiles => ClipPayload.MakeEmpty(seq),
                ClipKind.Png when !wantImage => ClipPayload.MakeEmpty(seq),
                ClipKind.Text when !wantText => ClipPayload.MakeEmpty(seq),
                _ => owned,
            };
        }

        var targetsRes = ConvertAndRead(Atom("TARGETS"));
        if (targetsRes is null || targetsRes.Value.Format != 32 || targetsRes.Value.Data.Length == 0)
            return ClipPayload.MakeEmpty(seq);

        var tBytes = targetsRes.Value.Data;
        int wordSize = IntPtr.Size;
        int count = tBytes.Length / wordSize;
        var nameToAtom = new Dictionary<string, nuint>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var a = (nuint)BitConverter.ToUInt64(tBytes, i * wordSize);
            if (a == 0) continue;
            var name = AtomName(a);
            if (!string.IsNullOrEmpty(name))
                nameToAtom[name] = a;
        }

        if (wantFiles)
        {
            bool sawIgnoredStaged = false;
            foreach (var (mime, isGnome) in new[] { ("x-special/gnome-copied-files", true), ("text/uri-list", false) })
            {
                if (!nameToAtom.TryGetValue(mime, out var atom))
                    continue;
                var res = ConvertAndRead(atom);
                if (res is null || res.Value.Data.Length == 0)
                    continue;
                var rawPaths = ParseFileUris(res.Value.Data, isGnome);
                var filtered = rawPaths.Where(p => !IsIgnoredPath(p)).ToList();
                if (filtered.Count > 0)
                    return ClipPayload.MakeFiles(filtered, seq);
                if (rawPaths.Count > 0)
                    sawIgnoredStaged = true;
            }
            if (sawIgnoredStaged)
                return ClipPayload.MakeEmpty(seq);
        }

        if (wantImage)
        {
            foreach (var mime in ImageMimeCandidates)
            {
                if (!nameToAtom.TryGetValue(mime, out var atom))
                    continue;
                var res = ConvertAndRead(atom);
                if (res is null || res.Value.Data.Length == 0)
                    continue;
                var png = mime == "image/png"
                    ? res.Value.Data
                    : _imageToPng?.Invoke(res.Value.Data, mime);
                if (png is { Length: > 0 })
                    return ClipPayload.MakePng(png, seq);
            }
        }

        if (wantText)
        {
            foreach (var mime in TextMimeCandidates)
            {
                if (!nameToAtom.TryGetValue(mime, out var atom))
                    continue;
                var res = ConvertAndRead(atom);
                if (res is null || res.Value.Data.Length == 0)
                    continue;
                var enc = mime == "STRING" ? Encoding.Latin1 : Encoding.UTF8;
                var text = enc.GetString(res.Value.Data).TrimEnd('\0');
                if (!string.IsNullOrEmpty(text))
                    return ClipPayload.MakeText(text, seq);
            }
        }

        return ClipPayload.MakeEmpty(seq);
    }

    private (nuint Type, int Format, byte[] Data)? ConvertAndRead(nuint target)
    {
        var clipboardAtom = Atom("CLIPBOARD");
        var prop = Atom("REIMS_CLIP_PROP");
        XDeleteProperty(_dpy, _win, prop);
        XConvertSelection(_dpy, clipboardAtom, target, prop, _win, CurrentTime);
        XFlush(_dpy);

        var deadline = DateTime.UtcNow + ReadTimeout;
        var selEv = WaitSelectionNotify(target, deadline);
        if (selEv is null || selEv.Value.property == 0)
            return null;

        var (actualType, actualFmt, raw) = ReadProperty(prop, delete: true);
        if (actualType == Atom("INCR"))
        {
            using var ms = new MemoryStream();
            while (DateTime.UtcNow < deadline)
            {
                if (!WaitPropertyNewValue(prop, deadline))
                    return null;
                var (cType, cFmt, part) = ReadProperty(prop, delete: true);
                if (cType == 0)
                    continue;
                if (part.Length == 0)
                    return (actualType, cFmt, ms.ToArray());
                if (ms.Length + part.Length > MaxReadBytes)
                    return null;
                ms.Write(part, 0, part.Length);
                actualFmt = cFmt;
            }
            return null;
        }

        return (actualType, actualFmt, raw);
    }

    private XSelectionEvent? WaitSelectionNotify(nuint target, DateTime deadline)
    {
        int x11Fd = XConnectionNumber(_dpy);
        var pollFds = new PollFd[1];
        var ev = default(XEvent);
        while (true)
        {
            while (XPending(_dpy) > 0)
            {
                XNextEvent(_dpy, ref ev);
                if (ev.type == SelectionNotify && ev.xselection.target == target)
                    return ev.xselection;
                HandleEvent(ref ev);
            }
            var rem = deadline - DateTime.UtcNow;
            if (rem <= TimeSpan.Zero)
                return null;
            pollFds[0] = new PollFd { fd = x11Fd, events = POLLIN, revents = 0 };
            poll(pollFds, 1, Math.Min((int)rem.TotalMilliseconds + 1, 250));
        }
    }

    private bool WaitPropertyNewValue(nuint prop, DateTime deadline)
    {
        int x11Fd = XConnectionNumber(_dpy);
        var pollFds = new PollFd[1];
        var ev = default(XEvent);
        while (true)
        {
            while (XPending(_dpy) > 0)
            {
                XNextEvent(_dpy, ref ev);
                if (ev.type == PropertyNotify &&
                    ev.xproperty.window == _win &&
                    ev.xproperty.atom == prop &&
                    ev.xproperty.state == PropertyNewValue)
                    return true;
                HandleEvent(ref ev);
            }
            var rem = deadline - DateTime.UtcNow;
            if (rem <= TimeSpan.Zero)
                return false;
            pollFds[0] = new PollFd { fd = x11Fd, events = POLLIN, revents = 0 };
            poll(pollFds, 1, Math.Min((int)rem.TotalMilliseconds + 1, 250));
        }
    }

    private (nuint ActualType, int ActualFmt, byte[] Raw) ReadProperty(nuint prop, bool delete)
    {
        int rc = XGetWindowProperty(
            _dpy, _win, prop, 0, MaxReadBytes / 4, delete ? 1 : 0,
            AnyPropertyType, out var actualType, out var actualFmt,
            out var nitems, out _, out var dataPtr);

        if (rc != 0 || dataPtr == IntPtr.Zero)
            return (actualType, actualFmt, []);

        try
        {
            int count = (int)nitems;
            int nbytes = actualFmt switch
            {
                8 => count,
                16 => count * 2,
                32 => count * IntPtr.Size,
                _ => 0,
            };
            if (nbytes <= 0)
                return (actualType, actualFmt, []);
            var raw = new byte[nbytes];
            Marshal.Copy(dataPtr, raw, 0, nbytes);
            return (actualType, actualFmt, raw);
        }
        finally
        {
            XFree(dataPtr);
        }
    }
}
