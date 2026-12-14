using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class InstallerManagerDialog
{
    private readonly Adw.Dialog _dialog;
    private readonly Adw.ToastOverlay _localToastOverlay;
    private readonly Gtk.Window _parentWindow;
    private readonly ReimsCtlClient _ctl;
    private readonly ReimsUtilClient _util;
    private readonly Action? _onChanged;

    private readonly Adw.PreferencesGroup _downloadedGroup;
    private readonly List<Gtk.Widget> _downloadedRows = [];
    private readonly Adw.ComboRow _kindRow;
    private readonly Adw.ComboRow _releaseRow;
    private readonly Gtk.Button _downloadBtn;
    private readonly Gtk.ProgressBar _progressBar;
    private readonly Gtk.Label _statusLabel;

    private List<OfflineInstallerRelease> _offlineReleases = [];
    private List<OnlineInstallerRelease> _onlineReleases = [];
    private CancellationTokenSource? _downloadCts;
    private bool _closed;
    private bool _loadingCatalog;

    public InstallerManagerDialog(
        Gtk.Window parentWindow,
        ReimsCtlClient ctl,
        ReimsUtilClient util,
        Action<string> toast,
        Action? onChanged = null)
    {
        _parentWindow = parentWindow;
        _ctl = ctl;
        _util = util;
        _ = toast;
        _onChanged = onChanged;

        _dialog = Adw.Dialog.New();
        _dialog.Title = "macOS 安装器管理";
        _dialog.ContentWidth = 700;
        _dialog.ContentHeight = 600;
        _dialog.OnClosed += (_, _) =>
        {
            _closed = true;
            _downloadCts?.Cancel();
        };

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        var refreshBtn = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        refreshBtn.TooltipText = "刷新列表";
        refreshBtn.OnClicked += (_, _) =>
        {
            ReloadDownloaded();
            ReloadCatalog();
        };
        header.PackStart(refreshBtn);
        toolbar.AddTopBar(header);

        var page = Adw.PreferencesPage.New();

        _downloadedGroup = Adw.PreferencesGroup.New();
        _downloadedGroup.Title = "本机已下载的安装器";
        _downloadedGroup.Description = $"存储目录：{AppPaths.InstallersDir}";
        page.Add(_downloadedGroup);

        var dlGroup = Adw.PreferencesGroup.New();
        dlGroup.Title = "从 Apple 官方源下载新安装器";
        dlGroup.Description = "下载支持断点续传：取消后再次选择同一版本即可继续下载。";

        _kindRow = Adw.ComboRow.New();
        _kindRow.Title = "安装器类型";
        _kindRow.Model = Gtk.StringList.New([
            "离线完整安装器（推荐，13–18 GB，安装无需联网）",
            "在线恢复镜像（约 1 GB，需在恢复模式联网下载系统）",
        ]);
        _kindRow.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected")
                PopulateReleaseCombo();
        };
        dlGroup.Add(_kindRow);

        _releaseRow = Adw.ComboRow.New();
        _releaseRow.Title = "macOS 版本";
        _releaseRow.Model = Gtk.StringList.New(["正在读取 Apple 目录…"]);
        _releaseRow.Sensitive = false;
        dlGroup.Add(_releaseRow);

        var actionRow = Adw.ActionRow.New();
        actionRow.Title = "下载控制";
        actionRow.Subtitle = "准备就绪";
        _downloadBtn = Gtk.Button.NewWithLabel("开始下载");
        _downloadBtn.Valign = Gtk.Align.Center;
        _downloadBtn.AddCssClass("suggested-action");
        _downloadBtn.Sensitive = false;
        _downloadBtn.OnClicked += (_, _) => OnToggleDownload();
        actionRow.AddSuffix(_downloadBtn);
        dlGroup.Add(actionRow);

        var progBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        progBox.MarginTop = 6;
        progBox.MarginBottom = 6;
        progBox.MarginStart = 12;
        progBox.MarginEnd = 12;
        _progressBar = Gtk.ProgressBar.New();
        _progressBar.Visible = false;
        _statusLabel = Gtk.Label.New("等待选择版本");
        _statusLabel.Xalign = 0;
        _statusLabel.Wrap = true;
        _statusLabel.AddCssClass("caption");
        _statusLabel.AddCssClass("dim-label");
        progBox.Append(_progressBar);
        progBox.Append(_statusLabel);
        dlGroup.Add(progBox);

        page.Add(dlGroup);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.Vexpand = true;
        scroll.Hexpand = true;
        scroll.SetChild(page);
        toolbar.SetContent(scroll);
        _localToastOverlay = Adw.ToastOverlay.New();
        _localToastOverlay.Child = toolbar;
        _dialog.SetChild(_localToastOverlay);

        ReloadDownloaded();
        ReloadCatalog();
    }

    private void ShowLocalToast(string msg)
    {
        var t = Adw.Toast.New(msg);
        t.Timeout = 4;
        _localToastOverlay.AddToast(t);
    }

    public void Present(Gtk.Widget parent) => _dialog.Present(parent);

    private void ReloadDownloaded()
    {
        foreach (var r in _downloadedRows)
            _downloadedGroup.Remove(r);
        _downloadedRows.Clear();

        var loading = Adw.ActionRow.New();
        loading.Title = "正在读取本地安装器…";
        _downloadedGroup.Add(loading);
        _downloadedRows.Add(loading);

        _ = Task.Run(async () =>
        {
            List<DownloadedInstaller> items = [];
            Exception? err = null;
            try { items = await _ctl.ListDownloadsAsync(); }
            catch (Exception ex) { err = ex; }

            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                RenderDownloaded(items, err);
                return false;
            });
        });
    }

    private void RenderDownloaded(List<DownloadedInstaller> items, Exception? err)
    {
        foreach (var r in _downloadedRows)
            _downloadedGroup.Remove(r);
        _downloadedRows.Clear();

        if (err is not null)
        {
            var row = Adw.ActionRow.New();
            row.Title = "读取本地安装器失败";
            row.Subtitle = err.Message;
            _downloadedGroup.Add(row);
            _downloadedRows.Add(row);
            return;
        }

        if (items.Count == 0)
        {
            var row = Adw.ActionRow.New();
            row.Title = "尚未下载任何安装器";
            row.Subtitle = "可在下方选择一个 macOS 版本下载。";
            _downloadedGroup.Add(row);
            _downloadedRows.Add(row);
            return;
        }

        foreach (var item in items)
        {
            var row = Adw.ActionRow.New();
            row.Title = item.Name;
            row.Subtitle = string.IsNullOrEmpty(item.Description)
                ? item.SizeDisplay
                : $"{item.SizeDisplay} · {item.Description}";
            var delBtn = Gtk.Button.NewFromIconName("user-trash-symbolic");
            delBtn.Valign = Gtk.Align.Center;
            delBtn.TooltipText = "删除安装器";
            delBtn.AddCssClass("flat");
            delBtn.AddCssClass("destructive-action");
            delBtn.OnClicked += (_, _) => ConfirmDelete(item);
            row.AddSuffix(delBtn);
            _downloadedGroup.Add(row);
            _downloadedRows.Add(row);
        }
    }

    private void ConfirmDelete(DownloadedInstaller item)
    {
        var dlg = Adw.AlertDialog.New(
            $"删除 {item.Name}？",
            $"将永久删除此安装器文件（释放 {item.SizeDisplay} 空间），后续如需使用可重新下载。");
        dlg.AddResponse("cancel", "取消");
        dlg.AddResponse("delete", "删除");
        dlg.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        dlg.OnResponse += (_, args) =>
        {
            if (args.Response != "delete") return;
            Task.Run(async () =>
            {
                Exception? err = null;
                try { await _ctl.DeleteDownloadAsync(item.Name); }
                catch (Exception ex) { err = ex; }

                GLib.Functions.IdleAdd(0, () =>
                {
                    if (_closed) return false;
                    if (err is not null) ShowLocalToast($"删除失败: {err.Message}");
                    else
                    {
                        ShowLocalToast($"已删除 {item.Name}");
                        _onChanged?.Invoke();
                    }
                    ReloadDownloaded();
                    return false;
                });
            });
        };
        dlg.Present(_parentWindow);
    }

    private void ReloadCatalog()
    {
        if (_loadingCatalog) return;
        _loadingCatalog = true;
        _releaseRow.Sensitive = false;
        _releaseRow.Model = Gtk.StringList.New(["正在读取 Apple 软件目录…"]);
        if (_downloadCts is null)
            _downloadBtn.Sensitive = false;

        _ = Task.Run(async () =>
        {
            List<OfflineInstallerRelease> offline = [];
            List<OnlineInstallerRelease> online = [];
            Exception? err = null;
            try
            {
                var t1 = _util.ListOfflineReleasesAsync();
                var t2 = _util.ListOnlineReleasesAsync();
                await Task.WhenAll(t1, t2);
                offline = await t1;
                online = await t2;
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                _loadingCatalog = false;
                if (err is not null)
                {
                    _releaseRow.Model = Gtk.StringList.New([$"读取目录失败: {err.Message}"]);
                    _releaseRow.Sensitive = false;
                    return false;
                }
                _offlineReleases = offline;
                _onlineReleases = online;
                PopulateReleaseCombo();
                return false;
            });
        });
    }

    private void PopulateReleaseCombo()
    {
        bool isOffline = _kindRow.Selected == 0;
        if (isOffline)
        {
            if (_offlineReleases.Count == 0)
            {
                _releaseRow.Model = Gtk.StringList.New(["暂无可用离线版本"]);
                _releaseRow.Sensitive = false;
                if (_downloadCts is null) _downloadBtn.Sensitive = false;
                return;
            }
            _releaseRow.Model = Gtk.StringList.New(_offlineReleases.Select(r => r.DisplayLabel).ToArray());
            _releaseRow.Sensitive = _downloadCts is null;
            _releaseRow.Selected = 0;
        }
        else
        {
            if (_onlineReleases.Count == 0)
            {
                _releaseRow.Model = Gtk.StringList.New(["暂无可用在线版本"]);
                _releaseRow.Sensitive = false;
                if (_downloadCts is null) _downloadBtn.Sensitive = false;
                return;
            }
            _releaseRow.Model = Gtk.StringList.New(_onlineReleases.Select(r => r.DisplayLabel).ToArray());
            _releaseRow.Sensitive = _downloadCts is null;
            _releaseRow.Selected = 0;
        }
        if (_downloadCts is null)
        {
            _downloadBtn.Sensitive = true;
            _statusLabel.SetLabel("已就绪，点击「开始下载」获取镜像");
        }
    }

    private void OnToggleDownload()
    {
        if (_downloadCts is not null)
        {
            _downloadCts.Cancel();
            _statusLabel.SetLabel("正在取消下载…");
            return;
        }

        bool isOffline = _kindRow.Selected == 0;
        string target;
        string label;
        if (isOffline)
        {
            if (_releaseRow.Selected >= (uint)_offlineReleases.Count) return;
            var rel = _offlineReleases[(int)_releaseRow.Selected];
            target = rel.Version;
            label = rel.DisplayLabel;
        }
        else
        {
            if (_releaseRow.Selected >= (uint)_onlineReleases.Count) return;
            var rel = _onlineReleases[(int)_releaseRow.Selected];
            target = rel.Slug;
            label = rel.DisplayLabel;
        }

        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;
        _kindRow.Sensitive = false;
        _releaseRow.Sensitive = false;
        _downloadBtn.SetLabel("取消下载");
        _downloadBtn.RemoveCssClass("suggested-action");
        _downloadBtn.AddCssClass("destructive-action");
        _progressBar.Visible = true;
        _progressBar.Fraction = 0;
        _statusLabel.SetLabel($"正在准备下载 {label}…");

        var progress = new Progress<UtilProgressEvent>(evt =>
        {
            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                if (evt.BytesDone is long done && evt.BytesTotal is long total && total > 0)
                {
                    var frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    _progressBar.Fraction = frac;
                    _statusLabel.SetLabel($"{evt.Message} ({frac * 100:F1}% · {OfflineInstallerRelease.FormatSize(done)} / {OfflineInstallerRelease.FormatSize(total)})");
                }
                else
                {
                    _progressBar.Pulse();
                    if (!string.IsNullOrEmpty(evt.Message))
                        _statusLabel.SetLabel(evt.Message);
                }
                return false;
            });
        });

        _ = Task.Run(async () =>
        {
            string? path = null;
            Exception? err = null;
            bool cancelled = false;
            try
            {
                path = await _util.DownloadInstallerAsync(isOffline, target, AppPaths.InstallersDir, progress, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                _downloadCts?.Dispose();
                _downloadCts = null;
                _kindRow.Sensitive = true;
                _releaseRow.Sensitive = true;
                _downloadBtn.SetLabel("开始下载");
                _downloadBtn.RemoveCssClass("destructive-action");
                _downloadBtn.AddCssClass("suggested-action");

                if (cancelled)
                {
                    _progressBar.Visible = false;
                    _statusLabel.SetLabel("下载已取消（再次点击开始下载可断点续传）");
                    ShowLocalToast("安装器下载已取消");
                }
                else if (err is not null)
                {
                    _progressBar.Visible = false;
                    _statusLabel.SetLabel($"下载失败: {err.Message}");
                    ShowLocalToast($"下载失败: {err.Message}");
                }
                else
                {
                    _progressBar.Fraction = 1.0;
                    _statusLabel.SetLabel($"下载完成：{Path.GetFileName(path ?? target)}");
                    ShowLocalToast($"已下载安装器：{Path.GetFileName(path ?? target)}");
                    ReloadDownloaded();
                    _onChanged?.Invoke();
                }
                return false;
            });
        });
    }
}
