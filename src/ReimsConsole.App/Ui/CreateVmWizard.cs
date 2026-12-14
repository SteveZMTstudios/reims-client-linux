using ReimsConsole.Core.Config;
using ReimsConsole.Core.Vm;

namespace ReimsConsole.App.Ui;

public sealed class CreateVmWizard
{
    private sealed record InstallerChoice(
        string Label,
        string? LocalPath,
        string? VersionOrSlug);

    private readonly Adw.Dialog _dialog;
    private readonly Adw.ToastOverlay _localToastOverlay;
    private readonly Gtk.Window _parentWindow;
    private readonly AppConfig _config;
    private readonly ReimsCtlClient _ctl;
    private readonly ReimsUtilClient _util;
    private readonly IReadOnlySet<string> _existingNames;
    private readonly Action<string> _toast;
    private readonly Action<string> _onCreated;

    private readonly Gtk.Stack _stack;
    private readonly Gtk.Button _backBtn;
    private readonly Gtk.Button _nextBtn;

    // Step 1: Source
    private readonly Adw.ComboRow _sourceKindRow;
    private readonly Adw.PreferencesGroup _catalogGroup;
    private readonly Adw.ComboRow _catalogChoiceRow;
    private readonly Adw.PreferencesGroup _localFileGroup;
    private readonly Adw.ActionRow _localFileRow;
    private readonly Adw.ComboRow _diskModeRow;
    private readonly Adw.ActionRow _opencoreRow;
    private readonly Gtk.Button _clearOpencoreBtn;

    // Step 2: Hardware & options
    private readonly Adw.EntryRow _nameRow;
    private readonly Adw.ActionRow _vmDirRow;
    private readonly Gtk.Button _clearVmDirBtn;
    private readonly Adw.SpinRow _cpusRow;
    private readonly Adw.EntryRow _memRow;
    private readonly Adw.EntryRow _diskSizeRow;
    private readonly Adw.EntryRow _prevLangRow;
    private readonly Adw.SwitchRow _autoStartRow;

    // Step 3: Progress
    private readonly Gtk.Label _progTitle;
    private readonly Gtk.ProgressBar _progBar;
    private readonly Gtk.TextBuffer _logBuffer;
    private readonly Gtk.TextView _logView;
    private readonly Gtk.ScrolledWindow _logScroll;
    private bool _logStickToBottom = true;
    private bool _logProgrammaticScroll;

    private List<DownloadedInstaller> _downloaded = [];
    private List<OfflineInstallerRelease> _offlineReleases = [];
    private List<OnlineInstallerRelease> _onlineReleases = [];
    private List<InstallerChoice> _activeChoices = [];
    private string _pickedFilePath = string.Empty;
    private VmCreateSourceKind _lastSourceKind = VmCreateSourceKind.OfflineInstaller;
    private string _pickedOpenCorePath = string.Empty;
    private string _pickedVmBaseDir = string.Empty;
    private int _step;
    private CancellationTokenSource? _workCts;
    private bool _catalogLoaded;
    private bool _closed;

    public CreateVmWizard(
        Gtk.Window parentWindow,
        AppConfig config,
        ReimsCtlClient ctl,
        ReimsUtilClient util,
        IEnumerable<string> existingVmNames,
        Action<string> toast,
        Action<string> onCreated)
    {
        _parentWindow = parentWindow;
        _config = config;
        _ctl = ctl;
        _util = util;
        _existingNames = new HashSet<string>(existingVmNames, StringComparer.OrdinalIgnoreCase);
        _toast = toast;
        _onCreated = onCreated;

        _dialog = Adw.Dialog.New();
        _dialog.Title = "新建 macOS 虚拟机";
        _dialog.ContentWidth = 680;
        _dialog.ContentHeight = 600;
        _dialog.OnClosed += (_, _) =>
        {
            _closed = true;
            _workCts?.Cancel();
        };

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        _backBtn = Gtk.Button.NewWithLabel("上一步");
        _backBtn.Visible = false;
        _backBtn.OnClicked += (_, _) => OnBack();
        header.PackStart(_backBtn);

        _nextBtn = Gtk.Button.NewWithLabel("下一步");
        _nextBtn.AddCssClass("suggested-action");
        _nextBtn.Sensitive = false;
        _nextBtn.OnClicked += (_, _) => OnNext();
        header.PackEnd(_nextBtn);
        toolbar.AddTopBar(header);

        _stack = Gtk.Stack.New();
        _stack.TransitionType = Gtk.StackTransitionType.SlideLeftRight;

        // ---- Step 1: Source ----
        var step1Page = Adw.PreferencesPage.New();
        var srcGroup = Adw.PreferencesGroup.New();
        srcGroup.Title = "第 1 步：选择安装来源";
        srcGroup.Description = "推荐使用离线完整安装器：下载完成后创建阶段自动断网，避免苹果安装器卡在联网更新。";

        _sourceKindRow = Adw.ComboRow.New();
        _sourceKindRow.Title = "创建方式";
        _sourceKindRow.Model = Gtk.StringList.New([
            "离线完整安装器（推荐，安装免联网）",
            "在线恢复镜像（下载体积小，安装需联网）",
            "选择本地安装器镜像（.img / .dmg）",
            "导入已有 macOS 磁盘（.qcow2 / .raw / .vmdk 等）",
            "arm64 macOS 恢复镜像 IPSW（arm64 主机，或 x86-64 模拟）",
        ]);
        _sourceKindRow.Selected = 0;
        _sourceKindRow.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected")
                UpdateSourceVisibility();
        };
        srcGroup.Add(_sourceKindRow);
        step1Page.Add(srcGroup);

        _catalogGroup = Adw.PreferencesGroup.New();
        _catalogGroup.Title = "选择版本（优先复用本机已下载镜像）";
        _catalogChoiceRow = Adw.ComboRow.New();
        _catalogChoiceRow.Title = "安装器版本";
        _catalogChoiceRow.Model = Gtk.StringList.New(["正在读取本地与 Apple 目录…"]);
        _catalogGroup.Add(_catalogChoiceRow);
        step1Page.Add(_catalogGroup);

        _localFileGroup = Adw.PreferencesGroup.New();
        _localFileGroup.Title = "本地文件";
        _localFileGroup.Visible = false;
        _localFileRow = Adw.ActionRow.New();
        _localFileRow.Title = "镜像文件";
        _localFileRow.Subtitle = "尚未选择";
        var pickBtn = Gtk.Button.NewWithLabel("选择文件…");
        pickBtn.Valign = Gtk.Align.Center;
        pickBtn.OnClicked += (_, _) => PickLocalFileAsync();
        _localFileRow.AddSuffix(pickBtn);
        _localFileGroup.Add(_localFileRow);

        _diskModeRow = Adw.ComboRow.New();
        _diskModeRow.Title = "磁盘使用方式";
        _diskModeRow.Model = Gtk.StringList.New([
            "复制到新虚拟机目录（推荐，支持同文件系统瞬时 reflink）",
            "原地直接使用原磁盘文件（in-place）",
        ]);
        _diskModeRow.Visible = false;
        _localFileGroup.Add(_diskModeRow);

        _opencoreRow = Adw.ActionRow.New();
        _opencoreRow.Title = "OpenCore 引导镜像（可选，保留原 Mac 身份）";
        _opencoreRow.Subtitle = "自动生成（同目录存在 opencore.qcow2 时将自动关联）";
        _clearOpencoreBtn = Gtk.Button.NewWithLabel("清除");
        _clearOpencoreBtn.Valign = Gtk.Align.Center;
        _clearOpencoreBtn.AddCssClass("flat");
        _clearOpencoreBtn.Visible = false;
        _clearOpencoreBtn.OnClicked += (_, _) => SetPickedOpenCore(string.Empty);
        var pickOcBtn = Gtk.Button.NewWithLabel("选择文件…");
        pickOcBtn.Valign = Gtk.Align.Center;
        pickOcBtn.OnClicked += (_, _) => PickOpenCoreFileAsync();
        _opencoreRow.AddSuffix(_clearOpencoreBtn);
        _opencoreRow.AddSuffix(pickOcBtn);
        _opencoreRow.Visible = false;
        _localFileGroup.Add(_opencoreRow);
        step1Page.Add(_localFileGroup);

        _stack.AddNamed(WrapScroll(step1Page), "step1");

        // ---- Step 2: Config ----
        var step2Page = Adw.PreferencesPage.New();
        var cfgGroup = Adw.PreferencesGroup.New();
        cfgGroup.Title = "第 2 步：硬件与安装选项";
        cfgGroup.Description = "已自动填入宿主机推荐配置与安装语言，创建后可随时在控制台修改。";

        _nameRow = Adw.EntryRow.New();
        _nameRow.Title = "虚拟机名称（仅允许字母、数字、点、下划线、连字符）";
        _nameRow.SetText(SuggestVmName());
        _nameRow.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "text")
                UpdateVmDirSubtitle();
        };
        cfgGroup.Add(_nameRow);

        _vmDirRow = Adw.ActionRow.New();
        _vmDirRow.Title = "虚拟机存储目录";
        _clearVmDirBtn = Gtk.Button.NewWithLabel("恢复默认");
        _clearVmDirBtn.Valign = Gtk.Align.Center;
        _clearVmDirBtn.AddCssClass("flat");
        _clearVmDirBtn.Visible = false;
        _clearVmDirBtn.OnClicked += (_, _) =>
        {
            _pickedVmBaseDir = string.Empty;
            _clearVmDirBtn.Visible = false;
            UpdateVmDirSubtitle();
        };
        var pickDirBtn = Gtk.Button.NewWithLabel("选择目录…");
        pickDirBtn.Valign = Gtk.Align.Center;
        pickDirBtn.OnClicked += (_, _) => PickVmDirAsync();
        _vmDirRow.AddSuffix(_clearVmDirBtn);
        _vmDirRow.AddSuffix(pickDirBtn);
        UpdateVmDirSubtitle();
        cfgGroup.Add(_vmDirRow);

        var defaultCpus = Math.Clamp(Environment.ProcessorCount / 2, 2, 16);
        _cpusRow = Adw.SpinRow.New(Gtk.Adjustment.New(defaultCpus, 1, Math.Max(64, Environment.ProcessorCount), 1, 2, 0), 1, 0);
        _cpusRow.Title = "CPU 核心数";
        cfgGroup.Add(_cpusRow);

        _memRow = Adw.EntryRow.New();
        _memRow.Title = "内存大小（如 6G、8G、16384M）";
        _memRow.SetText("8G");
        cfgGroup.Add(_memRow);

        _diskSizeRow = Adw.EntryRow.New();
        _diskSizeRow.Title = "新建系统盘容量（如 128G、256G）";
        _diskSizeRow.SetText("128G");
        cfgGroup.Add(_diskSizeRow);

        _prevLangRow = Adw.EntryRow.New();
        _prevLangRow.Title = "安装器默认语言（NVRAM prev-lang:kbd）";
        _prevLangRow.SetText(ReimsCtlClient.DetectDefaultPrevLang());
        cfgGroup.Add(_prevLangRow);

        _autoStartRow = Adw.SwitchRow.New();
        _autoStartRow.Title = "创建完成后立即启动并展开安装引导";
        _autoStartRow.Active = true;
        cfgGroup.Add(_autoStartRow);

        step2Page.Add(cfgGroup);
        _stack.AddNamed(WrapScroll(step2Page), "step2");

        // ---- Step 3: Progress ----
        var step3Box = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        step3Box.MarginTop = 20;
        step3Box.MarginBottom = 20;
        step3Box.MarginStart = 24;
        step3Box.MarginEnd = 24;

        _progTitle = Gtk.Label.New("准备开始…");
        _progTitle.Xalign = 0;
        _progTitle.Wrap = true;
        _progTitle.AddCssClass("title-4");
        step3Box.Append(_progTitle);

        _progBar = Gtk.ProgressBar.New();
        step3Box.Append(_progBar);

        _logBuffer = Gtk.TextBuffer.New(null);
        _logView = Gtk.TextView.NewWithBuffer(_logBuffer);
        _logView.Editable = false;
        _logView.Monospace = true;
        _logView.WrapMode = Gtk.WrapMode.WordChar;
        _logView.TopMargin = 8;
        _logView.BottomMargin = 8;
        _logView.LeftMargin = 10;
        _logView.RightMargin = 10;
        _logScroll = Gtk.ScrolledWindow.New();
        _logScroll.Vexpand = true;
        _logScroll.Hexpand = true;
        _logScroll.SetChild(_logView);
        var logVadj = _logScroll.Vadjustment;
        if (logVadj is not null)
        {
            logVadj.OnValueChanged += (_, _) =>
            {
                if (!_logProgrammaticScroll)
                    _logStickToBottom = logVadj.Upper <= logVadj.PageSize + 2.0 || (logVadj.Value + logVadj.PageSize >= logVadj.Upper - 24.0);
            };
            logVadj.OnChanged += (_, _) =>
            {
                if (_logStickToBottom && !_closed)
                    ScrollLogToBottom();
            };
        }
        step3Box.Append(_logScroll);
        _stack.AddNamed(step3Box, "step3");

        toolbar.SetContent(_stack);
        _localToastOverlay = Adw.ToastOverlay.New();
        _localToastOverlay.Child = toolbar;
        _dialog.SetChild(_localToastOverlay);

        LoadCatalogAsync();
        UpdateSourceVisibility();
    }

    private void ShowLocalToast(string msg)
    {
        var t = Adw.Toast.New(msg);
        t.Timeout = 4;
        _localToastOverlay.AddToast(t);
    }

    public void Present(Gtk.Widget parent) => _dialog.Present(parent);

    private static Gtk.ScrolledWindow WrapScroll(Gtk.Widget child)
    {
        var sc = Gtk.ScrolledWindow.New();
        sc.Vexpand = true;
        sc.Hexpand = true;
        sc.SetChild(child);
        return sc;
    }

    private string SuggestVmName()
    {
        if (!_existingNames.Contains("mac")) return "mac";
        for (int i = 2; i < 100; i++)
        {
            var cand = $"mac-{i}";
            if (!_existingNames.Contains(cand)) return cand;
        }
        return $"mac-{DateTime.Now:HHmm}";
    }

    private VmCreateSourceKind SelectedKind => (VmCreateSourceKind)(int)_sourceKindRow.Selected;

    private InstallerChoice? SelectedCatalogChoice =>
        SelectedKind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller &&
        _catalogChoiceRow.Selected < (uint)_activeChoices.Count
            ? _activeChoices[(int)_catalogChoiceRow.Selected]
            : null;

    private void LoadCatalogAsync()
    {
        _ = Task.Run(async () =>
        {
            async Task<List<DownloadedInstaller>> FetchDl()
            {
                try { return await _ctl.ListDownloadsAsync(); }
                catch { return []; }
            }
            async Task<List<OfflineInstallerRelease>> FetchOff()
            {
                try { return await _util.ListOfflineReleasesAsync(); }
                catch { return []; }
            }
            async Task<List<OnlineInstallerRelease>> FetchOnl()
            {
                try { return await _util.ListOnlineReleasesAsync(); }
                catch { return []; }
            }

            var tDl = FetchDl();
            var tOff = FetchOff();
            var tOnl = FetchOnl();
            await Task.WhenAll(tDl, tOff, tOnl);

            var dl = await tDl;
            var off = await tOff;
            var onl = await tOnl;

            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                _downloaded = dl;
                _offlineReleases = off;
                _onlineReleases = onl;
                _catalogLoaded = true;
                RebuildCatalogChoices();
                UpdateStep0NextSensitivity();
                return false;
            });
        });
    }

    private void RebuildCatalogChoices()
    {
        var kind = SelectedKind;
        var list = new List<InstallerChoice>();

        if (kind == VmCreateSourceKind.OfflineInstaller)
        {
            foreach (var d in InstallerCatalog.ReusableDownloads(_downloaded, kind))
                list.Add(new InstallerChoice($"[已下载可直接复用] {d.Name} ({d.SizeDisplay})", d.FullPath, null));
            foreach (var r in _offlineReleases)
            {
                var expected = Path.Combine(AppPaths.InstallersDir, r.ExpectedFileName);
                if (File.Exists(expected) && list.Any(x => string.Equals(x.LocalPath, expected, StringComparison.Ordinal)))
                    continue;
                list.Add(new InstallerChoice($"[需下载] {r.DisplayLabel}", null, r.Version));
            }
            if (list.Count == 0)
                list.Add(new InstallerChoice("[自动下载最新] macOS Tahoe (latest)", null, "latest"));
        }
        else if (kind == VmCreateSourceKind.OnlineInstaller)
        {
            foreach (var d in InstallerCatalog.ReusableDownloads(_downloaded, kind))
                list.Add(new InstallerChoice($"[已下载可直接复用] {d.Name} ({d.SizeDisplay})", d.FullPath, null));
            foreach (var r in _onlineReleases)
                list.Add(new InstallerChoice($"[需下载] {r.DisplayLabel}", null, r.Slug));
            if (list.Count == 0)
                list.Add(new InstallerChoice("[自动下载最新] macOS Tahoe (tahoe)", null, "tahoe"));
        }

        _activeChoices = list;
        _catalogChoiceRow.Model = list.Count > 0
            ? Gtk.StringList.New(list.Select(c => c.Label).ToArray())
            : Gtk.StringList.New(["无可用项"]);
        _catalogChoiceRow.Selected = 0;
    }

    private void UpdateStep0NextSensitivity()
    {
        if (_step != 0) return;
        var kind = SelectedKind;
        bool isCatalog = kind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller;
        _nextBtn.Sensitive = !isCatalog || (_catalogLoaded && _activeChoices.Count > 0);
    }

    private void UpdateSourceVisibility()
    {
        var kind = SelectedKind;
        if (kind != _lastSourceKind)
        {
            _lastSourceKind = kind;
            _pickedFilePath = string.Empty;
            _localFileRow.Subtitle = "尚未选择";
            SetPickedOpenCore(string.Empty);
        }
        bool isCatalog = kind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller;
        _catalogGroup.Visible = isCatalog;
        _localFileGroup.Visible = !isCatalog;
        _diskModeRow.Visible = kind == VmCreateSourceKind.ImportDisk;
        _opencoreRow.Visible = kind == VmCreateSourceKind.ImportDisk;
        _localFileRow.Title = kind switch
        {
            VmCreateSourceKind.ImportDisk => "已有磁盘文件（.qcow2 / .raw / .vmdk）",
            VmCreateSourceKind.Ipsw => "本地 IPSW 文件（留空则自动下载 latest）",
            _ => "本地安装器文件（.img / .dmg）",
        };
        if (isCatalog && _catalogLoaded)
            RebuildCatalogChoices();
        UpdateStep0NextSensitivity();
    }

    private void SetPickedOpenCore(string path)
    {
        _pickedOpenCorePath = path;
        if (string.IsNullOrWhiteSpace(path))
        {
            _opencoreRow.Subtitle = "自动生成（同目录存在 opencore.qcow2 时将自动关联）";
            _clearOpencoreBtn.Visible = false;
        }
        else
        {
            _opencoreRow.Subtitle = path;
            _clearOpencoreBtn.Visible = true;
        }
    }

    private void UpdateVmDirSubtitle()
    {
        var resolved = CreateVmPlan.ResolveTargetDirectory(_nameRow.GetText(), _pickedVmBaseDir);
        _vmDirRow.Subtitle = string.IsNullOrWhiteSpace(_pickedVmBaseDir)
            ? $"{resolved}（默认）"
            : resolved;
    }

    private async void PickLocalFileAsync()
    {
        var dlg = Gtk.FileDialog.New();
        dlg.Title = SelectedKind switch
        {
            VmCreateSourceKind.ImportDisk => "选择已有磁盘镜像",
            VmCreateSourceKind.Ipsw => "选择本地 IPSW 恢复镜像",
            _ => "选择本地安装器镜像",
        };
        if (Directory.Exists(AppPaths.HomeDir))
            dlg.InitialFolder = Gio.FileHelper.NewForPath(AppPaths.HomeDir);

        try
        {
            var file = await dlg.OpenAsync(_parentWindow);
            var path = file?.GetPath();
            if (!string.IsNullOrEmpty(path))
            {
                _pickedFilePath = path;
                _localFileRow.Subtitle = path;
                if (SelectedKind == VmCreateSourceKind.ImportDisk)
                {
                    // A previously picked OpenCore belongs to the old disk; clear it
                    // before looking for one beside the new disk.
                    SetPickedOpenCore(string.Empty);
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        var sibOc = Path.Combine(dir, "opencore.qcow2");
                        var sibCode = Path.Combine(dir, "OVMF_CODE.fd");
                        var sibVars = Path.Combine(dir, "OVMF_VARS.fd");
                        if (File.Exists(sibOc) && File.Exists(sibCode) && File.Exists(sibVars))
                            SetPickedOpenCore(sibOc);
                    }
                }
            }
        }
        catch (GLib.GException ex) when (
            ex.Message.Contains("Dismissed", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
        {
        }
        catch (Exception ex)
        {
            ShowLocalToast($"选择文件失败: {ex.Message}");
        }
    }

    private async void PickOpenCoreFileAsync()
    {
        var dlg = Gtk.FileDialog.New();
        dlg.Title = "选择 OpenCore 引导镜像（同目录需包含 OVMF_CODE.fd 与 OVMF_VARS.fd）";
        var diskDir = !string.IsNullOrEmpty(_pickedFilePath) ? Path.GetDirectoryName(_pickedFilePath) : null;
        var initial = !string.IsNullOrEmpty(diskDir) && Directory.Exists(diskDir) ? diskDir : AppPaths.HomeDir;
        if (Directory.Exists(initial))
            dlg.InitialFolder = Gio.FileHelper.NewForPath(initial);

        try
        {
            var file = await dlg.OpenAsync(_parentWindow);
            var path = file?.GetPath();
            if (!string.IsNullOrEmpty(path))
                SetPickedOpenCore(path);
        }
        catch (GLib.GException ex) when (
            ex.Message.Contains("Dismissed", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
        {
        }
        catch (Exception ex)
        {
            ShowLocalToast($"选择 OpenCore 镜像失败: {ex.Message}");
        }
    }

    private async void PickVmDirAsync()
    {
        var dlg = Gtk.FileDialog.New();
        dlg.Title = "选择虚拟机存放位置（将自动创建以虚拟机命名的子目录）";
        var initial = !string.IsNullOrEmpty(_pickedVmBaseDir) && Directory.Exists(_pickedVmBaseDir)
            ? _pickedVmBaseDir
            : Directory.Exists(AppPaths.DefaultVmsDir)
                ? AppPaths.DefaultVmsDir
                : AppPaths.HomeDir;
        if (Directory.Exists(initial))
            dlg.InitialFolder = Gio.FileHelper.NewForPath(initial);

        try
        {
            var folder = await dlg.SelectFolderAsync(_parentWindow);
            var path = folder?.GetPath();
            if (!string.IsNullOrEmpty(path))
            {
                _pickedVmBaseDir = path;
                _clearVmDirBtn.Visible = true;
                UpdateVmDirSubtitle();
            }
        }
        catch (GLib.GException ex) when (
            ex.Message.Contains("Dismissed", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
        {
        }
        catch (Exception ex)
        {
            ShowLocalToast($"选择目录失败: {ex.Message}");
        }
    }

    private void OnBack()
    {
        if (_step == 2 && _workCts is not null)
        {
            _workCts.Cancel();
            AppendLog("已请求取消操作…");
            return;
        }
        if (_step == 1)
        {
            _step = 0;
            _stack.SetVisibleChildName("step1");
            _backBtn.Visible = false;
            _nextBtn.SetLabel("下一步");
            UpdateStep0NextSensitivity();
        }
        else if (_step == 2)
        {
            _step = 1;
            _stack.SetVisibleChildName("step2");
            _backBtn.SetLabel("上一步");
            _nextBtn.Visible = true;
            _nextBtn.Sensitive = true;
            _nextBtn.SetLabel("创建虚拟机");
        }
    }

    private void OnNext()
    {
        if (_step == 0)
        {
            var kind = SelectedKind;
            if (kind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller)
            {
                if (!_catalogLoaded || _activeChoices.Count == 0 || _catalogChoiceRow.Selected >= (uint)_activeChoices.Count)
                {
                    ShowLocalToast("正在读取安装器目录，请稍候…");
                    return;
                }
            }
            else if (kind is VmCreateSourceKind.LocalInstaller or VmCreateSourceKind.ImportDisk)
            {
                if (string.IsNullOrWhiteSpace(_pickedFilePath))
                {
                    ShowLocalToast(kind == VmCreateSourceKind.ImportDisk ? "请先选择一个有效的磁盘镜像文件" : "请先选择一个有效的安装器文件");
                    return;
                }
            }

            try
            {
                var source = CreateVmRequestFactory.BuildSource(Selection);
                CreateVmPlan.ValidateSource(source);
                CreateVmPlan.ValidateOpenCore(source);
            }
            catch (Exception ex)
            {
                ShowLocalToast(ex.Message);
                return;
            }
            bool isImport = kind == VmCreateSourceKind.ImportDisk;
            _diskSizeRow.Visible = !isImport;
            _prevLangRow.Visible = !isImport && kind != VmCreateSourceKind.Ipsw;
            _step = 1;
            _stack.SetVisibleChildName("step2");
            _backBtn.Visible = true;
            _backBtn.SetLabel("上一步");
            _nextBtn.SetLabel("创建虚拟机");
            return;
        }

        if (_step == 1)
        {
            var vmName = _nameRow.GetText().Trim();
            if (_existingNames.Contains(vmName))
            {
                ShowLocalToast($"虚拟机 '{vmName}' 已存在，请换一个名称");
                return;
            }
            var mem = _memRow.GetText().Trim();
            if (string.IsNullOrEmpty(mem))
            {
                ShowLocalToast("请填写内存大小，例如 8G");
                return;
            }

            CreateVmPlan plan;
            try
            {
                plan = CreateVmPlan.Build(
                    CreateVmRequestFactory.Build(
                        vmName,
                        Selection,
                        (int)_cpusRow.GetValue(),
                        _memRow.GetText().Trim(),
                        _diskSizeRow.GetText().Trim(),
                        _diskModeRow.Selected == 1 ? "in-place" : "copy",
                        _prevLangRow.GetText().Trim(),
                        networkEnabled: SelectedKind != VmCreateSourceKind.OfflineInstaller),
                    _pickedVmBaseDir);
            }
            catch (Exception ex)
            {
                ShowLocalToast(ex.Message);
                return;
            }

            StartCreation(plan);
        }
    }

    private VmSourceSelection Selection => new(
        SelectedKind,
        PickedFilePath: _pickedFilePath,
        PickedOpenCorePath: _pickedOpenCorePath,
        CatalogLocalPath: SelectedCatalogChoice?.LocalPath,
        CatalogVersionOrSlug: SelectedCatalogChoice?.VersionOrSlug,
        IpswPath: SelectedKind == VmCreateSourceKind.Ipsw ? _pickedFilePath : null);

    private void StartCreation(CreateVmPlan plan)
    {
        if (_workCts is not null)
            return;

        var vmName = plan.Name;
        var kind = plan.Request.SourceKind;
        var plannedInstaller = plan.Request.InstallerPath;
        var choice = SelectedCatalogChoice;
        bool autoStart = _autoStartRow.Active;

        _step = 2;
        _stack.SetVisibleChildName("step3");
        _backBtn.Visible = true;
        _backBtn.SetLabel("取消");
        _nextBtn.Visible = false;
        _logBuffer.SetText(string.Empty, 0);
        _progBar.Fraction = 0;

        var workCts = new CancellationTokenSource();
        _workCts = workCts;
        var ct = workCts.Token;

        var utilProgress = new Progress<UtilProgressEvent>(evt =>
        {
            GLib.Functions.IdleAdd(0, () =>
            {
                if (_closed) return false;
                if (evt.BytesDone is long done && evt.BytesTotal is long total && total > 0)
                {
                    var frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    _progBar.Fraction = frac * 0.75;
                    _progTitle.SetLabel($"正在下载安装器：{frac * 100:F1}% ({OfflineInstallerRelease.FormatSize(done)} / {OfflineInstallerRelease.FormatSize(total)})");
                }
                else
                {
                    _progBar.Pulse();
                    if (!string.IsNullOrEmpty(evt.Message))
                    {
                        _progTitle.SetLabel(evt.Message);
                        AppendLog(evt.Message);
                    }
                }
                return false;
            });
        });

        var ctlLog = new Progress<string>(line =>
        {
            GLib.Functions.IdleAdd(0, () =>
            {
                if (!_closed) AppendLog(line);
                return false;
            });
        });

        _ = Task.Run(async () =>
        {
            Exception? err = null;
            bool cancelled = false;
            try
            {
                string? installerPath = null;
                if (kind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller)
                {
                    if (!string.IsNullOrEmpty(choice?.LocalPath))
                    {
                        installerPath = choice.LocalPath;
                    }
                    else
                    {
                        var ver = choice?.VersionOrSlug ?? "latest";
                        GLib.Functions.IdleAdd(0, () =>
                        {
                            if (!_closed) AppendLog($"开始下载安装器 ({ver}) 到 {AppPaths.InstallersDir}…");
                            return false;
                        });
                        installerPath = await _util.DownloadInstallerAsync(
                            offline: kind == VmCreateSourceKind.OfflineInstaller,
                            ver,
                            AppPaths.InstallersDir,
                            utilProgress,
                            ct);
                    }
                }

                // The plan built before the download names macOS (--macos); once an
                // installer file exists, the core turns it into an --installer plan
                // so the arguments match what will actually be booted.
                var runPlan = plan;
                if (kind is VmCreateSourceKind.OfflineInstaller or VmCreateSourceKind.OnlineInstaller &&
                    string.IsNullOrWhiteSpace(plannedInstaller))
                {
                    if (string.IsNullOrWhiteSpace(installerPath))
                        throw new InvalidOperationException("Installer download did not produce a file.");
                    runPlan = plan.WithInstaller(installerPath);
                }

                GLib.Functions.IdleAdd(0, () =>
                {
                    if (!_closed)
                    {
                        _progBar.Fraction = 0.85;
                        _progTitle.SetLabel($"正在创建虚拟机 {vmName}…");
                        AppendLog($"目标目录: {runPlan.TargetDirectory}");
                        AppendLog($"执行 reims-ctl create {vmName}…");
                    }
                    return false;
                });

                await _ctl.CreateVmAsync(runPlan, ctlLog, ct);

                var vmCfg = _config.EnsureVm(vmName);
                vmCfg.InstallGuideMode = kind switch
                {
                    VmCreateSourceKind.OfflineInstaller => "offline",
                    VmCreateSourceKind.OnlineInstaller or VmCreateSourceKind.LocalInstaller => "online",
                    VmCreateSourceKind.Ipsw => "ipsw",
                    _ => string.Empty,
                };
                _config.ActiveVm = vmName;
                _config.Save();

                if (autoStart)
                {
                    GLib.Functions.IdleAdd(0, () =>
                    {
                        if (!_closed)
                        {
                            _progBar.Fraction = 0.95;
                            _progTitle.SetLabel($"正在启动虚拟机 {vmName}…");
                            AppendLog($"正在启动 {vmName}…");
                        }
                        return false;
                    });
                    await _ctl.StartAsync(vmName, headless: false, ct);
                }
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
                if (ReferenceEquals(_workCts, workCts))
                    _workCts = null;
                workCts.Dispose();

                if (_closed) return false;
                if (cancelled)
                {
                    _progTitle.SetLabel("操作已取消");
                    _backBtn.SetLabel("返回上一步");
                    return false;
                }
                if (err is not null)
                {
                    _progTitle.SetLabel("创建失败");
                    AppendLog($"错误：{err.Message}");
                    _backBtn.SetLabel("返回修改");
                    ShowLocalToast($"创建失败: {err.Message}");
                    return false;
                }

                _progBar.Fraction = 1.0;
                _toast(autoStart ? $"虚拟机 {vmName} 已创建并启动" : $"虚拟机 {vmName} 已创建");
                _onCreated(vmName);
                _dialog.Close();
                return false;
            });
        });
    }

    private void ScrollLogToBottom()
    {
        var vadj = _logScroll.Vadjustment;
        if (vadj is null) return;
        _logProgrammaticScroll = true;
        try
        {
            _logBuffer.GetEndIter(out var iter);
            _logView.ScrollToIter(iter, 0.0, false, 0.0, 1.0);
            var target = Math.Max(vadj.Lower, vadj.Upper - vadj.PageSize);
            if (Math.Abs(vadj.Value - target) > 0.5)
                vadj.Value = target;
        }
        finally
        {
            _logProgrammaticScroll = false;
        }
    }

    private void AppendLog(string line)
    {
        var vadj = _logScroll.Vadjustment;
        bool stick = _logStickToBottom || vadj is null || vadj.Upper <= vadj.PageSize + 2.0 || (vadj.Value + vadj.PageSize >= vadj.Upper - 24.0);
        _logBuffer.GetEndIter(out var iter);
        _logBuffer.Insert(iter, line + "\n", -1);
        if (stick)
        {
            _logStickToBottom = true;
            ScrollLogToBottom();
        }
    }
}
