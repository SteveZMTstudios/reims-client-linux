using ReimsConsole.Core.Bootstrap;
using ReimsConsole.Core.Bridge;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class MainWindow
{
    public Adw.ApplicationWindow Window { get; }

    private readonly AppConfig _config;
    private readonly ReimsCtlClient _ctl;
    private readonly ReimsUtilClient _util;
    private readonly HostBridgeServer _bridge;
    private readonly Adw.ToastOverlay _toastOverlay;
    private readonly Gtk.ListBox _listBox;
    private readonly VmDetailView _detailView;
    private readonly Dictionary<Gtk.ListBoxRow, string> _rowNames = new();
    private List<string> _knownVmNames = [];

    private string _selectedName;
    private bool _pollInflight;
    private bool _closed;

    public MainWindow(
        Adw.Application app,
        AppConfig config,
        ReimsCtlClient ctl,
        HostBridgeServer bridge)
    {
        _config = config;
        _ctl = ctl;
        _util = new ReimsUtilClient(AppPaths.DetectReimsUtil(_ctl.Binary));
        _bridge = bridge;
        _selectedName = config.ActiveVm;

        StartupTrace.Log("MainWindow Window.New");
        Window = Adw.ApplicationWindow.New(app);
        Window.OnMap += (_, _) => StartupTrace.Log("window mapped");
        Window.OnRealize += (_, _) => StartupTrace.Log("window realized");
        Window.Title = "Reims macOS 虚拟机控制台";
        Window.DefaultWidth = 980;
        Window.DefaultHeight = 680;
        Window.OnCloseRequest += (_, _) =>
        {
            _closed = true;
            return false;
        };

        InstallVmActions();

        _toastOverlay = Adw.ToastOverlay.New();
        var split = Adw.NavigationSplitView.New();
        split.MinSidebarWidth = 240;
        split.MaxSidebarWidth = 320;

        // Sidebar
        var sidebarToolbar = Adw.ToolbarView.New();
        var sidebarHeader = Adw.HeaderBar.New();
        var refreshBtn = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        refreshBtn.TooltipText = "刷新列表";
        refreshBtn.OnClicked += (_, _) => RefreshVms(silent: false);
        sidebarHeader.PackStart(refreshBtn);

        var newVmBtn = Gtk.Button.NewFromIconName("list-add-symbolic");
        newVmBtn.TooltipText = "新建虚拟机";
        newVmBtn.OnClicked += (_, _) => OpenCreateVmWizard();
        sidebarHeader.PackStart(newVmBtn);

        var appMenu = Gio.Menu.New();
        appMenu.Append("环境体检", "app.doctor");
        appMenu.Append("安装器管理", "app.installers");
        appMenu.Append("控制台设置", "app.settings");
        var menuBtn = Gtk.MenuButton.New();
        menuBtn.IconName = "open-menu-symbolic";
        menuBtn.MenuModel = appMenu;
        menuBtn.TooltipText = "工具与设置";
        sidebarHeader.PackEnd(menuBtn);
        sidebarToolbar.AddTopBar(sidebarHeader);

        _listBox = Gtk.ListBox.New();
        _listBox.SelectionMode = Gtk.SelectionMode.Single;
        _listBox.AddCssClass("navigation-sidebar");
        _listBox.OnRowSelected += OnRowSelected;

        var sidebarScroll = Gtk.ScrolledWindow.New();
        sidebarScroll.Vexpand = true;
        sidebarScroll.SetChild(_listBox);
        sidebarToolbar.SetContent(sidebarScroll);

        var bridgeLabel = Gtk.Label.New($"Bridge: 127.0.0.1:{_bridge.Port}");
        bridgeLabel.MarginTop = 6;
        bridgeLabel.MarginBottom = 8;
        bridgeLabel.MarginStart = 12;
        bridgeLabel.MarginEnd = 12;
        bridgeLabel.AddCssClass("dim-label");
        bridgeLabel.AddCssClass("caption");
        sidebarToolbar.AddBottomBar(bridgeLabel);

        var sidebarPage = Adw.NavigationPage.New(sidebarToolbar, "虚拟机");

        StartupTrace.Log("MainWindow detail ctor start");
        _detailView = new VmDetailView(
            Window,
            _config,
            _ctl,
            _bridge,
            ShowToast,
            () => RefreshVms(silent: false));
        StartupTrace.Log("MainWindow detail ctor done");
        var contentPage = Adw.NavigationPage.New(_detailView.Widget, "详情");

        split.Sidebar = sidebarPage;
        split.Content = contentPage;
        _toastOverlay.Child = split;
        Window.SetContent(_toastOverlay);

        StartupTrace.Log("MainWindow refresh start");
        RefreshVms(silent: false);
        StartupTrace.Log("MainWindow refresh launched");
        if (!ReimsVgpuInstaller.IsInstalled(_ctl.Binary, AppPaths.DetectReimsUtil(_ctl.Binary)))
            ShowToast("未检测到可用的 reims-ctl / reims-util；打开菜单「环境体检」可一键安装");
        GLib.Functions.TimeoutAdd(0, 2500, () =>
        {
            if (_closed) return false;
            RefreshVms(silent: true);
            return true;
        });
    }

    public void Present() => Window.Present();

    public void ShowToast(string msg)
    {
        var t = Adw.Toast.New(msg);
        t.Timeout = 4;
        _toastOverlay.AddToast(t);
    }

    private void InstallVmActions()
    {
        var group = Gio.SimpleActionGroup.New();
        void Add(string name, Action handler)
        {
            var act = Gio.SimpleAction.New(name, null);
            act.OnActivate += (_, _) => handler();
            group.AddAction(act);
        }

        Add("recovery", () => _detailView.StartRecovery(windowed: false));
        Add("recovery_windowed", () => _detailView.StartRecovery(windowed: true));
        Add("force_stop", () => _detailView.ForceStop());
        Add("open_share", () => _detailView.OpenSharedDir());
        Add("logs", () => _detailView.OpenLogs());
        Add("delete_vm", () => _detailView.PromptDeleteVm());
        Window.InsertActionGroup("vm", group);

        var appGroup = Gio.SimpleActionGroup.New();
        void AddApp(string name, Action handler)
        {
            var act = Gio.SimpleAction.New(name, null);
            act.OnActivate += (_, _) => handler();
            appGroup.AddAction(act);
        }
        AddApp("doctor", OpenDoctor);
        AddApp("installers", OpenInstallerManager);
        AddApp("settings", OpenSettings);
        Window.InsertActionGroup("app", appGroup);
    }

    private void OpenDoctor()
    {
        var dlg = new DoctorDialog(Window, _ctl, _bridge, ShowToast);
        dlg.Present(Window);
    }

    private void OpenInstallerManager()
    {
        var dlg = new InstallerManagerDialog(Window, _ctl, _util, ShowToast);
        dlg.Present(Window);
    }

    private void OpenCreateVmWizard()
    {
        var dlg = new CreateVmWizard(Window, _config, _ctl, _util, _knownVmNames, ShowToast, vmName =>
        {
            _selectedName = vmName;
            RefreshVms(silent: false);
        });
        dlg.Present(Window);
    }

    private void OpenSettings()
    {
        var dlg = new SettingsDialog(_config, _bridge.Port, () =>
        {
            _ctl.Binary = _config.ResolvedReimsCtl();
            _util.Binary = AppPaths.DetectReimsUtil(_ctl.Binary) ?? _util.Binary;
            RefreshVms(silent: false);
        });
        dlg.Present(Window);
    }

    public void RefreshVms(bool silent)
    {
        if (_pollInflight) return;
        _pollInflight = true;

        _ = Task.Run(async () =>
        {
            List<VmSummary> vms = [];
            string sel = string.Empty;
            VmDetail? detail = null;
            Exception? err = null;
            bool failed = false;
            try
            {
                StartupTrace.Log("RefreshVms ListVms start");
                vms = await _ctl.ListVmsAsync();
                StartupTrace.Log($"RefreshVms ListVms done ({vms.Count})");
                foreach (var vm in vms)
                    _config.EnsureVm(vm.Name);
                sel = _selectedName;
                if (string.IsNullOrEmpty(sel) || !vms.Any(v => v.Name == sel))
                    sel = vms.Count > 0 ? vms[0].Name : string.Empty;
                if (!string.IsNullOrEmpty(sel))
                    StartupTrace.Log("RefreshVms ShowVm start");
                    detail = await _ctl.ShowVmAsync(sel);
                    StartupTrace.Log("RefreshVms ShowVm done");
            }
            catch (Exception ex)
            {
                failed = true;
                if (!silent) err = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                if (!_closed)
                    ApplyRefresh(vms, sel, detail, err, failed);
                else
                    _pollInflight = false;
                return false;
            });
        });
    }

    private void ApplyRefresh(List<VmSummary> vms, string sel, VmDetail? detail, Exception? err, bool failed)
    {
        _pollInflight = false;
        if (err is not null)
        {
            ShowToast($"刷新虚拟机失败: {err.Message}");
            return;
        }
        if (failed)
            return;

        if (!string.IsNullOrEmpty(sel))
        {
            _selectedName = sel;
            if (_config.ActiveVm != sel)
            {
                _config.ActiveVm = sel;
                _config.Save();
            }
        }

        _knownVmNames = vms.Select(v => v.Name).ToList();
        _rowNames.Clear();
        while (_listBox.GetRowAtIndex(0) is Gtk.ListBoxRow r)
            _listBox.Remove(r);

        Gtk.ListBoxRow? selectedRow = null;
        foreach (var vm in vms)
        {
            var row = Gtk.ListBoxRow.New();
            _rowNames[row] = vm.Name;

            var box = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
            box.MarginTop = 8;
            box.MarginBottom = 8;
            box.MarginStart = 10;
            box.MarginEnd = 10;

            var titleBox = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
            titleBox.Hexpand = true;
            var nameLbl = Gtk.Label.New(vm.Name);
            nameLbl.Xalign = 0;
            nameLbl.AddCssClass("heading");
            var subLbl = Gtk.Label.New($"{vm.Cpus} vCPU · {vm.Memory}");
            subLbl.Xalign = 0;
            subLbl.AddCssClass("caption");
            subLbl.AddCssClass("dim-label");
            titleBox.Append(nameLbl);
            titleBox.Append(subLbl);
            box.Append(titleBox);

            var badge = Gtk.Label.New(vm.IsRunning ? "运行中" : "已停止");
            badge.Valign = Gtk.Align.Center;
            badge.AddCssClass("caption");
            badge.AddCssClass(vm.IsRunning ? "accent" : "dim-label");
            box.Append(badge);

            row.SetChild(box);
            _listBox.Append(row);
            if (vm.Name == _selectedName)
                selectedRow = row;
        }

        if (selectedRow is not null)
            _listBox.SelectRow(selectedRow);

        if (detail is not null)
        {
            var vmCfg = _config.EnsureVm(detail.Name);
            _detailView.ShowVm(detail, vmCfg);
        }
        else if (vms.Count == 0)
        {
            _selectedName = string.Empty;
            _detailView.ShowEmpty(OpenDoctor, OpenCreateVmWizard);
        }
    }

    private void OnRowSelected(Gtk.ListBox sender, Gtk.ListBox.RowSelectedSignalArgs args)
    {
        if (args.Row is null || !_rowNames.TryGetValue(args.Row, out var name))
            return;
        if (string.IsNullOrEmpty(name) || name == _selectedName)
            return;
        _selectedName = name;
        _config.ActiveVm = name;
        _config.Save();

        _ = Task.Run(async () =>
        {
            try
            {
                var detail = await _ctl.ShowVmAsync(name);
                GLib.Functions.IdleAdd(0, () =>
                {
                    if (!_closed && name == _selectedName)
                        _detailView.ShowVm(detail, _config.EnsureVm(detail.Name));
                    return false;
                });
            }
            catch (Exception ex)
            {
                GLib.Functions.IdleAdd(0, () =>
                {
                    if (!_closed) ShowToast(ex.Message);
                    return false;
                });
            }
        });
    }
}
