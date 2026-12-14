using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class LogViewerWindow
{
    private readonly Adw.Window _window;
    private readonly Gtk.TextBuffer _buffer;
    private readonly Gtk.TextView _textView;
    private readonly Gtk.ScrolledWindow _scroll;
    private readonly ReimsCtlClient _ctl;
    private readonly string _vmName;
    private string? _lastText;
    private bool _stickToBottom = true;
    private bool _programmaticScroll;
    private bool _closed;

    public LogViewerWindow(Gtk.Window parent, ReimsCtlClient ctl, string vmName)
    {
        _ctl = ctl;
        _vmName = vmName;

        _window = Adw.Window.New();
        _window.Title = $"{vmName} — 运行日志";
        _window.TransientFor = parent;
        _window.DefaultWidth = 820;
        _window.DefaultHeight = 540;

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        var refreshBtn = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        refreshBtn.TooltipText = "刷新日志";
        refreshBtn.OnClicked += (_, _) => Reload();
        header.PackEnd(refreshBtn);
        toolbar.AddTopBar(header);

        _buffer = Gtk.TextBuffer.New(null);
        _textView = Gtk.TextView.NewWithBuffer(_buffer);
        _textView.Editable = false;
        _textView.Monospace = true;
        _textView.WrapMode = Gtk.WrapMode.WordChar;
        _textView.TopMargin = 10;
        _textView.BottomMargin = 10;
        _textView.LeftMargin = 12;
        _textView.RightMargin = 12;

        _scroll = Gtk.ScrolledWindow.New();
        _scroll.Vexpand = true;
        _scroll.Hexpand = true;
        _scroll.SetChild(_textView);
        toolbar.SetContent(_scroll);
        _window.SetContent(toolbar);

        var vadj = _scroll.Vadjustment;
        if (vadj is not null)
        {
            vadj.OnValueChanged += (_, _) =>
            {
                if (!_programmaticScroll)
                    _stickToBottom = IsAtBottom(vadj);
            };
            vadj.OnChanged += (_, _) =>
            {
                if (_stickToBottom && !_closed)
                    ScrollToBottom();
            };
        }

        _window.OnCloseRequest += (_, _) =>
        {
            _closed = true;
            return false;
        };

        Reload();
        GLib.Functions.TimeoutAdd(0, 2000, () =>
        {
            if (_closed) return false;
            Reload();
            return true;
        });
    }

    public void Present() => _window.Present();

    private static bool IsAtBottom(Gtk.Adjustment vadj) =>
        vadj.Upper <= vadj.PageSize + 2.0 ||
        (vadj.Value + vadj.PageSize >= vadj.Upper - 24.0);

    private void ScrollToBottom()
    {
        var vadj = _scroll.Vadjustment;
        if (vadj is null) return;
        _programmaticScroll = true;
        try
        {
            _buffer.GetEndIter(out var endIter);
            _textView.ScrollToIter(endIter, 0.0, false, 0.0, 1.0);
            var target = Math.Max(vadj.Lower, vadj.Upper - vadj.PageSize);
            if (Math.Abs(vadj.Value - target) > 0.5)
                vadj.Value = target;
        }
        finally
        {
            _programmaticScroll = false;
        }
    }

    public void Reload()
    {
        _ = Task.Run(async () =>
        {
            string text;
            try
            {
                text = await _ctl.ReadLogTailAsync(_vmName);
            }
            catch (Exception ex)
            {
                text = $"读取日志失败: {ex.Message}";
            }
            if (string.IsNullOrEmpty(text))
                text = "(日志为空)";

            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                if (string.Equals(text, _lastText, StringComparison.Ordinal))
                    return false;

                var vadj = _scroll.Vadjustment;
                bool shouldStick = _lastText is null || _stickToBottom || (vadj is not null && IsAtBottom(vadj));
                _lastText = text;
                _stickToBottom = shouldStick;

                _programmaticScroll = true;
                try
                {
                    _buffer.SetText(text, -1);
                }
                finally
                {
                    _programmaticScroll = false;
                }

                if (shouldStick)
                {
                    ScrollToBottom();
                    GLib.Functions.IdleAdd(0, () =>
                    {
                        if (!_closed && _stickToBottom)
                            ScrollToBottom();
                        return false;
                    });
                }
                return false;
            });
        });
    }
}
