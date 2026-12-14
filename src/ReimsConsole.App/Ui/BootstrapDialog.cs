using ReimsConsole.Core.Bootstrap;

namespace ReimsConsole.App.Ui;

public sealed class BootstrapDialog
{
    private readonly Adw.Dialog _dialog;
    private readonly Gtk.TextBuffer _buffer;
    private readonly Gtk.Button _startBtn;
    private readonly Gtk.Button _closeBtn;
    private readonly Action<string> _toast;
    private readonly Action _onFinished;
    private CancellationTokenSource? _cts;
    private bool _closed;

    public BootstrapDialog(Gtk.Window parentWindow, Action<string> toast, Action onFinished)
    {
        _toast = toast;
        _onFinished = onFinished;

        _dialog = Adw.Dialog.New();
        _dialog.Title = "安装 reims-vgpu（reims-ctl / reims-util）";
        _dialog.ContentWidth = 720;
        _dialog.ContentHeight = 520;
        _dialog.OnClosed += (_, _) =>
        {
            _closed = true;
            _cts?.Cancel();
        };

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        _startBtn = Gtk.Button.NewWithLabel("开始安装");
        _startBtn.AddCssClass("suggested-action");
        _startBtn.OnClicked += (_, _) => Start();
        header.PackStart(_startBtn);

        _closeBtn = Gtk.Button.NewWithLabel("关闭");
        _closeBtn.Sensitive = false;
        _closeBtn.OnClicked += (_, _) => _dialog.Close();
        header.PackEnd(_closeBtn);
        toolbar.AddTopBar(header);

        var description = Gtk.Label.New(
            "将从上游仓库下载 reims-vgpu 并运行其安装脚本，全程无需打开终端。\n" +
            "安装完成后回到「环境体检」重新检测即可。");
        description.MarginTop = 12;
        description.MarginBottom = 6;
        description.MarginStart = 24;
        description.MarginEnd = 24;
        description.Xalign = 0;
        description.Wrap = true;
        description.AddCssClass("dim-label");

        _buffer = Gtk.TextBuffer.New(null);
        var textView = Gtk.TextView.NewWithBuffer(_buffer);
        textView.Editable = false;
        textView.Monospace = true;
        textView.WrapMode = Gtk.WrapMode.WordChar;
        _buffer.SetText("准备就绪。", -1);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.Vexpand = true;
        scroll.SetChild(textView);
        scroll.MarginStart = 18;
        scroll.MarginEnd = 18;
        scroll.MarginBottom = 18;

        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        box.Append(description);
        box.Append(scroll);
        toolbar.SetContent(box);
        _dialog.SetChild(toolbar);
    }

    public void Present(Gtk.Widget parent) => _dialog.Present(parent);

    private void Start()
    {
        if (_cts is not null)
            return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _startBtn.Sensitive = false;
        _closeBtn.Sensitive = false;
        Append("开始安装 reims-vgpu…");

        var progress = new Progress<string>(line =>
        {
            GLib.Functions.IdleAdd(0, () =>
            {
                if (!_closed)
                    Append(line);
                return false;
            });
        });

        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                var plan = ReimsVgpuInstaller.BuildPlan(ReimsVgpuInstaller.DefaultCheckoutDirectory);
                await ReimsVgpuInstaller.RunAsync(plan, progress, ct);
            }
            catch (OperationCanceledException)
            {
                if (!_closed)
                    error = new InvalidOperationException("安装已取消或超时");
            }
            catch (Exception ex)
            {
                error = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                _cts?.Dispose();
                _cts = null;
                if (_closed) return false;
                _startBtn.Sensitive = true;
                _closeBtn.Sensitive = true;
                if (error is not null)
                {
                    Append($"安装失败：{error.Message}");
                    _toast($"安装失败: {error.Message}");
                }
                else
                {
                    Append("安装完成。");
                    _toast("reims-vgpu 安装完成，请重新检测");
                    _onFinished();
                }
                return false;
            });
        });
    }

    private void Append(string line)
    {
        _buffer.GetEndIter(out var end);
        _buffer.Insert(end, line.TrimEnd('\r', '\n') + "\n", -1);
    }
}
