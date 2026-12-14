using System.Diagnostics;
using ReimsConsole.Core.Bridge;
using ReimsConsole.Core.Config;
using ReimsConsole.Core.Guest;
using ReimsConsole.Core.Host;
using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class VmDetailView
{
    public Adw.ToolbarView Widget { get; }

    private readonly Gtk.Window _window;
    private readonly AppConfig _config;
    private readonly ReimsCtlClient _ctl;
    private readonly HostBridgeServer _bridge;
    private readonly Action<string> _toast;
    private readonly Action _refreshList;

    private enum PowerPhase { Idle, Starting, Stopping }
    private const string LatestAgentVersion = "0.2.3";

    private readonly Adw.WindowTitle _titleWidget;
    private readonly Gtk.Button _powerBtn;
    private readonly Gtk.Image _powerIcon;
    private readonly Gtk.Spinner _powerSpinner;
    private readonly Gtk.Label _powerLabel;
    private readonly Gtk.Button _forcePowerOffBtn;
    private readonly Adw.Banner _recoveryBanner;
    private readonly Adw.Banner _installerBanner;
    private readonly Adw.Banner _agentUpgradeBanner;
    private readonly Gtk.Stack _stack;
    private Action? _emptyDoctorAction;
    private Action? _emptyCreateAction;
    private readonly Gtk.Box _emptyActionsBox;

    private readonly Adw.PreferencesGroup _installGuideGroup;
    private readonly Adw.ActionRow _guideStep2Row;
    private readonly Gtk.Button _guideCopyCmdBtn;
    private readonly Gtk.Button _guideTypeCmdBtn;
    private readonly Gtk.Button _guideFinishBtn;
    private readonly Gtk.Button _hideGuideBtn;
    private readonly Adw.ActionRow _step1Row;
    private readonly Adw.ActionRow _eacsRow;
    private readonly Gtk.Button _eacsBtn;
    private bool _eacsRunning;

    private readonly Adw.ActionRow _gtStatusRow;
    private readonly Gtk.Label _gtBadge;
    private readonly Adw.ActionRow _toolsIsoRow;
    private readonly Gtk.Button _toolsIsoBtn;
    private readonly Adw.ActionRow _legacyRow;

    private readonly Adw.SwitchRow _clipMaster;
    private readonly Adw.PreferencesGroup _foldersGroup;
    private readonly List<Gtk.Widget> _folderRows = [];
    private string _renderedFoldersKey = string.Empty;

    private readonly Adw.PreferencesGroup _drivesGroup;
    private readonly List<Gtk.Widget> _driveRows = [];
    private string _renderedDrivesKey = string.Empty;

    private readonly Adw.PreferencesGroup _usbGroup;
    private readonly List<Gtk.Widget> _usbRows = [];
    private string _usbLoadedVm = string.Empty;
    private bool _usbReloadInflight;

    private PowerPhase _powerPhase = PowerPhase.Idle;
    private string _powerPhaseVm = string.Empty;
    private int _stopTimerGen;

    private readonly Adw.ActionRow _infoRow;
    private readonly Adw.EntryRow _cpusRow;
    private readonly Adw.EntryRow _memRow;
    private readonly Adw.EntryRow _resRow;
    private readonly Adw.SwitchRow _borderlessRow;
    private readonly Adw.ComboRow _netModeRow;
    private readonly Adw.ComboRow _bridgeIfaceRow;
    private IReadOnlyList<string> _detectedBridges = [];
    private readonly Adw.EntryRow _sshPortRow;

    private VmDetail? _detail;
    private VmBridgeConfig? _vmCfg;
    private bool _updatingUi;
    private bool _networkDirty;

    public VmDetailView(
        Gtk.Window window,
        AppConfig config,
        ReimsCtlClient ctl,
        HostBridgeServer bridge,
        Action<string> toast,
        Action refreshList)
    {
        _window = window;
        _config = config;
        _ctl = ctl;
        _bridge = bridge;
        _toast = toast;
        _refreshList = refreshList;

        Widget = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        _titleWidget = Adw.WindowTitle.New("未选择虚拟机", string.Empty);
        header.SetTitleWidget(_titleWidget);

        _powerBtn = Gtk.Button.New();
        var powerBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        _powerIcon = Gtk.Image.NewFromIconName("system-shutdown-symbolic");
        _powerSpinner = Gtk.Spinner.New();
        _powerSpinner.Visible = false;
        _powerLabel = Gtk.Label.New("启动");
        powerBox.Append(_powerIcon);
        powerBox.Append(_powerSpinner);
        powerBox.Append(_powerLabel);
        _powerBtn.SetChild(powerBox);
        _powerBtn.AddCssClass("suggested-action");
        _powerBtn.OnClicked += (_, _) => OnPowerClicked();
        header.PackStart(_powerBtn);

        _forcePowerOffBtn = Gtk.Button.NewWithLabel("断电...");
        _forcePowerOffBtn.AddCssClass("destructive-action");
        _forcePowerOffBtn.Visible = false;
        _forcePowerOffBtn.OnClicked += (_, _) => PromptForcePowerOff();
        header.PackStart(_forcePowerOffBtn);

        var menu = Gio.Menu.New();
        menu.Append("以恢复模式启动", "vm.recovery");
        menu.Append("窗口化恢复模式启动", "vm.recovery_windowed");
        menu.Append("强制断电", "vm.force_stop");
        menu.Append("打开共享文件夹", "vm.open_share");
        menu.Append("查看运行日志", "vm.logs");
        menu.Append("删除虚拟机…", "vm.delete_vm");

        var moreBtn = Gtk.MenuButton.New();
        moreBtn.IconName = "view-more-symbolic";
        moreBtn.MenuModel = menu;
        moreBtn.TooltipText = "更多虚拟机操作";
        header.PackEnd(moreBtn);
        Widget.AddTopBar(header);

        _stack = Gtk.Stack.New();
        var empty = Adw.StatusPage.New();
        empty.IconName = "computer-symbolic";
        empty.Title = "尚未创建虚拟机";
        empty.Description = "建议先执行宿主机环境体检，再通过向导一键创建第一台 macOS 虚拟机。";
        _emptyActionsBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        _emptyActionsBox.Halign = Gtk.Align.Center;
        var emptyDoctorBtn = Gtk.Button.NewWithLabel("环境体检");
        emptyDoctorBtn.OnClicked += (_, _) => _emptyDoctorAction?.Invoke();
        var emptyCreateBtn = Gtk.Button.NewWithLabel("新建虚拟机");
        emptyCreateBtn.AddCssClass("suggested-action");
        emptyCreateBtn.OnClicked += (_, _) => _emptyCreateAction?.Invoke();
        _emptyActionsBox.Append(emptyDoctorBtn);
        _emptyActionsBox.Append(emptyCreateBtn);
        _emptyActionsBox.Visible = false;
        empty.Child = _emptyActionsBox;
        _stack.AddNamed(empty, "empty");

        var page = Adw.PreferencesPage.New();

        // 0. Guided Installation group
        _installGuideGroup = Adw.PreferencesGroup.New();
        _installGuideGroup.Title = "macOS 安装向导指引";
        _installGuideGroup.Description = "按照以下步骤完成安装；Guest Tools 上线后此引导卡片将自动收起。";
        _installGuideGroup.Visible = false;

        _step1Row = Adw.ActionRow.New();
        _step1Row.Title = "1. 使用磁盘工具抹掉系统盘";
        _step1Row.Subtitle = "进入 macOS 恢复界面后打开「磁盘工具」，选中虚拟磁盘并抹掉为 APFS 格式。";
        _installGuideGroup.Add(_step1Row);

        _guideStep2Row = Adw.ActionRow.New();
        _guideCopyCmdBtn = Gtk.Button.NewWithLabel("复制命令");
        _guideCopyCmdBtn.Valign = Gtk.Align.Center;
        _guideCopyCmdBtn.OnClicked += (_, _) => CopyOfflineInstallCommand();
        _guideTypeCmdBtn = Gtk.Button.NewWithLabel("一键键入命令");
        _guideTypeCmdBtn.Valign = Gtk.Align.Center;
        _guideTypeCmdBtn.AddCssClass("suggested-action");
        _guideTypeCmdBtn.OnClicked += (_, _) => TypeOfflineInstallCommand();
        _guideStep2Row.AddSuffix(_guideCopyCmdBtn);
        _guideStep2Row.AddSuffix(_guideTypeCmdBtn);
        _installGuideGroup.Add(_guideStep2Row);

        _eacsRow = Adw.ActionRow.New();
        _eacsRow.Title = "完成 arm64 安装（finish-eacs）";
        _eacsRow.Subtitle = "首次启动让 macOS 完成 Data 卷初始化后，点击右侧按钮完成收尾；如提示还需一次启动，请再次启动后重试。";
        _eacsRow.Visible = false;
        _eacsBtn = Gtk.Button.NewWithLabel("完成 arm64 安装");
        _eacsBtn.Valign = Gtk.Align.Center;
        _eacsBtn.AddCssClass("suggested-action");
        _eacsBtn.OnClicked += (_, _) => FinishEacs();
        _eacsRow.AddSuffix(_eacsBtn);
        _installGuideGroup.Add(_eacsRow);

        var step3Row = Adw.ActionRow.New();
        step3Row.Title = "3. 完成安装并配置互通";
        step3Row.Subtitle = "安装完成并进入 macOS 桌面后，点击右侧按钮弹出安装盘、恢复联网并挂载 REIMSTOOLS。";
        _hideGuideBtn = Gtk.Button.NewWithLabel("隐藏引导");
        _hideGuideBtn.Valign = Gtk.Align.Center;
        _hideGuideBtn.AddCssClass("flat");
        _hideGuideBtn.OnClicked += (_, _) => HideInstallGuide();
        _guideFinishBtn = Gtk.Button.NewWithLabel("完成安装并配置互通");
        _guideFinishBtn.Valign = Gtk.Align.Center;
        _guideFinishBtn.AddCssClass("suggested-action");
        _guideFinishBtn.OnClicked += (_, _) => OnFinishInstallation();
        step3Row.AddSuffix(_hideGuideBtn);
        step3Row.AddSuffix(_guideFinishBtn);
        _installGuideGroup.Add(step3Row);
        page.Add(_installGuideGroup);

        // 1. Guest Tools group
        var gtGroup = Adw.PreferencesGroup.New();
        gtGroup.Title = "宿客互通（Guest Tools）";
        gtGroup.Description = "剪贴板、共享目录与控制通道全部通过控制台内置桥接完成，保持 reims-vgpu 原版。";

        _gtStatusRow = Adw.ActionRow.New();
        _gtStatusRow.Title = "Guest Tools 连接状态";
        _gtStatusRow.Subtitle = "未连接";
        _gtBadge = Gtk.Label.New("离线");
        _gtBadge.Valign = Gtk.Align.Center;
        _gtBadge.AddCssClass("dim-label");
        _gtStatusRow.AddSuffix(_gtBadge);
        gtGroup.Add(_gtStatusRow);

        _toolsIsoRow = Adw.ActionRow.New();
        _toolsIsoRow.Title = "Guest Tools 安装盘 (REIMSTOOLS)";
        _toolsIsoRow.Subtitle = "未挂载";
        var helpBtn = Gtk.Button.NewFromIconName("help-about-symbolic");
        helpBtn.Valign = Gtk.Align.Center;
        helpBtn.TooltipText = "查看安装步骤";
        helpBtn.OnClicked += (_, _) => ShowInstallGuide();
        _toolsIsoBtn = Gtk.Button.NewWithLabel("挂载安装盘");
        _toolsIsoBtn.Valign = Gtk.Align.Center;
        _toolsIsoBtn.OnClicked += (_, _) => OnToggleToolsImage();
        _toolsIsoRow.AddSuffix(helpBtn);
        _toolsIsoRow.AddSuffix(_toolsIsoBtn);
        gtGroup.Add(_toolsIsoRow);

        _legacyRow = Adw.ActionRow.New();
        _legacyRow.Title = "检测到旧版 qemu-vdagent 启动参数";
        _legacyRow.Subtitle = "建议清理以避免与 Guest Tools 剪贴板冲突（下次启动生效）。";
        var legacyBtn = Gtk.Button.NewWithLabel("清理旧参数");
        legacyBtn.Valign = Gtk.Align.Center;
        legacyBtn.AddCssClass("destructive-action");
        legacyBtn.OnClicked += (_, _) => OnCleanLegacyVdagent();
        _legacyRow.AddSuffix(legacyBtn);
        _legacyRow.Visible = false;
        gtGroup.Add(_legacyRow);
        page.Add(gtGroup);

        // 2. Clipboard group
        var interopGroup = Adw.PreferencesGroup.New();
        interopGroup.Title = "剪贴板";

        _clipMaster = Adw.SwitchRow.New();
        _clipMaster.Title = "双向剪贴板同步";
        _clipMaster.Subtitle = "文本、图片（PNG/TIFF 自动转换）与文件复制粘贴（X11/XWayland XFixes）";
        _clipMaster.OnNotify += (_, args) => { if (args.Pspec.GetName() == "active") OnInteropToggled(); };
        interopGroup.Add(_clipMaster);
        page.Add(interopGroup);

        // 2b. Custom Shared Folders group
        _foldersGroup = Adw.PreferencesGroup.New();
        _foldersGroup.Title = "自定义共享文件夹";
        _foldersGroup.Description = "内嵌 WebDAV 服务，自动挂载到 macOS 的 ~/ReimsSharedFolders/{id}（桌面软链 ReimsSharedFolders）。";
        var addFolderBtn = Gtk.Button.NewWithLabel("添加文件夹…");
        addFolderBtn.Valign = Gtk.Align.Center;
        addFolderBtn.AddCssClass("flat");
        addFolderBtn.OnClicked += (_, _) => PickSharedDir();
        _foldersGroup.HeaderSuffix = addFolderBtn;
        page.Add(_foldersGroup);

        // 2c. Host Disk Mounts group (read-only)
        _drivesGroup = Adw.PreferencesGroup.New();
        _drivesGroup.Title = "本机磁盘挂载（只读）";
        _drivesGroup.Description = "勾选的宿主机分区会以只读 WebDAV 挂载到 macOS 的 ~/ReimsHostDrives/{id}。";
        var rescanDrivesBtn = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        rescanDrivesBtn.Valign = Gtk.Align.Center;
        rescanDrivesBtn.TooltipText = "重新扫描本机磁盘";
        rescanDrivesBtn.AddCssClass("flat");
        rescanDrivesBtn.OnClicked += (_, _) =>
        {
            _renderedDrivesKey = string.Empty;
            if (_vmCfg is not null) RebuildDriveRows(_vmCfg);
        };
        _drivesGroup.HeaderSuffix = rescanDrivesBtn;
        page.Add(_drivesGroup);

        // 2d. USB Hardware Passthrough group
        _usbGroup = Adw.PreferencesGroup.New();
        _usbGroup.Title = "USB 硬件透传（智能卡 / 摄像头 / 外设）";
        _usbGroup.Description = "勾选后将宿主机 USB 设备直通给 macOS（运行中即刻热插拔，并保存到下次启动配置）。";
        var rescanUsbBtn = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        rescanUsbBtn.Valign = Gtk.Align.Center;
        rescanUsbBtn.TooltipText = "重新扫描 USB 设备";
        rescanUsbBtn.AddCssClass("flat");
        rescanUsbBtn.OnClicked += (_, _) =>
        {
            if (_detail is not null)
                ReloadUsbDevices(_detail.Name);
        };
        _usbGroup.HeaderSuffix = rescanUsbBtn;
        page.Add(_usbGroup);

        // 3. Guest Quick Actions group
        var cmdGroup = Adw.PreferencesGroup.New();
        cmdGroup.Title = "客体快捷控制";

        var sshRow = Adw.ActionRow.New();
        sshRow.Title = "macOS 远程登录 (SSH)";
        sshRow.Subtitle = "需在 macOS「系统设置 → 通用 → 共享 → 远程登录」中开启，点击复制宿主机连接命令";
        var copySshBtn = Gtk.Button.NewWithLabel("复制 SSH 命令");
        copySshBtn.Valign = Gtk.Align.Center;
        copySshBtn.OnClicked += (_, _) => OnCopySshCommand();
        sshRow.AddSuffix(copySshBtn);
        cmdGroup.Add(sshRow);

        var keyRow = Adw.ActionRow.New();
        keyRow.Title = "QMP 键击输入（纯 ASCII）";
        keyRow.Subtitle = "恢复模式或登录界面无法使用网络时直接敲入密码/命令";
        var keyBtn = Gtk.Button.NewWithLabel("输入文本…");
        keyBtn.Valign = Gtk.Align.Center;
        keyBtn.OnClicked += (_, _) => OnQmpTypeDialog();
        keyRow.AddSuffix(keyBtn);
        cmdGroup.Add(keyRow);
        page.Add(cmdGroup);

        // 4. Hardware & reims-ctl group
        var hwGroup = Adw.PreferencesGroup.New();
        hwGroup.Title = "硬件与启动配置（reims-ctl）";
        hwGroup.Description = "修改后将在虚拟机下次启动时生效。";

        _infoRow = Adw.ActionRow.New();
        _infoRow.Title = "路径与显卡";
        hwGroup.Add(_infoRow);

        _cpusRow = Adw.EntryRow.New();
        _cpusRow.Title = "CPU 核数";
        hwGroup.Add(_cpusRow);

        _memRow = Adw.EntryRow.New();
        _memRow.Title = "内存大小（例如 6G 或 8192M）";
        hwGroup.Add(_memRow);

        _resRow = Adw.EntryRow.New();
        _resRow.Title = "显示分辨率（例如 1280x800 或 1920x1080）";
        hwGroup.Add(_resRow);

        _borderlessRow = Adw.SwitchRow.New();
        _borderlessRow.Title = "无边框全屏";
        hwGroup.Add(_borderlessRow);

        _netModeRow = Adw.ComboRow.New();
        _netModeRow.Title = "网络模式";
        _netModeRow.Subtitle = "修改后下次启动生效";
        _netModeRow.Model = Gtk.StringList.New([
            "NAT（默认：联网 + 独立管理网卡互通）",
            "仅主机网络（断外网，保留管理网卡互通/SSH）",
            "桥接网络（从已有网卡选择 + 独立管理网卡互通）",
        ]);

        _detectedBridges = ReimsCtlClient.DetectHostBridges();
        _bridgeIfaceRow = Adw.ComboRow.New();
        _bridgeIfaceRow.Title = "桥接网卡";
        if (_detectedBridges.Count > 0)
        {
            _bridgeIfaceRow.Model = Gtk.StringList.New(_detectedBridges.ToArray());
            _bridgeIfaceRow.Subtitle = "直接选取本机已存在的网桥接口";
            _bridgeIfaceRow.Sensitive = true;
        }
        else
        {
            _bridgeIfaceRow.Model = Gtk.StringList.New(["未检测到可用网桥"]);
            _bridgeIfaceRow.Subtitle = "当前系统没有可直接桥接的网桥接口";
            _bridgeIfaceRow.Sensitive = false;
        }
        _bridgeIfaceRow.Visible = false;

        _netModeRow.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected")
            {
                _bridgeIfaceRow.Visible = _netModeRow.Selected == (uint)VmNetworkMode.Bridged;
                if (!_updatingUi)
                    _networkDirty = true;
            }
        };
        _bridgeIfaceRow.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected" && !_updatingUi)
                _networkDirty = true;
        };
        hwGroup.Add(_netModeRow);
        hwGroup.Add(_bridgeIfaceRow);

        _sshPortRow = Adw.EntryRow.New();
        _sshPortRow.Title = "SSH 宿主机转发端口（0 为关闭，NAT/仅主机有效）";
        hwGroup.Add(_sshPortRow);

        var saveHwRow = Adw.ActionRow.New();
        saveHwRow.Title = "应用硬件配置";
        var saveHwBtn = Gtk.Button.NewWithLabel("保存配置");
        saveHwBtn.Valign = Gtk.Align.Center;
        saveHwBtn.AddCssClass("suggested-action");
        saveHwBtn.OnClicked += (_, _) => OnSaveHardware();
        saveHwRow.AddSuffix(saveHwBtn);
        hwGroup.Add(saveHwRow);
        page.Add(hwGroup);

        // 5. Danger Zone group
        var dangerGroup = Adw.PreferencesGroup.New();
        dangerGroup.Title = "危险操作";
        var delRow = Adw.ActionRow.New();
        delRow.Title = "删除虚拟机";
        delRow.Subtitle = "从 reims-ctl 移除此虚拟机（可在确认对话框选择是否保留磁盘文件）。";
        var delBtn = Gtk.Button.NewWithLabel("删除…");
        delBtn.Valign = Gtk.Align.Center;
        delBtn.AddCssClass("destructive-action");
        delBtn.OnClicked += (_, _) => PromptDeleteVm();
        delRow.AddSuffix(delBtn);
        dangerGroup.Add(delRow);
        page.Add(dangerGroup);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.Vexpand = true;
        scroll.Hexpand = true;
        scroll.SetChild(page);
        _stack.AddNamed(scroll, "detail");

        _recoveryBanner = Adw.Banner.New("已启用 OpenCore 启动菜单（恢复模式），下次普通「启动」将自动恢复直进 macOS");
        _recoveryBanner.ButtonLabel = "退出恢复模式";
        _recoveryBanner.Revealed = false;
        _recoveryBanner.OnButtonClicked += (_, _) => OnExitRecoveryMode();

        _installerBanner = Adw.Banner.New("如需重装 macOS，可挂载离线安装盘（普通恢复模式无需挂载）");
        _installerBanner.ButtonLabel = "挂载离线安装盘";
        _installerBanner.Revealed = false;
        _installerBanner.OnButtonClicked += (_, _) => OnToggleInstaller();

        _agentUpgradeBanner = Adw.Banner.New("检测到虚拟机内 Guest Tools 为旧版本，建议更新并重装以修复共享文件夹显示");
        _agentUpgradeBanner.ButtonLabel = "更新并挂载 REIMSTOOLS";
        _agentUpgradeBanner.Revealed = false;
        _agentUpgradeBanner.OnButtonClicked += (_, _) => OnUpgradeToolsImage();

        var contentBox = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        contentBox.Append(_recoveryBanner);
        contentBox.Append(_installerBanner);
        contentBox.Append(_agentUpgradeBanner);
        contentBox.Append(_stack);
        Widget.SetContent(contentBox);
        _stack.SetVisibleChildName("empty");
    }

    public void ShowEmpty(Action? onDoctor = null, Action? onCreate = null)
    {
        _detail = null;
        _vmCfg = null;
        _titleWidget.Title = "未选择虚拟机";
        _titleWidget.Subtitle = string.Empty;
        _powerPhase = PowerPhase.Idle;
        UpdatePowerButtons(running: false);
        _recoveryBanner.Revealed = false;
        _installerBanner.Revealed = false;
        _agentUpgradeBanner.Revealed = false;
        _emptyDoctorAction = onDoctor;
        _emptyCreateAction = onCreate;
        _emptyActionsBox.Visible = onDoctor is not null || onCreate is not null;
        _stack.SetVisibleChildName("empty");
    }

    public void ShowVm(VmDetail detail, VmBridgeConfig vmCfg)
    {
        bool isNewSelection = _detail is null || _detail.Name != detail.Name;
        _detail = detail;
        _vmCfg = vmCfg;
        _stack.SetVisibleChildName("detail");

        _updatingUi = true;
        try
        {
            bool running = detail.IsRunning;
            _titleWidget.Title = detail.Name;
            _titleWidget.Subtitle = $"{(running ? "运行中" : "已停止")} · {detail.Cpus} vCPU · {detail.Memory} · {FormatNetMode(detail.NetworkMode)} · {detail.Directory}";
            UpdatePowerButtons(running);
            bool inRecoveryMode = detail.BootPickerEnabled || vmCfg.RecoveryBootPending;
            _recoveryBanner.Revealed = inRecoveryMode;
            _installerBanner.Revealed = detail.HasInstaller || inRecoveryMode;
            if (detail.HasInstaller)
            {
                _installerBanner.Title = $"已挂载离线安装盘：{Path.GetFileName(detail.Installer)}";
                _installerBanner.ButtonLabel = "弹出安装盘";
            }
            else
            {
                _installerBanner.Title = "如需重装 macOS，可挂载离线安装盘（普通恢复模式无需挂载，避免重复与卡慢）";
                _installerBanner.ButtonLabel = "挂载离线安装盘";
            }

            var gst = _bridge.GetGuestStatus(detail.Name);
            if (gst.Connected && !string.IsNullOrEmpty(vmCfg.InstallGuideMode))
            {
                vmCfg.InstallGuideMode = string.Empty;
                _config.Save();
                _toast($"虚拟机 {detail.Name} 安装与 Guest Tools 配置已全部完成");
            }
            _agentUpgradeBanner.Revealed = gst.Connected &&
                !string.Equals(gst.AgentVersion, LatestAgentVersion, StringComparison.Ordinal);
            if (_agentUpgradeBanner.Revealed)
            {
                _agentUpgradeBanner.Title =
                    $"虚拟机内 Guest Tools 为旧版 (v{(string.IsNullOrEmpty(gst.AgentVersion) ? "?" : gst.AgentVersion)})，建议升级至 v{LatestAgentVersion} 并重装以修复共享文件夹挂载";
            }

            _foldersGroup.Description = !string.IsNullOrEmpty(gst.MountError)
                ? $"挂载异常：{gst.MountError}（若刚更新过控制台，请先升级 Guest Tools）"
                : "内嵌 WebDAV 服务，自动挂载到 macOS 的 ~/ReimsSharedFolders/{id}（桌面软链 ReimsSharedFolders）。";

            bool showGuide = !string.IsNullOrEmpty(vmCfg.InstallGuideMode) || detail.HasInstaller;
            _installGuideGroup.Visible = showGuide;
            _eacsRow.Visible = false;
            if (showGuide)
            {
                bool ipswGuide = vmCfg.InstallGuideMode == "ipsw";
                bool ipswDone = vmCfg.InstallGuideMode == "ipsw-done";
                bool offlineGuide = vmCfg.InstallGuideMode == "offline" ||
                    (detail.HasInstaller && detail.Installer.Contains("offline", StringComparison.OrdinalIgnoreCase));
                _eacsRow.Visible = ipswGuide;
                _eacsBtn.Sensitive = !running && !_eacsRunning;
                _guideFinishBtn.Sensitive = !ipswGuide;
                _hideGuideBtn.Sensitive = !ipswGuide;
                if (ipswGuide || ipswDone)
                {
                    _step1Row.Title = "1. 首次启动并等待 macOS 初始化";
                    _step1Row.Subtitle = "IPSW 恢复不需要使用磁盘工具抹盘；启动虚拟机并等待首次初始化完成。";
                    _guideCopyCmdBtn.Visible = false;
                    _guideTypeCmdBtn.Visible = false;
                    if (ipswDone)
                    {
                        _guideStep2Row.Title = "2. arm64 收尾已完成";
                        _guideStep2Row.Subtitle = "进入 macOS 桌面后，点击第 3 步「完成安装并配置互通」。";
                    }
                    else
                    {
                        _guideStep2Row.Title = "2. 关机后完成 arm64 收尾";
                        _guideStep2Row.Subtitle = "点击下方「完成 arm64 安装」；如提示还需一次启动，请再次启动并关机后重试。";
                    }
                }
                else if (offlineGuide)
                {
                    _step1Row.Title = "1. 使用磁盘工具抹掉系统盘";
                    _step1Row.Subtitle = "进入 macOS 恢复界面后打开「磁盘工具」，选中虚拟磁盘并抹掉为 APFS 格式。";
                    _guideStep2Row.Title = "2. 在终端运行离线安装命令";
                    _guideStep2Row.Subtitle = "打开顶部菜单「实用工具 → 终端」，点击右侧「一键键入命令」（sh /Volumes/Installer/install-macos.sh）。";
                    _guideCopyCmdBtn.Visible = true;
                    _guideTypeCmdBtn.Visible = true;
                    _guideTypeCmdBtn.Sensitive = running;
                }
                else
                {
                    _step1Row.Title = "1. 使用磁盘工具抹掉系统盘";
                    _step1Row.Subtitle = "进入 macOS 恢复界面后打开「磁盘工具」，选中虚拟磁盘并抹掉为 APFS 格式。";
                    _guideStep2Row.Title = "2. 开始在线恢复安装";
                    _guideStep2Row.Subtitle = "关闭磁盘工具后，在恢复界面直接点击「重新安装 macOS」，选择刚才抹掉的 APFS 磁盘。";
                    _guideCopyCmdBtn.Visible = false;
                    _guideTypeCmdBtn.Visible = false;
                }
            }

            if (gst.Connected)
            {
                _gtBadge.SetLabel("已连接");
                var parts = new List<string> { $"Agent v{(string.IsNullOrEmpty(gst.AgentVersion) ? "?" : gst.AgentVersion)}" };
                if (gst.MountedFolders > 0) parts.Add($"已挂载 {gst.MountedFolders} 个");
                else if (!string.IsNullOrEmpty(gst.MountMode)) parts.Add($"共享: {gst.MountMode}");
                if (!string.IsNullOrEmpty(gst.MountError)) parts.Add($"挂载错误: {gst.MountError}");
                if (gst.SshEnabled is bool ssh) parts.Add($"SSH: {(ssh ? "开" : "关")}");
                if (!string.IsNullOrEmpty(gst.Timezone)) parts.Add(gst.Timezone);
                if (!string.IsNullOrEmpty(gst.LastCommandResult)) parts.Add($"回执: {gst.LastCommandResult}");
                _gtStatusRow.Subtitle = string.Join(" · ", parts);
            }
            else
            {
                _gtBadge.SetLabel("离线");
                _gtStatusRow.Subtitle = "等待 macOS 客体连接（挂载并安装 REIMSTOOLS 后自动上线）";
            }

            if (detail.ToolsAttached)
            {
                _toolsIsoRow.Subtitle = $"已挂载: {detail.ToolsImagePath}";
                _toolsIsoBtn.Label = "卸载安装盘";
            }
            else
            {
                _toolsIsoRow.Subtitle = "未挂载（挂载后下次启动可在 macOS Finder 看到 REIMSTOOLS）";
                _toolsIsoBtn.Label = "挂载安装盘";
            }

            _legacyRow.Visible = detail.HasLegacyVdagent;

            _clipMaster.Active = vmCfg.ClipboardEnabled;
            _clipMaster.Subtitle = _bridge.ClipboardHealthy
                ? "文本、图片（PNG/TIFF 自动转换）与文件复制粘贴（X11/XWayland XFixes）"
                : $"剪贴板不可用：{_bridge.ClipboardError ?? "无 X11/XWayland 显示服务"}";
            var foldersSnap = vmCfg.GetSharedFoldersSnapshot();
            var fKey = string.Join(";", foldersSnap.Select(f => $"{f.Id}|{f.Name}|{f.HostPath}|{f.Writable}|{f.Enabled}|{f.Generation}"));
            if (isNewSelection || fKey != _renderedFoldersKey)
            {
                RebuildFolderRows(vmCfg);
                _renderedFoldersKey = fKey;
            }
            var drivesSnap = vmCfg.GetSharedDrivesSnapshot();
            var dKey = string.Join(";", drivesSnap.OrderBy(p => p, StringComparer.Ordinal));
            if (isNewSelection || dKey != _renderedDrivesKey)
            {
                RebuildDriveRows(vmCfg);
                _renderedDrivesKey = dKey;
            }
            if (isNewSelection || _usbLoadedVm != detail.Name)
            {
                ReloadUsbDevices(detail.Name);
            }

            _infoRow.Subtitle = $"{(string.IsNullOrEmpty(detail.Kind) ? "macOS" : detail.Kind)} · {detail.Graphics} · {detail.Disk}";
            if (isNewSelection)
            {
                _cpusRow.SetText(detail.Cpus.ToString());
                _memRow.SetText(detail.Memory);
                _resRow.SetText(detail.Resolution);
                _borderlessRow.Active = detail.Borderless;
                var uiMode = detail.NetworkMode == VmNetworkMode.Disabled ? VmNetworkMode.HostOnly : detail.NetworkMode;
                _netModeRow.Selected = (uint)uiMode;
                if (_detectedBridges.Count > 0)
                {
                    var idx = _detectedBridges.ToList().FindIndex(b => string.Equals(b, detail.BridgeInterface, StringComparison.Ordinal));
                    _bridgeIfaceRow.Selected = idx >= 0 ? (uint)idx : 0u;
                }
                _bridgeIfaceRow.Visible = uiMode == VmNetworkMode.Bridged;
                _sshPortRow.SetText(detail.SshPort.ToString());
                _networkDirty = false;
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void RunCtlAsync(string label, Func<Task<string>> action, Action<bool>? onUiComplete = null)
    {
        _ = Task.Run(async () =>
        {
            string? msg = null;
            Exception? err = null;
            try
            {
                msg = await action();
            }
            catch (Exception ex)
            {
                err = ex;
            }
            GLib.Functions.IdleAdd(0, () =>
            {
                onUiComplete?.Invoke(err is null);
                _toast(err is not null ? $"{label}失败: {err.Message}" : (msg ?? $"{label}成功"));
                _refreshList();
                return false;
            });
        });
    }

    private void UpdatePowerButtons(bool running)
    {
        if (_detail is null)
        {
            _powerBtn.Sensitive = false;
            _powerIcon.Visible = true;
            _powerSpinner.Visible = false;
            _powerSpinner.Stop();
            _powerLabel.SetLabel("启动");
            _powerBtn.RemoveCssClass("suggested-action");
            _forcePowerOffBtn.Visible = false;
            return;
        }

        if (_powerPhaseVm == _detail.Name)
        {
            if (_powerPhase == PowerPhase.Starting)
            {
                if (!running)
                {
                    _powerBtn.Sensitive = false;
                    _powerIcon.Visible = false;
                    _powerSpinner.Visible = true;
                    _powerSpinner.Start();
                    _powerLabel.SetLabel("启动中...");
                    _powerBtn.RemoveCssClass("suggested-action");
                    _forcePowerOffBtn.Visible = false;
                    return;
                }
                _powerPhase = PowerPhase.Idle;
            }
            else if (_powerPhase == PowerPhase.Stopping)
            {
                if (running)
                {
                    _powerBtn.Sensitive = false;
                    _powerIcon.Visible = false;
                    _powerSpinner.Visible = true;
                    _powerSpinner.Start();
                    _powerLabel.SetLabel("关机中...");
                    _powerBtn.RemoveCssClass("suggested-action");
                    return;
                }
                _powerPhase = PowerPhase.Idle;
                _forcePowerOffBtn.Visible = false;
            }
        }

        _powerBtn.Sensitive = true;
        _powerIcon.Visible = true;
        _powerSpinner.Visible = false;
        _powerSpinner.Stop();
        _forcePowerOffBtn.Visible = false;
        if (running)
        {
            _powerLabel.SetLabel("关机");
            _powerBtn.RemoveCssClass("suggested-action");
        }
        else
        {
            _powerLabel.SetLabel("启动");
            _powerBtn.AddCssClass("suggested-action");
        }
    }

    private void OnPowerClicked()
    {
        if (_detail is null) return;
        if (_detail.IsRunning)
            OnStop();
        else
            OnStart();
    }

    private void OnStart()
    {
        if (_detail is null) return;
        if (_eacsRunning)
        {
            _toast("正在完成 arm64 安装收尾，请稍候");
            return;
        }
        var detail = _detail;
        var name = detail.Name;
        var vmCfg = _vmCfg;

        _powerPhase = PowerPhase.Starting;
        _powerPhaseVm = name;
        _stopTimerGen++;
        UpdatePowerButtons(running: false);

        _ = Task.Run(async () =>
        {
            string? msg = null;
            Exception? err = null;
            try
            {
                bool clearedRecovery = false;
                if (detail.BootPickerEnabled || (vmCfg is not null && vmCfg.RecoveryBootPending))
                {
                    await _ctl.SetBootPickerAsync(name, showPicker: false);
                    if (vmCfg is not null)
                    {
                        vmCfg.RecoveryBootPending = false;
                        _config.Save();
                    }
                    clearedRecovery = true;
                }
                await _ctl.StartAsync(name);
                msg = clearedRecovery ? $"{name} 已恢复直进模式并启动" : $"{name} 已启动";
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                if (err is not null && _powerPhaseVm == name && _powerPhase == PowerPhase.Starting)
                {
                    _powerPhase = PowerPhase.Idle;
                    UpdatePowerButtons(_detail?.IsRunning == true);
                }
                _toast(err is not null ? $"启动失败: {err.Message}" : (msg ?? "已启动"));
                _refreshList();
                return false;
            });
        });
    }

    private void OnStop()
    {
        if (_detail is null) return;
        var name = _detail.Name;
        _powerPhase = PowerPhase.Stopping;
        _powerPhaseVm = name;
        int gen = ++_stopTimerGen;
        _forcePowerOffBtn.Visible = false;
        UpdatePowerButtons(running: true);

        GLib.Functions.TimeoutAdd(0, 3000, () =>
        {
            if (_powerPhase == PowerPhase.Stopping &&
                _powerPhaseVm == name &&
                _stopTimerGen == gen &&
                _detail?.Name == name &&
                _detail.IsRunning)
            {
                _forcePowerOffBtn.Visible = true;
            }
            return false;
        });

        _ = Task.Run(async () =>
        {
            string? msg = null;
            Exception? err = null;
            try
            {
                await _ctl.StopAsync(name);
                msg = $"{name} 已关机";
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GLib.Functions.IdleAdd(0, () =>
            {
                if (_powerPhaseVm == name && _powerPhase == PowerPhase.Stopping)
                {
                    _powerPhase = PowerPhase.Idle;
                    _forcePowerOffBtn.Visible = false;
                    UpdatePowerButtons(_detail?.IsRunning == true);
                }
                _toast(err is not null ? $"关机失败: {err.Message}" : (msg ?? "已关机"));
                _refreshList();
                return false;
            });
        });
    }

    private void PromptForcePowerOff()
    {
        if (_detail is null || !_detail.IsRunning) return;
        var dlg = Adw.AlertDialog.New(
            "强制断电虚拟机？",
            "强制断电会立即中止虚拟机进程，所有未保存的数据都会丢失。确定要强行关闭吗？");
        dlg.AddResponse("cancel", "取消");
        dlg.AddResponse("force", "强行断电");
        dlg.SetResponseAppearance("force", Adw.ResponseAppearance.Destructive);
        dlg.OnResponse += (_, args) =>
        {
            if (args.Response != "force") return;
            _forcePowerOffBtn.Visible = false;
            ForceStop();
        };
        dlg.Present(_window);
    }

    public void ForceStop()
    {
        if (_detail is null) return;
        var name = _detail.Name;
        RunCtlAsync("强制断电", async () =>
        {
            await _ctl.ForceStopAsync(name);
            return $"{name} 已断电";
        });
    }

    public void StartRecovery(bool windowed)
    {
        if (_detail is null) return;
        var name = _detail.Name;
        var vmCfg = _vmCfg;
        RunCtlAsync("恢复模式启动", async () =>
        {
            await _ctl.StartRecoveryAsync(name, windowed);
            if (vmCfg is not null)
            {
                vmCfg.RecoveryBootPending = true;
                _config.Save();
            }
            return $"{name} 已以恢复模式引导至 OpenCore 启动菜单（下次启动自动还原）";
        });
    }

    private void OnToggleInstaller()
    {
        if (_detail is null) return;
        if (_detail.IsRunning)
        {
            _toast("请先关闭虚拟机再挂载或弹出离线安装盘");
            return;
        }
        var name = _detail.Name;
        if (_detail.HasInstaller)
        {
            RunCtlAsync("弹出安装盘", async () =>
            {
                await _ctl.EjectInstallerAsync(name);
                return "已弹出离线安装盘";
            });
            return;
        }
        var inst = ReimsCtlClient.FindDefaultInstaller();
        if (string.IsNullOrEmpty(inst))
        {
            _toast("未在 ~/.local/share/reims-ctl/installers 找到离线安装盘");
            return;
        }
        RunCtlAsync("挂载离线安装盘", async () =>
        {
            await _ctl.InsertInstallerAsync(name, inst);
            return $"已挂载离线安装盘：{Path.GetFileName(inst)}";
        });
    }

    private void OnExitRecoveryMode()
    {
        if (_detail is null) return;
        if (_detail.IsRunning)
        {
            _toast("请先关闭虚拟机再退出恢复模式（或下次点击「启动」时自动恢复）");
            return;
        }
        var name = _detail.Name;
        var vmCfg = _vmCfg;
        RunCtlAsync("退出恢复模式", async () =>
        {
            await _ctl.SetBootPickerAsync(name, showPicker: false);
            if (vmCfg is not null)
            {
                vmCfg.RecoveryBootPending = false;
                _config.Save();
            }
            return "已关闭 OpenCore 启动菜单，下次将直接进入 macOS";
        });
    }

    public void OpenSharedDir()
    {
        if (_vmCfg is null) return;
        var folders = _vmCfg.GetSharedFoldersSnapshot();
        var first = folders.FirstOrDefault(f => f.Enabled)
            ?? folders.FirstOrDefault();
        var raw = first?.HostPath ?? AppPaths.DefaultSharedDir(_vmCfg.Name);
        OpenHostPath(raw);
    }

    private void OpenHostPath(string rawPath)
    {
        var path = AppPaths.ExpandHome(rawPath);
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("xdg-open", path) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            _toast($"打开目录失败: {ex.Message}");
        }
    }

    public void OpenLogs()
    {
        if (_detail is null) return;
        var win = new LogViewerWindow(_window, _ctl, _detail.Name);
        win.Present();
    }

    private const string OfflineInstallCmd = "sh /Volumes/Installer/install-macos.sh";

    private void CopyOfflineInstallCommand()
    {
        try
        {
            _window.GetClipboard().SetText(OfflineInstallCmd);
            _toast($"已复制: {OfflineInstallCmd}");
        }
        catch (Exception ex)
        {
            _toast($"复制失败: {ex.Message}");
        }
    }

    private void TypeOfflineInstallCommand()
    {
        if (_detail is null || !_detail.IsRunning)
        {
            _toast("请先等待虚拟机启动到终端窗口");
            return;
        }
        var sock = _detail.QmpSockPath;
        RunCtlAsync("一键键入安装命令", async () =>
        {
            await using var qmp = new QmpClient(sock);
            await qmp.ConnectAsync();
            int n = await qmp.SendTextAsciiAsync(OfflineInstallCmd + "\n");
            return $"已通过 QMP 键入安装命令（{n} 个字符）并回车";
        });
    }

    private void HideInstallGuide()
    {
        if (_vmCfg is null) return;
        if (_vmCfg.InstallGuideMode == "ipsw")
        {
            _toast("请先完成 arm64 安装收尾，再隐藏引导");
            return;
        }
        _vmCfg.InstallGuideMode = string.Empty;
        _config.Save();
        _installGuideGroup.Visible = false;
        _toast("已隐藏安装引导卡片");
    }

    private void FinishEacs()
    {
        if (_detail is null || _vmCfg is null) return;
        if (_detail.IsRunning)
        {
            _toast("请先关闭虚拟机，再完成 arm64 安装收尾");
            return;
        }
        if (_eacsRunning) return;
        _eacsRunning = true;
        _eacsBtn.Sensitive = false;

        var detail = _detail;
        var vmCfg = _vmCfg;
        RunCtlAsync("完成 arm64 安装", async () =>
            {
                await _ctl.FinishEacsAsync(detail.Directory);
                return "arm64 macOS 安装收尾完成";
            },
            onUiComplete: ok =>
            {
                _eacsRunning = false;
                if (ok)
                {
                    vmCfg.InstallGuideMode = "ipsw-done";
                    _config.Save();
                }
                if (_detail?.Name != detail.Name)
                    return;
                _eacsBtn.Sensitive = !ok;
                if (ok)
                {
                    _eacsRow.Visible = false;
                    _guideFinishBtn.Sensitive = true;
                    _step1Row.Title = "1. 首次启动并等待 macOS 初始化";
                    _step1Row.Subtitle = "IPSW 恢复不需要使用磁盘工具抹盘；启动虚拟机并等待首次初始化完成。";
                    _guideStep2Row.Title = "2. arm64 收尾已完成";
                    _guideStep2Row.Subtitle = "进入 macOS 桌面后，点击第 3 步「完成安装并配置互通」。";
                }
            });
    }

    private void OnFinishInstallation()
    {
        if (_detail is null || _vmCfg is null) return;
        if (_vmCfg.InstallGuideMode == "ipsw")
        {
            _toast("请先完成 arm64 安装收尾，再配置互通");
            return;
        }
        var detail = _detail;
        var vmCfg = _vmCfg;
        var name = detail.Name;
        var imgPath = Path.Combine(AppPaths.GuestImagesDir, $"{name}-tools.img");
        int port = _bridge.Port > 0 ? _bridge.Port : _config.BridgePort;

        RunCtlAsync("完成安装并配置互通", async () =>
        {
            if (detail.HasInstaller)
                await _ctl.EjectInstallerAsync(name);
            bool deferredBootPicker = false;
            if (detail.BootPickerEnabled || vmCfg.RecoveryBootPending)
            {
                if (detail.IsRunning)
                {
                    vmCfg.RecoveryBootPending = true;
                    deferredBootPicker = true;
                }
                else
                {
                    await _ctl.SetBootPickerAsync(name, showPicker: false);
                    vmCfg.RecoveryBootPending = false;
                }
            }
            if (detail.NetworkMode != VmNetworkMode.Nat)
                await _ctl.SetNetworkModeAsync(name, VmNetworkMode.Nat, port, null);

            string tz = await Task.Run(DetectHostTimezoneCore);
            HfsPlusImageBuilder.BuildGuestToolsImage(imgPath, name, port, vmCfg.Token, tz);
            await _ctl.AttachToolsImageAsync(name, imgPath, port);

            vmCfg.InstallGuideMode = string.Empty;
            _config.Save();

            if (detail.IsRunning)
            {
                return deferredBootPicker
                    ? "已弹出安装盘、恢复 NAT 联网并挂载 REIMSTOOLS（下次重启将自动退出启动菜单）；请重启并在 macOS 中双击 Install-Tools.command"
                    : "已弹出安装盘、恢复 NAT 联网并挂载 REIMSTOOLS；请重启虚拟机并在 macOS 中双击 Install-Tools.command";
            }
            return "已弹出安装盘、恢复 NAT 联网并挂载 REIMSTOOLS；启动进入 macOS 桌面后双击 Install-Tools.command";
        });
    }

    public void PromptDeleteVm()
    {
        if (_detail is null) return;
        if (_eacsRunning)
        {
            _toast("正在完成 arm64 安装收尾，请稍候");
            return;
        }
        if (_detail.IsRunning)
        {
            _toast("请先关闭虚拟机再执行删除");
            return;
        }
        var name = _detail.Name;
        var dir = _detail.Directory;
        var keepCheck = Gtk.CheckButton.NewWithLabel("保留磁盘与虚拟机目录文件（--keep-files）");
        var dlg = Adw.AlertDialog.New(
            $"确定删除虚拟机 {name}？",
            $"目录：{dir}\n此操作将从 reims-ctl 注册表移除该虚拟机。");
        dlg.ExtraChild = keepCheck;
        dlg.AddResponse("cancel", "取消");
        dlg.AddResponse("delete", "确认删除");
        dlg.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        dlg.OnResponse += (_, args) =>
        {
            if (args.Response != "delete") return;
            bool keepFiles = keepCheck.Active;
            RunCtlAsync("删除虚拟机", async () =>
            {
                await _ctl.DeleteVmAsync(name, keepFiles);
                _config.RemoveVm(name);
                _config.Save();
                return keepFiles ? $"已注销虚拟机 {name}（目录文件已保留）" : $"已删除虚拟机 {name}";
            });
        };
        dlg.Present(_window);
    }

    private void OnToggleToolsImage()
    {
        if (_detail is null || _vmCfg is null) return;
        var detail = _detail;
        var vmCfg = _vmCfg;
        if (detail.ToolsAttached)
        {
            RunCtlAsync("卸载安装盘", async () =>
            {
                await _ctl.DetachToolsImageAsync(detail.Name);
                return "已从 vm.toml 移除 REIMSTOOLS（下次启动生效）";
            });
            return;
        }

        var imgPath = Path.Combine(AppPaths.GuestImagesDir, $"{detail.Name}-tools.img");
        int port = _bridge.Port > 0 ? _bridge.Port : _config.BridgePort;
        RunCtlAsync("挂载安装盘", async () =>
        {
            string tz = await Task.Run(DetectHostTimezoneCore);
            HfsPlusImageBuilder.BuildGuestToolsImage(imgPath, detail.Name, port, vmCfg.Token, tz);
            await _ctl.AttachToolsImageAsync(detail.Name, imgPath, port);
            return detail.IsRunning
                ? "已写入 GPT+HFS+ REIMSTOOLS；请重启虚拟机并在 macOS Finder 双击 Install-Tools.command"
                : "已挂载 GPT+HFS+ REIMSTOOLS；启动虚拟机后桌面可见 REIMSTOOLS 卷";
        });
    }

    private void OnUpgradeToolsImage()
    {
        if (_detail is null || _vmCfg is null) return;
        var detail = _detail;
        var vmCfg = _vmCfg;
        var imgPath = Path.Combine(AppPaths.GuestImagesDir, $"{detail.Name}-tools.img");
        int port = _bridge.Port > 0 ? _bridge.Port : _config.BridgePort;
        RunCtlAsync("更新 REIMSTOOLS", async () =>
        {
            string tz = await Task.Run(DetectHostTimezoneCore);
            HfsPlusImageBuilder.BuildGuestToolsImage(imgPath, detail.Name, port, vmCfg.Token, tz);
            if (!detail.ToolsAttached || !string.Equals(detail.ToolsImagePath, imgPath, StringComparison.Ordinal))
                await _ctl.AttachToolsImageAsync(detail.Name, imgPath, port);
            return detail.IsRunning
                ? $"已生成新版 REIMSTOOLS (v{LatestAgentVersion})；{(detail.ToolsAttached ? "请重启或重新打开 REIMSTOOLS 并双击 Install-Tools.command" : "请重启虚拟机后在 Finder 双击 Install-Tools.command")}"
                : $"已挂载新版 REIMSTOOLS (v{LatestAgentVersion})；启动后双击 Install-Tools.command 即可";
        });
    }

    private void ShowInstallGuide()
    {
        var dlg = Adw.AlertDialog.New(
            "安装 macOS Guest Tools",
            "1. 点击「挂载安装盘」（若虚拟机已在运行，需重启一次让新 USB 盘生效）。\n" +
            "2. 在 macOS 桌面或 Finder 左侧打开 REIMSTOOLS 卷。\n" +
            "3. 双击其中的 Install-Tools.command，按终端提示完成即可。\n\n" +
            "安装后控制台会自动显示「已连接」，支持文本/图片/文件剪贴板与共享文件夹。");
        dlg.AddResponse("ok", "知道了");
        dlg.Present(_window);
    }

    private void OnCleanLegacyVdagent()
    {
        if (_detail is null) return;
        var name = _detail.Name;
        RunCtlAsync("清理旧参数", async () =>
        {
            await _ctl.RemoveLegacyVdagentAsync(name);
            return "已清理旧版 qemu-vdagent 参数（下次启动生效）";
        });
    }

    private void OnInteropToggled()
    {
        if (_updatingUi || _vmCfg is null) return;
        _vmCfg.ClipboardEnabled = _clipMaster.Active;
        _vmCfg.ClipboardText = true;
        _vmCfg.ClipboardImage = true;
        _vmCfg.ClipboardFiles = true;
        _config.Save();
    }

    private void RebuildFolderRows(VmBridgeConfig vmCfg)
    {
        foreach (var old in _folderRows)
            _foldersGroup.Remove(old);
        _folderRows.Clear();

        var folders = vmCfg.GetSharedFoldersSnapshot();
        if (folders.Count == 0)
        {
            var empty = Adw.ActionRow.New();
            empty.Title = "尚未添加共享文件夹";
            empty.Subtitle = "点击右上角「添加文件夹…」将宿主机目录透传到 macOS。";
            _foldersGroup.Add(empty);
            _folderRows.Add(empty);
            return;
        }

        foreach (var folder in folders)
        {
            var row = Adw.ActionRow.New();
            row.Title = folder.Name;
            row.Subtitle = $"{folder.HostPath} · {(folder.Writable ? "读写" : "只读")}";

            var openBtn = Gtk.Button.NewFromIconName("folder-open-symbolic");
            openBtn.Valign = Gtk.Align.Center;
            openBtn.AddCssClass("flat");
            openBtn.TooltipText = "在文件管理器中打开";
            openBtn.OnClicked += (_, _) => OpenHostPath(folder.HostPath);

            var rwBtn = Gtk.Button.NewWithLabel(folder.Writable ? "读写" : "只读");
            rwBtn.Valign = Gtk.Align.Center;
            rwBtn.TooltipText = "切换只读 / 读写模式（macOS 将自动重挂）";
            rwBtn.OnClicked += (_, _) =>
            {
                if (_vmCfg is null) return;
                bool nextWritable = !folder.Writable;
                _vmCfg.UpdateSharedFolder(folder.Id, f =>
                {
                    f.Writable = nextWritable;
                    f.Generation = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                });
                _config.Save();
                _renderedFoldersKey = string.Empty;
                RebuildFolderRows(_vmCfg);
                _toast($"{folder.Name} 已切换为{(nextWritable ? "读写" : "只读")}");
            };

            var sw = Gtk.Switch.New();
            sw.Valign = Gtk.Align.Center;
            sw.Active = folder.Enabled;
            sw.TooltipText = "启用 / 停用此共享文件夹";
            sw.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() != "active" || _updatingUi || _vmCfg is null) return;
                bool active = sw.Active;
                _vmCfg.UpdateSharedFolder(folder.Id, f =>
                {
                    if (f.Enabled == active) return;
                    f.Enabled = active;
                    f.Generation = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                });
                _config.Save();
                _renderedFoldersKey = string.Empty;
            };

            var delBtn = Gtk.Button.NewFromIconName("user-trash-symbolic");
            delBtn.Valign = Gtk.Align.Center;
            delBtn.AddCssClass("flat");
            delBtn.TooltipText = "移除共享文件夹";
            delBtn.OnClicked += (_, _) =>
            {
                if (_vmCfg is null) return;
                _vmCfg.RemoveSharedFolder(folder.Id);
                _config.Save();
                _renderedFoldersKey = string.Empty;
                RebuildFolderRows(_vmCfg);
                _toast($"已移除共享文件夹 {folder.Name}");
            };

            row.AddSuffix(openBtn);
            row.AddSuffix(rwBtn);
            row.AddSuffix(sw);
            row.AddSuffix(delBtn);
            _foldersGroup.Add(row);
            _folderRows.Add(row);
        }
    }

    private void RebuildDriveRows(VmBridgeConfig vmCfg)
    {
        foreach (var old in _driveRows)
            _drivesGroup.Remove(old);
        _driveRows.Clear();

        var drives = HostDriveScanner.Scan();
        if (drives.Count == 0)
        {
            var empty = Adw.ActionRow.New();
            empty.Title = "未检测到可挂载的本机磁盘";
            empty.Subtitle = "可点击右上角刷新按钮重试。";
            _drivesGroup.Add(empty);
            _driveRows.Add(empty);
            return;
        }

        var selected = new HashSet<string>(vmCfg.GetSharedDrivesSnapshot(), StringComparer.Ordinal);
        foreach (var d in drives)
        {
            var swRow = Adw.SwitchRow.New();
            swRow.Title = $"{d.Name} ({d.MountPath})";
            swRow.Subtitle = $"{d.Device} · {d.FsType} · ~/ReimsHostDrives/{d.Id}";
            swRow.Active = selected.Contains(d.MountPath);
            swRow.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() != "active" || _updatingUi || _vmCfg is null) return;
                _vmCfg.SetDriveEnabled(d.MountPath, swRow.Active);
                _config.Save();
                _renderedDrivesKey = string.Empty;
                _toast($"{d.Name} 已{(swRow.Active ? "开启只读挂载" : "取消挂载")}");
            };
            _drivesGroup.Add(swRow);
            _driveRows.Add(swRow);
        }
    }

    private void ReloadUsbDevices(string vmName)
    {
        if (_usbReloadInflight) return;
        _usbReloadInflight = true;
        _usbLoadedVm = vmName;

        _ = Task.Run(async () =>
        {
            List<UsbDeviceEntry> devices = [];
            Exception? err = null;
            try { devices = await _ctl.ListUsbDevicesAsync(vmName); }
            catch (Exception ex) { err = ex; }

            GLib.Functions.IdleAdd(0, () =>
            {
                _usbReloadInflight = false;
                if (_detail is null || _detail.Name != vmName) return false;
                RenderUsbRows(vmName, devices, err);
                return false;
            });
        });
    }

    private void RenderUsbRows(string vmName, List<UsbDeviceEntry> devices, Exception? err)
    {
        foreach (var old in _usbRows)
            _usbGroup.Remove(old);
        _usbRows.Clear();

        if (err is not null)
        {
            var errRow = Adw.ActionRow.New();
            errRow.Title = "读取 USB 设备列表失败";
            errRow.Subtitle = err.Message;
            _usbGroup.Add(errRow);
            _usbRows.Add(errRow);
            return;
        }

        if (devices.Count == 0)
        {
            var empty = Adw.ActionRow.New();
            empty.Title = "未检测到可透传的 USB 设备";
            empty.Subtitle = "插入智能卡、摄像头或外设后点击右上角刷新按钮。";
            _usbGroup.Add(empty);
            _usbRows.Add(empty);
            return;
        }

        _updatingUi = true;
        try
        {
            foreach (var dev in devices)
            {
                var swRow = Adw.SwitchRow.New();
                swRow.Title = dev.Name;
                swRow.Subtitle = string.IsNullOrEmpty(dev.Kind)
                    ? dev.VidPid
                    : $"{dev.VidPid} · {dev.Kind}";
                swRow.Active = dev.Attached;
                swRow.OnNotify += (_, args) =>
                {
                    if (args.Pspec.GetName() != "active" || _updatingUi) return;
                    bool wantAttach = swRow.Active;
                    RunCtlAsync(wantAttach ? $"透传 {dev.Name}" : $"收回 {dev.Name}", async () =>
                    {
                        if (wantAttach)
                            await _ctl.AddUsbDeviceAsync(vmName, dev.VidPid);
                        else
                            await _ctl.RemoveUsbDeviceAsync(vmName, dev.VidPid);
                        ReloadUsbDevices(vmName);
                        return wantAttach
                            ? $"已将 {dev.Name} [{dev.VidPid}] 透传给 {vmName}"
                            : $"已从 {vmName} 收回 {dev.Name} [{dev.VidPid}]";
                    });
                };
                _usbGroup.Add(swRow);
                _usbRows.Add(swRow);
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private async void PickSharedDir()
    {
        if (_vmCfg is null) return;
        var dlg = Gtk.FileDialog.New();
        dlg.Title = "选择要透传到 macOS 的宿主机文件夹";
        var home = AppPaths.HomeDir;
        if (Directory.Exists(home))
            dlg.InitialFolder = Gio.FileHelper.NewForPath(home);

        try
        {
            var folder = await dlg.SelectFolderAsync(_window);
            var path = folder?.GetPath();
            if (!string.IsNullOrEmpty(path))
                PromptAddSharedFolder(path);
        }
        catch (GLib.GException ex) when (
            ex.Message.Contains("Dismissed", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
        {
            // Cancelled by user
        }
        catch (Exception ex)
        {
            _toast($"打开文件夹选择器失败: {ex.Message}");
        }
    }

    private void PromptAddSharedFolder(string hostPath)
    {
        if (_vmCfg is null) return;
        var defaultName = Path.GetFileName(hostPath.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(defaultName))
            defaultName = "Shared";

        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        var nameEntry = Gtk.Entry.New();
        nameEntry.PlaceholderText = "在 macOS 中显示的文件夹名称";
        nameEntry.SetText(defaultName);
        var rwCheck = Gtk.CheckButton.NewWithLabel("允许 macOS 写入（默认只读更安全）");
        box.Append(nameEntry);
        box.Append(rwCheck);

        var dlg = Adw.AlertDialog.New("添加自定义共享文件夹", hostPath);
        dlg.ExtraChild = box;
        dlg.AddResponse("cancel", "取消");
        dlg.AddResponse("add", "添加");
        dlg.SetResponseAppearance("add", Adw.ResponseAppearance.Suggested);
        dlg.OnResponse += (_, args) =>
        {
            if (args.Response != "add" || _vmCfg is null) return;
            var cfg = _vmCfg.AddSharedFolder(hostPath, nameEntry.GetText(), writable: rwCheck.Active);
            _config.Save();
            _renderedFoldersKey = string.Empty;
            RebuildFolderRows(_vmCfg);
            _toast($"已添加共享文件夹 {cfg.Name}（{(cfg.Writable ? "读写" : "只读")}）");
        };
        dlg.Present(_window);
    }

    private void OnQmpTypeDialog()
    {
        if (_detail is null || !_detail.IsRunning)
        {
            _toast("虚拟机未运行");
            return;
        }
        var detail = _detail;
        var entry = Gtk.Entry.New();
        entry.PlaceholderText = "输入要键入的纯 ASCII 文本（回车确认）";
        var dlg = Adw.AlertDialog.New(
            "通过 QMP 键击输入文本",
            "适用于恢复模式或登录界面，仅支持英文字符、数字与常见标点。");
        dlg.ExtraChild = entry;
        dlg.AddResponse("cancel", "取消");
        dlg.AddResponse("send", "发送键击");
        dlg.SetResponseAppearance("send", Adw.ResponseAppearance.Suggested);

        dlg.OnResponse += (_, args) =>
        {
            if (args.Response != "send") return;
            var text = entry.GetText();
            if (string.IsNullOrEmpty(text)) return;
            RunCtlAsync("QMP 键击", async () =>
            {
                await using var qmp = new QmpClient(detail.QmpSockPath);
                await qmp.ConnectAsync();
                int n = await qmp.SendTextAsciiAsync(text);
                return $"已键入 {n} 个字符";
            });
        };
        dlg.Present(_window);
    }

    private void OnCopySshCommand()
    {
        if (_detail is null) return;
        string cmd = _detail.SshPort > 0
            ? $"ssh -p {_detail.SshPort} 127.0.0.1"
            : _detail.NetworkMode == VmNetworkMode.Bridged
                ? "ssh <macOS局域网IP>"
                : "请先在下方设置 SSH 端口并开启 macOS「远程登录」";
        if (_detail.SshPort > 0 || _detail.NetworkMode == VmNetworkMode.Bridged)
        {
            try
            {
                _window.GetClipboard().SetText(cmd);
                _toast($"已复制: {cmd}");
                return;
            }
            catch { }
        }
        _toast(cmd);
    }

    private static string FormatNetMode(VmNetworkMode mode) => mode switch
    {
        VmNetworkMode.Nat => "NAT",
        VmNetworkMode.HostOnly => "仅主机",
        VmNetworkMode.Bridged => "桥接",
        VmNetworkMode.Disabled => "无网络",
        _ => "NAT",
    };

    private void OnSaveHardware()
    {
        if (_detail is null) return;
        var name = _detail.Name;
        var cpusStr = _cpusRow.GetText().Trim();
        var memStr = _memRow.GetText().Trim();
        var resStr = _resRow.GetText().Trim();
        bool borderless = _borderlessRow.Active;
        var sshStr = _sshPortRow.GetText().Trim();
        var netMode = (VmNetworkMode)(int)_netModeRow.Selected;
        var brIface = (netMode == VmNetworkMode.Bridged && _detectedBridges.Count > 0 && _bridgeIfaceRow.Selected < (uint)_detectedBridges.Count)
            ? _detectedBridges[(int)_bridgeIfaceRow.Selected]
            : string.Empty;

        int? cpus = null;
        if (!string.IsNullOrEmpty(cpusStr))
        {
            if (!int.TryParse(cpusStr, out var c)) { _toast("CPU 核数必须是整数"); return; }
            cpus = c;
        }
        int? sshPort = null;
        if (!string.IsNullOrEmpty(sshStr))
        {
            if (!int.TryParse(sshStr, out var s)) { _toast("SSH 端口必须是整数"); return; }
            sshPort = s;
        }
        if (_networkDirty && netMode == VmNetworkMode.Bridged && string.IsNullOrWhiteSpace(brIface))
        {
            _toast("当前系统没有可直接选取的桥接网桥");
            return;
        }

        bool applyNetwork = _networkDirty;
        var bridgePort = _bridge.Port;
        RunCtlAsync("保存配置", async () =>
        {
            await _ctl.SetConfigAsync(name, cpus, memStr, resStr, borderless, sshPort);
            if (applyNetwork)
            {
                await _ctl.SetNetworkModeAsync(name, netMode, bridgePort, brIface);
                _networkDirty = false;
                return $"硬件与网络（{FormatNetMode(netMode)}）配置已保存（重启虚拟机后生效）";
            }
            return "硬件配置已保存（重启虚拟机后生效）";
        });
    }

    private static string DetectHostTimezoneCore()
    {
        try
        {
            var psi = new ProcessStartInfo("timedatectl", "show -p Timezone --value")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            if (p is not null)
            {
                var outStr = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(1500);
                if (!string.IsNullOrEmpty(outStr)) return outStr;
            }
        }
        catch { }

        try
        {
            var target = File.ResolveLinkTarget("/etc/localtime", returnFinalTarget: true)?.FullName;
            if (!string.IsNullOrEmpty(target))
            {
                const string marker = "/zoneinfo/";
                var idx = target.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0) return target[(idx + marker.Length)..];
            }
        }
        catch { }

        return string.Empty;
    }
}
