using System.Text;
using ReimsConsole.Core.Bootstrap;
using ReimsConsole.Core.Bridge;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class DoctorDialog
{
    private readonly Adw.Dialog _dialog;
    private readonly Adw.ToastOverlay _localToastOverlay;
    private readonly Gtk.Window _parentWindow;
    private readonly ReimsCtlClient _ctl;
    private readonly HostBridgeServer _bridge;

    private readonly Adw.PreferencesGroup _issuesGroup;
    private readonly Adw.PreferencesGroup _okGroup;
    private readonly Gtk.Button _refreshBtn;
    private readonly Gtk.Button _copyBtn;
    private readonly Gtk.Button _installDesktopBtn;
    private readonly Gtk.Button _removeDesktopBtn;
    private readonly Action<string> _toast;
    private readonly List<Gtk.Widget> _issueRows = [];
    private readonly List<Gtk.Widget> _okRows = [];
    private List<DoctorEntry> _lastEntries = [];
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _closed;

    public DoctorDialog(
        Gtk.Window parentWindow,
        ReimsCtlClient ctl,
        HostBridgeServer bridge,
        Action<string> toast)
    {
        _parentWindow = parentWindow;
        _ctl = ctl;
        _bridge = bridge;
        _toast = toast;

        _dialog = Adw.Dialog.New();
        _dialog.Title = "宿主机环境体检";
        _dialog.ContentWidth = 680;
        _dialog.ContentHeight = 560;
        _dialog.OnClosed += (_, _) =>
        {
            _closed = true;
            _cts?.Cancel();
        };

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();

        _refreshBtn = Gtk.Button.NewWithLabel("重新检测");
        _refreshBtn.OnClicked += (_, _) => RunCheck();
        header.PackStart(_refreshBtn);

        _copyBtn = Gtk.Button.NewWithLabel("复制报告");
        _copyBtn.Sensitive = false;
        _copyBtn.OnClicked += (_, _) => CopyReport();
        header.PackEnd(_copyBtn);

        _installDesktopBtn = Gtk.Button.NewWithLabel("安装桌面集成");
        _installDesktopBtn.TooltipText = "把当前程序复制到 ~/.local/share/reims-console 并写入应用菜单";
        _installDesktopBtn.OnClicked += (_, _) => InstallDesktopEntry();
        header.PackEnd(_installDesktopBtn);

        _removeDesktopBtn = Gtk.Button.NewWithLabel("移除桌面集成");
        _removeDesktopBtn.TooltipText = "删除应用菜单入口、图标与 ~/.local/share/reims-console 副本";
        _removeDesktopBtn.OnClicked += (_, _) => RemoveDesktopEntry();
        header.PackEnd(_removeDesktopBtn);
        toolbar.AddTopBar(header);

        var page = Adw.PreferencesPage.New();

        _issuesGroup = Adw.PreferencesGroup.New();
        _issuesGroup.Title = "需要注意或修复的项目";
        _issuesGroup.Visible = false;
        page.Add(_issuesGroup);

        _okGroup = Adw.PreferencesGroup.New();
        _okGroup.Title = "检查结果";
        page.Add(_okGroup);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.Vexpand = true;
        scroll.Hexpand = true;
        scroll.SetChild(page);
        toolbar.SetContent(scroll);

        _localToastOverlay = Adw.ToastOverlay.New();
        _localToastOverlay.Child = toolbar;
        _dialog.SetChild(_localToastOverlay);
        RunCheck();
    }

    private void ShowLocalToast(string msg)
    {
        var t = Adw.Toast.New(msg);
        t.Timeout = 4;
        _localToastOverlay.AddToast(t);
    }

    public void Present(Gtk.Widget parent) => _dialog.Present(parent);

    private void RunCheck()
    {
        if (_running) return;
        _running = true;
        _refreshBtn.Sensitive = false;
        _copyBtn.Sensitive = false;

        ClearGroup(_issuesGroup, _issueRows);
        ClearGroup(_okGroup, _okRows);
        _issuesGroup.Visible = false;

        var loading = Adw.ActionRow.New();
        loading.Title = "正在检测宿主机环境…";
        loading.Subtitle = "正在调用 reims-ctl doctor 与控制台检查项";
        var spinner = Gtk.Spinner.New();
        spinner.Start();
        spinner.Valign = Gtk.Align.Center;
        loading.AddSuffix(spinner);
        _okGroup.Add(loading);
        _okRows.Add(loading);

        var clipHealthy = _bridge.ClipboardHealthy;
        var clipErr = _bridge.ClipboardError;
        var utilPath = AppPaths.DetectReimsUtil(_ctl.Binary);

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            List<DoctorEntry> entries = [];
            Exception? err = null;
            try
            {
                entries = await _ctl.DoctorAsync(clipHealthy, clipErr, utilPath, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                _cts?.Dispose();
                _cts = null;
                if (_closed) return false;
                _running = false;
                _refreshBtn.Sensitive = true;
                ApplyResults(entries, err);
                return false;
            });
        });
    }

    private void ApplyResults(List<DoctorEntry> entries, Exception? err)
    {
        ClearGroup(_issuesGroup, _issueRows);
        ClearGroup(_okGroup, _okRows);

        if (err is not null)
        {
            var errRow = Adw.ActionRow.New();
            errRow.Title = "环境体检执行失败";
            errRow.Subtitle = err.Message;
            var icon = Gtk.Image.NewFromIconName("dialog-error-symbolic");
            icon.AddCssClass("error");
            errRow.AddPrefix(icon);
            _issuesGroup.Add(errRow);
            _issueRows.Add(errRow);
            _issuesGroup.Visible = true;
            return;
        }

        _lastEntries = entries;
        _copyBtn.Sensitive = entries.Count > 0;

        foreach (var e in entries)
        {
            var row = Adw.ActionRow.New();
            row.Title = e.Key;
            row.Subtitle = e.Message;

            var (iconName, css) = e.Level switch
            {
                "fail" => ("dialog-error-symbolic", "error"),
                "warn" => ("dialog-warning-symbolic", "warning"),
                "ok" => ("emblem-ok-symbolic", "success"),
                _ => ("dialog-information-symbolic", "dim-label"),
            };
            var icon = Gtk.Image.NewFromIconName(iconName);
            icon.AddCssClass(css);
            row.AddPrefix(icon);

            if (e.Level is "fail" or "warn")
            {
                _issuesGroup.Add(row);
                _issueRows.Add(row);
            }
            else
            {
                _okGroup.Add(row);
                _okRows.Add(row);
            }
        }

        if (entries.Any(e => (e.Key == "reims-ctl" || e.Key == "reims-util") &&
                             (e.Level == "fail" || e.Level == "warn")))
        {
            var installRow = Adw.ActionRow.New();
            installRow.Title = "安装 reims-vgpu（reims-ctl / reims-util）";
            installRow.Subtitle = "从上游仓库克隆并运行其安装脚本，全程无需打开终端";
            var installBtn = Gtk.Button.NewWithLabel("一键安装");
            installBtn.Valign = Gtk.Align.Center;
            installBtn.AddCssClass("suggested-action");
            installBtn.OnClicked += (_, _) => OpenBootstrap();
            installRow.AddSuffix(installBtn);
            _issuesGroup.Add(installRow);
            _issueRows.Add(installRow);
        }

        _issuesGroup.Visible = _issueRows.Count > 0;
        _okGroup.Title = _issueRows.Count > 0 ? "正常项目" : "全部检查项通过";
    }

    private void OpenBootstrap()
    {
        var dlg = new BootstrapDialog(_parentWindow, _toast, RunCheck);
        dlg.Present(_parentWindow);
    }

    private async void InstallDesktopEntry()
    {
        _installDesktopBtn.Sensitive = false;
        try
        {
            var result = await Task.Run(() =>
                DesktopIntegration.Install(AppContext.BaseDirectory, AppPaths.HomeDir));
            _toast($"桌面集成已安装：{result.DesktopFilePath}");
        }
        catch (Exception ex)
        {
            _toast($"安装桌面集成失败: {ex.Message}");
        }
        finally
        {
            _installDesktopBtn.Sensitive = true;
        }
    }

    private async void RemoveDesktopEntry()
    {
        _removeDesktopBtn.Sensitive = false;
        try
        {
            var result = await Task.Run(() =>
                DesktopIntegration.Uninstall(AppPaths.HomeDir, AppContext.BaseDirectory));
            if (result.Refused)
                _toast("当前正从安装目录运行，无法移除；请先退出后从其他位置运行");
            else if (result.Failed.Count > 0)
                _toast($"部分移除失败（成功 {result.Removed.Count}，失败 {result.Failed.Count}）");
            else
                _toast(result.Removed.Count > 0 ? "桌面集成已移除" : "未发现可移除的桌面集成");
        }
        catch (Exception ex)
        {
            _toast($"移除桌面集成失败: {ex.Message}");
        }
        finally
        {
            _removeDesktopBtn.Sensitive = true;
        }
    }

    private void CopyReport()
    {
        if (_lastEntries.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var e in _lastEntries)
            sb.Append('[').Append(e.Level.ToUpperInvariant()).Append("] ").Append(e.Key).Append(": ").AppendLine(e.Message);
        try
        {
            _parentWindow.GetClipboard().SetText(sb.ToString());
            ShowLocalToast("已复制环境体检报告到剪贴板");
        }
        catch (Exception ex)
        {
            ShowLocalToast($"复制失败: {ex.Message}");
        }
    }

    private static void ClearGroup(Adw.PreferencesGroup group, List<Gtk.Widget> rows)
    {
        foreach (var r in rows)
            group.Remove(r);
        rows.Clear();
    }
}
