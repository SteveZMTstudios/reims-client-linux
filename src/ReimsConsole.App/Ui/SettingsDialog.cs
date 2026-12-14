using ReimsConsole.Core.Config;

namespace ReimsConsole.App.Ui;

public sealed class SettingsDialog
{
    private readonly Adw.PreferencesDialog _dialog;
    private readonly Adw.EntryRow _ctlRow;
    private readonly Adw.SpinRow _portRow;
    private readonly AppConfig _config;
    private readonly Action _onSaved;

    public SettingsDialog(AppConfig config, int activeBridgePort, Action onSaved)
    {
        _config = config;
        _onSaved = onSaved;

        _dialog = Adw.PreferencesDialog.New();
        _dialog.Title = "全局设置";

        var page = Adw.PreferencesPage.New();
        var group = Adw.PreferencesGroup.New();
        group.Title = "运行环境与 Host Bridge";
        group.Description = "修改桥接端口后需重启控制台生效。";
        page.Add(group);

        _ctlRow = Adw.EntryRow.New();
        _ctlRow.Title = "reims-ctl 路径（留空自动探测）";
        _ctlRow.SetText(config.ReimsCtlPath);
        group.Add(_ctlRow);

        var adj = Gtk.Adjustment.New(config.BridgePort, 1024, 65535, 1, 10, 0);
        _portRow = Adw.SpinRow.New(adj, 1, 0);
        _portRow.Title = "Host Bridge 监听端口";
        _portRow.Subtitle = $"当前实际端口: 127.0.0.1:{activeBridgePort}";
        group.Add(_portRow);

        var saveRow = Adw.ActionRow.New();
        saveRow.Title = "保存设置";
        var saveBtn = Gtk.Button.NewWithLabel("保存");
        saveBtn.Valign = Gtk.Align.Center;
        saveBtn.AddCssClass("suggested-action");
        saveBtn.OnClicked += (_, _) =>
        {
            _config.ReimsCtlPath = _ctlRow.GetText().Trim();
            _config.BridgePort = (int)_portRow.GetValue();
            _config.Save();
            _onSaved();
            _dialog.Close();
        };
        saveRow.AddSuffix(saveBtn);
        group.Add(saveRow);

        _dialog.Add(page);
    }

    public void Present(Gtk.Widget parent) => _dialog.Present(parent);
}
